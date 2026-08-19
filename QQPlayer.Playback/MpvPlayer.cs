using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using QQPlayer.Playback.Interop;

namespace QQPlayer.Playback;

public enum PlaybackState
{
    Idle,
    Loading,
    Playing,
    Paused,
    Ended,
    Failed
}

/// <summary>High-level libmpv player: HWND-embedded video, playback control, position events.</summary>
public sealed class MpvPlayer : IDisposable
{
    private readonly MpvInstance _mpv;
    private readonly ILogger? _logger;
    private IntPtr _wid;
    private ulong _obsTimePos, _obsDuration, _obsPause, _obsEof, _obsSubText;
    private PlaybackState _state = PlaybackState.Idle;
    private double? _pendingSeek;
    private bool _endedFired;

    public PlaybackState State => _state;

    public event Action<PlaybackState>? StateChanged;
    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action? VideoReconfig;
    public event Action<PlaybackEndedReason>? PlaybackEnded;
    public event Action<string>? LoadFailed;
    public event Action? FileReady;
    public event Action<string>? SubtitleTextChanged;

    public MpvPlayer(MpvInstance mpv, ILogger? logger = null)
    {
        _mpv = mpv;
        _logger = logger;
    }

    /// <summary>Applies the base playback options before the mpv instance is initialized.</summary>
    public void ApplyBaseOptions()
    {
        // Presentation: GPU next-gen VO on D3D11, rendered into the window provided via wid.
        _mpv.SetOption("vo", "gpu-next");
        _mpv.SetOption("gpu-api", "d3d11");
        // Direct rendering into decoder surfaces can keep a stale DPB across pause/resume.
        try { _mpv.SetOption("vd-lavc-dr", "no"); } catch { }
        // We own the UI: no mpv OSD, no built-in bindings.
        _mpv.SetOption("osc", "no");
        _mpv.SetOption("osd-level", "0");
        _mpv.SetOption("input-default-bindings", "no");
        _mpv.SetOption("input-vo-keyboard", "no");
        // The embedding HWND owns the cursor; otherwise vo/gpu-next leaves IDC_APPSTARTING.
        _mpv.SetOption("cursor-autohide", "no");
        _mpv.SetOption("keep-open", "yes");
        _mpv.SetOption("save-position-on-quit", "no");
        _mpv.SetOption("terminal", "no");
        // External subtitle auto-loading (fuzzy match) + audio language defaults.
        _mpv.SetOption("sub-auto", "fuzzy");
        _mpv.SetOption("sub-margin-y", "36");
        // Network streaming optimizations
        _mpv.SetOption("user-agent", "QQPlayer/1.0");
        _mpv.SetOption("network-timeout", "30");
        _mpv.SetOption("demuxer-max-bytes", "150MiB");
        _mpv.SetOption("demuxer-max-back-bytes", "50MiB");
    }

    public void Initialize()
    {
        _mpv.Initialize();
        _mpv.OnEndFile += HandleEndFile;
        _mpv.OnFileLoaded += HandleFileLoaded;
        _mpv.OnVideoReconfig += () => VideoReconfig?.Invoke();
        _mpv.OnStartFile += _ =>
        {
            _endedFired = false;
            SetState(PlaybackState.Loading);
        };
        _mpv.StartEventPump();
        _obsTimePos = _mpv.Observe("time-pos", MpvNative.FORMAT_DOUBLE, c =>
        {
            if (c.Value is double d) PositionChanged?.Invoke(d);
        });
        _obsDuration = _mpv.Observe("duration", MpvNative.FORMAT_DOUBLE, c =>
        {
            if (c.Value is double d) DurationChanged?.Invoke(d);
        });
        _obsSubText = _mpv.Observe("sub-text", MpvNative.FORMAT_STRING, c =>
        {
            var text = c.Value as string ?? string.Empty;
            SubtitleTextChanged?.Invoke(text);
        });
        _obsPause = _mpv.Observe("pause", MpvNative.FORMAT_FLAG, c =>
        {
            if (c.Value is bool b)
            {
                if (b)
                    SetState(PlaybackState.Paused);
                else if (_state is PlaybackState.Paused)
                    SetState(PlaybackState.Playing);
                PauseChanged?.Invoke(b);
            }
        });
        _obsEof = _mpv.Observe("eof-reached", MpvNative.FORMAT_FLAG, c =>
        {
            if (c.Value is bool b && b)
            {
                SetState(PlaybackState.Ended);
                FirePlaybackEnded(PlaybackEndedReason.Completed);
            }
        });
    }

