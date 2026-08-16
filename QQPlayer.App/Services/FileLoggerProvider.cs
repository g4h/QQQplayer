using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace QQPlayer.App.Services;

/// <summary>Minimal file logger so GUI crashes leave a step trace.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _path;
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly object _gate = new();

    public FileLoggerProvider(string path)
    {
        _path = path;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() => Flush();

    internal void Write(string message)
    {
        lock (_gate)
        {
            File.AppendAllText(_path, message + Environment.NewLine);
        }
    }

    internal void Flush() { }

    private sealed class Logger : ILogger
    {
        private readonly FileLoggerProvider _owner;
        private readonly string _category;

        public Logger(FileLoggerProvider owner, string category)
        {
            _owner = owner;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var msg = formatter(state, exception);
            _owner.Write($"[{DateTime.Now:HH:mm:ss.fff}] {logLevel} {_category}: {msg}{(exception is null ? "" : Environment.NewLine + exception)}");
        }
    }
}
