using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using QQPlayer.App.Views;
using QQPlayer.Core.Jellyfin;
using QQPlayer.Core.Services;
using QQPlayer.Data;
using QQPlayer.Playback;

namespace QQPlayer.App;

public partial class App : Application
{
    public static ServiceLocator Services { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }
    public static ILogger? Logger { get; private set; }

    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            LogUnhandled("Application.UnhandledException", e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogUnhandled("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogUnhandled("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
    }

    private static void LogUnhandled(string source, Exception? ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qplayer");
            Directory.CreateDirectory(dir);
            var log = Path.Combine(dir, "crash.log");
            File.AppendAllText(log, $"[{DateTime.Now:O}] {source}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Never throw from the crash logger.
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // ---- Logging ----
        var appData0 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qplayer");
        Directory.CreateDirectory(appData0);
        var loggerFactory = LoggerFactory.Create(b =>
            b.AddDebug().SetMinimumLevel(LogLevel.Information)
             .AddProvider(new FileLoggerProvider(Path.Combine(appData0, "app.log"))));
        Logger = loggerFactory.CreateLogger("Qplayer");

        // ---- Data layer ----
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qplayer");
        Directory.CreateDirectory(appData);
        var dbPath = Path.Combine(appData, "qplayer.db");
        DbInitializer.Initialize(DbInitializer.BuildConnectionString(dbPath), Logger);

        Func<QplayerDbContext> dbFactory = () =>
        {
            var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<QplayerDbContext>()
                .UseSqlite(DbInitializer.BuildConnectionString(dbPath))
                .Options;
            return new QplayerDbContext(options);
        };
        var settingsStore = SettingsStore.ForApp(appData);
        var history = new PlaybackHistoryService(dbFactory);
        var thumbnails = new ThumbnailService(dbFactory, Path.Combine(appData, "thumbnails"), Logger);

        // ---- Playback ----
        var mpv = new MpvInstance(Logger);
        mpv.SetOption("terminal", "no");
        mpv.SetOption("log-file", Path.Combine(appData, "mpv.log"));
#if DEBUG
        mpv.SetOption("msg-level", "all=v");
#else
        mpv.SetOption("msg-level", "all=error");
#endif
        var player = new MpvPlayer(mpv, Logger);
        player.ApplyBaseOptions();
        player.Initialize();
        var pipeline = new EnhancementPipeline(player, Logger);
        var saved = settingsStore.Load();
        pipeline.DecodeMode = saved.DecodeMode switch
        {
            "nvdec" => HwDecMode.Nvdec,
            "d3d11va" => HwDecMode.D3d11Va,
            "software" => HwDecMode.Software,
            _ => HwDecMode.Auto
        };
        pipeline.UpscaleEnabled = saved.UpscaleEnabled;
        pipeline.HdrEnabled = saved.HdrEnabled;
        pipeline.Interpolation = (InterpolationLevel)saved.InterpolationLevel;
        pipeline.RifeEngine.SetCustomDirectory(saved.RifeCustomDirectory);
        pipeline.RifeEngine.Model = saved.RifeModel;
        pipeline.RifeEngine.TargetMode = saved.RifeTargetMode;
        pipeline.RifeEngine.UseFp16 = saved.RifeFp16;
        pipeline.RifeEngine.GpuDeviceId = saved.RifeGpuId;
        pipeline.RifeEngine.PrepareProcessEnvironment();
        pipeline.ApplyDecodeMode();
        player.SetVolume(saved.Volume);
        player.SetMute(saved.IsMuted);
        player.SetSpeed(saved.PlaybackSpeed);
        ThemeManager.ApplySkin(saved.ThemeSkin);

        var playbackManager = new PlaybackManager(player, pipeline, history, Logger);
        var playbackQueue = new PlaybackQueueService();

        // ---- Core ----
        var probe = new MpvMediaProbe(Logger);
        var extractor = new MpvThumbnailExtractor(Logger);
        var library = new MediaLibraryService(dbFactory, thumbnails, probe, extractor, Logger);
        var jellyfin = new JellyfinClient(settingsStore, Logger);
        Services = new ServiceLocator();
        Services.Register(() => probe);
        Services.Register(() => extractor);
        Services.Register(() => jellyfin);
        // Restore watchers only — a full rescan is explicit (toolbar button).
        _ = RestoreLibraryAsync(library, thumbnails);

        // ---- Services ----
        var dictionaryService = new DictionaryService(Logger);
        var flashEngine = new FlashPlaybackEngine(history, Logger);
        var subtitleTranslator = new SubtitleTranslationService(Logger);
        var subtitleLookahead = new SubtitleLookahead(Logger);
        var rifeRuntime = new RifeRuntimeManager(saved, Logger);
        var dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        subtitleTranslator.ConfirmDownloadAsync = (option, ct) => ConfirmModelDownloadAsync(option, dispatcherQueue, ct);
        Services.Register<IDictionaryService>(() => dictionaryService);
        Services.Register(() => dictionaryService);
        Services.Register(() => loggerFactory);
        Services.Register(() => settingsStore);
        Services.Register(() => history);
        Services.Register(() => thumbnails);
        Services.Register(() => library);
        Services.Register(() => playbackManager);
        Services.Register(() => playbackQueue);
        Services.Register(() => flashEngine);
        Services.Register(() => subtitleTranslator);
        Services.Register(() => subtitleLookahead);
        Services.Register(() => rifeRuntime);
        Services.Register(() => new HomeViewModel(library, playbackManager, settingsStore, jellyfin, dispatcherQueue));
        Services.Register(() => new FavoritesViewModel(library, dispatcherQueue));
        Services.Register(() => new LibraryViewModel(library, playbackManager, settingsStore, jellyfin, dispatcherQueue));
        Services.Register(() => new PlayerViewModel(playbackManager, playbackQueue, flashEngine, library, dispatcherQueue, settingsStore, subtitleTranslator, subtitleLookahead));
        Services.Register(() => new SettingsViewModel(library, playbackManager, settingsStore, jellyfin, dispatcherQueue, subtitleTranslator, rifeRuntime));
        Services.Register(() => new VideoSurfaceHost());

        // ---- Window ----
        _window = new MainWindow();
        MainWindowInstance = (MainWindow)_window;
        Services.Resolve<VideoSurfaceHost>().Create(MainWindowInstance.Hwnd);
        _window.Closed += OnWindowClosed;
        _window.Activate();

        // Self-test: --autoplay "<path>" drives the real playback path (diagnostics).
        // Unpackaged apps receive args via Environment, not LaunchActivatedEventArgs.
        var cmdArgs = Environment.GetCommandLineArgs();
        var autoplayIdx = Array.IndexOf(cmdArgs, "--autoplay");
        if (autoplayIdx >= 0 && autoplayIdx + 1 < cmdArgs.Length)
        {
            var autoplayPath = cmdArgs[autoplayIdx + 1];
            var dq = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            dq.TryEnqueue(() => MainWindowInstance.AutoPlay(autoplayPath));
        }
    }

    private static Task<bool> ConfirmModelDownloadAsync(SubtitleLlmOption option, DispatcherQueue dispatcher, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>();
        if (!dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    var xamlRoot = MainWindowInstance?.Content?.XamlRoot;
                    if (xamlRoot is null)
                    {
                        tcs.TrySetResult(false);
                        return;
                    }

                    var size = SubtitleModelDownloader.FormatSizeMb(option.ApproxMb);
                    var dialog = new ContentDialog
                    {
                        Title = "下载翻译模型",
                        Content = $"本地没有「{option.DisplayName}」。\n\n将从 Hugging Face 下载约 {size} 到本机，并校验 SHA256。\n下载期间请保持网络畅通。",
                        PrimaryButtonText = "下载",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = xamlRoot
                    };
                    ThemeManager.ApplyToDialog(dialog);
                    var result = await dialog.ShowAsync();
                    tcs.TrySetResult(result == ContentDialogResult.Primary);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetResult(false);
        }

        return tcs.Task.WaitAsync(ct);
    }

    private static async Task RestoreLibraryAsync(MediaLibraryService library, ThumbnailService thumbnails)
    {
        try
        {
            await library.StartWatchersAsync();
            await thumbnails.CleanupOrphanFilesAsync();
            library.StartBackgroundThumbnailGeneration();
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "Failed to restore library watchers");
        }
    }

    private static void OnWindowClosed(object sender, WindowEventArgs args)
    {
        // Tear down off the UI thread. Sync-over-async here deadlocks the dispatcher
        // and the process never actually exits.
        try
        {
            var teardown = Task.Run(Teardown);
            if (!teardown.Wait(TimeSpan.FromSeconds(4)))
                Logger?.LogWarning("Shutdown still running after 4s; continuing process exit");
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "Shutdown timed out or failed");
        }
    }

    private static void Teardown()
    {
        try { Services.Resolve<PlaybackManager>().Dispose(); }
        catch (Exception ex) { Logger?.LogWarning(ex, "Playback dispose failed"); }

        try { Services.Resolve<FlashPlaybackEngine>().Dispose(); }
        catch (Exception ex) { Logger?.LogWarning(ex, "Flash playback engine dispose failed"); }

        try { Services.Resolve<MediaLibraryService>().Dispose(); }
        catch (Exception ex) { Logger?.LogWarning(ex, "Library dispose failed"); }

        try { Services.Resolve<JellyfinClient>().Dispose(); } catch { }
        try { Services.Resolve<MpvMediaProbe>().Dispose(); } catch { }
        try { Services.Resolve<MpvThumbnailExtractor>().Dispose(); } catch { }
        try { Services.Resolve<VideoSurfaceHost>().Dispose(); } catch { }
        try { Services.Resolve<SubtitleTranslationService>().Dispose(); } catch { }
        try { Services.Resolve<SubtitleLookahead>().Dispose(); } catch { }
    }
}
