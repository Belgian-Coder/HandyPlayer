using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;
using Microsoft.Extensions.Logging;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;

namespace HandyPlaylistPlayer.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    [ObservableProperty]
    private string _title = "HandyPlayer";

    [ObservableProperty]
    private int _selectedNavIndex;

    /// <summary>
    /// The overlay page shown on top of the player (null when on Player tab).
    /// </summary>
    [ObservableProperty]
    private ObservableObject? _overlayPage;

    /// <summary>
    /// Whether the overlay is visible (false when on Player tab).
    /// </summary>
    [ObservableProperty]
    private bool _isOverlayVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSidebar))]
    private bool _isFullscreen;

    [ObservableProperty]
    private bool _showShortcutHelp;

    [ObservableProperty]
    private bool _showFullscreenHint;

    public bool ShowSidebar => !IsFullscreen;

    private bool _hasShownFullscreenHint;

    private int _preFullscreenNavIndex;
    private readonly PlayerViewModel _playerViewModel;
    private readonly LibraryViewModel _libraryViewModel;
    private readonly PlaylistListViewModel _playlistListViewModel;

    /// <summary>A video was chosen on another page, and the player does not have it yet.</summary>
    public bool IsStartingAVideo => _playlistListViewModel.IsStarting || _libraryViewModel.PlayItemCommand.IsRunning
        || _statsViewModel?.PlayAgainCommand.IsRunning == true
        || _patternModeViewModel.PlayPatternCommand.IsRunning; // its script is uploaded first, and then it moves
    private readonly PatternModeViewModel _patternModeViewModel;
    private readonly SettingsViewModel _settingsViewModel;
    private readonly StatsViewModel _statsViewModel;
    private readonly IDispatcher _dispatcher;
    private readonly IMediaFileRepository _mediaFileRepo;
    private readonly IQueueService _queue;
    private readonly LibraryWatcher _libraryWatcher;
    private readonly IPlaybackCoordinator _coordinator;
    private readonly ILogger<MainViewModel> _logger;

    public PlayerViewModel Player => _playerViewModel;

    /// <summary>
    /// What was dropped on the window, as with the buttons: folders go to the library, else the first video opens (with a script that was
    /// dropped with it), else the first script is used for the open video.
    /// </summary>
    internal async Task OpenDroppedAsync(IReadOnlyList<(string Path, bool IsFolder)> items)
    {
        var folders = items.Where(i => i.IsFolder).Select(i => i.Path).ToList();
        if (folders.Count > 0)
        {
            if (IsFullscreen) LeaveFullscreen?.Invoke(); // full screen shows the player only
            SelectedNavIndex = 1;
            foreach (var folder in folders) await _libraryViewModel.AddFolderAsync(folder);
            return;
        }
        var videos = items.Where(i => IsVideo(i.Path)).Select(i => i.Path).ToList();
        var video = videos.FirstOrDefault();
        var script = DroppedScript(videos, items.Where(i => IsScript(i.Path)).Select(i => i.Path).ToList(),
            _playerViewModel.CurrentVideoPath);
        if (video == null && script == null) return;
        SelectedNavIndex = 0; // before the video opens: it plays only where it is seen
        if (video != null) await _playerViewModel.OpenDroppedVideoAsync(video, script);
        else await _playerViewModel.UseDroppedScriptAsync(script!);
    }

    /// <summary>
    /// The dropped script for the first dropped video, else for the open one: the one with its name, or the only one.
    /// Never a guess among several: the video then keeps its own.
    /// </summary>
    internal static string? DroppedScript(IReadOnlyList<string> videos, IReadOnlyList<string> scripts, string openVideo)
    {
        var video = videos.Count > 0 ? videos[0] : openVideo;
        var names = new[] { Path.GetFileNameWithoutExtension(video) + ".funscript", Path.GetFileName(video) + ".funscript" };
        return scripts.FirstOrDefault(s => names.Contains(Path.GetFileName(s), StringComparer.OrdinalIgnoreCase))
            ?? (videos.Count <= 1 && scripts.Count == 1 ? scripts[0] : null);
    }

    internal static bool CanDrop(string path, bool isFolder) => isFolder || IsVideo(path) || IsScript(path);

    private static bool IsVideo(string path) =>
        Core.Services.LibraryIndexer.VideoTypes.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static bool IsScript(string path) => path.EndsWith(".funscript", StringComparison.OrdinalIgnoreCase);

    public MainViewModel(
        PlayerViewModel playerViewModel,
        LibraryViewModel libraryViewModel,
        PlaylistListViewModel playlistListViewModel,
        PatternModeViewModel patternModeViewModel,
        SettingsViewModel settingsViewModel,
        StatsViewModel statsViewModel,
        IDispatcher dispatcher,
        IMediaFileRepository mediaFileRepo,
        IQueueService queue,
        LibraryWatcher libraryWatcher,
        IPlaybackCoordinator coordinator,
        ILogger<MainViewModel> logger)
    {
        _playerViewModel = playerViewModel;
        _libraryViewModel = libraryViewModel;
        _playlistListViewModel = playlistListViewModel;
        _patternModeViewModel = patternModeViewModel;
        _settingsViewModel = settingsViewModel;
        _statsViewModel = statsViewModel;
        _dispatcher = dispatcher;
        _mediaFileRepo = mediaFileRepo;
        _queue = queue;
        _libraryWatcher = libraryWatcher;
        _coordinator = coordinator;
        _logger = logger;

        _playlistListViewModel.OnPlaybackStarted = () => SelectedNavIndex = 0;
        _playerViewModel.QueuePanel.OnLibraryWanted = () =>
        {
            if (IsFullscreen) LeaveFullscreen?.Invoke(); // it has no other pages
            SelectedNavIndex = 1;
        };
        _libraryViewModel.OnPlaybackStarted = () => SelectedNavIndex = 0;
        if (statsViewModel != null) // null in some tests
        {
            statsViewModel.PlayRequested = video => _libraryViewModel.PlayVideoAsync(video);
            statsViewModel.StopCount = () => _libraryViewModel.StopCount;
        }
        _libraryViewModel.OnPlaylistEnds = () => _playerViewModel.OverrideControls.ApplyPlaylistPreset(null);
        _playerViewModel.OnConnectionKeyMissing = () =>
        {
            _settingsViewModel.ShowConnectionTab();
            SelectedNavIndex = 4;
        };
        _libraryViewModel.OnScanCompleted = async () =>
        {
            await _playerViewModel.FollowQueueAfterScanAsync();
            await _playlistListViewModel.ReloadAsync();
        };
        _libraryViewModel.RemoveGoneFromQueue = _playerViewModel.RemoveGoneFromQueueAsync;

        // Auto-refresh library when file watcher detects changes
        _libraryWatcher.LibraryChanged += async (_, _) =>
        {
            try
            {
                // Raised on another thread; the queue and the player belong to the window.
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(_playerViewModel.FollowQueueAfterScanAsync);
                await _libraryViewModel.RefreshAsync(checkFiles: true);
                await _playlistListViewModel.ReloadAsync();
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Library watcher refresh failed"); }
        };

        _queue.CurrentItemChanged += (_, _) => _ = SaveQueueSoonAsync();
        _queue.Items.CollectionChanged += (_, _) => _ = SaveQueueSoonAsync();

        // Fire-and-forget background library scan on startup
        _ = ScanLibraryOnStartupAsync();
        _ = RestoreQueueOnStartupAsync();
    }

    private readonly CancellationTokenSource _startupScan = new();

    public void CancelStartupScan() => _startupScan.Cancel();

    private async Task ScanLibraryOnStartupAsync()
    {
        var ct = _startupScan.Token;
        try
        {
            // Wait for UI to fully render and become responsive before scanning
            await Task.Delay(3000, ct);
            // The folders are watched before the scan looks: a change during it is then not missed.
            await _libraryWatcher.StartSoonAsync();
            _logger.LogInformation("Starting background library scan on startup");
            await Task.Run(() => _dispatcher.SendAsync(new ScanLibraryCommand(), ct), ct);
            _logger.LogInformation("Background library scan completed");

            await _playerViewModel.FollowQueueAfterScanAsync();
            // Refresh library and playlist views with updated data
            await _libraryViewModel.RefreshAsync(checkFiles: true);
            await _playlistListViewModel.ReloadAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { } // the app closes; the next start scans again
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background library scan failed — not critical");
        }
    }

    /// <summary>Videos marked missing whose file is there again, the same by size and time.</summary>
    private async Task<List<MediaItem>> ReturnedAsync(List<int> ids)
    {
        var returned = new List<MediaItem>();
        foreach (var id in ids)
        {
            if (await _mediaFileRepo.GetByIdAsync(id) is { MissingSince: not null } row && LibraryIndexer.IsStillThere(row))
                returned.Add(row);
        }
        return returned;
    }

    /// <summary>False until then: closing must not clear a saved queue that was not brought back yet.</summary>
    internal bool QueueRestoreDone { get; private set; }

    internal async Task RestoreQueueOnStartupAsync(int delayMs = 1000)
    {
        var failed = false;
        var stops = _coordinator.StopCount; // before any wait: a stop from now on must hold the video back
        try
        {
            await Task.Delay(delayMs); // Let UI settle and settings load
            await _playerViewModel.OverrideControls.SettingsRestored; // the range and speed limit go first

            var restoreEnabled = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.RestoreQueueOnStartup));
            if (restoreEnabled != "true") return;

            var json = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.QueueState));
            if (string.IsNullOrEmpty(json)) return;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var videoIds = root.GetProperty("VideoIds").EnumerateArray().Select(e => e.GetInt32()).ToList();
            var currentIndex = root.GetProperty("CurrentIndex").GetInt32();

            if (videoIds.Count == 0) return;

            var mediaItems = await Task.Run(() => _mediaFileRepo.GetByIdsAsync(videoIds));
            var mediaMap = mediaItems.ToDictionary(m => m.Id);
            // A file that returned while the app was closed is still marked missing: the scan has not run yet.
            var returned = await Task.Run(() => ReturnedAsync(videoIds.Where(id => !mediaMap.ContainsKey(id)).ToList()));
            foreach (var video in returned) mediaMap[video.Id] = video;

            IReadOnlyDictionary<int, MediaItem> scripts = new Dictionary<int, MediaItem>();
            try { scripts = await Task.Run(() => _dispatcher.QueryAsync(new FindScriptsForVideosQuery(videoIds))); }
            catch (Exception ex) { _logger.LogWarning(ex, "Script lookup failed; the queue comes back without scripts"); }
            var queueItems = new List<QueueItem>();
            foreach (var id in videoIds)
            {
                if (!mediaMap.TryGetValue(id, out var video)) continue;
                queueItems.Add(new QueueItem { Video = video, Script = scripts.GetValueOrDefault(id) });
            }

            // The user can be faster than this: never disturb a video or queue that is already open.
            if (queueItems.Count > 0 && _queue.Items.Count == 0 && string.IsNullOrEmpty(_playerViewModel.CurrentVideoPath)
                && !_playerViewModel.IsOpeningVideoOrScript)
            {
                _queue.Enqueue(queueItems);
                _logger.LogInformation("Restored queue with {Count} items", queueItems.Count);

                // Open the item that was active when the app was last closed, and play it only when it was playing.
                // PlayerViewModel listens to CurrentItemChanged and loads it.
                // Not over a pattern that was started meanwhile: the queue is there, and nothing is opened.
                if (currentIndex >= 0 && !_coordinator.IsPatternMode
                    && _patternModeViewModel?.PlayPatternCommand.IsRunning != true)
                {
                    _playerViewModel.LoadNextItemPaused = root.TryGetProperty("WasPlaying", out var playing) && !playing.GetBoolean()
                        || _coordinator.StopCount != stops // stopped meanwhile
                        || _playerViewModel.OverrideControls.RestoreFailed // no range or speed limit: check first
                        // The video of then is gone: another one must not start by itself.
                        || currentIndex >= videoIds.Count || !mediaMap.ContainsKey(videoIds[currentIndex])
                        || returned.Any(v => v.Id == videoIds[currentIndex]);
                    // Videos that are gone must not move the position: count those before it that are still there.
                    var index = videoIds.Take(currentIndex).Count(mediaMap.ContainsKey);
                    // Shuffle can be on already, and then the videos came in another order.
                    _playerViewModel.KeepNextItemIfAway = true;
                    _playerViewModel.LoadNextItemOnlyIfSeen = true;
                    _queue.JumpTo(_queue.Items.IndexOf(queueItems[Math.Min(index, queueItems.Count - 1)]));
                }
            }
        }
        catch (Exception ex)
        {
            failed = true;
            _logger.LogWarning(ex, "Failed to restore queue — not critical");
        }
        finally { QueueRestoreDone = !failed; }
        // Until now it says that the video played: after a crash it would play by itself.
        if (_queue.Items.Count > 0) await SaveQueueSoonAsync();
    }

    internal static TimeSpan QueueSaveDelay { get; set; } = TimeSpan.FromSeconds(2);
    private bool _queueSaveWaits;

    internal static string QueueStateJson(IQueueService queue, bool wasPlaying) => queue.Items.Count == 0
        ? "" // else an older queue comes back
        : JsonSerializer.Serialize(new { VideoIds = queue.Items.Select(i => i.Video.Id).ToArray(), queue.CurrentIndex, WasPlaying = wasPlaying });

    /// <summary>After a crash or a power cut the queue is there again, paused.</summary>
    private async Task SaveQueueSoonAsync()
    {
        if (!QueueRestoreDone || _queueSaveWaits) return;
        _queueSaveWaits = true;
        try
        {
            await Task.Delay(QueueSaveDelay, _startupScan.Token);
            _queueSaveWaits = false;
            var json = QueueStateJson(_queue, wasPlaying: false);
            await Task.Run(() => _dispatcher.SendAsync(new SaveSettingCommand(SettingKeys.QueueState, json)));
        }
        catch (OperationCanceledException) { } // closing saves it
        catch (Exception ex) { _logger.LogWarning(ex, "The queue could not be saved"); }
        finally { _queueSaveWaits = false; }
    }

    partial void OnSelectedNavIndexChanged(int value)
    {
        // Prevent navigating away from player in fullscreen
        if (IsFullscreen && value != 0)
        {
            SelectedNavIndex = 0;
            return;
        }

        if (value != 4) _settingsViewModel.LeaveTab();

        if (value == 0)
        {
            // Player tab — hide overlay, player is always visible underneath
            OverlayPage = null;
            IsOverlayVisible = false;
            _playerViewModel.IsVideoVisible = !ShowShortcutHelp; // the video would cover the key list
        }
        else
        {
            // Non-player tabs — show as overlay on top of the player.
            // Hide the VideoView because NativeControlHost renders at the OS level
            // and ignores Avalonia's ZIndex, causing it to overlap overlay pages.
            _playerViewModel.IsVideoVisible = false;
            OverlayPage = value switch
            {
                1 => _libraryViewModel,
                2 => _playlistListViewModel,
                3 => _patternModeViewModel,
                4 => _settingsViewModel,
                5 => _statsViewModel,
                _ => null
            };
            // Auto-refresh when navigating to page
            if (value == 1) _ = _libraryViewModel.RefreshAsync();
            if (value == 2) _ = _playlistListViewModel.ReloadAsync();
            if (value == 4) _ = _settingsViewModel.LoadRootsAsync(); // folders can be added and removed on the library page
            if (value == 5) _ = _statsViewModel.Refresh();
            IsOverlayVisible = OverlayPage != null;
        }
    }

    /// <summary>Set by the window, which must change its own state too.</summary>
    internal Action? LeaveFullscreen { get; set; }

    [RelayCommand]
    private void ToggleFullscreen()
    {
        if (!IsFullscreen)
        {
            _preFullscreenNavIndex = SelectedNavIndex;
            SelectedNavIndex = 0;
            IsFullscreen = true;
            _playerViewModel.IsFullscreen = true;

            // Show first-use hint once
            if (!_hasShownFullscreenHint)
            {
                _hasShownFullscreenHint = true;
                ShowFullscreenHint = true;
                _ = DismissFullscreenHintAfterDelay();
            }
        }
        else
        {
            IsFullscreen = false;
            _playerViewModel.IsFullscreen = false;
            ShowFullscreenHint = false;
            SelectedNavIndex = _preFullscreenNavIndex;
        }
    }

    private async Task DismissFullscreenHintAfterDelay()
    {
        await Task.Delay(4000);
        ShowFullscreenHint = false;
    }

    /// <summary>The short list in the sidebar, with the keys that are set now.</summary>
    [ObservableProperty] private IReadOnlyList<string> _shortcutHints = [];
    [ObservableProperty] private IReadOnlyList<ShortcutHelpEntry> _shortcutHelp = [];
    [ObservableProperty] private string _fullscreenHint = string.Empty;

    /// <summary>Keys can be changed in Settings, so every text that names one is made from the map.</summary>
    public void ShowKeys(KeybindingMap map)
    {
        static string Keys(params string[] keys) => string.Join(" / ", keys.Select(KeybindingMap.KeyLabel));

        ShortcutHints =
        [
            $"{Keys(map.PlayPause)}: Play / Pause",
            $"{Keys(map.Escape)}: Emergency Stop",
            $"{Keys(map.Fullscreen, map.FullscreenAlt)}: Fullscreen",
            $"{Keys(map.SeekBackward, map.SeekForward)}: Seek",
            $"{Keys(map.VolumeUp, map.VolumeDown)}: Volume   {Keys(map.ToggleMute)}: Mute",
            $"{Keys(map.NextTrack, map.PrevTrack)}: Next / Previous",
            $"{Keys(map.NudgePlus, map.NudgeMinus)}: Offset   {Keys(map.ShowHelp)}: All keys",
        ];
        ShortcutHelp =
        [
            new(Keys(map.PlayPause), "Play / Pause"),
            new(Keys(map.Escape), map.Escape == "Escape" ? "Emergency Stop. In fullscreen: leave fullscreen first" : "Emergency Stop"),
            new(Keys(map.Fullscreen, map.FullscreenAlt), "Fullscreen on / off"),
            new(Keys(map.SeekBackward, map.SeekForward), "Seek backward / forward"),
            new(Keys(map.VolumeUp, map.VolumeDown), "Volume up / down"),
            new(Keys(map.ToggleMute), "Mute on / off"),
            new(Keys(map.NextTrack, map.PrevTrack), "Next / previous video"),
            new(Keys(map.NudgePlus, map.NudgeMinus), "Offset up / down"),
            new(Keys(map.ToggleOverrides), "Script settings"),
            new(Keys(map.SetLoopA, map.SetLoopB, map.ClearLoop), "Loop start / end / remove"),
            new(Keys(map.ShowHelp), "This list"),
        ];
        FullscreenHint = $"Move the mouse to the bottom of the screen to show the controls. Press {(map.Escape == "Escape" ? Keys(map.Escape) : Keys(map.Fullscreen, map.FullscreenAlt))} to leave fullscreen.";
    }

    // The video is a window of the system on Windows and Linux: it would cover the list.
    partial void OnShowShortcutHelpChanged(bool value) => _playerViewModel.IsVideoVisible = !value && SelectedNavIndex == 0;

    [RelayCommand]
    private void ToggleShortcutHelp() => ShowShortcutHelp = !ShowShortcutHelp;

    [RelayCommand]
    private void NavigateToPlayer() => SelectedNavIndex = 0;

    [RelayCommand]
    private void NavigateToLibrary() => SelectedNavIndex = 1;

    [RelayCommand]
    private void NavigateToPlaylists() => SelectedNavIndex = 2;

    [RelayCommand]
    private void NavigateToPatterns() => SelectedNavIndex = 3;

    [RelayCommand]
    private void NavigateToSettings() => SelectedNavIndex = 4;
}

public sealed record ShortcutHelpEntry(string Keys, string Action);
