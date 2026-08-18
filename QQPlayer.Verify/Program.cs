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
        Check("resume-too-short-null", ResumePolicy.GetResumePoint(3, 1000, false) is null);
        Check("resume-at-end-null", ResumePolicy.GetResumePoint(990, 1000, false) is null);
        Check("resume-ok", ResumePolicy.GetResumePoint(300, 1000, false) == 300);
        Check("resume-fraction", Math.Abs(ResumePolicy.GetProgressFraction(250, 1000) - 0.25) < 1e-9);

        Check("whitelist-mp4", MediaFilePolicy.IsSupportedFile("a.mp4"));
        Check("whitelist-mkv", MediaFilePolicy.IsSupportedFile("a.mkv"));
        Check("whitelist-avi", MediaFilePolicy.IsSupportedFile("a.avi"));
        Check("whitelist-swf", MediaFilePolicy.IsSupportedFile("a.swf"));
        Check("whitelist-iso", MediaFilePolicy.IsSupportedFile("a.iso"));
        Check("whitelist-rejects-txt", !MediaFilePolicy.IsSupportedFile("a.txt"));

        // Natural sort tests
        var listToSort = new List<string> { "ep10.mp4", "ep1.mp4", "ep2.mp4", "ep20.mp4" };
        listToSort.Sort(NaturalStringComparer.Instance);
        Check("natural-sort-numbers",
            listToSort[0] == "ep1.mp4" && listToSort[1] == "ep2.mp4" && listToSort[2] == "ep10.mp4" && listToSort[3] == "ep20.mp4",
            $"got {string.Join(", ", listToSort)}");

        var sampleSwf = @"E:\Code\Qflash\QFlashPlayer-web\1.swf";
        if (File.Exists(sampleSwf))
        {
            var swfRes = SwfProbe.Probe(sampleSwf);
            Check("swf-probe-duration", swfRes is not null && swfRes.Duration > 900 && swfRes.Duration < 920, $"got {swfRes?.Duration}");
            Check("swf-probe-codecs", swfRes is { VideoCodec: "swf", AudioCodec: "mp3" }, $"got {swfRes?.VideoCodec}/{swfRes?.AudioCodec}");
        }

        await SettingsRoundTripAsync();
        await LibraryAndHistoryAsync();
        await AdjacentMediaAsync();
        await FavoriteFoldersTestAsync();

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
        var s = new AppSettings { DecodeMode = "nvdec", CompatibilityMode = false, UpscaleEnabled = true, InterpolationLevel = 1, AutoPlayNext = true, ThemeSkin = "vivid_azure" };
        store.Save(s);
        var loaded = store.Load();
        Check("settings-roundtrip",
            loaded.DecodeMode == "nvdec" && loaded.UpscaleEnabled && loaded.InterpolationLevel == 1 && loaded.AutoPlayNext && loaded.ThemeSkin == "vivid_azure",
            $"got {loaded.DecodeMode}/{loaded.UpscaleEnabled}/{loaded.InterpolationLevel}/{loaded.AutoPlayNext}/{loaded.ThemeSkin}");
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

        // Test SetMediaCompletedAsync and persistence
        await library.SetMediaCompletedAsync(mediaId, true, 600);
        var itemAfterWatched = (await library.GetLibraryItemsAsync()).First(i => i.MediaId == mediaId);
        Check("media-set-completed-true", itemAfterWatched.Completed == true, $"got {itemAfterWatched.Completed}");
        await library.SetMediaCompletedAsync(mediaId, false);
        var itemAfterUnwatched = (await library.GetLibraryItemsAsync()).First(i => i.MediaId == mediaId);
        Check("media-set-completed-false", itemAfterUnwatched.Completed == false, $"got {itemAfterUnwatched.Completed}");

        // Save progress again to test continue watching
        await history.SaveProgressAsync(mediaId, 300, 600);

        // Watcher-style incremental op.
        var f4 = Path.Combine(mediaDir, "Added.Later.mkv");
        await File.WriteAllBytesAsync(f4, new byte[512]);
        await library.UpsertFileAsync(f4);
        items = await library.GetLibraryItemsAsync();
        Check("incremental-add", items.Count == 3, $"got {items.Count}");

        // Test library summaries and continue watching
        var summaries = await library.GetLibrarySummariesWithContinueWatchingAsync();
        Check("summary-library-count", summaries.Count == 1);
        Check("summary-media-count", summaries[0].MediaCount == 3, $"got {summaries[0].MediaCount}");
        Check("summary-cw-count", summaries[0].ContinueWatching.Count == 1, $"got {summaries[0].ContinueWatching.Count}");

        // Folder removal cascades.
        await library.RemoveFolderAsync(folder!.Id);
        items = await library.GetLibraryItemsAsync();
        Check("remove-folder-cascades", items.Count == 0, $"got {items.Count}");

        var cwAfterRemove = await library.GetContinueWatchingAsync(1);
        Check("cw-after-remove-folder-empty", cwAfterRemove.Count == 0, $"got {cwAfterRemove.Count}");
        var summariesAfterRemove = await library.GetLibrarySummariesWithContinueWatchingAsync();
        Check("summary-cw-after-remove-empty", summariesAfterRemove[0].ContinueWatching.Count == 0, $"got {summariesAfterRemove[0].ContinueWatching.Count}");

        // Test CleanupOrphanFilesAsync
        var f5 = Path.Combine(mediaDir, "Orphan.mkv");
        await File.WriteAllBytesAsync(f5, new byte[512]);
        var folder2 = await library.AddFolderAsync(1, mediaDir, recursive: true);
        await library.UpsertFileAsync(f5);
        var orphanMedia = (await library.GetLibraryItemsAsync()).First();
        await history.SaveProgressAsync(orphanMedia.MediaId, 100, 500);

        // Manually delete folder row from db to simulate leftover orphan
        await using (var db = factory())
        {
            var folderRow = await db.LibraryFolders.FindAsync(folder2!.Id);
            if (folderRow != null) { db.LibraryFolders.Remove(folderRow); await db.SaveChangesAsync(); }
        }

        var cleanedCount = await library.CleanupOrphanFilesAsync();
        Check("cleanup-orphans-removed", cleanedCount >= 1, $"got {cleanedCount}");
        var cwAfterOrphanClean = await library.GetContinueWatchingAsync(1);
        Check("cw-after-orphan-clean-empty", cwAfterOrphanClean.Count == 0, $"got {cwAfterOrphanClean.Count}");

        await library.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(dbPath);
        Directory.Delete(mediaDir, true);
    }

    private static async Task AdjacentMediaAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "qplayer-verify-adj-" + Guid.NewGuid().ToString("N") + ".db");
        DbInitializer.Initialize(DbInitializer.BuildConnectionString(dbPath));

        Func<QplayerDbContext> factory = () =>
        {
            var options = new DbContextOptionsBuilder<QplayerDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(dbPath))
                .Options;
            return new QplayerDbContext(options);
        };

        var mediaDir = Path.Combine(Path.GetTempPath(), "qplayer-verify-adj-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(mediaDir);
        var f1 = Path.Combine(mediaDir, "Episode 1.mp4");
        var f2 = Path.Combine(mediaDir, "Episode 2.mp4");
        var f3 = Path.Combine(mediaDir, "Episode 10.mp4");
        var fOther = Path.Combine(mediaDir, "readme.txt");
        await File.WriteAllBytesAsync(f1, new byte[64]);
        await File.WriteAllBytesAsync(f2, new byte[64]);
        await File.WriteAllBytesAsync(f3, new byte[64]);
        await File.WriteAllBytesAsync(fOther, new byte[64]);

        var probe = new FakeProbe();
        var thumbnails = new ThumbnailService(factory, Path.Combine(Path.GetTempPath(), "qplayer-verify-adj-thumbs-" + Guid.NewGuid().ToString("N")));
        var library = new MediaLibraryService(factory, thumbnails, probe, extractor: null);

        // Test adjacent on non-indexed files directly
        var nextFrom1 = await library.GetAdjacentByPathAsync(f1, 1);
        Check("adjacent-next-from-1-is-2", nextFrom1?.FileName == "Episode 2.mp4", $"got {nextFrom1?.FileName}");

        var nextFrom2 = await library.GetAdjacentByPathAsync(f2, 1);
        Check("adjacent-next-from-2-is-10", nextFrom2?.FileName == "Episode 10.mp4", $"got {nextFrom2?.FileName}");

        var nextFrom10 = await library.GetAdjacentByPathAsync(f3, 1);
        Check("adjacent-next-from-10-is-null", nextFrom10 is null);

        var prevFrom10 = await library.GetAdjacentByPathAsync(f3, -1);
        Check("adjacent-prev-from-10-is-2", prevFrom10?.FileName == "Episode 2.mp4", $"got {prevFrom10?.FileName}");

        var prevFrom1 = await library.GetAdjacentByPathAsync(f1, -1);
        Check("adjacent-prev-from-1-is-null", prevFrom1 is null);

        // Now test when added to library
        var folder = await library.AddFolderAsync(1, mediaDir, recursive: false);
        await library.RescanLibraryAsync();

        var items = await library.GetLibraryItemsAsync();
        var ep1 = items.FirstOrDefault(x => x.FileName == "Episode 1.mp4");
        Check("adjacent-indexed-ep1-found", ep1 is not null);

        if (ep1 is not null)
        {
            var adjNext = await library.GetAdjacentAsync(ep1.MediaId, 1);
            Check("adjacent-indexed-next-is-2", adjNext?.FileName == "Episode 2.mp4", $"got {adjNext?.FileName}");
        }

        await library.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(dbPath);
        Directory.Delete(mediaDir, true);
    }

    private static async Task FavoriteFoldersTestAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "qplayer-verify-fav-" + Guid.NewGuid().ToString("N") + ".db");
        var conn = DbInitializer.BuildConnectionString(dbPath);
        DbInitializer.Initialize(conn);

        Func<QplayerDbContext> factory = () =>
        {
            var opt = new DbContextOptionsBuilder<QplayerDbContext>().UseSqlite(conn).Options;
            return new QplayerDbContext(opt);
        };

        var mediaDir = Path.Combine(Path.GetTempPath(), "qplayer-verify-fav-media-" + Guid.NewGuid().ToString("N"));
        var subDir1 = Path.Combine(mediaDir, "Season 1");
        var subDir2 = Path.Combine(mediaDir, "Movies");
        Directory.CreateDirectory(subDir1);
        Directory.CreateDirectory(subDir2);
        await File.WriteAllBytesAsync(Path.Combine(subDir1, "s01e01.mp4"), new byte[64]);
        await File.WriteAllBytesAsync(Path.Combine(subDir1, "s01e02.mp4"), new byte[64]);
        await File.WriteAllBytesAsync(Path.Combine(subDir2, "movie.mp4"), new byte[64]);

        var probe = new FakeProbe();
        var thumbnails = new ThumbnailService(factory, Path.Combine(Path.GetTempPath(), "qplayer-verify-fav-thumbs-" + Guid.NewGuid().ToString("N")));
        var library = new MediaLibraryService(factory, thumbnails, probe, extractor: null);

        var folder = await library.AddFolderAsync(1, mediaDir, recursive: true);
        await library.RescanLibraryAsync();

        // 1. Initially not favorited
        Check("fav-initial-false", !await library.IsFavoriteFolderAsync(1, subDir1));

        // 2. Toggle favorite ON
        var nowFav = await library.ToggleFavoriteFolderAsync(1, subDir1, "第一季");
        Check("fav-toggle-on", nowFav);
        Check("fav-is-fav-true", await library.IsFavoriteFolderAsync(1, subDir1));

        // 3. GetFavoritePaths contains path
        var paths = await library.GetFavoritePathsAsync(1);
        Check("fav-paths-contains", paths.Contains(subDir1));

        // 4. Summaries
        var summaries = await library.GetFavoriteFolderSummariesAsync();
        Check("fav-summaries-count-1", summaries.Count == 1);
        var s1 = summaries.FirstOrDefault(x => x.Path.Equals(subDir1, StringComparison.OrdinalIgnoreCase));
        Check("fav-summary-name", s1?.Name == "第一季", $"got {s1?.Name}");
        Check("fav-summary-media-count", s1?.MediaCount == 2, $"got {s1?.MediaCount}");

        // 5. Toggle favorite OFF
        var nowNotFav = await library.ToggleFavoriteFolderAsync(1, subDir1);
        Check("fav-toggle-off", !nowNotFav);
        Check("fav-is-fav-false", !await library.IsFavoriteFolderAsync(1, subDir1));

        var pathsEmpty = await library.GetFavoritePathsAsync(1);
        Check("fav-paths-empty", pathsEmpty.Count == 0);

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
