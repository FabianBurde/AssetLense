using System.Text;

namespace AssetManager.Core.Diagnostics;

public enum LogLevel { Info, Warn, Error }

/// <summary>
/// Writes one log file per day. Thread-safe, flushes every line (so the file is complete even after a crash),
/// can be read while the app runs, and deletes files older than <c>keepDays</c> when it starts.
/// Logging never throws: a problem with the log must not take the app down.
/// </summary>
public sealed class FileLogger : IDisposable
{
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private string? _writerDay;

    public FileLogger(string directory, int keepDays = 14)
    {
        LogDirectory = directory;
        Directory.CreateDirectory(directory);
        DeleteOldFiles(keepDays);
    }

    public string LogDirectory { get; }

    /// <summary>Today's log file.</summary>
    public string CurrentFile => Path.Combine(LogDirectory, FileNameFor(DateTime.Now));

    public void Write(LogLevel level, string message, Exception? exception = null)
    {
        try
        {
            lock (_gate)
            {
                var now = DateTime.Now;
                var day = now.ToString("yyyyMMdd");
                if (_writer is null || _writerDay != day)
                {
                    _writer?.Dispose();
                    var stream = new FileStream(
                        Path.Combine(LogDirectory, FileNameFor(now)),
                        FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                    _writerDay = day;
                }

                _writer.WriteLine(
                    $"{now:yyyy-MM-dd HH:mm:ss.fff} [{Tag(level)}] [T{Environment.CurrentManagedThreadId}] {OneLine(message)}");

                if (exception is not null)
                    foreach (var line in exception.ToString().Split('\n'))
                        _writer.WriteLine("    " + line.TrimEnd('\r'));
            }
        }
        catch (Exception)
        {
            // Never let logging break the app.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private static string FileNameFor(DateTime day) => $"assetmanager-{day:yyyyMMdd}.log";

    private static string Tag(LogLevel level) => level switch
    {
        LogLevel.Error => "ERR",
        LogLevel.Warn => "WRN",
        _ => "INF",
    };

    // Keeps one entry per line, so the log stays easy to search.
    private static string OneLine(string message) => message.Replace("\r\n", " | ").Replace('\n', ' ').Replace('\r', ' ');

    private void DeleteOldFiles(int keepDays)
    {
        try
        {
            var limit = DateTime.Now.AddDays(-keepDays);
            foreach (var file in Directory.EnumerateFiles(LogDirectory, "assetmanager-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < limit) File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // an old log we can't delete is not a problem
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // same
        }
    }
}
