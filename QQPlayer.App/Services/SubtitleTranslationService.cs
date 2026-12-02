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

/// <summary>Loads a local GGUF or Opus-MT model and translates English / Japanese subtitle lines to Simplified Chinese.</summary>
public sealed class SubtitleTranslationService : IDisposable
{
    private static readonly Regex ThinkBlock = new(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SpecialTokens = new(
        @"<\|[^>\n]{0,48}\|?>?|<\|?im_(?:end|start)\|?>?|<\|endoftext\|?>?|<\|extra_\d+\|?>?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILogger _logger;
    private readonly SemaphoreSlim _inferGate = new(1, 1);
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private readonly LruCache<string, string> _cache = new(CacheCapacity, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<string?>> _inflight = new(StringComparer.Ordinal);
    private readonly object _prefetchLock = new();
    private CancellationTokenSource _lifecycleCts = new();
    private CancellationTokenSource _prefetchInferCts = new();
    private Task _prefetchWork = Task.CompletedTask;
    private int _priorityWaiters;
    private int _prefetchRunning;

    private readonly object _loadGate = new();
    private readonly object _ctsLock = new();
    private string? _loadedId;
    private string? _loadedPath;
    private LLamaWeights? _weights;
    private ModelParams? _modelParams;
    private StatelessExecutor? _executor;
    private OpusMtTranslationEngine? _opusEngine;
    private bool _deferredUnload;
    private bool _disposed;
    private static readonly object _nativeConfigLock = new();
    private static bool _nativeConfigured;
    private static string _lastLlamaLog = string.Empty;

    public SubtitleTranslationService(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    public string Status { get; private set; } = "未启用";
    public bool IsModelReady { get; private set; }
    public bool LastPrepareCancelled { get; private set; }
    public bool LastPrepareDeferred { get; private set; }
    public event Action? StatusChanged;

    /// <summary>Optional UI prompt before downloading a missing GGUF. True = download, false = user cancel, null = UI not ready.</summary>
    public Func<SubtitleLlmOption, CancellationToken, Task<bool?>>? ConfirmDownloadAsync { get; set; }

    public string DescribeAvailability(string modelId)
    {
        var option = SubtitleLlmCatalog.Find(modelId);
        if (option is not null && SubtitleLlmCatalog.RequiresOfficialQuantFallback(option.Id))
        {
            var label = option.Id == SubtitleLlmCatalog.HyMt18_200 ? "2bit" : "1.25bit";
            var fallback = SubtitleLlmCatalog.FindInstalled(SubtitleLlmCatalog.HyMt18);
            return fallback is not null
                ? label + " 量化当前推理库不支持，将使用已安装的 Hy-MT2 1.8B"
                : label + " 量化当前推理库不支持，开启后将下载 Hy-MT2 1.8B（约 1.1 GB）";
        }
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
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, GetLifecycleToken());
            var token = linked.Token;
            LastPrepareCancelled = false;
            LastPrepareDeferred = false;
            var requested = SubtitleLlmCatalog.Find(modelId) ?? throw new InvalidOperationException("未知模型");
            var option = SubtitleLlmCatalog.ResolveRuntime(requested);
            var path = SubtitleLlmCatalog.FindInstalled(option.Id);
            if (path is null)
            {
                SubtitleModelDownloader.EnsureDiskSpace(SubtitleLlmCatalog.ExpectedFolder(option.Id), option);
                if (ConfirmDownloadAsync is not null)
                {
                    var accepted = await ConfirmDownloadAsync(option, token).ConfigureAwait(false);
                    if (accepted is not true)
                    {
                        LastPrepareCancelled = accepted == false;
                        LastPrepareDeferred = accepted is null;
                        SetStatus(LastPrepareDeferred ? "等待界面就绪…" : "已取消下载", ready: false);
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
                    SetStatus(ReadyStatus(option.DisplayName, requested.Id != option.Id ? requested : null), ready: true);
                    return;
                }
            }

            SetStatus("正在加载 " + option.DisplayName + "…", ready: false);
            await _inferGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await Task.Run(() => LoadModel(option.Id, path, requested.Id != option.Id ? requested : null), token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _inferGate.Release();
            }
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
        => await TranslateWithContextAsync(sourceText, Array.Empty<string>(), modelId, ct).ConfigureAwait(false);

    public async Task<string?> TranslateWithContextAsync(
        string sourceText,
        IReadOnlyList<string>? following,
        string modelId,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ShouldTranslate(sourceText, out var cleaned))
            return null;

        var runtimeId = RuntimeId(modelId);
        var key = CacheKey(runtimeId, cleaned);
        if (_cache.TryGet(key, out var cached) && !string.IsNullOrWhiteSpace(cached))
            return cached;

        string? result;
        Interlocked.Increment(ref _priorityWaiters);
        try
        {
            if (_inflight.TryGetValue(key, out var existing))
            {
                try { result = await existing.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { result = _cache.TryGet(key, out cached) ? cached : null; }
            }
            else
            {
                CancelPrefetchInference();
                await DrainPrefetchAsync(ct).ConfigureAwait(false);
                if (_cache.TryGet(key, out cached) && !string.IsNullOrWhiteSpace(cached))
                    result = cached;
                else
                {
                    var group = new List<string> { cleaned };
                    var batchSize = PrefetchBatchSize(runtimeId);
                    if (following is { Count: > 0 })
                    {
                        foreach (var line in following)
                        {
                            if (group.Count >= batchSize) break;
                            if (!ShouldTranslate(line, out var next)) continue;
                            if (SameCue(next, cleaned) || group.Exists(x => SameCue(x, next)))
                                continue;
                            group.Add(next);
                        }
                    }

                    await TranslateGroupAsync(group, runtimeId, waitFor: key, prefetch: false, ct)
                        .ConfigureAwait(false);
                    if (_cache.TryGet(key, out var done) && !string.IsNullOrWhiteSpace(done))
                        result = done;
                    else if (_inflight.TryGetValue(key, out var inflight))
                    {
                        try { result = await inflight.WaitAsync(ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw; }
                        catch { result = _cache.TryGet(key, out done) ? done : null; }
                    }
                    else
                        result = null;
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _priorityWaiters);
        }

        if (following is { Count: > 0 })
            _ = PrefetchAsync(following, modelId, CancellationToken.None);
        return result;
    }

    private static bool SameCue(string a, string b)
        => string.Equals(SubtitleText.Fingerprint(a), SubtitleText.Fingerprint(b), StringComparison.OrdinalIgnoreCase);

    private static string RuntimeId(string modelId)
    {
        var option = SubtitleLlmCatalog.Find(modelId);
        return option is null ? modelId : SubtitleLlmCatalog.ResolveRuntime(option).Id;
    }

    private static string CacheKey(string runtimeId, string cleaned)
        => runtimeId + "\n" + SubtitleText.Fingerprint(cleaned);

    private CancellationToken GetLifecycleToken()
    {
        lock (_ctsLock)
            return _lifecycleCts.Token;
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
        CancelPrefetchInference();
        try { DrainPrefetchAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(1)); } catch { }

        var inferHeld = false;
        try { inferHeld = _inferGate.Wait(TimeSpan.FromSeconds(2)); } catch { }
        if (inferHeld)
        {
            try
            {
                lock (_loadGate)
                {
                    _deferredUnload = false;
                    DisposeModel_NoLock();
                }
            }
            finally
            {
                try { _inferGate.Release(); } catch { }
            }
        }
        else
        {
            lock (_loadGate)
            {
                _deferredUnload = true;
                IsModelReady = false;
            }
        }

        if (!_disposed)
        {
            lock (_ctsLock)
            {
                _lifecycleCts = new CancellationTokenSource();
            }
        }
        if (inferHeld)
        {
            try { oldCts.Dispose(); } catch { }
        }

        lock (_prefetchLock)
        {
            try { _prefetchInferCts.Cancel(); } catch { }
            _prefetchInferCts = new CancellationTokenSource();
            _prefetchWork = Task.CompletedTask;
        }
        Interlocked.Exchange(ref _prefetchRunning, 0);
        SetStatus("未启用", ready: false);
        return inferHeld;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var clean = UnloadCore();
        if (clean)
        {
            try { _inferGate.Dispose(); } catch { }
        }
        var ensureClean = false;
        try { ensureClean = _ensureGate.Wait(TimeSpan.FromSeconds(1)); } catch { }
        if (ensureClean)
        {
            try { _ensureGate.Release(); } catch { }
            try { _ensureGate.Dispose(); } catch { }
        }
        lock (_prefetchLock)
        {
            try { _prefetchInferCts.Dispose(); } catch { }
        }
    }

    private void LoadModel(string modelId, string path, SubtitleLlmOption? substitutedFrom = null)
    {
        lock (_loadGate)
        {
            var option = SubtitleLlmCatalog.Find(modelId);
            var ready = _loadedId == modelId && _loadedPath == path
                && (option is { IsGguf: false } ? _opusEngine is not null : _executor is not null);
            if (ready)
            {
                SetStatus(ReadyStatus(option?.DisplayName ?? modelId, substitutedFrom), ready: true);
                return;
            }

            _deferredUnload = false;
            DisposeModel_NoLock();
            try
            {
                if (option is { IsGguf: false })
                {
                    NativeRuntimeCheck.EnsureVcRedistInstalled("字幕翻译");
                    _opusEngine = new OpusMtTranslationEngine(path);
                    _loadedId = modelId;
                    _loadedPath = path;
                    SetStatus(ReadyStatus(option.DisplayName, substitutedFrom), ready: true);
                    _logger.LogInformation("Loaded Opus-MT model {Model} from {Path}", modelId, path);
                    return;
                }

                NativeRuntimeCheck.EnsureVcRedistInstalled("字幕翻译");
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
                SetStatus(ReadyStatus(option?.DisplayName ?? modelId, substitutedFrom), ready: true);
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
        lock (_nativeConfigLock)
        {
            if (_nativeConfigured) return;
            try
            {
                var simdDir = NativeRuntimeCheck.ResolveLlamaNativeDir(AppContext.BaseDirectory);
                if (simdDir is not null)
                {
                    NativeRuntimeCheck.PreloadLlamaDependencies(simdDir, logger);
                    NativeLibraryConfig.LLama.WithLibrary(Path.Combine(simdDir, "llama.dll"));
                    NativeLibraryConfig.All
                        .WithSearchDirectory(simdDir)
                        .WithAutoFallback(true);
                    logger.LogInformation("Configured LLamaSharp native SIMD backend: {Tier}", Path.GetFileName(simdDir));
                }
                else
                {
                    NativeLibraryConfig.All
                        .WithSearchDirectory(AppContext.BaseDirectory)
                        .WithAutoFallback(true);
                }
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
                _nativeConfigured = true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to configure llama native logging");
            }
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

    private static string ReadyStatus(string displayName, SubtitleLlmOption? substitutedFrom)
        => substitutedFrom is null
            ? "已就绪 · " + displayName
            : "已就绪 · " + displayName + "（" + substitutedFrom.DisplayName + " 量化当前推理库不支持，已改用此模型）";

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
        CancelPrefetchInference();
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
        var runtimeId = RuntimeId(modelId);
        if (_cache.TryGet(CacheKey(runtimeId, cleaned), out var cached) && !string.IsNullOrWhiteSpace(cached))
        {
            translation = cached;
            return true;
        }
        return false;
    }

    public bool IsInflight(string sourceText, string modelId)
    {
        if (!ShouldTranslate(sourceText, out var cleaned)) return false;
        return _inflight.ContainsKey(CacheKey(RuntimeId(modelId), cleaned));
    }

    public bool HasUncached(IEnumerable<string> lines, string modelId)
    {
        var runtimeId = RuntimeId(modelId);
        foreach (var line in lines)
        {
            if (!ShouldTranslate(line, out var cleaned)) continue;
            if (!_cache.Contains(CacheKey(runtimeId, cleaned)))
                return true;
        }
        return false;
    }

    public async Task PrefetchAsync(IEnumerable<string> lines, string modelId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Volatile.Read(ref _priorityWaiters) > 0)
            return;
        if (Volatile.Read(ref _prefetchRunning) != 0)
            return;
        if (_inferGate.CurrentCount == 0)
            return;

        var runtimeId = RuntimeId(modelId);
        var batchSize = PrefetchBatchSize(runtimeId);
        var pending = new List<string>(SubtitleBatchFormat.PrefetchMaxCues);
        foreach (var line in lines)
        {
            if (pending.Count >= SubtitleBatchFormat.PrefetchMaxCues) break;
            if (!ShouldTranslate(line, out var cleaned)) continue;
            if (_cache.Contains(CacheKey(runtimeId, cleaned))) continue;
            if (pending.Exists(x => SameCue(x, cleaned)))
                continue;
            pending.Add(cleaned);
        }
        if (pending.Count == 0)
            return;
        try
        {
            for (var offset = 0; offset < pending.Count; offset += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _priorityWaiters) > 0)
                    return;
                var take = Math.Min(batchSize, pending.Count - offset);
                var group = pending.GetRange(offset, take);
                await TranslateGroupAsync(group, runtimeId, waitFor: null, prefetch: true, ct)
                    .ConfigureAwait(false);
                await DrainPrefetchAsync(ct, waitAll: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            /* background fill; current-line path is the user-visible retry */
        }
    }

    private static int PrefetchBatchSize(string runtimeId)
    {
        var option = SubtitleLlmCatalog.Find(runtimeId);
        return option is { IsGguf: false }
            ? SubtitleBatchFormat.OpusPrefetchLines
            : SubtitleBatchFormat.MaxLines;
    }

    private void CancelPrefetchInference()
    {
        lock (_prefetchLock)
        {
            try { _prefetchInferCts.Cancel(); }
            catch { /* already disposed/canceled */ }
        }
    }

    private CancellationToken FreshPrefetchToken()
    {
        lock (_prefetchLock)
        {
            if (_prefetchInferCts.IsCancellationRequested)
            {
                try { _prefetchInferCts.Dispose(); }
                catch { /* replaced below */ }
                _prefetchInferCts = new CancellationTokenSource();
            }
            return _prefetchInferCts.Token;
        }
    }

    private async Task DrainPrefetchAsync(CancellationToken ct, bool waitAll = false)
    {
        Task work;
        lock (_prefetchLock)
            work = _prefetchWork;
        if (work.IsCompleted)
            return;
        try
        {
            if (waitAll)
                await work.WaitAsync(ct).ConfigureAwait(false);
            else
                await work.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            /* prefetch aborted or timed out; current line proceeds */
        }
    }

    private async Task TranslateGroupAsync(
        List<string> cleanedLines, string runtimeId, string? waitFor, bool prefetch, CancellationToken ct)
    {
        var pending = new List<string>(cleanedLines.Count);
        foreach (var line in cleanedLines)
        {
            if (_cache.Contains(CacheKey(runtimeId, line))) continue;
            if (pending.Exists(x => SameCue(x, line)))
                continue;
            pending.Add(line);
        }

        Task? waitTask = null;
        if (!string.IsNullOrEmpty(waitFor)
            && !_cache.Contains(waitFor)
            && _inflight.TryGetValue(waitFor, out var existingWait))
            waitTask = existingWait;

        if (pending.Count > 0)
        {
            if (prefetch
                && (Volatile.Read(ref _priorityWaiters) > 0
                    || Volatile.Read(ref _prefetchRunning) != 0
                    || _inferGate.CurrentCount == 0))
                return;

            if (!IsModelReady)
                await EnsureReadyAsync(runtimeId, GetLifecycleToken()).ConfigureAwait(false);

            if (prefetch && Interlocked.CompareExchange(ref _prefetchRunning, 1, 0) != 0)
                return;

            var owned = new List<(string Line, string Key, TaskCompletionSource<string?> Tcs)>();
            try
            {
                foreach (var line in pending)
                {
                    var key = CacheKey(runtimeId, line);
                    var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var task = _inflight.GetOrAdd(key, tcs.Task);
                    if (ReferenceEquals(task, tcs.Task))
                        owned.Add((line, key, tcs));
                    else if (waitTask is null && key == waitFor)
                        waitTask = task;
                }

                if (owned.Count > 0)
                {
                    var requestCt = prefetch ? FreshPrefetchToken() : ct;
                    var inferTask = InferOwnedAsync(owned, runtimeId, prefetch, requestCt);
                    if (prefetch)
                    {
                        lock (_prefetchLock)
                            _prefetchWork = inferTask;
                    }
                    _ = inferTask.ContinueWith(
                        t => { _ = t.Exception; },
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    if (waitTask is null && waitFor is not null)
                    {
                        var ownedHit = owned.Find(x => x.Key == waitFor);
                        if (ownedHit.Tcs is not null)
                            waitTask = ownedHit.Tcs.Task;
                    }
                }
                else if (prefetch)
                {
                    Interlocked.Exchange(ref _prefetchRunning, 0);
                }
            }
            catch
            {
                if (prefetch)
                    Interlocked.Exchange(ref _prefetchRunning, 0);
                throw;
            }
        }

        if (prefetch)
            return;
        if (waitFor is not null && _cache.Contains(waitFor))
            return;
        if (waitTask is not null)
            await waitTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task InferOwnedAsync(
        List<(string Line, string Key, TaskCompletionSource<string?> Tcs)> owned,
        string runtimeId,
        bool prefetch,
        CancellationToken requestCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(GetLifecycleToken(), requestCt);
        var token = linked.Token;
        var acquired = false;
        try
        {
            if (prefetch && Volatile.Read(ref _priorityWaiters) > 0)
            {
                foreach (var item in owned)
                    item.Tcs.TrySetCanceled();
                return;
            }

            await _inferGate.WaitAsync(token).ConfigureAwait(false);
            acquired = true;

            if (prefetch && Volatile.Read(ref _priorityWaiters) > 0)
            {
                foreach (var item in owned)
                    item.Tcs.TrySetCanceled();
                return;
            }

            StatelessExecutor? executor;
            OpusMtTranslationEngine? opus;
            lock (_loadGate)
            {
                executor = _executor;
                opus = _opusEngine;
            }

            var still = new List<(string Line, string Key, TaskCompletionSource<string?> Tcs)>(owned.Count);
            foreach (var item in owned)
            {
                if (_cache.TryGet(item.Key, out var cached) && !string.IsNullOrWhiteSpace(cached))
                    item.Tcs.TrySetResult(cached);
                else
                    still.Add(item);
            }
            if (still.Count == 0) return;

            if (executor is null && opus is null)
            {
                foreach (var item in still)
                    item.Tcs.TrySetResult(null);
                return;
            }

            var family = SubtitleLlmCatalog.Find(runtimeId)?.Family ?? "hymt";
            var done = new bool[still.Count];
            void Complete(int i, string? text)
            {
                if ((uint)i >= (uint)still.Count || done[i]) return;
                done[i] = true;
                var cleaned = CleanOutput(text ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    StoreCache(still[i].Key, cleaned);
                    still[i].Tcs.TrySetResult(cleaned);
                }
                else
                {
                    still[i].Tcs.TrySetResult(null);
                }
            }

            if (opus is not null)
            {
                for (var i = 0; i < still.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        // Opus-MT in this app is en→zh only.
                        if (!SubtitleText.IsMostlyLatin(still[i].Line))
                        {
                            Complete(i, null);
                            continue;
                        }
                        Complete(i, opus.Translate(still[i].Line));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        Complete(i, null);
                    }
                }
            }
            else
            {
                await TranslateLlmLinesAsync(
                        executor!, family, still.Select(x => x.Line).ToList(), Complete, token)
                    .ConfigureAwait(false);
            }

            for (var i = 0; i < still.Count; i++)
                if (!done[i]) Complete(i, null);
        }
        catch (OperationCanceledException)
        {
            foreach (var item in owned)
                item.Tcs.TrySetCanceled();
        }
        catch (Exception ex)
        {
            foreach (var item in owned)
                item.Tcs.TrySetException(ex);
            if (!prefetch)
                throw;
        }
        finally
        {
            foreach (var item in owned)
                _inflight.TryRemove(item.Key, out _);
            if (acquired)
            {
                try
                {
                    lock (_loadGate)
                    {
                        if (_deferredUnload)
                        {
                            _deferredUnload = false;
                            DisposeModel_NoLock();
                        }
                    }
                }
                finally
                {
                    try { _inferGate.Release(); }
                    catch { /* disposed */ }
                }
            }
            if (prefetch)
                Interlocked.Exchange(ref _prefetchRunning, 0);
        }
    }

    private static async Task TranslateLlmLinesAsync(
        StatelessExecutor executor,
        string family,
        List<string> lines,
        Action<int, string?> complete,
        CancellationToken token)
    {
        var batch = lines.Count > 1;
        var prompt = batch ? BuildBatchPrompt(family, lines) : BuildPrompt(family, lines[0]);
        var maxTokens = batch
            ? Math.Clamp(72 * lines.Count, 160, 512)
            : family == "qwen" ? 128 : 96;
        var inferParams = new InferenceParams
        {
            MaxTokens = maxTokens,
            AntiPrompts = family == "qwen"
                ? new[] { "<|im_end|>", "<|endoftext|>", "<im_end", "<|im_end" }
                : new[] { "<|im_end|>", "<|endoftext|>", "<|extra_0|>", "<im_end", "<|im_end" },
            SamplingPipeline = new DefaultSamplingPipeline
            {
                Temperature = 0.1f,
                RepeatPenalty = 1.08f
            }
        };

        var sb = new StringBuilder();
        var cap = batch ? 80 * lines.Count + 160 : 500;
        await foreach (var tokenText in executor.InferAsync(prompt, inferParams, token).ConfigureAwait(false))
        {
            sb.Append(tokenText);
            if (batch)
            {
                var partial = SubtitleBatchFormat.ParseStableTranslations(StripModelChrome(sb.ToString()), lines.Count, finalized: false);
                for (var i = 0; i < partial.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(partial[i]))
                        complete(i, partial[i]);
                }
            }
            if (sb.Length > cap) break;
        }

        var raw = StripModelChrome(sb.ToString());
        if (!batch)
        {
            complete(0, raw);
            return;
        }

        var final = SubtitleBatchFormat.ParseTranslations(raw, lines.Count);
        for (var i = 0; i < final.Length; i++)
            complete(i, string.IsNullOrWhiteSpace(final[i]) ? null : final[i]);
    }

    /// <summary>Translated lines kept in LRU cache (past + upcoming).</summary>
    internal const int CacheCapacity = 256;

    private void StoreCache(string key, string value)
        => _cache.Set(key, value);

    internal static string BuildPrompt(string family, string text)
    {
        if (family == "qwen")
        {
            // Close the think block in the prompt so Qwen3.5 does not spend all tokens thinking.
            return
                "<|im_start|>system\n你是字幕翻译器。把英文或日文字幕译成自然的简体中文。只输出中文译文，不要解释，不要输出原文，不要思考过程。<|im_end|>\n" +
                "<|im_start|>user\n" + text + "<|im_end|>\n" +
                "<|im_start|>assistant\n<think>\n</think>\n";
        }

        return
            "<|im_start|>user\n请将下面这段英文或日文字幕翻译成简体中文。只输出中文译文，不要解释，不要重复原文。\n" +
            text + "<|im_end|>\n<|im_start|>assistant\n";
    }

    internal static string BuildBatchPrompt(string family, IReadOnlyList<string> lines)
    {
        var body =
            "请将下面连续的英文或日文字幕译成自然的简体中文。这些是按时间顺序的对白，请参考上下文。每行一句，保留编号，只输出中文译文，不要解释，不要重复原文。\n" +
            SubtitleBatchFormat.NumberedSource(lines);
        if (family == "qwen")
        {
            return
                "<|im_start|>system\n你是字幕翻译器。把连续英文或日文字幕译成自然的简体中文。按编号逐行输出，不要解释，不要输出原文，不要思考过程。<|im_end|>\n" +
                "<|im_start|>user\n" + body + "<|im_end|>\n" +
                "<|im_start|>assistant\n<think>\n</think>\n";
        }

        return
            "<|im_start|>user\n" + body + "<|im_end|>\n<|im_start|>assistant\n";
    }

    internal static string StripModelChrome(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = ThinkBlock.Replace(raw, "");
        s = Regex.Replace(s, @"<think>[\s\S]*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</think>", "", RegexOptions.IgnoreCase);
        s = SpecialTokens.Replace(s, "");
        return s.Replace("\r\n", "\n").Trim();
    }

    internal static string CleanOutput(string raw)
    {
        var line = SubtitleText.SanitizeTranslation(StripModelChrome(raw));
        return SubtitleText.LooksLikeChinese(line) ? line : string.Empty;
    }

    internal static bool LooksLikeChinese(string text) => SubtitleText.LooksLikeChinese(text);
}
