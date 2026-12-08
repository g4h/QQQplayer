using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using QQPlayer.Playback.Interop;

namespace QQPlayer.Playback;

/// <summary>Raised when a property observed via <see cref="MpvInstance.Observe"/> changes.</summary>
public readonly record struct PropertyChange(string Name, int Format, object? Value);

/// <summary>
/// Core libmpv instance: option setup, command/property access and the event pump.
/// Options must be set between construction and <see cref="Initialize"/>.
/// </summary>
public sealed class MpvInstance : IDisposable
{
    private IntPtr _handle;
    private Thread? _eventThread;
    private volatile bool _running;
    private int _disposing;
    private int _activeCalls;
    private ulong _nextObservationId = 1;
    private readonly Dictionary<ulong, (string Name, Action<PropertyChange>)> _observations = new();
    private readonly object _obsLock = new();
    private readonly ILogger? _logger;

    /// <summary>Raw mpv handle. Invalid when disposed.</summary>
    public IntPtr Handle => _handle;

    /// <summary>Event pump error handler (called on the pump thread).</summary>
    public event Action<Exception>? PumpError;

    public MpvInstance(ILogger? logger = null)
    {
        _logger = logger;
        _handle = MpvNative.mpv_create();
        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create failed");
    }

    public void SetOption(string name, string value)
    {
        if (!TryPinHandle(out var h)) throw new ObjectDisposedException(nameof(MpvInstance));
        try
        {
            var err = MpvNative.mpv_set_option_string(h, name, value);
            if (err < 0) throw new InvalidOperationException($"mpv option '{name}'={value}: {MpvNative.ErrorString(err)}");
        }
        finally
        {
            UnpinHandle();
        }
    }

    public void Initialize()
    {
        if (!TryPinHandle(out var h)) throw new ObjectDisposedException(nameof(MpvInstance));
        try
        {
            var err = MpvNative.mpv_initialize(h);
            if (err < 0) throw new InvalidOperationException($"mpv_initialize: {MpvNative.ErrorString(err)}");
            _ = MpvNative.mpv_request_log_messages(h, "info");
        }
        finally
        {
            UnpinHandle();
        }
    }

    /// <summary>Starts the event pump (property observations deliver after this).</summary>
    public void StartEventPump()
    {
        if (_eventThread is { IsAlive: true }) return;
        _running = true;
        _eventThread = new Thread(PumpLoop) { IsBackground = true, Name = "mpv-event-pump" };
        _eventThread.Start();
    }

