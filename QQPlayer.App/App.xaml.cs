using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using QQPlayer.App.Views;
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
        mpv.SetOption("msg-level", "all=v");
        var player = new MpvPlayer(mpv, Logger);
        player.ApplyBaseOptions();
        player.Initialize();
        var pipeline = new EnhancementPipeline(player, Logger);
        var playbackManager = new PlaybackManager(player, pipeline, history, Logger);

        // ---- Core ----
        var probe = new MpvMediaProbe(Logger);
        var extractor = new MpvThumbnailExtractor(Logger);
        var library = new MediaLibraryService(dbFactory, thumbnails, probe, extractor, Logger);
        // Re-add persisted library folders so watchers come back up after restart.
        _ = RestoreLibraryFoldersAsync(library);

        // ---- Services ----
        Services = new ServiceLocator();
        Services.Register(() => loggerFactory);
        Services.Register(() => settingsStore);
        Services.Register(() => history);
        Services.Register(() => thumbnails);
        Services.Register(() => library);
        Services.Register(() => playbackManager);
        var dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Services.Register(() => new LibraryViewModel(library, dispatcherQueue));
        Services.Register(() => new PlayerViewModel(playbackManager, dispatcherQueue, settingsStore));
        Services.Register(() => new SettingsViewModel(library, playbackManager, settingsStore, dispatcherQueue));
        Services.Register(() => new VideoSurfaceHost());

        // ---- Window ----
        _window = new MainWindow();
        MainWindowInstance = (MainWindow)_window;
        Services.Resolve<VideoSurfaceHost>().Create(MainWindowInstance.Hwnd);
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

    private static async Task RestoreLibraryFoldersAsync(MediaLibraryService library)
    {
        try
        {
            await library.RescanLibraryAsync();
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "Initial library scan failed");
        }
    }
}
