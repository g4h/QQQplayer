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
        await DictionaryServiceTestAsync();
        await LibraryAndHistoryAsync();
        await AdjacentMediaAsync();
        await FavoriteFoldersTestAsync();
        await MoveRootFolderTestAsync();
        await RifeAndNvofInterpolationTestsAsync();
        SubtitleCueTests();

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

    private static void SubtitleCueTests()
    {
        Check("sub-normalize-ass-tags",
            SubtitleText.Normalize(@"{\an2}{\i1}Hello\NWorld") == "Hello\nWorld");
        Check("sub-fingerprint",
            SubtitleText.Fingerprint("Hello\nWorld") == "Hello World");
        Check("sub-should-translate-english",
            SubtitleText.ShouldTranslate(@"{\an2}Hello there", out var cleaned) && cleaned == "Hello there");
        Check("sub-should-skip-chinese",
            !SubtitleText.ShouldTranslate("你好世界", out _));

        const string srt =
            """
            1
            00:00:01,000 --> 00:00:03,000
            First line

            2
            00:00:04,000 --> 00:00:06,000
            Second line

            3
            00:00:07,000 --> 00:00:09,000
            Third line
            """;
        var srtCues = SubtitleCueParser.Parse(srt, ".srt");
        Check("sub-parse-srt-count", srtCues.Count == 3, $"got {srtCues.Count}");
        Check("sub-parse-srt-text", srtCues[1].Text == "Second line");
        var upcoming = SubtitleCueParser.GetUpcoming(srtCues, 2.0, "First line", 2);
        Check("sub-upcoming-from-current",
            upcoming.Count == 2 && upcoming[0] == "Second line" && upcoming[1] == "Third line",
            $"got {string.Join(" | ", upcoming)}");

        const string ass =
            """
            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            Dialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,{\i1}Hello, world
            Dialogue: 0,0:00:04.00,0:00:06.00,Default,,0,0,0,,Next cue
            """;
        var assCues = SubtitleCueParser.Parse(ass, ".ass");
        Check("sub-parse-ass-count", assCues.Count == 2, $"got {assCues.Count}");
        Check("sub-parse-ass-comma-text", assCues[0].Text == "Hello, world", $"got '{assCues[0].Text}'");

        var dir = Path.Combine(Path.GetTempPath(), "qplayer-sub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var video = Path.Combine(dir, "Movie.mkv");
            File.WriteAllText(video, "x");
            File.WriteAllText(Path.Combine(dir, "Movie.zh.srt"), "1\n00:00:01,000 --> 00:00:02,000\n中文\n");
            File.WriteAllText(Path.Combine(dir, "Movie.en.srt"), srt);
            var found = SubtitleCueParser.FindBestSidecar(video);
            Check("sub-sidecar-prefers-english",
                found is not null && Path.GetFileName(found) == "Movie.en.srt",
                $"got {found}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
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

        // Test ShowOnHome
        await library.SetLibraryShowOnHomeAsync(1, false);
        var hiddenSummaries = await library.GetLibrarySummariesWithContinueWatchingAsync(onlyVisibleOnHome: true);
        Check("show-on-home-hide", hiddenSummaries.Count == 0, $"got {hiddenSummaries.Count}");
        var allSummaries = await library.GetLibrarySummariesWithContinueWatchingAsync(onlyVisibleOnHome: false);
        Check("show-on-home-all-includes-hidden", allSummaries.Count == 1, $"got {allSummaries.Count}");
        await library.SetLibraryShowOnHomeAsync(1, true);
        var visibleSummaries = await library.GetLibrarySummariesWithContinueWatchingAsync(onlyVisibleOnHome: true);
        Check("show-on-home-unhide", visibleSummaries.Count == 1, $"got {visibleSummaries.Count}");

        // Test DeleteDiskFileAsync
        var delFile = Path.Combine(mediaDir, "DeleteMe.mp4");
        await File.WriteAllBytesAsync(delFile, new byte[128]);
        await library.UpsertFileAsync(delFile);
        Check("file-created-before-del", File.Exists(delFile));
        await library.DeleteDiskFileAsync(delFile);
        Check("file-deleted-from-disk", !File.Exists(delFile));
        var itemsAfterFileDel = await library.GetLibraryItemsAsync();
        Check("file-deleted-from-db", !itemsAfterFileDel.Any(x => x.Path.Equals(delFile, StringComparison.OrdinalIgnoreCase)));

        // Test DeleteDiskDirectoryAsync
        var delSub = Path.Combine(mediaDir, "DeleteFolder");
        Directory.CreateDirectory(delSub);
        var delSubFile = Path.Combine(delSub, "SubVideo.mp4");
        await File.WriteAllBytesAsync(delSubFile, new byte[128]);
        await library.UpsertFileAsync(delSubFile);
        Check("dir-created-before-del", Directory.Exists(delSub));
        await library.DeleteDiskDirectoryAsync(1, delSub);
        Check("dir-deleted-from-disk", !Directory.Exists(delSub));
        var itemsAfterDirDel = await library.GetLibraryItemsAsync();
        Check("dir-deleted-from-db", !itemsAfterDirDel.Any(x => x.Path.StartsWith(delSub, StringComparison.OrdinalIgnoreCase)));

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

        // Test 1: Direct play GetOrCreateMediaByPathAsync & history persistence
        var standaloneFile = Path.Combine(Path.GetTempPath(), "qplayer-verify-standalone-" + Guid.NewGuid().ToString("N") + ".mp4");
        await File.WriteAllBytesAsync(standaloneFile, new byte[1024]);
        var directMedia = await library.GetOrCreateMediaByPathAsync(standaloneFile);
        Check("direct-play-media-created", directMedia is not null && directMedia.Id > 0 && directMedia.LibraryId == 0);
        if (directMedia is not null)
        {
            await history.SaveProgressAsync(directMedia.Id, 350, 700);
            var directResume = await history.GetResumePointAsync(directMedia.Id);
            Check("direct-play-progress-persisted", directResume == 350, $"got {directResume}");

            // Verify orphan cleanup does not delete existing standalone files
            await library.CleanupOrphanFilesAsync();
            var standaloneAfterClean = await library.GetMediaByPathAsync(standaloneFile);
            Check("cleanup-orphans-preserves-standalone-file", standaloneAfterClean is not null && standaloneAfterClean.Id == directMedia.Id);
            var resumeAfterClean = await history.GetResumePointAsync(directMedia.Id);
            Check("cleanup-orphans-preserves-standalone-progress", resumeAfterClean == 350, $"got {resumeAfterClean}");
        }
        File.Delete(standaloneFile);

        // Test 2: Offline / Inaccessible folder does not wipe media files or history
        var offlineDir = Path.Combine(Path.GetTempPath(), "qplayer-verify-offline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(offlineDir);
        var offFile = Path.Combine(offlineDir, "OfflineVideo.mkv");
        await File.WriteAllBytesAsync(offFile, new byte[1024]);
        var offFolder = await library.AddFolderAsync(1, offlineDir, recursive: true);
        await library.RescanLibraryAsync();
        var offMedia = (await library.GetLibraryItemsAsync()).FirstOrDefault(x => x.Path.Equals(offFile, StringComparison.OrdinalIgnoreCase));
        Check("offline-test-media-indexed", offMedia is not null);
        if (offMedia is not null)
        {
            await history.SaveProgressAsync(offMedia.MediaId, 420, 900);

            // Simulate drive unplug / offline by renaming directory temporarily
            var tempOfflineDir = offlineDir + "-unplugged";
            Directory.Move(offlineDir, tempOfflineDir);

            // Rescan should safely skip the inaccessible folder without deleting media or history
            await library.RescanLibraryAsync();

            var offMediaAfterRescan = await library.GetMediaAsync(offMedia.MediaId);
            Check("scan-offline-folder-preserves-media", offMediaAfterRescan is not null);
            var offResumeAfterRescan = await history.GetResumePointAsync(offMedia.MediaId);
            Check("scan-offline-folder-preserves-history", offResumeAfterRescan == 420, $"got {offResumeAfterRescan}");

            // Restore directory and cleanup folder
            Directory.Move(tempOfflineDir, offlineDir);
            await library.RemoveFolderAsync(offFolder!.Id);
            Directory.Delete(offlineDir, true);
        }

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

    private static async Task MoveRootFolderTestAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "qplayer-verify-move-" + Guid.NewGuid().ToString("N") + ".db");
        DbInitializer.Initialize(DbInitializer.BuildConnectionString(dbPath));

        Func<QplayerDbContext> factory = () =>
        {
            var options = new DbContextOptionsBuilder<QplayerDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(dbPath))
                .Options;
            return new QplayerDbContext(options);
        };

        var mediaDir = Path.Combine(Path.GetTempPath(), "qplayer-verify-move-media-" + Guid.NewGuid().ToString("N"));
        var subDir = Path.Combine(mediaDir, "Season 1");
        Directory.CreateDirectory(subDir);
        var f1 = Path.Combine(mediaDir, "Movie.One.2020.1080p.mkv");
        var f2 = Path.Combine(subDir, "s01e01.mkv");
        await File.WriteAllBytesAsync(f1, new byte[1024]);
        await File.WriteAllBytesAsync(f2, new byte[2048]);

        var probe = new FakeProbe();
        var history = new PlaybackHistoryService(factory);
        var thumbsDir = Path.Combine(Path.GetTempPath(), "qplayer-verify-move-thumbs-" + Guid.NewGuid().ToString("N"));
        var thumbnails = new ThumbnailService(factory, thumbsDir);
        var library = new MediaLibraryService(factory, thumbnails, probe, extractor: null);

        var source = (await library.GetLibrariesAsync())[0];
        var target = await library.AddLibraryAsync("目标库");
        Check("move-target-library-created", target is not null);
        if (target is null) return;

        var folder = await library.AddFolderAsync(source.Id, mediaDir, recursive: true);
        Check("move-add-folder", folder is not null);
        await library.RescanLibraryAsync();

        var sourceItems = await library.GetLibraryItemsAsync(source.Id);
        Check("move-source-scanned-2", sourceItems.Count == 2, $"got {sourceItems.Count}");
        var movie = sourceItems.First(i => i.FileName.EndsWith("Movie.One.2020.1080p.mkv"));
        var mediaId = movie.MediaId;

        await history.SaveProgressAsync(mediaId, 180, 600);
        var thumbPath = thumbnails.GetThumbnailPath(mediaId);
        await File.WriteAllBytesAsync(thumbPath, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        await using (var db = factory())
        {
            db.Thumbnails.Add(new QQPlayer.Data.Entities.Thumbnail
            {
                MediaId = mediaId,
                Path = thumbPath,
                Source = "frame",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await library.ToggleFavoriteFolderAsync(source.Id, subDir, "第一季");
        await library.HideFolderAsync(source.Id, subDir);

        var sameLib = await library.MoveRootFolderToLibraryAsync(folder!.Id, source.Id);
        Check("move-reject-same-library", sameLib is not null);

        var missing = await library.MoveRootFolderToLibraryAsync(folder.Id, 99999);
        Check("move-reject-missing-target", missing is not null);

        var error = await library.MoveRootFolderToLibraryAsync(folder.Id, target.Id);
        Check("move-root-success", error is null, error);

        var sourceAfter = await library.GetLibraryItemsAsync(source.Id);
        var targetAfter = await library.GetLibraryItemsAsync(target.Id);
        Check("move-source-empty", sourceAfter.Count == 0, $"got {sourceAfter.Count}");
        Check("move-target-has-files", targetAfter.Count == 2, $"got {targetAfter.Count}");

        var moved = targetAfter.First(i => i.MediaId == mediaId);
        Check("move-keeps-media-id", moved.MediaId == mediaId);
        Check("move-keeps-thumbnail", moved.ThumbnailPath == thumbPath && File.Exists(thumbPath), $"got {moved.ThumbnailPath}");
        Check("move-keeps-progress", Math.Abs(moved.ProgressFraction - 0.3) < 1e-9, $"got {moved.ProgressFraction}");
        Check("move-not-completed", moved.Completed == false);

        var cwSource = await library.GetContinueWatchingAsync(source.Id);
        var cwTarget = await library.GetContinueWatchingAsync(target.Id);
        Check("move-cw-leaves-source", cwSource.Count == 0, $"got {cwSource.Count}");
        Check("move-cw-follows-target", cwTarget.Count == 1 && cwTarget[0].MediaId == mediaId, $"got {cwTarget.Count}/{cwTarget.FirstOrDefault()?.MediaId}");

        var summaries = await library.GetLibrarySummariesWithContinueWatchingAsync(onlyVisibleOnHome: false);
        var sourceSummary = summaries.First(s => s.LibraryId == source.Id);
        var targetSummary = summaries.First(s => s.LibraryId == target.Id);
        Check("move-summary-source-count", sourceSummary.MediaCount == 0, $"got {sourceSummary.MediaCount}");
        Check("move-summary-target-count", targetSummary.MediaCount == 2, $"got {targetSummary.MediaCount}");
        Check("move-summary-cw-target", targetSummary.ContinueWatching.Count == 1 && targetSummary.ContinueWatching[0].MediaId == mediaId);

        Check("move-favorite-follows", await library.IsFavoriteFolderAsync(target.Id, subDir));
        Check("move-favorite-leaves-source", !await library.IsFavoriteFolderAsync(source.Id, subDir));
        var hiddenTarget = await library.GetHiddenPathsAsync(target.Id);
        var hiddenSource = await library.GetHiddenPathsAsync(source.Id);
        Check("move-hidden-follows", hiddenTarget.Contains(subDir));
        Check("move-hidden-leaves-source", !hiddenSource.Contains(subDir));

        var sourceFolders = await library.GetFoldersAsync(source.Id);
        var targetFolders = await library.GetFoldersAsync(target.Id);
        Check("move-folder-row", sourceFolders.Count == 0 && targetFolders.Count == 1 &&
            targetFolders[0].Path.Equals(mediaDir, StringComparison.OrdinalIgnoreCase));

        await library.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(dbPath);
        Directory.Delete(mediaDir, true);
        if (Directory.Exists(thumbsDir)) Directory.Delete(thumbsDir, true);
    }

    private static async Task DictionaryServiceTestAsync()
    {
        var dict = new DictionaryService();

        // 1. Direct word lookup
        var def1 = await dict.LookupAsync("study");
        Check("dict-lookup-direct", def1 is not null && def1.Word == "study" && def1.Translation!.Contains("学习"));

        // 2. Case insensitivity & punctuation trimming
        var def2 = await dict.LookupAsync("  \"Player!\"  ");
        Check("dict-lookup-clean", def2 is not null && def2.Word == "player" && def2.Translation!.Contains("播放器"));

        // 3. Inflection: regular plural & past tense
        var def3 = await dict.LookupAsync("movies");
        Check("dict-lemma-plural", def3 is not null && def3.BaseWord == "movie");

        var def4 = await dict.LookupAsync("watched");
        Check("dict-lemma-past", def4 is not null && def4.BaseWord == "watch");

        // 4. Inflection: irregular forms
        var def5 = await dict.LookupAsync("went");
        Check("dict-lemma-irregular-went", def5 is not null && def5.BaseWord == "go");

        var def6 = await dict.LookupAsync("children");
        Check("dict-lemma-irregular-children", def6 is not null && def6.BaseWord == "child");

        var def7 = await dict.LookupAsync("running");
        Check("dict-lemma-ing", def7 is not null && (def7.BaseWord == "run" || def7.Word == "running"));
    }

    private static async Task RifeAndNvofInterpolationTestsAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "qplayer-rife-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var engine = new QQPlayer.Playback.RifeTensorRtEngine();
            engine.SetCustomDirectory(tempDir);
            engine.Model = "rife-v4.6";
            engine.TargetMode = "60";
            engine.UseFp16 = true;
            engine.GpuDeviceId = 0;

            // 1. Availability check before plugins exist
            var statusInitial = engine.GetStatus();
            Check("rife-initial-unavailable", !statusInitial.IsReadyForTensorRt && !statusInitial.IsReadyForNvof);

            // 2. Generate TensorRT script
            var trtScript = engine.GenerateScript(QQPlayer.Playback.InterpolationLevel.TensorRtRife);
            Check("rife-script-generated", trtScript is not null && File.Exists(trtScript));
            if (trtScript is not null && File.Exists(trtScript))
            {
                var content = await File.ReadAllTextAsync(trtScript);
                Check("rife-script-contains-trt", content.Contains("vsmlrt.RIFE") || content.Contains("Backend.TRT") || (content.Contains("core.rife.RIFE") && content.Contains("trt=True")));
            }

            // 3. Generate NVOF script
            var nvofScript = engine.GenerateScript(QQPlayer.Playback.InterpolationLevel.Nvof);
            Check("nvof-script-generated", nvofScript is not null && File.Exists(nvofScript));
            if (nvofScript is not null && File.Exists(nvofScript))
            {
                var content = await File.ReadAllTextAsync(nvofScript);
                Check("nvof-script-contains-nvof",
                    content.Contains("core.nvof.GetFlow") && content.Contains("core.nvof.Compensate") && content.Contains("NCNN_VK"));
            }

            // 4. Simulate plugins and models
            var pluginsDir = Path.Combine(tempDir, "plugins");
            var modelsDir = Path.Combine(tempDir, "models", "rife-v4.6");
            Directory.CreateDirectory(pluginsDir);
            Directory.CreateDirectory(modelsDir);
            await File.WriteAllTextAsync(Path.Combine(tempDir, "vapoursynth.dll"), "fake-vs");
            await File.WriteAllTextAsync(Path.Combine(pluginsDir, "vs-rife.dll"), "fake-ncnn");
            await File.WriteAllTextAsync(Path.Combine(modelsDir, "README.txt"), "not a model");
            var statusNcnn = engine.GetStatus();
            Check("rife-ncnn-not-tensorrt", !statusNcnn.IsReadyForTensorRt);

            await File.WriteAllTextAsync(Path.Combine(pluginsDir, "vs_rife_trt.dll"), "fake-rife");
            await File.WriteAllTextAsync(Path.Combine(pluginsDir, "vs_nvof.dll"), "fake-nvof");
            await File.WriteAllTextAsync(Path.Combine(modelsDir, "flownet.onnx"), "fake-weights");

            var statusReady = engine.GetStatus();
            Check("rife-ready-after-install", statusReady.IsReadyForTensorRt && statusReady.IsReadyForNvof);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    private sealed class FakeProbe : IMediaProbe
    {
        public Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult<MediaProbeResult?>(new MediaProbeResult(600, 1920, 1080, "h264", "aac"));
    }
}
