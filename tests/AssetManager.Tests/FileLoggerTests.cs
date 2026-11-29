using System.Text.RegularExpressions;
using AssetManager.Core.Diagnostics;

namespace AssetManager.Tests;

public sealed class FileLoggerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "am-log-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    // The log can be read while the app still has it open.
    private static string ReadAll(FileLogger logger)
    {
        using var stream = new FileStream(logger.CurrentFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Lines_have_a_level_and_exceptions_are_written_below_them()
    {
        using var logger = new FileLogger(_dir);

        logger.Write(LogLevel.Info, "scan started");
        logger.Write(LogLevel.Warn, "line one\nline two");
        logger.Write(LogLevel.Error, "boom", new InvalidOperationException("the inner message"));

        var text = ReadAll(logger);
        Assert.Contains("[INF]", text);
        Assert.Contains("scan started", text);
        Assert.Contains("[WRN]", text);
        Assert.Contains("line one line two", text);       // one entry stays on one line
        Assert.Contains("[ERR]", text);
        Assert.Contains("InvalidOperationException", text);
        Assert.Contains("the inner message", text);
        Assert.Matches(new Regex(@"^assetmanager-\d{8}\.log$"), Path.GetFileName(logger.CurrentFile));
    }

    [Fact]
    public void Old_log_files_are_deleted_but_recent_and_unrelated_files_are_kept()
    {
        Directory.CreateDirectory(_dir);
        var old = Path.Combine(_dir, "assetmanager-20200101.log");
        var recent = Path.Combine(_dir, "assetmanager-20990101.log");
        var other = Path.Combine(_dir, "notes.txt");
        foreach (var f in new[] { old, recent, other }) File.WriteAllText(f, "x");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-30));

        using var logger = new FileLogger(_dir, keepDays: 14);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Many_threads_can_log_at_once_without_mixing_lines()
    {
        using var logger = new FileLogger(_dir);

        Parallel.For(0, 8, t =>
        {
            for (var i = 0; i < 200; i++)
                logger.Write(LogLevel.Info, $"thread{t}-message{i}");
        });

        var lines = ReadAll(logger).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1600, lines.Length);
        Assert.All(lines, l => Assert.Matches(@"^\d{4}-\d{2}-\d{2} ", l));
        for (var t = 0; t < 8; t++)
            Assert.Contains(lines, l => l.EndsWith($"thread{t}-message199\r") || l.EndsWith($"thread{t}-message199"));
    }

    [Fact]
    public void Logging_never_throws_even_when_the_file_cannot_be_written()
    {
        var logger = new FileLogger(_dir);
        logger.Dispose();
        Directory.Delete(_dir, recursive: true);

        var ex = Record.Exception(() => logger.Write(LogLevel.Error, "nowhere to write", new Exception("x")));

        Assert.Null(ex);
    }
}
