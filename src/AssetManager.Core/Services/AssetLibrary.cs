using AssetManager.Core.Backup;
using AssetManager.Core.Bundling;
using AssetManager.Core.Database;
using AssetManager.Core.Diagnostics;
using AssetManager.Core.Duplicates;
using AssetManager.Core.Hashing;
using AssetManager.Core.Licensing;
using AssetManager.Core.Models;
using AssetManager.Core.Scanning;
using AssetManager.Core.Thumbnails;

namespace AssetManager.Core.Services;

public enum SyncPhase { Scanning, Hashing, Licenses, Thumbnails, Done }

/// <param name="Completed">Items processed in this phase.</param>
/// <param name="Total">Items in this phase, or 0 if not known yet (scanning).</param>
public sealed record LibraryProgress(SyncPhase Phase, int Completed, int Total);

public sealed record SidebarData(IReadOnlyList<FolderNode> Tree, LibraryCounts Counts, IReadOnlyList<TagInfo> Tags, IReadOnlyList<BundleInfo> Bundles);

/// <summary>
/// The one API the UI talks to. Everything here runs off the calling thread, because SQLite's
/// "async" methods actually execute synchronously and would otherwise block the UI.
/// </summary>
public sealed class AssetLibrary
{
    private readonly AssetRepository _repo;
    private readonly FolderScanner _scanner;
    private readonly HashingService _hashing;
    private readonly ThumbnailService _thumbnails;
    private readonly ThumbnailCache _cache;
    private readonly LicenseScanner _licenses;
    private readonly IFileRecycler _recycler;

    /// <summary>Backups of the library database (see the Backups window).</summary>
    public BackupService Backups { get; }

    // Root id -> folder path, so tiles can resolve full file paths without a database hit.
    private volatile IReadOnlyDictionary<long, LibraryRoot> _roots = new Dictionary<long, LibraryRoot>();
    private volatile LicenseIndex _licenseIndex = LicenseIndex.Empty;

    public AssetLibrary(
        AssetRepository repo, FolderScanner scanner, HashingService hashing,
        ThumbnailService thumbnails, ThumbnailCache cache, LicenseScanner licenses,
        BackupService backups, IFileRecycler? recycler = null)
    {
        _repo = repo;
        _scanner = scanner;
        _hashing = hashing;
        _thumbnails = thumbnails;
        _cache = cache;
        _licenses = licenses;
        _recycler = recycler ?? new WindowsRecycleBin();
        Backups = backups;
    }

