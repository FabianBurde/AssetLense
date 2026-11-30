using AssetManager.Core.Backup;
using AssetManager.Core.Database;
using AssetManager.Core.Models;
using Microsoft.Data.Sqlite;

namespace AssetManager.Tests;

public sealed class BackupTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "am-backup-" + Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;

    public BackupTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "library.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task<(AssetDatabase Db, AssetRepository Repo)> LibraryWithDataAsync()
    {
        var db = new AssetDatabase(_dbPath);
        await db.InitializeAsync();
        var repo = new AssetRepository(db);

        var root = await repo.AddRootAsync(_dir);
        await repo.UpsertManyAsync(new[] { Asset.Create(root, "a.png", 1, T0), Asset.Create(root, "b.png", 1, T0) });
        var first = (await repo.SearchAsync(new AssetQuery())).First();
        await repo.AddTagsAsync(new[] { first.Id }, new[] { "wood" });
        return (db, repo);
    }

    private string BackupFolder => Path.Combine(_dir, "backups");

    // ---------- creating ----------

    [Fact]
    public async Task A_backup_is_a_healthy_complete_copy_with_the_data_in_it()
    {
        var (db, _) = await LibraryWithDataAsync();
        var backups = new BackupService(db, BackupFolder);

        var info = await backups.CreateAsync("manual");

        Assert.True(File.Exists(info.Path));
        Assert.Equal("manual", info.Reason);
        Assert.True(info.IsManual);
        Assert.True(info.SizeBytes > 0);
        Assert.Null(BackupService.VerifyIntegrity(info.Path));
        Assert.Empty(Directory.GetFiles(BackupFolder, "*.tmp"));
        Assert.Empty(Directory.GetFiles(BackupFolder, "*-wal")); // one self-contained file

        var copy = new AssetRepository(new AssetDatabase(info.Path));
        Assert.Equal(2, (await copy.SearchAsync(new AssetQuery())).Count);
        Assert.Equal("wood", Assert.Single(await copy.GetTagsAsync()).Name);
    }

    [Fact]
    public async Task Two_backups_in_the_same_moment_get_different_files()
    {
        var (db, _) = await LibraryWithDataAsync();
        var backups = new BackupService(db, BackupFolder);

        var one = await backups.CreateAsync("manual");
        var two = await backups.CreateAsync("manual");

        Assert.NotEqual(one.Path, two.Path);
        Assert.Equal(2, backups.List().Count);
    }

    // ---------- when to back up ----------

    [Fact]
    public async Task EnsureRecent_reuses_a_fresh_backup_and_makes_a_new_one_when_it_is_old()
    {
        var (db, _) = await LibraryWithDataAsync();
        var backups = new BackupService(db, BackupFolder);
        var first = await backups.CreateAsync("manual");

        var reused = await backups.EnsureRecentAsync(TimeSpan.FromMinutes(15), "before-removing-folder");
        Assert.Equal(first.Path, reused.Path);
        Assert.Single(backups.List());

        var fresh = await backups.EnsureRecentAsync(TimeSpan.Zero, "before-removing-folder");
        Assert.NotEqual(first.Path, fresh.Path);
        Assert.Equal("before-removing-folder", fresh.Reason);
        Assert.Equal(2, backups.List().Count);
    }

    [Fact]
    public async Task The_daily_backup_runs_only_when_enabled_and_due()
    {
        var (db, _) = await LibraryWithDataAsync();
        var off = new BackupService(db, BackupFolder, new BackupOptions { AutoBackup = false });
        await off.RunDailyIfDueAsync();
        Assert.Empty(off.List());

        var on = new BackupService(db, BackupFolder);
        await on.RunDailyIfDueAsync();
        Assert.Equal("daily", Assert.Single(on.List()).Reason);

        await on.RunDailyIfDueAsync(); // the one we have is fresh
        Assert.Single(on.List());
    }

    // ---------- cleaning up ----------

    [Fact]
    public void Old_automatic_backups_are_pruned_but_manual_ones_stay()
    {
        Directory.CreateDirectory(BackupFolder);
        void Fake(string stamp, string reason) =>
            File.WriteAllText(Path.Combine(BackupFolder, $"library-{stamp}-{reason}.db"), "x");

        for (var day = 1; day <= 5; day++) Fake($"2026010{day}-100000-000", "daily");
        Fake("20240101-100000-000", "manual");
        File.WriteAllText(Path.Combine(BackupFolder, "notes.txt"), "not a backup");

        var backups = new BackupService(new AssetDatabase(_dbPath), BackupFolder, new BackupOptions { Keep = 3 });

        Assert.Equal(2, backups.Prune());

        var left = backups.List();
        Assert.Equal(4, left.Count); // three newest automatic ones and the manual one
        Assert.Contains(left, b => b.IsManual);
        Assert.DoesNotContain(left, b => b.CreatedLocal.Day <= 2 && b.Reason == "daily");
        Assert.True(File.Exists(Path.Combine(BackupFolder, "notes.txt")));
    }

    [Fact]
    public async Task Only_real_backups_in_the_backup_folder_can_be_deleted()
    {
        var (db, _) = await LibraryWithDataAsync();
        var backups = new BackupService(db, BackupFolder);
        var info = await backups.CreateAsync("manual");

        Assert.Throws<InvalidOperationException>(() => backups.Delete(_dbPath));   // the live library
        Assert.True(File.Exists(_dbPath));

        backups.Delete(info.Path);
        Assert.False(File.Exists(info.Path));
    }

    // ---------- checking and restoring ----------

    [Fact]
    public async Task Restoring_brings_back_deleted_data()
    {
        var (db, repo) = await LibraryWithDataAsync();
        var info = await new BackupService(db, BackupFolder).CreateAsync("manual");

        var ids = (await repo.SearchAsync(new AssetQuery())).Select(a => a.Id).ToList();
        await repo.DeleteAssetsAsync(ids);
        Assert.Empty(await repo.SearchAsync(new AssetQuery()));

        SqliteConnection.ClearAllPools(); // the app restores before anything is open
        BackupService.RestoreFile(info.Path, _dbPath);

        var restored = new AssetRepository(new AssetDatabase(_dbPath));
        Assert.Equal(2, (await restored.SearchAsync(new AssetQuery())).Count);
        Assert.Single(await restored.GetTagsAsync());
    }

    [Fact]
    public async Task A_damaged_file_is_refused_and_leaves_the_library_alone()
    {
        await LibraryWithDataAsync();
        var bad = Path.Combine(_dir, "bad.db");
        File.WriteAllText(bad, "this is not a database");
        SqliteConnection.ClearAllPools();
        var before = File.ReadAllBytes(_dbPath);

        Assert.NotNull(BackupService.VerifyIntegrity(bad));
        Assert.NotNull(BackupService.VerifyIntegrity(Path.Combine(_dir, "missing.db")));
        Assert.Throws<InvalidDataException>(() => BackupService.RestoreFile(bad, _dbPath));

        Assert.Equal(before, File.ReadAllBytes(_dbPath));
        Assert.False(File.Exists(_dbPath + ".restore.tmp"));
    }

    // ---------- upgrade hook ----------

    [Fact]
    public async Task The_before_upgrade_hook_is_not_called_for_new_or_current_databases()
    {
        var calls = 0;
        Task Hook(int fromVersion, int toVersion)
        {
            calls++;
            return Task.CompletedTask;
        }

        var db = new AssetDatabase(_dbPath);
        await db.InitializeAsync(beforeUpgrade: Hook); // brand new
        await db.InitializeAsync(beforeUpgrade: Hook); // already up to date

        Assert.Equal(0, calls);
    }
}
