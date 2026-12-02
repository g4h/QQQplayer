using Microsoft.Extensions.Logging;

namespace QQPlayer.App.Services;

/// <summary>
/// Minimal file logger so GUI crashes leave a step trace. Keeps a single writer open
/// (instead of open/close per line) and rotates the file once it grows past the cap.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private const long MaxBytes = 8 * 1024 * 1024;

    private readonly string _path;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private long _size;

    public FileLoggerProvider(string path)
    {
        _path = path;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    internal void Write(string message)
    {
        lock (_gate)
        {
            try
            {
                EnsureWriter();
                _writer!.WriteLine(message);
                _size += message.Length + Environment.NewLine.Length;
            }
            catch
            {
                // Logging must never take the application down.
            }
        }
    }

    internal void Flush()
    {
        lock (_gate)
        {
            try { _writer?.Flush(); } catch { }
        }
    }

    private void EnsureWriter()
    {
        if (_writer is not null && _size <= MaxBytes) return;

        if (_writer is not null)
        {
            _writer.Dispose();
            _writer = null;
            try
            {
                var old = _path + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(_path, old, overwrite: true);
            }
            catch
            {
                // Rotation is best-effort.
            }
        }

        var existing = new FileInfo(_path);
        _size = existing.Exists ? existing.Length : 0;
        _writer = new StreamWriter(new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };
    }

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