    /// <summary>Creates the default wiring (database, cache, Magick.NET) and applies migrations.</summary>
    public static async Task<AssetLibrary> OpenAsync(
        string? dbPath = null, string? thumbnailDirectory = null, IFileRecycler? recycler = null,
        BackupOptions? backupOptions = null)
    {
        var db = new AssetDatabase(dbPath ?? AssetDatabase.DefaultPath);
        AppLog.Info($"Opening library database: {dbPath ?? AssetDatabase.DefaultPath}");

        // Without an explicit database path (tests), backups stay next to the database instead of in AppData.
        var backupFolder = dbPath is null
            ? BackupService.DefaultFolder
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath))!, "backups");
        var backups = new BackupService(db, backupFolder, backupOptions);

        await Task.Run(() => db.InitializeAsync(beforeUpgrade: async (fromVersion, toVersion) =>
        {
            try
            {
                await backups.CreateAsync($"before-upgrade-v{fromVersion}-to-v{toVersion}");
            }
            catch (Exception ex)
            {
                // A failed backup must not stop the upgrade; each upgrade step is transactional anyway.
                AppLog.Warn("The backup before the database upgrade failed", ex);
            }
        }));

        var repo = new AssetRepository(db);
        var cache = new ThumbnailCache(thumbnailDirectory);
        var library = new AssetLibrary(
            repo,
            new FolderScanner(repo),
            new HashingService(repo),
            new ThumbnailService(repo, new MagickThumbnailGenerator(), cache),
            cache,
            new LicenseScanner(repo),
            backups,
            recycler);

        await library.GetRootsAsync();
        await library.RefreshLicensesAsync();
        return library;
    }

    // ---- folders ----

    public async Task<long> AddFolderAsync(string path, CancellationToken ct = default)
    {
        var id = await Task.Run(() => _repo.AddRootAsync(path, null, ct), ct);
        await GetRootsAsync(ct);
        return id;
    }

    public async Task RemoveFolderAsync(long rootId, CancellationToken ct = default)
    {
        await EnsureSafetyBackupAsync("before-removing-folder");
        await Task.Run(() => _repo.RemoveRootAsync(rootId, ct), ct);
        await GetRootsAsync(ct);
    }

    public async Task<IReadOnlyList<LibraryRoot>> GetRootsAsync(CancellationToken ct = default)
    {
        var roots = await Task.Run(() => _repo.GetRootsAsync(ct), ct);
        _roots = roots.ToDictionary(r => r.Id);
        return roots;
    }

    /// <summary>Sidebar tree: roots, their subfolders and recursive file counts.</summary>
    public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            var roots = await _repo.GetRootsAsync(ct);
            _roots = roots.ToDictionary(r => r.Id);
            var counts = await _repo.GetDirectoryCountsAsync(ct);
            return FolderTreeBuilder.Build(roots, counts, r => Directory.Exists(r.Path));
        }, ct);

    // ---- sidebar ----

    /// <summary>Everything the sidebar shows: folder tree, favorite/own/tag counts, and the tag list.</summary>
    public Task<SidebarData> GetSidebarAsync(CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            var roots = await _repo.GetRootsAsync(ct);
            _roots = roots.ToDictionary(r => r.Id);
            var counts = await _repo.GetDirectoryCountsAsync(ct);
            var tree = FolderTreeBuilder.Build(roots, counts, r => Directory.Exists(r.Path));
            return new SidebarData(tree, await _repo.GetFilterCountsAsync(ct), await _repo.GetTagsAsync(ct), await _repo.GetBundlesAsync(ct));
        }, ct);

    // ---- favorites, own work, tags ----

    public Task SetFavoriteAsync(IReadOnlyList<long> ids, bool value, CancellationToken ct = default) =>
        Task.Run(() => _repo.SetFavoriteAsync(ids, value, ct), ct);

    public Task SetOwnAsync(IReadOnlyList<long> ids, bool value, CancellationToken ct = default) =>
        Task.Run(() => _repo.SetOwnAsync(ids, value, ct), ct);

    public Task<int> SetOwnForFolderAsync(long rootId, string folder, bool value, CancellationToken ct = default) =>
        Task.Run(() => _repo.SetOwnForFolderAsync(rootId, folder, value, ct), ct);

    public Task<IReadOnlyList<TagCount>> GetTagsForAssetsAsync(IReadOnlyList<long> ids, CancellationToken ct = default) =>
        Task.Run(() => _repo.GetTagsForAssetsAsync(ids, ct), ct);

    public Task AddTagsAsync(IReadOnlyList<long> ids, IEnumerable<string> names, CancellationToken ct = default) =>
        Task.Run(() => _repo.AddTagsAsync(ids, names, ct), ct);

    public Task RemoveTagAsync(IReadOnlyList<long> ids, string name, CancellationToken ct = default) =>
        Task.Run(() => _repo.RemoveTagAsync(ids, name, ct), ct);

    public async Task DeleteTagAsync(long tagId, CancellationToken ct = default)
    {
        await EnsureSafetyBackupAsync("before-deleting-tag");
        await Task.Run(() => _repo.DeleteTagAsync(tagId, ct), ct);
    }

    // ---- bundles ----

    public Task<BundleInfo> CreateBundleAsync(string name, CancellationToken ct = default) =>
        Task.Run(() => _repo.CreateBundleAsync(name, ct), ct);

    public Task<bool> RenameBundleAsync(long bundleId, string name, CancellationToken ct = default) =>
        Task.Run(() => _repo.RenameBundleAsync(bundleId, name, ct), ct);

    public async Task DeleteBundleAsync(long bundleId, CancellationToken ct = default)
    {
        await EnsureSafetyBackupAsync("before-deleting-bundle");
        await Task.Run(() => _repo.DeleteBundleAsync(bundleId, ct), ct);
    }

    public Task<int> AddToBundleAsync(long bundleId, IReadOnlyList<long> assetIds, CancellationToken ct = default) =>
        Task.Run(() => _repo.AddToBundleAsync(bundleId, assetIds, ct), ct);

    public Task<int> RemoveFromBundleAsync(long bundleId, IReadOnlyList<long> assetIds, CancellationToken ct = default) =>
        Task.Run(() => _repo.RemoveFromBundleAsync(bundleId, assetIds, ct), ct);

    /// <summary>Assets that may not be safe to share: no license, a restricted one, or one we couldn't identify.</summary>
    public LicenseReport AnalyzeLicenses(IEnumerable<Asset> assets) =>
        BundleLicenseCheck.Analyze(BuildExportItems(assets));

    /// <summary>Writes the assets into a zip file (see <see cref="BundleExporter"/> for the details).</summary>
    public Task<BundleExportResult> ExportZipAsync(
        IEnumerable<Asset> assets, string destinationPath, BundleExportOptions options,
        IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        var items = BuildExportItems(assets);
        return BundleExporter.ExportAsync(items, destinationPath, options, progress, ct);
    }

    private IReadOnlyList<ExportItem> BuildExportItems(IEnumerable<Asset> assets)
    {
        var list = new List<ExportItem>();
        foreach (var asset in assets)
        {
            if (!_roots.TryGetValue(asset.RootId, out var root)) continue;

            var full = Path.Combine(root.Path, asset.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            list.Add(new ExportItem(
                asset, root.DisplayName, root.Path, full,
                asset.IsOwn ? null : _licenseIndex.ResolveLicense(asset.RootId, asset.Folder),
                _licenseIndex.ResolveReadme(asset.RootId, asset.Folder)));
        }
        return list;
    }

    // ---- duplicates ----

    /// <summary>Groups of files with identical content, ranked so the first copy of each group is the one to keep.</summary>
    public Task<DuplicateReport> FindDuplicatesAsync(DuplicateFilter filter, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            var groups = await _repo.FindDuplicatesAsync(ct);
            var ignored = await _repo.GetIgnoredDuplicatesAsync(ct);

            var visible = new List<IGrouping<string, Asset>>();
            var hidden = 0;
            foreach (var group in groups)
            {
                if (ignored.TryGetValue(group.Key, out var copies) && group.Count() <= copies)
                    hidden++;
                else
                    visible.Add(group);
            }

            var ids = visible.SelectMany(g => g).Select(a => a.Id).ToList();
            var tagMap = await _repo.GetTagMapAsync(ids, ct);
            var godot = new GodotProjectCache();

            var built = DuplicateBuilder.Build(
                visible,
                GetFullPath,
                a => _roots.TryGetValue(a.RootId, out var root) ? root.DisplayName : "?",
                tagMap,
                a => a.IsOwn ? null : _licenseIndex.ResolveLicense(a.RootId, a.Folder),
                dir => godot.IsInside(dir),
                filter);

            return new DuplicateReport(built, hidden);
        }, ct);

    /// <summary>
    /// Moves the chosen copies to the Recycle Bin. For every group it first moves tags, bundles, favorite and
    /// "mine" onto the kept copy. A copy is skipped if it changed since the last scan, and a group is skipped
    /// entirely if the kept copy is no longer on disk, so this can never remove the last good copy.
    /// </summary>
    public Task<RemovalResult> RemoveDuplicatesAsync(
        IReadOnlyList<DuplicateRemoval> removals, IProgress<int>? progress = null, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            if (removals.Count > 0) await EnsureSafetyBackupAsync("before-duplicate-removal");

            var removed = 0;
            long freed = 0;
            var done = 0;
            var failed = new List<string>();

            foreach (var removal in removals)
            {
                ct.ThrowIfCancellationRequested();

                if (removal.Remove.Any(m => m.Asset.Id == removal.Keeper.Asset.Id))
                    throw new ArgumentException("The copy you keep cannot also be removed.", nameof(removals));

                if (!File.Exists(removal.Keeper.FullPath))
                {
                    failed.Add($"{removal.Keeper.Asset.FileName}: the copy to keep is no longer on disk, so nothing was removed. Rescan first.");
                    AppLog.Warn($"Duplicate removal skipped: the copy to keep is missing ({removal.Keeper.FullPath})");
                    done += removal.Remove.Count;
                    progress?.Report(done);
                    continue;
                }

                await _repo.MergeMetadataAsync(removal.Keeper.Asset.Id, removal.Remove.Select(m => m.Asset.Id).ToList(), ct);

                var deletedIds = new List<long>();
                foreach (var member in removal.Remove)
                {
                    try
                    {
                        var info = new FileInfo(member.FullPath);
                        if (!info.Exists)
                        {
                            deletedIds.Add(member.Asset.Id); // already gone: just forget it
                        }
                        else if (info.Length != member.Asset.SizeBytes ||
                                 new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() !=
                                 member.Asset.ModifiedUtc.ToUnixTimeMilliseconds())
                        {
                            failed.Add($"{member.Asset.FileName}: changed since the last scan, so it was kept. Rescan first.");
                            AppLog.Warn($"Duplicate kept because it changed since the scan: {member.FullPath}");
                        }
                        else
                        {
                            _recycler.Recycle(member.FullPath);
                            AppLog.Info($"Recycled duplicate: {member.FullPath} (kept: {removal.Keeper.FullPath})");
                            deletedIds.Add(member.Asset.Id);
                            removed++;
                            freed += member.Asset.SizeBytes;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                    {
                        failed.Add($"{member.Asset.FileName}: {ex.Message}");
                        AppLog.Warn($"Could not remove duplicate {member.FullPath}: {ex.Message}");
                    }

                    progress?.Report(++done);
                }

                await _repo.DeleteAssetsAsync(deletedIds, ct);
            }

            return new RemovalResult(removed, freed, failed);
        }, ct);

    public Task IgnoreDuplicateGroupAsync(string contentHash, int copies, CancellationToken ct = default) =>
        Task.Run(() => _repo.IgnoreDuplicateAsync(contentHash, copies, ct), ct);

    /// <summary>Brings back every hidden group; returns how many were hidden.</summary>
    public Task<int> RestoreIgnoredDuplicatesAsync(CancellationToken ct = default) =>
        Task.Run(() => _repo.ClearIgnoredDuplicatesAsync(ct), ct);

    /// <summary>Takes a backup before an action that deletes data, unless a recent one exists. Never blocks the action.</summary>
    private async Task EnsureSafetyBackupAsync(string reason)
    {
        try
        {
            await Backups.EnsureRecentAsync(TimeSpan.FromMinutes(15), reason);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"The safety backup ({reason}) failed", ex);
        }
    }

    // ---- licenses and readmes ----

    public LicenseResolution? ResolveLicense(Asset asset) => _licenseIndex.ResolveLicense(asset.RootId, asset.Folder);

    public ReadmeResolution? ResolveReadme(Asset asset) => _licenseIndex.ResolveReadme(asset.RootId, asset.Folder);

    public Task<FolderDocs?> GetFolderDocsAsync(long rootId, string folder, CancellationToken ct = default) =>
        Task.Run(() => _repo.GetFolderDocsAsync(rootId, folder, ct), ct);

    public async Task SetLicenseOverrideAsync(long rootId, string folder, string? licenseId, CancellationToken ct = default)
    {
        await Task.Run(() => _repo.SetLicenseOverrideAsync(rootId, folder, licenseId, ct), ct);
        await RefreshLicensesAsync(ct);
    }

    /// <summary>Reloads the in-memory license lookup from the database.</summary>
    public async Task RefreshLicensesAsync(CancellationToken ct = default)
    {
        var (docs, overrides) = await Task.Run(async () =>
            (await _repo.GetFolderDocSummariesAsync(ct), await _repo.GetLicenseOverridesAsync(ct)), ct);
        _licenseIndex = new LicenseIndex(docs, overrides);
    }

    // ---- assets ----

    public Task<IReadOnlyList<Asset>> SearchAsync(AssetQuery query, CancellationToken ct = default) =>
        Task.Run(() => _repo.SearchAsync(query, ct), ct);

    /// <summary>Full path of the file on disk, or null if its root is unknown.</summary>
    public string? GetFullPath(Asset asset) =>
        _roots.TryGetValue(asset.RootId, out var root)
            ? Path.Combine(root.Path, asset.RelativePath.Replace('/', Path.DirectorySeparatorChar))
            : null;

    /// <summary>Path of the cached thumbnail, or null if there isn't one (yet).</summary>
    public string? GetThumbnailPath(Asset asset) =>
        asset.ContentHash is { } hash && _cache.Exists(hash) ? _cache.GetPath(hash) : null;

    // ---- quick targets and copying ----

    public Task<IReadOnlyList<QuickTarget>> GetQuickTargetsAsync(CancellationToken ct = default) =>
        Task.Run(() => _repo.GetQuickTargetsAsync(ct), ct);

    public Task<QuickTarget> AddQuickTargetAsync(QuickTarget target, CancellationToken ct = default) =>
        Task.Run(() => _repo.AddQuickTargetAsync(target, ct), ct);

    public Task UpdateQuickTargetAsync(QuickTarget target, CancellationToken ct = default) =>
        Task.Run(() => _repo.UpdateQuickTargetAsync(target, ct), ct);

    public Task RemoveQuickTargetAsync(long id, CancellationToken ct = default) =>
        Task.Run(() => _repo.RemoveQuickTargetAsync(id, ct), ct);

    public Task<IReadOnlyList<CopyPlanItem>> PlanCopyAsync(QuickTarget target, IEnumerable<Asset> assets)
    {
        var sources = assets
            .Select(a => (Path: GetFullPath(a), a.Type))
            .Where(x => x.Path is not null && File.Exists(x.Path))
            .Select(x => new CopySource(x.Path!, x.Type))
            .ToList();
        return Task.Run(() => CopyPlanner.Plan(target, sources));
    }

    /// <summary>Plans a copy for plain files (e.g. dropped from Explorer); the type comes from the extension.</summary>
    public Task<IReadOnlyList<CopyPlanItem>> PlanCopyFilesAsync(QuickTarget target, IEnumerable<string> paths)
    {
        var sources = paths
            .Where(File.Exists)
            .Select(p => new CopySource(p, AssetTypeDetector.Detect(Path.GetExtension(p))))
            .ToList();
        return Task.Run(() => CopyPlanner.Plan(target, sources));
    }

    public Task<CopyResult> CopyAsync(
        IReadOnlyList<CopyPlanItem> plan, ConflictPolicy policy,
        IProgress<int>? progress = null, CancellationToken ct = default) =>
        FileCopier.ExecuteAsync(plan, policy, progress, ct);

    // ---- sync ----

    /// <summary>Scan, then hash new/changed files, then generate thumbnails.</summary>
    public Task SyncAsync(
        long rootId, string path, IProgress<LibraryProgress>? progress = null, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            progress?.Report(new(SyncPhase.Scanning, 0, 0));
            await _scanner.ScanAsync(rootId, path,
                new InlineProgress<ScanProgress>(p => progress?.Report(new(SyncPhase.Scanning, p.FilesSeen, 0))), ct);

            progress?.Report(new(SyncPhase.Hashing, 0, 0));
            await _hashing.HashPendingAsync(rootId,
                progress: new InlineProgress<HashProgress>(p => progress?.Report(new(SyncPhase.Hashing, p.Completed, p.Total))),
                ct: ct);

            progress?.Report(new(SyncPhase.Licenses, 0, 0));
            await _licenses.ScanRootAsync(rootId, path, ct);
            await RefreshLicensesAsync(ct);

            progress?.Report(new(SyncPhase.Thumbnails, 0, 0));
            await _thumbnails.GeneratePendingAsync(rootId,
                progress: new InlineProgress<ThumbnailProgress>(p => progress?.Report(new(SyncPhase.Thumbnails, p.Completed, p.Total))),
                ct: ct);

            progress?.Report(new(SyncPhase.Done, 0, 0));
        }, ct);

    // Progress<T> posts to the thread pool when there is no UI context, which can reorder reports.
    // This version calls straight through, so the order is preserved for the UI's own Progress<T>.
    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
