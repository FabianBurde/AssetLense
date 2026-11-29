namespace AssetManager.Core.Diagnostics;

/// <summary>
/// The app-wide log. Does nothing until <see cref="Initialize"/> is called (so unit tests don't write files).
/// Logs live in %LOCALAPPDATA%\AssetManager\logs.
/// </summary>
public static class AppLog
{
    private static volatile FileLogger? _logger;

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AssetManager", "logs");

    public static string? LogDirectory => _logger?.LogDirectory;
    public static string? CurrentFile => _logger?.CurrentFile;

    public static void Initialize(string? directory = null) =>
        _logger = new FileLogger(directory ?? DefaultDirectory);

    public static void Info(string message) => _logger?.Write(LogLevel.Info, message);

    public static void Warn(string message, Exception? exception = null) =>
        _logger?.Write(LogLevel.Warn, message, exception);

    public static void Error(string message, Exception? exception = null) =>
        _logger?.Write(LogLevel.Error, message, exception);

    public static void Shutdown()
    {
        var logger = _logger;
        _logger = null;
        logger?.Dispose();
    }
}
