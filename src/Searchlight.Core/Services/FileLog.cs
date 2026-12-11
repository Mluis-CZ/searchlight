using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Searchlight.Core.Services;

/// <summary>
/// Minimal rolling file log (no extra packages): one file per day under
/// %LOCALAPPDATA%\Searchlight\logs, 7 days retained, 5 MB cap per file.
/// Also captures Trace output ([SyncPerf]/[SearchPerf]) so field issues on
/// colleagues' PCs can be diagnosed from a single folder.
/// </summary>
public sealed class FileLog
{
    public const int RetentionDays = 7;
    public const long MaxFileBytes = 5 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly LogLevel _minLevel;

    public string Directory { get; }

    public FileLog(string? directory = null, LogLevel minLevel = LogLevel.Information)
    {
        Directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Searchlight", "logs");
        _minLevel = minLevel;
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            PruneOldFiles();
        }
        catch
        {
        }
    }

    public string CurrentFilePath => Path.Combine(Directory, $"searchlight-{DateTime.Now:yyyyMMdd}.log");

    public ILogger<T> CreateLogger<T>() => new Logger<T>(this);

    public void Write(LogLevel level, string category, string message, Exception? exception = null)
    {
        if (level < _minLevel)
        {
            return;
        }

        var sb = new StringBuilder()
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(' ').Append(LevelTag(level))
            .Append(' ').Append(category)
            .Append(": ").Append(message);
        if (exception is not null)
        {
            sb.AppendLine().Append(exception);
        }
        sb.AppendLine();

        lock (_gate)
        {
            try
            {
                var path = CurrentFilePath;
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxFileBytes)
                {
                    return; // cap reached for today — never let logging fill the disk
                }
                File.AppendAllText(path, sb.ToString());
            }
            catch
            {
                // Logging must never take the app down
            }
        }
    }

    /// <summary>Routes Trace.WriteLine diagnostics into the log file.</summary>
    public void AttachTraceListener() => Trace.Listeners.Add(new FileLogTraceListener(this));

    private void PruneOldFiles()
    {
        var cutoff = DateTime.Now.AddDays(-RetentionDays);
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*-????????.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
            catch
            {
            }
        }
    }

    private static string LevelTag(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "---"
    };

    private sealed class Logger<T>(FileLog log) : ILogger<T>
    {
        private static readonly string Category = typeof(T).Name;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= log._minLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                log.Write(logLevel, Category, formatter(state, exception), exception);
            }
        }
    }

    private sealed class FileLogTraceListener(FileLog log) : TraceListener
    {
        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                log.Write(LogLevel.Information, "Trace", message);
            }
        }
    }
}