    private void HandleFileLoaded()
    {
        if (_pendingSeek is { } s)
        {
            _pendingSeek = null;
            _mpv.Command("seek", s.ToString(System.Globalization.CultureInfo.InvariantCulture), "absolute");
        }
        SetState(PlaybackState.Playing);
        FileReady?.Invoke();
    }

    private void HandleEndFile(int reason, int error)
    {
        switch (reason)
        {
            case MpvNative.END_FILE_REASON_EOF:
                SetState(PlaybackState.Ended);
                FirePlaybackEnded(PlaybackEndedReason.Completed);
                break;
            case MpvNative.END_FILE_REASON_ERROR:
                SetState(PlaybackState.Failed);
                var msg = MpvNative.ErrorString(error) ?? $"mpv error {error}";
                _logger?.LogError("Playback failed: {Msg}", msg);
                LoadFailed?.Invoke(msg);
                FirePlaybackEnded(PlaybackEndedReason.Failed);
                break;
            case MpvNative.END_FILE_REASON_STOP:
            case MpvNative.END_FILE_REASON_QUIT:
                SetState(PlaybackState.Idle);
                break;
        }
    }

    private void FirePlaybackEnded(PlaybackEndedReason reason)
    {
        if (_endedFired) return;
        _endedFired = true;
        PlaybackEnded?.Invoke(reason);
    }

