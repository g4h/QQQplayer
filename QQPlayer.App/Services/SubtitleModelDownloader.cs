using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace QQPlayer.App.Services;

/// <summary>Downloads translation models from Hugging Face / hf-mirror / ModelScope into the local models folder.</summary>
public static class SubtitleModelDownloader
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("QQPlayer/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return http;
    }

    public static async Task<string> DownloadAsync(
        SubtitleLlmOption option,
        Action<string>? progress,
        CancellationToken ct)
    {
        var folder = Path.Combine(SubtitleLlmCatalog.GetModelsRoot(), option.FolderName);
        Directory.CreateDirectory(folder);
        EnsureDiskSpace(folder, option);

        var files = option.Files;
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var dest = Path.Combine(folder, file.LocalName);
            var label = files.Count > 1
                ? $"{option.DisplayName} ({i + 1}/{files.Count})"
                : option.DisplayName;
            if (await IsVerifiedAsync(dest, file, option.IsGguf, label, progress, ct).ConfigureAwait(false))
                continue;

            var partial = dest + ".partial";
            var urls = SubtitleLlmCatalog.GetDownloadUrls(option, file.RemotePath);
            Exception? last = null;
            var ok = false;
            foreach (var url in urls)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    progress?.Invoke($"正在连接 {label}…");
                    await DownloadOneAsync(url, dest, partial, file.ExpectedBytes, label, progress, ct).ConfigureAwait(false);
                    if (option.IsGguf && !IsLikelyValidGguf(dest))
                        throw new InvalidDataException("下载的文件不是有效的 GGUF");
                    progress?.Invoke($"正在校验 {label}…");
                    if (!await VerifySha256Async(dest, file.Sha256, ct).ConfigureAwait(false))
                    {
                        TryDelete(dest);
                        TryDelete(dest + ".ok");
                        throw new InvalidDataException("模型校验失败，文件可能不完整或被篡改");
                    }
                    if (file.ExpectedBytes > 0 && new FileInfo(dest).Length != file.ExpectedBytes)
                    {
                        TryDelete(dest);
                        throw new InvalidDataException("模型大小与预期不符");
                    }
                    WriteOkMarker(dest, file.Sha256);
                    ok = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                }
            }

            if (!ok)
                throw last ?? new IOException("模型下载失败");
        }

        progress?.Invoke($"{option.DisplayName} 下载完成");
        return option.IsGguf || option.Backend == "whisper-ggml"
            ? Path.Combine(folder, option.RemoteFile)
            : folder;
    }

    public static void EnsureDiskSpace(string folder, SubtitleLlmOption option)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        if (string.IsNullOrEmpty(root)) return;
        try
        {
            var drive = new DriveInfo(root);
            var need = option.ExpectedBytes + 256L * 1024 * 1024;
            if (drive.IsReady && drive.AvailableFreeSpace < need)
            {
                var have = drive.AvailableFreeSpace / (1024.0 * 1024 * 1024);
                var want = need / (1024.0 * 1024 * 1024);
                throw new IOException($"磁盘空间不足：需要约 {want:0.0} GB，当前仅剩 {have:0.0} GB");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // Drive query failed; let the download attempt proceed.
        }
    }

    private static async Task DownloadOneAsync(
        string url,
        string dest,
        string partial,
        long expectedBytes,
        string label,
        Action<string>? progress,
        CancellationToken ct)
    {
        long existing = 0;
        if (File.Exists(partial))
        {
            try { existing = new FileInfo(partial).Length; } catch { existing = 0; }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0)
            request.Headers.Range = new RangeHeaderValue(existing, null);

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            TryDelete(partial);
            existing = 0;
            using var retry = new HttpRequestMessage(HttpMethod.Get, url);
            using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            retryCts.CancelAfter(TimeSpan.FromSeconds(25));
            using var retryResp = await Http.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, retryCts.Token)
                .ConfigureAwait(false);
            retryResp.EnsureSuccessStatusCode();
            await WriteStreamAsync(retryResp, dest, partial, 0, expectedBytes, label, progress, ct).ConfigureAwait(false);
            return;
        }

        response.EnsureSuccessStatusCode();

        var isPartial = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (!isPartial)
            existing = 0;

        await WriteStreamAsync(response, dest, partial, existing, expectedBytes, label, progress, ct).ConfigureAwait(false);
    }

    private static async Task WriteStreamAsync(
        HttpResponseMessage response,
        string dest,
        string partial,
        long existing,
        long expectedBytes,
        string label,
        Action<string>? progress,
        CancellationToken ct)
    {
        var contentLength = response.Content.Headers.ContentLength;
        var total = contentLength is { } len ? existing + len : Math.Max(expectedBytes, 1);

        var mode = existing > 0 ? FileMode.Append : FileMode.Create;
        long downloaded;
        await using (var output = new FileStream(partial, mode, FileAccess.Write, FileShare.Read, 256 * 1024, useAsync: true))
        {
            if (existing == 0)
                output.SetLength(0);

            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[256 * 1024];
            downloaded = existing;
            var lastReport = DateTime.UtcNow;
            int read;
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stallCts.CancelAfter(TimeSpan.FromMinutes(2));
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), stallCts.Token).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                downloaded += read;
                stallCts.CancelAfter(TimeSpan.FromMinutes(2));
                if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 400)
                {
                    lastReport = DateTime.UtcNow;
                    progress?.Invoke(FormatProgress(label, downloaded, total));
                }
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
        }

        var minAccept = expectedBytes > 0 && expectedBytes < 50L * 1024 * 1024
            ? Math.Max(256, expectedBytes / 2)
            : 50L * 1024 * 1024;
        if (downloaded < minAccept)
        {
            TryDelete(partial);
            throw new IOException("下载文件过小，可能被中断或源不可用");
        }

        if (File.Exists(dest))
            File.Delete(dest);
        File.Move(partial, dest);
    }

    public static string FormatSizeMb(int mb) =>
        mb >= 1000 ? $"{mb / 1024.0:0.0} GB" : $"{mb} MB";

    private static string FormatProgress(string name, long downloaded, long total)
    {
        var pct = total > 0 ? Math.Clamp(100.0 * downloaded / total, 0, 99.9) : 0;
        return $"正在下载 {name}… {pct:0.#}% ({FormatBytes(downloaded)} / {FormatBytes(total)})";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
        return $"{bytes / (1024.0 * 1024):0} MB";
    }

    private static async Task<bool> IsVerifiedAsync(
        string dest,
        SubtitleModelFile file,
        bool requireGguf,
        string label,
        Action<string>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(dest)) return false;
        if (requireGguf && !IsLikelyValidGguf(dest)) return false;

        long length;
        try { length = new FileInfo(dest).Length; }
        catch { return false; }

        if (file.ExpectedBytes > 0 && length != file.ExpectedBytes)
            return false;

        var marker = dest + ".ok";
        try
        {
            if (File.Exists(marker) &&
                string.Equals(File.ReadAllText(marker).Trim(), file.Sha256, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }

        progress?.Invoke($"正在校验 {label}…");
        if (!await VerifySha256Async(dest, file.Sha256, ct).ConfigureAwait(false))
            return false;
        WriteOkMarker(dest, file.Sha256);
        return true;
    }

    private static async Task<bool> VerifySha256Async(string path, string expected, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expected)) return false;
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return hex.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteOkMarker(string dest, string sha256)
    {
        try { File.WriteAllText(dest + ".ok", sha256); } catch { }
    }

    private static bool IsLikelyValidGguf(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length < 50 * 1024 * 1024)
                return false;
            using var fs = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            return fs.Read(magic) == 4 && magic[0] == (byte)'G' && magic[1] == (byte)'G' && magic[2] == (byte)'U' && magic[3] == (byte)'F';
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
