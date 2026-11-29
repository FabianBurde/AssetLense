using AssetManager.Core.Licensing;
using AssetManager.Core.Models;

namespace AssetManager.Core.Duplicates;

/// <summary>Decides which copy of a duplicated file is the best one to keep.</summary>
public static class KeeperSelector
{
    /// <summary>
    /// Best first. A copy inside a Godot project wins (scenes may reference it), then copies you have
    /// invested in (favorite, mine, tagged), then copies with a known license, then the oldest, then the shortest path.
    /// </summary>
    public static IReadOnlyList<DuplicateMember> Rank(IEnumerable<DuplicateMember> members) =>
        members
            .OrderByDescending(m => m.InGodotProject)
            .ThenByDescending(UserValue)
            .ThenByDescending(m => m.License is not null || m.Asset.IsOwn)
            .ThenBy(m => m.Asset.ModifiedUtc)
            .ThenBy(m => m.Asset.RelativePath.Length)
            .ThenBy(m => m.Asset.Id)
            .ToList();

    private static int UserValue(DuplicateMember m) =>
        (m.Asset.IsFavorite ? 2 : 0) + (m.Asset.IsOwn ? 2 : 0) + Math.Min(m.Tags.Count, 3);
}

/// <summary>Remembers whether a folder is inside a Godot project, so thousands of files cost few disk checks.</summary>
public sealed class GodotProjectCache
{
    private readonly Dictionary<string, bool> _cache = new(StringComparer.OrdinalIgnoreCase);

    public bool IsInside(string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return false;
        if (_cache.TryGetValue(directory, out var known)) return known;

        bool result;
        try
        {
            result = File.Exists(Path.Combine(directory, "project.godot")) || IsInside(Path.GetDirectoryName(directory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            result = false;
        }

        _cache[directory] = result;
        return result;
    }
}

public static class DuplicateBuilder
{
    public static IReadOnlyList<DuplicateGroup> Build(
        IEnumerable<IGrouping<string, Asset>> groups,
        Func<Asset, string?> fullPathOf,
        Func<Asset, string> rootNameOf,
        IReadOnlyDictionary<long, IReadOnlyList<string>> tagMap,
        Func<Asset, LicenseResolution?> licenseOf,
        Func<string, bool> isInGodotProject,
        DuplicateFilter filter)
    {
        var result = new List<DuplicateGroup>();

        foreach (var group in groups)
        {
            var assets = group.ToList();
            if (assets.Count < 2) continue;

            var size = assets[0].SizeBytes;
            if (size < filter.MinSizeBytes) continue;
            if (filter.RootId is { } rootId && !assets.Any(a => a.RootId == rootId)) continue;

            var members = assets.Select(a =>
            {
                var full = fullPathOf(a) ?? "";
                var directory = full.Length == 0 ? null : Path.GetDirectoryName(full);
                return new DuplicateMember(
                    a, full, rootNameOf(a),
                    directory is not null && isInGodotProject(directory),
                    tagMap.TryGetValue(a.Id, out var tags) ? tags : Array.Empty<string>(),
                    licenseOf(a));
            }).ToList();

            var ranked = KeeperSelector.Rank(members);
            var differs = ranked.Select(LicenseKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            result.Add(new DuplicateGroup(group.Key, size, ranked, differs));
        }

        return filter.Sort switch
        {
            DuplicateSort.MostCopies => result
                .OrderByDescending(g => g.Copies).ThenByDescending(g => g.WastedBytes).ToList(),
            DuplicateSort.Name => result
                .OrderBy(g => g.Members[0].Asset.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => result
                .OrderByDescending(g => g.WastedBytes)
                .ThenBy(g => g.Members[0].Asset.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    private static string LicenseKey(DuplicateMember m) =>
        m.Asset.IsOwn ? "own" : m.License?.Info.Id ?? "none";
}
