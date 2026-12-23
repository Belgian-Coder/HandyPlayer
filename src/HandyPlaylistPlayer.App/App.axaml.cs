using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.App.Views;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Features.Device.ConnectDevice;
using HandyPlaylistPlayer.Core.Features.Device.DisconnectDevice;
using HandyPlaylistPlayer.Core.Features.Device.UpdateTransformSettings;
using HandyPlaylistPlayer.Core.Features.Library.AddLibraryRoot;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptForVideo;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryItems;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryRoots;
using HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot;
using HandyPlaylistPlayer.Core.Features.Library.RunAutoPairing;
using HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;
using HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Features.Library.ToggleWatched;
using HandyPlaylistPlayer.Core.Features.Library.FindDuplicates;
using HandyPlaylistPlayer.Core.Features.Library.SaveVideoDuration;
using HandyPlaylistPlayer.Core.Features.Library.UpdatePairingOffset;
using HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;
using HandyPlaylistPlayer.Core.Features.Library.RelocateMediaFile;
using HandyPlaylistPlayer.Core.Features.PatternMode.GeneratePattern;
using HandyPlaylistPlayer.Core.Features.Playback.EmergencyStop;
using HandyPlaylistPlayer.Core.Features.Playback.LoadMedia;
using HandyPlaylistPlayer.Core.Features.Playback.PlayPause;
using HandyPlaylistPlayer.Core.Features.Playback.Seek;
using HandyPlaylistPlayer.Core.Features.Playback.Stop;
using HandyPlaylistPlayer.Core.Features.Playlists.AddPlaylistItems;
using HandyPlaylistPlayer.Core.Features.Playlists.CreatePlaylist;
using HandyPlaylistPlayer.Core.Features.Playlists.DeletePlaylist;
using HandyPlaylistPlayer.Core.Features.Playlists.GetAllPlaylists;
using HandyPlaylistPlayer.Core.Features.Playlists.GetPlaylistItems;
using HandyPlaylistPlayer.Core.Features.Playlists.RemovePlaylistItem;
using HandyPlaylistPlayer.Core.Features.Presets.CreatePreset;
using HandyPlaylistPlayer.Core.Features.Presets.DeletePreset;
using HandyPlaylistPlayer.Core.Features.Presets.GetAllPresets;
using HandyPlaylistPlayer.Core.Features.Queue.ClearQueue;
using HandyPlaylistPlayer.Core.Features.Queue.EnqueueItems;
using HandyPlaylistPlayer.Core.Features.Queue.EnqueueNext;
using HandyPlaylistPlayer.Core.Features.Queue.NextTrack;
using HandyPlaylistPlayer.Core.Features.Queue.PreviousTrack;
using HandyPlaylistPlayer.Core.Features.Queue.RemoveFromQueue;
using HandyPlaylistPlayer.Core.Features.Queue.ReorderQueue;
using HandyPlaylistPlayer.Core.Features.Queue.ShuffleQueue;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Devices.HandyApi;
using HandyPlaylistPlayer.Media.Mpv;
using HandyPlaylistPlayer.Storage;
using HandyPlaylistPlayer.Storage.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using System.IO.Abstractions;

