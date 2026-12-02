using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using QQPlayer.Core.Services;
using QQPlayer.Data.Entities;
using QQPlayer.Playback;
using Windows.Storage;
using Windows.Storage.Streams;

namespace QQPlayer.App.Services;

/// <summary>
/// Embedded Flash / SWF courseware playback engine powered by WebView2, Ruffle WASM and Web Audio.
/// </summary>
public sealed class FlashPlaybackEngine : IDisposable
{
    private readonly IPlaybackProgressStore _historyStore;
    private readonly ILogger? _logger;
    private WebView2? _webView;
    private bool _initialized;
    private bool _engineReady;
    private Task? _initTask;
    private TaskCompletionSource<bool> _engineReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MediaFile? _currentMedia;
    private double _position;
    private double _duration;
    private bool _isPlaying;
    private System.Threading.Timer? _saveTimer;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private long _sessionId;
    private long _readySessionId;
    private long _endedSessionId = -1;

    public long CurrentSessionId => Interlocked.Read(ref _sessionId);

    public MediaFile? CurrentMedia => _currentMedia;
    public double Position => _position;
    public double Duration => _duration;
    public bool IsPlaying => _isPlaying;
    public bool IsActive => _currentMedia is not null;

    public event Action<MediaFile, double?>? MediaLoaded;
    public event Action<MediaFile, PlaybackEndedReason>? PlaybackEnded;
    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action<string>? ErrorOccurred;
    public event Action? UserActivity;
    public event Action? Click;
    public event Action? DoubleClick;
    public event Action<int, int>? ContextMenuRequested;
    public event Action<int>? KeyDown;
    public event Action<int>? Wheel;

    public FlashPlaybackEngine(IPlaybackProgressStore historyStore, ILogger? logger = null)
    {
        _historyStore = historyStore;
        _logger = logger;
    }

    public Task InitializeAsync(WebView2 webView)
    {
        if (_initialized && _engineReady && ReferenceEquals(_webView, webView))
            return Task.CompletedTask;
        if (_initTask is { IsCompletedSuccessfully: true } && _engineReady && ReferenceEquals(_webView, webView))
            return Task.CompletedTask;
        if (_initTask is { IsCompleted: false } && ReferenceEquals(_webView, webView))
            return _initTask;

        _initTask = InitializeCoreAsync(webView);
        return _initTask;
    }

    private async Task InitializeCoreAsync(WebView2 webView)
    {
        _webView = webView;
        try
        {
            webView.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
            try
            {
                var userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Qplayer", "WebView2");
                Directory.CreateDirectory(userDataFolder);
                var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, userDataFolder, null);
                await webView.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex) when (ex is FileNotFoundException or COMException)
            {
                throw new InvalidOperationException(
                    "未检测到 Microsoft Edge WebView2 运行时或初始化失败，无法播放 Flash (SWF) 课件。请安装 Microsoft Edge WebView2 Runtime 后重试。",
                    ex);
            }
            var core = webView.CoreWebView2;
#if DEBUG
            core.Settings.AreDevToolsEnabled = true;
#else
            core.Settings.AreDevToolsEnabled = false;
#endif
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.AddWebResourceRequestedFilter("https://qflash.local/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested -= OnWebResourceRequested;
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived -= OnWebMessageReceived;
            core.WebMessageReceived += OnWebMessageReceived;
            if (!_engineReady)
            {
                _engineReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                webView.Source = new Uri("https://qflash.local/qflash.html");
            }
            _initialized = true;
            await _engineReadyTcs.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _initialized = false;
            _initTask = null;
            _logger?.LogError(ex, "FlashPlaybackEngine initialization failed");
            throw;
        }
    }

