using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;

namespace QQPlayer.Core.Jellyfin;

/// <summary>Jellyfin REST client: auth, browse, images, direct-play URLs, account progress.</summary>
public sealed class JellyfinClient : IDisposable
{
    private static readonly SemaphoreSlim ImageDownloadGate = new(4, 4);

    public const string SourceName = "jellyfin";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly SettingsStore _settings;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private HttpClient? _http;
    private readonly string _imageCacheDirectory;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _missingImages = new();
    private string _playSessionId = Guid.NewGuid().ToString("N");
    private int _cachePruned;

    public JellyfinProgressStore Progress { get; }

    public JellyfinClient(SettingsStore settings, ILogger? logger = null)
    {
        _settings = settings;
        _logger = logger;
        _imageCacheDirectory = Path.Combine(Path.GetTempPath(), "QQPlayer", "jellyfin-images");
        Progress = new JellyfinProgressStore(this);
        RestoreSession();
    }

    public bool IsConnected { get; private set; }
    public string ServerUrl { get; private set; } = string.Empty;
    public string UserName { get; private set; } = string.Empty;
    public string UserId { get; private set; } = string.Empty;
    public string AccessToken { get; private set; } = string.Empty;
    public string DeviceId { get; private set; } = string.Empty;

    public event EventHandler? ConnectionChanged;

    public void RestoreSession()
    {
        var s = _settings.Load();
        DeviceId = string.IsNullOrWhiteSpace(s.JellyfinDeviceId) ? Guid.NewGuid().ToString("N") : s.JellyfinDeviceId;
        if (string.IsNullOrWhiteSpace(s.JellyfinDeviceId))
        {
            s.JellyfinDeviceId = DeviceId;
            _settings.Save(s);
        }

        if (string.IsNullOrWhiteSpace(s.JellyfinServerUrl) ||
            string.IsNullOrWhiteSpace(s.JellyfinAccessToken) ||
            string.IsNullOrWhiteSpace(s.JellyfinUserId))
        {
            IsConnected = false;
            return;
        }

        ServerUrl = NormalizeUrl(s.JellyfinServerUrl);
        UserName = s.JellyfinUserName;
        UserId = s.JellyfinUserId;
        AccessToken = s.JellyfinAccessToken;
        _missingImages.Clear();
        InvalidateViewsCache();
        RecreateHttp(s.JellyfinIgnoreCertificateErrors);
        IsConnected = true;
    }

    public async Task<string?> ConnectAsync(string serverUrl, string userName, string password, bool ignoreCert, CancellationToken ct = default)
    {
        ServerUrl = NormalizeUrl(serverUrl);
        _missingImages.Clear();
        InvalidateViewsCache();
        RecreateHttp(ignoreCert);
        try
        {
            var http = GetHttpClient();
            if (http is null) return "HTTP 客户端未初始化";
            using var req = new HttpRequestMessage(HttpMethod.Post, Combine(ServerUrl, "/Users/AuthenticateByName"));
            ApplyAuthHeader(req, token: null);
            req.Content = JsonContent.Create(new { Username = userName, Pw = password });
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return $"登录失败 ({(int)resp.StatusCode}): {TrimError(body)}";

            var auth = JsonSerializer.Deserialize<JellyfinAuthResponse>(body, Json);
            if (auth?.AccessToken is null || auth.User?.Id is null)
                return "服务器未返回有效令牌";

            AccessToken = auth.AccessToken;
            UserId = auth.User.Id;
            UserName = auth.User.Name ?? userName;
            IsConnected = true;

            var s = _settings.Load();
            s.JellyfinServerUrl = ServerUrl;
            s.JellyfinUserName = UserName;
            s.JellyfinAccessToken = AccessToken;
            s.JellyfinUserId = UserId;
            s.JellyfinDeviceId = DeviceId;
            s.JellyfinIgnoreCertificateErrors = ignoreCert;
            _settings.Save(s);
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
            return null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Jellyfin connect failed");
            IsConnected = false;
            return ex.Message;
        }
    }

