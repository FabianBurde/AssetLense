using System.Windows;
using AssetManager.Core.Diagnostics;
using AssetManager.App.Services;
using AssetManager.Core.Duplicates;
using AssetManager.Core.Models;
using AssetManager.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AssetManager.App.ViewModels;

public sealed record RootChoice(long? Id, string Label);
public sealed record SizeChoice(string Label, long Bytes);
public sealed record SortChoice(string Label, DuplicateSort Sort);

/// <summary>The duplicates view: groups of identical files with keep/remove choices.</summary>
public sealed partial class DuplicatesViewModel : ObservableObject
{
    private readonly AssetLibrary _library;
    private readonly Action<string> _status;
    private readonly Func<Task> _onLibraryChanged;
    private readonly Action _onFlagsChanged;
    private CancellationTokenSource? _loadCts;
    private bool _suppressReload;
    private bool _bulkMarking;

    public DuplicatesViewModel(
        AssetLibrary library, Action<string> status, Func<Task> onLibraryChanged, Action onFlagsChanged)
    {
        _library = library;
        _status = status;
        _onLibraryChanged = onLibraryChanged;
        _onFlagsChanged = onFlagsChanged;

        _selectedRoot = new RootChoice(null, "All folders");
        _rootChoices = new[] { _selectedRoot };
        SizeChoices = new[]
        {
            new SizeChoice("Any size", 0),
            new SizeChoice("Larger than 10 KB", 10 * 1024),
            new SizeChoice("Larger than 100 KB", 100 * 1024),
            new SizeChoice("Larger than 1 MB", 1024 * 1024),
            new SizeChoice("Larger than 10 MB", 10 * 1024 * 1024),
        };
        SortChoices = new[]
        {
            new SortChoice("Most wasted space", DuplicateSort.WastedSpace),
            new SortChoice("Most copies", DuplicateSort.MostCopies),
            new SortChoice("Name", DuplicateSort.Name),
        };
        _selectedMinSize = SizeChoices[0];
        _selectedSort = SortChoices[0];
    }

    public IReadOnlyList<SizeChoice> SizeChoices { get; }
    public IReadOnlyList<SortChoice> SortChoices { get; }

    [ObservableProperty] private IReadOnlyList<RootChoice> _rootChoices;
    [ObservableProperty] private RootChoice _selectedRoot;
    [ObservableProperty] private SizeChoice _selectedMinSize;
    [ObservableProperty] private SortChoice _selectedSort;

