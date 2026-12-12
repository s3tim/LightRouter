using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LightRouter.Logging;

/// <summary>Small size-capped file logger. Never log request bodies or credentials.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _path;
    private readonly string _oldPath;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private const long MaxBytes = 2 * 1024 * 1024;

    public FileLoggerProvider(string path, string oldPath)
    {
        _path = path;
        _oldPath = oldPath;
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    internal void Write(string category, LogLevel level, string message, Exception? ex)
    {
        var sb = new StringBuilder(160);
        sb.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(" [").Append(Level(level)).Append("] ");
        sb.Append(category).Append(": ").Append(message);
        if (ex is not null) sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);

        lock (_lock)
        {
            try
            {
                RotateIfNeeded();
                File.AppendAllText(_path, sb.AppendLine().ToString(), Encoding.UTF8);
            }
            catch
            {
                // Logging must never take the router down.
            }
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_path);
        if (info.Exists && info.Length > MaxBytes)
        {
            if (File.Exists(_oldPath)) File.Delete(_oldPath);
            File.Move(_path, _oldPath);
        }
    }

    private static string Level(LogLevel l) => l switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "???"
    };

    public void Dispose() { }

    private sealed class FileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;
        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            _provider.Write(_category, logLevel, formatter(state, exception), exception);
        }
    }
}
