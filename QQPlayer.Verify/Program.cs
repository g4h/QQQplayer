using Microsoft.EntityFrameworkCore;
using QQPlayer.Core.Jellyfin;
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
        if (Environment.GetEnvironmentVariable("QPLAYER_SEEK_PROBE") == "1")
        {
            await TestWmvSeekResumeAsync();
            Console.WriteLine($"\n{_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }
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

        var sampleSwf = Environment.GetEnvironmentVariable("QPLAYER_SAMPLE_SWF");
        if (!string.IsNullOrWhiteSpace(sampleSwf) && File.Exists(sampleSwf))
        {
            var swfRes = SwfProbe.Probe(sampleSwf);
            Check("swf-probe-duration", swfRes is not null && swfRes.Duration > 900 && swfRes.Duration < 920, $"got {swfRes?.Duration}");
            Check("swf-probe-codecs", swfRes is { VideoCodec: "swf", AudioCodec: "mp3" }, $"got {swfRes?.VideoCodec}/{swfRes?.AudioCodec}");
        }

        await SettingsRoundTripAsync();
        await DictionaryServiceTestAsync();
        await LibraryAndHistoryAsync();
        await RescanDirectoryScopedAsync();
        await AdjacentMediaAsync();
        await FavoriteFoldersTestAsync();
        await MoveRootFolderTestAsync();
        await AddFolderOverlapTestAsync();
        await GpuZeroCopyInterpolationTestsAsync();
        SubtitleCueTests();
        MarianVocabTests();
        OpusMtTranslateSmoke();
        JellyfinPlaybackDecisionTests();
        ShortcutManagerTests();
        await TestMpvEnhancePipelineAsync();
        MpvNativeUtf8Tests();
        await MissingThumbnailTerminationTestAsync();
        await MpvMediaProbeConcurrencyTestAsync();
        await RegressionBatch1And2TestsAsync();
        await PerformancePackTestsAsync();
        await Priority2PerfTestsAsync();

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
        Check("sub-should-translate-japanese",
            SubtitleText.ShouldTranslate("こんにちは、元気ですか", out _));
        Check("sub-should-translate-japanese-mixed",
            SubtitleText.ShouldTranslate("私は学生です", out _));
        Check("sub-looks-chinese", SubtitleText.LooksLikeChinese("你好吗"));
        Check("sub-flatten-multiline",
            SubtitleText.FlattenLine("Hello\nthere") == "Hello there");
        Check("sub-sanitize-replacement",
            SubtitleText.SanitizeTranslation("\uFFFD你好") == "你好");
        Check("sub-sanitize-bom-zwsp",
            SubtitleText.SanitizeTranslation("\uFEFF\u200B你好世界") == "你好世界");
        Check("sub-sanitize-extra-token",
            SubtitleText.SanitizeTranslation("<|extra_0|>你好") == "你好");
        Check("sub-sanitize-sentencepiece",
            SubtitleText.SanitizeTranslation("\u2581你好") == "你好");
        Check("sub-sanitize-pua",
            SubtitleText.SanitizeTranslation("\uE000你好啊") == "你好啊");
        Check("sub-sanitize-number-prefix",
            SubtitleText.SanitizeTranslation("1. 别去那里") == "别去那里");
        Check("sub-sanitize-keeps-ellipsis",
            SubtitleText.SanitizeTranslation("……他走了") == "……他走了");
        Check("sub-sanitize-ascii-junk",
            SubtitleText.SanitizeTranslation(":|你好") == "你好");
        Check("sub-sanitize-im-end-full",
            SubtitleText.SanitizeTranslation("你好世界<|im_end|>") == "你好世界");
        Check("sub-sanitize-im-end-truncated",
            SubtitleText.SanitizeTranslation("你好世界<im_end") == "你好世界");
        Check("sub-sanitize-im-end-pipe-truncated",
            SubtitleText.SanitizeTranslation("别过去<|im_end") == "别过去");
        var dirtyBatch = SubtitleBatchFormat.ParseTranslations("1. \uFFFD你好\n2. <|extra_0|>再见", 2);
        Check("sub-batch-strips-leading-junk",
            dirtyBatch[0] == "你好" && dirtyBatch[1] == "再见",
            "got " + string.Join(" | ", dirtyBatch.Select(x => x ?? "(null)")));

        var numbered = SubtitleBatchFormat.NumberedSource(new[] { "Hello there", "How are you?" });
        Check("sub-batch-numbered-source",
            numbered == "1. Hello there\n2. How are you?",
            "got " + numbered.Replace("\n", "\\n"));
        var parsed = SubtitleBatchFormat.ParseTranslations("1. 你好\n2. 你好吗？", 2);
        Check("sub-batch-parse-numbered",
            parsed.Length == 2 && parsed[0] == "你好" && parsed[1] == "你好吗？",
            "got " + string.Join(" | ", parsed));
        var parsedFallback = SubtitleBatchFormat.ParseTranslations("你好。\n你好吗？", 2);
        Check("sub-batch-parse-fallback",
            parsedFallback[0] == "你好。" && parsedFallback[1] == "你好吗？",
            "got " + string.Join(" | ", parsedFallback));
        var parsedPartial = SubtitleBatchFormat.ParseTranslations("1. 别去那里\n3. 我们必须离开", 3);
        Check("sub-batch-parse-partial",
            parsedPartial[0] == "别去那里" && parsedPartial[1] is null && parsedPartial[2] == "我们必须离开",
            "got " + string.Join(" | ", parsedPartial.Select(x => x ?? "(null)")));
        var stableMid = SubtitleBatchFormat.ParseStableTranslations("1. 你好\n2. 你", 2, finalized: false);
        Check("sub-batch-stable-keeps-first",
            stableMid[0] == "你好" && stableMid[1] is null,
            "got " + string.Join(" | ", stableMid.Select(x => x ?? "(null)")));
        var stableOpen = SubtitleBatchFormat.ParseStableTranslations("1. 你好啊", 2, finalized: false);
        Check("sub-batch-stable-drops-open",
            stableOpen[0] is null && stableOpen[1] is null,
            "got " + string.Join(" | ", stableOpen.Select(x => x ?? "(null)")));
        var stableDone = SubtitleBatchFormat.ParseStableTranslations("1. 你好啊", 1, finalized: true);
        Check("sub-batch-stable-final", stableDone[0] == "你好啊", "got " + (stableDone[0] ?? "(null)"));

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
        Check("sub-batch-max-lines", SubtitleBatchFormat.MaxLines == 8, $"got {SubtitleBatchFormat.MaxLines}");
        Check("sub-prefetch-horizon", SubtitleBatchFormat.PrefetchHorizonSeconds == 72);
        Check("sub-prefetch-max-cues", SubtitleBatchFormat.PrefetchMaxCues == 24);

        const string srtHorizon =
            """
            1
            00:00:01,000 --> 00:00:03,000
            First line

            2
            00:00:04,000 --> 00:00:06,000
            Second line

            3
            00:00:10,000 --> 00:00:12,000
            Third line

            4
            00:00:50,000 --> 00:00:52,000
            Far line
            """;
        var horizonCues = SubtitleCueParser.Parse(srtHorizon, ".srt");
        var within = SubtitleCueParser.GetUpcoming(horizonCues, 2.0, "First line", 10, maxAheadSeconds: 8);
        Check("sub-upcoming-horizon-keeps-near",
            within.Count == 2 && within[0] == "Second line" && within[1] == "Third line",
            $"got {string.Join(" | ", within)}");
        var tight = SubtitleCueParser.GetUpcoming(horizonCues, 2.0, "First line", 10, maxAheadSeconds: 5);
        Check("sub-upcoming-horizon-drops-far",
            tight.Count == 1 && tight[0] == "Second line",
            $"got {string.Join(" | ", tight)}");

        var lru = new LruCache<string, string>(2, StringComparer.Ordinal);
        lru.Set("a", "1");
        lru.Set("b", "2");
        lru.Set("c", "3");
        Check("lru-evicts-oldest",
            !lru.Contains("a") && lru.Contains("b") && lru.Contains("c") && lru.Count == 2);
        Check("lru-get-promotes", lru.TryGet("b", out var bVal) && bVal == "2");
        lru.Set("d", "4");
        Check("lru-promoted-survives",
            lru.Contains("b") && lru.Contains("d") && !lru.Contains("c"),
            $"keys kept after promoting b");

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

    private static void MarianVocabTests()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Qplayer", "models", "opus-mt-en-zh-ct2");
        var spmPath = Path.Combine(folder, "source.spm");
        var vocabPath = Path.Combine(folder, "vocab.json");
        if (!File.Exists(spmPath) || !File.Exists(vocabPath))
        {
            Console.WriteLine("skip marian-vocab (opus-mt files not installed)");
            return;
        }

        var spm = SentencePieceUnigram.Load(spmPath);
        var vocab = MarianVocab.Load(vocabPath);
        Check("marian-vocab-eos", vocab.IdOf("</s>") == MarianVocab.EosId);
        Check("marian-vocab-unk", vocab.IdOf("<unk>") == MarianVocab.UnkId);
        Check("marian-vocab-pad", vocab.IdOf("<pad>") == MarianVocab.PadId);

        var pieces = spm.EncodePieces("Hello, how are you?");
        Check("marian-pieces-hello",
            pieces.Length == 6 && pieces[0] == "▁Hello" && pieces[1] == "," && pieces[5] == "?",
            "got " + string.Join('|', pieces));
        var ids = vocab.MapPieces(pieces, addEos: true);
        Check("marian-ids-hello",
            ids.SequenceEqual(new[] { 3828, 2, 529, 46, 39, 25, 0 }),
            "got " + string.Join(',', ids));
        Check("marian-decode-hello",
            vocab.Decode(new[] { 5359, 2, 143, 7581, 25 }) == "你好,你好吗?");
        Check("marian-decode-love", vocab.Decode(new[] { 20003 }) == "我爱你");
    }

    private static void OpusMtTranslateSmoke()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Qplayer", "models", "opus-mt-en-zh-ct2");
        var encoderPath = Path.Combine(folder, "encoder_model_quantized.onnx");
        var decoderPath = Path.Combine(folder, "decoder_model_quantized.onnx");
        var spmPath = Path.Combine(folder, "source.spm");
        var vocabPath = Path.Combine(folder, "vocab.json");
        if (!File.Exists(encoderPath) || !File.Exists(decoderPath) || !File.Exists(spmPath) || !File.Exists(vocabPath))
        {
            Console.WriteLine("skip opus-mt-smoke (model files not installed)");
            return;
        }

        var spm = SentencePieceUnigram.Load(spmPath);
        var vocab = MarianVocab.Load(vocabPath);
        using var encoder = new Microsoft.ML.OnnxRuntime.InferenceSession(encoderPath);
        using var decoder = new Microsoft.ML.OnnxRuntime.InferenceSession(decoderPath);

        string Translate(string text)
        {
            var srcIds = vocab.MapPieces(spm.EncodePieces(text), addEos: true);
            var ids64 = srcIds.Select(i => (long)i).ToArray();
            var inputIds = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<long>(ids64, new[] { 1, srcIds.Length });
            var maskData = Enumerable.Repeat(1L, srcIds.Length).ToArray();
            var mask = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<long>(maskData, new[] { 1, srcIds.Length });
            using var encOut = encoder.Run(new[]
            {
                Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
                Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor("attention_mask", mask)
            });
            var hidden = encOut.First(x => x.Name == "last_hidden_state").AsTensor<float>().ToArray();
            var hiddenDims = new[] { 1, srcIds.Length, hidden.Length / srcIds.Length };
            var dec = new List<int> { MarianVocab.DecoderStartId };
            for (var step = 0; step < 48; step++)
            {
                var d64 = dec.Select(i => (long)i).ToArray();
                var dIds = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<long>(d64, new[] { 1, dec.Count });
                using var decOut = decoder.Run(new[]
                {
                    Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor("input_ids", dIds),
                    Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor("encoder_hidden_states",
                        new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(hidden, hiddenDims)),
                    Microsoft.ML.OnnxRuntime.NamedOnnxValue.CreateFromTensor("encoder_attention_mask", mask)
                });
                var logits = decOut.First(x => x.Name == "logits").AsTensor<float>();
                var vocabSize = logits.Dimensions[2];
                var last = logits.Dimensions[1] - 1;
                var best = float.NegativeInfinity;
                var bestId = MarianVocab.EosId;
                for (var i = 0; i < vocabSize; i++)
                {
                    if (i == MarianVocab.PadId) continue;
                    var v = logits[0, last, i];
                    if (v > best) { best = v; bestId = i; }
                }
                if (bestId == MarianVocab.EosId) break;
                dec.Add(bestId);
            }
            return vocab.Decode(dec.Skip(1));
        }

        var hello = Translate("Hello, how are you?");
        Check("opus-hello-zh", hello.Contains("你好"), "got " + hello);
        var love = Translate("I love you.");
        Check("opus-love-zh", love.Contains("爱"), "got " + love);
        var ship = Translate("The ship is sinking.");
        Check("opus-ship-zh", ship.Contains("船") && (ship.Contains("沉") || ship.Contains("没")), "got " + ship);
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
        var emptySub = Path.Combine(mediaDir, "EmptyNested");
        Directory.CreateDirectory(emptySub);
        var withMedia = await library.GetDirectoriesContainingMediaAsync(1);
        Check("empty-subdir-hidden", !MediaLibraryService.FolderHasIndexedMedia(emptySub, withMedia));
        Check("library-root-has-media", MediaLibraryService.FolderHasIndexedMedia(mediaDir, withMedia));
        var nestedWithVideo = Path.Combine(mediaDir, "Season 1");
        Directory.CreateDirectory(nestedWithVideo);
        Check("empty-season-hidden-before-scan", !MediaLibraryService.FolderHasIndexedMedia(nestedWithVideo, withMedia));
        var nestedFile = Path.Combine(nestedWithVideo, "Show.S01E02.mkv");
        await File.WriteAllBytesAsync(nestedFile, new byte[256]);
        await library.UpsertFileAsync(nestedFile);
        withMedia = await library.GetDirectoriesContainingMediaAsync(1);
        Check("season-shown-after-video", MediaLibraryService.FolderHasIndexedMedia(nestedWithVideo, withMedia));
        Check("empty-subdir-still-hidden", !MediaLibraryService.FolderHasIndexedMedia(emptySub, withMedia));
        await library.DeleteDiskFileAsync(nestedFile);
        try { Directory.Delete(nestedWithVideo, true); } catch { }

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
        var itemAfterReopen = (await library.GetLibraryItemsAsync()).First(i => i.MediaId == mediaId);
        Check("history-reopen-keeps-completed", itemAfterReopen.Completed == true, $"got {itemAfterReopen.Completed}");
        Check("history-reopen-no-resume-if-completed", await history.GetResumePointAsync(mediaId) is null);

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

    private static async Task RescanDirectoryScopedAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "qplayer-verify-dirscan-" + Guid.NewGuid().ToString("N") + ".db");
        DbInitializer.Initialize(DbInitializer.BuildConnectionString(dbPath));

        Func<QplayerDbContext> factory = () =>
        {
            var options = new DbContextOptionsBuilder<QplayerDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(dbPath))
                .Options;
            return new QplayerDbContext(options);
        };

        var root = Path.Combine(Path.GetTempPath(), "qplayer-verify-dirroot-" + Guid.NewGuid().ToString("N"));
        var subA = Path.Combine(root, "A");
        var subB = Path.Combine(root, "B");
        Directory.CreateDirectory(subA);
        Directory.CreateDirectory(subB);
        var f1 = Path.Combine(subA, "a1.mp4");
        var f2 = Path.Combine(subB, "b1.mp4");
        await File.WriteAllBytesAsync(f1, new byte[1024]);
        await File.WriteAllBytesAsync(f2, new byte[1024]);

        var thumbnails = new ThumbnailService(factory, Path.Combine(Path.GetTempPath(), "qplayer-verify-dirthumbs-" + Guid.NewGuid().ToString("N")));
        var library = new MediaLibraryService(factory, thumbnails, probe: null, extractor: null);
        try
        {
            var folder = await library.AddFolderAsync(1, root, recursive: true);
            Check("dirscan-add-folder", folder is not null);

            await library.RescanDirectoryAsync(1, subA);
            List<string> Paths()
            {
                using var db = factory();
                return db.MediaFiles.AsNoTracking().Select(m => m.Path).ToList();
            }
            var afterFirst = Paths();
            Check("dirscan-indexes-target-subdir", afterFirst.Any(p => p.EndsWith("a1.mp4", StringComparison.OrdinalIgnoreCase)),
                $"got [{string.Join(", ", afterFirst)}]");
            Check("dirscan-leaves-sibling-untouched", !afterFirst.Any(p => p.EndsWith("b1.mp4", StringComparison.OrdinalIgnoreCase)),
                $"got [{string.Join(", ", afterFirst)}]");

            // Rescanning the sibling must not remove the first subdir's rows.
            await library.RescanDirectoryAsync(1, subB);
            var afterSibling = Paths();
            Check("dirscan-sibling-indexed", afterSibling.Any(p => p.EndsWith("b1.mp4", StringComparison.OrdinalIgnoreCase)),
                $"got [{string.Join(", ", afterSibling)}]");
            Check("dirscan-keeps-first-subdir", afterSibling.Any(p => p.EndsWith("a1.mp4", StringComparison.OrdinalIgnoreCase)),
                $"got [{string.Join(", ", afterSibling)}]");

            // Deleted files inside the target are pruned, new ones are picked up.
            File.Delete(f1);
            var f3 = Path.Combine(subA, "a2.mp4");
            await File.WriteAllBytesAsync(f3, new byte[512]);
            await library.RescanDirectoryAsync(1, subA);
            var afterPrune = Paths();
            Check("dirscan-prunes-missing", !afterPrune.Any(p => p.EndsWith("a1.mp4", StringComparison.OrdinalIgnoreCase)),
                $"got [{string.Join(", ", afterPrune)}]");
            Check("dirscan-picks-new", afterPrune.Any(p => p.EndsWith("a2.mp4", StringComparison.OrdinalIgnoreCase)),
                $"got [{string.Join(", ", afterPrune)}]");
            Check("dirscan-sibling-still-there", afterPrune.Any(p => p.EndsWith("b1.mp4", StringComparison.OrdinalIgnoreCase)),
                $"got [{string.Join(", ", afterPrune)}]");

            // A directory outside the library is a no-op.
            var outsider = Path.Combine(Path.GetTempPath(), "qplayer-verify-outsider-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(outsider);
            var outsiderFile = Path.Combine(outsider, "x.mp4");
            await File.WriteAllBytesAsync(outsiderFile, new byte[64]);
            var beforeOutsider = Paths().Count;
            await library.RescanDirectoryAsync(1, outsider);
            Check("dirscan-outsider-noop", Paths().Count == beforeOutsider,
                $"before {beforeOutsider} after {Paths().Count}");
            Directory.Delete(outsider, true);
        }
        finally
        {
            await library.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(dbPath); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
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

    private static async Task AddFolderOverlapTestAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "qplayer-verify-overlap-" + Guid.NewGuid().ToString("N") + ".db");
        DbInitializer.Initialize(DbInitializer.BuildConnectionString(dbPath));

        Func<QplayerDbContext> factory = () =>
        {
            var options = new DbContextOptionsBuilder<QplayerDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(dbPath))
                .Options;
            return new QplayerDbContext(options);
        };

        var mediaDir = Path.Combine(Path.GetTempPath(), "qplayer-verify-overlap-media-" + Guid.NewGuid().ToString("N"));
        var childDir = Path.Combine(mediaDir, "xdf-bec");
        Directory.CreateDirectory(childDir);
        var parentFile = Path.Combine(mediaDir, "parent.mkv");
        var childFile = Path.Combine(childDir, "child.mkv");
        await File.WriteAllBytesAsync(parentFile, new byte[1024]);
        await File.WriteAllBytesAsync(childFile, new byte[2048]);

        var probe = new FakeProbe();
        var thumbnails = new ThumbnailService(factory, Path.Combine(Path.GetTempPath(), "qplayer-verify-overlap-thumbs-" + Guid.NewGuid().ToString("N")));
        var library = new MediaLibraryService(factory, thumbnails, probe, extractor: null);

        var source = (await library.GetLibrariesAsync())[0];
        var target = await library.AddLibraryAsync("英语");
        Check("overlap-target-created", target is not null);
        if (target is null) return;

        var childFolder = await library.AddFolderAsync(source.Id, childDir, recursive: true);
        Check("overlap-child-added", childFolder is not null);
        await library.RescanFolderAsync(childFolder!.Id);
        var childItems = await library.GetLibraryItemsAsync(source.Id);
        Check("overlap-child-scanned", childItems.Count == 1, $"got {childItems.Count}");

        var blocked = await library.TryAddFolderAsync(target.Id, mediaDir, recursive: true);
        Check("overlap-parent-blocked", blocked.Folder is null && blocked.CanAbsorbDescendants, blocked.Error);
        Check("overlap-error-names-child", blocked.Error is not null && blocked.Error.Contains("xdf-bec"), blocked.Error);

        var absorbed = await library.TryAddFolderAsync(target.Id, mediaDir, recursive: true, absorbOverlappingDescendants: true);
        Check("overlap-absorb-ok", absorbed.Folder is not null && absorbed.Error is null, absorbed.Error);
        await library.RescanFolderAsync(absorbed.Folder!.Id);

        var sourceAfter = await library.GetLibraryItemsAsync(source.Id);
        var targetAfter = await library.GetLibraryItemsAsync(target.Id);
        Check("overlap-source-empty", sourceAfter.Count == 0, $"got {sourceAfter.Count}");
        Check("overlap-target-has-both", targetAfter.Count == 2, $"got {targetAfter.Count}");

        var sourceFolders = await library.GetFoldersAsync(source.Id);
        var targetFolders = await library.GetFoldersAsync(target.Id);
        Check("overlap-child-root-removed", sourceFolders.Count == 0, $"got {sourceFolders.Count}");
        Check("overlap-parent-is-root", targetFolders.Count == 1 &&
            targetFolders[0].Path.Equals(mediaDir, StringComparison.OrdinalIgnoreCase));

        var missing = await library.TryAddFolderAsync(target.Id, mediaDir + "-missing");
        Check("overlap-missing-dir", missing.Folder is null && missing.Error is not null);

        await library.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(dbPath);
        Directory.Delete(mediaDir, true);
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

    private static async Task GpuZeroCopyInterpolationTestsAsync()
    {
        // 1. Model catalog, status & phase-monotonicity checks
        Check("gpu-interp-phase-start-uses-tex0", QQPlayer.Playback.Interpolation.GpuInterpolationPresenter.SelectFrameKind(true, false, false, 0.00f) == 0);
        Check("gpu-interp-phase-edge-uses-tex0", QQPlayer.Playback.Interpolation.GpuInterpolationPresenter.SelectFrameKind(true, false, false, 0.05f) == 0);
        Check("gpu-interp-phase-mid-interpolates", QQPlayer.Playback.Interpolation.GpuInterpolationPresenter.SelectFrameKind(true, false, false, 0.50f) == 2);
        Check("gpu-interp-phase-end-uses-tex1", QQPlayer.Playback.Interpolation.GpuInterpolationPresenter.SelectFrameKind(true, false, false, 0.96f) == 1);
        Check("gpu-interp-phase-noprev-uses-tex1", QQPlayer.Playback.Interpolation.GpuInterpolationPresenter.SelectFrameKind(false, false, false, 0.00f) == 1);
        Check("gpu-interp-phase-paused-uses-tex1", QQPlayer.Playback.Interpolation.GpuInterpolationPresenter.SelectFrameKind(true, true, false, 0.50f) == 1);
        Check("gpu-interp-phase-scenecut-uses-tex1", QQPlayer.Playback.Interpolation.GpuInterpolationPresenter.SelectFrameKind(true, false, true, 0.50f) == 1);

        var tempDir = Path.Combine(Path.GetTempPath(), "qplayer-dml-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var engine = new QQPlayer.Playback.RifeTensorRtEngine();
            engine.SetCustomDirectory(tempDir);
            engine.Model = "rife-v4.26";
            engine.TargetMode = "2x";
            var emptyStatus = engine.GetStatus();
            Check("gpu-interp-optical-flow-always-ready", emptyStatus.IsReadyForOpticalFlow);
            Check("gpu-interp-rife-needs-onnx", !emptyStatus.IsReadyForDirectMlRife);

            var fakeModel = QQPlayer.Playback.Interpolation.AiInterpolationModelCatalog.GetPreferredDownloadPath(tempDir, "rife-v4.26");
            Directory.CreateDirectory(Path.GetDirectoryName(fakeModel)!);
            await File.WriteAllBytesAsync(fakeModel, new byte[1_200_000]);
            var readyStatus = engine.GetStatus();
            Check("gpu-interp-rife-detects-onnx", readyStatus.IsReadyForDirectMlRife && readyStatus.ResolvedModelPath == fakeModel);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }

        // 2. Real GPU D3D12 + DirectML + HLSL execution benchmark & correctness
        var liveEngine = new QQPlayer.Playback.RifeTensorRtEngine();
        var liveModelPath = liveEngine.ResolveActiveOnnxModelPath();
        Console.WriteLine($"  [GPU] Resolved live ONNX model: {liveModelPath ?? "(none)"}");

        using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory2<Vortice.DXGI.IDXGIFactory4>(false);
        factory.EnumAdapters1(0, out var adapter).CheckError();
        using (adapter)
        {
            Console.WriteLine($"  [GPU] Adapter 0: {adapter.Description1.Description}");
            using var device = Vortice.Direct3D12.D3D12.D3D12CreateDevice<Vortice.Direct3D12.ID3D12Device>(
                adapter, Vortice.Direct3D.FeatureLevel.Level_11_0);
            using var queue = device.CreateCommandQueue(
                Vortice.Direct3D12.CommandListType.Direct,
                Vortice.Direct3D12.CommandQueuePriority.High,
                Vortice.Direct3D12.CommandQueueFlags.None,
                0);
            var dmlDev = QQPlayer.Playback.Interpolation.DirectMlOrtInterop.CreateDmlDevice(device.NativePointer);
            try
            {
                await RunGpuTextureTestsAsync(device, queue, dmlDev, liveEngine, liveModelPath);
            }
            finally
            {
                if (dmlDev != IntPtr.Zero)
                    System.Runtime.InteropServices.Marshal.Release(dmlDev);
            }
        }

        await LiveWgcMpvPresenterTestAsync(liveModelPath);
    }

    private static unsafe Task RunGpuTextureTestsAsync(
        Vortice.Direct3D12.ID3D12Device device,
        Vortice.Direct3D12.ID3D12CommandQueue queue,
        IntPtr dmlDev,
        QQPlayer.Playback.RifeTensorRtEngine engine,
        string? liveModelPath)
    {
        const int w720 = 1280;
        const int h720 = 720;

        using var tex0 = CreateAndUploadBoxTexture(device, queue, w720, h720, boxX: 200, boxY: 300, boxSize: 96, fg: 245, bg: 20);
        using var tex1 = CreateAndUploadBoxTexture(device, queue, w720, h720, boxX: 280, boxY: 300, boxSize: 96, fg: 245, bg: 20);
        using var texWhite = CreateAndUploadBoxTexture(device, queue, w720, h720, boxX: 0, boxY: 0, boxSize: 0, fg: 255, bg: 245);
        using var outTex = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateTexture2D(
            device, Vortice.DXGI.Format.R8G8B8A8_UNorm, w720, h720,
            Vortice.Direct3D12.ResourceFlags.AllowUnorderedAccess,
            Vortice.Direct3D12.ResourceStates.UnorderedAccess);

        // A. GpuSceneDetector
        using var scene = new QQPlayer.Playback.Interpolation.GpuSceneDetector(device);
        var dup = scene.Evaluate(device, queue, tex0, tex0);
        Check("gpu-scene-duplicate-detected", dup.IsDuplicate && !dup.IsSceneCut, $"diff={dup.MeanAbsDiff:F5}");
        var move = scene.Evaluate(device, queue, tex0, tex1);
        Check("gpu-scene-motion-not-duplicate", !move.IsDuplicate && !move.IsSceneCut, $"diff={move.MeanAbsDiff:F5}");
        var cut = scene.Evaluate(device, queue, tex0, texWhite);
        Check("gpu-scene-cut-detected", cut.IsSceneCut, $"diff={cut.MeanAbsDiff:F5}");

        // B. HlslOpticalFlowInterpolator (720p)
        using var optFlow = new QQPlayer.Playback.Interpolation.HlslOpticalFlowInterpolator(device);
        for (var i = 0; i < 3; i++)
            optFlow.Interpolate(device, queue, tex0, tex1, w720, h720, 0.5f, outTex, 1.0f);
        optFlow.Reset();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int flowRuns = 10;
        for (var i = 0; i < flowRuns; i++)
            optFlow.Interpolate(device, queue, tex0, tex1, w720, h720, 0.5f, outTex, 1.0f);
        optFlow.Reset();
        sw.Stop();
        var flowMs = sw.Elapsed.TotalMilliseconds / flowRuns;
        Console.WriteLine($"  [GPU Bench] HLSL Optical Flow 720p: {flowMs:F2} ms/frame ({1000.0 / Math.Max(0.01, flowMs):F1} fps)");

        var flowCenter = SampleBoxLuminance(device, queue, outTex, w720, h720, centerX: 288, centerY: 348);
        var flowBg = SampleBoxLuminance(device, queue, outTex, w720, h720, centerX: 40, centerY: 40);
        Check("gpu-hlsl-optical-flow-valid", flowCenter > 150 && flowBg < 50, $"mid={flowCenter:F1} bg={flowBg:F1}");

        // B2. HlslOpticalFlowInterpolator (4K with 80px motion -> validates resolution-normalized pyramid)
        const int w4k = 3840, h4k = 2160;
        using var tex4k0 = CreateAndUploadBoxTexture(device, queue, w4k, h4k, boxX: 500, boxY: 1000, boxSize: 160, fg: 245, bg: 20);
        using var tex4k1 = CreateAndUploadBoxTexture(device, queue, w4k, h4k, boxX: 580, boxY: 1000, boxSize: 160, fg: 245, bg: 20);
        using var out4k = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateTexture2D(
            device, Vortice.DXGI.Format.R8G8B8A8_UNorm, w4k, h4k,
            Vortice.Direct3D12.ResourceFlags.AllowUnorderedAccess,
            Vortice.Direct3D12.ResourceStates.UnorderedAccess);
        optFlow.Interpolate(device, queue, tex4k0, tex4k1, w4k, h4k, 0.5f, out4k, 1.0f);
        optFlow.Reset();
        var flow4kMid = SampleBoxLuminance(device, queue, out4k, w4k, h4k, centerX: 620, centerY: 1080);
        var flow4kBg = SampleBoxLuminance(device, queue, out4k, w4k, h4k, centerX: 100, centerY: 100);
        Check("gpu-hlsl-optical-flow-4k-valid", flow4kMid > 150 && flow4kBg < 50, $"mid={flow4kMid:F1} bg={flow4kBg:F1}");

        // C. DirectMlRifeInterpolator (real ONNX on GPU, 720p + 1080p)
        if (!string.IsNullOrEmpty(liveModelPath) && File.Exists(liveModelPath))
        {
            using var rife = new QQPlayer.Playback.Interpolation.DirectMlRifeInterpolator(device, queue, dmlDev, liveModelPath);
            Check("gpu-dml-rife-session-ready", rife.IsReady);

            for (var i = 0; i < 2; i++)
                rife.Interpolate(device, queue, tex0, tex1, w720, h720, 0.5f, outTex, 1.0f);
            rife.Reset();

            sw.Restart();
            const int rifeRuns = 6;
            for (var i = 0; i < rifeRuns; i++)
                rife.Interpolate(device, queue, tex0, tex1, w720, h720, 0.5f, outTex, 1.0f);
            rife.Reset();
            sw.Stop();
            var rife720Ms = sw.Elapsed.TotalMilliseconds / rifeRuns;
            Console.WriteLine($"  [GPU Bench] DirectML RIFE 720p ({Path.GetFileName(liveModelPath)}): {rife720Ms:F2} ms/frame ({1000.0 / Math.Max(0.01, rife720Ms):F1} fps)");

            var rifeMid = SampleBoxLuminance(device, queue, outTex, w720, h720, centerX: 288, centerY: 348);
            var rifeBg = SampleBoxLuminance(device, queue, outTex, w720, h720, centerX: 40, centerY: 40);
            Check("gpu-dml-rife-720p-midpoint-valid", rifeMid > 140 && rifeBg < 50, $"mid={rifeMid:F1} bg={rifeBg:F1}");

            // 1080p native benchmark
            const int w1080 = 1920, h1080 = 1080;
            using var tex1080A = CreateAndUploadBoxTexture(device, queue, w1080, h1080, boxX: 300, boxY: 400, boxSize: 120, fg: 245, bg: 20);
            using var tex1080B = CreateAndUploadBoxTexture(device, queue, w1080, h1080, boxX: 380, boxY: 400, boxSize: 120, fg: 245, bg: 20);
            using var out1080 = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateTexture2D(
                device, Vortice.DXGI.Format.R8G8B8A8_UNorm, w1080, h1080,
                Vortice.Direct3D12.ResourceFlags.AllowUnorderedAccess,
                Vortice.Direct3D12.ResourceStates.UnorderedAccess);

            rife.Interpolate(device, queue, tex1080A, tex1080B, w1080, h1080, 0.5f, out1080, 1.0f);
            rife.Reset();
            sw.Restart();
            const int runs1080 = 5;
            for (var i = 0; i < runs1080; i++)
                rife.Interpolate(device, queue, tex1080A, tex1080B, w1080, h1080, 0.5f, out1080, 1.0f);
            rife.Reset();
            sw.Stop();
            var rife1080Ms = sw.Elapsed.TotalMilliseconds / runs1080;
            Console.WriteLine($"  [GPU Bench] DirectML RIFE 1080p ({Path.GetFileName(liveModelPath)}): {rife1080Ms:F2} ms/frame ({1000.0 / Math.Max(0.01, rife1080Ms):F1} fps)");
            var rife1080Mid = SampleBoxLuminance(device, queue, out1080, w1080, h1080, centerX: 400, centerY: 460);
            Check("gpu-dml-rife-1080p-midpoint-valid", rife1080Mid > 140, $"mid={rife1080Mid:F1}");

            // Also test rife_v2 (7-channel) if present on disk
            var v2Path = Path.Combine(engine.GetPrimaryRuntimeDirectory(), "models", "rife_v2", "rife_v4.26.onnx");
            if (File.Exists(v2Path))
            {
                using var rifeV2 = new QQPlayer.Playback.Interpolation.DirectMlRifeInterpolator(device, queue, dmlDev, v2Path);
                var okV2 = rifeV2.Interpolate(device, queue, tex0, tex1, w720, h720, 0.5f, outTex, 1.0f);
                rifeV2.Reset();
                var midV2 = SampleBoxLuminance(device, queue, outTex, w720, h720, centerX: 288, centerY: 348);
                Check("gpu-dml-rife-v2-7ch-valid", okV2 && midV2 > 140, $"mid={midV2:F1}");
            }
        }
        else
        {
            Console.WriteLine("  SKIP  gpu-dml-rife (no local .onnx model)");
        }

        return Task.CompletedTask;
    }

    private static unsafe Vortice.Direct3D12.ID3D12Resource CreateAndUploadBoxTexture(
        Vortice.Direct3D12.ID3D12Device device,
        Vortice.Direct3D12.ID3D12CommandQueue queue,
        int width,
        int height,
        int boxX,
        int boxY,
        int boxSize,
        byte fg,
        byte bg)
    {
        var tex = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateTexture2D(
            device, Vortice.DXGI.Format.B8G8R8A8_UNorm, width, height,
            Vortice.Direct3D12.ResourceFlags.None,
            Vortice.Direct3D12.ResourceStates.CopyDest);

        var rowPitch = (width * 4 + 255) & ~255;
        var uploadBytes = (ulong)rowPitch * (ulong)height;
        using var upload = device.CreateCommittedResource(
            Vortice.Direct3D12.HeapType.Upload,
            Vortice.Direct3D12.HeapFlags.None,
            Vortice.Direct3D12.ResourceDescription.Buffer(uploadBytes),
            Vortice.Direct3D12.ResourceStates.GenericRead,
            null);

        void* pMapped = null;
        var empty = new Vortice.Direct3D12.Range(0, 0);
        upload.Map(0, empty, &pMapped).CheckError();
        try
        {
            var dst = (byte*)pMapped;
            for (var y = 0; y < height; y++)
            {
                var row = dst + y * rowPitch;
                var inY = boxSize > 0 && y >= boxY && y < boxY + boxSize;
                for (var x = 0; x < width; x++)
                {
                    var v = (inY && x >= boxX && x < boxX + boxSize) ? fg : bg;
                    row[x * 4 + 0] = v;
                    row[x * 4 + 1] = v;
                    row[x * 4 + 2] = v;
                    row[x * 4 + 3] = 255;
                }
            }
        }
        finally
        {
            upload.Unmap(0, null);
        }

        using var alloc = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateComputeAllocator(device);
        using var cmdList = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateCommandList(device, alloc);
        using var fence = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateFence(device);
        using var ev = new AutoResetEvent(false);

        alloc.Reset();
        cmdList.Reset(alloc, null);
        var dstLoc = new Vortice.Direct3D12.TextureCopyLocation(tex, 0);
        var srcLoc = new Vortice.Direct3D12.TextureCopyLocation(upload, new Vortice.Direct3D12.PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new Vortice.Direct3D12.SubresourceFootPrint(Vortice.DXGI.Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, (uint)rowPitch)
        });
        cmdList.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
        cmdList.ResourceBarrierTransition(tex, Vortice.Direct3D12.ResourceStates.CopyDest, Vortice.Direct3D12.ResourceStates.NonPixelShaderResource);
        cmdList.Close();
        queue.ExecuteCommandLists(1, [cmdList]);
        queue.Signal(fence, 1).CheckError();
        QQPlayer.Playback.Interpolation.D3D12ComputeHelper.WaitForFence(fence, 1, ev);
        return tex;
    }

    private static unsafe double SampleBoxLuminance(
        Vortice.Direct3D12.ID3D12Device device,
        Vortice.Direct3D12.ID3D12CommandQueue queue,
        Vortice.Direct3D12.ID3D12Resource tex,
        int width,
        int height,
        int centerX,
        int centerY)
    {
        var rowPitch = (width * 4 + 255) & ~255;
        var bytes = (ulong)rowPitch * (ulong)height;
        using var readback = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateReadbackBuffer(device, bytes);
        using var alloc = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateComputeAllocator(device);
        using var cmdList = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateCommandList(device, alloc);
        using var fence = QQPlayer.Playback.Interpolation.D3D12ComputeHelper.CreateFence(device);
        using var ev = new AutoResetEvent(false);

        alloc.Reset();
        cmdList.Reset(alloc, null);
        cmdList.ResourceBarrierTransition(tex, Vortice.Direct3D12.ResourceStates.UnorderedAccess, Vortice.Direct3D12.ResourceStates.CopySource);
        var dstLoc = new Vortice.Direct3D12.TextureCopyLocation(readback, new Vortice.Direct3D12.PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new Vortice.Direct3D12.SubresourceFootPrint(tex.Description.Format, (uint)width, (uint)height, 1, (uint)rowPitch)
        });
        var srcLoc = new Vortice.Direct3D12.TextureCopyLocation(tex, 0);
        cmdList.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
        cmdList.ResourceBarrierTransition(tex, Vortice.Direct3D12.ResourceStates.CopySource, Vortice.Direct3D12.ResourceStates.UnorderedAccess);
        cmdList.Close();
        queue.ExecuteCommandLists(1, [cmdList]);
        queue.Signal(fence, 1).CheckError();
        QQPlayer.Playback.Interpolation.D3D12ComputeHelper.WaitForFence(fence, 1, ev);

        void* pMapped = null;
        var range = new Vortice.Direct3D12.Range(0, (nuint)bytes);
        readback.Map(0, range, &pMapped).CheckError();
        try
        {
            var src = (byte*)pMapped;
            double sum = 0;
            int cnt = 0;
            for (var dy = -8; dy <= 8; dy++)
            {
                var y = Math.Clamp(centerY + dy, 0, height - 1);
                var row = src + y * rowPitch;
                for (var dx = -8; dx <= 8; dx++)
                {
                    var x = Math.Clamp(centerX + dx, 0, width - 1);
                    sum += (row[x * 4 + 0] + row[x * 4 + 1] + row[x * 4 + 2]) / 3.0;
                    cnt++;
                }
            }
            return sum / Math.Max(1, cnt);
        }
        finally
        {
            readback.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
        }
    }

    private static void JellyfinPlaybackDecisionTests()
    {
        var rmvb = new JellyfinMediaSource
        {
            Id = "rm1",
            Path = "/mnt/media/Law.And.Order.S1.EP15.rmvb",
            Container = "rm",
            VideoType = "VideoFile",
            SupportsDirectPlay = false,
            SupportsDirectStream = false,
            SupportsTranscoding = true
        };
        Check("jf-rmvb-mpv-directplay", JellyfinClient.CanMpvDirectPlay(rmvb));
        Check("jf-rmvb-no-remux", !JellyfinClient.NeedsServerTranscode(rmvb));
        Check("jf-rmvb-stream-ext", JellyfinClient.StreamFileExtension(rmvb) == "rmvb",
            $"got {JellyfinClient.StreamFileExtension(rmvb)}");
    }

    private static void ShortcutManagerTests()
    {
        var mgr = new ShortcutManager();
        mgr.ResetToDefaults();

        // 1. Check default shortcuts exist
        Check("shortcut-def-count", mgr.Definitions.Count >= 25, $"got {mgr.Definitions.Count}");
        Check("shortcut-playpause-default", mgr.MatchAction("Space", false, false, false) == ShortcutAction.PlayPause);
        Check("shortcut-skip-backward", mgr.MatchAction("Left", false, false, false) == ShortcutAction.SkipBackward);
        Check("shortcut-skip-large-forward", mgr.MatchAction("Right", true, false, false) == ShortcutAction.SkipLargeForward);
        Check("shortcut-skip-extralarge-forward", mgr.MatchAction("Tab", false, false, false) == ShortcutAction.SkipExtraLargeForward);
        Check("shortcut-skip-extralarge-backward", mgr.MatchAction("Tab", false, true, false) == ShortcutAction.SkipExtraLargeBackward);
        Check("shortcut-mute", mgr.MatchAction("M", false, false, false) == ShortcutAction.ToggleMute);
        Check("shortcut-fullscreen-enter", mgr.MatchAction("Enter", false, false, false) == ShortcutAction.ToggleFullscreen);
        Check("shortcut-fullscreen-f", mgr.MatchAction("F", false, false, false) == ShortcutAction.ToggleFullscreen);
        Check("shortcut-speedup", mgr.MatchAction("C", false, false, false) == ShortcutAction.SpeedUp);
        Check("shortcut-speeddown", mgr.MatchAction("X", false, false, false) == ShortcutAction.SpeedDown);
        Check("shortcut-speedreset", mgr.MatchAction("Z", false, false, false) == ShortcutAction.ResetSpeed);

        // 2. Gesture Parsing & ToString
        var g1 = ShortcutGesture.Parse("Ctrl+Shift+P");
        Check("shortcut-parse-mods", g1.Modifiers == (ShortcutModifiers.Ctrl | ShortcutModifiers.Shift) && g1.Key == "P");
        Check("shortcut-gesture-tostring", g1.ToString() == "Ctrl + Shift + P", $"got {g1}");

        // 3. Custom binding and conflict detection
        var conflict = mgr.FindConflictingAction(new ShortcutGesture("Space"));
        Check("shortcut-conflict-found", conflict == ShortcutAction.PlayPause);

        mgr.SetPrimaryGesture(ShortcutAction.PlayPause, new ShortcutGesture("K"));
        Check("shortcut-custom-bound", mgr.MatchAction("K", false, false, false) == ShortcutAction.PlayPause);
        Check("shortcut-old-unbound", mgr.MatchAction("Space", false, false, false) == null);
        Check("shortcut-is-modified", mgr.IsModifiedFromDefault(ShortcutAction.PlayPause));

        // 4. Save and load from custom dictionary
        var map = mgr.SaveToCustomMap();
        Check("shortcut-map-saved", map.ContainsKey("PlayPause") && map["PlayPause"] == "K");

        var mgr2 = new ShortcutManager();
        mgr2.LoadFromSettings(map);
        Check("shortcut-map-loaded", mgr2.MatchAction("K", false, false, false) == ShortcutAction.PlayPause);

        // 5. Reset action and reset all
        mgr2.ResetAction(ShortcutAction.PlayPause);
        Check("shortcut-reset-action", mgr2.MatchAction("Space", false, false, false) == ShortcutAction.PlayPause);
        Check("shortcut-not-modified", !mgr2.IsModifiedFromDefault(ShortcutAction.PlayPause));

        mgr2.ResetToDefaults();
        Check("shortcut-reset-all", mgr2.MatchAction("Space", false, false, false) == ShortcutAction.PlayPause);
    }

    private static async Task TestWmvSeekResumeAsync()
    {
        await Task.CompletedTask;
        Console.WriteLine("  SKIP  legacy-vs-seek-probe (VapourSynth replaced by zero-copy GPU presenter)");
    }

    private static async Task TestMpvEnhancePipelineAsync()
    {
        try
        {
            var mpv = new QQPlayer.Playback.MpvInstance();
            mpv.SetOption("vo", "null");
            mpv.SetOption("ao", "null");
            mpv.SetOption("gpu-api", "d3d11");
            mpv.SetOption("hwdec", "auto");
            var player = new QQPlayer.Playback.MpvPlayer(mpv);
            player.ApplyBaseOptions();
            player.Initialize();

            var pipeline = new QQPlayer.Playback.EnhancementPipeline(player);
            pipeline.DecodeMode = QQPlayer.Playback.HwDecMode.Auto;
            pipeline.UpscaleEnabled = true;
            pipeline.HdrEnabled = true;
            pipeline.Interpolation = QQPlayer.Playback.InterpolationLevel.AiRife;
            pipeline.ApplyAll();

            var vf = mpv.GetPropertyString("vf") ?? string.Empty;
            var hwdec = mpv.GetPropertyString("hwdec") ?? string.Empty;
            Check("mpv-pipeline-no-vapoursynth", !vf.Contains("vapoursynth", StringComparison.OrdinalIgnoreCase), $"vf={vf}");
            Check("mpv-pipeline-d3d11vpp-with-ai-interp", vf.Contains("d3d11vpp", StringComparison.OrdinalIgnoreCase), $"vf={vf}");
            Check("mpv-pipeline-zero-copy-hwdec", hwdec == "auto", $"hwdec={hwdec}");

            pipeline.UpscaleEnabled = false;
            pipeline.HdrEnabled = false;
            pipeline.Interpolation = QQPlayer.Playback.InterpolationLevel.Off;
            pipeline.ApplyAll();
            var vfCleared = mpv.GetPropertyString("vf") ?? string.Empty;
            Check("mpv-enhance-clear", string.IsNullOrEmpty(vfCleared), $"vf={vfCleared}");

            var testVideo = Environment.GetEnvironmentVariable("QPLAYER_TEST_VIDEO");
            if (!string.IsNullOrWhiteSpace(testVideo) && File.Exists(testVideo))
            {
                player.Load(testVideo);
                await Task.Delay(1000);
                pipeline.UpscaleEnabled = true;
                pipeline.Interpolation = QQPlayer.Playback.InterpolationLevel.AiRife;
                pipeline.ApplyAll();
                await Task.Delay(500);
                var vfLive = mpv.GetPropertyString("vf") ?? string.Empty;
                Check("mpv-live-d3d11vpp-active", vfLive.Contains("d3d11vpp", StringComparison.OrdinalIgnoreCase) && !vfLive.Contains("vapoursynth", StringComparison.OrdinalIgnoreCase), $"vf={vfLive}");
                player.Stop();
            }

            pipeline.Dispose();
            player.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  FAIL  mpv-enhance-pipeline exception: {ex.Message}");
            _failed++;
        }
    }

    private static async Task LiveWgcMpvPresenterTestAsync(string? liveModelPath)
    {
        var y4mPath = Path.Combine(Path.GetTempPath(), $"qplayer-verify-live-{Guid.NewGuid():N}.y4m");
        const int w = 640, h = 360;
        try
        {
            // Generate a tiny deterministic 2-second 24fps YUV4MPEG2 stream with a moving bright bar
            await using (var fs = new FileStream(y4mPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var hdr = System.Text.Encoding.ASCII.GetBytes($"YUV4MPEG2 W{w} H{h} F24:1 Ip A1:1 C420jpeg\n");
                await fs.WriteAsync(hdr);
                var frameTag = System.Text.Encoding.ASCII.GetBytes("FRAME\n");
                var yPlane = new byte[w * h];
                var uvPlane = new byte[(w / 2) * (h / 2)];
                Array.Fill(uvPlane, (byte)128);
                for (var f = 0; f < 48; f++)
                {
                    await fs.WriteAsync(frameTag);
                    Array.Fill(yPlane, (byte)24);
                    var barX = (f * 12) % (w - 64);
                    for (var y = 60; y < h - 60; y++)
                        Array.Fill(yPlane, (byte)230, y * w + barX, 64);
                    await fs.WriteAsync(yPlane);
                    await fs.WriteAsync(uvPlane);
                    await fs.WriteAsync(uvPlane);
                }
            }

            using var host = new Win32VerifyHost(w, h);
            host.Start();

            using var mpv = new QQPlayer.Playback.MpvInstance();
            mpv.SetOption("vo", "gpu-next");
            mpv.SetOption("gpu-api", "d3d11");
            mpv.SetOption("hwdec", "auto-safe");
            mpv.SetOption("ao", "null");
            mpv.SetOption("loop-file", "inf");
            using var player = new QQPlayer.Playback.MpvPlayer(mpv);
            player.ApplyBaseOptions();
            player.Initialize();
            player.AttachWindow(host.VideoHwnd);
            player.Load(y4mPath);

            // Let mpv render a few frames before starting presenter
            await Task.Delay(500);

            using var presenter = new QQPlayer.Playback.Interpolation.GpuInterpolationPresenter(new VerifyLogger());
            presenter.OutputReadyChanged += ready => host.SetPresenterVisible(ready);

            // 1. Test Optical Flow live end-to-end (use window capture when an interactive foreground exists; monitor capture in isolated shell window stations)
            var useWindowCapture = Win32VerifyHost.GetForegroundHwndNative() != IntPtr.Zero;
            presenter.Configure(QQPlayer.Playback.Interpolation.GpuInterpBackendKind.OpticalFlow, "60", null, 24.0, 60.0);
            var startSw = System.Diagnostics.Stopwatch.StartNew();
            var startedOpt = useWindowCapture
                ? presenter.Start(host.VideoHwnd, host.PresenterHwnd, w, h)
                : presenter.StartForMonitor(Win32VerifyHost.GetMonitorForWindow(host.VideoHwnd), host.PresenterHwnd, w, h);
            startSw.Stop();
            Check("live-wgc-optflow-nonblocking-start", startedOpt && startSw.ElapsedMilliseconds < 200, $"ms={startSw.ElapsedMilliseconds}");

            await Task.Delay(1300);
            var telOpt = presenter.GetTelemetry();
            var capBefore = telOpt.CapturedFrames;
            var presBefore = telOpt.PresentedFrames;
            Console.WriteLine($"  [Live WGC OpticalFlow ({(useWindowCapture ? "Window" : "Monitor")})] cap={capBefore}, pres={presBefore}, fps={telOpt.MeasuredOutputFps:F1}, ready={presenter.IsOutputReady}, err={telOpt.LastError ?? "none"}");
            Check("live-wgc-optflow-captures-and-ready", capBefore >= 3 && presenter.IsOutputReady, $"cap={capBefore}, ready={presenter.IsOutputReady}, err={telOpt.LastError}");
            Check("live-wgc-optflow-presents-frames", presBefore >= 10 && telOpt.LastError == null, $"pres={presBefore}, err={telOpt.LastError}");

            // Also verify frames CONTINUE presenting smoothly after presenter covers mpv
            await Task.Delay(500);
            var telOptAfter = presenter.GetTelemetry();
            Console.WriteLine($"  [Live WGC OpticalFlow +0.5s] cap={telOptAfter.CapturedFrames}, pres={telOptAfter.PresentedFrames}");
            Check("live-wgc-optflow-continuous-present", telOptAfter.PresentedFrames > presBefore && telOptAfter.LastError == null,
                $"cap {capBefore}->{telOptAfter.CapturedFrames}, pres {presBefore}->{telOptAfter.PresentedFrames}");

            // 2. Test DirectML RIFE live end-to-end if local ONNX model exists
            if (!string.IsNullOrEmpty(liveModelPath) && File.Exists(liveModelPath))
            {
                presenter.Configure(QQPlayer.Playback.Interpolation.GpuInterpBackendKind.DirectMlRife, "60", liveModelPath, 24.0, 60.0);
                await Task.Delay(1400);
                var telRife = presenter.GetTelemetry();
                Console.WriteLine($"  [Live WGC DirectML RIFE] cap={telRife.CapturedFrames}, pres={telRife.PresentedFrames}, backend={telRife.ActiveBackendName}, fps={telRife.MeasuredOutputFps:F1}, inferMs={telRife.AvgInferenceMs:F1}, err={telRife.LastError ?? "none"}");
                Check("live-wgc-dml-rife-active",
                    telRife.PresentedFrames > telOptAfter.PresentedFrames &&
                    telRife.ActiveBackendName.Contains("DirectML RIFE", StringComparison.OrdinalIgnoreCase) &&
                    telRife.LastError == null,
                    $"backend={telRife.ActiveBackendName}, pres={telRife.PresentedFrames}, err={telRife.LastError}");
            }

            var stopSw = System.Diagnostics.Stopwatch.StartNew();
            presenter.Stop();
            stopSw.Stop();
            Check("live-wgc-nonblocking-stop", stopSw.ElapsedMilliseconds < 200 && !presenter.IsOutputReady, $"ms={stopSw.ElapsedMilliseconds}");

            player.Stop();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  FAIL  live-wgc-mpv exception: {ex}");
            _failed++;
        }
        finally
        {
            try { if (File.Exists(y4mPath)) File.Delete(y4mPath); } catch { }
        }
    }

    private sealed class Win32VerifyHost : IDisposable
    {
        private readonly int _w;
        private readonly int _h;
        private readonly ManualResetEventSlim _ready = new(false);
        private volatile bool _quit;
        private volatile bool _presenterVisible;
        private volatile bool _dirtyVisibility;
        private Thread? _thread;
        public IntPtr VideoHwnd { get; private set; }
        public IntPtr PresenterHwnd { get; private set; }

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        private static WndProcDelegate? _proc;

        public Win32VerifyHost(int w, int h) { _w = w; _h = h; }

        public static IntPtr GetMonitorForWindow(IntPtr hwnd) => MonitorFromWindow(hwnd, 1 /* MONITOR_DEFAULTTOPRIMARY */);

        public static IntPtr GetForegroundHwndNative() => GetForegroundWindow();

        public void Start()
        {
            _thread = new Thread(PumpLoop) { IsBackground = true, Name = "VerifyWin32Host" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(5000);
        }

        public void SetPresenterVisible(bool visible)
        {
            _presenterVisible = visible;
            _dirtyVisibility = true;
        }

        private void PumpLoop()
        {
            _proc ??= (h, m, w, l) => (m == 0x0014 && h == PresenterHwnd) ? new IntPtr(1) : DefWindowProc(h, m, w, l);
            var cls = $"QplayerVerifyWnd_{Environment.ProcessId}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WNDCLASSEX>(),
                style = 0x0001 | 0x0002,
                lpfnWndProc = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = GetModuleHandle(null),
                hbrBackground = GetStockObject(4 /* BLACK_BRUSH */),
                lpszClassName = cls
            };
            RegisterClassEx(ref wc);

            VideoHwnd = CreateWindowEx(0x08000000, cls, "VerifyVideo", 0x80000000, 40, 40, _w, _h, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            PresenterHwnd = CreateWindowEx(0x08000000, cls, "VerifyPresenter", 0x80000000, 40, 40, _w, _h, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            SetWindowPos(VideoHwnd, IntPtr.Zero, 40, 40, _w, _h, 0x0010 | 0x0040 | 0x0004);
            ShowWindow(VideoHwnd, 4);
            ShowWindow(VideoHwnd, 4);
            UpdateWindow(VideoHwnd);
            _ready.Set();

            while (!_quit)
            {
                while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, 1))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                if (_dirtyVisibility)
                {
                    _dirtyVisibility = false;
                    if (_presenterVisible)
                    {
                        SetWindowPos(PresenterHwnd, IntPtr.Zero, 40, 40, _w, _h, 0x0010 | 0x0040);
                        SetWindowPos(VideoHwnd, PresenterHwnd, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                    }
                    else
                    {
                        SetWindowPos(PresenterHwnd, IntPtr.Zero, -32000, -32000, _w, _h, 0x0004 | 0x0010 | 0x0080);
                    }
                }
                Thread.Sleep(5);
            }

            if (PresenterHwnd != IntPtr.Zero) DestroyWindow(PresenterHwnd);
            if (VideoHwnd != IntPtr.Zero) DestroyWindow(VideoHwnd);
        }

        public void Dispose()
        {
            _quit = true;
            _thread?.Join(2000);
            _ready.Dispose();
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x; public int y; }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG msg);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG msg);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool UpdateWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern IntPtr GetStockObject(int fnObject);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? mod);
    }

    private sealed class VerifyLogger : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Console.WriteLine($"  [{logLevel}] {formatter(state, exception)}{(exception != null ? Environment.NewLine + exception : "")}");
        }
    }

    private static void MpvNativeUtf8Tests()
    {
        var methodNames = new[]
        {
            "mpv_create_client",
            "mpv_set_option_string",
            "mpv_command_string",
            "mpv_set_property",
            "mpv_set_property_string",
            "mpv_get_property",
            "mpv_get_property_string",
            "mpv_observe_property",
            "mpv_request_log_messages"
        };

        var methods = typeof(QQPlayer.Playback.Interop.MpvNative)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(m => methodNames.Contains(m.Name, StringComparer.Ordinal))
            .ToList();

        var checkedParams = 0;
        var badParams = new List<string>();
        foreach (var m in methods)
        {
            foreach (var p in m.GetParameters())
            {
                if (p.ParameterType != typeof(string)) continue;
                checkedParams++;
                var attr = p.GetCustomAttributes(typeof(System.Runtime.InteropServices.MarshalAsAttribute), false)
                    .OfType<System.Runtime.InteropServices.MarshalAsAttribute>()
                    .FirstOrDefault();
                if (attr is null || attr.Value != System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)
                    badParams.Add($"{m.Name}.{p.Name}={attr?.Value.ToString() ?? "none"}");
            }
        }

        Check("mpv-native-utf8-marshaling", checkedParams >= 12 && badParams.Count == 0,
            $"checked={checkedParams}, bad=[{string.Join(", ", badParams)}]");
    }

    private static async Task MissingThumbnailTerminationTestAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "qplayer-verify-thumbsdb-" + Guid.NewGuid().ToString("N") + ".db");
        var thumbDir = Path.Combine(Path.GetTempPath(), "qplayer-verify-thumbsout-" + Guid.NewGuid().ToString("N"));
        DbInitializer.Initialize(DbInitializer.BuildConnectionString(dbPath));

        Func<QplayerDbContext> factory = () =>
        {
            var options = new DbContextOptionsBuilder<QplayerDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(dbPath))
                .Options;
            return new QplayerDbContext(options);
        };

        await using (var db = factory())
        {
            var lib = new QQPlayer.Data.Entities.Library { Name = "MissingTest" };
            db.Libraries.Add(lib);
            await db.SaveChangesAsync();

            var folder = new QQPlayer.Data.Entities.LibraryFolder
            {
                LibraryId = lib.Id,
                Path = @"Z:\NonExistentOfflineDrive\Media",
                Recursive = true
            };
            db.LibraryFolders.Add(folder);
            await db.SaveChangesAsync();

            for (var i = 0; i < 10; i++)
            {
                var path = $@"Z:\NonExistentOfflineDrive\Media\missing_{i}.mkv";
                db.MediaFiles.Add(new QQPlayer.Data.Entities.MediaFile
                {
                    LibraryId = lib.Id,
                    LibraryFolderId = folder.Id,
                    Path = path,
                    PathKey = path.ToUpperInvariant(),
                    Directory = @"Z:\NonExistentOfflineDrive\Media",
                    FileName = $"missing_{i}.mkv",
                    Ext = ".mkv"
                });
            }
            await db.SaveChangesAsync();
        }

        var extractor = new CountingThumbnailExtractor();
        var thumbnails = new ThumbnailService(factory, thumbDir);
        await using var library = new MediaLibraryService(factory, thumbnails, probe: null, extractor: extractor);

        var method = typeof(MediaLibraryService).GetMethod(
            "GenerateMissingThumbnailsAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Check("missing-thumb-method-found", method is not null);
        if (method is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var task = (Task)method.Invoke(library, new object[] { cts.Token })!;
        await task.WaitAsync(TimeSpan.FromSeconds(3));
        sw.Stop();

        Check("missing-thumb-terminates-fast", !cts.IsCancellationRequested && sw.ElapsedMilliseconds < 3000,
            $"ms={sw.ElapsedMilliseconds}, canceled={cts.IsCancellationRequested}");
        Check("missing-thumb-zero-extractor-calls", extractor.Calls == 0, $"calls={extractor.Calls}");

        try { if (Directory.Exists(thumbDir)) Directory.Delete(thumbDir, true); } catch { }
        try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
    }

    private static async Task MpvMediaProbeConcurrencyTestAsync()
    {
        var probe = new QQPlayer.Playback.MpvMediaProbe(new VerifyLogger());
        var tasks = new List<Task<MediaProbeResult?>>(6);
        for (var i = 0; i < 6; i++)
        {
            var fakePath = Path.Combine(Path.GetTempPath(), $"qplayer-missing-{Guid.NewGuid():N}-{i}.mkv");
            tasks.Add(probe.ProbeAsync(fakePath));
        }

        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(8));
        probe.Dispose();
        probe.Dispose();

        Check("mpv-probe-concurrent-all-null-no-crash", results.Length == 6 && results.All(r => r is null));
    }

    private static async Task RegressionBatch1And2TestsAsync()
    {
        // 1. SQLite Cache=Private + PRAGMA synchronous=NORMAL + busy_timeout=5000
        var dbPath = Path.Combine(Path.GetTempPath(), $"qplayer-pragma-{Guid.NewGuid():N}.db");
        try
        {
            var connStr = DbInitializer.BuildConnectionString(dbPath);
            Check("sqlite-cache-private",
                connStr.Contains("Cache=Private", StringComparison.OrdinalIgnoreCase) &&
                !connStr.Contains("Cache=Shared", StringComparison.OrdinalIgnoreCase),
                connStr);

            DbInitializer.Initialize(connStr);
            var options = DbInitializer.CreateOptions(connStr);
            await using var db = new QplayerDbContext(options);
            await db.Database.OpenConnectionAsync();

            long syncMode = -1;
            long busyMs = -1;
            await using (var cmd = db.Database.GetDbConnection().CreateCommand())
            {
                cmd.CommandText = "PRAGMA synchronous;";
                syncMode = Convert.ToInt64(await cmd.ExecuteScalarAsync());
                cmd.CommandText = "PRAGMA busy_timeout;";
                busyMs = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }

            Check("sqlite-pragma-synchronous-normal", syncMode == 1, $"sync={syncMode}");
            Check("sqlite-pragma-busy-timeout", busyMs >= 5000, $"busy_timeout={busyMs}");
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(dbPath + suffix); } catch { }
            }
        }

        // 2. MpvInstance EVENT_LOG_MESSAGE ABI with VerifyLogger + msg-level=all=info
        var logOk = false;
        try
        {
            using var logMpv = new QQPlayer.Playback.MpvInstance(new VerifyLogger());
            logMpv.SetOption("vo", "null");
            logMpv.SetOption("ao", "null");
            logMpv.SetOption("msg-level", "all=info");
            logMpv.Initialize();
            logMpv.StartEventPump();
            await Task.Delay(150);
            _ = logMpv.GetPropertyString("mpv-version");
            logOk = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [mpv-log-message-abi] exception: {ex.Message}");
        }
        Check("mpv-log-message-abi-no-crash", logOk);

        // 3. MpvPlayer paused seek must keep pause == true
        var y4mPath = Path.Combine(Path.GetTempPath(), $"qplayer-pause-seek-{Guid.NewGuid():N}.y4m");
        try
        {
            const int w = 64, h = 64;
            await using (var fs = new FileStream(y4mPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"YUV4MPEG2 W{w} H{h} F24:1 Ip A1:1 C420jpeg\n"));
                var frameTag = System.Text.Encoding.ASCII.GetBytes("FRAME\n");
                var yPlane = new byte[w * h];
                var uvPlane = new byte[(w / 2) * (h / 2)];
                Array.Fill(uvPlane, (byte)128);
                for (var f = 0; f < 72; f++) // 3 seconds
                {
                    await fs.WriteAsync(frameTag);
                    await fs.WriteAsync(yPlane);
                    await fs.WriteAsync(uvPlane);
                    await fs.WriteAsync(uvPlane);
                }
            }

            using var mpv = new QQPlayer.Playback.MpvInstance(new VerifyLogger());
            mpv.SetOption("vo", "null");
            mpv.SetOption("ao", "null");
            mpv.SetOption("loop-file", "inf");
            using var player = new QQPlayer.Playback.MpvPlayer(mpv, new VerifyLogger());
            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.FileReady += () => readyTcs.TrySetResult();
            player.ApplyBaseOptions();
            player.Initialize();
            player.Load(y4mPath);

            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

            player.Pause();
            var pauseDeadline = Environment.TickCount64 + 1000;
            while (player.IsPaused != true && Environment.TickCount64 < pauseDeadline)
                await Task.Delay(20);

            var pausedBeforeSeek = player.IsPaused == true;
            player.Seek(1.5);
            await Task.Delay(400);

            var pausedAfterSeek = player.IsPaused == true && mpv.GetPropertyFlag("pause") == true;
            Check("mpv-paused-seek-stays-paused", pausedBeforeSeek && pausedAfterSeek,
                $"before={pausedBeforeSeek}, after={pausedAfterSeek}, prop={mpv.GetPropertyFlag("pause")}");
        }
        finally
        {
            try { File.Delete(y4mPath); } catch { }
        }
    }

    private static async Task PerformancePackTestsAsync()
    {
        // 1. SettingsStore memory cache + clone isolation + Save refresh
        var settingsPath = Path.Combine(Path.GetTempPath(), $"qplayer-settings-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(settingsPath);
            store.Save(new AppSettings
            {
                Volume = 77,
                CustomShortcuts = new Dictionary<string, string> { ["Play"] = "Space" }
            });
            var s1 = store.Load();
            s1.Volume = 10;
            s1.CustomShortcuts["Play"] = "P";

            var s2 = store.Load();
            Check("settings-cache-clone-isolated",
                s2.Volume == 77 && s2.CustomShortcuts.TryGetValue("Play", out var k) && k == "Space",
                $"vol={s2.Volume}");

            s2.Volume = 42;
            store.Save(s2);
            var s3 = store.Load();
            Check("settings-save-updates-cache", s3.Volume == 42, $"vol={s3.Volume}");
        }
        finally
        {
            try { File.Delete(settingsPath); } catch { }
            try { File.Delete(settingsPath + ".tmp"); } catch { }
        }

        // 2. DbInitializer fast path on second init (user_version == 2) & MediaLibraryService queue/backfill
        var dbPath = Path.Combine(Path.GetTempPath(), $"qplayer-perf-{Guid.NewGuid():N}.db");
        var mediaDir = Path.Combine(Path.GetTempPath(), $"qplayer-perf-media-{Guid.NewGuid():N}");
        var thumbDir = Path.Combine(Path.GetTempPath(), $"qplayer-perf-thumbs-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(mediaDir);
            var ep1 = Path.Combine(mediaDir, "ep1.mkv");
            var ep2 = Path.Combine(mediaDir, "ep2.mkv");
            await File.WriteAllBytesAsync(ep1, new byte[] { 1, 2, 3, 4 });
            await File.WriteAllBytesAsync(ep2, new byte[] { 1, 2, 3, 4 });

            var connStr = DbInitializer.BuildConnectionString(dbPath);
            DbInitializer.Initialize(connStr);
            DbInitializer.Initialize(connStr);

            long userVersion = 0;
            await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(connStr))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA user_version;";
                userVersion = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            Check("db-fastpath-user-version-2", userVersion == 2, $"user_version={userVersion}");

            var dbOptions = DbInitializer.CreateOptions(connStr);
            Func<QplayerDbContext> factory = () => new QplayerDbContext(dbOptions);
            var countingProbe = new CountingProbe();
            var thumbnails = new ThumbnailService(factory, thumbDir);
            await using var library = new MediaLibraryService(factory, thumbnails, probe: countingProbe, extractor: null);

            var m1 = await library.GetOrCreateMediaByPathAsync(ep1, probeMetadata: false);
            Check("direct-play-skips-probe",
                countingProbe.Calls == 0 && m1 is not null && m1.Duration is null,
                $"calls={countingProbe.Calls}, dur={m1?.Duration}");

            if (m1 is not null)
            {
                await library.UpdateMediaMetadataAsync(m1.Id, 123.5, 1920, 1080, "h264", "aac");
                var refreshed = await library.GetMediaAsync(m1.Id);
                Check("metadata-backfill-updates",
                    refreshed is not null && refreshed.Duration == 123.5 && refreshed.Width == 1920 && refreshed.Height == 1080,
                    $"dur={refreshed?.Duration}, w={refreshed?.Width}");
            }

            var queue = await library.GetPlaybackQueueAsync(ep1);
            Check("playback-queue-indexed-pathkey",
                queue.Count == 2 && m1 is not null && queue[0].Id == m1.Id && queue[1].Id == 0,
                $"count={queue.Count}, ids={string.Join(',', queue.Select(x => x.Id))}");
        }
        finally
        {
            try { if (Directory.Exists(mediaDir)) Directory.Delete(mediaDir, true); } catch { }
            try { if (Directory.Exists(thumbDir)) Directory.Delete(thumbDir, true); } catch { }
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(dbPath + suffix); } catch { }
            }
        }

        // 3. MpvPlayer native start= resume and reset on reload
        var y4mPath = Path.Combine(Path.GetTempPath(), $"qplayer-start-prop-{Guid.NewGuid():N}.y4m");
        try
        {
            const int w = 64, h = 64;
            await using (var fs = new FileStream(y4mPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"YUV4MPEG2 W{w} H{h} F24:1 Ip A1:1 C420jpeg\n"));
                var frameTag = System.Text.Encoding.ASCII.GetBytes("FRAME\n");
                var yPlane = new byte[w * h];
                var uvPlane = new byte[(w / 2) * (h / 2)];
                Array.Fill(uvPlane, (byte)128);
                for (var f = 0; f < 96; f++) // 4 seconds
                {
                    await fs.WriteAsync(frameTag);
                    await fs.WriteAsync(yPlane);
                    await fs.WriteAsync(uvPlane);
                    await fs.WriteAsync(uvPlane);
                }
            }

            using var mpv = new QQPlayer.Playback.MpvInstance(new VerifyLogger());
            mpv.SetOption("vo", "null");
            mpv.SetOption("ao", "null");
            using var player = new QQPlayer.Playback.MpvPlayer(mpv, new VerifyLogger());

            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.FileReady += () => readyTcs.TrySetResult();
            player.ApplyBaseOptions();
            player.Initialize();

            player.Load(y4mPath, startPosition: 1.5);
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            player.Pause();
            await Task.Delay(80);
            var pos1 = player.Position ?? -1;
            Check("mpv-native-start-resumes", pos1 >= 1.0, $"pos1={pos1:F3}");

            readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Load(y4mPath, startPosition: 0);
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            player.Pause();
            await Task.Delay(80);
            var pos2 = player.Position ?? -1;
            Check("mpv-native-start-resets-on-zero", pos2 >= 0 && pos2 < 0.8, $"pos2={pos2:F3}");
        }
        finally
        {
            try { File.Delete(y4mPath); } catch { }
        }
    }

    private static async Task Priority2PerfTestsAsync()
    {
        var y4mPath = Path.Combine(Path.GetTempPath(), $"qplayer-p2-thumb-{Guid.NewGuid():N}.y4m");
        var thumbOut = Path.Combine(Path.GetTempPath(), $"qplayer-p2-thumb-{Guid.NewGuid():N}.jpg");
        var dbPath = Path.Combine(Path.GetTempPath(), $"qplayer-p2-{Guid.NewGuid():N}.db");
        var thumbDir = Path.Combine(Path.GetTempPath(), $"qplayer-p2-thumbs-{Guid.NewGuid():N}");
        try
        {
            const int w = 640, h = 360;
            await using (var fs = new FileStream(y4mPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"YUV4MPEG2 W{w} H{h} F24:1 Ip A1:1 C420jpeg\n"));
                var frameTag = System.Text.Encoding.ASCII.GetBytes("FRAME\n");
                var yPlane = new byte[w * h];
                var uvPlane = new byte[(w / 2) * (h / 2)];
                Array.Fill(uvPlane, (byte)128);
                for (var f = 0; f < 48; f++) // 2 seconds
                {
                    await fs.WriteAsync(frameTag);
                    Array.Fill(yPlane, (byte)32);
                    for (var y = 40; y < h - 40; y++)
                        Array.Fill(yPlane, (byte)210, y * w + 100, 120);
                    await fs.WriteAsync(yPlane);
                    await fs.WriteAsync(uvPlane);
                    await fs.WriteAsync(uvPlane);
                }
            }

            // 1. MpvThumbnailExtractor outputs scaled JPEG
            using var extractor = new QQPlayer.Playback.MpvThumbnailExtractor(new VerifyLogger());
            var ok = extractor.ExtractThumbnail(y4mPath, thumbOut, TimeSpan.FromSeconds(0.5));
            var thumbBytes = ok && File.Exists(thumbOut) ? await File.ReadAllBytesAsync(thumbOut) : Array.Empty<byte>();
            var isJpeg = thumbBytes.Length > 100 && thumbBytes.Length < 60_000 && thumbBytes[0] == 0xFF && thumbBytes[1] == 0xD8;
            Check("thumb-extractor-scaled-jpg", isJpeg, $"ok={ok}, bytes={thumbBytes.Length}");

            // 2. ThumbnailService uses .jpg and cleans both .jpg and legacy .png
            var connStr = DbInitializer.BuildConnectionString(dbPath);
            DbInitializer.Initialize(connStr);
            var dbOptions = DbInitializer.CreateOptions(connStr);
            Func<QplayerDbContext> factory = () => new QplayerDbContext(dbOptions);
            var thumbs = new ThumbnailService(factory, thumbDir);
            Check("thumb-service-jpg-path", thumbs.GetThumbnailPath(123).EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));

            var orphanJpg = Path.Combine(thumbDir, "99991.jpg");
            var orphanPng = Path.Combine(thumbDir, "99992.png");
            await File.WriteAllBytesAsync(orphanJpg, new byte[] { 1, 2, 3 });
            await File.WriteAllBytesAsync(orphanPng, new byte[] { 1, 2, 3 });
            await thumbs.CleanupOrphanFilesAsync();
            Check("thumb-cleanup-orphans-jpg-and-png", !File.Exists(orphanJpg) && !File.Exists(orphanPng));

            var cachedJpg = Path.Combine(thumbDir, "777.jpg");
            var cachedPng = Path.Combine(thumbDir, "777.png");
            await File.WriteAllBytesAsync(cachedJpg, new byte[] { 1, 2, 3 });
            await File.WriteAllBytesAsync(cachedPng, new byte[] { 1, 2, 3 });
            thumbs.DeleteCacheFiles(new[] { 777 });
            Check("thumb-delete-cache-jpg-and-png", !File.Exists(cachedJpg) && !File.Exists(cachedPng));

            // 3. MpvPlayer.GetTracks JSON parsing
            using var mpv = new QQPlayer.Playback.MpvInstance(new VerifyLogger());
            mpv.SetOption("vo", "null");
            mpv.SetOption("ao", "null");
            using var player = new QQPlayer.Playback.MpvPlayer(mpv, new VerifyLogger());
            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.FileReady += () => readyTcs.TrySetResult();
            player.ApplyBaseOptions();
            player.Initialize();
            player.Load(y4mPath);
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var tracks = player.GetTracks();
            Check("mpv-get-tracks-json", tracks.Any(t => t.Type == "video" && t.Id > 0), $"count={tracks.Count}");
        }
        finally
        {
            try { File.Delete(y4mPath); } catch { }
            try { File.Delete(thumbOut); } catch { }
            try { if (Directory.Exists(thumbDir)) Directory.Delete(thumbDir, true); } catch { }
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    private sealed class CountingProbe : IMediaProbe
    {
        public int Calls;
        public Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<MediaProbeResult?>(new MediaProbeResult(600, 1920, 1080, "h264", "aac"));
        }
    }

    private sealed class CountingThumbnailExtractor : IThumbnailExtractor
    {
        public int Calls;
        public bool ExtractThumbnail(string videoPath, string outputPath, TimeSpan? at = null)
        {
            Interlocked.Increment(ref Calls);
            return false;
        }
    }

    private sealed class FakeProbe : IMediaProbe
    {
        public Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult<MediaProbeResult?>(new MediaProbeResult(600, 1920, 1080, "h264", "aac"));
    }
}
