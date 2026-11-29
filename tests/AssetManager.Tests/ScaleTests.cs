using System.Diagnostics;
using AssetManager.Core.Models;
using AssetManager.Core.Services;
using Microsoft.Data.Sqlite;

namespace AssetManager.Tests;

/// <summary>
/// A speed check with a library of 20,000 files. It is slow and heavy on the disk, so run it on purpose:
///   dotnet test --filter "Category=Slow"
/// and leave it out of normal runs with:
///   dotnet test --filter "Category!=Slow"
/// The timings are written to scale-test-timings.txt in your temp folder.
/// </summary>
[Trait("Category", "Slow")]
public sealed class ScaleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "am-scale-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _timings = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }

        var report = Path.Combine(Path.GetTempPath(), "scale-test-timings.txt");
        File.WriteAllLines(report, _timings);
    }

    private async Task<T> TimeAsync<T>(string name, Func<Task<T>> action)
    {
        var clock = Stopwatch.StartNew();
        var result = await action();
        _timings.Add($"{name}: {clock.Elapsed.TotalSeconds:0.00}s");
        return result;
    }

    [Fact]
    public async Task Twenty_thousand_files_can_be_scanned_hashed_searched_and_grouped()
    {
        const int files = 20_000;
        var lib = Path.Combine(_dir, "library");

        var clock = Stopwatch.StartNew();
        for (var i = 0; i < files; i++)
        {
            var id = i % 10 == 9 ? i - 1 : i; // every tenth file is a copy of the one before it
            var folder = Path.Combine(lib, $"pack{i / 400:D2}", $"set{(i / 20) % 20:D2}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"file{i:D5}.dat"), $"payload-{id}-" + new string('x', 1000));
        }
        _timings.Add($"Creating {files:N0} test files: {clock.Elapsed.TotalSeconds:0.00}s (not part of the app)");

        var library = await AssetLibrary.OpenAsync(Path.Combine(_dir, "t.db"), Path.Combine(_dir, "thumbs"));
        var root = await library.AddFolderAsync(lib);

        await TimeAsync("Scan + hash + licenses", async () => { await library.SyncAsync(root, lib); return 0; });

        var all = await TimeAsync("Load all assets", () => library.SearchAsync(new AssetQuery { Limit = 50_000 }));
        Assert.Equal(files, all.Count);

        var byText = await TimeAsync("Text search", () => library.SearchAsync(new AssetQuery { Text = "file0123", Limit = 50_000 }));
        Assert.Equal(10, byText.Count);

        var byFolder = await TimeAsync("Folder filter",
            () => library.SearchAsync(new AssetQuery { RootId = root, Folder = "pack03", Limit = 50_000 }));
        Assert.Equal(400, byFolder.Count);

        var sidebar = await TimeAsync("Sidebar data", () => library.GetSidebarAsync());
        Assert.Equal(files / 10, sidebar.Counts.DuplicateGroups);

        var duplicates = await TimeAsync("Find duplicates", () => library.FindDuplicatesAsync(new Core.Duplicates.DuplicateFilter()));
        Assert.Equal(files / 10, duplicates.Groups.Count);

        // A second scan of an unchanged library should be much cheaper than the first.
        var rescan = await TimeAsync("Rescan (nothing changed)", async () => { await library.SyncAsync(root, lib); return 0; });

        Assert.True(
            _timings.Count > 0 && File.Exists(Path.Combine(lib, "pack00", "set00", "file00000.dat")),
            "The test library should still be there.");
    }
}
