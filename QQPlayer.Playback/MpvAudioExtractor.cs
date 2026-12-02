using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using QQPlayer.Playback.Interop;

namespace QQPlayer.Playback;

/// <summary>
/// Decodes a media file's audio to 16 kHz mono WAV. Prefers ffmpeg (fast, accurate),
/// then a headless libmpv PCM dump. Encoding mode (<c>o=</c>) is last-resort: many
/// player-oriented libmpv builds cannot mux WAV.
/// </summary>
public static class MpvAudioExtractor
{
    private static readonly object FfmpegGate = new();
    private static string? _ffmpegPath;
    private static bool _ffmpegResolved;

    public static bool ExtractWav16kMono(
        string mediaPath,
        string outputWav,
        IEnumerable<string>? httpHeaders,
        ILogger? logger,
        CancellationToken ct,
        double startSeconds = 0,
        double endSeconds = 0,
        Action<double, double>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || string.IsNullOrWhiteSpace(outputWav))
            return false;

        var dir = Path.GetDirectoryName(outputWav);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        try { if (File.Exists(outputWav)) File.Delete(outputWav); } catch { }

        if (TryExtractFfmpeg(mediaPath, outputWav, httpHeaders, logger, ct, startSeconds, endSeconds, progress))
            return WavLooksValid(outputWav);

        if (TryExtractMpvPcm(mediaPath, outputWav, httpHeaders, logger, ct, startSeconds, endSeconds, progress))
            return WavLooksValid(outputWav);

        if (TryExtractMpvEncode(mediaPath, outputWav, httpHeaders, logger, ct, startSeconds, endSeconds, progress))
            return WavLooksValid(outputWav);

