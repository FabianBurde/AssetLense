using System.Globalization;
using AssetManager.App.Services;
using AssetManager.Core.Duplicates;
using AssetManager.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AssetManager.App.ViewModels;

/// <summary>One copy of a duplicated file, as a row in the duplicates view.</summary>
public sealed partial class DuplicateMemberViewModel : ObservableObject
{
    private readonly Action<DuplicateMemberViewModel> _makeKeeper;
    private readonly Action _onMarkChanged;

    public DuplicateMemberViewModel(
        DuplicateMember member, AssetLibrary library, Action onFlagsChanged,
        Action onMarkChanged, Action<DuplicateMemberViewModel> makeKeeper)
    {
        Member = member;
        _onMarkChanged = onMarkChanged;
        _makeKeeper = makeKeeper;

        // Reuses the tile's lazy thumbnail loading and license badge.
        Item = new AssetItemViewModel(member.Asset, library, onFlagsChanged);
    }

    public DuplicateMember Member { get; }
    public AssetItemViewModel Item { get; }

    public string PathText => Member.Asset.RelativePath;
    public bool InGodotProject => Member.InGodotProject;

    public string DetailText
    {
        get
        {
            var parts = new List<string>
            {
                Member.RootName,
                Member.Asset.ModifiedUtc.LocalDateTime.ToString("d MMM yyyy", CultureInfo.CurrentCulture),
            };
            if (Member.Tags.Count > 0)
                parts.Add("tags: " + string.Join(", ", Member.Tags));
            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotKeeper))]
    private bool _isKeeper;

    [ObservableProperty] private bool _isMarkedForRemoval;

    public bool IsNotKeeper => !IsKeeper;

    partial void OnIsMarkedForRemovalChanged(bool value) => _onMarkChanged();

    [RelayCommand]
    private void MakeKeeper() => _makeKeeper(this);
}

/// <summary>A group of identical files: one copy is kept, the others can be marked for removal.</summary>
public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    private readonly Func<DuplicateGroupViewModel, Task> _hide;

    public DuplicateGroupViewModel(
        DuplicateGroup group, AssetLibrary library, Action onFlagsChanged,
        Action onMarkChanged, Func<DuplicateGroupViewModel, Task> hide)
    {
        Group = group;
        _hide = hide;

        Members = group.Members
            .Select(m => new DuplicateMemberViewModel(m, library, onFlagsChanged, onMarkChanged, SetKeeper))
            .ToList();
        Members[0].IsKeeper = true; // members arrive ranked, best first
    }

    public DuplicateGroup Group { get; }
    public IReadOnlyList<DuplicateMemberViewModel> Members { get; }

    public string Hash => Group.Hash;
    public int CopyCount => Group.Copies;
    public bool LicensesDiffer => Group.LicensesDiffer;
    public string Title => Members[0].Member.Asset.FileName;

    public string CopiesText =>
        $"{Group.Copies} copies, {ByteFormat.Format(Group.SizeBytes)} each, {ByteFormat.Format(Group.WastedBytes)} reclaimable";

    /// <summary>Makes this copy the one to keep; it can no longer be marked for removal.</summary>
    private void SetKeeper(DuplicateMemberViewModel member)
    {
        foreach (var m in Members)
            m.IsKeeper = ReferenceEquals(m, member);
        member.IsMarkedForRemoval = false;
    }

    /// <summary>Marks every copy except the keeper. Copies inside a Godot project are left alone.</summary>
    public void MarkOthers()
    {
        foreach (var m in Members)
            if (!m.IsKeeper && !m.InGodotProject)
                m.IsMarkedForRemoval = true;
    }

    [RelayCommand]
    private void MarkOthersForRemoval() => MarkOthers();

    [RelayCommand]
    private Task HideAsync() => _hide(this);

    /// <summary>What to remove from this group, or null if nothing is marked.</summary>
    public DuplicateRemoval? ToRemoval()
    {
        var marked = Members.Where(m => m.IsMarkedForRemoval && !m.IsKeeper).Select(m => m.Member).ToList();
        if (marked.Count == 0) return null;

        var keeper = Members.First(m => m.IsKeeper).Member;
        return new DuplicateRemoval(keeper, marked);
    }
}
