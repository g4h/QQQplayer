using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QQPlayer.Core.Services;

namespace QQPlayer.App.Services;

/// <summary>Loads a local GGUF or Opus-MT model and translates English subtitle lines to Simplified Chinese.</summary>
public sealed class SubtitleTranslationService : IDisposable
{
    private static readonly Regex ThinkBlock = new(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SpecialTokens = new(@"<\|[^>]+\|>", RegexOptions.Compiled);

    private readonly ILogger _logger;
    private readonly SemaphoreSlim _inferGate = new(1, 1);
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<string?>> _inflight = new(StringComparer.Ordinal);
    private CancellationTokenSource _lifecycleCts = new();

    private readonly object _loadGate = new();
    private string? _loadedId;
    private string? _loadedPath;
    private LLamaWeights? _weights;
    private ModelParams? _modelParams;
    private StatelessExecutor? _executor;
    private OpusMtTranslationEngine? _opusEngine;
    private bool _disposed;
    private static int _nativeConfigured;
    private static string _lastLlamaLog = string.Empty;

    public SubtitleTranslationService(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    public string Status { get; private set; } = "未启用";
    public bool IsModelReady { get; private set; }
    public bool LastPrepareCancelled { get; private set; }
    public event Action? StatusChanged;

    /// <summary>Optional UI prompt before downloading a missing GGUF. Return false to cancel.</summary>
    public Func<SubtitleLlmOption, CancellationToken, Task<bool>>? ConfirmDownloadAsync { get; set; }

    public string DescribeAvailability(string modelId)
    {
        var option = SubtitleLlmCatalog.Find(modelId);
        var path = SubtitleLlmCatalog.FindInstalled(modelId);
        if (path is not null)
        {
            if (option is { IsGguf: false })
                return "已安装 " + (option.DisplayName);
            return "已找到 " + Path.GetFileName(path);
        }
        var size = option is null ? "" : SubtitleModelDownloader.FormatSizeMb(option.ApproxMb);
        return string.IsNullOrEmpty(size)
            ? "未安装，开启翻译后将自动下载"
            : $"未安装，开启翻译后将确认并下载约 {size}";
    }

    public async Task EnsureReadyAsync(string modelId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _ensureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifecycleCts.Token);
            var token = linked.Token;
            LastPrepareCancelled = false;
            var option = SubtitleLlmCatalog.Find(modelId) ?? throw new InvalidOperationException("未知模型");
            var path = SubtitleLlmCatalog.FindInstalled(option.Id);
            if (path is null)
            {
                SubtitleModelDownloader.EnsureDiskSpace(SubtitleLlmCatalog.ExpectedFolder(option.Id), option);
                if (ConfirmDownloadAsync is not null)
                {
                    var accepted = await ConfirmDownloadAsync(option, token).ConfigureAwait(false);
                    if (!accepted)
                    {
                        LastPrepareCancelled = true;
                        SetStatus("已取消下载", ready: false);
                        return;
                    }
                }
                SetStatus($"正在下载 {option.DisplayName}（约 {SubtitleModelDownloader.FormatSizeMb(option.ApproxMb)}）…", ready: false);
                path = await SubtitleModelDownloader.DownloadAsync(option, msg => SetStatus(msg, ready: false), token)
                    .ConfigureAwait(false);
            }

            lock (_loadGate)
            {
                var already = _loadedId == option.Id && _loadedPath == path
                    && (option.IsGguf ? _executor is not null : _opusEngine is not null);
                if (already)
                {
                    SetStatus("已就绪 · " + option.DisplayName, ready: true);
                    return;
                }
            }

            SetStatus("正在加载 " + option.DisplayName + "…", ready: false);
            await Task.Run(() => LoadModel(option.Id, path), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetStatus("已取消", ready: false);
            throw;
        }
        catch (Exception ex)
        {
            SetStatus("下载或加载失败：" + ex.Message, ready: false);
            _logger.LogWarning(ex, "Failed to prepare subtitle model {Model}", modelId);
        }
        finally
        {
            _ensureGate.Release();
        }
    }

    public async Task<string?> TranslateAsync(string sourceText, string modelId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ShouldTranslate(sourceText, out var cleaned))
            return null;

        var cacheKey = modelId + "\n" + cleaned;
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inflight = _inflight.GetOrAdd(cacheKey, tcs.Task);
        if (!ReferenceEquals(inflight, tcs.Task))
            return await inflight.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var result = await TranslateCoreAsync(cleaned, modelId, cacheKey).ConfigureAwait(false);
            tcs.TrySetResult(result);
            return result;
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
            throw;
        }
        finally
        {
            _inflight.TryRemove(cacheKey, out _);
        }
    }

    private async Task<string?> TranslateCoreAsync(string cleaned, string modelId, string cacheKey)
    {
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var token = _lifecycleCts.Token;
        await EnsureReadyAsync(modelId, token).ConfigureAwait(false);
        StatelessExecutor? executor;
        OpusMtTranslationEngine? opus;
        lock (_loadGate)
        {
            executor = _executor;
            opus = _opusEngine;
        }
        if (executor is null && opus is null)
            return null;

        var option = SubtitleLlmCatalog.Find(modelId);
        var family = option?.Family ?? "hymt";

        await _inferGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(cacheKey, out cached))
                return cached;

            string? translated;
            if (opus is not null)
            {
                translated = opus.Translate(cleaned);
                translated = CleanOutput(translated);
            }
            else
            {
                var prompt = BuildPrompt(family, cleaned);
                var inferParams = new InferenceParams
                {
                    MaxTokens = family == "qwen" ? 128 : 96,
                    AntiPrompts = family == "qwen"
                        ? new[] { "<|im_end|>", "<|endoftext|>" }
                        : new[] { "<|im_end|>", "<|endoftext|>", "<|extra_0|>" },
                    SamplingPipeline = new DefaultSamplingPipeline
                    {
                        Temperature = 0.1f,
                        RepeatPenalty = 1.08f
                    }
                };

                var sb = new StringBuilder();
                await foreach (var tokenText in executor!.InferAsync(prompt, inferParams, token).ConfigureAwait(false))
                {
                    sb.Append(tokenText);
                    if (sb.Length > 500) break;
                }
                translated = CleanOutput(sb.ToString());
            }

            if (string.IsNullOrWhiteSpace(translated))
                return null;

            _cache[cacheKey] = translated;
            if (_cache.Count > 400)
            {
                foreach (var key in _cache.Keys.Take(80))
                    _cache.TryRemove(key, out _);
            }
            return translated;
        }
        finally
        {
            _inferGate.Release();
        }
    }

    public void Unload()
    {
        try { _lifecycleCts.Cancel(); } catch { }
        lock (_loadGate)
        {
            DisposeModel_NoLock();
        }
        try { _lifecycleCts.Dispose(); } catch { }
        _lifecycleCts = new CancellationTokenSource();
        SetStatus("未启用", ready: false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unload();
        _inferGate.Dispose();
        _ensureGate.Dispose();
        try { _lifecycleCts.Dispose(); } catch { }
    }

    private void LoadModel(string modelId, string path)
    {
        lock (_loadGate)
        {
            var option = SubtitleLlmCatalog.Find(modelId);
            var ready = _loadedId == modelId && _loadedPath == path
                && (option is { IsGguf: false } ? _opusEngine is not null : _executor is not null);
            if (ready)
            {
                SetStatus("已就绪 · " + (option?.DisplayName ?? modelId), ready: true);
                return;
            }

            DisposeModel_NoLock();
            try
            {
                if (option is { IsGguf: false })
                {
                    _opusEngine = new OpusMtTranslationEngine(path);
                    _loadedId = modelId;
                    _loadedPath = path;
                    SetStatus("已就绪 · " + option.DisplayName, ready: true);
                    _logger.LogInformation("Loaded Opus-MT model {Model} from {Path}", modelId, path);
                    return;
                }

                EnsureNativeConfigured(_logger);
                var weights = LoadWeights(path);
                var parameters = new ModelParams(path)
                {
                    ContextSize = 2048,
                    GpuLayerCount = 0,
                    UseMemorymap = false,
                    UseMemoryLock = false
                };
                var executor = new StatelessExecutor(weights, parameters, _logger);
                _weights = weights;
                _modelParams = parameters;
                _executor = executor;
                _loadedId = modelId;
                _loadedPath = path;
                SetStatus("已就绪 · " + (option?.DisplayName ?? modelId), ready: true);
                _logger.LogInformation("Loaded subtitle LLM {Model} from {Path}", modelId, path);
            }
            catch (Exception ex)
            {
                DisposeModel_NoLock();
                var detail = string.IsNullOrWhiteSpace(_lastLlamaLog) ? ex.Message : _lastLlamaLog.Trim();
                SetStatus("加载失败：" + Truncate(detail, 160), ready: false);
                _logger.LogWarning(ex, "Failed to load subtitle model {Model} from {Path}. llama: {LlamaLog}", modelId, path, _lastLlamaLog);
            }
        }
    }

    private static void EnsureNativeConfigured(ILogger logger)
    {
        if (Interlocked.Exchange(ref _nativeConfigured, 1) != 0) return;
        try
        {
            var llamaDll = Path.Combine(AppContext.BaseDirectory, "llama.dll");
            if (File.Exists(llamaDll))
                NativeLibraryConfig.LLama.WithLibrary(llamaDll);
            NativeLibraryConfig.All
                .WithSearchDirectory(AppContext.BaseDirectory)
                .WithAutoFallback(true);
            NativeLogConfig.llama_log_set((level, message) =>
            {
                var text = message?.TrimEnd();
                if (string.IsNullOrEmpty(text)) return;
                if (level <= LLamaLogLevel.Warning)
                {
                    _lastLlamaLog = text;
                    logger.LogWarning("[llama] {Message}", text);
                }
                else
                {
                    logger.LogDebug("[llama] {Message}", text);
                }
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to configure llama native logging");
        }
    }

    private static LLamaWeights LoadWeights(string path)
    {
        try
        {
            return LLamaWeights.LoadFromFile(new ModelParams(path)
            {
                ContextSize = 2048,
                GpuLayerCount = 0,
                UseMemorymap = true,
                UseMemoryLock = false
            });
        }
        catch (Exception)
        {
            return LLamaWeights.LoadFromFile(new ModelParams(path)
            {
                ContextSize = 2048,
                GpuLayerCount = 0,
                UseMemorymap = false,
                UseMemoryLock = false
            });
        }
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";

    private void DisposeModel_NoLock()
    {
        try { _executor = null; } catch { }
        try { _weights?.Dispose(); } catch { }
        try { _opusEngine?.Dispose(); } catch { }
        _weights = null;
        _modelParams = null;
        _opusEngine = null;
        _loadedId = null;
        _loadedPath = null;
        IsModelReady = false;
        _cache.Clear();
        _inflight.Clear();
    }

    private void SetStatus(string status, bool ready)
    {
        Status = status;
        IsModelReady = ready;
        StatusChanged?.Invoke();
    }

    public static bool ShouldTranslate(string? text, out string cleaned)
        => SubtitleText.ShouldTranslate(text, out cleaned);

    public bool TryGetCached(string sourceText, string modelId, out string translation)
    {
        translation = string.Empty;
        if (!ShouldTranslate(sourceText, out var cleaned)) return false;
        if (_cache.TryGetValue(modelId + "\n" + cleaned, out var cached) && !string.IsNullOrWhiteSpace(cached))
        {
            translation = cached;
            return true;
        }
        return false;
    }

    public async Task PrefetchAsync(IEnumerable<string> lines, string modelId, CancellationToken ct = default)
    {
        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            if (TryGetCached(line, modelId, out _)) continue;
            try { await TranslateAsync(line, modelId, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
    }

    internal static string BuildPrompt(string family, string text)
    {
        if (family == "qwen")
        {
            // Close the think block in the prompt so Qwen3.5 does not spend all tokens thinking.
            return
                "<|im_start|>system\n你是字幕翻译器。把英文字幕译成自然的简体中文。只输出中文译文，不要解释，不要输出英文，不要思考过程。<|im_end|>\n" +
                "<|im_start|>user\n" + text + "<|im_end|>\n" +
                "<|im_start|>assistant\n<think>\n</think>\n";
        }

        return
            "<|im_start|>user\n请将下面这段英文字幕翻译成简体中文。只输出中文译文，不要解释，不要重复英文原文。\n" +
            text + "<|im_end|>\n<|im_start|>assistant\n";
    }

    internal static string CleanOutput(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = ThinkBlock.Replace(raw, "");
        s = Regex.Replace(s, @"<think>[\s\S]*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</think>", "", RegexOptions.IgnoreCase);
        s = SpecialTokens.Replace(s, "");
        s = s.Replace("\r\n", "\n").Trim();
        foreach (var prefix in new[] { "翻译：", "译文：", "中文：", "Translation:", "Chinese:", "简体中文：" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                s = s[prefix.Length..].Trim();
        }

        var lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var chinese = lines.FirstOrDefault(LooksLikeChinese);
        var line = (chinese ?? string.Empty).Trim().Trim('"', '\'', '“', '”', '「', '」');
        return LooksLikeChinese(line) ? line : string.Empty;
    }

    internal static bool LooksLikeChinese(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var cjk = 0;
        var latin = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
            else if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') latin++;
        }
        return cjk > 0 && cjk >= latin;
    }
}