    private void SetState(PlaybackState state)
    {
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    // ---------- Playback control ----------

    /// <summary>Embeds video into an existing HWND (must be called before Load).</summary>
    public void AttachWindow(IntPtr hwnd)
    {
        _wid = hwnd;
        _mpv.SetPropertyInt64("wid", hwnd.ToInt64());
    }

    /// <summary>Starts playback; seek to <paramref name="startPosition"/> seconds when given.</summary>
    public void Load(string filePath, double? startPosition = null)
    {
        if (_state is PlaybackState.Playing or PlaybackState.Paused)
            _mpv.Command("stop");
        _pendingSeek = startPosition is > 0 ? startPosition : null;
        _endedFired = false;
        _logger?.LogInformation("Loading file: {File} (resume: {Start}s)", filePath, startPosition ?? 0);
        try
        {
            _mpv.Command("loadfile", filePath, "replace");
        }
        catch (InvalidOperationException ex)
        {
            _state = PlaybackState.Failed;
            _logger?.LogError(ex, "loadfile failed for {File}", filePath);
            LoadFailed?.Invoke(ex.Message);
            throw;
        }
    }

    public void Play()
    {
        if (_state is PlaybackState.Paused or PlaybackState.Ended)
            ResumeFromPause();
    }

    public void Pause() => _mpv.SetPropertyFlag("pause", true);

    public void TogglePause()
    {
        var paused = _mpv.GetPropertyFlag("pause") ?? false;
        if (paused) ResumeFromPause();
        else _mpv.SetPropertyFlag("pause", true);
    }

    private void ResumeFromPause()
    {
        InvalidateVideoWindow();
        var interpolating = _mpv.GetPropertyFlag("interpolation") ?? false;
        _mpv.SetPropertyFlag("pause", false);
        if (interpolating)
        {
            try
            {
                _mpv.SetPropertyString("video-sync", "audio");
                _mpv.SetPropertyString("video-sync", "display-resample");
            }
            catch
            {
            }
        }
        InvalidateVideoWindow();
    }

    private void InvalidateVideoWindow()
    {
        if (_wid == IntPtr.Zero) return;
        InvalidateRect(_wid, IntPtr.Zero, false);
        RedrawWindow(_wid, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwUpdatenow | RdwAllchildren);
    }

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwUpdatenow = 0x0100;
    private const uint RdwAllchildren = 0x0080;

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    public void Stop()
    {
        _mpv.Command("stop");
        SetState(PlaybackState.Idle);
    }

    public void Seek(double seconds) =>
        _mpv.Command("seek", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "absolute");

    public void SeekRelative(double seconds) =>
        _mpv.Command("seek", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "relative");

    public double? Position => _mpv.GetPropertyDouble("time-pos");
    public double? Duration => _mpv.GetPropertyDouble("duration");
    public bool? IsPaused => _mpv.GetPropertyFlag("pause");

    public void SetVolume(double volume) => _mpv.SetPropertyDouble("volume", Math.Clamp(volume, 0, 100));
    public double? GetVolume() => _mpv.GetPropertyDouble("volume");

    public void SetMute(bool mute) => _mpv.SetPropertyFlag("mute", mute);
    public bool? GetMute() => _mpv.GetPropertyFlag("mute");

    public void SetSpeed(double speed) => _mpv.SetPropertyDouble("speed", Math.Clamp(speed, 0.25, 4.0));

    public void SetHttpHeaders(IEnumerable<string>? headers)
    {
        var value = headers is null ? string.Empty : string.Join(',', headers.Where(x => !string.IsNullOrWhiteSpace(x)));
        _mpv.SetPropertyString("http-header-fields", value);
    }
    public double? GetSpeed() => _mpv.GetPropertyDouble("speed");

    /// <summary>Sets decode mode for the NEXT load: auto / nvdec / d3d11va / software.</summary>
    public void SetDecodeMode(HwDecMode mode)
    {
        // *-copy avoids zero-copy DPB reuse after pause, which shows as a split/frozen region until the next keyframe.
        var value = mode switch
        {
            HwDecMode.Auto => "auto-copy",
            HwDecMode.Nvdec => "nvdec-copy",
            HwDecMode.D3d11Va => "d3d11va-copy",
            _ => "no"
        };
        _mpv.SetPropertyString("hwdec", value);
    }
    /// <summary>mpv built-in motion interpolation (frame smoothing).</summary>
    public void SetInterpolation(bool enabled, string tscale)
    {
        _mpv.SetPropertyFlag("interpolation", enabled);
        if (enabled)
        {
            _mpv.SetPropertyString("tscale", tscale);
            _mpv.SetPropertyString("video-sync", "display-resample");
        }
        else
        {
            _mpv.SetPropertyString("video-sync", "audio");
        }
    }

    /// <summary>Adjusts vertical margin for subtitles to avoid control bar occlusion.</summary>
    public void SetSubtitleMargin(int marginY)
    {
        try
        {
            _mpv.SetPropertyInt64("sub-margin-y", marginY);
        }
        catch
        {
        }
    }

    /// <summary>Toggles native mpv subtitle rendering visibility.</summary>
    public void SetSubtitleVisibility(bool visible)
    {
        try
        {
            _mpv.SetPropertyFlag("sub-visibility", visible);
        }
        catch
        {
        }
    }

    public IReadOnlyList<MediaTrack> GetTracks()
    {
        var count = _mpv.GetPropertyInt64("track-list/count") ?? 0;
        var list = new List<MediaTrack>((int)count);
        for (var i = 0; i < count; i++)
        {
            var type = _mpv.GetPropertyString($"track-list/{i}/type") ?? string.Empty;
            var id = (int)(_mpv.GetPropertyInt64($"track-list/{i}/id") ?? 0);
            var lang = _mpv.GetPropertyString($"track-list/{i}/lang");
            var title = _mpv.GetPropertyString($"track-list/{i}/title");
            var selected = _mpv.GetPropertyFlag($"track-list/{i}/selected") ?? false;
            var external = _mpv.GetPropertyString($"track-list/{i}/external-filename");
            list.Add(new MediaTrack(id, type, lang, title, selected, external));
        }
        return list;
    }

    public void SetAudioTrack(int id) => _mpv.SetPropertyString("aid", id.ToString());

    public void SetSubtitleTrack(int? id)
    {
        if (id is null or <= 0) _mpv.SetPropertyString("sid", "no");
        else _mpv.SetPropertyString("sid", id.Value.ToString());
    }

    public int GetSelectedSubtitleId() => GetSelectedSubtitleSource().Sid;

    public (int Sid, string? ExternalFile) GetSelectedSubtitleSource()
    {
        foreach (var track in GetTracks())
        {
            if (track.Type == "sub" && track.Selected && track.Id > 0)
                return (track.Id, string.IsNullOrWhiteSpace(track.ExternalFilename) ? null : track.ExternalFilename);
        }

        var sid = _mpv.GetPropertyString("sid");
        if (int.TryParse(sid, out var parsed) && parsed > 0)
            return (parsed, null);
        return (0, null);
    }
    /// <summary>
    /// RTX Video path via d3d11vpp. VSR only engages when the processor actually
    /// upscales (scale=2). RTX HDR needs the same VP plus a 10-bit / PQ output hint
    /// so the NVIDIA driver can inject HDR (requires RTX Video HDR in the NVIDIA App).
    /// </summary>
    public bool SetVideoEnhancements(bool upscale, bool hdr)
    {
        var vf = _mpv.GetPropertyString("vf") ?? string.Empty;
        if (vf.Contains("d3d11vpp", StringComparison.OrdinalIgnoreCase))
            _mpv.TryCommand("vf", "remove", "d3d11vpp");

        bool applied = true;
        if (upscale || hdr)
        {
            var scale = upscale ? "2" : "1";
            var fmt = hdr ? ":format=rgba16f" : string.Empty;
            applied = _mpv.TryCommand("vf", "add", $"d3d11vpp=scale={scale}:scaling-mode=nvidia{fmt}") >= 0;
        }

        TrySetFlag("target-colorspace-hint", hdr);
        if (hdr)
        {
            TrySetString("d3d11-output-format", "rgb10_a2");
            TrySetString("target-prim", "bt.2020");
            TrySetString("target-trc", "pq");
        }
        else
        {
            TrySetString("d3d11-output-format", "auto");
            TrySetString("target-prim", "auto");
            TrySetString("target-trc", "auto");
        }
        return applied;
    }

    public bool SetUpscale(bool enabled) => SetVideoEnhancements(enabled, hdr: false);

    private void TrySetFlag(string name, bool value)
    {
        try { _mpv.SetPropertyFlag(name, value); } catch { }
    }

    private void TrySetString(string name, string value)
    {
        try { _mpv.SetPropertyString(name, value); } catch { }
    }

    /// <summary>Screenshot into an image file (used by the app's capture shortcut).</summary>
    public void Screenshot(string filePath) => _mpv.Command("screenshot-to-file", filePath);

    public MpvInstance Instance => _mpv;

    public void Dispose()
    {
        _mpv.Unobserve(_obsTimePos);
        _mpv.Unobserve(_obsDuration);
        _mpv.Unobserve(_obsPause);
        _mpv.Unobserve(_obsEof);
        _mpv.Dispose();
    }
}

public enum PlaybackEndedReason
{
    Completed,
    Stopped,
    Failed
}

public enum HwDecMode
{
    Auto,
    Nvdec,
    D3d11Va,
    Software
}

public sealed record MediaTrack(int Id, string Type, string? Lang, string? Title, bool Selected, string? ExternalFilename = null)
{
    public string Label
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Title)) parts.Add(Title);
            if (!string.IsNullOrWhiteSpace(Lang)) parts.Add(Lang);
            if (parts.Count == 0) parts.Add($"#{Id}");
            return string.Join(" · ", parts);
        }
    }
}