    public void Disconnect()
    {
        IsConnected = false;
        AccessToken = string.Empty;
        UserId = string.Empty;
        _missingImages.Clear();
        InvalidateViewsCache();
        var s = _settings.Load();
        s.JellyfinAccessToken = string.Empty;
        s.JellyfinUserId = string.Empty;
        _settings.Save(s);
        ConnectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private List<JellyfinView>? _cachedViews;
    private long _cachedViewsAtMs;
    private const long ViewsCacheTtlMs = 15_000;

    private void InvalidateViewsCache()
    {
        Volatile.Write(ref _cachedViews, null);
        Volatile.Write(ref _cachedViewsAtMs, 0);
    }

    public IReadOnlyList<JellyfinView>? TryGetCachedViews()
    {
        if (!IsConnected) return null;
        var cached = Volatile.Read(ref _cachedViews);
        if (cached is null) return null;
        if (Environment.TickCount64 - Volatile.Read(ref _cachedViewsAtMs) >= ViewsCacheTtlMs)
            return null;
        return cached.ToList();
    }

    public async Task<List<JellyfinView>> GetViewsAsync(CancellationToken ct = default)
    {
        if (TryGetCachedViews() is { } cached)
            return cached.ToList();

        var result = await GetAsync<JellyfinQueryResult>($"/Users/{UserId}/Views", ct).ConfigureAwait(false);
        var views = (result?.Items ?? new())
            .Select(i => new JellyfinView(i.Id, i.Name, i.Type))
            .ToList();
        if (IsConnected)
        {
            Volatile.Write(ref _cachedViews, views);
            Volatile.Write(ref _cachedViewsAtMs, Environment.TickCount64);
        }
        return views.ToList();
    }

    public async Task<List<JellyfinItem>> GetChildrenAsync(string parentId, CancellationToken ct = default)
    {
        var q = $"/Users/{UserId}/Items?ParentId={Uri.EscapeDataString(parentId)}&Recursive=false&EnableUserData=true&Fields=UserData,MediaSources,Overview,MediaType,RecursiveItemCount&SortBy=SortName&SortOrder=Ascending";
        var result = await GetAsync<JellyfinQueryResult>(q, ct).ConfigureAwait(false);
        return result?.Items ?? new();
    }

    public async Task<List<JellyfinItem>> GetResumeAsync(string? parentId, CancellationToken ct = default)
    {
        var q = $"/Users/{UserId}/Items/Resume?Limit=16&MediaTypes=Video";
        if (!string.IsNullOrEmpty(parentId))
            q += "&ParentId=" + Uri.EscapeDataString(parentId);
        var result = await GetAsync<JellyfinQueryResult>(q, ct).ConfigureAwait(false);
        return result?.Items ?? new();
    }

    public async Task<List<JellyfinItem>> SearchAsync(string query, string? parentId, CancellationToken ct = default)
    {
        var q = $"/Users/{UserId}/Items?SearchTerm={Uri.EscapeDataString(query)}&Recursive=true&IncludeItemTypes=Movie,Episode,Series,Season,Video,BoxSet&Fields=UserData&Limit=80";
        if (!string.IsNullOrEmpty(parentId))
            q += "&ParentId=" + Uri.EscapeDataString(parentId);
        var result = await GetAsync<JellyfinQueryResult>(q, ct).ConfigureAwait(false);
        return result?.Items ?? new();
    }

    public async Task<JellyfinItem?> GetItemAsync(string itemId, CancellationToken ct = default)
    {
        return await GetAsync<JellyfinItem>($"/Users/{UserId}/Items/{Uri.EscapeDataString(itemId)}", ct).ConfigureAwait(false);
    }

    /// <summary>Returns the direct-play URL without embedding credentials.</summary>
    public string GetStreamUrl(string itemId, string? mediaSourceId = null) =>
        BuildDirectPlayUrl(itemId, mediaSourceId, containerExtension: null);

    public string LastPlayMethod { get; private set; } = "DirectPlay";

    /// <summary>
    /// Picks a playable URL for mpv. Disc images cannot be HTTP-direct-played as a
    /// single file, so those go through Jellyfin remux/transcode. Containers mpv can
    /// decode natively (including RealMedia rm/rmvb) always DirectPlay — Jellyfin's
    /// device profile may otherwise force a TS remux that cannot carry rv40.
    /// </summary>
    public async Task<JellyfinPlaybackTarget> ResolvePlaybackAsync(string itemId, CancellationToken ct = default)
    {
        var info = await QueryPlaybackInfoAsync(itemId, ct).ConfigureAwait(false);
        var source = PickMediaSource(info?.MediaSources);
        var playSession = string.IsNullOrEmpty(info?.PlaySessionId)
            ? Guid.NewGuid().ToString("N")
            : info!.PlaySessionId!;
        _playSessionId = playSession;

        if (source is not null && CanMpvDirectPlay(source))
        {
            LastPlayMethod = "DirectPlay";
            var url = BuildDirectPlayUrl(itemId, source.Id, StreamFileExtension(source));
            _logger?.LogInformation(
                "Jellyfin DirectPlay {Item}: container={Container} ext={Ext}",
                itemId, source.Container, StreamFileExtension(source));
            return new JellyfinPlaybackTarget(url, LastPlayMethod, source.Id, playSession);
        }

        if (source is not null && NeedsServerTranscode(source))
        {
            LastPlayMethod = "DirectStream";
            var url = BuildRemuxUrl(itemId, source, playSession);
            _logger?.LogInformation(
                "Jellyfin remux {Item}: container={Container} videoType={VideoType} isoType={IsoType}",
                itemId, source.Container, source.VideoType, source.IsoType);
            return new JellyfinPlaybackTarget(url, LastPlayMethod, source.Id, playSession);
        }

        if (source is { SupportsDirectStream: true, SupportsDirectPlay: false })
        {
            LastPlayMethod = "DirectStream";
            var url = BuildRemuxUrl(itemId, source, playSession);
            return new JellyfinPlaybackTarget(url, LastPlayMethod, source.Id, playSession);
        }

        LastPlayMethod = "DirectPlay";
        return new JellyfinPlaybackTarget(
            BuildDirectPlayUrl(itemId, source?.Id, StreamFileExtension(source)),
            LastPlayMethod, source?.Id, playSession);
    }

    public async Task StopTranscodingAsync(string? playSessionId = null, CancellationToken ct = default)
    {
        var session = playSessionId ?? _playSessionId;
        var http = GetHttpClient();
        if (!IsConnected || http is null || string.IsNullOrEmpty(session) || string.IsNullOrEmpty(DeviceId))
            return;
        try
        {
            var q = $"/Videos/ActiveEncodings?deviceId={Uri.EscapeDataString(DeviceId)}&playSessionId={Uri.EscapeDataString(session)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, Combine(ServerUrl, q));
            ApplyAuthHeader(req, AccessToken);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Stop Jellyfin transcode failed");
        }
    }

    /// <summary>
    /// Headers for mpv's http-header-fields option when playing a URL returned by
    /// <see cref="GetStreamUrl"/>. Apply only to Jellyfin loads and clear for local media.
    /// </summary>
    public IReadOnlyList<string> GetPlaybackHttpHeaderFields() =>
        string.IsNullOrEmpty(AccessToken) ? Array.Empty<string>() : [$"X-Emby-Token: {AccessToken}"];

    public Task MarkPlayedAsync(string itemId, CancellationToken ct = default) =>
        PostSessionAsync($"/Users/{UserId}/PlayedItems/{Uri.EscapeDataString(itemId)}", new { }, ct);

    public async Task MarkUnplayedAsync(string itemId, CancellationToken ct = default)
    {
        var http = GetHttpClient();
        if (!IsConnected || http is null || string.IsNullOrEmpty(UserId) || string.IsNullOrEmpty(itemId)) return;
        try
        {
            var uri = $"{ServerUrl.TrimEnd('/')}/Users/{UserId}/PlayedItems/{Uri.EscapeDataString(itemId)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, uri);
            ApplyAuthHeader(req, AccessToken);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to mark item {ItemId} unplayed", itemId);
        }
    }

    /// <summary>Returns the image URL, optionally embedding auth token and tag for efficient client-side caching.</summary>
    public string GetImageUrl(string itemId, int width = 400, string? tag = null, bool includeToken = true)
    {
        var url = $"{ServerUrl.TrimEnd('/')}/Items/{Uri.EscapeDataString(itemId)}/Images/Primary?fillWidth={width}&quality=85";
        if (!string.IsNullOrEmpty(tag))
            url += $"&tag={Uri.EscapeDataString(tag)}";
        if (includeToken && !string.IsNullOrEmpty(AccessToken))
            url += $"&api_key={Uri.EscapeDataString(AccessToken)}";
        return url;
    }

    /// <summary>Downloads and caches an authenticated image, returning a local path usable by image controls.</summary>
    public async Task<string?> GetImagePathAsync(string itemId, int width = 400, CancellationToken ct = default)
    {
        var http = GetHttpClient();
        if (!IsConnected || http is null || string.IsNullOrEmpty(itemId)) return null;
        if (_missingImages.ContainsKey(itemId)) return null;

        var identity = ServerUrl + '\n' + UserId + '\n' + itemId + '\n' + width;
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        var path = Path.Combine(_imageCacheDirectory, $"{Convert.ToHexString(hash)}.img");
        if (File.Exists(path)) return path;

        using var req = new HttpRequestMessage(HttpMethod.Get, GetImageUrl(itemId, width, tag: null, includeToken: false));
        ApplyAuthHeader(req, AccessToken);
        await ImageDownloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            http = GetHttpClient();
            if (!IsConnected || http is null) return null;
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
                    _missingImages.TryAdd(itemId, 0);
                if (resp.StatusCode != System.Net.HttpStatusCode.NotFound)
                    _logger?.LogWarning("Jellyfin image request failed: {Status}", (int)resp.StatusCode);
                return null;
            }

            Directory.CreateDirectory(_imageCacheDirectory);
            if (Interlocked.Exchange(ref _cachePruned, 1) == 0)
                _ = Task.Run(PruneImageCache);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var source = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                 81920, FileOptions.Asynchronous))
                    await source.CopyToAsync(destination, ct).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
                return path;
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        finally
        {
            ImageDownloadGate.Release();
        }
    }

    private void PruneImageCache()
    {
        try
        {
            if (!Directory.Exists(_imageCacheDirectory)) return;
            var files = new DirectoryInfo(_imageCacheDirectory)
                .GetFiles("*.img")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();
            const int maxFiles = 500;
            const long maxBytes = 100L * 1024 * 1024;
            long totalBytes = 0;
            for (var i = 0; i < files.Count; i++)
            {
                totalBytes += files[i].Length;
                if (i >= maxFiles || totalBytes > maxBytes)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    internal string NewPlaySession()
    {
        if (string.IsNullOrEmpty(_playSessionId))
            _playSessionId = Guid.NewGuid().ToString("N");
        return _playSessionId;
    }

    internal string PlaySessionId => _playSessionId;

    internal async Task<bool> PostSessionAsync(string path, object body, CancellationToken ct)
    {
        if (!IsConnected || GetHttpClient() is null) return false;

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var http = GetHttpClient();
                if (!IsConnected || http is null) return false;
                using var req = new HttpRequestMessage(HttpMethod.Post, Combine(ServerUrl, path));
                ApplyAuthHeader(req, AccessToken);
                req.Content = JsonContent.Create(body);
                using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return true;

                if (!IsTransient(resp.StatusCode) || attempt == maxAttempts)
                {
                    _logger?.LogWarning("Jellyfin {Path} failed: {Status}", path, (int)resp.StatusCode);
                    return false;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (attempt == maxAttempts)
                {
                    _logger?.LogWarning(ex, "Jellyfin session post {Path} failed after retries", path);
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Jellyfin session post {Path} failed", path);
                return false;
            }

            await Task.Delay(RetryDelay(attempt), ct).ConfigureAwait(false);
        }
        return false;
    }

    private static bool IsTransient(System.Net.HttpStatusCode status) =>
        status is System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests ||
        (int)status >= 500;

    private static TimeSpan RetryDelay(int attempt) => TimeSpan.FromMilliseconds(250 * attempt);

    private async Task<T?> GetAsync<T>(string path, CancellationToken ct)
    {
        var http = GetHttpClient();
        if (!IsConnected || http is null) return default;
        using var req = new HttpRequestMessage(HttpMethod.Get, Combine(ServerUrl, path));
        ApplyAuthHeader(req, AccessToken);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false);
    }

    private HttpClient? GetHttpClient()
    {
        lock (_gate) return _http;
    }

    private void RecreateHttp(bool ignoreCert)
    {
        var handler = new HttpClientHandler();
        if (ignoreCert)
            handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
        var next = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        next.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpClient? previous;
        lock (_gate)
        {
            previous = _http;
            _http = next;
        }
        if (previous is not null)
        {
            _ = Task.Delay(TimeSpan.FromSeconds(25)).ContinueWith(_ =>
            {
                try { previous.Dispose(); } catch { }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void ApplyAuthHeader(HttpRequestMessage req, string? token)
    {
        var sb = new StringBuilder();
        sb.Append("MediaBrowser Client=\"QQQplayer\", Device=\"Windows\", DeviceId=\"").Append(DeviceId)
            .Append("\", Version=\"2.0.0\"");
        if (!string.IsNullOrEmpty(UserId))
            sb.Append(", UserId=\"").Append(UserId).Append('"');
        if (!string.IsNullOrEmpty(token))
            sb.Append(", Token=\"").Append(token).Append('"');
        var authVal = sb.ToString();
        req.Headers.TryAddWithoutValidation("Authorization", authVal);
        req.Headers.TryAddWithoutValidation("X-Emby-Authorization", authVal);
        if (!string.IsNullOrEmpty(token))
        {
            req.Headers.TryAddWithoutValidation("X-Emby-Token", token);
            req.Headers.TryAddWithoutValidation("X-MediaBrowser-Token", token);
        }
    }

    private async Task<JellyfinPlaybackInfo?> QueryPlaybackInfoAsync(string itemId, CancellationToken ct)
    {
        var http = GetHttpClient();
        if (!IsConnected || http is null) return null;
        try
        {
            var path = $"/Items/{Uri.EscapeDataString(itemId)}/PlaybackInfo?UserId={Uri.EscapeDataString(UserId)}";
            using var req = new HttpRequestMessage(HttpMethod.Post, Combine(ServerUrl, path));
            ApplyAuthHeader(req, AccessToken);
            req.Content = JsonContent.Create(new
            {
                UserId,
                StartTimeTicks = 0L,
                IsPlayback = true,
                AutoOpenLiveStream = true,
                MaxStreamingBitrate = 140_000_000,
                MaxStaticBitrate = 140_000_000,
                EnableDirectPlay = true,
                EnableDirectStream = true,
                EnableTranscoding = true,
                AllowVideoStreamCopy = true,
                AllowAudioStreamCopy = true,
                DeviceProfile = BuildDeviceProfile()
            });
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger?.LogWarning("Jellyfin PlaybackInfo failed: {Status}", (int)resp.StatusCode);
                return null;
            }
            return await resp.Content.ReadFromJsonAsync<JellyfinPlaybackInfo>(Json, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Jellyfin PlaybackInfo request failed for {Item}", itemId);
            return null;
        }
    }

    private static JellyfinMediaSource? PickMediaSource(List<JellyfinMediaSource>? sources)
    {
        if (sources is null || sources.Count == 0) return null;
        return sources
            .OrderByDescending(s => s.Bitrate ?? 0)
            .ThenByDescending(s => s.Size ?? 0)
            .First();
    }

    internal static bool NeedsServerTranscode(JellyfinMediaSource source)
    {
        if (IsDiscImage(source)) return true;
        if (CanMpvDirectPlay(source)) return false;
        return !source.SupportsDirectPlay && source.SupportsTranscoding;
    }

    internal static bool IsDiscImage(JellyfinMediaSource source)
    {
        var container = ContainerName(source);
        var videoType = (source.VideoType ?? string.Empty).Trim().ToLowerInvariant();
        var isoType = (source.IsoType ?? string.Empty).Trim().ToLowerInvariant();
        var path = (source.Path ?? string.Empty).Replace('/', '\\').ToLowerInvariant();

        if (videoType is "iso" or "bluray" or "dvd" or "hddvd") return true;
        if (isoType is "bluray" or "dvd") return true;
        if (container is "iso" or "img" or "bluray" or "bdmv" or "dvd" or "ifo" or "mpls") return true;
        if (path.EndsWith(".iso") || path.EndsWith(".img") || path.EndsWith(".iso.bdmv"))
            return true;
        if (path.Contains("\\bdmv\\") || path.EndsWith("\\bdmv") || path.Contains("\\video_ts\\"))
            return true;
        return false;
    }

    /// <summary>
    /// Containers libmpv/ffmpeg can open over HTTP without a server remux.
    /// RealMedia must DirectPlay: rv40 cannot be stream-copied into MPEG-TS.
    /// </summary>
    internal static bool CanMpvDirectPlay(JellyfinMediaSource source)
    {
        if (IsDiscImage(source)) return false;
        var container = ContainerName(source);
        var ext = StreamFileExtension(source);
        return IsMpvDirectPlayContainer(container) || IsMpvDirectPlayContainer(ext);
    }

    internal static bool IsMpvDirectPlayContainer(string? name) =>
        name is "mkv" or "webm" or "mp4" or "m4v" or "mov" or "qt"
            or "ts" or "m2ts" or "mts" or "mpegts" or "mpg" or "mpeg" or "vob"
            or "avi" or "flv" or "f4v" or "wmv" or "asf" or "ogv" or "ogg"
            or "3gp" or "3g2" or "rm" or "rmvb" or "divx" or "xvid"
            or "mxf" or "nsv" or "nut" or "wtv";

    internal static string ContainerName(JellyfinMediaSource source) =>
        (source.Container ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();

    internal static string? StreamFileExtension(JellyfinMediaSource? source)
    {
        if (source is null) return null;
        if (!string.IsNullOrWhiteSpace(source.Path))
        {
            var ext = Path.GetExtension(source.Path).TrimStart('.');
            if (!string.IsNullOrEmpty(ext))
                return ext.ToLowerInvariant();
        }

        var container = ContainerName(source);
        if (string.IsNullOrEmpty(container)) return null;
        // Jellyfin reports .rmvb files as container "rm".
        if (container == "rm") return "rmvb";
        if (container is "mpegts" or "m2ts" or "mts") return "ts";
        return container;
    }

    private string BuildDirectPlayUrl(string itemId, string? mediaSourceId, string? containerExtension)
    {
        var file = string.IsNullOrEmpty(containerExtension)
            ? "stream"
            : "stream." + containerExtension.TrimStart('.');
        var url = $"{ServerUrl}/Videos/{Uri.EscapeDataString(itemId)}/{file}?static=true";
        if (!string.IsNullOrEmpty(mediaSourceId))
            url += "&MediaSourceId=" + Uri.EscapeDataString(mediaSourceId);
        return url;
    }

    private string BuildRemuxUrl(string itemId, JellyfinMediaSource source, string playSession)
    {
        var mediaSourceId = source.Id ?? itemId;
        // Progressive MPEG-TS remux: copy video/audio bitstreams. mpv can decode
        // Blu-ray codecs; re-encoding on the server is what made playback stutter.
        return $"{ServerUrl}/Videos/{Uri.EscapeDataString(itemId)}/stream.ts" +
               $"?MediaSourceId={Uri.EscapeDataString(mediaSourceId)}" +
               $"&PlaySessionId={Uri.EscapeDataString(playSession)}" +
               "&Static=false&AllowVideoStreamCopy=true&AllowAudioStreamCopy=true" +
               "&VideoCodec=h264,hevc,mpeg2video,vc1,mpeg4,av1,vp9" +
               "&AudioCodec=ac3,eac3,dts,dca,truehd,pcm,flac,aac,mp3,opus" +
               "&TranscodingProtocol=http&TranscodingContainer=ts";
    }

    private static object BuildDeviceProfile() => new
    {
        Name = "QQQplayer",
        MaxStreamingBitrate = 140_000_000,
        MaxStaticBitrate = 140_000_000,
        DirectPlayProfiles = new object[]
        {
            new
            {
                Type = "Video",
                Container = "mkv,mp4,m4v,mov,webm,ts,m2ts,mts,mpegts,avi,flv,wmv,asf,ogv,3gp,mpg,mpeg,vob,rm,rmvb",
                VideoCodec = "h264,hevc,vp8,vp9,av1,mpeg2video,mpeg4,vc1,rv30,rv40,rv20",
                AudioCodec = "aac,mp3,ac3,eac3,flac,alac,dts,dca,truehd,pcm,opus,vorbis,cook,sipr,ra_144,ra_288"
            }
        },
        TranscodingProfiles = new object[]
        {
            new
            {
                Type = "Video",
                Container = "ts",
                Protocol = "http",
                VideoCodec = "h264,hevc,mpeg2video,vc1,mpeg4,av1,vp9",
                AudioCodec = "ac3,eac3,dts,dca,truehd,pcm,flac,aac,mp3,opus",
                Context = "Streaming",
                CopyTimestamps = true,
                EnableSubtitlesInManifest = false,
                BreakOnNonKeyFrames = false,
                MinSegments = 0
            },
            new
            {
                Type = "Video",
                Container = "ts",
                Protocol = "hls",
                VideoCodec = "h264,hevc,mpeg2video,vc1",
                AudioCodec = "ac3,eac3,aac,dts",
                Context = "Streaming",
                CopyTimestamps = true,
                EnableSubtitlesInManifest = true,
                BreakOnNonKeyFrames = false,
                MinSegments = 1
            }
        },
        ContainerProfiles = Array.Empty<object>(),
        CodecProfiles = Array.Empty<object>(),
        SubtitleProfiles = new object[]
        {
            new { Format = "srt", Method = "External" },
            new { Format = "ass", Method = "External" },
            new { Format = "subrip", Method = "External" },
            new { Format = "vtt", Method = "External" },
            new { Format = "pgs", Method = "Embed" },
            new { Format = "pgssub", Method = "Embed" }
        }
    };

    private static string NormalizeUrl(string url)
    {
        var t = url.Trim().TrimEnd('/');
        if (!t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            t = "http://" + t;
        return t;
    }

    private static string Combine(string server, string path) =>
        server.TrimEnd('/') + (path.StartsWith('/') ? path : "/" + path);

    private static string TrimError(string body)
    {
        var t = body.Replace('\n', ' ').Trim();
        return t.Length > 180 ? t[..180] + "…" : t;
    }

    public void Dispose()
    {
        Progress.Dispose();
        lock (_gate)
        {
            _http?.Dispose();
            _http = null;
        }
    }
}