    [ObservableProperty] private IReadOnlyList<DuplicateGroupViewModel> _groups = Array.Empty<DuplicateGroupViewModel>();
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _removalText = "Remove copies";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHidden))]
    [NotifyPropertyChangedFor(nameof(RestoreText))]
    private int _hiddenCount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveMarkedCommand))]
    private int _markedCount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveMarkedCommand))]
    private bool _isWorking;

    public bool HasHidden => HiddenCount > 0;
    public string RestoreText => $"Show {HiddenCount:N0} hidden";
    public bool HasMarked => MarkedCount > 0 && !IsWorking;
    public bool ShowEmptyHint => !IsLoading && Groups.Count == 0;

    partial void OnGroupsChanged(IReadOnlyList<DuplicateGroupViewModel> value) => OnPropertyChanged(nameof(ShowEmptyHint));
    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyHint));

    partial void OnSelectedRootChanged(RootChoice value) { if (!_suppressReload) _ = LoadAsync(); }
    partial void OnSelectedMinSizeChanged(SizeChoice value) { if (!_suppressReload) _ = LoadAsync(); }
    partial void OnSelectedSortChanged(SortChoice value) { if (!_suppressReload) _ = LoadAsync(); }

    // ------------------------------------------------------------ loading

    public async Task LoadAsync()
    {
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        IsLoading = true;
        Summary = "Looking for duplicates…";

        try
        {
            UpdateRootChoices(await _library.GetRootsAsync(cts.Token));

            var filter = new DuplicateFilter(SelectedRoot.Id, SelectedMinSize.Bytes, SelectedSort.Sort);
            var report = await _library.FindDuplicatesAsync(filter, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            HiddenCount = report.HiddenGroups;
            Groups = report.Groups
                .Select(g => new DuplicateGroupViewModel(g, _library, _onFlagsChanged, OnMarkChanged, HideGroupAsync))
                .ToList();
            UpdateSummary();
            UpdateRemovalSummary();
        }
        catch (OperationCanceledException)
        {
            // a newer load replaced this one
        }
        catch (Exception ex)
        {
            Summary = "";
            AppLog.Error("Could not look for duplicates", ex);
            _status($"Could not look for duplicates: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts)) IsLoading = false;
        }
    }

    private void UpdateRootChoices(IReadOnlyList<LibraryRoot> roots)
    {
        var current = SelectedRoot.Id;
        var choices = new List<RootChoice> { new(null, "All folders") };
        choices.AddRange(roots.Select(r => new RootChoice(r.Id, r.DisplayName)));

        _suppressReload = true;
        try
        {
            RootChoices = choices;
            SelectedRoot = choices.FirstOrDefault(c => c.Id == current) ?? choices[0];
        }
        finally
        {
            _suppressReload = false;
        }
    }

    private void UpdateSummary()
    {
        if (Groups.Count == 0)
        {
            Summary = HiddenCount > 0
                ? "No visible duplicates"
                : "No duplicates found. Files are compared by content after a scan.";
            return;
        }

        var extra = Groups.Sum(g => g.CopyCount - 1);
        var wasted = Groups.Sum(g => g.Group.WastedBytes);
        Summary = $"{Groups.Count:N0} groups, {extra:N0} extra copies, {ByteFormat.Format(wasted)} reclaimable";
    }

    // ------------------------------------------------------------ marking

    private void OnMarkChanged()
    {
        if (!_bulkMarking) UpdateRemovalSummary();
    }

    private void UpdateRemovalSummary()
    {
        var count = 0;
        long bytes = 0;
        foreach (var group in Groups)
            foreach (var member in group.Members)
                if (member.IsMarkedForRemoval && !member.IsKeeper)
                {
                    count++;
                    bytes += member.Member.Asset.SizeBytes;
                }

        MarkedCount = count;
        RemovalText = count == 0
            ? "Remove copies"
            : $"Remove {count:N0} {(count == 1 ? "copy" : "copies")} ({ByteFormat.Format(bytes)})";
    }

    [RelayCommand]
    private void AutoSelect()
    {
        _bulkMarking = true;
        try
        {
            foreach (var group in Groups) group.MarkOthers();
        }
        finally
        {
            _bulkMarking = false;
        }
        UpdateRemovalSummary();
    }

    // ------------------------------------------------------------ removing and hiding

    [RelayCommand(CanExecute = nameof(HasMarked))]
    private async Task RemoveMarkedAsync()
    {
        var removals = Groups.Select(g => g.ToRemoval()).OfType<DuplicateRemoval>().ToList();
        if (removals.Count == 0) return;

        var files = removals.Sum(r => r.Remove.Count);
        var bytes = removals.Sum(r => r.Remove.Sum(m => m.Asset.SizeBytes));
        var inGodot = removals.Sum(r => r.Remove.Count(m => m.InGodotProject));

        var message =
            $"Move {files:N0} duplicate file(s) ({ByteFormat.Format(bytes)}) to the Recycle Bin?\n\n" +
            "The copies you keep stay where they are. Tags, favorites and bundles of the removed copies move to them.\n\n" +
            "Windows deletes files on network drives, or files too large for the Recycle Bin, permanently.";
        if (inGodot > 0)
            message += $"\n\n{inGodot:N0} of these copies are inside a Godot project. Scenes there may reference them by path.";

        var answer = MessageBox.Show(message, "Remove duplicates", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        IsWorking = true;
        try
        {
            var progress = new Progress<int>(done => _status($"Removing… {done:N0} / {files:N0}"));
            var result = await _library.RemoveDuplicatesAsync(removals, progress);

            var text = $"Moved {result.Removed:N0} file(s) to the Recycle Bin and freed {ByteFormat.Format(result.BytesFreed)}.";
            if (result.Failed.Count > 0)
                text += $" {result.Failed.Count:N0} could not be removed: {result.Failed[0]}";
            _status(text);

            await _onLibraryChanged();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Removing duplicates failed", ex);
            _status($"Removing duplicates failed: {ex.Message}");
        }
        finally
        {
            IsWorking = false;
        }
    }

    private async Task HideGroupAsync(DuplicateGroupViewModel group)
    {
        await _library.IgnoreDuplicateGroupAsync(group.Hash, group.CopyCount);
        Groups = Groups.Where(g => !ReferenceEquals(g, group)).ToList();
        HiddenCount++;
        UpdateSummary();
        UpdateRemovalSummary();
        await _onLibraryChanged();
    }

    [RelayCommand]
    private async Task RestoreHiddenAsync()
    {
        var count = await _library.RestoreIgnoredDuplicatesAsync();
        _status($"Brought back {count:N0} hidden group(s).");
        await _onLibraryChanged();
        await LoadAsync();
    }
}
