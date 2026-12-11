using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Wavy.Core.Abstractions;
using Wavy.Core.Services;
using Wavy.Services;
using Wavy.ViewModels;

namespace Wavy;

public partial class App : Application
{

    public static IServiceProvider Services { get; private set; } = null!;

    public static Window? MainWindow { get; private set; }

    public App()
    {
        InitializeComponent();

        UnhandledException += (_, e) =>
        {
            LogCrash("UI", e.Exception);
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogCrash("Domain", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("Task", e.Exception);
            e.SetObserved();
        };
    }

    private static void LogCrash(string origin, Exception? error)
    {
        if (error is null)
            return;

        try
        {
            var path = Path.Combine(AppPaths.DataRoot, "crash.log");
            Directory.CreateDirectory(AppPaths.DataRoot);
            File.AppendAllText(path,
                $"[{DateTime.Now:u}] {origin}: {error}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Services = ConfigureServices();

        _ = Task.Run(() => Services.GetRequiredService<IYtDlpService>().PrewarmAsync());
        _ = Task.Run(PrewarmDecoder);

        var settings = Services.GetRequiredService<SettingsService>();
        if (settings.KeepOfflineDays > 0)
        {
            var maxAge = TimeSpan.FromDays(settings.KeepOfflineDays);
            _ = Task.Run(() => Services.GetRequiredService<CacheService>().EvictStale(maxAge));
        }

        MainWindow = new MainWindow();
        MainWindow.Activate();
        _ = Services.GetRequiredService<AppUpdateService>().CheckAtStartupAsync();

        Services.GetRequiredService<DiscordPresenceService>();
    }

    // Loads the AAC decoder once at start-up so the first song played does not pay for it.
    private static void PrewarmDecoder()
    {
        try
        {
            var sample = Directory.EnumerateFiles(AppPaths.AudioCache, "*.m4a").FirstOrDefault();
            if (sample is null)
                return;
            using var reader = new NAudio.Wave.MediaFoundationReader(sample,
                new NAudio.Wave.MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true });
            reader.Read(new byte[reader.WaveFormat.AverageBytesPerSecond / 10], 0, reader.WaveFormat.AverageBytesPerSecond / 10);
        }
        catch
        {
        }
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        services.AddSingleton(DispatcherQueue.GetForCurrentThread());

        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<IToolLocator>(
            new ToolProvisioner(AppPaths.BundledYtDlp, AppPaths.DownloadedYtDlp));
        services.AddSingleton<IYtDlpService>(sp =>
            new YtDlpService(sp.GetRequiredService<IProcessRunner>(),
                sp.GetRequiredService<IToolLocator>(), AppPaths.Ffmpeg)
                { QualityProvider = () => sp.GetRequiredService<SettingsService>().AudioQuality });
        services.AddSingleton(sp =>
            new CacheService(sp.GetRequiredService<IYtDlpService>(), AppPaths.AudioCache));

        services.AddSingleton(sp =>
            new SpotifyImportService(sp.GetRequiredService<IYtDlpService>()));

        services.AddSingleton(new PlaylistService(AppPaths.DataRoot));

        services.AddSingleton(new FavoritesService(AppPaths.DataRoot));
        services.AddSingleton(new SettingsService(AppPaths.DataRoot));
        services.AddSingleton<GitHubUpdateClient>();
        services.AddSingleton<AppUpdateService>();
        services.AddSingleton<LoudnessNormalizationService>();

        services.AddSingleton(new ListeningHistoryService(Path.Combine(AppPaths.DataRoot, "listening-history.json")));
        services.AddSingleton<PlaybackService>();
        services.AddSingleton(new RadioFeedbackService(Path.Combine(AppPaths.DataRoot, "radio-feedback.json")));
        services.AddSingleton<PlayerViewModel>();
        services.AddSingleton<LyricsViewModel>();

        services.AddSingleton<DiscordPresenceService>();

        services.AddSingleton<SearchViewModel>();
        services.AddSingleton<HomeViewModel>();
        services.AddTransient<LibraryViewModel>();

        services.AddTransient<ArtistViewModel>();
        services.AddTransient<AlbumViewModel>();
        services.AddTransient<AlbumsViewModel>();
        services.AddTransient<OnlinePlaylistViewModel>();
        services.AddTransient<PlaylistsViewModel>();
        services.AddTransient<SettingsViewModel>();

        return services.BuildServiceProvider();
    }
}
