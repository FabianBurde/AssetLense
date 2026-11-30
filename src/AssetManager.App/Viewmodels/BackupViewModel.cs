using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using AssetManager.App.Services;
using AssetManager.Core.Backup;
using AssetManager.Core.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace AssetManager.App.ViewModels;

public sealed class BackupRow
{
    public BackupRow(BackupInfo info) => Info = info;

    public BackupInfo Info { get; }

    public string When => Info.CreatedLocal.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
    public string Reason => ReasonText(Info.Reason);
    public string Size => ByteFormat.Format(Info.SizeBytes);

    private static string ReasonText(string slug) => slug switch
    {
        "manual" => "Manual",
        "daily" => "Daily",
        "before-restore" => "Before a restore",
        "before-removing-folder" => "Before removing a folder",
        "before-duplicate-removal" => "Before removing duplicates",
        "before-deleting-tag" => "Before deleting a tag",
        "before-deleting-bundle" => "Before deleting a bundle",
        _ when slug.StartsWith("before-upgrade", StringComparison.Ordinal) => "Before a database upgrade",
        _ => slug,
    };
}

/// <summary>The Backups window: back up now, settings, and restoring.</summary>
public sealed partial class BackupViewModel : ObservableObject
{
    private readonly BackupService _backups;
    private readonly AppSettings _settings;

    public BackupViewModel(BackupService backups, AppSettings settings)
    {
        _backups = backups;
        _settings = settings;

        _autoBackup = backups.Options.AutoBackup;
        _selectedKeep = KeepChoices.Contains(backups.Options.Keep) ? backups.Options.Keep : 15;

        var size = File.Exists(backups.DatabasePath) ? ByteFormat.Format(new FileInfo(backups.DatabasePath).Length) : "not created yet";
        LibraryInfo = $"Your library file: {backups.DatabasePath} ({size})";

        Refresh();
    }

    public string LibraryInfo { get; }
    public IReadOnlyList<int> KeepChoices { get; } = new[] { 5, 10, 15, 30, 60 };
    public string FolderText => _backups.Folder;

    [ObservableProperty] private IReadOnlyList<BackupRow> _rows = Array.Empty<BackupRow>();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCommand))]
    private BackupRow? _selected;

    [ObservableProperty] private string _status = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BackupNowCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(BrowseRestoreCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCommand))]
    private bool _isWorking;

    [ObservableProperty] private bool _autoBackup;
    [ObservableProperty] private int _selectedKeep;

    partial void OnAutoBackupChanged(bool value)
    {
        _backups.Options.AutoBackup = value;
        _settings.AutoBackup = value;
        _settings.Save();
    }

    partial void OnSelectedKeepChanged(int value)
    {
        _backups.Options.Keep = value;
        _settings.KeepBackups = value;
        _settings.Save();
    }

    private void Refresh()
    {
        Rows = _backups.List().Select(b => new BackupRow(b)).ToList();
        OnPropertyChanged(nameof(FolderText));
        Selected = null;
    }

    private bool CanAct() => !IsWorking;
    private bool CanActOnSelection() => !IsWorking && Selected is not null;

    // ------------------------------------------------------------ backing up

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task BackupNowAsync()
    {
        IsWorking = true;
        Status = "Backing up…";
        try
        {
            var info = await _backups.CreateAsync("manual");
            Status = $"Backup created ({ByteFormat.Format(info.SizeBytes)}).";
        }
        catch (Exception ex)
        {
            AppLog.Error("Manual backup failed", ex);
            Status = $"The backup failed: {ex.Message}";
        }
        finally
        {
            IsWorking = false;
            Refresh();
        }
    }

    [RelayCommand]
    private void ChangeFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder for the backups (another drive or a cloud folder is safest)" };
        if (dialog.ShowDialog() != true) return;

        SetFolder(Path.TrimEndingDirectorySeparator(dialog.FolderName));
    }

    [RelayCommand]
    private void UseDefaultFolder() => SetFolder(null);

    private void SetFolder(string? folder)
    {
        _backups.Options.Folder = folder;
        _settings.BackupFolder = folder;
        _settings.Save();
        Status = folder is null ? "Using the default backup folder." : "Backups will go to the new folder.";
        Refresh();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(_backups.Folder);
            Process.Start(new ProcessStartInfo { FileName = _backups.Folder, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Status = $"Could not open the folder: {ex.Message}";
        }
    }

    // ------------------------------------------------------------ restoring and deleting

    [RelayCommand(CanExecute = nameof(CanActOnSelection))]
    private Task RestoreSelectedAsync() =>
        Selected is { } row ? RestoreFromAsync(row.Info.Path, $"the backup from {row.When}") : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanAct))]
    private Task BrowseRestoreAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a library backup",
            Filter = "Library backups (*.db)|*.db|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;

        return RestoreFromAsync(dialog.FileName, $"the file {Path.GetFileName(dialog.FileName)}");
    }

    private async Task RestoreFromAsync(string backupPath, string description)
    {
        var answer = MessageBox.Show(
            $"Replace your current library with {description}?\n\n" +
            "Your index, tags, favorites and bundles go back to how they were then. " +
            "Your current library is backed up first.\n\n" +
            "Asset Manager closes now; start it again to finish the restore.",
            "Restore library", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        IsWorking = true;
        Status = "Checking the backup…";
        try
        {
            var problem = await Task.Run(() => BackupService.VerifyIntegrity(backupPath));
            if (problem is not null)
            {
                Status = $"That file is not a healthy backup: {problem}";
                return;
            }

            await _backups.CreateAsync("before-restore");

            _settings.PendingRestore = backupPath;
            _settings.Save();
            AppLog.Info($"Restore prepared from {backupPath}; closing so it can be applied at the next start");

            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            AppLog.Error("Preparing the restore failed", ex);
            Status = $"The restore could not be prepared: {ex.Message}";
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanActOnSelection))]
    private void DeleteSelected()
    {
        if (Selected is not { } row) return;

        var answer = MessageBox.Show(
            $"Delete the backup from {row.When}?", "Delete backup", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            _backups.Delete(row.Info.Path);
            Status = "Backup deleted.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Error("Could not delete the backup", ex);
            Status = $"Could not delete it: {ex.Message}";
        }
        Refresh();
    }
}
