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
    private string _playSessionId = Guid.NewGuid().ToString("N");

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
        RecreateHttp(s.JellyfinIgnoreCertificateErrors);
        IsConnected = true;
    }

    public async Task<string?> ConnectAsync(string serverUrl, string userName, string password, bool ignoreCert, CancellationToken ct = default)
    {
        ServerUrl = NormalizeUrl(serverUrl);
        RecreateHttp(ignoreCert);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Combine(ServerUrl, "/Users/AuthenticateByName"));
            ApplyAuthHeader(req, token: null);
            req.Content = JsonContent.Create(new { Username = userName, Pw = password });
            using var resp = await _http!.SendAsync(req, ct).ConfigureAwait(false);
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
        var s = _settings.Load();
        s.JellyfinAccessToken = string.Empty;
        s.JellyfinUserId = string.Empty;
        _settings.Save(s);
        ConnectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<List<JellyfinView>> GetViewsAsync(CancellationToken ct = default)
    {
        var result = await GetAsync<JellyfinQueryResult>($"/Users/{UserId}/Views", ct).ConfigureAwait(false);
        return (result?.Items ?? new())
            .Select(i => new JellyfinView(i.Id, i.Name, i.Type))
            .ToList();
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
    public string GetStreamUrl(string itemId, string? mediaSourceId = null)
    {
        var url = $"{ServerUrl}/Videos/{Uri.EscapeDataString(itemId)}/stream?static=true";
        if (!string.IsNullOrEmpty(mediaSourceId))
            url += "&MediaSourceId=" + Uri.EscapeDataString(mediaSourceId);
        return url;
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
        if (!IsConnected || _http is null || string.IsNullOrEmpty(UserId) || string.IsNullOrEmpty(itemId)) return;
        try
        {
            var uri = $"{ServerUrl.TrimEnd('/')}/Users/{UserId}/PlayedItems/{Uri.EscapeDataString(itemId)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, uri);
            ApplyAuthHeader(req, AccessToken);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to mark item {ItemId} unplayed", itemId);
        }
    }

    /// <summary>Returns the image URL without embedding credentials.</summary>
    public string GetImageUrl(string itemId, int width = 400) =>
        $"{ServerUrl}/Items/{Uri.EscapeDataString(itemId)}/Images/Primary?fillWidth={width}&quality=85";

    /// <summary>Downloads and caches an authenticated image, returning a local path usable by image controls.</summary>
    public async Task<string?> GetImagePathAsync(string itemId, int width = 400, CancellationToken ct = default)
    {
        if (!IsConnected || _http is null || string.IsNullOrEmpty(itemId)) return null;
        var identity = ServerUrl + '\n' + UserId + '\n' + itemId + '\n' + width;
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        var path = Path.Combine(_imageCacheDirectory, $"{Convert.ToHexString(hash)}.img");
        if (File.Exists(path)) return path;

        using var req = new HttpRequestMessage(HttpMethod.Get, GetImageUrl(itemId, width));
        ApplyAuthHeader(req, AccessToken);
        await ImageDownloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger?.LogWarning("Jellyfin image request failed: {Status}", (int)resp.StatusCode);
                return null;
            }

            Directory.CreateDirectory(_imageCacheDirectory);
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

    internal string NewPlaySession()
    {
        _playSessionId = Guid.NewGuid().ToString("N");
        return _playSessionId;
    }

    internal string PlaySessionId => _playSessionId;

    internal async Task<bool> PostSessionAsync(string path, object body, CancellationToken ct)
    {
        if (!IsConnected || _http is null) return false;

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var http = _http;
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
        if (!IsConnected || _http is null) return default;
        using var req = new HttpRequestMessage(HttpMethod.Get, Combine(ServerUrl, path));
        ApplyAuthHeader(req, AccessToken);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false);
    }

    private void RecreateHttp(bool ignoreCert)
    {
        lock (_gate)
        {
            _http?.Dispose();
            var handler = new HttpClientHandler();
            if (ignoreCert)
                handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }
    }

    private void ApplyAuthHeader(HttpRequestMessage req, string? token)
    {
        var sb = new StringBuilder();
        sb.Append("MediaBrowser Client=\"QQPlayer\", Device=\"Windows\", DeviceId=\"").Append(DeviceId)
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