    private async void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var uri = e.Request.Uri;
            string? localPath;
            string contentType;
            if (uri.StartsWith("https://qflash.local/media/", StringComparison.OrdinalIgnoreCase))
            {
                localPath = _currentMedia?.Path;
                contentType = "application/x-shockwave-flash";
            }
            else
            {
                var relative = uri["https://qflash.local/".Length..];
                var queryIndex = relative.IndexOf('?');
                if (queryIndex >= 0) relative = relative[..queryIndex];
                if (relative.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                {
                    e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(null, 400, "Bad Request", "Content-Type: text/plain");
                    return;
                }
                localPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "qflash", relative.Replace('/', Path.DirectorySeparatorChar)));
                var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "qflash")) + Path.DirectorySeparatorChar;
                if (!localPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "Content-Type: text/plain");
                    return;
                }
                contentType = Path.GetExtension(localPath).ToLowerInvariant() switch
                {
                    ".wasm" => "application/wasm",
                    ".js" => "application/javascript",
                    ".html" => "text/html; charset=utf-8",
                    ".css" => "text/css",
                    ".swf" => "application/x-shockwave-flash",
                    ".json" or ".map" => "application/json",
                    _ => "application/octet-stream"
                };
            }

            if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            {
                e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
                return;
            }

            var file = await StorageFile.GetFileFromPathAsync(localPath);
            var stream = await file.OpenReadAsync();
            var cache = contentType.StartsWith("application/x-shockwave", StringComparison.Ordinal)
                ? "no-cache" : "public, max-age=86400";
            e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(
                stream, 200, "OK", $"Content-Type: {contentType}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: {cache}");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "WebResourceRequested error for {Uri}", e.Request.Uri);
            e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(null, 500, "Internal Error", "Content-Type: text/plain");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(raw)) raw = e.WebMessageAsJson;
            if (string.IsNullOrEmpty(raw)) return;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();
            var session = root.TryGetProperty("sessionId", out var sessionProp) && sessionProp.TryGetInt64(out var parsedSession)
                ? parsedSession : CurrentSessionId;
            if (type != "engineLoaded" && session != CurrentSessionId) return;

            switch (type)
            {
                case "engineLoaded":
                    _engineReady = true;
                    _engineReadyTcs.TrySetResult(true);
                    break;
                case "ready":
                    if (_readySessionId == session) break;
                    _readySessionId = session;
                    if (root.TryGetProperty("duration", out var durProp) && durProp.TryGetDouble(out var dur))
                    {
                        _duration = dur;
                        DurationChanged?.Invoke(dur);
                    }
                    _isPlaying = true;
                    PauseChanged?.Invoke(false);
                    if (_currentMedia is not null) MediaLoaded?.Invoke(_currentMedia, _position);
                    StartSaveTimer();
                    break;
                case "time":
                    if (root.TryGetProperty("time", out var timeProp) && timeProp.TryGetDouble(out var t))
                    {
                        _position = t;
                        PositionChanged?.Invoke(t);
                    }
                    if (root.TryGetProperty("duration", out var dProp) && dProp.TryGetDouble(out var d) && d > 0 && Math.Abs(_duration - d) > 0.5)
                    {
                        _duration = d;
                        DurationChanged?.Invoke(d);
                    }
                    if (root.TryGetProperty("playing", out var pProp))
                    {
                        var playing = pProp.GetBoolean();
                        if (_isPlaying != playing)
                        {
                            _isPlaying = playing;
                            PauseChanged?.Invoke(!playing);
                        }
                    }
                    break;
                case "ended":
                    if (_endedSessionId == session) break;
                    _endedSessionId = session;
                    _isPlaying = false;
                    PauseChanged?.Invoke(true);
                    var endedMedia = _currentMedia;
                    _currentMedia = null;
                    StopSaveTimer();
                    if (endedMedia is not null)
                    {
                        _ = _historyStore.OnPlaybackStoppedAsync(endedMedia.Id.ToString(), _position, _duration, completed: true);
                        PlaybackEnded?.Invoke(endedMedia, PlaybackEndedReason.Completed);
                    }
                    break;
                case "error":
                    var msg = root.TryGetProperty("message", out var mProp) ? mProp.GetString() : "Unknown Flash error";
                    _logger?.LogError("Flash playback JS error: {Message}", msg);
                    _isPlaying = false;
                    ErrorOccurred?.Invoke(msg ?? "Unknown Flash error");
                    break;
                case "log":
                    _logger?.LogInformation("Flash JS log: {Log}", root.TryGetProperty("text", out var textProp) ? textProp.GetString() : "");
                    break;
                case "userActivity": UserActivity?.Invoke(); break;
                case "keydown":
                    var vk = 0;
                    if (root.TryGetProperty("keyCode", out var kProp) && kProp.TryGetInt32(out var parsedVk) && parsedVk > 0) vk = parsedVk;
                    else if (root.TryGetProperty("code", out var codeProp) && codeProp.GetString() is { } codeStr)
                    {
                        vk = codeStr switch
                        {
                            "Escape" => 27, "Space" => 32, "ArrowLeft" => 37, "ArrowUp" => 38,
                            "ArrowRight" => 39, "ArrowDown" => 40, "KeyF" => 70, "KeyM" => 77,
                            "KeyN" => 78, "KeyP" => 80, "F11" => 122, _ => 0
                        };
                    }
                    if (vk > 0) KeyDown?.Invoke(vk);
                    break;
                case "click": Click?.Invoke(); break;
                case "wheel":
                    if (root.TryGetProperty("deltaY", out var dyProp) && dyProp.TryGetDouble(out var dy)) Wheel?.Invoke(dy < 0 ? 120 : -120);
                    break;
                case "doubleClick": DoubleClick?.Invoke(); break;
                case "contextMenu":
                    var sx = root.TryGetProperty("screenX", out var sxProp) && sxProp.TryGetInt32(out var px) ? px : 0;
                    var sy = root.TryGetProperty("screenY", out var syProp) && syProp.TryGetInt32(out var py) ? py : 0;
                    ContextMenuRequested?.Invoke(sx, sy);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "OnWebMessageReceived error");
        }
    }

    public async Task StartPlaybackAsync(MediaFile media, double startPosition = 0)
    {
        await _sessionGate.WaitAsync().ConfigureAwait(true);
        try
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
            var session = Interlocked.Increment(ref _sessionId);
            _readySessionId = -1;
            _endedSessionId = -1;
            _currentMedia = media;
            _position = Math.Max(0, startPosition);
            _duration = media.Duration ?? 0;
            _isPlaying = false;

            if (media.Id > 0)
            {
                try { await _historyStore.OnPlaybackStartedAsync(media.Id.ToString(), _position); }
                catch (Exception ex) { _logger?.LogWarning(ex, "Progress start report failed"); }
            }

            if (_webView is not null)
                await InitializeAsync(_webView).ConfigureAwait(true);

            if (!_engineReady)
            {
                try
                {
                    await _engineReadyTcs.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(true);
                }
                catch (TimeoutException)
                {
                    _currentMedia = null;
                    _isPlaying = false;
                    ErrorOccurred?.Invoke("Flash 播放引擎初始化超时");
                    return;
                }
            }

            if (_webView?.CoreWebView2 is { } core && session == CurrentSessionId)
            {
                var fileNameSafe = JsonEncodedText.Encode(media.FileName);
                var js = $"window.QFlash && window.QFlash.openUrl('https://qflash.local/media/current.swf', \"{fileNameSafe}\", {_position.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {session});";
                await core.ExecuteScriptAsync(js);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Flash StartPlaybackAsync failed");
            _currentMedia = null;
            _isPlaying = false;
            ErrorOccurred?.Invoke(ex.Message);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task ExecuteScriptOnUiAsync(string script)
    {
        var webView = _webView;
        if (webView is null) return;
        try
        {
            var queue = webView.DispatcherQueue;
            if (queue is null || queue.HasThreadAccess)
            {
                if (webView.CoreWebView2 is { } core)
                    await core.ExecuteScriptAsync(script);
                return;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!queue.TryEnqueue(async () =>
            {
                try
                {
                    if (webView.CoreWebView2 is { } core)
                        await core.ExecuteScriptAsync(script);
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
            {
                return;
            }

            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Flash ExecuteScriptOnUiAsync failed");
        }
    }

    public async Task StopAsync()
    {
        await _sessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _sessionId);
            _saveTimer?.Dispose();
            _saveTimer = null;
            await FlushProgressAsync().ConfigureAwait(false);
            await ExecuteScriptOnUiAsync("window.QFlash && window.QFlash.stop();").ConfigureAwait(false);
            var stoppedMedia = _currentMedia;
            _currentMedia = null;
            _isPlaying = false;
            _position = 0;
            _duration = 0;
            if (stoppedMedia is not null) PlaybackEnded?.Invoke(stoppedMedia, PlaybackEndedReason.Stopped);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async void Play()
    {
        try
        {
            _isPlaying = true;
            PauseChanged?.Invoke(false);
            await ExecuteScriptOnUiAsync("window.QFlash && window.QFlash.play();");
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Flash Play failed");
        }
    }

    public async void Pause()
    {
        try
        {
            _isPlaying = false;
            PauseChanged?.Invoke(true);
            await ExecuteScriptOnUiAsync("window.QFlash && window.QFlash.pause();");
            await FlushProgressAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Flash Pause failed");
        }
    }

    public void TogglePause()
    {
        if (_isPlaying) Pause();
        else Play();
    }

    public async void Seek(double seconds)
    {
        try
        {
            _position = Math.Max(0, seconds);
            await ExecuteScriptOnUiAsync($"window.QFlash && window.QFlash.seek({seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Flash Seek failed");
        }
    }

    public void SeekRelative(double deltaSeconds)
    {
        var target = Math.Clamp(_position + deltaSeconds, 0, Math.Max(0, _duration));
        Seek(target);
    }

    public async void SetVolume(double volume)
    {
        try
        {
            var normalized = Math.Clamp(volume / 100.0, 0.0, 1.0);
            await ExecuteScriptOnUiAsync($"window.QFlash && window.QFlash.setVolume({normalized.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Flash SetVolume failed");
        }
    }

    public async void SetSpeed(double speed)
    {
        try
        {
            await ExecuteScriptOnUiAsync($"window.QFlash.setSpeed({Math.Clamp(speed, 0.25, 4.0).ToString(System.Globalization.CultureInfo.InvariantCulture)});");
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Flash SetSpeed failed");
        }
    }


    private void StartSaveTimer()
    {
        lock (_gate)
        {
            _saveTimer?.Dispose();
            _saveTimer = new System.Threading.Timer(
                _ => _ = FlushProgressAsync(),
                null,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5));
        }
    }

    private void StopSaveTimer()
    {
        lock (_gate)
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
    }

    public async Task FlushProgressAsync()
    {
        if (_currentMedia is not { Id: > 0 } media) return;
        try
        {
            await _historyStore.SaveProgressAsync(media.Id.ToString(), _position, _duration, !_isPlaying);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Progress save failed for SWF file {Id}", media.Id);
        }
    }

    public void Dispose()
    {
        StopSaveTimer();
        Interlocked.Increment(ref _sessionId);
        try
        {
            FlushProgressAsync().GetAwaiter().GetResult();
        }
        catch { }
        _currentMedia = null;
        try { _sessionGate.Dispose(); } catch { }
    }
}
