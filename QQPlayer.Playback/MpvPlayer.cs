using System.Runtime.InteropServices;
using System.Text;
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
    private ulong _obsTimePos, _obsDuration, _obsPause, _obsEof, _obsSubText, _obsSeeking;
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
    public event Action? SeekIssued;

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
        // We own the UI: no mpv OSC. Enable OSD for stats HUD.
        _mpv.SetOption("osc", "no");
        _mpv.SetOption("osd-level", "1");
        _mpv.SetOption("osd-font-size", "22");
        _mpv.SetOption("osd-align-x", "left");
        _mpv.SetOption("osd-align-y", "top");
        _mpv.SetOption("osd-margin-x", "24");
        _mpv.SetOption("osd-margin-y", "24");
        _mpv.SetOption("osd-color", "#FFFFFF");
        _mpv.SetOption("osd-border-color", "#111827");
        _mpv.SetOption("osd-border-size", "2.5");
        _mpv.SetOption("osd-shadow-offset", "1.5");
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
        try { _mpv.SetOption("cache", "yes"); } catch { }
        _mpv.SetOption("demuxer-max-bytes", "200MiB");
        _mpv.SetOption("demuxer-max-back-bytes", "50MiB");
        try { _mpv.SetOption("demuxer-readahead-secs", "10"); } catch { }
        try { _mpv.SetOption("cache-secs", "15"); } catch { }
        try { _mpv.SetOption("cache-pause-initial", "no"); } catch { }
        try { _mpv.SetOption("cache-pause", "no"); } catch { }
        try { _mpv.SetOption("cache-pause-wait", "0"); } catch { }
        try { _mpv.SetOption("demuxer-seek-preroll", "no"); } catch { }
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
            if (c.Value is double d && double.IsFinite(d) && d >= 0)
            {
                PositionChanged?.Invoke(d);
                if (Duration is { } dur && dur > 0 && dur - d <= 0.35)
                {
                    SetState(PlaybackState.Ended);
                    FirePlaybackEnded(PlaybackEndedReason.Completed);
                }
            }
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
        _obsSeeking = _mpv.Observe("seeking", MpvNative.FORMAT_FLAG, c =>
        {
            if (c.Value is not bool seeking) return;
            if (!seeking && Interlocked.Exchange(ref _resumeAfterSeek, 0) == 1)
            {
                try { _mpv.SetPropertyFlag("pause", false); } catch { }
            }
        });
    }

    private void HandleFileLoaded()
    {
        try { _mpv.SetPropertyString("start", "none"); } catch { }
        if (_pendingSeek is { } s)
        {
            _pendingSeek = null;
            IssueSeek(s.ToString(System.Globalization.CultureInfo.InvariantCulture), absolute: true);
        }
        _mpv.SetPropertyFlag("pause", false);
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
        if (startPosition is > 0)
        {
            try
            {
                _mpv.SetPropertyString("start",
                    startPosition.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                _pendingSeek = null;
            }
            catch
            {
                _pendingSeek = startPosition;
            }
        }
        else
        {
            try { _mpv.SetPropertyString("start", "none"); } catch { }
            _pendingSeek = null;
        }
        _endedFired = false;
        _mpv.StartEventPump();
        if (filePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            filePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            try { _mpv.SetPropertyString("network-timeout", "90"); } catch { }
            try { _mpv.SetPropertyString("demuxer-max-bytes", "400MiB"); } catch { }
            try { _mpv.SetPropertyString("cache", "yes"); } catch { }
        }
        _logger?.LogInformation("Loading file: {File} (resume: {Start}s)", filePath, startPosition ?? 0);
        try
        {
            _mpv.SetPropertyFlag("pause", false);
            if (_mpv.TryCommandAsync("loadfile", filePath, "replace") < 0)
                throw new InvalidOperationException("loadfile command failed");
            SetState(PlaybackState.Playing);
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

    private double _pendingSeekDelta;
    private double? _pendingAbsoluteSeek;
    private readonly object _seekLock = new();
    private System.Threading.Timer? _seekTimer;
    private HwDecMode _decodeMode = HwDecMode.Auto;
    private int _lastSubtitleMargin = 36;

    public void Seek(double seconds) => QueueSeek(seconds, absolute: true);

    public void SeekRelative(double seconds) => QueueSeek(seconds, absolute: false);

    private void QueueSeek(double seconds, bool absolute)
    {
        lock (_seekLock)
        {
            if (absolute)
            {
                _pendingAbsoluteSeek = seconds;
                _pendingSeekDelta = 0;
            }
            else
            {
                _pendingSeekDelta += seconds;
                _pendingAbsoluteSeek = null;
            }
            _seekTimer?.Dispose();
            _seekTimer = new System.Threading.Timer(_ => FlushPendingSeek(), null, 40, System.Threading.Timeout.Infinite);
        }
    }

    private void FlushPendingSeek()
    {
        double? abs;
        double delta;
        lock (_seekLock)
        {
            abs = _pendingAbsoluteSeek;
            delta = _pendingSeekDelta;
            _pendingAbsoluteSeek = null;
            _pendingSeekDelta = 0;
        }

        if (abs.HasValue)
            IssueSeek(abs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), absolute: true);
        else if (Math.Abs(delta) > 0.001)
            IssueSeek(delta.ToString(System.Globalization.CultureInfo.InvariantCulture), absolute: false);
    }

    private int _resumeAfterSeek;

    private void IssueSeek(string target, bool absolute)
    {
        var wasEnded = _state == PlaybackState.Ended || (_mpv.GetPropertyFlag("eof-reached") ?? false);
        var wasPaused = _mpv.GetPropertyFlag("pause") ?? (_state == PlaybackState.Paused);
        var shouldResume = !wasPaused || wasEnded;
        Interlocked.Exchange(ref _resumeAfterSeek, shouldResume ? 1 : 0);
        var flags = absolute ? "absolute" : "relative";
        _mpv.TryCommandAsync("seek", target, flags);
        SeekIssued?.Invoke();
        if (shouldResume)
            try { _mpv.SetPropertyFlag("pause", false); } catch { }
    }

    public double? Position => _mpv.GetPropertyDouble("time-pos");
    public double? Duration => _mpv.GetPropertyDouble("duration");
    public bool? IsPaused => _mpv.GetPropertyFlag("pause");

    public void SetVolume(double volume) => _mpv.SetPropertyDouble("volume", Math.Clamp(volume, 0, 100));
    public double? GetVolume() => _mpv.GetPropertyDouble("volume");

    /// <summary>Displays a visual volume badge in the top-left corner of the video viewport.</summary>
    public void ShowVolumeOsd(double volume)
    {
        var volInt = (int)Math.Round(Math.Clamp(volume, 0, 100));
        var isMute = _mpv.GetPropertyFlag("mute") ?? false;
        var text = isMute ? "🔇 静音 (0%)" : $"🔊 音量: {volInt}%";
        _mpv.SetPropertyInt64("osd-level", 1);
        _mpv.TryCommand("show-text", text, "1500");
    }

    public void SetMute(bool mute) => _mpv.SetPropertyFlag("mute", mute);
    public bool? GetMute() => _mpv.GetPropertyFlag("mute");

    public void SetSpeed(double speed) => _mpv.SetPropertyDouble("speed", Math.Clamp(speed, 0.25, 4.0));

    public void SetHttpHeaders(IEnumerable<string>? headers)
    {
        var value = headers is null ? string.Empty : string.Join(',', headers.Where(x => !string.IsNullOrWhiteSpace(x)));
        _mpv.SetPropertyString("http-header-fields", value);
    }
    public double? GetSpeed() => _mpv.GetPropertyDouble("speed");

    /// <summary>Sets zero-copy decode mode: auto / nvdec / d3d11va / software.</summary>
    public void SetDecodeMode(HwDecMode mode)
    {
        _decodeMode = mode;
        ApplyEffectiveHwDec();
    }

    private void ApplyEffectiveHwDec()
    {
        var value = _decodeMode switch
        {
            HwDecMode.Auto => "auto",
            HwDecMode.Nvdec => "nvdec",
            HwDecMode.D3d11Va => "d3d11va",
            _ => "no"
        };
        var current = _mpv.GetPropertyString("hwdec");
        if (!string.Equals(current, value, StringComparison.OrdinalIgnoreCase))
            TrySetString("hwdec", value);
    }

    /// <summary>mpv built-in motion interpolation (frame smoothing).</summary>
    public void SetInterpolation(bool enabled, string tscale)
    {
        if (enabled)
        {
            if (!string.Equals(_mpv.GetPropertyString("tscale"), tscale, StringComparison.OrdinalIgnoreCase))
                TrySetString("tscale", tscale);
            if (!string.Equals(_mpv.GetPropertyString("video-sync"), "display-resample", StringComparison.OrdinalIgnoreCase))
                TrySetString("video-sync", "display-resample");
            if (_mpv.GetPropertyFlag("interpolation") != true)
                TrySetFlag("interpolation", true);
        }
        else
        {
            if (_mpv.GetPropertyFlag("interpolation") == true)
                TrySetFlag("interpolation", false);
            if (!string.Equals(_mpv.GetPropertyString("video-sync"), "audio", StringComparison.OrdinalIgnoreCase))
                TrySetString("video-sync", "audio");
        }
    }

    /// <summary>Sets video-sync mode independently (for AI interpolation that doesn't need mpv's interpolation flag).</summary>
    public void SetVideoSync(string mode)
    {
        if (!string.Equals(_mpv.GetPropertyString("video-sync"), mode, StringComparison.OrdinalIgnoreCase))
            TrySetString("video-sync", mode);
    }

    /// <summary>Adjusts vertical margin for subtitles to avoid control bar occlusion.</summary>
    public void SetSubtitleMargin(int marginY)
    {
        if (_lastSubtitleMargin == marginY) return;
        _lastSubtitleMargin = marginY;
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
        var json = _mpv.GetPropertyString("track-list");
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var list = new List<MediaTrack>(doc.RootElement.GetArrayLength());
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var type = el.TryGetProperty("type", out var tProp) && tProp.ValueKind == System.Text.Json.JsonValueKind.String
                            ? tProp.GetString() ?? string.Empty
                            : string.Empty;
                        var id = el.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var parsedId)
                            ? parsedId
                            : 0;
                        var lang = el.TryGetProperty("lang", out var lProp) && lProp.ValueKind == System.Text.Json.JsonValueKind.String
                            ? lProp.GetString()
                            : null;
                        var title = el.TryGetProperty("title", out var tiProp) && tiProp.ValueKind == System.Text.Json.JsonValueKind.String
                            ? tiProp.GetString()
                            : null;
                        var selected = el.TryGetProperty("selected", out var sProp) && sProp.ValueKind == System.Text.Json.JsonValueKind.True;
                        var external = el.TryGetProperty("external-filename", out var eProp) && eProp.ValueKind == System.Text.Json.JsonValueKind.String
                            ? eProp.GetString()
                            : null;
                        list.Add(new MediaTrack(id, type, lang, title, selected, external));
                    }
                    return list;
                }
            }
            catch
            {
                // Fall back to property-by-index queries if track-list JSON parsing fails.
            }
        }

        var count = _mpv.GetPropertyInt64("track-list/count") ?? 0;
        var fallback = new List<MediaTrack>((int)count);
        for (var i = 0; i < count; i++)
        {
            var type = _mpv.GetPropertyString($"track-list/{i}/type") ?? string.Empty;
            var id = (int)(_mpv.GetPropertyInt64($"track-list/{i}/id") ?? 0);
            var lang = _mpv.GetPropertyString($"track-list/{i}/lang");
            var title = _mpv.GetPropertyString($"track-list/{i}/title");
            var selected = _mpv.GetPropertyFlag($"track-list/{i}/selected") ?? false;
            var external = _mpv.GetPropertyString($"track-list/{i}/external-filename");
            fallback.Add(new MediaTrack(id, type, lang, title, selected, external));
        }
        return fallback;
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
    /// RTX Video path via d3d11vpp (zero-copy on native D3D11 decoder surfaces).
    /// Compatible with GPU post-process AI interpolation (VSR/HDR runs before WGC presentation).
    /// </summary>
    public bool SetVideoEnhancements(bool upscale, bool hdr)
    {
        var spec = (upscale || hdr)
            ? $"d3d11vpp=scale={(upscale ? "2" : "1")}:scaling-mode=nvidia"
            : string.Empty;

        var currentVf = GetVideoFilterChain();
        var err = 0;
        if (string.IsNullOrEmpty(spec))
        {
            if (!string.IsNullOrEmpty(currentVf))
                err = _mpv.TryCommand("vf", "clr", "");
        }
        else if (!string.Equals(currentVf, spec, StringComparison.OrdinalIgnoreCase))
        {
            err = _mpv.TryCommand("vf", "set", spec);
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

        return err >= 0;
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

    public Func<(string Description, double FilterFps)>? StatsInterpolationInfoProvider { get; set; }

    public double GetSourceFps() => _mpv.GetPropertyDouble("container-fps") ?? _mpv.GetPropertyDouble("video-params/fps") ?? 0;
    public double GetDisplayFps() => _mpv.GetPropertyDouble("estimated-display-fps") ?? _mpv.GetPropertyDouble("display-fps") ?? 0;
    public string GetVideoFilterChain() => _mpv.GetPropertyString("vf") ?? string.Empty;
    public int GetVideoWidth() => (int)(_mpv.GetPropertyInt64("video-params/w") ?? _mpv.GetPropertyInt64("width") ?? 0);
    public int GetVideoHeight() => (int)(_mpv.GetPropertyInt64("video-params/h") ?? _mpv.GetPropertyInt64("height") ?? 0);

    private int _statsStep;
    private System.Threading.Timer? _statsTimer;

    /// <summary>Toggles native mpv stats page and Qplayer performance HUD (Shift + I / i).</summary>
    public void ToggleStats()
    {
        _statsStep = (_statsStep + 1) % 3;

        if (_statsStep == 1)
        {
            // Mode 1: Display comprehensive Qplayer OSD HUD persistently
            StartStatsHudTimer();
            UpdateStatsHud();
        }
        else if (_statsStep == 2)
        {
            // Mode 2: mpv native stats.lua full diagnostics
            StopStatsHudTimer();
            _mpv.TryCommand("show-text", "", "0");
            _mpv.TryCommand("script-binding", "stats/display-stats-toggle");
        }
        else
        {
            // Mode 0: Close all OSD
            StopStatsHudTimer();
            _mpv.TryCommand("show-text", "", "0");
            _mpv.TryCommand("script-binding", "stats/display-stats-toggle");
        }
    }

    private void StartStatsHudTimer()
    {
        StopStatsHudTimer();
        _statsTimer = new System.Threading.Timer(_ => UpdateStatsHud(), null, 1000, 1000);
    }

    private void StopStatsHudTimer()
    {
        _statsTimer?.Dispose();
        _statsTimer = null;
    }

    public void UpdateStatsHud()
    {
        if (_state is PlaybackState.Idle or PlaybackState.Ended || _statsStep != 1) return;

        var srcFps = GetSourceFps();
        var outFps = GetDisplayFps();
        var actualFilterFps = _mpv.GetPropertyDouble("estimated-vf-fps")
                              ?? _mpv.GetPropertyDouble("video-params/fps")
                              ?? srcFps;
        var w = _mpv.GetPropertyInt64("video-params/w") ?? 0;
        var h = _mpv.GetPropertyInt64("video-params/h") ?? 0;
        var hwdec = _mpv.GetPropertyString("hwdec-current") ?? "no";
        var dropped = _mpv.GetPropertyInt64("drop-frame-count") ?? 0;
        var codec = _mpv.GetPropertyString("video-codec") ?? "unknown";
        
        // Debug: actual mpv interpolation settings
        var actualInterp = _mpv.GetPropertyFlag("interpolation") ?? false;
        var actualVideoSync = _mpv.GetPropertyString("video-sync") ?? "unknown";
        var actualTscale = _mpv.GetPropertyString("tscale") ?? "unknown";

        var interpMode = "已关闭";
        var vfFps = actualFilterFps;

        if (StatsInterpolationInfoProvider is not null)
        {
            var (desc, computedFps) = StatsInterpolationInfoProvider();
            interpMode = desc;
            vfFps = computedFps > 0 ? computedFps : actualFilterFps;
        }
        
        // mpv interpolation works after the filter chain, so estimated-vf-fps won't change
        // When interpolation is on, the effective output rate is display-fps, not vf-fps
        if (actualInterp && actualVideoSync == "display-resample")
        {
            vfFps = outFps; // Show display refresh rate as the effective filter output
        }
        var vfText = GetVideoFilterChain();
        var sb = new StringBuilder();
        sb.AppendLine("━━━━━━━━ 🎬 视频实时性能信息 (OSD) ━━━━━━━━");
        sb.AppendLine($"• 原始源帧率 (Source FPS):  {srcFps:F3} fps");
        sb.AppendLine($"• 实际输出帧率 (Output FPS): {vfFps:F3} fps");
        sb.AppendLine($"• 渲染刷新率 (Display FPS): {outFps:F3} fps");
        sb.AppendLine($"• 运动插帧状态:             {interpMode}");
        sb.AppendLine($"• 滤镜与同步:               vf={(string.IsNullOrEmpty(vfText) ? "直通" : vfText)} sync={actualVideoSync}");
        sb.AppendLine($"• 视频分辨率 (Resolution):  {w} × {h} ({codec.ToUpperInvariant()})");
        sb.AppendLine($"• 硬件解码 (Decoder):       {(hwdec == "no" ? "纯软件解码 (CPU)" : $"{hwdec.ToUpperInvariant()} (零拷贝 GPU)")}");
        sb.AppendLine($"• 丢帧统计 (Dropped):       {dropped} 帧");
        sb.AppendLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
        sb.AppendLine("※ 再次按 Shift+I 查看 mpv 全屏诊断页，再按关闭");

        _mpv.SetPropertyInt64("osd-level", 1);
        _mpv.TryCommand("show-text", sb.ToString(), "2500");
    }

    // ---------- Aspect Ratio, Rotation, Delays & Extras ----------

    public void SetAspectRatio(string ratio)
    {
        if (string.Equals(ratio, "stretch", StringComparison.OrdinalIgnoreCase) || string.Equals(ratio, "fill", StringComparison.OrdinalIgnoreCase))
        {
            _mpv.SetPropertyFlag("keepaspect", false);
            _mpv.SetPropertyString("video-aspect-override", "-1");
        }
        else
        {
            _mpv.SetPropertyFlag("keepaspect", true);
            _mpv.SetPropertyString("video-aspect-override", ratio);
        }
    }

    public string GetAspectRatio()
    {
        var keep = _mpv.GetPropertyFlag("keepaspect") ?? true;
        if (!keep) return "stretch";
        var aspect = _mpv.GetPropertyString("video-aspect-override");
        return string.IsNullOrWhiteSpace(aspect) || aspect == "no" || aspect == "-1" ? "auto" : aspect;
    }

    public void SetRotation(int degrees) => _mpv.SetPropertyInt64("video-rotate", degrees % 360);
    public int GetRotation() => (int)(_mpv.GetPropertyInt64("video-rotate") ?? 0);

    public void SetHorizontalFlip(bool flip) => _mpv.SetPropertyFlag("video-hflip", flip);
    public bool GetHorizontalFlip() => _mpv.GetPropertyFlag("video-hflip") ?? false;

    public void SetVerticalFlip(bool flip) => _mpv.SetPropertyFlag("video-vflip", flip);
    public bool GetVerticalFlip() => _mpv.GetPropertyFlag("video-vflip") ?? false;

    public void SetAudioDelay(double seconds) => _mpv.SetPropertyDouble("audio-delay", seconds);
    public double GetAudioDelay() => _mpv.GetPropertyDouble("audio-delay") ?? 0;

    public double AdjustAudioDelay(double delta)
    {
        var next = Math.Round(GetAudioDelay() + delta, 2);
        SetAudioDelay(next);
        _mpv.SetPropertyInt64("osd-level", 1);
        _mpv.TryCommand("show-text", $"🔊 音频同步: {(next >= 0 ? "+" : "")}{next:F2} 秒", "1500");
        return next;
    }

    public void SetSubtitleDelay(double seconds) => _mpv.SetPropertyDouble("sub-delay", seconds);
    public double GetSubtitleDelay() => _mpv.GetPropertyDouble("sub-delay") ?? 0;

    public double AdjustSubtitleDelay(double delta)
    {
        var next = Math.Round(GetSubtitleDelay() + delta, 2);
        SetSubtitleDelay(next);
        _mpv.SetPropertyInt64("osd-level", 1);
        _mpv.TryCommand("show-text", $"💬 字幕同步: {(next >= 0 ? "+" : "")}{next:F2} 秒", "1500");
        return next;
    }

    public void StepFrame(bool forward) => _mpv.Command(forward ? "frame-step" : "frame-back-step");

    public void AddSubtitleFile(string path, bool notify = true)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        ReplaceExternalSubtitle(path);
        if (notify)
        {
            _mpv.SetPropertyInt64("osd-level", 1);
            _mpv.TryCommand("show-text", $"💬 已载入字幕: {Path.GetFileName(path)}", "2000");
        }
    }

    /// <summary>
    /// Adds or replaces an external subtitle file and selects it.
    /// <c>sub-reload</c> is unreliable while the file is being rewritten, so the
    /// previous track with the same path is removed first.
    /// </summary>
    public void ReplaceExternalSubtitle(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            foreach (var track in GetTracks())
            {
                if (track.Type != "sub" || track.Id <= 0) continue;
                if (string.IsNullOrWhiteSpace(track.ExternalFilename)) continue;
                if (!string.Equals(track.ExternalFilename, path, StringComparison.OrdinalIgnoreCase))
                    continue;
                _mpv.TryCommand("sub-remove", track.Id.ToString());
            }
        }
        catch
        {
        }
        _mpv.Command("sub-add", path, "select");
        foreach (var track in GetTracks())
        {
            if (track.Type != "sub" || track.Id <= 0) continue;
            if (!string.Equals(track.ExternalFilename, path, StringComparison.OrdinalIgnoreCase))
                continue;
            SetSubtitleTrack(track.Id);
            break;
        }
    }

    /// <summary>True when a text (not PGS/DVD image) subtitle track is present.</summary>
    public bool HasTextSubtitles()
    {
        var count = _mpv.GetPropertyInt64("track-list/count") ?? 0;
        for (var i = 0; i < count; i++)
        {
            var type = _mpv.GetPropertyString($"track-list/{i}/type") ?? string.Empty;
            if (type != "sub") continue;
            var codec = (_mpv.GetPropertyString($"track-list/{i}/codec") ?? string.Empty).ToLowerInvariant();
            if (codec.Length == 0) return true;
            if (codec.Contains("pgs") || codec.Contains("dvd") || codec.Contains("dvb") || codec.Contains("xsub") ||
                codec.Contains("hdmv_pgs"))
                continue;
            return true;
        }
        return false;
    }

    public string? TakeScreenshot(string? targetDirectory = null)
    {
        try
        {
            var dir = targetDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "QQPlayer");
            Directory.CreateDirectory(dir);
            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            var fileName = $"Screenshot_{timestamp}.png";
            var fullPath = Path.Combine(dir, fileName);
            _mpv.Command("screenshot-to-file", fullPath, "video");
            _mpv.SetPropertyInt64("osd-level", 1);
            _mpv.TryCommand("show-text", $"📷 已保存截图至图片库: {fileName}", "2000");
            return fullPath;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to take screenshot");
            return null;
        }
    }

    public MediaDetails GetMediaDetails()
    {
        var w = GetVideoWidth();
        var h = GetVideoHeight();
        var fps = GetSourceFps();
        var vCodec = _mpv.GetPropertyString("video-codec") ?? _mpv.GetPropertyString("video-format") ?? "未知";
        var aCodec = _mpv.GetPropertyString("audio-codec") ?? _mpv.GetPropertyString("audio-format") ?? "未知";
        var hwdec = _mpv.GetPropertyString("hwdec-current") ?? "no";
        var bitrate = _mpv.GetPropertyInt64("video-bitrate") ?? 0;
        var audioBitrate = _mpv.GetPropertyInt64("audio-bitrate") ?? 0;
        var fileFormat = _mpv.GetPropertyString("file-format") ?? "";
        var duration = Duration ?? 0;
        return new MediaDetails(w, h, fps, vCodec, aCodec, hwdec, bitrate, audioBitrate, fileFormat, duration);
    }

    public MpvInstance Instance => _mpv;

    public void Dispose()
    {
        StopStatsHudTimer();
        System.Threading.Timer? seekTimer;
        lock (_seekLock)
        {
            seekTimer = _seekTimer;
            _seekTimer = null;
        }
        seekTimer?.Dispose();
        _mpv.Unobserve(_obsTimePos);
        _mpv.Unobserve(_obsDuration);
        _mpv.Unobserve(_obsPause);
        _mpv.Unobserve(_obsEof);
        _mpv.Unobserve(_obsSubText);
        _mpv.Unobserve(_obsSeeking);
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

public sealed record MediaDetails(
    int Width,
    int Height,
    double Fps,
    string VideoCodec,
    string AudioCodec,
    string HardwareDecoder,
    long VideoBitrate,
    long AudioBitrate,
    string FileFormat,
    double Duration);