        logger?.LogWarning("Audio extract failed for {Path} (ffmpeg/pcm/encode all missed)", mediaPath);
        return false;
    }

    private static bool TryExtractFfmpeg(
        string mediaPath,
        string outputWav,
        IEnumerable<string>? httpHeaders,
        ILogger? logger,
        CancellationToken ct,
        double startSeconds,
        double endSeconds,
        Action<double, double>? progress)
    {
        var ffmpeg = ResolveFfmpeg();
        if (ffmpeg is null) return false;

        var slice = endSeconds > startSeconds + 0.2;
        var duration = slice ? endSeconds - startSeconds : 0;
        try
        {
            using var proc = new Process();
            proc.StartInfo.FileName = ffmpeg;
            proc.StartInfo.UseShellExecute = false;
            proc.StartInfo.CreateNoWindow = true;
            proc.StartInfo.RedirectStandardError = true;
            proc.StartInfo.RedirectStandardOutput = true;
            proc.StartInfo.RedirectStandardInput = true;
            var args = proc.StartInfo.ArgumentList;
            args.Add("-hide_banner");
            args.Add("-nostdin");
            args.Add("-y");
            args.Add("-loglevel");
            args.Add("error");
            args.Add("-progress");
            args.Add("pipe:1");
            if (startSeconds > 0.05)
            {
                args.Add("-ss");
                args.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            }
            var headerValue = httpHeaders is null
                ? string.Empty
                : string.Join("\r\n", httpHeaders.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (!string.IsNullOrEmpty(headerValue))
            {
                if (!headerValue.EndsWith("\r\n", StringComparison.Ordinal))
                    headerValue += "\r\n";
                args.Add("-headers");
                args.Add(headerValue);
            }
            args.Add("-i");
            args.Add(mediaPath);
            if (slice)
            {
                args.Add("-t");
                args.Add(duration.ToString("0.###", CultureInfo.InvariantCulture));
            }
            args.Add("-vn");
            args.Add("-sn");
            args.Add("-ac");
            args.Add("1");
            args.Add("-ar");
            args.Add("16000");
            args.Add("-c:a");
            args.Add("pcm_s16le");
            args.Add("-f");
            args.Add("wav");
            args.Add(outputWav);

            if (!proc.Start())
                return false;

            var lastReport = DateTime.MinValue;
            proc.OutputDataReceived += (_, e) =>
            {
                if (progress is null || duration <= 0 || string.IsNullOrEmpty(e.Data)) return;
                if (!TryParseFfmpegTime(e.Data, out var seconds)) return;
                if ((DateTime.UtcNow - lastReport).TotalMilliseconds < 250) return;
                lastReport = DateTime.UtcNow;
                progress(seconds, duration);
            };
            proc.BeginOutputReadLine();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            var timeout = slice ? TimeSpan.FromSeconds(60) : TimeSpan.FromHours(3);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            try
            {
                proc.WaitForExitAsync(linked.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                logger?.LogWarning("ffmpeg audio extract timed out for {Path}", mediaPath);
                return false;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            var stderr = "";
            try { stderr = stderrTask.GetAwaiter().GetResult(); } catch { }
            if (proc.ExitCode != 0)
            {
                logger?.LogWarning("ffmpeg audio extract exit {Code} for {Path}: {Err}",
                    proc.ExitCode, mediaPath, Truncate(stderr, 300));
                return false;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "ffmpeg audio extract failed for {Path}", mediaPath);
            return false;
        }
    }

    private static bool TryExtractMpvPcm(
        string mediaPath,
        string outputWav,
        IEnumerable<string>? httpHeaders,
        ILogger? logger,
        CancellationToken ct,
        double startSeconds,
        double endSeconds,
        Action<double, double>? progress)
    {
        try { if (File.Exists(outputWav)) File.Delete(outputWav); } catch { }
        return RunMpvDump(mediaPath, outputWav, httpHeaders, logger, ct, startSeconds, endSeconds, progress, encoding: false);
    }

    private static bool TryExtractMpvEncode(
        string mediaPath,
        string outputWav,
        IEnumerable<string>? httpHeaders,
        ILogger? logger,
        CancellationToken ct,
        double startSeconds,
        double endSeconds,
        Action<double, double>? progress)
    {
        try { if (File.Exists(outputWav)) File.Delete(outputWav); } catch { }
        return RunMpvDump(mediaPath, outputWav, httpHeaders, logger, ct, startSeconds, endSeconds, progress, encoding: true);
    }

    private static bool RunMpvDump(
        string mediaPath,
        string outputWav,
        IEnumerable<string>? httpHeaders,
        ILogger? logger,
        CancellationToken ct,
        double startSeconds,
        double endSeconds,
        Action<double, double>? progress,
        bool encoding)
    {
        using var mpv = new MpvInstance(logger);
        try
        {
            void TryOpt(string name, string value)
            {
                try { mpv.SetOption(name, value); }
                catch (Exception ex) { logger?.LogDebug(ex, "mpv extract option {Name}={Value} ignored", name, value); }
            }

            mpv.SetOption("vo", "null");
            mpv.SetOption("vid", "no");
            mpv.SetOption("terminal", "no");
            mpv.SetOption("osc", "no");
            TryOpt("sid", "no");
            TryOpt("aid", "auto");
            TryOpt("audio-channels", "mono");
            TryOpt("audio-samplerate", "16000");
            TryOpt("af", "lavfi=[aresample=16000,aformat=sample_fmts=s16:channel_layouts=mono]");
            TryOpt("network-timeout", "90");
            TryOpt("hr-seek", "yes");
            if (encoding)
            {
                mpv.SetOption("o", outputWav);
                TryOpt("of", "wav");
                TryOpt("oac", "pcm_s16le");
            }
            else
            {
                mpv.SetOption("ao", "pcm");
                TryOpt("ao-pcm-file", outputWav);
                TryOpt("ao-pcm-waveheader", "yes");
                TryOpt("untimed", "yes");
                TryOpt("video-sync", "desync");
                TryOpt("audio-buffer", "0");
                TryOpt("speed", "100");
            }
            if (startSeconds > 0.05)
                mpv.SetOption("start", startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            if (endSeconds > startSeconds + 0.2)
                mpv.SetOption("end", endSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            mpv.Initialize();

            var headerValue = httpHeaders is null
                ? string.Empty
                : string.Join(',', httpHeaders.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (!string.IsNullOrEmpty(headerValue))
                mpv.SetPropertyString("http-header-fields", headerValue);

            var done = new TaskCompletionSource<(bool Ok, int Reason, int Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnEnd(int reason, int error)
            {
                var ok = reason != MpvNative.END_FILE_REASON_ERROR;
                done.TrySetResult((ok, reason, error));
            }
            mpv.OnEndFile += OnEnd;
            mpv.StartEventPump();
            var extractDur = Math.Max(0, endSeconds - startSeconds);
            var extractPos = 0.0;
            var lastReport = DateTime.MinValue;
            void ReportExtract()
            {
                if (progress is null || extractDur <= 0) return;
                if ((DateTime.UtcNow - lastReport).TotalMilliseconds < 250) return;
                lastReport = DateTime.UtcNow;
                progress(extractPos, extractDur);
            }
            mpv.Observe("duration", MpvNative.FORMAT_DOUBLE, c =>
            {
                if (c.Value is double d && d > 0 && extractDur <= 0)
                    extractDur = d;
            });
            mpv.Observe("time-pos", MpvNative.FORMAT_DOUBLE, c =>
            {
                if (c.Value is not double d || d < 0) return;
                extractPos = startSeconds > 0.05 ? d - startSeconds : d;
                if (extractPos < 0) extractPos = 0;
                ReportExtract();
            });
            try
            {
                var load = mpv.TryCommand("loadfile", mediaPath, "replace");
                if (load < 0)
                {
                    logger?.LogWarning("mpv {Mode} loadfile failed ({Err}) for {Path}",
                        encoding ? "encode" : "pcm", MpvNative.ErrorString(load), mediaPath);
                    return false;
                }
                var slice = endSeconds > startSeconds + 0.2;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (slice)
                    linked.CancelAfter(TimeSpan.FromSeconds(90));
                try
                {
                    done.Task.Wait(linked.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    logger?.LogWarning("mpv {Mode} extract timed out for {Path}", encoding ? "encode" : "pcm", mediaPath);
                    return false;
                }
                var result = done.Task.Result;
                if (!result.Ok)
                {
                    logger?.LogWarning("mpv {Mode} extract end-file error {Err} (reason {Reason}) for {Path}",
                        encoding ? "encode" : "pcm",
                        MpvNative.ErrorString(result.Error),
                        result.Reason,
                        mediaPath);
                    return false;
                }
            }
            finally
            {
                mpv.OnEndFile -= OnEnd;
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "mpv {Mode} extract failed for {Path}", encoding ? "encode" : "pcm", mediaPath);
            return false;
        }
    }

    private static string? ResolveFfmpeg()
    {
        lock (FfmpegGate)
        {
            if (_ffmpegResolved) return _ffmpegPath;
            _ffmpegResolved = true;
            var names = new[] { "ffmpeg.exe", "ffmpeg" };
            var dirs = new List<string>();
            try
            {
                var baseDir = AppContext.BaseDirectory;
                if (!string.IsNullOrEmpty(baseDir)) dirs.Add(baseDir);
            }
            catch { }
            try
            {
                var procDir = Path.GetDirectoryName(Environment.ProcessPath);
                if (!string.IsNullOrEmpty(procDir)) dirs.Add(procDir);
            }
            catch { }
            dirs.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Qplayer", "tools"));

            foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var name in names)
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                    {
                        _ffmpegPath = candidate;
                        return _ffmpegPath;
                    }
                }
            }

            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var name in names)
                {
                    try
                    {
                        var candidate = Path.Combine(dir.Trim(), name);
                        if (File.Exists(candidate))
                        {
                            _ffmpegPath = candidate;
                            return _ffmpegPath;
                        }
                    }
                    catch { }
                }
            }
            return null;
        }
    }

    private static bool TryParseFfmpegTime(string line, out double seconds)
    {
        seconds = 0;
        const string usKey = "out_time_us=";
        const string msKey = "out_time_ms=";
        if (line.StartsWith(usKey, StringComparison.Ordinal) &&
            long.TryParse(line.AsSpan(usKey.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) &&
            us > 0)
        {
            seconds = us / 1_000_000.0;
            return true;
        }
        if (line.StartsWith(msKey, StringComparison.Ordinal) &&
            long.TryParse(line.AsSpan(msKey.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) &&
            ms > 0)
        {
            seconds = ms / 1000.0;
            return true;
        }
        return false;
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var t = text.Trim();
        return t.Length <= max ? t : t[..max];
    }

    private static bool WavLooksValid(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 1024;
        }
        catch
        {
            return false;
        }
    }
}
