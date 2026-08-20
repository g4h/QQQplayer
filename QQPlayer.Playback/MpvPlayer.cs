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
        if (_state is PlaybackState.Playing or PlaybackState.Paused)
            _mpv.Command("stop");
        _pendingSeek = startPosition is > 0 ? startPosition : null;
        _endedFired = false;
        _logger?.LogInformation("Loading file: {File} (resume: {Start}s)", filePath, startPosition ?? 0);
        try
        {
            _mpv.SetPropertyFlag("pause", false);
            _mpv.Command("loadfile", filePath, "replace");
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

    public void Seek(double seconds) =>
        _mpv.Command("seek", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "absolute");

    public void SeekRelative(double seconds) =>
        _mpv.Command("seek", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "relative");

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
        => SetEnhanceFilterChain(null, upscale, hdr);

    public bool SetUpscale(bool enabled) => SetVideoEnhancements(enabled, hdr: false);

    /// <summary>
    /// Mounts or unmounts a VapourSynth filter script for RIFE TensorRT or NVOF interpolation.
    /// </summary>
    public bool SetVapourSynthFilter(bool enabled, string? scriptPath, int bufferedFrames = 3, int concurrentFrames = 1)
        => SetEnhanceFilterChain(enabled ? scriptPath : null, upscale: false, hdr: false, bufferedFrames, concurrentFrames);

    /// <summary>
    /// Atomically replaces the vf chain. Interpolation (VapourSynth) runs first at native
    /// resolution, then RTX VSR / HDR via d3d11vpp. One <c>vf set</c> avoids tearing down
    /// one NVIDIA filter while the other is still live.
    /// </summary>
    public bool SetEnhanceFilterChain(
        string? vapoursynthScript,
        bool upscale,
        bool hdr,
        int bufferedFrames = 3,
        int concurrentFrames = 1)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(vapoursynthScript) && File.Exists(vapoursynthScript))
        {
            var path = vapoursynthScript.Replace('\\', '/');
            parts.Add($"@rife_filter:vapoursynth=file=\"{path}\":buffered-frames={bufferedFrames}:concurrent-frames={concurrentFrames}");
        }

        if (upscale || hdr)
        {
            var scale = upscale ? "2" : "1";
            var fmt = hdr ? ":format=rgba16f" : string.Empty;
            parts.Add($"d3d11vpp=scale={scale}:scaling-mode=nvidia{fmt}");
        }

        var spec = string.Join(",", parts);
        int err;
        if (string.IsNullOrEmpty(spec))
        {
            err = _mpv.TryCommand("vf", "clr", "");
        }
        else if (parts.Exists(p => p.Contains("vapoursynth", StringComparison.OrdinalIgnoreCase)))
        {
            // VapourSynth + TensorRT init can take a long time (DLL search / engine compile).
            // Never do that as a synchronous mpv_command on the UI thread.
            err = _mpv.TryCommandAsync("vf", "set", spec);
        }
        else
        {
            err = _mpv.TryCommand("vf", "set", spec);
        }
        var ok = err >= 0;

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

        return ok;
    }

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

        var interpMode = "已关闭";
        var vfFps = actualFilterFps;

        if (StatsInterpolationInfoProvider is not null)
        {
            var (desc, computedFps) = StatsInterpolationInfoProvider();
            interpMode = desc;
            // Prefer the real graph fps; theoretical 2× hid silent pass-through at 30fps.
            vfFps = actualFilterFps > 0 ? actualFilterFps : computedFps;
        }

        var sb = new StringBuilder();
        sb.AppendLine("━━━━━━━━ 🎬 视频实时性能信息 (OSD) ━━━━━━━━");
        sb.AppendLine($"• 原始源帧率 (Source FPS):  {srcFps:F3} fps");
        sb.AppendLine($"• 滤镜输出帧率 (Filter FPS):  {vfFps:F3} fps");
        sb.AppendLine($"• 渲染刷新率 (Display FPS): {outFps:F3} fps");
        sb.AppendLine($"• 运动插帧状态:             {interpMode}");
        sb.AppendLine($"• 视频分辨率 (Resolution):  {w} × {h} ({codec.ToUpperInvariant()})");
        sb.AppendLine($"• 硬件解码 (Decoder):       {(hwdec == "no" ? "纯软件解码 (CPU)" : $"{hwdec.ToUpperInvariant()} (GPU加速)")}");
        sb.AppendLine($"• 丢帧统计 (Dropped):       {dropped} 帧");
        sb.AppendLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
        sb.AppendLine("※ 再次按 Shift+I 查看 mpv 全屏诊断页，再按关闭");

        _mpv.SetPropertyInt64("osd-level", 1);
        _mpv.TryCommand("show-text", sb.ToString(), "2500");
    }

    public MpvInstance Instance => _mpv;

    public void Dispose()
    {
        StopStatsHudTimer();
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
