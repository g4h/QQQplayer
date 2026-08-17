using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using QQPlayer.Core.Services;
using QQPlayer.Data.Entities;
using QQPlayer.Playback;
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
    private TaskCompletionSource<bool> _engineReadyTcs = new();
    private MediaFile? _currentMedia;
    private double _position;
    private double _duration;
    private bool _isPlaying;
    private System.Threading.Timer? _saveTimer;
    private readonly object _gate = new();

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
    public event Action<int>? KeyDown;
    public event Action<int>? Wheel;

    public FlashPlaybackEngine(IPlaybackProgressStore historyStore, ILogger? logger = null)
    {
        _historyStore = historyStore;
        _logger = logger;
    }

    public async Task InitializeAsync(WebView2 webView)
    {
        if (_initialized && ReferenceEquals(_webView, webView)) return;
        _webView = webView;

        try
        {
            await _webView.EnsureCoreWebView2Async();
            var core = _webView.CoreWebView2;

            core.Settings.AreDevToolsEnabled = true;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;

            core.AddWebResourceRequestedFilter("https://qflash.local/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested -= OnWebResourceRequested;
            core.WebResourceRequested += OnWebResourceRequested;

            core.WebMessageReceived -= OnWebMessageReceived;
            core.WebMessageReceived += OnWebMessageReceived;

            _engineReady = false;
            _engineReadyTcs = new TaskCompletionSource<bool>();
            _webView.Source = new Uri("https://qflash.local/qflash.html");
            _initialized = true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "FlashPlaybackEngine initialization failed");
        }
    }

    private async void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var uri = e.Request.Uri;
            if (uri.StartsWith("https://qflash.local/media/", StringComparison.OrdinalIgnoreCase))
            {
                if (_currentMedia is not null && File.Exists(_currentMedia.Path))
                {
                    var bytes = await File.ReadAllBytesAsync(_currentMedia.Path);
                    var stream = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(stream))
                    {
                        writer.WriteBytes(bytes);
                        await writer.StoreAsync();
                        await writer.FlushAsync();
                        writer.DetachStream();
                    }
                    stream.Seek(0);

                    var headers = "Content-Type: application/x-shockwave-flash\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-cache";
                    e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(
                        stream,
                        200,
                        "OK",
                        headers);
                }
                else
                {
                    e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(
                        null, 404, "Not Found", "Content-Type: text/plain\r\nAccess-Control-Allow-Origin: *");
                }
            }
            else
            {
                var relPath = uri.Replace("https://qflash.local/", "", StringComparison.OrdinalIgnoreCase).TrimStart('/');
                var qIdx = relPath.IndexOf('?');
                if (qIdx >= 0) relPath = relPath.Substring(0, qIdx);
                var localPath = Path.Combine(AppContext.BaseDirectory, "Assets", "qflash", relPath.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(localPath))
                {
                    var ext = Path.GetExtension(localPath).ToLowerInvariant();
                    var ctype = ext switch
                    {
                        ".wasm" => "application/wasm",
                        ".js" => "application/javascript",
                        ".html" => "text/html; charset=utf-8",
                        ".css" => "text/css",
                        ".swf" => "application/x-shockwave-flash",
                        ".json" => "application/json",
                        ".map" => "application/json",
                        _ => "application/octet-stream"
                    };
                    var bytes = await File.ReadAllBytesAsync(localPath);
                    var stream = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(stream))
                    {
                        writer.WriteBytes(bytes);
                        await writer.StoreAsync();
                        await writer.FlushAsync();
                        writer.DetachStream();
                    }
                    stream.Seek(0);

                    var headers = $"Content-Type: {ctype}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-cache";
                    e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(
                        stream,
                        200,
                        "OK",
                        headers);
                }
                else
                {
                    _logger?.LogWarning("Flash resource not found: {Path}", localPath);
                    e.Response = _webView?.CoreWebView2.Environment.CreateWebResourceResponse(
                        null, 404, "Not Found", "Content-Type: text/plain\r\nAccess-Control-Allow-Origin: *");
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "WebResourceRequested error for {Uri}", e.Request.Uri);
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
            switch (type)
            {
                case "engineLoaded":
                    _engineReady = true;
                    _engineReadyTcs.TrySetResult(true);
                    break;
                case "ready":
                {
                    if (root.TryGetProperty("duration", out var durProp) && durProp.TryGetDouble(out var dur))
                    {
                        _duration = dur;
                        DurationChanged?.Invoke(dur);
                    }
                    _isPlaying = true;
                    PauseChanged?.Invoke(false);
                    if (_currentMedia is not null)
                    {
                        MediaLoaded?.Invoke(_currentMedia, _position);
                    }
                    StartSaveTimer();
                    break;
                }
                case "time":
                {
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
                }
                case "ended":
                {
                    _isPlaying = false;
                    PauseChanged?.Invoke(true);
                    if (_currentMedia is not null)
                    {
                        _ = _historyStore.OnPlaybackStoppedAsync(_currentMedia.Id.ToString(), _position, _duration, completed: true);
                        PlaybackEnded?.Invoke(_currentMedia, PlaybackEndedReason.Completed);
                    }
                    break;
                }
                case "error":
                {
                    var msg = root.TryGetProperty("message", out var mProp) ? mProp.GetString() : "Unknown Flash error";
                    _logger?.LogError("Flash playback JS error: {Message}", msg);
                    _isPlaying = false;
                    ErrorOccurred?.Invoke(msg ?? "Unknown Flash error");
                    break;
                }
                case "log":
                {
                    var text = root.TryGetProperty("text", out var tProp) ? tProp.GetString() : "";
                    _logger?.LogInformation("Flash JS log: {Log}", text);
                    break;
                }
                case "userActivity":
                    UserActivity?.Invoke();
                    break;
                case "keydown":
                {
                    var vk = 0;
                    if (root.TryGetProperty("keyCode", out var kProp) && kProp.TryGetInt32(out var parsedVk) && parsedVk > 0)
                    {
                        vk = parsedVk;
                    }
                    else if (root.TryGetProperty("code", out var codeProp) && codeProp.GetString() is { } codeStr)
                    {
                        vk = codeStr switch
                        {
                            "Escape" => 27,
                            "Space" => 32,
                            "ArrowLeft" => 37,
                            "ArrowUp" => 38,
                            "ArrowRight" => 39,
                            "ArrowDown" => 40,
                            "KeyF" => 70,
                            "KeyM" => 77,
                            "KeyN" => 78,
                            "KeyP" => 80,
                            "F11" => 122,
                            _ => 0
                        };
                    }
                    if (vk > 0)
                    {
                        KeyDown?.Invoke(vk);
                    }
                    break;
                }
                case "click":
                {
                    Click?.Invoke();
                    break;
                }
                case "wheel":
                {
                    if (root.TryGetProperty("deltaY", out var dyProp) && dyProp.TryGetDouble(out var dy))
                    {
                        Wheel?.Invoke(dy < 0 ? 120 : -120);
                    }
                    break;
                }
                case "doubleClick":
                    DoubleClick?.Invoke();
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
        _saveTimer?.Dispose();
        _saveTimer = null;

        _currentMedia = media;
        _position = startPosition;
        _duration = media.Duration ?? 0;
        _isPlaying = true;

        if (media.Id > 0)
        {
            try { await _historyStore.OnPlaybackStartedAsync(media.Id.ToString(), startPosition); }
            catch (Exception ex) { _logger?.LogWarning(ex, "Progress start report failed"); }
        }

        MediaLoaded?.Invoke(media, startPosition);

        if (!_engineReady)
        {
            var delayTask = Task.Delay(5000);
            var completedTask = await Task.WhenAny(_engineReadyTcs.Task, delayTask);
            if (completedTask == delayTask)
            {
                _logger?.LogWarning("Flash engine ready wait timed out");
            }
        }

        if (_webView?.CoreWebView2 is { } core)
        {
            var fileNameSafe = JsonEncodedText.Encode(media.FileName);
            var js = $"window.QFlash && window.QFlash.openUrl('https://qflash.local/media/current.swf', \"{fileNameSafe}\", {startPosition.ToString(System.Globalization.CultureInfo.InvariantCulture)});";
            await core.ExecuteScriptAsync(js);
        }

        StartSaveTimer();
    }

    public async void Play()
    {
        _isPlaying = true;
        PauseChanged?.Invoke(false);
        if (_webView?.CoreWebView2 is { } core)
        {
            await core.ExecuteScriptAsync("window.QFlash && window.QFlash.play();");
        }
    }

    public async void Pause()
    {
        _isPlaying = false;
        PauseChanged?.Invoke(true);
        if (_webView?.CoreWebView2 is { } core)
        {
            await core.ExecuteScriptAsync("window.QFlash && window.QFlash.pause();");
        }
        await FlushProgressAsync();
    }

    public async void TogglePause()
    {
        if (_isPlaying) Pause();
        else Play();
    }

    public async void Seek(double seconds)
    {
        _position = Math.Max(0, seconds);
        if (_webView?.CoreWebView2 is { } core)
        {
            await core.ExecuteScriptAsync($"window.QFlash && window.QFlash.seek({seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
        }
    }

    public void SeekRelative(double deltaSeconds)
    {
        var target = Math.Clamp(_position + deltaSeconds, 0, Math.Max(0, _duration));
        Seek(target);
    }

    public async void SetVolume(double volume)
    {
        var normalized = Math.Clamp(volume / 100.0, 0.0, 1.0);
        if (_webView?.CoreWebView2 is { } core)
        {
            await core.ExecuteScriptAsync($"window.QFlash && window.QFlash.setVolume({normalized.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
        }
    }

    public async Task StopAsync()
    {
        _saveTimer?.Dispose();
        _saveTimer = null;

        await FlushProgressAsync();

        if (_webView?.CoreWebView2 is { } core)
        {
            try { await core.ExecuteScriptAsync("window.QFlash && window.QFlash.stop();"); } catch { }
        }

        var stoppedMedia = _currentMedia;
        _currentMedia = null;
        _isPlaying = false;
        _position = 0;
        _duration = 0;

        if (stoppedMedia is not null)
        {
            PlaybackEnded?.Invoke(stoppedMedia, PlaybackEndedReason.Stopped);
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
        _saveTimer?.Dispose();
        _saveTimer = null;
    }
}