namespace HandyPlaylistPlayer.App;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>
    /// Per-user data directory (database, logs, thumbnails). <c>HANDYPLAYER_DATA_DIR</c> overrides the default
    /// <c>%APPDATA%/HandyPlayer</c>, so UI tests and smoke tests of a published build never touch real user data.
    /// </summary>
    public static string DataDir { get; } = ResolveDataDir();

    /// <summary>
    /// Test hook: applied after the production registrations and before the provider is built, so tests can replace
    /// services (e.g. the mpv player or the thumbnail generator) with fakes. Never set in production.
    /// </summary>
    public static Action<IServiceCollection>? ServiceOverrides { get; set; }

    private static string ResolveDataDir()
    {
        var overridden = Environment.GetEnvironmentVariable("HANDYPLAYER_DATA_DIR");
        return string.IsNullOrWhiteSpace(overridden)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HandyPlayer")
            : Path.GetFullPath(overridden);
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private static FileStream? _instanceLock;
    private static bool _logs;

    public override void OnFrameworkInitializationCompleted()
    {
        try
        {
            Start();
        }
        catch (Exception ex)
        {
            // Only in a folder that exists: making it here would keep the data of the old app name from being taken over.
            // Not beside a HandyPlayer that runs: it writes the same file.
            if (!_logs && ex is not AlreadyRunningException && Directory.Exists(DataDir))
                try { Log.Logger = CreateLogger(DataDir); } catch { /* the window says what is wrong */ }
            Log.Fatal(ex, "HandyPlayer cannot start");
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) throw;
            desktop.MainWindow = StartupProblem.CreateWindow(ex, DataDir);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void Start()
    {
        // Move the data of the old name first: the lock file creates the new folder.
        MigrateOldDataDir();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
            _instanceLock = SingleInstance.Acquire(DataDir, patience: TimeSpan.FromSeconds(8));

        var services = new ServiceCollection();
        ConfigureServices(services);
        ServiceOverrides?.Invoke(services);
        var provider = services.BuildServiceProvider();
        Services = provider;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppShutdown.OnCrash(() => provider.GetRequiredService<IPlaybackCoordinator>(), e.ExceptionObject,
                () => provider.GetRequiredService<PlayerViewModel>().IsDeviceStopMissing);

        // Run migrations synchronously on thread pool to avoid SynchronizationContext deadlock.
        // This must complete before ViewModels access the DB, and must be synchronous
        // because Avalonia requires MainWindow to be set before this method returns.
        Task.Run(() => provider.GetRequiredService<DatabaseMigrator>().MigrateAsync()).GetAwaiter().GetResult();

        // Wire thumbnail directory into QueuePanelViewModel for hover-preview tooltips
        provider.GetRequiredService<QueuePanelViewModel>().SetThumbnailDir(Path.Combine(DataDir, "thumbnails"));

        // Register shared brush instances BEFORE any controls are created.
        // This ensures all DynamicResource bindings are anchored to our mutable instances
        // so Apply() / ApplyCustomColor() / AppThemes.Apply() can mutate Color in-place for instant updates.
        Themes.AccentColors.Initialize();
        Themes.AppThemes.Initialize();
        Controls.AccessibleNames.Initialize();

        // Apply saved theme + accent synchronously so the window renders with the correct colors immediately.
        LoadAndApplyAppearance(Path.Combine(DataDir, "handy.db"));

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = Services.GetRequiredService<MainViewModel>()
            };

            StartupProblem.KeepRunningWithoutTheDatabase(Avalonia.Threading.Dispatcher.UIThread,
                error => StartupProblem.ShowDatabaseError(desktop.MainWindow, error, DataDir));

            var player = provider.GetRequiredService<PlayerViewModel>();
            _computerSleep = new ComputerSleep(provider.GetRequiredService<IPlaybackCoordinator>(), () => player.IsDeviceMoving || player.IsOpeningVideoOrScript
                || provider.GetRequiredService<SettingsViewModel>().IsCalibrationRunning); // every pause ends it

            desktop.MainWindow.Closing += (_, _) => ShutDown(provider);
        }
    }

    private static ComputerSleep? _computerSleep;

    private static void ShutDown(ServiceProvider provider)
    {
        _computerSleep?.Dispose();
        var coordinator = provider.GetRequiredService<IPlaybackCoordinator>();
        var player = provider.GetRequiredService<PlayerViewModel>();
        var wasPlaying = player.IsVideoPlaying;
        AppShutdown.Run(coordinator,
            () =>
            {
                // A scan can hold the database while the saves wait.
                provider.GetRequiredService<MainViewModel>().CancelStartupScan();
                provider.GetRequiredService<LibraryViewModel>().CancelScan();
                provider.GetRequiredService<SettingsViewModel>().CancelScan();
                _ = Task.Run(provider.GetRequiredService<LibraryWatcher>().Dispose); // can wait for a network folder that is gone
                provider.GetRequiredService<SettingsViewModel>().EndCalibration(moveToBottom: false);
            },
            [player.SaveProgressAsync, player.OverrideControls.SaveSettingsAsync, player.SaveVolumeAsync, () => SaveQueueAsync(provider, wasPlaying, provider.GetRequiredService<MainViewModel>().QueueRestoreDone),
                // Choices made just before closing can still wait for a scan.
                () => provider.GetRequiredService<DatabaseConfig>().Writes.Pending],
            () => provider.DisposeAsync().AsTask(),
            () => player.IsDeviceStopMissing);
        Log.CloseAndFlush();
        _instanceLock?.Dispose();
    }

    internal static Task SaveQueueAsync(IServiceProvider provider, bool wasPlaying, bool restoreDone)
    {
        var queue = provider.GetRequiredService<IQueueService>();
        if (queue.Items.Count == 0 && !restoreDone) return Task.CompletedTask;
        var json = MainViewModel.QueueStateJson(queue, wasPlaying);
        var dispatcher = provider.GetRequiredService<Core.Dispatching.IDispatcher>();
        return Task.Run(() => dispatcher.SendAsync(new SaveSettingCommand(SettingKeys.QueueState, json)));
    }

    /// <summary>Takes over the data folder of the old app name (default location only).</summary>
    private static void MigrateOldDataDir()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var oldDir = Path.Combine(appData, "HandyPlaylistPlayer");
        if (DataDir == Path.Combine(appData, "HandyPlayer") && !Directory.Exists(DataDir) && Directory.Exists(oldDir))
            Directory.Move(oldDir, DataDir);
    }

    private static Serilog.Core.Logger CreateLogger(string dataDir) => new LoggerConfiguration()
        .MinimumLevel.Debug()
        .WriteTo.File(
            Path.Combine(dataDir, "logs", "app-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 7)
        .CreateLogger();

    private static void ConfigureServices(IServiceCollection services)
    {
        var dataDir = DataDir;

        Directory.CreateDirectory(dataDir);

        // Logging
        var logger = CreateLogger(dataDir);
        Log.Logger = logger; // for starting and closing, where no service is available
        _logs = true;

        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(logger);
        });

        // Storage
        var dbPath = Path.Combine(dataDir, "handy.db");

        services.AddSingleton(new DatabaseConfig(dbPath));
        services.AddSingleton(LoadMpvSettings(dbPath));
        services.AddSingleton<DatabaseMigrator>();
        services.AddSingleton<AppSettingsRepository>();
        services.AddSingleton<IAppSettingsRepository>(sp => sp.GetRequiredService<AppSettingsRepository>());
        services.AddSingleton<ScriptCacheRepository>();
        services.AddSingleton<IScriptCacheService>(sp => sp.GetRequiredService<ScriptCacheRepository>());
        services.AddSingleton<LibraryRootRepository>();
        services.AddSingleton<ILibraryRootRepository>(sp => sp.GetRequiredService<LibraryRootRepository>());
        services.AddSingleton<MediaFileRepository>();
        services.AddSingleton<IMediaFileRepository>(sp => sp.GetRequiredService<MediaFileRepository>());
        services.AddSingleton<PairingRepository>();
        services.AddSingleton<IPairingRepository>(sp => sp.GetRequiredService<PairingRepository>());
        services.AddSingleton<PlaylistRepository>();
        services.AddSingleton<IPlaylistRepository>(sp => sp.GetRequiredService<PlaylistRepository>());
        services.AddSingleton<PresetRepository>();
        services.AddSingleton<IPresetRepository>(sp => sp.GetRequiredService<PresetRepository>());
        services.AddSingleton<PlaybackHistoryRepository>();
        services.AddSingleton<IPlaybackHistoryRepository>(sp => sp.GetRequiredService<PlaybackHistoryRepository>());

        // FileSystem
        services.AddSingleton<IFileSystem>(new FileSystem());

        // Core services
        services.AddSingleton<IFunscriptParser, FunscriptParser>();
        services.AddSingleton<IFilenameNormalizer, FilenameNormalizer>();
        services.AddSingleton<IAutoPairingEngine, AutoPairingEngine>();
        services.AddSingleton<ILibraryIndexer, LibraryIndexer>();
        services.AddSingleton<IQueueService, QueueService>();
        services.AddSingleton<IPlaybackCoordinator, PlaybackCoordinator>();
        services.AddSingleton<IEmergencyStopService, EmergencyStopService>();
        services.AddSingleton<LibraryScanLock>();
        services.AddSingleton<LibraryWatcher>();

        // Media player
        services.AddSingleton<MpvMediaPlayerAdapter>();
        services.AddSingleton<IVideoPlayer>(sp => sp.GetRequiredService<MpvMediaPlayerAdapter>());
        var thumbnailDir = Path.Combine(dataDir, "thumbnails");
        var (thumbW, thumbH) = LoadThumbnailDimensions(dbPath);
        services.AddSingleton<IThumbnailService>(sp =>
            new MpvThumbnailGenerator(thumbnailDir, sp.GetRequiredService<ILogger<MpvThumbnailGenerator>>(), thumbW, thumbH));

        // Device backends
        services.AddSingleton<HandyApiClient>();
        services.AddSingleton<HandyHostingClient>();
        services.AddSingleton<IScriptHostingService>(sp => sp.GetRequiredService<HandyHostingClient>());
        services.AddSingleton<ServerTimeSyncService>();

        // Dispatcher
        services.AddDispatcher();

        // Command handlers — Playlists
        services.AddCommandHandler<CreatePlaylistCommand, int, CreatePlaylistHandler>();
        services.AddCommandHandler<DeletePlaylistCommand, Unit, DeletePlaylistHandler>();
        services.AddCommandHandler<AddPlaylistItemsCommand, int, AddPlaylistItemsHandler>();
        services.AddCommandHandler<RemovePlaylistItemCommand, Unit, RemovePlaylistItemHandler>();

        // Query handlers — Playlists
        services.AddQueryHandler<GetAllPlaylistsQuery, List<Playlist>, GetAllPlaylistsHandler>();
        services.AddQueryHandler<GetPlaylistItemsQuery, List<MediaItem>, GetPlaylistItemsHandler>();

        // Command handlers — Presets
        services.AddCommandHandler<CreatePresetCommand, int, CreatePresetHandler>();
        services.AddCommandHandler<DeletePresetCommand, Unit, DeletePresetHandler>();

        // Query handlers — Presets
        services.AddQueryHandler<GetAllPresetsQuery, List<Preset>, GetAllPresetsHandler>();

        // Command handlers — Settings
        services.AddCommandHandler<SaveSettingCommand, Unit, SaveSettingHandler>();
        // Query handlers — Settings
        services.AddQueryHandler<GetSettingQuery, string?, GetSettingHandler>();

        // Command handlers — Library
        services.AddCommandHandler<ScanLibraryCommand, Unit, ScanLibraryHandler>();
        services.AddCommandHandler<ScanLibraryRootCommand, Unit, ScanLibraryRootHandler>();
        services.AddCommandHandler<AddLibraryRootCommand, int, AddLibraryRootHandler>();
        services.AddCommandHandler<RemoveLibraryRootCommand, Unit, RemoveLibraryRootHandler>();
        services.AddCommandHandler<RunAutoPairingCommand, Unit, RunAutoPairingHandler>();
        services.AddCommandHandler<DeleteMediaFilesCommand, IReadOnlySet<int>, DeleteMediaFilesHandler>();
        services.AddCommandHandler<RemoveMediaFromLibraryCommand, Unit, RemoveMediaFromLibraryHandler>();
        services.AddCommandHandler<ToggleWatchedCommand, Unit, ToggleWatchedHandler>();
        services.AddCommandHandler<SaveVideoDurationCommand, Unit, SaveVideoDurationHandler>();
        services.AddCommandHandler<UpdatePairingOffsetCommand, Unit, UpdatePairingOffsetHandler>();
        services.AddCommandHandler<RelocateMediaFileCommand, Unit, RelocateMediaFileHandler>();

        // Query handlers — Library
        services.AddQueryHandler<GetLibraryItemsQuery, List<MediaItem>, GetLibraryItemsHandler>();
        services.AddQueryHandler<GetLibraryRootsQuery, List<LibraryRoot>, GetLibraryRootsHandler>();
        services.AddQueryHandler<FindScriptForVideoQuery, MediaItem?, FindScriptForVideoHandler>();
        services.AddQueryHandler<FindScriptsForVideosQuery, IReadOnlyDictionary<int, MediaItem>, FindScriptsForVideosHandler>();
        services.AddQueryHandler<FindDuplicatesQuery, List<DuplicateGroup>, FindDuplicatesHandler>();
        services.AddQueryHandler<GetMissingFilesQuery, List<MediaItem>, GetMissingFilesHandler>();

        // Command handlers — Playback
        services.AddCommandHandler<LoadMediaCommand, Unit, LoadMediaHandler>();
        services.AddCommandHandler<PlayPauseCommand, Unit, PlayPauseHandler>();
        services.AddCommandHandler<StopPlaybackCommand, Unit, StopPlaybackHandler>();
        services.AddCommandHandler<SeekCommand, Unit, SeekHandler>();
        services.AddCommandHandler<EmergencyStopCommand, Unit, EmergencyStopHandler>();

        // Command handlers — Queue
        services.AddCommandHandler<EnqueueItemsCommand, Unit, EnqueueItemsHandler>();
        services.AddCommandHandler<EnqueueNextCommand, Unit, EnqueueNextHandler>();
        services.AddCommandHandler<RemoveFromQueueCommand, Unit, RemoveFromQueueHandler>();
        services.AddCommandHandler<ReorderQueueCommand, Unit, ReorderQueueHandler>();
        services.AddCommandHandler<ClearQueueCommand, Unit, ClearQueueHandler>();
        services.AddCommandHandler<NextTrackCommand, QueueItem?, NextTrackHandler>();
        services.AddCommandHandler<PreviousTrackCommand, QueueItem?, PreviousTrackHandler>();
        services.AddCommandHandler<ShuffleQueueCommand, Unit, ShuffleQueueHandler>();

        // Command handlers — Device
        services.AddCommandHandler<ConnectDeviceCommand, Unit, ConnectDeviceHandler>();
        services.AddCommandHandler<DisconnectDeviceCommand, Unit, DisconnectDeviceHandler>();
        services.AddCommandHandler<UpdateTransformSettingsCommand, Unit, UpdateTransformSettingsHandler>();

        // Command handlers — PatternMode
        services.AddCommandHandler<GeneratePatternCommand, FunscriptDocument, GeneratePatternHandler>();

        // Validators
        services.AddValidator<CreatePlaylistCommand, CreatePlaylistValidator>();
        services.AddValidator<CreatePresetCommand, CreatePresetValidator>();
        services.AddValidator<AddLibraryRootCommand, AddLibraryRootValidator>();
        services.AddValidator<LoadMediaCommand, LoadMediaValidator>();
        services.AddValidator<SeekCommand, SeekValidator>();
        services.AddValidator<UpdateTransformSettingsCommand, UpdateTransformSettingsValidator>();
        services.AddValidator<GeneratePatternCommand, GeneratePatternValidator>();

        // ViewModels (Singleton — each VM subscribes to singleton service events in its constructor)
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<PlayerViewModel>();
        services.AddSingleton<LibraryViewModel>();
        services.AddSingleton<LibrarySettingsViewModel>();
        services.AddSingleton<PlaylistListViewModel>();
        services.AddSingleton<PlaylistDetailViewModel>();
        services.AddSingleton<PatternModeViewModel>();
        services.AddSingleton<OverrideControlsViewModel>();
        services.AddSingleton<QueuePanelViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<StatsViewModel>();
    }

    internal static MpvSettings LoadMpvSettings(string dbPath)
    {
        if (!File.Exists(dbPath))
            return new MpvSettings();

        try
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Default Timeout=2");
            conn.Open();

            string hwDecode     = "auto";
            string gpuApi       = "auto";
            bool   deband       = false;
            int    cacheMb      = 150;
            string scale        = "spline36";
            bool   loudnorm     = false;
            bool   iccProfile   = false;
            string toneMapping  = "auto";
            int    volumeMax    = 100;
            string voBackend    = "gpu";
            var    shaderPreset = HandyPlaylistPlayer.Core.Models.GlslShaderPreset.None;
            bool   videoSync    = false;
            bool   dither       = true;
            bool   subAuto      = true;
            bool   pitchCorrection = true;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM app_settings WHERE key LIKE 'mpv_%'";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key   = reader.GetString(0);
                var value = reader.GetString(1);
                switch (key)
                {
                    case SettingKeys.MpvHwDecode:       hwDecode = value; break;
                    case SettingKeys.MpvGpuApi:         gpuApi = value; break;
                    case SettingKeys.MpvDeband:         deband = value == "true"; break;
                    case SettingKeys.MpvDemuxerCacheMb:
                        if (int.TryParse(value, out var mb)) cacheMb = mb; break;
                    case SettingKeys.MpvScale:          scale = value; break;
                    case SettingKeys.MpvLoudnorm:       loudnorm = value == "true"; break;
                    case SettingKeys.MpvIccProfile:     iccProfile = value == "true"; break;
                    case SettingKeys.MpvToneMapping:    toneMapping = value; break;
                    case SettingKeys.MpvVolumeMax:
                        if (int.TryParse(value, out var vmax) && vmax >= 100) volumeMax = vmax; break;
                    case SettingKeys.MpvVoBackend:      voBackend = value; break;
                    case SettingKeys.MpvGlslShaderPreset:
                        if (Enum.TryParse<HandyPlaylistPlayer.Core.Models.GlslShaderPreset>(value, true, out var sp))
                            shaderPreset = sp;
                        break;
                    case SettingKeys.MpvVideoSync:       videoSync = value == "true"; break;
                    case SettingKeys.MpvDither:          dither = value != "false"; break;
                    case SettingKeys.MpvSubAuto:         subAuto = value != "false"; break;
                    case SettingKeys.MpvPitchCorrection: pitchCorrection = value != "false"; break;
                }
            }

            // mpv has no MetalFX: a saved choice for it means no upscaling
            if (shaderPreset == HandyPlaylistPlayer.Core.Models.GlslShaderPreset.MetalFxSpatial)
                shaderPreset = HandyPlaylistPlayer.Core.Models.GlslShaderPreset.None;

            return new MpvSettings(hwDecode, gpuApi, deband, cacheMb,
                scale, loudnorm, iccProfile, toneMapping, volumeMax, voBackend, shaderPreset,
                videoSync, dither, subAuto, pitchCorrection);
        }
        catch
        {
            return new MpvSettings();
        }
    }

    private static (int width, int height) LoadThumbnailDimensions(string dbPath)
    {
        int w = 320, h = 180;
        if (!File.Exists(dbPath)) return (w, h);
        try
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Default Timeout=2");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM app_settings WHERE key IN ('thumbnail_width','thumbnail_height')";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                if (int.TryParse(reader.GetString(1), out var val) && val > 0)
                {
                    if (key == "thumbnail_width") w = val;
                    else if (key == "thumbnail_height") h = val;
                }
            }
        }
        catch { /* use defaults */ }
        return (w, h);
    }

    private static void LoadAndApplyAppearance(string dbPath)
    {
        if (!File.Exists(dbPath)) return;
        try
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Default Timeout=2");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT key, value FROM app_settings WHERE key IN ('{SettingKeys.AppTheme}', '{SettingKeys.AccentColor}', "
                + $"'{SettingKeys.CustomBgColor}', '{SettingKeys.CustomTextColor}', '{SettingKeys.CustomHighlightTextColor}', '{SettingKeys.CustomButtonColor}')";
            using var reader = cmd.ExecuteReader();

            string? themeName = null, accentName = null;
            var own = new Dictionary<string, Avalonia.Media.Color>();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                var val = reader.GetString(1);
                if (key == SettingKeys.AppTheme)   themeName  = val;
                if (key == SettingKeys.AccentColor) accentName = val;
                if (key.StartsWith("custom_", StringComparison.Ordinal) && Avalonia.Media.Color.TryParse(val, out var color)) own[key] = color;
            }

            // Apply theme first (also sets default accent); then override with saved accent if any
            var theme = Themes.AppThemes.GetByName(themeName);
            Themes.AppThemes.Apply(theme);

            if (accentName?.StartsWith('#') == true
                && Avalonia.Media.Color.TryParse(accentName, out var customColor))
            {
                Themes.AccentColors.ApplyCustomColor(customColor);
            }
            else if (accentName != null)
            {
                Themes.AccentColors.Apply(Themes.AccentColors.GetByName(accentName));
            }

            Avalonia.Media.Color? Own(string key) => own.TryGetValue(key, out var color) ? color : null;
            Themes.AppThemes.ApplyCustomColors(Own(SettingKeys.CustomBgColor), Own(SettingKeys.CustomTextColor),
                Own(SettingKeys.CustomHighlightTextColor), Own(SettingKeys.CustomButtonColor));
        }
        catch { /* non-fatal — defaults will be used */ }
    }
}
