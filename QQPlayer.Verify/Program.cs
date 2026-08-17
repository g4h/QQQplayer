using Microsoft.EntityFrameworkCore;
using QQPlayer.Core.Policies;
using QQPlayer.Core.Services;
using QQPlayer.Data;

namespace QQPlayer.Verify;

/// <summary>Console smoke harness for the Core/Data layers (no external test framework).</summary>
public static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        Console.WriteLine("== Qplayer core verification ==");
        return await RunAsync();
    }

    private static async Task<int> RunAsync()
    {
        Check("title-clean-movie",
            TitleCleaner.Clean("The.Movie.2020.1080p.BluRay.x264-GROUP.mkv") == "The Movie",
            $"got '{TitleCleaner.Clean("The.Movie.2020.1080p.BluRay.x264-GROUP.mkv")}'");
        Check("title-clean-episode",
            TitleCleaner.Clean("Show.Name.S01E02.1080p.WEB-DL.mkv") == "Show Name (S01E02)",
            $"got '{TitleCleaner.Clean("Show.Name.S01E02.1080p.WEB-DL.mkv")}'");
        Check("title-clean-spaces",
            TitleCleaner.Clean("Another_File__with..dots.720p.mkv") == "Another File with dots",
            $"got '{TitleCleaner.Clean("Another_File__with..dots.720p.mkv")}'");
        Check("season-episode-parse",
            TitleCleaner.ParseSeasonEpisode("show.s01e02.mkv") is (1, 2),
            $"got {TitleCleaner.ParseSeasonEpisode("show.s01e02.mkv")}");

        Check("resume-completed-null", ResumePolicy.GetResumePoint(500, 1000, true) is null);
        Check("resume-too-short-null", ResumePolicy.GetResumePoint(5, 1000, false) is null);
        Check("resume-at-end-null", ResumePolicy.GetResumePoint(990, 1000, false) is null);
        Check("resume-ok", ResumePolicy.GetResumePoint(300, 1000, false) == 300);
        Check("resume-fraction", Math.Abs(ResumePolicy.GetProgressFraction(250, 1000) - 0.25) < 1e-9);

        Check("whitelist-mp4", MediaFilePolicy.IsSupportedFile("a.mp4"));
        Check("whitelist-mkv", MediaFilePolicy.IsSupportedFile("a.mkv"));
        Check("whitelist-avi", MediaFilePolicy.IsSupportedFile("a.avi"));
        Check("whitelist-swf", MediaFilePolicy.IsSupportedFile("a.swf"));
        Check("whitelist-iso", MediaFilePolicy.IsSupportedFile("a.iso"));
        Check("whitelist-rejects-txt", !MediaFilePolicy.IsSupportedFile("a.txt"));

        var sampleSwf = @"E:\Code\Qflash\QFlashPlayer-web\1.swf";
        if (File.Exists(sampleSwf))
        {
            var swfRes = SwfProbe.Probe(sampleSwf);
            Check("swf-probe-duration", swfRes is not null && swfRes.Duration > 900 && swfRes.Duration < 920, $"got {swfRes?.Duration}");
            Check("swf-probe-codecs", swfRes is { VideoCodec: "swf", AudioCodec: "mp3" }, $"got {swfRes?.VideoCodec}/{swfRes?.AudioCodec}");
        }

        await SettingsRoundTripAsync();
        await LibraryAndHistoryAsync();

        Console.WriteLine($"\n{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string name, bool condition, string? detail = null)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine($"  PASS  {name}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"  FAIL  {name} {(detail is null ? "" : detail)}");
        }
    }

    private static Task SettingsRoundTripAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qplayer-verify-" + Guid.NewGuid().ToString("N"));
        var store = SettingsStore.ForApp(dir);
        var s = new AppSettings { DecodeMode = "nvdec", CompatibilityMode = false, UpscaleEnabled = true, InterpolationLevel = 1 };
        store.Save(s);
        var loaded = store.Load();
        Check("settings-roundtrip",
            loaded.DecodeMode == "nvdec" && loaded.UpscaleEnabled && loaded.InterpolationLevel == 1,
            $"got {loaded.DecodeMode}/{loaded.UpscaleEnabled}/{loaded.InterpolationLevel}");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static async Task LibraryAndHistoryAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "qplayer-verify-" + Guid.NewGuid().ToString("N") + ".db");
        DbInitializer.Initialize(DbInitializer.BuildConnectionString(dbPath));

        Func<QplayerDbContext> factory = () =>
        {
            var options = new DbContextOptionsBuilder<QplayerDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(dbPath))
                .Options;
            return new QplayerDbContext(options);
        };

        // Seed a fake media folder.
        var mediaDir = Path.Combine(Path.GetTempPath(), "qplayer-verify-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(mediaDir);
        var f1 = Path.Combine(mediaDir, "Movie.One.2020.1080p.mkv");
        var f2 = Path.Combine(mediaDir, "Show.S01E01.mkv");
        var f3 = Path.Combine(mediaDir, "ignored.txt");
        await File.WriteAllBytesAsync(f1, new byte[1024]);
        await File.WriteAllBytesAsync(f2, new byte[2048]);
        await File.WriteAllBytesAsync(f3, new byte[64]);

        var probe = new FakeProbe();
        var history = new PlaybackHistoryService(factory);
        var thumbnails = new ThumbnailService(factory, Path.Combine(Path.GetTempPath(), "qplayer-verify-thumbs-" + Guid.NewGuid().ToString("N")));
        var library = new MediaLibraryService(factory, thumbnails, probe, extractor: null);

        var folder = await library.AddFolderAsync(1, mediaDir, recursive: true);
        Check("add-folder", folder is not null);
        await library.RescanLibraryAsync();

        var items = await library.GetLibraryItemsAsync();
        Check("scan-indexes-2-files", items.Count == 2, $"got {items.Count}");
        var movie = items.FirstOrDefault(i => i.FileName.EndsWith("Movie.One.2020.1080p.mkv"));
        Check("scan-probes-duration", movie is { Duration: 600 } && movie.Width == 1920, $"got {movie?.Duration}/{movie?.Width}");
        Check("scan-cleans-title", movie?.Title == "Movie One", $"got '{movie?.Title}'");

        // Progress + resume.
        var mediaId = movie!.MediaId;
        await history.SaveProgressAsync(mediaId, 120, 600);
        var resume = await history.GetResumePointAsync(mediaId);
        Check("history-resume", resume == 120, $"got {resume}");
        await history.MarkCompletedAsync(mediaId, 600);
        Check("history-completed-no-resume", await history.GetResumePointAsync(mediaId) is null);
        await history.SaveProgressAsync(mediaId, 300, 600);
        Check("history-reopen-resume", await history.GetResumePointAsync(mediaId) == 300);

        // Watcher-style incremental op.
        var f4 = Path.Combine(mediaDir, "Added.Later.mkv");
        await File.WriteAllBytesAsync(f4, new byte[512]);
        await library.UpsertFileAsync(f4);
        items = await library.GetLibraryItemsAsync();
        Check("incremental-add", items.Count == 3, $"got {items.Count}");

        // Folder removal cascades.
        await library.RemoveFolderAsync(folder!.Id);
        items = await library.GetLibraryItemsAsync();
        Check("remove-folder-cascades", items.Count == 0, $"got {items.Count}");

        await library.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(dbPath);
        Directory.Delete(mediaDir, true);
    }

    private sealed class FakeProbe : IMediaProbe
    {
        public Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult<MediaProbeResult?>(new MediaProbeResult(600, 1920, 1080, "h264", "aac"));
    }
}
