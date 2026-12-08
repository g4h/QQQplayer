using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QQPlayer.Playback;
using Whisper.net;

namespace QQPlayer.App.Services;

/// <summary>Downloads a Whisper GGML model, transcribes audio to a sidecar SRT (English / Japanese).</summary>
public sealed class SubtitleAsrService : IDisposable
{
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _extractGate = new(2, 2);
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private readonly object _loadGate = new();
    private readonly object _ctsLock = new();
    private CancellationTokenSource _lifecycleCts = new();
    private WhisperFactory? _factory;
    private string? _loadedId;
    private string? _loadedPath;
    private bool _deferredUnload;
    private bool _disposed;
    private readonly object _cueGate = new();
    private string? _liveMedia;
    private string? _liveModel;
    private string? _detectedLang;
    private readonly List<AsrCue> _liveCues = new();
    private readonly HashSet<int> _liveDone = new();
    private readonly HashSet<int> _liveBusy = new();

    public const double LiveWindowSeconds = 8;
    public const double LiveHopSeconds = 6;
    /// <summary>Recognize the current window plus this many windows ahead (~30s).</summary>
    public const int LiveLookaheadWindows = 5;

    public readonly record struct AsrCue(double Start, double End, string Text);

    public SubtitleAsrService(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    public string Status { get; private set; } = "未启用";
    public bool LastDownloadDeclined { get; private set; }
    public event Action? StatusChanged;
    public event Action? CuesChanged;
    public event Action<string>? LiveSrtUpdated;
    public Func<SubtitleLlmOption, CancellationToken, Task<bool?>>? ConfirmDownloadAsync { get; set; }

    public string DescribeAvailability(string modelId)
    {
        var option = WhisperAsrCatalog.Find(modelId);
        var path = WhisperAsrCatalog.FindInstalled(modelId);
        if (path is not null)
            return "已安装 " + (option?.DisplayName ?? modelId);
        var size = option is null ? "" : SubtitleModelDownloader.FormatSizeMb(option.ApproxMb);
        return string.IsNullOrEmpty(size)
            ? "未安装，识别时将确认并下载"
            : $"未安装，识别时将确认并下载约 {size}";
    }

    public string CachePathFor(string mediaPath, string modelId)
    {
        var key = mediaPath.Trim() + "\n" + (WhisperAsrCatalog.Find(modelId)?.Id ?? modelId);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Qplayer", "asr-subs");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, hash + ".srt");
    }

    public static int LiveWindowIndex(double seconds) =>
        Math.Max(0, (int)(seconds / LiveHopSeconds));

    public void ResetLive(string? mediaPath = null)
    {
        lock (_cueGate)
        {
            _liveCues.Clear();
            _liveDone.Clear();
            _liveBusy.Clear();
            _liveMedia = mediaPath;
            _liveModel = null;
            _detectedLang = null;
        }
    }

    public string? GetLiveTextAt(double seconds)
    {
        lock (_cueGate)
        {
            AsrCue? overlap = null;
            AsrCue? latest = null;
            foreach (var cue in _liveCues)
            {
                if (string.IsNullOrWhiteSpace(cue.Text)) continue;
                if (latest is null || cue.Start >= latest.Value.Start)
                    latest = cue;
                if (seconds + 0.25 >= cue.Start && seconds <= cue.End + 1.5)
                {
                    if (overlap is null || cue.Start >= overlap.Value.Start)
                        overlap = cue;
                }
            }
            if (overlap is not null)
                return overlap.Value.Text;
            // Recognition lags playback; keep the last line on screen instead of a status spinner.
            if (latest is not null && seconds <= latest.Value.End + 24)
                return latest.Value.Text;
            return latest?.Text;
        }
    }

    public IReadOnlyList<string> GetLiveUpcoming(double seconds, int count)
    {
        if (count <= 0) return Array.Empty<string>();
        lock (_cueGate)
        {
            var list = new List<string>(count);
            foreach (var cue in _liveCues.OrderBy(c => c.Start))
            {
                if (string.IsNullOrWhiteSpace(cue.Text) || cue.Text.StartsWith("🎤", StringComparison.Ordinal))
                    continue;
                if (cue.End < seconds - 0.15) continue;
                if (list.Exists(x => string.Equals(x, cue.Text, StringComparison.Ordinal)))
                    continue;
                list.Add(cue.Text);
                if (list.Count >= count) break;
            }
            return list;
        }
    }

    public bool IsLiveWindowReady(int index)
    {
        lock (_cueGate)
            return _liveDone.Contains(index);
    }

    public async Task EnsureLiveWindowAsync(
        string mediaPath,
        string modelId,
        int windowIndex,
        IEnumerable<string>? httpHeaders,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(mediaPath) || windowIndex < 0)
            return;

        lock (_cueGate)
        {
            if (!string.Equals(_liveMedia, mediaPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_liveModel, modelId, StringComparison.OrdinalIgnoreCase))
            {
                _liveCues.Clear();
                _liveDone.Clear();
                _liveBusy.Clear();
                _liveMedia = mediaPath;
                _liveModel = modelId;
            }
            if (_liveDone.Contains(windowIndex) || !_liveBusy.Add(windowIndex))
                return;
        }

        var start = windowIndex * LiveHopSeconds;
        var end = start + LiveWindowSeconds;
        var wav = Path.Combine(Path.GetTempPath(), "qplayer-asr-w-" + Guid.NewGuid().ToString("N") + ".wav");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, GetLifecycleToken());
        var token = linked.Token;
        try
        {
            var modelPath = await EnsureModelAsync(modelId, progress: null, token).ConfigureAwait(false);
            if (modelPath is null)
            {
                if (string.IsNullOrWhiteSpace(Status) || Status == "未启用")
                    SetStatus("未找到语音识别模型");
                return;
            }

            SetStatus("正在提取当前片段…");
            await _extractGate.WaitAsync(token).ConfigureAwait(false);
            bool extracted;
            try
            {
                extracted = await Task.Run(
                    () => MpvAudioExtractor.ExtractWav16kMono(
                        mediaPath, wav, httpHeaders, _logger, token, start, end),
                    token).ConfigureAwait(false);
            }
            finally
            {
                _extractGate.Release();
            }
            if (!extracted)
            {
                SetStatus("提取音轨失败，稍后重试");
                _logger.LogWarning("Live ASR extract failed for window {Index}", windowIndex);
                try { await Task.Delay(1500, token).ConfigureAwait(false); } catch { }
                return;
            }

            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                SetStatus("正在识别当前片段…");
                var langLocked = IsLockableLang(_detectedLang);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var cues = await RecognizeWindowAsync(modelPath, modelId, wav, start, token).ConfigureAwait(false);
                _logger.LogInformation(
                    "Live ASR window {Index} done in {Ms}ms, {Count} cues, lang={Lang}",
                    windowIndex, sw.ElapsedMilliseconds, cues.Count, _detectedLang ?? "auto");
                lock (_cueGate)
                {
                    if (!string.Equals(_liveMedia, mediaPath, StringComparison.OrdinalIgnoreCase))
                        return;
                    foreach (var cue in cues)
                    {
                        if (string.IsNullOrWhiteSpace(cue.Text)) continue;
                        _liveCues.Add(cue);
                    }
                    _liveDone.Add(windowIndex);
                }
                if (cues.Count > 0)
                {
                    CuesChanged?.Invoke();
                    PublishLiveSrt();
                }
                else if (langLocked)
                    _detectedLang = null;
                SetStatus(cues.Count > 0 ? "正在跟播识别…" : "当前片段无对白");
            }
            finally
            {
                lock (_loadGate)
                {
                    if (_deferredUnload)
                    {
                        _deferredUnload = false;
                        DisposeFactory_NoLock();
                    }
                }
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Live ASR window {Index} failed", windowIndex);
            SetStatus("跟播识别失败：" + ex.Message);
        }
        finally
        {
            lock (_cueGate) _liveBusy.Remove(windowIndex);
            try { if (File.Exists(wav)) File.Delete(wav); } catch { }
        }
    }

    public bool TryGetCachedSrt(string mediaPath, string modelId, out string srtPath)
    {
        srtPath = CachePathFor(mediaPath, modelId);
        try
        {
            return File.Exists(srtPath) && new FileInfo(srtPath).Length > 16;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> TranscribeAsync(
        string mediaPath,
        string modelId,
        IEnumerable<string>? httpHeaders,
        Action<string>? progress,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(mediaPath))
            return null;

        if (TryGetCachedSrt(mediaPath, modelId, out var cached) && File.Exists(cached))
        {
            SetStatus("已有识别字幕缓存");
            progress?.Invoke(Status);
            return cached;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, GetLifecycleToken());
        var token = linked.Token;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        _lastReportedPercent = -1;
        var wav = Path.Combine(Path.GetTempPath(), "qplayer-asr-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            var modelPath = await EnsureModelAsync(modelId, progress, token).ConfigureAwait(false);
            if (modelPath is null)
                return null;

            ReportPercent(progress, 0, "正在提取音轨");
            var extracted = await Task.Run(
                () => MpvAudioExtractor.ExtractWav16kMono(
                    mediaPath, wav, httpHeaders, _logger, token, 0, 0,
                    (pos, dur) =>
                    {
                        var pct = dur > 0 ? (int)Math.Clamp(22.0 * pos / dur, 0, 22) : 0;
                        ReportPercent(progress, pct, "正在提取音轨");
                    }),
                token).ConfigureAwait(false);
            if (!extracted)
            {
                SetStatus("提取音轨失败");
                progress?.Invoke(Status);
                return null;
            }

            ReportPercent(progress, 22, "正在识别字幕");
            var srtPath = CachePathFor(mediaPath, modelId);
            await RecognizeToSrtAsync(modelPath, modelId, wav, srtPath, progress, token).ConfigureAwait(false);

            if (!File.Exists(srtPath) || new FileInfo(srtPath).Length < 16)
            {
                SetStatus("未识别到对白");
                progress?.Invoke(Status);
                return null;
            }

            ReportPercent(progress, 100, "识别完成");
            return srtPath;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus("已取消识别");
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ASR failed for {Path}", mediaPath);
            SetStatus("识别失败：" + ex.Message);
            progress?.Invoke(Status);
            return null;
        }
        finally
        {
            try { if (File.Exists(wav)) File.Delete(wav); } catch { }
            lock (_loadGate)
            {
                if (_deferredUnload)
                {
                    _deferredUnload = false;
                    DisposeFactory_NoLock();
                }
            }
            _gate.Release();
        }
    }

    private CancellationToken GetLifecycleToken()
    {
        lock (_ctsLock)
            return _lifecycleCts.Token;
    }

    private void DisposeFactory_NoLock()
    {
        try { _factory?.Dispose(); } catch { }
        _factory = null;
        _loadedId = null;
        _loadedPath = null;
    }

    public void Unload() => UnloadCore();

    private bool UnloadCore()
    {
        CancellationTokenSource oldCts;
        lock (_ctsLock)
        {
            oldCts = _lifecycleCts;
            try { oldCts.Cancel(); } catch { }
        }
        ResetLive();

        var held = false;
        try { held = _gate.Wait(TimeSpan.FromSeconds(3)); } catch { }
        if (held)
        {
            try
            {
                lock (_loadGate)
                {
                    _deferredUnload = false;
                    DisposeFactory_NoLock();
                }
            }
            finally
            {
                try { _gate.Release(); } catch { }
            }
        }
        else
        {
            lock (_loadGate)
            {
                _deferredUnload = true;
            }
        }

        if (!_disposed)
        {
            lock (_ctsLock)
            {
                _lifecycleCts = new CancellationTokenSource();
            }
        }
        if (held)
        {
            try { oldCts.Dispose(); } catch { }
        }

        SetStatus("未启用");
        return held;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var clean = UnloadCore();
        if (clean)
        {
            try { _gate.Dispose(); } catch { }
        }

        var extractAcquired = 0;
        for (var i = 0; i < 2; i++)
        {
            try
            {
                if (_extractGate.Wait(TimeSpan.FromSeconds(1)))
                    extractAcquired++;
                else
                    break;
            }
            catch
            {
                break;
            }
        }
        if (extractAcquired == 2)
        {
            try { _extractGate.Dispose(); } catch { }
        }

        var ensureClean = false;
        try { ensureClean = _ensureGate.Wait(TimeSpan.FromSeconds(1)); } catch { }
        if (ensureClean)
        {
            try { _ensureGate.Release(); } catch { }
            try { _ensureGate.Dispose(); } catch { }
        }
    }

    public Task<string?> EnsureModelReadyAsync(string modelId, CancellationToken ct = default)
    {
        LastDownloadDeclined = false;
        return EnsureModelAsync(modelId, progress: null, ct);
    }

    private async Task<string?> EnsureModelAsync(string modelId, Action<string>? progress, CancellationToken ct)
    {
        var option = WhisperAsrCatalog.Find(modelId) ?? throw new InvalidOperationException("未知识别模型");
        var path = WhisperAsrCatalog.FindInstalled(option.Id);
        if (path is not null)
            return path;

        await _ensureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            path = WhisperAsrCatalog.FindInstalled(option.Id);
            if (path is not null)
                return path;

            LastDownloadDeclined = false;
            SubtitleModelDownloader.EnsureDiskSpace(WhisperAsrCatalog.ExpectedFolder(option.Id), option);
            if (ConfirmDownloadAsync is not null)
            {
                var accepted = await ConfirmDownloadAsync(option, ct).ConfigureAwait(false);
                if (accepted is not true)
                {
                    LastDownloadDeclined = accepted == false;
                    SetStatus(accepted is null ? "等待界面就绪…" : "已取消下载");
                    progress?.Invoke(Status);
                    return null;
                }
            }

            SetStatus($"正在下载 {option.DisplayName}…");
            progress?.Invoke(Status);
            path = await SubtitleModelDownloader.DownloadAsync(option, msg =>
            {
                SetStatus(msg);
                progress?.Invoke(msg);
            }, ct).ConfigureAwait(false);
            return path;
        }
        finally
        {
            try { _ensureGate.Release(); } catch { }
        }
    }

    private async Task RecognizeToSrtAsync(
        string modelPath,
        string modelId,
        string wavPath,
        string srtPath,
        Action<string>? progress,
        CancellationToken ct)
    {
        var wavDuration = EstimateWavDurationSeconds(wavPath);
        var cues = await RecognizeSegmentsAsync(
                modelPath, modelId, wavPath, offsetSeconds: 0,
                threads: Math.Clamp(Environment.ProcessorCount - 1, 2, 8),
                onSegment: end =>
                {
                    var frac = wavDuration > 0 ? end.TotalSeconds / wavDuration : 0;
                    var pct = 22 + (int)Math.Clamp(77.0 * frac, 0, 77);
                    ReportPercent(progress, pct, "正在识别字幕");
                },
                ct)
            .ConfigureAwait(false);

        var sb = new StringBuilder();
        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            sb.Append(i + 1).Append('\n');
            sb.Append(FormatSrtTime(cue.Start)).Append(" --> ").Append(FormatSrtTime(cue.End)).Append('\n');
            sb.Append(cue.Text).Append("\n\n");
        }

        var tmp = srtPath + ".tmp";
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, srtPath, overwrite: true);
    }

    private async Task<List<AsrCue>> RecognizeWindowAsync(
        string modelPath,
        string modelId,
        string wavPath,
        double offsetSeconds,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var segments = await RecognizeSegmentsAsync(
                modelPath, modelId, wavPath, offsetSeconds,
                threads: Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                live: true,
                onSegment: null, timeout.Token).ConfigureAwait(false);
            return segments.Select(s => new AsrCue(s.Start.TotalSeconds, s.End.TotalSeconds, s.Text)).ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Live ASR window timed out at {Offset}s", offsetSeconds);
            SetStatus("识别超时，跳过本段");
            return new List<AsrCue>();
        }
    }

    private async Task<List<(TimeSpan Start, TimeSpan End, string Text)>> RecognizeSegmentsAsync(
        string modelPath,
        string modelId,
        string wavPath,
        double offsetSeconds,
        int threads,
        Action<TimeSpan>? onSegment,
        CancellationToken ct) =>
        await RecognizeSegmentsAsync(modelPath, modelId, wavPath, offsetSeconds, threads, live: false, onSegment, ct)
            .ConfigureAwait(false);

    private async Task<List<(TimeSpan Start, TimeSpan End, string Text)>> RecognizeSegmentsAsync(
        string modelPath,
        string modelId,
        string wavPath,
        double offsetSeconds,
        int threads,
        bool live,
        Action<TimeSpan>? onSegment,
        CancellationToken ct)
    {
        var factory = GetFactory(modelId, modelPath);
        var samples = LoadWavPcmFloats(wavPath);
        if (samples.Length < 16000)
            return new List<(TimeSpan Start, TimeSpan End, string Text)>();

        var builder = factory.CreateBuilder().WithThreads(threads);
        if (live)
        {
            builder.WithNoContext();
            builder.WithNoSpeechThreshold(0.85f);
        }
        if (!live && _detectedLang is { Length: > 0 } locked && IsLockableLang(locked))
            builder.WithLanguage(locked);
        else
            builder.WithLanguageDetection();
        if (live)
            builder.WithProgressHandler(p => SetStatus($"正在识别当前片段 {p}%"));
        var processor = builder.Build();
        try
        {
            var cues = new List<(TimeSpan Start, TimeSpan End, string Text)>();
            var offset = TimeSpan.FromSeconds(Math.Max(0, offsetSeconds));
            await foreach (var segment in processor.ProcessAsync(samples, ct).ConfigureAwait(false))
            {
                var text = CleanAsrText(segment.Text);
                if (text.Length == 0) continue;
                if (IsLockableLang(segment.Language))
                    _detectedLang = segment.Language;
                var end = segment.End + offset;
                cues.Add((segment.Start + offset, end, text));
                onSegment?.Invoke(end);
            }
            return cues;
        }
        finally
        {
            try { await processor.DisposeAsync().ConfigureAwait(false); }
            catch { try { processor.Dispose(); } catch { } }
        }
    }

    private static bool IsLockableLang(string? lang)
    {
        lang = lang?.Trim().ToLowerInvariant();
        return lang is "ja" or "jp" or "en" or "zh" or "yue";
    }

    private void PublishLiveSrt()
    {
        string path;
        List<AsrCue> snapshot;
        lock (_cueGate)
        {
            if (_liveCues.Count == 0 || string.IsNullOrWhiteSpace(_liveMedia))
                return;
            snapshot = _liveCues.ToList();
            path = LiveSrtPathFor(_liveMedia);
        }
        try
        {
            var ordered = snapshot.OrderBy(c => c.Start).ToList();
            var sb = new StringBuilder();
            for (var i = 0; i < ordered.Count; i++)
            {
                var cue = ordered[i];
                var end = Math.Max(cue.End, cue.Start + 2.5) + 0.8;
                sb.Append(i + 1).Append('\n');
                sb.Append(FormatSrtTime(TimeSpan.FromSeconds(cue.Start))).Append(" --> ");
                sb.Append(FormatSrtTime(TimeSpan.FromSeconds(end))).Append('\n');
                sb.Append(cue.Text).Append("\n\n");
            }
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
            LiveSrtUpdated?.Invoke(path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to publish live ASR SRT");
        }
    }

    private static string LiveSrtPathFor(string mediaPath)
    {
        var key = "live\n" + mediaPath.Trim();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Qplayer", "asr-subs");
        return Path.Combine(dir, "live-" + hash + ".srt");
    }

    private WhisperFactory GetFactory(string modelId, string modelPath)
    {
        lock (_loadGate)
        {
            if (_factory is not null && _loadedId == modelId && _loadedPath == modelPath)
                return _factory;
            if (!File.Exists(modelPath) || Directory.Exists(modelPath))
                throw new InvalidOperationException("识别模型文件无效");
            NativeRuntimeCheck.EnsureVcRedistInstalled("语音识别");
            NativeRuntimeCheck.EnsureWhisperCpuSupported();
            SetStatus("正在加载识别模型…");
            _deferredUnload = false;
            try { _factory?.Dispose(); } catch { }
            _factory = WhisperFactory.FromPath(modelPath);
            _loadedId = modelId;
            _loadedPath = modelPath;
            return _factory;
        }
    }

    private static string DescribeLang(string lang) => lang.ToLowerInvariant() switch
    {
        "ja" or "jp" => "日语",
        "en" => "英语",
        "zh" or "yue" => "中文",
        "ko" => "韩语",
        _ => lang
    };

    private static string CleanAsrText(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;
        if (text.StartsWith("[", StringComparison.Ordinal) && text.EndsWith("]", StringComparison.Ordinal))
            return string.Empty;
        if (text.StartsWith("(", StringComparison.Ordinal) && text.EndsWith(")", StringComparison.Ordinal))
            return string.Empty;
        if (text.StartsWith("（", StringComparison.Ordinal) && text.EndsWith("）", StringComparison.Ordinal))
            return string.Empty;
        if (text is "♪" or "♫" or "..." or "…" or "Thank you." or "Thanks for watching.")
            return string.Empty;
        return text;
    }

    private static float[] LoadWavPcmFloats(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "RIFF")
            throw new InvalidDataException("不是 WAV");
        br.ReadInt32();
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "WAVE")
            throw new InvalidDataException("不是 WAV");

        short channels = 1, bits = 16;
        var rate = 16000;
        byte[]? data = null;
        while (fs.Position + 8 <= fs.Length)
        {
            var id = Encoding.ASCII.GetString(br.ReadBytes(4));
            var size = br.ReadInt32();
            if (size < 0 || fs.Position + size > fs.Length) break;
            if (id == "fmt ")
            {
                br.ReadUInt16();
                channels = br.ReadInt16();
                rate = br.ReadInt32();
                br.ReadInt32();
                br.ReadInt16();
                bits = br.ReadInt16();
                var remain = size - 16;
                if (remain > 0) fs.Position += remain;
            }
            else if (id == "data")
            {
                data = br.ReadBytes(size);
                break;
            }
            else
            {
                fs.Position += size + (size & 1);
            }
        }

        if (data is null || data.Length < 2)
            throw new InvalidDataException("WAV 没有音频数据");
        if (bits != 16)
            throw new InvalidDataException("需要 16-bit PCM");
        if (channels < 1) channels = 1;

        var frameSize = 2 * channels;
        var frames = data.Length / frameSize;
        var samples = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            var acc = 0;
            for (var c = 0; c < channels; c++)
            {
                var off = i * frameSize + c * 2;
                acc += (short)(data[off] | (data[off + 1] << 8));
            }
            samples[i] = acc / (32768f * channels);
        }

        if (rate != 16000 && rate > 0)
            samples = ResampleTo16k(samples, rate);
        return samples;
    }

    private static float[] ResampleTo16k(float[] input, int fromRate)
    {
        if (fromRate == 16000) return input;
        var ratio = fromRate / 16000.0;
        var n = Math.Max(1, (int)(input.Length / ratio));
        var output = new float[n];
        for (var i = 0; i < n; i++)
        {
            var src = i * ratio;
            var i0 = (int)src;
            var i1 = Math.Min(i0 + 1, input.Length - 1);
            var t = (float)(src - i0);
            output[i] = input[i0] * (1 - t) + input[i1] * t;
        }
        return output;
    }

    private void SetStatus(string status)
    {
        Status = status;
        StatusChanged?.Invoke();
    }

    private int _lastReportedPercent = -1;
    private DateTime _lastPercentAt;

    private void ReportPercent(Action<string>? progress, int percent, string phase)
    {
        percent = Math.Clamp(percent, 0, 100);
        if (percent < 100 && percent == _lastReportedPercent &&
            (DateTime.UtcNow - _lastPercentAt).TotalMilliseconds < 300)
            return;
        _lastReportedPercent = percent;
        _lastPercentAt = DateTime.UtcNow;
        SetStatus($"{phase} {percent}%");
        progress?.Invoke(Status);
    }

    private static double EstimateWavDurationSeconds(string path)
    {
        try
        {
            var length = new FileInfo(path).Length;
            if (length <= 44) return 0;
            return (length - 44) / 32000.0;
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatSrtTime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return string.Format(CultureInfo.InvariantCulture,
            "{0:00}:{1:00}:{2:00},{3:000}",
            (int)t.TotalHours, t.Minutes, t.Seconds, t.Milliseconds);
    }
}
