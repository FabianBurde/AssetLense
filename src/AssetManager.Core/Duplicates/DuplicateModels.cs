using AssetManager.Core.Licensing;
using AssetManager.Core.Models;

namespace AssetManager.Core.Duplicates;

public enum DuplicateSort { WastedSpace, MostCopies, Name }

/// <param name="RootId">Only groups with at least one copy in this root (all copies are still shown).</param>
/// <param name="MinSizeBytes">Ignore groups of files smaller than this.</param>
public sealed record DuplicateFilter(
    long? RootId = null, long MinSizeBytes = 0, DuplicateSort Sort = DuplicateSort.WastedSpace);

/// <summary>One copy of a duplicated file, with the context needed to decide which one to keep.</summary>
public sealed record DuplicateMember(
    Asset Asset, string FullPath, string RootName, bool InGodotProject,
    IReadOnlyList<string> Tags, LicenseResolution? License);

/// <summary>Files with identical content. Members are ranked: the first one is the suggested keeper.</summary>
public sealed record DuplicateGroup(string Hash, long SizeBytes, IReadOnlyList<DuplicateMember> Members, bool LicensesDiffer)
{
    public int Copies => Members.Count;
    public long WastedBytes => SizeBytes * (Members.Count - 1);
}

public sealed record DuplicateReport(IReadOnlyList<DuplicateGroup> Groups, int HiddenGroups);

/// <summary>Remove these copies and keep <see cref="Keeper"/>.</summary>
public sealed record DuplicateRemoval(DuplicateMember Keeper, IReadOnlyList<DuplicateMember> Remove);

public sealed record RemovalResult(int Removed, long BytesFreed, IReadOnlyList<string> Failed);