    private void PumpLoop()
    {
        while (_running)
        {
            try
            {
                var evtPtr = MpvNative.mpv_wait_event(_handle, 0.1);
                if (evtPtr == IntPtr.Zero) continue;
                var evt = Marshal.PtrToStructure<MpvNative.MpvEvent>(evtPtr);

                switch (evt.EventId)
                {
                    case MpvNative.EVENT_PROPERTY_CHANGE:
                        HandlePropertyChange(evt);
                        break;
                    case MpvNative.EVENT_SHUTDOWN:
                        _running = false;
                        break;
                    case MpvNative.EVENT_END_FILE:
                        var end = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(evt.Data);
                        OnEndFile?.Invoke(end.Reason, end.Error);
                        break;
                    case MpvNative.EVENT_FILE_LOADED:
                        OnFileLoaded?.Invoke();
                        break;
                    case MpvNative.EVENT_START_FILE:
                        var start = Marshal.PtrToStructure<MpvNative.MpvEventStartFile>(evt.Data);
                        OnStartFile?.Invoke(start.PlaylistEntryId);
                        break;
                    case MpvNative.EVENT_VIDEO_RECONFIG:
                        OnVideoReconfig?.Invoke();
                        break;
                    case MpvNative.EVENT_LOG_MESSAGE:
                        if (_logger is not null && evt.Data != IntPtr.Zero)
                        {
                            var log = Marshal.PtrToStructure<MpvNative.MpvEventLogMessage>(evt.Data);
                            var level = ToLogLevel(log.LogLevel);
                            if (_logger.IsEnabled(level))
                            {
                                var prefix = log.Prefix == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(log.Prefix);
                                var text = log.Text == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(log.Text)?.TrimEnd();
                                _logger.Log(level, "[mpv {Prefix}] {Text}", prefix, text);
                            }
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                // A UI callback must not kill the pump: without it, seek/resume/position freeze
                // and the next load stays black.
                _logger?.LogError(ex, "mpv event callback failed");
                PumpError?.Invoke(ex);
            }
        }
    }

    private static Microsoft.Extensions.Logging.LogLevel ToLogLevel(int mpvLevel) => mpvLevel switch
    {
        <= 10 => LogLevel.Critical,    // fatal (10)
        <= 20 => LogLevel.Error,       // error (20)
        <= 30 => LogLevel.Warning,     // warn (30)
        <= 40 => LogLevel.Information, // info (40)
        <= 50 => LogLevel.Debug,       // v (50)
        _ => LogLevel.Trace,           // debug (60) / trace (70)
    };

    private void HandlePropertyChange(MpvNative.MpvEvent evt)
    {
        var prop = Marshal.PtrToStructure<MpvNative.MpvEventProperty>(evt.Data);
        var name = Marshal.PtrToStringUTF8(prop.Name);
        object? value = null;
        if (prop.Format != MpvNative.FORMAT_NONE && prop.Data != IntPtr.Zero)
        {
            value = prop.Format switch
            {
                MpvNative.FORMAT_DOUBLE => Marshal.PtrToStructure<double>(prop.Data),
                MpvNative.FORMAT_INT64 => Marshal.PtrToStructure<long>(prop.Data),
                MpvNative.FORMAT_FLAG => Marshal.PtrToStructure<int>(prop.Data) != 0,
                MpvNative.FORMAT_STRING => Marshal.PtrToStringUTF8(Marshal.PtrToStructure<IntPtr>(prop.Data)),
                _ => null
            };
        }
        Action<PropertyChange>? handler = null;
        if (name is not null)
        {
            lock (_obsLock)
            {
                if (_observations.TryGetValue(evt.ReplyUserdata, out var obs))
                    handler = obs.Item2;
            }
        }
        handler?.Invoke(new PropertyChange(name!, prop.Format, value));
    }

    /// <summary>Event pump lifecycle callbacks (invoked on the pump thread).</summary>
    public event Action<int, int>? OnEndFile;      // (reason, error)
    public event Action? OnFileLoaded;
    public event Action<long>? OnStartFile;
    public event Action? OnVideoReconfig;

    /// <summary>Observes a property; handler fires on the event pump thread.</summary>
    public ulong Observe(string name, int format, Action<PropertyChange> handler)
    {
        if (!TryPinHandle(out var h)) throw new ObjectDisposedException(nameof(MpvInstance));
        try
        {
            ulong id;
            lock (_obsLock)
            {
                id = _nextObservationId++;
                _observations[id] = (name, handler);
            }
            var err = MpvNative.mpv_observe_property(h, id, name, format);
            if (err < 0)
            {
                lock (_obsLock) _observations.Remove(id);
                throw new InvalidOperationException($"observe '{name}': {MpvNative.ErrorString(err)}");
            }
            return id;
        }
        finally
        {
            UnpinHandle();
        }
    }

    public void Unobserve(ulong id)
    {
        if (id == 0) return;
        if (!TryPinHandle(out var h))
        {
            lock (_obsLock) _observations.Remove(id);
            return;
        }
        try
        {
            var err = MpvNative.mpv_unobserve_property(h, id);
            if (err < 0)
                throw new InvalidOperationException($"unobserve {id}: {MpvNative.ErrorString(err)}");
            lock (_obsLock) _observations.Remove(id);
        }
        finally
        {
            UnpinHandle();
        }
    }

    // ---------- Commands ----------

    public void Command(params string[] args)
    {
        if (!TryPinHandle(out var h)) throw new ObjectDisposedException(nameof(MpvInstance));
        try
        {
            var err = MpvNative.Command(h, args);
            if (err < 0) throw new InvalidOperationException($"mpv command '{string.Join(' ', args)}': {MpvNative.ErrorString(err)}");
        }
        finally
        {
            UnpinHandle();
        }
    }

    public int TryCommand(params string[] args)
    {
        if (!TryPinHandle(out var h)) return -3;
        try
        {
            return MpvNative.Command(h, args);
        }
        finally
        {
            UnpinHandle();
        }
    }

    public int TryCommandAsync(params string[] args)
    {
        if (!TryPinHandle(out var h)) return -3;
        try
        {
            return MpvNative.CommandAsync(h, args);
        }
        finally
        {
            UnpinHandle();
        }
    }

    // ---------- Properties ----------

    /// <summary>
    /// Pins the native handle against concurrent <see cref="Dispose"/> so a P/Invoke
    /// never runs against a destroyed libmpv context.
    /// </summary>
    private bool TryPinHandle(out IntPtr handle)
    {
        if (Volatile.Read(ref _disposing) != 0)
        {
            handle = IntPtr.Zero;
            return false;
        }
        Interlocked.Increment(ref _activeCalls);
        handle = _handle;
        if (Volatile.Read(ref _disposing) != 0 || handle == IntPtr.Zero)
        {
            Interlocked.Decrement(ref _activeCalls);
            handle = IntPtr.Zero;
            return false;
        }
        return true;
    }

    private void UnpinHandle() => Interlocked.Decrement(ref _activeCalls);

    public void SetPropertyDouble(string name, double value)
    {
        if (!TryPinHandle(out var h)) throw new ObjectDisposedException(nameof(MpvInstance));
        try
        {
            var err = MpvNative.mpv_set_property(h, name, MpvNative.FORMAT_DOUBLE, ref value);
            if (err < 0) throw new InvalidOperationException($"set {name}: {MpvNative.ErrorString(err)}");
        }
        finally
        {
            UnpinHandle();
        }
    }

    public void SetPropertyFlag(string name, bool value)
    {
        if (!TryPinHandle(out var h)) throw new ObjectDisposedException(nameof(MpvInstance));
        try
        {
            var v = value ? 1 : 0;
            var err = MpvNative.mpv_set_property(h, name, MpvNative.FORMAT_FLAG, ref v);
            if (err < 0) throw new InvalidOperationException($"set {name}: {MpvNative.ErrorString(err)}");
        }
        finally
        {
            UnpinHandle();
        }
    }

    public void SetPropertyInt64(string name, long value)
    {
        if (!TryPinHandle(out var h)) throw new ObjectDisposedException(nameof(MpvInstance));
        try
        {
            var err = MpvNative.mpv_set_property(h, name, MpvNative.FORMAT_INT64, ref value);
            if (err < 0) throw new InvalidOperationException($"set {name}: {MpvNative.ErrorString(err)}");
        }
        finally
        {
            UnpinHandle();
        }
    }

    public void SetPropertyString(string name, string value)
    {
        if (!TryPinHandle(out var h)) throw new ObjectDisposedException(nameof(MpvInstance));
        try
        {
            var err = MpvNative.mpv_set_property_string(h, name, value);
            if (err < 0) throw new InvalidOperationException($"set {name}: {MpvNative.ErrorString(err)}");
        }
        finally
        {
            UnpinHandle();
        }
    }

    public double? GetPropertyDouble(string name)
    {
        if (!TryPinHandle(out var h)) return null;
        try
        {
            var err = MpvNative.mpv_get_property(h, name, MpvNative.FORMAT_DOUBLE, out double value);
            return err >= 0 ? value : null;
        }
        finally
        {
            UnpinHandle();
        }
    }

    public long? GetPropertyInt64(string name)
    {
        if (!TryPinHandle(out var h)) return null;
        try
        {
            var err = MpvNative.mpv_get_property(h, name, MpvNative.FORMAT_INT64, out long value);
            return err >= 0 ? value : null;
        }
        finally
        {
            UnpinHandle();
        }
    }

    public bool? GetPropertyFlag(string name)
    {
        if (!TryPinHandle(out var h)) return null;
        try
        {
            var err = MpvNative.mpv_get_property(h, name, MpvNative.FORMAT_FLAG, out int value);
            return err >= 0 ? value != 0 : null;
        }
        finally
        {
            UnpinHandle();
        }
    }

    public string? GetPropertyString(string name)
    {
        if (!TryPinHandle(out var h)) return null;
        try
        {
            var ptr = MpvNative.mpv_get_property_string(h, name);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUTF8(ptr);
            }
            finally
            {
                MpvNative.mpv_free(ptr);
            }
        }
        finally
        {
            UnpinHandle();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0) return;
        var h = _handle;
        if (h == IntPtr.Zero) return;
        _running = false;

        lock (_obsLock)
        {
            foreach (var id in _observations.Keys.ToList())
            {
                try
                {
                    var err = MpvNative.mpv_unobserve_property(h, id);
                    if (err < 0) _logger?.LogWarning("mpv unobserve {Id} failed: {Error}", id, MpvNative.ErrorString(err));
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "mpv unobserve {Id} threw during dispose", id);
                }
            }
            _observations.Clear();
        }

        try { MpvNative.mpv_wakeup(h); } catch { }
        var thread = _eventThread;
        _eventThread = null;
        if (thread is not null && thread.IsAlive && !thread.Join(TimeSpan.FromMilliseconds(1500)))
            _logger?.LogWarning("mpv event pump did not stop in time");

        var waitSw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _activeCalls) > 0 && waitSw.ElapsedMilliseconds < 1000)
            Thread.Sleep(5);

        if ((thread is null || !thread.IsAlive) && Volatile.Read(ref _activeCalls) == 0)
        {
            if (Interlocked.CompareExchange(ref _handle, IntPtr.Zero, h) == h)
            {
                try { MpvNative.mpv_terminate_destroy(h); }
                catch (Exception ex) { _logger?.LogWarning(ex, "mpv_terminate_destroy failed"); }
            }
        }
        else
        {
            _logger?.LogWarning("mpv still busy (pumpAlive={PumpAlive}, activeCalls={ActiveCalls}); skipping mpv_terminate_destroy to avoid AccessViolation",
                thread?.IsAlive == true, Volatile.Read(ref _activeCalls));
        }
    }
}
