using AssetManager.Core.Duplicates;
using AssetManager.Core.Models;
using AssetManager.Core.Services;
using Microsoft.Data.Sqlite;

namespace AssetManager.Tests;

public sealed class DuplicateTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class FakeRecycler : IFileRecycler
    {
        public List<string> Recycled { get; } = new();

        public void Recycle(string path)
        {
            Recycled.Add(path);
            File.Delete(path);
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "am-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _lib;
    private readonly FakeRecycler _recycler = new();

    public DuplicateTests()
    {
        _lib = Path.Combine(_dir, "library");
        Directory.CreateDirectory(_lib);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_lib, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private async Task<(AssetLibrary Library, long Root)> ScannedLibraryAsync()
    {
        var library = await AssetLibrary.OpenAsync(Path.Combine(_dir, "t.db"), Path.Combine(_dir, "thumbs"), _recycler);
        var root = await library.AddFolderAsync(_lib);
        await library.SyncAsync(root, _lib);
        return (library, root);
    }

    private static DuplicateMember Member(string relative, long id, bool favorite = false, int tags = 0,
        bool godot = false, bool license = false, DateTimeOffset? modified = null)
    {
        var asset = Asset.Create(1, relative, 10, modified ?? T0) with { Id = id, IsFavorite = favorite };
        var tagNames = Enumerable.Range(0, tags).Select(i => "t" + i).ToList();
        var resolution = license
            ? new AssetManager.Core.Licensing.LicenseResolution(
                AssetManager.Core.Licensing.LicenseCatalog.Get("CC0-1.0"), 1, "", "LICENSE.txt", false, false)
            : null;
        return new DuplicateMember(asset, "C:\\x\\" + relative, "lib", godot, tagNames, resolution);
    }

    // ---------- choosing the copy to keep ----------

    [Fact]
    public void Keeper_ranking_prefers_godot_then_invested_then_licensed_then_older_then_shorter()
    {
        var plain = Member("a/plain.png", 1);
        var favorite = Member("b/favorite.png", 2, favorite: true);
        var tagged = Member("c/tagged.png", 3, tags: 1);
        var licensed = Member("d/licensed.png", 4, license: true);
        var inGodot = Member("e/godot.png", 5, godot: true);
        var older = Member("f/older.png", 6, modified: T0.AddYears(-1));

        var ranked = KeeperSelector.Rank(new[] { plain, favorite, tagged, licensed, inGodot, older });

        Assert.Equal(new long[] { 5, 2, 3, 4, 6, 1 }, ranked.Select(m => m.Asset.Id));
    }

    // ---------- finding groups ----------

    [Fact]
    public async Task Groups_are_found_ranked_and_flag_differing_licenses()
    {
        Write("tex/LICENSE.txt", "Creative Commons Zero, CC0");
        Write("tex/stone.dat", "same-bytes");
        Write("copy/stone_copy.dat", "same-bytes");
        Write("x/other.dat", "different");
        Write("x/empty1.dat", "");
        Write("x/empty2.dat", ""); // empty files are never reported as duplicates

        var (library, _) = await ScannedLibraryAsync();
        var copy = (await library.SearchAsync(new AssetQuery())).Single(a => a.FileName == "stone_copy.dat");
        await library.AddTagsAsync(new[] { copy.Id }, new[] { "wood" });

        var report = await library.FindDuplicatesAsync(new DuplicateFilter());

        var group = Assert.Single(report.Groups);
        Assert.Equal(0, report.HiddenGroups);
        Assert.Equal(2, group.Copies);
        Assert.Equal(10, group.SizeBytes);
        Assert.Equal(10, group.WastedBytes);
        Assert.Equal("stone_copy.dat", group.Members[0].Asset.FileName); // the tagged copy beats the licensed one
        Assert.Equal(new[] { "wood" }, group.Members[0].Tags);
        Assert.True(group.LicensesDiffer);                                // CC0 on one copy, none on the other
        Assert.Equal(1, (await library.GetSidebarAsync()).Counts.DuplicateGroups);
    }

    [Fact]
    public async Task A_copy_inside_a_godot_project_is_recognized_and_ranked_first()
    {
        Write("proj/project.godot", "config_version=5");
        Write("proj/assets/stone.dat", "same-bytes");
        Write("lib/stone.dat", "same-bytes");

        var (library, _) = await ScannedLibraryAsync();
        var group = Assert.Single((await library.FindDuplicatesAsync(new DuplicateFilter())).Groups);

        Assert.True(group.Members[0].InGodotProject);
        Assert.Contains("proj", group.Members[0].Asset.RelativePath);
        Assert.False(group.Members[1].InGodotProject);
    }

    [Fact]
    public async Task Min_size_filter_hides_small_groups()
    {
        Write("a/s.dat", "same-bytes");
        Write("b/s.dat", "same-bytes");

        var (library, _) = await ScannedLibraryAsync();

        Assert.Single((await library.FindDuplicatesAsync(new DuplicateFilter(MinSizeBytes: 5))).Groups);
        Assert.Empty((await library.FindDuplicatesAsync(new DuplicateFilter(MinSizeBytes: 100))).Groups);
    }

    // ---------- removing ----------

    [Fact]
    public async Task Removal_moves_metadata_to_the_keeper_recycles_the_copy_and_forgets_it()
    {
        var keepPath = Write("keep/stone.dat", "same-bytes");
        var dupePath = Write("dupe/stone.dat", "same-bytes");

        var (library, _) = await ScannedLibraryAsync();
        var assets = await library.SearchAsync(new AssetQuery());
        var keep = assets.Single(a => a.RelativePath == "keep/stone.dat");
        var dupe = assets.Single(a => a.RelativePath == "dupe/stone.dat");

        await library.SetFavoriteAsync(new[] { dupe.Id }, true);
        await library.AddTagsAsync(new[] { dupe.Id }, new[] { "wood" });
        var bundle = await library.CreateBundleAsync("Starter");
        await library.AddToBundleAsync(bundle.Id, new[] { dupe.Id });

        var group = Assert.Single((await library.FindDuplicatesAsync(new DuplicateFilter())).Groups);
        var keeper = group.Members.Single(m => m.Asset.Id == keep.Id);
        var removed = group.Members.Single(m => m.Asset.Id == dupe.Id);

        var result = await library.RemoveDuplicatesAsync(new[] { new DuplicateRemoval(keeper, new[] { removed }) });

        Assert.Equal(1, result.Removed);
        Assert.Equal(10, result.BytesFreed);
        Assert.Empty(result.Failed);
        Assert.Equal(new[] { dupePath }, _recycler.Recycled);
        Assert.True(File.Exists(keepPath));
        Assert.False(File.Exists(dupePath));

        var remaining = Assert.Single(await library.SearchAsync(new AssetQuery()));
        Assert.Equal(keep.Id, remaining.Id);
        Assert.Single(await library.SearchAsync(new AssetQuery { FavoritesOnly = true }));
        Assert.Contains(await library.GetTagsForAssetsAsync(new[] { keep.Id }), t => t.Name == "wood");
        Assert.Single(await library.SearchAsync(new AssetQuery { BundleId = bundle.Id }));
        Assert.Empty((await library.FindDuplicatesAsync(new DuplicateFilter())).Groups);
    }

    [Fact]
    public async Task A_copy_that_changed_since_the_scan_is_kept()
    {
        Write("keep/stone.dat", "same-bytes");
        var dupePath = Write("dupe/stone.dat", "same-bytes");

        var (library, _) = await ScannedLibraryAsync();
        var group = Assert.Single((await library.FindDuplicatesAsync(new DuplicateFilter())).Groups);
        var keeper = group.Members.Single(m => m.Asset.RelativePath == "keep/stone.dat");
        var removed = group.Members.Single(m => m.Asset.RelativePath == "dupe/stone.dat");

        File.WriteAllText(dupePath, "edited after the scan, so no longer a duplicate");

        var result = await library.RemoveDuplicatesAsync(new[] { new DuplicateRemoval(keeper, new[] { removed }) });

        Assert.Equal(0, result.Removed);
        Assert.Single(result.Failed);
        Assert.Empty(_recycler.Recycled);
        Assert.True(File.Exists(dupePath));
    }

    [Fact]
    public async Task Nothing_is_removed_when_the_kept_copy_is_no_longer_on_disk()
    {
        var keepPath = Write("keep/stone.dat", "same-bytes");
        var dupePath = Write("dupe/stone.dat", "same-bytes");

        var (library, _) = await ScannedLibraryAsync();
        var group = Assert.Single((await library.FindDuplicatesAsync(new DuplicateFilter())).Groups);
        var keeper = group.Members.Single(m => m.Asset.RelativePath == "keep/stone.dat");
        var removed = group.Members.Single(m => m.Asset.RelativePath == "dupe/stone.dat");

        File.Delete(keepPath); // the last good copy would be the one we are about to remove

        var result = await library.RemoveDuplicatesAsync(new[] { new DuplicateRemoval(keeper, new[] { removed }) });

        Assert.Equal(0, result.Removed);
        Assert.Single(result.Failed);
        Assert.True(File.Exists(dupePath));
    }

    [Fact]
    public async Task The_kept_copy_cannot_also_be_removed()
    {
        Write("a/stone.dat", "same-bytes");
        Write("b/stone.dat", "same-bytes");

        var (library, _) = await ScannedLibraryAsync();
        var group = Assert.Single((await library.FindDuplicatesAsync(new DuplicateFilter())).Groups);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            library.RemoveDuplicatesAsync(new[] { new DuplicateRemoval(group.Members[0], new[] { group.Members[0] }) }));
    }

    // ---------- hiding groups ----------

    [Fact]
    public async Task Hidden_groups_come_back_when_another_copy_appears_or_when_restored()
    {
        Write("a/stone.dat", "same-bytes");
        Write("b/stone.dat", "same-bytes");

        var (library, root) = await ScannedLibraryAsync();
        var group = Assert.Single((await library.FindDuplicatesAsync(new DuplicateFilter())).Groups);

        await library.IgnoreDuplicateGroupAsync(group.Hash, group.Copies);
        var hidden = await library.FindDuplicatesAsync(new DuplicateFilter());
        Assert.Empty(hidden.Groups);
        Assert.Equal(1, hidden.HiddenGroups);
        Assert.Equal(0, (await library.GetSidebarAsync()).Counts.DuplicateGroups);

        Write("c/stone.dat", "same-bytes"); // a third copy shows up
        await library.SyncAsync(root, _lib);
        var again = await library.FindDuplicatesAsync(new DuplicateFilter());
        Assert.Equal(3, Assert.Single(again.Groups).Copies);
        Assert.Equal(0, again.HiddenGroups);

        await library.IgnoreDuplicateGroupAsync(group.Hash, 3);
        Assert.Equal(1, await library.RestoreIgnoredDuplicatesAsync());
        Assert.Single((await library.FindDuplicatesAsync(new DuplicateFilter())).Groups);
    }
}
