using System.IO;
using System.Text.Json;
using AssetManager.Core.Diagnostics;

namespace AssetManager.App.Services;

/// <summary>Small per-user settings file (%LOCALAPPDATA%\AssetManager\settings.json). Read before the window opens.</summary>
public sealed class AppSettings
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AssetManager", "settings.json");

    /// <summary>Null until the user toggles the theme once; then the system setting is followed on first start.</summary>
    public bool? DarkMode { get; set; }

    /// <summary>Where library backups go; null means the default folder.</summary>
    public string? BackupFolder { get; set; }

    /// <summary>Null means on (the default).</summary>
    public bool? AutoBackup { get; set; }

    /// <summary>How many automatic backups to keep; null means 15.</summary>
    public int? KeepBackups { get; set; }

    /// <summary>A backup chosen in the Backups window; applied at the next start, before the library is opened.</summary>
    public string? PendingRestore { get; set; }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Warn("Could not read the settings file; using defaults", ex);
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Could not save the settings file", ex);
        }
    }
}
