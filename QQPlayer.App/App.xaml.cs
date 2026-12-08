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

    /// <summary>
    /// Completes once the database, mpv and the remaining services are registered.
    /// The window shell is shown before this finishes; UI that needs services awaits it.
    /// </summary>
    public static Task Initialization { get; private set; } = Task.CompletedTask;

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
        // WinUI fail-fasts exceptions thrown inside DispatcherQueue callbacks without
        // surfacing them to Application.UnhandledException, so trace them separately.
        // Opt-in (set QPLAYER_TRACE_EXCEPTIONS=1) to avoid cost in normal runs.
        if (Environment.GetEnvironmentVariable("QPLAYER_TRACE_EXCEPTIONS") == "1")
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;
    }

    private static readonly object FirstChanceGate = new();
    private const long FirstChanceMaxBytes = 4 * 1024 * 1024;

    private static void OnFirstChanceException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    {
        var ex = e.Exception;
        if (ex is OperationCanceledException or TaskCanceledException) return;
        if (ex is System.IO.FileNotFoundException or System.IO.DirectoryNotFoundException) return;
        if (ex.GetType().FullName is not ("System.ArgumentException"
            or "System.ArgumentNullException"
            or "System.ArgumentOutOfRangeException"
            or "System.Runtime.InteropServices.COMException"
            or "System.InvalidOperationException"
            or "System.NullReferenceException"
            or "System.IndexOutOfRangeException"
            or "System.InvalidCastException"
            or "System.ObjectDisposedException")) return;

        try
        {
            lock (FirstChanceGate)
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qplayer");
                Directory.CreateDirectory(dir);
                var log = Path.Combine(dir, "firstchance.log");
                var info = new FileInfo(log);
                if (info.Exists && info.Length > FirstChanceMaxBytes)
                {
                    try { info.Delete(); } catch { }
                }
                File.AppendAllText(log,
                    $"[{DateTime.Now:O}] {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{Environment.StackTrace}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch
        {
            // Never throw from the diagnostic logger.
        }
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

        // ---- Cheap settings + composition root, needed before the window ctor runs ----
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qplayer");
        Directory.CreateDirectory(appData);
        var dbPath = Path.Combine(appData, "qplayer.db");
        var settingsStore = SettingsStore.ForApp(appData);
        var saved = settingsStore.Load();
        ThemeManager.ApplySkin(saved.ThemeSkin);
        ShortcutManager.Instance.LoadFromSettings(saved.CustomShortcuts);

        Services = new ServiceLocator();
        Services.Register(() => loggerFactory);
        Services.Register(() => settingsStore);
        var videoSurfaceHost = new VideoSurfaceHost();
        Services.Register(() => videoSurfaceHost);

        // ---- Database, mpv and the remaining services are built off the UI thread.
        // Show the window shell first so the native/db bring-up does not delay the frame.
        var dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        var initCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Initialization = initCompletion.Task;
        InitializeAsync(appData, dbPath, settingsStore, saved, dispatcherQueue, initCompletion);

        // ---- Window ----
        _window = new MainWindow();
        MainWindowInstance = (MainWindow)_window;
        videoSurfaceHost.Create(MainWindowInstance.Hwnd);
        _window.Closed += OnWindowClosed;
        _window.Activate();

        // Self-test: --autoplay "<path>" drives the real playback path (diagnostics).
        // Unpackaged apps receive args via Environment, not LaunchActivatedEventArgs.
        var cmdArgs = Environment.GetCommandLineArgs();
        var autoplayIdx = Array.IndexOf(cmdArgs, "--autoplay");
        if (autoplayIdx >= 0 && autoplayIdx + 1 < cmdArgs.Length)
            _ = AutoplayAfterInitAsync(cmdArgs[autoplayIdx + 1], dispatcherQueue);
    }

    /// <summary>
    /// Brings up the data layer and libmpv on a worker thread, then registers the
    /// remaining services back on the UI thread. Never throws: failures are logged so
    /// the shell window can still show an (empty) UI.
    /// </summary>
    private static void InitializeAsync(string appData, string dbPath, SettingsStore settingsStore,
        AppSettings saved, DispatcherQueue dispatcherQueue, TaskCompletionSource completion)
    {
        _ = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var services = CreatePlaybackServices(appData, dbPath, saved);
                Logger?.LogInformation("Startup: data + playback services ready in {ElapsedMs} ms", sw.ElapsedMilliseconds);

                if (!dispatcherQueue.TryEnqueue(() =>
                    {
                        try { RegisterServices(services, settingsStore, dispatcherQueue, sw); }
                        catch (Exception ex) { Logger?.LogError(ex, "Startup service registration failed"); }
                        finally { completion.TrySetResult(); }
                    }))
                {
                    Logger?.LogError("Startup: failed to enqueue service registration");
                    completion.TrySetResult();
                }
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Startup initialization failed; UI will start without services");
                completion.TrySetResult();
            }
        });
    }

    /// <summary>UI-thread part of startup: playback orchestration, services and view models.</summary>
    private static void RegisterServices(StartupServices services, SettingsStore settingsStore,
        DispatcherQueue dispatcherQueue, System.Diagnostics.Stopwatch sw)
    {
        var player = services.Player;
        var pipeline = services.Pipeline;
        var history = services.History;
        var thumbnails = services.Thumbnails;
        var dbFactory = services.DbFactory;

        var playbackManager = new PlaybackManager(player, pipeline, history, Logger);
        var videoSurfaceHost = Services.Resolve<VideoSurfaceHost>();
        pipeline.AttachSurfaces(videoSurfaceHost.Hwnd, videoSurfaceHost.PresenterHwnd);
        videoSurfaceHost.ViewportChanged += (w, h, vis) => pipeline.NotifyViewport(w, h, vis);
        pipeline.PostProcessActiveChanged += active =>
            dispatcherQueue.TryEnqueue(() => videoSurfaceHost.SetPostProcessActive(active));
        var playbackQueue = new PlaybackQueueService();

        var probe = new MpvMediaProbe(Logger);
        var extractor = new MpvThumbnailExtractor(Logger);
        var library = new MediaLibraryService(dbFactory, thumbnails, probe, extractor, Logger);
        var jellyfin = new JellyfinClient(settingsStore, Logger);
        Services.Register(() => probe);
        Services.Register(() => extractor);
        Services.Register(() => jellyfin);

        void SyncLibraryPause() =>
            library.SetBackgroundWorkPaused(playbackManager.CurrentMedia is not null ||
                (Services.TryResolveExisting<FlashPlaybackEngine>(out var fe) && fe!.IsActive));
        playbackManager.PlaybackActivityChanged += SyncLibraryPause;
        Services.Register<IDictionaryService>(() => Services.Resolve<DictionaryService>(), singleton: false);
        Services.RegisterLazy(() => new DictionaryService(Logger));
        Services.RegisterLazy(() =>
        {
            var fe = new FlashPlaybackEngine(history, Logger);
            fe.MediaLoaded += (_, _) => SyncLibraryPause();
            fe.PlaybackEnded += (_, _) => SyncLibraryPause();
            return fe;
        });
        Services.RegisterLazy(() =>
        {
            var translator = new SubtitleTranslationService(Logger);
            translator.ConfirmDownloadAsync = (option, ct) => ConfirmModelDownloadAsync(option, dispatcherQueue, ct, "下载翻译模型");
            return translator;
        });
        Services.RegisterLazy(() =>
        {
            var asr = new SubtitleAsrService(Logger);
            asr.ConfirmDownloadAsync = (option, ct) => ConfirmModelDownloadAsync(option, dispatcherQueue, ct, "下载语音识别模型");
            return asr;
        });
        Services.RegisterLazy(() => new SubtitleLookahead(Logger));
        Services.RegisterLazy(() => new RifeRuntimeManager(services.Settings, Logger));
        Services.Register(() => history);
        Services.Register(() => thumbnails);
        Services.Register(() => library);
        Services.Register(() => playbackManager);
        Services.Register(() => playbackQueue);
        Services.Register(() => new HomeViewModel(library, playbackManager, settingsStore, jellyfin, dispatcherQueue));
        Services.RegisterLazy(() => new FavoritesViewModel(library, dispatcherQueue));
        Services.RegisterLazy(() => new LibraryViewModel(library, playbackManager, settingsStore, jellyfin, dispatcherQueue));
        Services.RegisterLazy(() => new PlayerViewModel(
            playbackManager,
            playbackQueue,
            Services.Resolve<FlashPlaybackEngine>(),
            library,
            dispatcherQueue,
            settingsStore,
            Services.Resolve<SubtitleTranslationService>(),
            Services.Resolve<SubtitleLookahead>(),
            Services.Resolve<SubtitleAsrService>()));
        Services.RegisterLazy(() => new SettingsViewModel(
            library,
            playbackManager,
            settingsStore,
            jellyfin,
            dispatcherQueue,
            Services.Resolve<SubtitleTranslationService>(),
            Services.Resolve<RifeRuntimeManager>(),
            Services.Resolve<SubtitleAsrService>()));

        // Restore watchers only — a full rescan is explicit (toolbar button).
        _ = RestoreLibraryAsync(library, thumbnails);
        Logger?.LogInformation("Startup: initialization complete in {ElapsedMs} ms", sw.ElapsedMilliseconds);
    }

    /// <summary>Worker-thread part of startup: database migration, mpv and the enhancement pipeline.</summary>
    private static StartupServices CreatePlaybackServices(string appData, string dbPath, AppSettings saved)
    {
        var connStr = DbInitializer.BuildConnectionString(dbPath);
        var dbTask = Task.Run(() => DbInitializer.Initialize(connStr, Logger));

        var dbOptions = DbInitializer.CreateOptions(connStr);
        Func<QplayerDbContext> dbFactory = () => new QplayerDbContext(dbOptions);
        var history = new PlaybackHistoryService(dbFactory);
        var thumbnails = new ThumbnailService(dbFactory, Path.Combine(appData, "thumbnails"), Logger);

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
        pipeline.DecodeMode = saved.DecodeMode switch
        {
            "nvdec" => HwDecMode.Nvdec,
            "d3d11va" => HwDecMode.D3d11Va,
            "software" => HwDecMode.Software,
            _ => HwDecMode.Auto
        };
        var hasNvidia = GpuInfo.HasNvidiaGpu();
        pipeline.UpscaleEnabled = hasNvidia && saved.UpscaleEnabled;
        pipeline.HdrEnabled = hasNvidia && saved.HdrEnabled;
        pipeline.Interpolation = (InterpolationLevel)Math.Clamp(saved.InterpolationLevel, 0, 4);
        pipeline.RifeEngine.SetCustomDirectory(saved.RifeCustomDirectory);
        pipeline.RifeEngine.Model = saved.RifeModel;
        pipeline.RifeEngine.TargetMode = saved.RifeTargetMode;
        pipeline.RifeEngine.UseFp16 = saved.RifeFp16;
        pipeline.RifeEngine.GpuDeviceId = saved.RifeGpuId;
        pipeline.ApplyDecodeMode();

        player.SetVolume(saved.Volume);
        player.SetMute(saved.IsMuted);
        player.SetSpeed(saved.PlaybackSpeed);

        dbTask.GetAwaiter().GetResult();
        return new StartupServices(player, pipeline, history, thumbnails, dbFactory, saved);
    }

    private static async Task AutoplayAfterInitAsync(string path, DispatcherQueue dispatcherQueue)
    {
        await Initialization.ConfigureAwait(false);
        dispatcherQueue.TryEnqueue(() => MainWindowInstance?.AutoPlay(path));
    }

    private sealed record StartupServices(
        MpvPlayer Player,
        EnhancementPipeline Pipeline,
        PlaybackHistoryService History,
        ThumbnailService Thumbnails,
        Func<QplayerDbContext> DbFactory,
        AppSettings Settings);

    private static async Task<bool?> ConfirmModelDownloadAsync(SubtitleLlmOption option, DispatcherQueue dispatcher, CancellationToken ct, string title = "下载模型")
    {
        var tcs = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    var xamlRoot = MainWindowInstance?.Content?.XamlRoot;
                    if (xamlRoot is null)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }

                    var size = SubtitleModelDownloader.FormatSizeMb(option.ApproxMb);
                    var dialog = new ContentDialog
                    {
                        Title = title,
                        Content = $"本地没有「{option.DisplayName}」。\n\n将从 Hugging Face 下载约 {size} 到本机，并校验 SHA256。\n下载期间请保持网络畅通。",
                        PrimaryButtonText = "下载",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = xamlRoot
                    };
                    ThemeManager.ApplyToDialog(dialog);
                    using var closeReg = ct.Register(() =>
                    {
                        dispatcher.TryEnqueue(() =>
                        {
                            try { dialog.Hide(); } catch { }
                        });
                    });
                    var result = await dialog.ShowAsync();
                    tcs.TrySetResult(result == ContentDialogResult.Primary);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            tcs.TrySetResult(null);
        }

        try
        {
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static Task RestoreLibraryAsync(MediaLibraryService library, ThumbnailService thumbnails) =>
        Task.Run(async () =>
        {
            try
            {
                await library.StartWatchersAsync().ConfigureAwait(false);
                await thumbnails.CleanupOrphanFilesAsync().ConfigureAwait(false);
                library.StartBackgroundThumbnailGeneration();
            }
            catch (Exception ex)
            {
                Logger?.LogWarning(ex, "Failed to restore library watchers");
            }
        });

    private static void OnWindowClosed(object sender, WindowEventArgs args)
    {
        try
        {
            try
            {
                if (Services.TryResolveExisting<PlayerViewModel>(out var playerVm))
                    playerVm!.PrepareForShutdown();
            }
            catch (Exception ex) { Logger?.LogWarning(ex, "Player shutdown prepare failed"); }
            try
            {
                if (Services.TryResolveExisting<PlaybackManager>(out var pm))
                    pm!.Pipeline.NotifyPlaybackStopped();
            }
            catch (Exception ex) { Logger?.LogWarning(ex, "Pipeline stop failed"); }
            try { MainWindowInstance?.ClosePlayerChrome(); }
            catch (Exception ex) { Logger?.LogWarning(ex, "Overlay close failed"); }

            VideoSurfaceHost? videoHost = null;
            try
            {
                if (Services.TryResolveExisting(out videoHost))
                    videoHost!.Hide();
            }
            catch (Exception ex) { Logger?.LogWarning(ex, "Video surface hide failed"); }

            var teardown = Task.Run(Teardown);
            if (!teardown.Wait(TimeSpan.FromSeconds(4)))
                Logger?.LogWarning("Shutdown still running after 4s; continuing process exit");

            try { videoHost?.Dispose(); }
            catch (Exception ex) { Logger?.LogWarning(ex, "Video surface dispose failed"); }
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "Shutdown timed out or failed");
        }
    }

    private static void Teardown()
    {
        try { if (Services.TryResolveExisting<PlaybackManager>(out var pm)) pm!.Dispose(); }
        catch (Exception ex) { Logger?.LogWarning(ex, "Playback dispose failed"); }

        try { if (Services.TryResolveExisting<MediaLibraryService>(out var lib)) lib!.Dispose(); }
        catch (Exception ex) { Logger?.LogWarning(ex, "Library dispose failed"); }

        try { if (Services.TryResolveExisting<FlashPlaybackEngine>(out var fe)) fe!.Dispose(); }
        catch (Exception ex) { Logger?.LogWarning(ex, "Flash playback engine dispose failed"); }

        try { if (Services.TryResolveExisting<JellyfinClient>(out var jf)) jf!.Dispose(); } catch { }
        try { if (Services.TryResolveExisting<MpvMediaProbe>(out var probe)) probe!.Dispose(); } catch { }
        try { if (Services.TryResolveExisting<MpvThumbnailExtractor>(out var ext)) ext!.Dispose(); } catch { }
        try { if (Services.TryResolveExisting<SubtitleTranslationService>(out var tr)) tr!.Dispose(); } catch { }
        try { if (Services.TryResolveExisting<SubtitleAsrService>(out var asr)) asr!.Dispose(); } catch { }
        try { if (Services.TryResolveExisting<SubtitleLookahead>(out var la)) la!.Dispose(); } catch { }
    }
}
