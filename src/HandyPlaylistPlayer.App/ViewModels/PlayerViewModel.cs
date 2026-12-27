using System.Diagnostics;
using System.Globalization;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;
using HandyPlaylistPlayer.Core.Features.Device.ConnectDevice;
using HandyPlaylistPlayer.Core.Features.Device.DisconnectDevice;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Features.Playback.EmergencyStop;
using HandyPlaylistPlayer.Core.Features.Playback.LoadMedia;
using HandyPlaylistPlayer.Core.Features.Playback.PlayPause;
using HandyPlaylistPlayer.Core.Features.Playback.Seek;
using HandyPlaylistPlayer.Core.Features.Playback.Stop;
using HandyPlaylistPlayer.Core.Features.Library.ToggleWatched;
using HandyPlaylistPlayer.Core.Features.Library;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Devices.HandyApi;
using HandyPlaylistPlayer.Media.Mpv;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.App.ViewModels;

public partial class PlayerViewModel : ObservableObject
{
    private readonly IDispatcher _dispatcher;
    private readonly IPlaybackCoordinator _coordinator;
    private readonly IQueueService _queue;
    private readonly HandyApiClient _handyClient;
    private readonly IVideoPlayer _mpvAdapter;
    private readonly IMediaFileRepository _mediaFileRepo;
    private readonly IPlaybackHistoryRepository _historyRepo;
    private readonly ILibraryRootRepository? _rootRepo;
    private readonly IPairingRepository? _pairingRepo;
    private readonly ILogger<PlayerViewModel> _logger;
    private volatile bool _isSeeking;
    private volatile int _seekStepMs = 15000;
    private long _lastSavedPositionMs;
    private volatile int _currentMediaFileId;
    private volatile int _currentScriptFileId;
    private volatile int _loadVersion;      // raised by every load, so an overtaken load stops before it plays
    private readonly System.Diagnostics.Stopwatch _playTime = new(); // time really played; guarded by itself
    private CancellationTokenSource? _adaptiveOffsetCts;
    private CancellationTokenSource? _seekDelayCts;
    private long _lastAppliedRtt;
    // True while a manual, saved-pairing or non-zero default offset owns the current value:
    // adaptive RTT probes must never overwrite it. Written on the UI thread, read by the probe loop.
    private volatile bool _offsetPinned;
    private bool _isOffsetOfUser; // chosen by hand for this video, and perhaps not saved
    // Guards programmatic OffsetMs assignments so they are not mistaken for manual user changes.
    private bool _applyingOffset;
    private volatile bool _nextPrepared;    // gapless: prevent duplicate pre-parse
    private volatile bool _watchedMarked;   // watched-threshold: prevent double-marking per video
    private volatile bool _mediaJustEnded;  // avoid double history/position write after MediaEnded
    private int _loopSeekFlag;              // 0 = idle, 1 = seeking (atomic via Interlocked)
    private volatile bool _saveLastPosition; // cached from DB on each file load
    private double _watchedThreshold = 0.9;    // fraction (0.0-1.0), written from UI/load thread
    private volatile int _gaplessPrepareMs = 30000;     // ms before end to pre-parse next

    [ObservableProperty] private string _statusText = NothingOpenText;
    internal const string NothingOpenText = "Open a video, drop one here, or choose one in the Library";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceLine))]
    private string _deviceStatus = "Disconnected";
    [ObservableProperty] private string _timeDisplay = "00:00 / 00:00";
    [ObservableProperty] private string _seekPreviewText = "";
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _seekPosition;
    [ObservableProperty] private double _seekMaximum = 100;
    [ObservableProperty] private double _volume = 0.8;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoName))]
    private string _currentVideoPath = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScriptName))]
    private string _currentScriptPath = string.Empty;
    public string VideoName => Path.GetFileName(CurrentVideoPath);
    public string ScriptName => CurrentVideoPath.Length == 0 ? ""
        : CurrentScriptPath.Length == 0 ? "No script"
        : $"Script: {Path.GetFileName(CurrentScriptPath)}{(IsScriptUnreadable ? " (cannot be read)" : "")}";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceLine))]
    private bool _isDeviceConnected;
    /// <summary>Also while the app reconnects by itself, so the user can end that.</summary>
    [ObservableProperty] private bool _canDisconnect;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceLine))]
    private bool _isConnecting;
    [ObservableProperty] private string _connectionHealthText = "";
    [ObservableProperty] private string _connectionQualityColor = "Gray";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceLine))]
    private FunscriptDocument? _currentScript;
    /// <summary>With a script and no device, nothing moves: the line says what to do about it.</summary>
    public string DeviceLine => CurrentScript == null || IsDeviceConnected || IsConnecting ? DeviceStatus
        : $"{DeviceStatus}. Press Connect to move the Handy with this script.";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScriptName))]
    private bool _isScriptUnreadable;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BannerText))]
    private string _errorText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BannerText))]
    private bool _isStopWarningShown;

    /// <summary>
    /// What the red bar says. The missing stop is beside the other message, not in it:
    /// so no other message can cover it or take it away.
    /// </summary>
    public string BannerText => !IsStopWarningShown ? ErrorText
        : ErrorText.Length == 0 ? StopMissingText : $"{StopMissingText} {ErrorText}";
    [ObservableProperty] private bool _isVideoVisible = true;
    [ObservableProperty] private bool _isFullscreen;

    // A-B Loop
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLooping))]
    [NotifyPropertyChangedFor(nameof(LoopStatusText))]
    private long? _loopStartMs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLooping))]
    [NotifyPropertyChangedFor(nameof(LoopStatusText))]
    private long? _loopEndMs;

    public bool IsLooping => LoopStartMs.HasValue && LoopEndMs.HasValue;
    public string LoopStatusText
    {
        get
        {
            var s = LoopStartMs;
            var e = LoopEndMs;
            if (s.HasValue && e.HasValue)
                return $"Loop: {FormatTimeShort(s.Value)} - {FormatTimeShort(e.Value)}";
            if (s.HasValue)
                return $"Loop A: {FormatTimeShort(s.Value)}";
            return "";
        }
    }

    // Playback speed
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedDisplay))]
    [NotifyPropertyChangedFor(nameof(CanDecreaseSpeed))]
    [NotifyPropertyChangedFor(nameof(CanIncreaseSpeed))]
    [NotifyCanExecuteChangedFor(nameof(DecreaseSpeedCommand), nameof(IncreaseSpeedCommand))]
    private double _playbackSpeed = 1.0;

    private static readonly double[] SpeedPresets = [0.50, 0.75, 1.00, 1.25, 1.50, 2.00];

    public string SpeedDisplay => PlaybackSpeed == 1.0 ? "1×" : $"{PlaybackSpeed:F2}×";
    public bool CanDecreaseSpeed => PlaybackSpeed > SpeedPresets[0] + 0.01;
    public bool CanIncreaseSpeed => PlaybackSpeed < SpeedPresets[^1] - 0.01;

    partial void OnPlaybackSpeedChanged(double value)
    {
        _mpvAdapter.SetLiveProperty("speed", value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        _coordinator.PlaybackRate = value;
    }

    [RelayCommand(CanExecute = nameof(CanIncreaseSpeed))]
    private void IncreaseSpeed()
    {
        var idx = Array.FindIndex(SpeedPresets, s => s >= PlaybackSpeed + 0.01);
        PlaybackSpeed = SpeedPresets[idx < 0 ? SpeedPresets.Length - 1 : Math.Min(idx, SpeedPresets.Length - 1)];
    }

    [RelayCommand(CanExecute = nameof(CanDecreaseSpeed))]
    private void DecreaseSpeed()
    {
        var idx = Array.FindLastIndex(SpeedPresets, s => s <= PlaybackSpeed - 0.01);
        PlaybackSpeed = SpeedPresets[Math.Max(idx, 0)];
    }

    // Player control visibility (loaded from settings at startup)
    [ObservableProperty] private bool _showNavButtons    = true;
    [ObservableProperty] private bool _showFullscreenBtn = true;
    [ObservableProperty] private bool _showAbLoopButtons = true;
    [ObservableProperty] private bool _showSpeedControls = true;
    [ObservableProperty] private bool _showQueueButton   = true;
    [ObservableProperty] private bool _showOverridesBtn  = true;
    [ObservableProperty] private bool _showEqButton      = true;
    [ObservableProperty] private bool _showTracksButton  = true;
    [ObservableProperty] private bool _showVolumeControl = true;

    // Video equalizer
    [ObservableProperty] private int  _brightness = 0;
    [ObservableProperty] private int  _contrast   = 0;
    [ObservableProperty] private int  _saturation = 0;
    [ObservableProperty] private int  _gamma      = 0;
    [ObservableProperty] private int  _hue        = 0;
    [ObservableProperty] private bool _showEqualizer;

    partial void OnBrightnessChanged(int value) { if (_mpvAdapter != null) _mpvAdapter.SetLiveProperty("brightness", value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
    partial void OnContrastChanged(int value)   { if (_mpvAdapter != null) _mpvAdapter.SetLiveProperty("contrast",   value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
    partial void OnSaturationChanged(int value) { if (_mpvAdapter != null) _mpvAdapter.SetLiveProperty("saturation", value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
    partial void OnGammaChanged(int value)      { if (_mpvAdapter != null) _mpvAdapter.SetLiveProperty("gamma",      value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
    partial void OnHueChanged(int value)        { if (_mpvAdapter != null) _mpvAdapter.SetLiveProperty("hue",        value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }

    [RelayCommand]
    private void ResetEqualizer() { Brightness = Contrast = Saturation = Gamma = Hue = 0; }

    [RelayCommand]
    private void ToggleEqualizer() => ShowEqualizer = !ShowEqualizer;

    [RelayCommand]
    private void ToggleTracks() => ShowTracks = !ShowTracks;

    // Track selection
    [ObservableProperty] private bool      _showTracks;
    [ObservableProperty] private MpvTrack? _selectedAudioTrack;
    [ObservableProperty] private MpvTrack? _selectedSubtitleTrack;

    public ObservableCollection<MpvTrack> AudioTracks    { get; } = [];
    public ObservableCollection<MpvTrack> SubtitleTracks { get; } = [];

    public bool HasMultipleTracks => AudioTracks.Count > 1 || SubtitleTracks.Count > 1;

    partial void OnSelectedAudioTrackChanged(MpvTrack? value)
    {
        if (value != null && _mpvAdapter != null && !_showsTracks)
            _mpvAdapter.SelectAudioTrack(value.Id);
    }

    partial void OnSelectedSubtitleTrackChanged(MpvTrack? value)
    {
        if (_mpvAdapter == null || _showsTracks) return;
        if (value == null || value.Id == -1) _mpvAdapter.DisableSubtitles();
        else _mpvAdapter.SelectSubtitleTrack(value.Id);
    }

    private void RefreshTracks()
    {
        if (_mpvAdapter == null) return;
        FillTracks(_mpvAdapter.GetTracks());
    }

    private bool _showsTracks; // the choice changes because the lists do, not because of the user

    private void FillTracks(List<MpvTrack> all)
    {
        _showsTracks = true;
        try
        {
            AudioTracks.Clear();
            var noSub = new MpvTrack("sub", -1, "None", "", "", false);
            SubtitleTracks.Clear();
            SubtitleTracks.Add(noSub);
            foreach (var t in all)
            {
                if (t.Type == "audio") AudioTracks.Add(t);
                else if (t.Type == "sub") SubtitleTracks.Add(t);
            }
            SelectedAudioTrack    = AudioTracks.FirstOrDefault(t => t.IsSelected);
            SelectedSubtitleTrack = SubtitleTracks.FirstOrDefault(t => t.IsSelected) ?? noSub;
            OnPropertyChanged(nameof(HasMultipleTracks));
        }
        finally { _showsTracks = false; }
    }

    // Script movement visualizer
    [ObservableProperty] private bool   _showScriptVisualizer = false;
    [ObservableProperty] private double _visualizerPosition   = 0.0; // 0.0 = bottom, 1.0 = top

    [RelayCommand]
    private void ToggleScriptVisualizer() => ShowScriptVisualizer = !ShowScriptVisualizer;

    public OverrideControlsViewModel OverrideControls { get; }
    public QueuePanelViewModel QueuePanel { get; }
    /// <summary>The native mpv adapter, or null when a non-mpv <see cref="IVideoPlayer"/> is in use (UI tests).</summary>
    public MpvMediaPlayerAdapter? MpvAdapter => _mpvAdapter as MpvMediaPlayerAdapter;

    public bool IsQueueVisible => QueuePanel.IsVisible;

    public PlayerViewModel(
        IDispatcher dispatcher,
        IPlaybackCoordinator coordinator,
        IQueueService queue,
        HandyApiClient handyClient,
        IVideoPlayer mpvAdapter,
        OverrideControlsViewModel overrideControls,
        QueuePanelViewModel queuePanel,
        IMediaFileRepository mediaFileRepo,
        IPlaybackHistoryRepository historyRepo,
        ILogger<PlayerViewModel> logger,
        IPairingRepository? pairingRepo = null,
        ILibraryRootRepository? rootRepo = null)
    {
        _dispatcher = dispatcher;
        _rootRepo = rootRepo;
        _coordinator = coordinator;
        _queue = queue;
        _handyClient = handyClient;
        _mpvAdapter = mpvAdapter;
        OverrideControls = overrideControls;
        _ = WarnWhenScriptSettingsWereNotReadAsync();
        _ = WatchForMissingStopAsync();
        OverrideControls.NotSavedChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (OverrideControls.NotSaved) ErrorText = ScriptSettingsNotSaved;
            else if (ErrorText == ScriptSettingsNotSaved) ClearMediaError();
        });
        // A user-driven offset change (slider, nudge, preset with an offset) pins the offset:
        // the adaptive RTT loop must not overwrite an explicit user choice. Programmatic applications
        // go through ApplyOffset, which sets the pin state explicitly and suppresses this handler.
        OverrideControls.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(OverrideControlsViewModel.OffsetMs) || _applyingOffset) return;
            _offsetPinned = _isOffsetOfUser = true;
            OverrideControls.IsOffsetAutomatic = false;
        };
        OverrideControls.UsualOffsetWanted += () => SafeFireAndForget(ApplyUsualOffsetAsync());
        QueuePanel = queuePanel;
        QueuePanel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(QueuePanelViewModel.IsVisible)) OnPropertyChanged(nameof(IsQueueVisible)); };
        _mediaFileRepo = mediaFileRepo;
        _historyRepo = historyRepo;
        _pairingRepo = pairingRepo;
        _logger = logger;

        // Sync initial volume to the backend so UI slider and output match from startup
        _mpvAdapter.Volume = _volume;
        _ = RestoreVolumeAsync();

        // Load player UI visibility preferences
        SafeFireAndForget(LoadPlayerUiSettingsAsync());

        // Set up the coordinator with our MPV player
        _coordinator.SetMediaPlayer(_mpvAdapter);
        _coordinator.SetDeviceBackend(_handyClient);

        _coordinator.PositionChanged += (_, posMs) =>
        {
            // A-B Loop: seek back to A when position reaches B
            var loopStart = LoopStartMs;
            var loopEnd = LoopEndMs;
            if (loopStart.HasValue && loopEnd.HasValue && posMs >= loopEnd.Value
                && _coordinator.State == PlaybackState.Playing)
            {
                if (Interlocked.CompareExchange(ref _loopSeekFlag, 1, 0) == 0)
                {
                    var targetMs = loopStart.Value;
                    Task.Run(async () =>
                    {
                        try { await _coordinator.SeekAsync(targetMs); }
                        catch (Exception ex) { _logger.LogDebug(ex, "Loop seek failed"); }
                        finally { Interlocked.Exchange(ref _loopSeekFlag, 0); }
                    });
                }
                return;
            }
            Interlocked.Exchange(ref _loopSeekFlag, 0);

            // Pre-compute visualizer position on background thread (cheap), assign on UI thread
            var vizPos = (ShowScriptVisualizer && CurrentScript != null)
                ? InterpolateScriptPosition(posMs, CurrentScript)
                : (double?)null;

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                // Not for a removed video: a place that was on its way would come back
                if (!_isSeeking && (CurrentVideoPath.Length > 0 || _coordinator.IsPatternMode))
                {
                    SeekPosition = posMs;
                    _seekedInPattern = false;
                    SeekMaximum = Math.Max(_coordinator.DurationMs, 1);
                    TimeDisplay = FormatTime(posMs, _coordinator.DurationMs);
                }
                if (vizPos.HasValue)
                    VisualizerPosition = vizPos.Value;
            });

            // Save position every 5 seconds of progress (only when setting is on)
            if (_saveLastPosition && _currentMediaFileId > 0 && Math.Abs(posMs - _lastSavedPositionMs) >= 5000)
            {
                _lastSavedPositionMs = posMs;
                SafeFireAndForget(SavePositionAsync(_currentMediaFileId, posMs));
            }

            // Gapless: pre-parse next script when within configured window of end
            if (!_nextPrepared && _coordinator.DurationMs > 0
                && posMs >= _coordinator.DurationMs - _gaplessPrepareMs)
            {
                _nextPrepared = true;
                SafeFireAndForget(PrepareNextQueueItemAsync());
            }

            // Mark as watched after configured threshold of the video has been played; a seek while paused plays nothing
            if (!_watchedMarked && _currentMediaFileId > 0 && _coordinator.State == PlaybackState.Playing
                && _coordinator.DurationMs > 0
                && posMs >= _coordinator.DurationMs * _watchedThreshold)
            {
                _watchedMarked = true;
                var mediaId = _currentMediaFileId;
                SafeFireAndForget(_dispatcher.SendAsync(new ToggleWatchedCommand(mediaId, true)));
                Avalonia.Threading.Dispatcher.UIThread.Post(() => QueuePanel.MarkWatched(mediaId));
            }
        };

        _coordinator.PlaybackStateChanged += (_, state) =>
        {
            // A pattern runs on its own clock and script; it is not watch time of the loaded video.
            var videoPlays = state == PlaybackState.Playing && ReferenceEquals(_coordinator.CurrentScript, CurrentScript);
            lock (_playTime)
            {
                if (videoPlays) _playTime.Start();
                else _playTime.Stop();
            }
            if (videoPlays) _mediaJustEnded = false; // replayed after it ended

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                ShowPlaceInVideo();
                IsPlaying = IsRunning(state);
                StatusText = state switch
                {
                    PlaybackState.Playing => "",
                    PlaybackState.Paused => "",
                    PlaybackState.Stopped => "Stopped",
                    PlaybackState.Buffering => "Buffering...",
                    _ => NothingOpenText
                };
            });
        };

        _coordinator.ScriptSetupFailedChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_coordinator.DeviceState != DeviceConnectionState.Error) ShowDeviceProblem(ScriptProblemText);
        });

        _handyClient.ScriptRefusedChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_coordinator.DeviceState != DeviceConnectionState.Error) ShowDeviceProblem(ScriptProblemText);
        });

        _coordinator.DeviceStateChanged += (_, state) =>
        {
            var userConnects = ConnectDeviceCommand.IsRunning;
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                IsDeviceConnected = state == DeviceConnectionState.Connected;
                OverrideControls.OnlyOffsetWorks = IsDeviceConnected && _handyClient.Protocol == HandyProtocol.HSSP;
                IsConnecting = state == DeviceConnectionState.Connecting;
                CanDisconnect = IsDeviceConnected
                    || (state != DeviceConnectionState.Disconnected && !ConnectDeviceCommand.IsRunning);
                var protocolName = _handyClient.Protocol == HandyProtocol.HDSP ? "HDSP" : "HSSP";
                DeviceStatus = state switch
                {
                    DeviceConnectionState.Connected => $"Connected ({protocolName})",
                    DeviceConnectionState.Connecting => "Connecting...",
                    DeviceConnectionState.Error => "Not connected",
                    _ => "Disconnected"
                };
                if (state == DeviceConnectionState.Error) ShowDeviceProblem(userConnects ? CouldNotConnectText(_handyClient.ConnectProblem) : ConnectionLostText);
                else ShowDeviceProblem(ScriptProblemText);

                // Update connection health indicator
                UpdateConnectionHealth(state);

                // On connect: apply default offset, start adaptive offset loop
                if (state == DeviceConnectionState.Connected)
                {
                    if (!_isOffsetOfUser) await ApplyDefaultSettingsOnConnect(); // the Wi-Fi was away for a moment
                    if (_coordinator.DeviceState == DeviceConnectionState.Connected) StartAdaptiveOffset(); // it can be gone again
                }
                else if (state == DeviceConnectionState.Disconnected || state == DeviceConnectionState.Error)
                {
                    StopAdaptiveOffset();
                }
            });
        };

        _coordinator.MediaFailed += (_, error) =>
        {
            var load = _loadVersion;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (load == _loadVersion) ErrorText = $"The video stopped ({error}). Click Play to try again.";
            });
        };

        // Auto-advance to next track when media ends
        _coordinator.MediaEnded += (_, _) =>
        {
            var load = _loadVersion;
            var stops = _coordinator.StopCount;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (load != _loadVersion) return; // another track was chosen just before the end

                // Record history and mark as watched for the finished item
                if (_currentMediaFileId > 0)
                {
                    SafeFireAndForget(RecordPlaybackHistoryAsync(_currentMediaFileId, TakePlayedMs()));
                    // Clear saved position on natural completion so next play starts from the beginning
                    if (_saveLastPosition)
                        SafeFireAndForget(SavePositionAsync(_currentMediaFileId, null));
                    if (!_watchedMarked)
                    {
                        _watchedMarked = true;
                        SafeFireAndForget(_dispatcher.SendAsync(new ToggleWatchedCommand(_currentMediaFileId, true)));
                    }
                    QueuePanel.MarkWatched(_currentMediaFileId);
                }

                // Advance to next track in queue. Not after a stop that came meanwhile: the next video would move the device.
                // Nor over a video that the user chose and that is still looked up.
                if (_queue.Items.Count > 0 && _coordinator.StopCount == stops)
                {
                    _mediaJustEnded = true; // also when the next video is one the user chose: this one is over
                    if (_videoLookups == 0) _queue.Next();
                }
            });
        };

        // Auto-advance on queue change
        int skipCount = 0;
        _queue.CurrentItemChanged += async (_, item) =>
        {
            var skipped = _skipped; // left out just before this one
            _skipped = null;
            if (item != null)
            {
                // The video was removed from the queue: the next one plays only when this one did. After a pause, a stop or
                // an emergency stop it would move the device.
                if (_queue.IsRemovingCurrent)
                {
                    if (!PlaysOrOpensAVideo) LoadNextItemPaused = true;
                    if (_opening is { OnlyIfSeen: true }) LoadNextItemOnlyIfSeen = true;
                }
                var paused = LoadNextItemPaused;
                var onlyIfSeen = LoadNextItemOnlyIfSeen;
                var stops = _coordinator.StopCount;
                var keepIfAway = KeepNextItemIfAway;
                KeepNextItemIfAway = false;
                try
                {
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        await LoadAndPlayItem(item);
                    });
                    skipCount = 0; // Reset on successful load
                    if (skipped != null && ReferenceEquals(_queue.CurrentItem, item))
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            if (ErrorText.Length == 0) ErrorText = $"Not found, so skipped: {skipped}"; // a warning counts more
                        });
                }
                catch (Exception ex) when (!ReferenceEquals(_queue.CurrentItem, item))
                {
                    _logger.LogWarning(ex, "Load of a track that was skipped failed: {Path}", item.Video.FullPath);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to load queue item: {Path}", item.Video.FullPath);

                    // Auto-skip to next track if file is missing, but limit to prevent infinite loop
                    // Not on the UI thread: for a network folder that is gone the answer can take a long time.
                    var isMissing = !await Task.Run(() => File.Exists(item.Video.FullPath));
                    var isKept = isMissing && keepIfAway && await IsAwayAsync(item.Video);
                    if (!ReferenceEquals(_queue.CurrentItem, item)) return; // the user chose another one meanwhile
                    if (isMissing && !isKept && skipCount < _queue.Items.Count)
                    {
                        skipCount++;
                        _skipped = skipped == null ? item.Video.Filename : $"{skipped}, {item.Video.Filename}";
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            StatusText = "File not found — skipping");
                        // A session that was closed paused, or a stop meanwhile, must not start the next video by itself.
                        LoadNextItemPaused = paused || _coordinator.StopCount != stops;
                        KeepNextItemIfAway = keepIfAway;
                        LoadNextItemOnlyIfSeen = onlyIfSeen;
                        if (_queue.Next(byUser: true) == null) // not the same missing file again
                        {
                            LoadNextItemPaused = false;
                            KeepNextItemIfAway = false;
                            LoadNextItemOnlyIfSeen = false;
                            _skipped = null;
                            ShowError(ex, "Playback failed");
                        }
                    }
                    else
                    {
                        skipCount = 0;
                        ShowError(ex, "Playback failed");
                    }
                }
            }
            else
            {
                skipCount = 0;
                // Clear() is also how the queue is replaced, so look again when the new items are in.
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_queue.CurrentItem == null) SafeFireAndForget(CloseRemovedVideoAsync());
                });
            }
        };

        SafeFireAndForget(LoadSeekStepAsync());
    }

    /// <summary>
    /// Set for the video that was open the last time: while its drive or folder is away, it keeps its place in the queue.
    /// </summary>
    internal bool KeepNextItemIfAway { get; set; }

    private async Task<bool> IsAwayAsync(MediaItem video)
    {
        if (_rootRepo == null) return false;
        try
        {
            var roots = await Task.Run(() => _rootRepo.GetAllAsync()) ?? [];
            return await Task.Run(() => new GoneDrives(roots).Hold(video));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check the drive of {Path}", video.FullPath);
            return false;
        }
    }

    private bool PlaysOrOpensAVideo => (IsRunning(_coordinator.State) && !_coordinator.IsPatternMode)
        || (_opening is { Paused: false } opening && opening.Stops == _coordinator.StopCount);

    private bool _seekedInPattern; // then the time on the screen is one of the pattern

    private long _placeInVideo;     // from before that seek

    private long PlaceInVideoMs => _seekedInPattern ? _placeInVideo : (long)SeekPosition;

    /// <summary>The pattern is over: the screen shows the place of the video again.</summary>
    private void ShowPlaceInVideo()
    {
        if (!_seekedInPattern || _coordinator.IsPatternMode) return;
        _seekedInPattern = false;
        SeekPosition = _placeInVideo;
        TimeDisplay = FormatTime(_placeInVideo, (long)SeekMaximum);
    }

    /// <summary>The video that played is no longer in the queue: stop it and the device, and forget it.</summary>
    private async Task CloseRemovedVideoAsync()
    {
        _loadVersion++; // a load that still runs must not play
        // Takes position and watch time now: stopping goes back to 0, and that must not be saved.
        var saving = SaveProgressAsync();
        _mediaJustEnded = false;
        if (CurrentVideoPath.Length > 0)
        {
            // A pattern runs on its own script and goes on.
            var pattern = _coordinator.IsPatternMode;
            if (_queue.Items.Count == 0) OverrideControls.ApplyPlaylistPreset(null); // the playlist is over
            CurrentVideoPath = string.Empty;
            CurrentScriptPath = string.Empty;
            CurrentScript = null;
            IsScriptUnreadable = false;
            _currentScriptFileId = 0;
            OverrideControls.CurrentVideoId = 0;
            OverrideControls.CurrentScriptId = 0;
            _coordinator.ForgetVideo(); // Play must not bring it back, also not after a pattern
            if (!pattern)
            {
                await Stop();
                if (_queue.CurrentItem == null) await UnloadPictureAsync(); // no other video was chosen meanwhile
            }
        }
        await saving;
    }

    /// <summary>The last picture of a removed video stayed, with its length, its tracks and a seek bar that worked.</summary>
    private async Task UnloadPictureAsync()
    {
        if (_mpvAdapter == null) return;
        await _mpvAdapter.StopAsync();
        ForgetScriptAndTracks();
        SeekPosition = 0;
        SeekMaximum = 100;
        TimeDisplay = "00:00 / 00:00";
        LoopStartMs = LoopEndMs = null;
    }

    private async Task LoadPlayerUiSettingsAsync()
    {
        try
        {
            async Task<bool> GetBool(string key, bool def = true)
            {
                var v = await _dispatcher.QueryAsync(new GetSettingQuery(key));
                return v == null ? def : v == "true";
            }
            ShowNavButtons    = await GetBool(SettingKeys.ShowNavButtons);
            ShowFullscreenBtn = await GetBool(SettingKeys.ShowFullscreenBtn);
            ShowAbLoopButtons = await GetBool(SettingKeys.ShowAbLoopButtons);
            ShowSpeedControls = await GetBool(SettingKeys.ShowSpeedControls);
            ShowQueueButton   = await GetBool(SettingKeys.ShowQueueButton);
            ShowOverridesBtn  = await GetBool(SettingKeys.ShowOverridesBtn);
            ShowEqButton      = await GetBool(SettingKeys.ShowEqButton);
            ShowTracksButton  = await GetBool(SettingKeys.ShowTracksButton);
            ShowVolumeControl = await GetBool(SettingKeys.ShowVolumeControl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load player UI settings");
        }
    }

    private async Task LoadSeekStepAsync()
    {
        try
        {
            var saved = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.SeekStepSeconds));
            if (int.TryParse(saved, out var seconds) && seconds > 0)
                _seekStepMs = seconds * 1000;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load seek step setting");
        }
    }

    /// <summary>Called by SettingsViewModel when the seek step changes at runtime.</summary>
    public void UpdateSeekStep(int seconds) => _seekStepMs = Math.Max(1, seconds) * 1000;
    public void UpdateWatchedThreshold(int percent) => _watchedThreshold = Math.Clamp(percent, 10, 100) / 100.0;
    public void UpdateGaplessPrepareSeconds(int seconds) => _gaplessPrepareMs = Math.Max(1, seconds) * 1000;
    [ObservableProperty] private int _autoHideSeconds = 3;

    private void UpdateConnectionHealth(DeviceConnectionState state)
    {
        if (state == DeviceConnectionState.Connected)
        {
            var rtt = _handyClient.AvgRoundTripMs;
            var protocol = _handyClient.Protocol == HandyProtocol.HDSP ? "HDSP" : "HSSP";
            var rttText = rtt > 0 ? $"{rtt}ms" : "?";
            var quality = rtt switch { <= 0 => "unknown", < 80 => "OK", < 200 => "Fair", _ => "High" };
            ConnectionHealthText = $"{protocol} | RTT: {rttText} ({quality})";
            ConnectionQualityColor = rtt switch { <= 0 => "Gray", < 80 => "#4CAF50", < 200 => "#FF9800", _ => "#F44336" };
        }
        else if (state == DeviceConnectionState.Connecting)
        {
            ConnectionHealthText = ""; // the status beside it says it already
            ConnectionQualityColor = "#FF9800";
        }
        else
        {
            ConnectionHealthText = "";
            ConnectionQualityColor = "Gray";
        }
    }

    /// <summary>
    /// Applies an offset programmatically (UI thread). <paramref name="pinned"/> records whether user
    /// intent (manual change, saved pairing offset, non-zero default) owns the value, which blocks
    /// adaptive RTT adjustments; auto/0 fallbacks unpin so the adaptive loop can take over again.
    /// </summary>
    private void ApplyOffset(int offsetMs, bool pinned)
    {
        _applyingOffset = true;
        try { OverrideControls.OffsetMs = offsetMs; }
        finally { _applyingOffset = false; }
        _offsetPinned = pinned;
        _isOffsetOfUser = false;
        OverrideControls.IsOffsetAutomatic = !pinned;
    }

    /// <summary>The user chose another default offset. One of the open video, or of the preset, still comes first.</summary>
    internal Task ChangeDefaultOffsetAsync(int offsetMs)
    {
        if (_queue.CurrentItem is { } item) return ApplyPairingOffsetAsync(item, ScriptInUse(item), offsetMs);
        ApplyDefaultOffset(offsetMs);
        return Task.CompletedTask;
    }

    /// <summary>Applies the default offset; 0 returns to the automatic offset.</summary>
    internal void ApplyDefaultOffset(int offsetMs)
    {
        if (offsetMs != 0)
        {
            ApplyOffset(offsetMs, pinned: true);
            return;
        }
        var rtt = _handyClient.AvgRoundTripMs;
        if (rtt > 0) Interlocked.Exchange(ref _lastAppliedRtt, rtt);
        ApplyOffset(AutoOffset(rtt), pinned: false);
    }

    /// <summary>
    /// A streamed move needs half a round trip to reach the device, so it is sent that much earlier: the offset is added
    /// to the video time. In HSSP mode the device follows the server clock, which already contains the delay.
    /// </summary>
    private int AutoOffset(long rtt) => AutoOffset(_handyClient.Protocol, rtt);

    internal static int AutoOffset(HandyProtocol protocol, long rtt) => protocol == HandyProtocol.HSSP ? 0 : (int)(rtt / 2);

    internal async Task ApplyDefaultSettingsOnConnect()
    {
        try
        {
            // Re-apply the loaded item's pairing offset when one is active (e.g. after auto-reconnect);
            // ApplyPairingOffsetAsync falls back to default offset or RTT auto-offset otherwise.
            var currentItem = _queue.CurrentItem;
            if (currentItem != null)
            {
                await ApplyUsualOffsetAsync();
            }
            else if (OverrideControls.SelectedPreset is { OffsetMs: not 0 } preset)
            {
                ApplyOffset(preset.OffsetMs, pinned: true);
            }
            else
            {
                // The saved default offset, or the automatic one; also 0, so that no old offset stays pinned.
                await ApplySavedDefaultOffsetAsync();
            }

            // Log device slide range — do NOT apply to OverrideControls because
            // the device already applies its own slide range. Setting it here would
            // cause double-application: transform pipeline compresses → device compresses again.
            var slide = _handyClient.DeviceSlide;
            if (slide != null)
            {
                _logger.LogInformation("Device slide range: {Min}-{Max} (applied by device, not transform pipeline)", slide.Min, slide.Max);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply default settings on connect");
        }
    }

    private void StartAdaptiveOffset()
    {
        StopAdaptiveOffset();
        _adaptiveOffsetCts = new CancellationTokenSource();
        _ = AdaptiveOffsetLoop(_adaptiveOffsetCts.Token);
    }

    private void StopAdaptiveOffset()
    {
        _adaptiveOffsetCts?.Cancel();
        _adaptiveOffsetCts?.Dispose();
        _adaptiveOffsetCts = null;
    }

    private async Task AdaptiveOffsetLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(30_000, ct);
                var newRtt = await _handyClient.ProbeRttAsync(ct);
                if (newRtt <= 0) continue;

                HandleRttProbe(newRtt);

                // Update health display with fresh RTT
                Avalonia.Threading.Dispatcher.UIThread.Post(() => UpdateConnectionHealth(_coordinator.DeviceState));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Adaptive offset loop error");
        }
    }

    /// <summary>
    /// Applies an adaptive RTT-based offset after a probe, unless a manual, saved-pairing or non-zero
    /// default offset owns the current value (<see cref="_offsetPinned"/>). Called from the probe loop.
    /// </summary>
    internal void HandleRttProbe(long newRtt)
    {
        // Only adjust if RTT changed significantly (>20ms from last applied)
        var drift = Math.Abs(newRtt - Interlocked.Read(ref _lastAppliedRtt));
        if (drift <= 20) return;

        Interlocked.Exchange(ref _lastAppliedRtt, newRtt);
        if (_offsetPinned) return;

        var newOffset = AutoOffset(newRtt);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // Re-check on the UI thread: the user may have taken control between probe and dispatch.
            if (_offsetPinned) return;
            ApplyOffset(newOffset, pinned: false);
            _logger.LogInformation("Adaptive offset adjusted: RTT {Rtt}ms → offset {Offset}ms (drift {Drift}ms)",
                newRtt, newOffset, drift);
        });
    }

    /// <summary>A stop did not reach the device, so it can still move while the player is paused.</summary>
    public bool IsDeviceStopMissing => _handyClient.IsStopMissing;

    /// <summary>Also on its way down after a pause.</summary>
    public bool IsDeviceMoving => _handyClient.IsDeviceMoving;

    /// <summary>Goes up with every pause, stop and emergency stop.</summary>
    public int StopCount => _coordinator.StopCount;

    /// <summary>A video that waits for data goes on by itself: the button must pause it.</summary>
    private static bool IsRunning(PlaybackState state) => state is PlaybackState.Playing or PlaybackState.Buffering;

    /// <summary>For a key while the video is not seen: pauses, and never plays.</summary>
    internal async Task PauseUnseenAsync()
    {
        try
        {
            await _dispatcher.SendAsync(new PlayPauseCommand(true));
            IsPlaying = IsRunning(_coordinator.State);
        }
        catch (Exception ex)
        {
            ShowError(ex, "Pause failed");
        }
    }

    // Play can take a while (a slow video, a script that starts later): pause must work during that time.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PlayPause()
    {
        try
        {
            var isCurrentlyPlaying = IsRunning(_coordinator.State);
            // A load of a removed video still runs: Play must not wait for it and then start it.
            if (!isCurrentlyPlaying && (!IsLoading || _queue.CurrentItem == null) && CurrentVideoPath.Length == 0 && !_coordinator.IsPatternMode)
            {
                if (_queue.Items.Count > 0) _queue.Next(byUser: true); // filled in the library, nothing opened yet
                else StatusText = "Open a video first";
                return;
            }
            // The video could not be opened, such as with its drive away: open it again, with its script.
            // Renamed and stopped since: the player would look for it at its old path.
            var reopen = _loadFailed || _pathMoved && _coordinator.State == PlaybackState.Stopped && !IsStopWarningShown;
            if (!isCurrentlyPlaying && reopen && !IsLoading && !_coordinator.IsPatternMode && _queue.CurrentItem != null)
            {
                _queue.JumpTo(_queue.CurrentIndex);
                return;
            }
            // The device has not taken the last stop and may still move: a press is meant to stop it, not to play again.
            var pauseAgain = !isCurrentlyPlaying && IsStopWarningShown;
            await _dispatcher.SendAsync(new PlayPauseCommand(isCurrentlyPlaying || pauseAgain));

            // Sync button state with actual coordinator state after command completes,
            // in case the async Post() from PlaybackStateChanged hasn't arrived yet
            IsPlaying = IsRunning(_coordinator.State);
        }
        catch (Exception ex)
        {
            ShowError(ex, "Play/Pause failed");
        }
    }

    /// <summary>
    /// The saved position, not when it is near the start or the end. The item of the queue can be older than the last
    /// saved position, so it is read again.
    /// </summary>
    private async Task<long?> GetResumePositionAsync(QueueItem item)
    {
        var saved = item.Video.Id > 0 ? await _mediaFileRepo.GetByIdAsync(item.Video.Id) : null;
        // The length of the player when the library does not have it
        var length = item.Video.DurationMs is > 0 and var known ? known : _coordinator.DurationMs;
        return (saved ?? item.Video).LastPositionMs is > 3000 and var ms && length > 0 && ms < length - 10_000 ? ms : null;
    }

    [RelayCommand]
    private async Task Stop()
    {
        _isStopWarningDismissed = false;
        try
        {
            await _dispatcher.SendAsync(new StopPlaybackCommand());
        }
        catch (Exception ex)
        {
            ShowError(ex, "Stop failed");
        }
    }

    // Concurrent: on a bad network a stop can take long, and the button must work again meanwhile.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task EmergencyStopAction()
    {
        _isStopWarningDismissed = false;
        try
        {
            await _dispatcher.SendAsync(new EmergencyStopCommand());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Emergency stop error");
        }
    }

    public const string StopMissingText = "The device did not confirm the stop and can still move. Switch it off if it does. Dismiss this message to play again.";

    /// <summary>Without a connection the device plays its script on by itself: the user must know that.</summary>
    /// <summary>
    /// Watched all the time, not asked for by a command: Pause, Stop, Disconnect and the end of a video all wait for
    /// the answer to their stop, for up to 14 seconds on a bad network, and only then say that they happened.
    /// </summary>
    private async Task WatchForMissingStopAsync()
    {
        var missing = new Stopwatch();
        while (true)
        {
            await Task.Delay(TimeSpan.FromTicks(Math.Min(StopWarningDelay.Ticks, TimeSpan.TicksPerSecond / 2)));
            if (_handyClient.IsStopMissing) missing.Start();
            else
            {
                missing.Reset();
                _isStopWarningDismissed = false;
            }
            // After Dismiss it stays away until the next stop: a Handy that is switched off never answers.
            IsStopWarningShown = missing.IsRunning && missing.Elapsed >= StopWarningDelay && !_isStopWarningDismissed;
        }
    }

    private bool _isStopWarningDismissed;

    internal static TimeSpan StopWarningDelay { get; set; } = TimeSpan.FromSeconds(1.5);

    [RelayCommand]
    private async Task DeviceToBottom()
    {
        try
        {
            await _coordinator.MoveToBottomAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Device to bottom failed");
        }
    }

    [RelayCommand]
    private Task MoveToBottomAndPause() => _coordinator.PauseAndMoveDownAsync();

    [RelayCommand]
    private void NextTrack()
    {
        _queue.Next(byUser: true);
    }

    [RelayCommand]
    private void PreviousTrack()
    {
        _queue.Previous();
    }

    internal Task RemoveGoneFromQueueAsync() => UpdateQueueFromLibraryAsync(keepGone: false);

    /// <summary>A scan can give a moved video another number; the place and the history of the open one go there.</summary>
    internal Task FollowQueueAfterScanAsync() => UpdateQueueFromLibraryAsync(keepGone: true);

    private async Task UpdateQueueFromLibraryAsync(bool keepGone)
    {
        var open = _queue.CurrentItem;
        var openId = _currentMediaFileId;
        var ofThePair = open != null && CurrentScriptPath.Length > 0 && ScriptInUse(open) != null;
        await _queue.RemoveGoneAsync(_mediaFileRepo, keepGone);
        // The library knows the open video by another number now. Only the numbers follow it, so that the place, the
        // history and a saved offset go to the row that is there. Nothing is loaded again: that moves the device.
        if (open == null || openId <= 0 || !ReferenceEquals(_queue.CurrentItem, open)) return;
        var renamed = CurrentVideoPath.Length > 0 && CurrentVideoPath != open.Video.FullPath;
        if (renamed)
        {
            CurrentVideoPath = open.Video.FullPath;
            _pathMoved = true;
        }
        if (open.Video.Id == openId && !renamed && (!ofThePair || open.Script?.FullPath == CurrentScriptPath)) return;
        _currentMediaFileId = OverrideControls.CurrentVideoId = open.Video.Id;
        if (!ofThePair || open.Script is not { } script) return;
        if (CurrentScriptPath != script.FullPath) _pathMoved = true;
        _currentScriptFileId = OverrideControls.CurrentScriptId = script.Id;
        CurrentScriptPath = script.FullPath;
    }

    internal async Task OpenVideoFileAsync(string videoPath, string? chosenScript = null)
    {
        var (stops, load) = (_coordinator.StopCount, _loadVersion);
        QueueItem item;
        _videoLookups++; // counts as opening: Escape, Stop and a pause must act on it
        _lookup = (stops, load);
        try { item = await LookUpVideoAsync(videoPath); }
        finally { _videoLookups--; }
        // Stopped, or another video chosen, while a slow drive looked for the file.
        if (_coordinator.StopCount != stops || _loadVersion != load) return;
        // A script that was dropped with the video goes before the one that is beside it or in the library.
        if (chosenScript != null && !Core.Services.LibraryIndexer.PathComparer.Equals(item.Script?.FullPath, chosenScript))
            item.Script = new MediaItem { FullPath = chosenScript, Filename = Path.GetFileName(chosenScript), Extension = ".funscript", IsScript = true };
        OverrideControls.ApplyPlaylistPreset(null);
        _queue.Clear();
        if (!IsVideoVisible) LoadNextItemPaused = true; // left for another page: nothing starts unseen
        _queue.Enqueue([item]);
        _queue.JumpTo(0);
    }

    private int _videoLookups;
    private (int Stops, int Load) _lookup; // the newest one; a stop or another load makes its result useless
    private int _switching;                // the load that has not named its video yet

    /// <summary>Another video is on its way, and the open one is still named as the current one.</summary>
    private bool NextVideoIsComing => (_videoLookups > 0 && _lookup == (_coordinator.StopCount, _loadVersion))
        || (IsLoading && _switching == _loadVersion);
    private bool _loadFailed;
    private bool _pathMoved; // the open video or its script has another path than the one that was loaded

    private async Task<QueueItem> LookUpVideoAsync(string videoPath)
    {
        // Try to auto-find a paired .funscript
        var baseName = Path.Combine(Path.GetDirectoryName(videoPath) ?? "", Path.GetFileNameWithoutExtension(videoPath));
        var scriptPath = await Task.Run(() => new[] { baseName + ".funscript", videoPath + ".funscript" }.FirstOrDefault(File.Exists));

        // What the library knows of it: the script that the user chose, the offset and the place.
        return await FindInLibraryAsync(videoPath, hasScriptBeside: scriptPath != null) ?? new QueueItem
        {
            Video = new MediaItem
            {
                FullPath  = videoPath,
                Filename  = Path.GetFileName(videoPath),
                Extension = Path.GetExtension(videoPath),
            },
            Script = scriptPath == null ? null : new MediaItem
            {
                FullPath  = scriptPath,
                Filename  = Path.GetFileName(scriptPath),
                Extension = ".funscript",
                IsScript  = true,
            },
        };
    }

    private async Task<QueueItem?> FindInLibraryAsync(string videoPath, bool hasScriptBeside)
    {
        try
        {
            if (await Task.Run(() => _mediaFileRepo.GetByPathAsync(videoPath)) is not { IsScript: false } video) return null;
            var pair = _pairingRepo == null ? null : await Task.Run(() => _pairingRepo.GetForVideoAsync(video.Id));
            var script = pair == null ? null : await _mediaFileRepo.GetByIdAsync(pair.ScriptFileId);
            // A script beside it that the library has not seen yet: it plays as a file of its own, with that script.
            return script == null && hasScriptBeside ? null : new QueueItem { Video = video, Script = script };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Library lookup failed for the opened video");
            return null;
        }
    }

    [RelayCommand]
    private async Task OpenVideo(Window window)
    {
        try
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open Video File",
                FileTypeFilter =
                [
                    new FilePickerFileType("Video Files") { Patterns = [.. Core.Services.LibraryIndexer.VideoTypes.Select(type => "*" + type)] },
                    new FilePickerFileType("All Files") { Patterns = ["*"] }
                ],
                AllowMultiple = false
            });

            if (files.Count > 0) await OpenDroppedVideoAsync(files[0].Path.LocalPath);
        }
        catch (Exception ex)
        {
            ShowError(ex, "Failed to open video");
        }
    }

    /// <summary>A video that the user chose with Open Video, or dropped on the window.</summary>
    internal async Task OpenDroppedVideoAsync(string path, string? scriptPath = null)
    {
        try
        {
            ClearMediaError();
            await OpenVideoFileAsync(path, scriptPath);
        }
        catch (Exception ex)
        {
            ShowError(ex, "Failed to open video");
        }
    }

    internal async Task UseDroppedScriptAsync(string path)
    {
        try { await UseScriptAsync(path); }
        catch (Exception ex) { ShowError(ex, "Failed to open script"); }
    }

    [RelayCommand]
    private async Task OpenScript(Window window)
    {
        try
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open Funscript File",
                FileTypeFilter =
                [
                    new FilePickerFileType("Funscript Files") { Patterns = ["*.funscript"] },
                    new FilePickerFileType("All Files") { Patterns = ["*"] }
                ],
                AllowMultiple = false
            });

            if (files.Count > 0)
            {
                await UseScriptAsync(files[0].Path.LocalPath);
            }
        }
        catch (Exception ex)
        {
            ShowError(ex, "Failed to open script");
        }
    }

    /// <summary>Uses another script for the open video, which goes on where it was.</summary>
    internal async Task UseScriptAsync(string scriptPath)
    {
        _scriptsOpening++;
        try { await UseScriptCoreAsync(scriptPath); }
        finally { _scriptsOpening--; }
    }

    private int _scriptsOpening;

    /// <summary>A pattern that starts now would leave the video half opened.</summary>
    public bool IsOpeningVideoOrScript => IsLoading || _scriptsOpening > 0 || _videoLookups > 0;

    /// <summary>
    /// Connect on a page that hides the video: a device that connects would join it unseen. So the video is paused
    /// first, also one that is still opening. Not beside a connect that runs, which would lose its connection.
    /// </summary>
    public async Task ConnectBehindPageAsync(IPlaybackCoordinator coordinator)
    {
        // As for sleep: also a play that is only asked for yet, and what would start by itself later.
        await coordinator.PauseForSleepAsync(IsOpeningVideoOrScript);
        if (!ConnectDeviceCommand.IsRunning) await ConnectDeviceCommand.ExecuteAsync(null);
    }

    private async Task UseScriptCoreAsync(string scriptPath)
    {
        // The script would go to the video that is being left.
        if (NextVideoIsComing)
        {
            ErrorText = "The video is still opening. Choose the script again when it is open.";
            return;
        }
        if (string.IsNullOrEmpty(CurrentVideoPath))
        {
            ErrorText = "Open a video first, then its script.";
            return;
        }
        ClearMediaError();
        if (_opening is { } opening) // still busy: open it again with this script, for the saved position and the start
        {
            LoadNextItemPaused = opening.Paused || _coordinator.StopCount != opening.Stops;
            LoadNextItemOnlyIfSeen = opening.OnlyIfSeen;
            await LoadAndPlayItem(new QueueItem
            {
                Video = opening.Item.Video,
                Script = new MediaItem { FullPath = scriptPath, Filename = Path.GetFileName(scriptPath), Extension = ".funscript", IsScript = true },
            });
            return;
        }
        var load = _loadVersion;
        var playing = IsVideoPlaying;
        var stops = _coordinator.StopCount;
        var positionMs = PlaceInVideoMs;
        IsScriptUnreadable = false;
        CurrentScriptPath = scriptPath;
        // "Save to video" and the offset belong to the pair, and this can be another script.
        var pair = _queue.CurrentItem is { } current ? ScriptInUse(current) : null;
        _currentScriptFileId = OverrideControls.CurrentScriptId = pair?.Id ?? 0;
        await ApplyUsualOffsetAsync();
        if (load != _loadVersion) return;
        var paused = _coordinator.StopCount != stops && _coordinator.State == PlaybackState.Paused; // the load ends that state
        try { await _dispatcher.SendAsync(new LoadMediaCommand(CurrentVideoPath, scriptPath)); }
        catch when (load == _loadVersion)
        {
            ForgetScriptAndTracks();
            throw;
        }
        if (load != _loadVersion || _coordinator.IsPatternMode) return; // a pattern was started meanwhile
        RefreshTracks(); // the load chose the usual audio and subtitles again
        CurrentScript = _coordinator.CurrentScript;
        IsScriptUnreadable = CurrentScript == null;
        // Stopped meanwhile: stay at the start. Paused meanwhile: go back to the place, but do not play.
        if (_coordinator.StopCount != stops && !paused && _coordinator.State != PlaybackState.Paused) return;
        if (positionMs > 0) await _dispatcher.SendAsync(new SeekCommand(positionMs));
        if (!playing || load != _loadVersion || _coordinator.StopCount != stops) return;
        await _dispatcher.SendAsync(new PlayPauseCommand(false));
    }

    /// <summary>Set by the main window: opens the place where the connection key is entered.</summary>
    public Action? OnConnectionKeyMissing { get; set; }

    [RelayCommand]
    private async Task ConnectDevice()
    {
        try
        {
            // Load connection key from saved settings
            var savedKey = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.ConnectionKey));
            if (string.IsNullOrWhiteSpace(savedKey))
            {
                OnConnectionKeyMissing?.Invoke();
                return;
            }

            // Load and apply protocol setting
            var savedProtocol = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.HandyProtocol));
            if (savedProtocol == ProtocolNames.HSSP)
                _handyClient.SetProtocol(HandyProtocol.HSSP);
            else
                _handyClient.SetProtocol(HandyProtocol.HDSP);

            _handyClient.SetConnectionKey(savedKey.Trim());
            await _dispatcher.SendAsync(new ConnectDeviceCommand());
        }
        catch (Exception ex)
        {
            ShowError(ex, "Connection failed");
        }
        finally
        {
            // A failed connect can leave a reconnect running that the user must be able to end.
            CanDisconnect = _coordinator.DeviceState is DeviceConnectionState.Connected or DeviceConnectionState.Connecting;
        }
    }

    [RelayCommand]
    private async Task DisconnectDevice()
    {
        try
        {
            await _dispatcher.SendAsync(new DisconnectDeviceCommand());
        }
        catch (Exception ex)
        {
            ShowError(ex, "Disconnect failed");
        }
    }

    [RelayCommand]
    private void DismissError()
    {
        if (IsStopWarningShown) _isStopWarningDismissed = true;
        IsStopWarningShown = false;
        _deviceProblem = null;
        ErrorText = string.Empty;
    }

    private int _seekNumber;      // only the newest seek may move the seek bar and end the seeking
    private long? _stepTarget;    // where the running step goes: the next quick step starts there
    private long _stepAt;

    public void OnSeekStarted()
    {
        _stepTarget = null;
        BeginSeeking();
    }

    private int BeginSeeking()
    {
        _seekDelayCts?.Cancel(); // the end of an earlier seek must not end this one
        if (!_isSeeking && !_seekedInPattern) _placeInVideo = (long)SeekPosition;
        _isSeeking = true;
        return ++_seekNumber;
    }

    public void OnSeekPreview(double value)
    {
        SeekPreviewText = FormatTimeShort((long)value);
    }

    public async Task OnSeekCompleted(double value)
    {
        SeekPreviewText = "";
        _stepTarget = null;
        var seek = BeginSeeking();
        try
        {
            await _dispatcher.SendAsync(new SeekCommand((long)value));
        }
        catch (Exception ex)
        {
            ShowError(ex, "Seek failed");
        }

        if (seek != _seekNumber) return; // the user is already busy with another one

        // Set position explicitly after seek — stale TimeChanged events from
        // ResumeSeekPause's brief resume may have overwritten SeekPosition.
        SeekPosition = value;
        TimeDisplay = FormatTime((long)value, (long)SeekMaximum); // paused, no position follows that would show it
        _seekedInPattern = _coordinator.IsPatternMode;
        // Keep _isSeeking true briefly to absorb remaining queued Posts.
        // Cancel previous delay if a new seek arrives before it completes.
        await EndSeekingAsync(150);
    }

    /// <summary>The time follows the video again after the delay, counted from the last seek.</summary>
    private async Task EndSeekingAsync(int delayMs)
    {
        _seekDelayCts?.Cancel();
        _seekDelayCts?.Dispose();
        var cts = _seekDelayCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(delayMs, cts.Token);
            _isSeeking = false;
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The mouse was taken away during a seek, for example by another window: no seek.</summary>
    public void OnSeekCancelled()
    {
        SeekPreviewText = "";
        _isSeeking = false;
    }

    public void UpdateSaveLastPosition(bool enabled) => _saveLastPosition = enabled;

    partial void OnVolumeChanged(double value)
    {
        if (_mpvAdapter != null)
            _mpvAdapter.Volume = value;
        if (_volumeRestored) _ = SaveVolumeSoonAsync();
    }

    private bool _volumeRestored;
    private bool _volumeUnsaved;
    private int _volumeChanges;

    /// <summary>Every start set the volume back to 80%.</summary>
    private async Task RestoreVolumeAsync()
    {
        var before = Volume;
        try
        {
            var saved = await Task.Run(() => _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.Volume)));
            // The user can be faster than this. Below 0: muted, and that was the level before.
            if (Volume == before && double.TryParse(saved, CultureInfo.InvariantCulture, out var volume) && Math.Abs(volume) <= 1)
            {
                if (volume <= 0) _preMuteVolume = -volume;
                Volume = Math.Max(0, volume);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "The volume of last time could not be read"); }
        _volumeRestored = true;
    }

    private async Task SaveVolumeSoonAsync()
    {
        _volumeUnsaved = true;
        var change = ++_volumeChanges;
        await Task.Delay(500); // a slider gives many values
        if (change == _volumeChanges) await SaveVolumeAsync();
    }

    /// <summary>Saves a change that still waits. Also called when the app closes.</summary>
    internal async Task SaveVolumeAsync()
    {
        if (!_volumeUnsaved) return;
        _volumeUnsaved = false;
        var level = Volume > 0 ? Volume : -_preMuteVolume;
        var save = new SaveSettingCommand(SettingKeys.Volume, level.ToString("0.###", CultureInfo.InvariantCulture));
        // Not on the thread of the window: a scan can hold the database, and Emergency Stop must work meanwhile.
        try { await Task.Run(() => _dispatcher.SendAsync(save)).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "The volume could not be saved"); }
    }

    private async Task PrepareNextQueueItemAsync()
    {
        try
        {
            var nextIndex = _queue.CurrentIndex + 1;
            if (nextIndex < 0 || nextIndex >= _queue.Items.Count) return;
            var nextItem = _queue.Items[nextIndex];
            var scriptPath = nextItem.Script?.FullPath;
            await _coordinator.PrepareNextAsync(scriptPath);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Pre-parse next queue item failed — not critical");
        }
    }

    /// <summary>False while a pattern runs: that has its own clock and script.</summary>
    public bool IsVideoPlaying => _coordinator.State is PlaybackState.Playing or PlaybackState.Buffering
        && CurrentVideoPath.Length > 0 && ReferenceEquals(_coordinator.CurrentScript, CurrentScript);

    /// <summary>The next queue item is loaded but waits for Play. Used when the last session was not playing.</summary>
    public bool LoadNextItemPaused { get; set; }

    /// <summary>Set for the video of last time, which starts by itself: not when another page hides it once it is loaded.</summary>
    internal bool LoadNextItemOnlyIfSeen { get; set; }
    private string? _skipped; // a missing file that was left out, to be named once the next one is there

    private (QueueItem Item, bool Paused, int Stops, bool OnlyIfSeen)? _opening;

    private int _loading;

    /// <summary>A video is being opened and can start by itself in a moment, so Emergency Stop has something to stop.</summary>
    public bool IsLoading => _loading > 0;

    private async Task LoadAndPlayItem(QueueItem item)
    {
        _loading++;
        try { await LoadAndPlayItemCore(item); }
        finally { _loading--; }
    }

    private async Task LoadAndPlayItemCore(QueueItem item)
    {
        _opening = null;
        var load = ++_loadVersion;
        _switching = load;
        var stops = _coordinator.StopCount;
        var paused = LoadNextItemPaused;
        LoadNextItemPaused = false;
        var onlyIfSeen = LoadNextItemOnlyIfSeen;
        LoadNextItemOnlyIfSeen = false;

        // The track that is left: position and history belong to it, not to the new one.
        // Natural completion is already handled in MediaEnded (which also clears last_position_ms).
        var leftId = _mediaJustEnded ? 0 : _currentMediaFileId;
        // Repeat: a position that was saved just before the end can still be there, and it belongs to the last time.
        var fromTheStart = _mediaJustEnded && item.Video.Id == _currentMediaFileId;
        var leftPositionMs = PlaceInVideoMs;
        var leftPlayedMs = TakePlayedMs();
        _mediaJustEnded = false;
        _currentMediaFileId = 0; // set again once the new video is loaded
        SeekPosition = 0;
        _seekedInPattern = false;
        _stepTarget = null;

        // Clear A-B loop, speed, equalizer, and per-video flags when loading a new track
        LoopStartMs = null;
        LoopEndMs = null;
        PlaybackSpeed = 1.0;
        Brightness = Contrast = Saturation = Gamma = Hue = 0;
        _nextPrepared = false;
        _watchedMarked = false;

        // Read settings once per file load and cache them
        _saveLastPosition = (await _dispatcher.QueryAsync(
            new GetSettingQuery(SettingKeys.SaveLastPosition))) == "true";
        if (leftId > 0)
        {
            if (_saveLastPosition)
                await SavePositionAsync(leftId, leftPositionMs);
            await RecordPlaybackHistoryAsync(leftId, leftPlayedMs);
        }
        var wtStr = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.WatchedThresholdPercent));
        if (int.TryParse(wtStr, out var wtVal) && wtVal >= 10 && wtVal <= 100) _watchedThreshold = wtVal / 100.0;
        var gpStr = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.GaplessPrepareSeconds));
        if (int.TryParse(gpStr, out var gpVal) && gpVal > 0) _gaplessPrepareMs = gpVal * 1000;

        if (load != _loadVersion) return;

        await UsePairOfNowAsync(item);
        if (load != _loadVersion) return;
        _currentScriptFileId = item.Script?.Id ?? 0;
        _lastSavedPositionMs = 0;

        // Update override controls with current pairing for per-video offset saving
        OverrideControls.CurrentVideoId = item.Video.Id;
        OverrideControls.CurrentScriptId = item.Script?.Id ?? 0;

        // Apply this pairing's saved offset, or reset to the default/auto offset so a
        // previous video's offset never bleeds into the next one.
        await ApplyPairingOffsetAsync(item);
        if (load != _loadVersion) return;

        IsScriptUnreadable = false;
        CurrentVideoPath = item.Video.FullPath;
        _switching = 0;
        CurrentScriptPath = item.Script?.FullPath ?? string.Empty;
        ClearMediaError();
        _opening = (item, paused, stops, onlyIfSeen);
        _loadFailed = false;
        _pathMoved = false;
        try
        {
            await _dispatcher.SendAsync(new LoadMediaCommand(
                CurrentVideoPath, string.IsNullOrEmpty(CurrentScriptPath) ? null : CurrentScriptPath));
        }
        catch when (load == _loadVersion)
        {
            _loadFailed = true;
            ForgetScriptAndTracks();
            SeekMaximum = 100; // the length of the video before would stay
            TimeDisplay = "00:00 / 00:00";
            throw;
        }
        finally
        {
            if (load == _loadVersion) _opening = null;
        }
        if (IsOvertaken()) return;

        // Update heatmap with loaded script (direct assignment — already on UI thread)
        CurrentScript = _coordinator.CurrentScript;
        IsScriptUnreadable = CurrentScript == null && CurrentScriptPath.Length > 0;
        if (CurrentScript == null)
            _logger.LogWarning("No funscript loaded for {Path} — heatmap will be empty", CurrentScriptPath);
        else
            _logger.LogInformation("Heatmap loaded with {Count} actions", CurrentScript.Actions.Count);

        // Refresh audio/subtitle track list for the newly loaded file.
        // Called immediately (tracks should be available after PLAYBACK_RESTART) and
        // again after a short delay as a safety net for slow demuxers.
        RefreshTracks();
        _ = Task.Run(async () =>
        {
            await Task.Delay(400);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { if (load == _loadVersion) RefreshTracks(); });
        });

        var resumePos = await GetResumePositionAsync(item);
        if (IsOvertaken()) return;

        // LoadAsync always ends paused at the first frame.
        // Seek to resume position if setting is on and position is available (while still paused), then start playing.
        if (_saveLastPosition && resumePos is { } place && !fromTheStart)
        {
            await _dispatcher.SendAsync(new SeekCommand(place));
            if (IsOvertaken()) return;
            SeekPosition = place;
        }
        // From the video itself: the coordinator gives the length of a pattern when one was started meanwhile.
        if (item.Video.Id > 0 && _mpvAdapter.DurationMs is > 0 and var length && item.Video.DurationMs != length)
        {
            QueuePanel.SetDuration(item.Video.Id, length);
            _ = SaveDurationAsync(item.Video, length);
        }
        // Only now: closing the app before the resume position is reached must not save 0 over it.
        _currentMediaFileId = item.Video.Id;

        // Another track was chosen, or stop or emergency stop was pressed, while this one was loading.
        if (paused || load != _loadVersion || _coordinator.StopCount != stops || onlyIfSeen && !IsVideoVisible) return;
        await _dispatcher.SendAsync(new PlayPauseCommand(false));

        // By another video, or by a pattern: that one is not moved to the place of this video.
        bool IsOvertaken() => load != _loadVersion || _coordinator.IsPatternMode;
    }

    /// <summary>
    /// Applies the saved per-pairing offset for the loaded item (pairing must match the
    /// item's script). With no saved offset — or 0 — resets to the default offset, or the
    /// RTT-based auto offset, so the previous video's offset never carries over.
    /// </summary>
    internal Task ApplyPairingOffsetAsync(QueueItem item) =>
        ApplyPairingOffsetAsync(item, item.Script);

    /// <summary>
    /// The queue can be older than the library: the user or a scan can have chosen another script meanwhile, or moved a file.
    /// </summary>
    private async Task UsePairOfNowAsync(QueueItem item)
    {
        if (_pairingRepo == null || item.Video.Id <= 0 || item.Script is { Id: <= 0 }) return; // a script the user opened stays
        try
        {
            var video = await _mediaFileRepo.GetByIdAsync(item.Video.Id);
            var isInLibrary = video is { IsScript: false, MissingSince: null };
            if (isInLibrary) item.Video.FullPath = video!.FullPath;
            else if (await _mediaFileRepo.FindMovedAsync(item.Video) is { } moved) item.Video = moved; // "Relocate" made one of the two
            if (await _pairingRepo.GetForVideoAsync(item.Video.Id) is not { } pairing)
            {
                if (isInLibrary) item.Script = null; // for example, its folder was removed from the library
            }
            else if (await _mediaFileRepo.GetByIdAsync(pairing.ScriptFileId) is { IsScript: true } script)
                item.Script = script;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to look up the script of video {VideoId}", item.Video.Id);
        }
    }

    /// <param name="newDefault">A default offset that was just chosen: its write can still be on its way.</param>
    private async Task ApplyPairingOffsetAsync(QueueItem item, MediaItem? script, int? newDefault = null)
    {
        try
        {
            if (_pairingRepo != null && script != null)
            {
                var pairing = await _pairingRepo.GetForVideoAsync(item.Video.Id);
                if (_queue.CurrentItem is { } now && now.Video != item.Video) return; // another video started: it has its own
                if (pairing != null && pairing.ScriptFileId == script.Id && pairing.OffsetMs != 0)
                {
                    ApplyOffset(pairing.OffsetMs, pinned: true);
                    _logger.LogInformation("Applied saved pairing offset {Offset}ms for video {VideoId}",
                        pairing.OffsetMs, item.Video.Id);
                    return;
                }
            }

            // A chosen preset comes next, also one that belongs to the playlist.
            if (OverrideControls.SelectedPreset is { OffsetMs: not 0 } preset)
            {
                ApplyOffset(preset.OffsetMs, pinned: true);
                return;
            }

            // No saved offset for this pairing — fall back to default, then auto (RTT/2).
            if (newDefault is { } chosen) ApplyDefaultOffset(chosen);
            else await ApplySavedDefaultOffsetAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply pairing offset for video {VideoId}", item.Video.Id);
        }
    }

    private async Task ApplySavedDefaultOffsetAsync()
    {
        var savedOffset = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.DefaultOffsetMs));
        ApplyDefaultOffset(int.TryParse(savedOffset, out var offset) ? offset : 0);
    }

    /// <summary>A video that cannot be opened must not show the ones of the video before.</summary>
    private void ForgetScriptAndTracks()
    {
        CurrentScript = null;
        FillTracks([]);
    }

    private Task ApplyUsualOffsetAsync() =>
        _queue.CurrentItem is { } item ? ApplyPairingOffsetAsync(item, ScriptInUse(item)) : ApplySavedDefaultOffsetAsync();

    /// <summary>Null when the user opened another script for this video: its offset is not the one of the pair.</summary>
    private MediaItem? ScriptInUse(QueueItem item) => CurrentScriptPath.Length == 0 || item.Script?.FullPath == CurrentScriptPath ? item.Script : null;

    /// <summary>Returns the time played since the last call, without pauses.</summary>
    private long TakePlayedMs()
    {
        lock (_playTime)
        {
            var playedMs = _playTime.ElapsedMilliseconds;
            if (_playTime.IsRunning) _playTime.Restart();
            else _playTime.Reset();
            return playedMs;
        }
    }

    private async Task RecordPlaybackHistoryAsync(int mediaFileId, long durationMs)
    {
        try
        {
            if (durationMs > 5000) // Only record if played more than 5 seconds
                await _historyRepo.RecordAsync(mediaFileId, durationMs);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record playback history");
        }
    }

    /// <summary>
    /// Saves position and watch time of the current video when the app closes. Call it on the UI thread before
    /// playback stops: stopping goes back to 0, and that position must not be saved.
    /// </summary>
    public Task SaveProgressAsync()
    {
        var id = _mediaJustEnded ? 0 : _currentMediaFileId;
        var positionMs = PlaceInVideoMs;
        var playedMs = TakePlayedMs();
        _currentMediaFileId = 0;
        if (id <= 0) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            if (_saveLastPosition) await SavePositionAsync(id, positionMs);
            await RecordPlaybackHistoryAsync(id, playedMs);
        });
    }

    private async Task SavePositionAsync(int mediaFileId, long? positionMs)
    {
        // Stop and a pattern send the video back to its start: the place where the user was stays saved.
        if (positionMs < 1000) return;
        try
        {
            await _mediaFileRepo.SaveLastPositionAsync(mediaFileId, positionMs);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save playback position");
        }
    }

    internal static string CouldNotConnectText(HandyConnectProblem problem) => problem switch
    {
        HandyConnectProblem.NoInternet => "Could not connect: the Handy server gives no answer. Check your internet connection.",
        HandyConnectProblem.TooManyRequests => "Could not connect: too many requests in a short time. Wait a minute, then click Connect again.",
        HandyConnectProblem.ServerProblem => "Could not connect: the Handy server has a problem. Your key can be right. Try again in a few minutes.",
        _ => "Could not connect. Check the key, and that the Handy is on and online.",
    };
    internal const string ConnectionLostText = "The connection with the Handy was lost. The app keeps trying; click Connect to try now.";
    internal const string ScriptNotOnDeviceText =
        "The Handy did not take or start the script, so it does not move. Check your internet connection. HandyPlayer tries again while the video plays.";
    internal const string ScriptRefusedText =
        "The Handy stopped following the script, for example after a restart or its mode button. Pause and play to start it again.";
    private string? ScriptProblemText => _coordinator.ScriptSetupFailed ? ScriptNotOnDeviceText
        : _handyClient.IsScriptRefused ? ScriptRefusedText : null;
    private string? _deviceProblem;

    /// <summary>For another video or script. A lost connection stays lost, so that message stays.</summary>
    private void ClearMediaError() => ErrorText = _coordinator.DeviceState == DeviceConnectionState.Error
        ? _deviceProblem ?? string.Empty
        : ScriptSettingsWarning; // a load must not take it away

    private string ScriptSettingsWarning => OverrideControls.NotSaved ? ScriptSettingsNotSaved
        : OverrideControls.RestoreFailed ? ScriptSettingsNotRead : string.Empty;

    private const string ScriptSettingsNotSaved =
        "The range and speed limit could not be saved. After a restart the older ones are used: check them under Script.";

    private const string ScriptSettingsNotRead =
        "The range and speed limit of the last time could not be read. Check them under Script before you play. Changes may not be kept after a restart.";

    /// <summary>Shows what is wrong with the device, and removes the text by itself when it is solved.</summary>
    private void ShowDeviceProblem(string? text)
    {
        if (text != null) ErrorText = text;
        else if (_deviceProblem != null && ErrorText == _deviceProblem)
            ErrorText = ScriptSettingsWarning;
        _deviceProblem = text;
    }

    private async Task SaveDurationAsync(MediaItem video, long durationMs)
    {
        try { await _mediaFileRepo.SaveDurationAsync(video.Id, video.FileSize, durationMs); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to save the length of video {Id}", video.Id); }
    }

    /// <summary>Without them the device uses its whole range at any speed, so the user must know.</summary>
    private async Task WarnWhenScriptSettingsWereNotReadAsync()
    {
        await OverrideControls.SettingsRestored;
        if (OverrideControls.RestoreFailed)
            ErrorText = ScriptSettingsNotRead;
    }

    private void ShowError(Exception ex, string context)
    {
        _logger.LogError(ex, context);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ErrorText = $"{context}: {ex.Message}";
            StatusText = context;
        });
    }

    // Every click counts, also while a slow video still seeks
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SeekForward() => HandleSeekForward();

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SeekBackward() => HandleSeekBackward();

    // Keyboard shortcut handlers
    public Task HandleSeekForward()
    {
        var duration = _coordinator.DurationMs;
        if (duration <= 0) return Task.CompletedTask; // after a stop: Play goes on at its place, and that must not become 0
        return SeekStepAsync(from => Math.Min(from + _seekStepMs, Math.Max(0, duration - Math.Min(500, duration))));
    }

    public Task HandleSeekBackward() => _coordinator.DurationMs <= 0 ? Task.CompletedTask // as forward
        : SeekStepAsync(from => Math.Max(0, from - _seekStepMs));

    private async Task SeekStepAsync(Func<long, long> step)
    {
        // From the target only while the video is not there yet. The step itself can take longer: it waits for the device.
        var now = _coordinator.CurrentPositionMs;
        var arrived = _stepTarget is not { } goal || (now >= goal && now < goal + _seekStepMs / 2) || Environment.TickCount64 - _stepAt > 3000;
        var target = step(arrived ? now : _stepTarget!.Value);
        var seek = BeginSeeking();
        _stepTarget = target;
        _stepAt = Environment.TickCount64;
        SeekPosition = target;
        _seekedInPattern = _coordinator.IsPatternMode;
        TimeDisplay = FormatTime(target, _coordinator.DurationMs);
        try { await _dispatcher.SendAsync(new SeekCommand(target)); }
        finally
        {
            if (seek == _seekNumber)
            {
                _stepTarget = null;
                // Keep _isSeeking true briefly: stale position events can still come after the seek
                _ = EndSeekingAsync(500);
            }
        }
    }

    public void HandleNudgeOffsetPlus() => NudgeOffset("10");
    public void HandleNudgeOffsetMinus() => NudgeOffset("-10");

    /// <summary>What a key just changed. Shown for a moment, because Script settings can be closed.</summary>
    [ObservableProperty] private string _keyMessage = "";
    private int _keyMessages;

    private async void NudgeOffset(string amount)
    {
        OverrideControls.NudgeOffsetCommand.Execute(amount);
        var offset = OverrideControls.OffsetMs;
        KeyMessage = $"Offset {offset:+0;-0;0} ms{(Math.Abs(offset) == 500 ? " (the limit)" : "")}";
        var shown = ++_keyMessages;
        await Task.Delay(3000);
        if (shown == _keyMessages) KeyMessage = "";
    }

    // A-B Loop
    [RelayCommand]
    private void SetLoopA()
    {
        LoopStartMs = (long)SeekPosition;
        // If B is set and A is now after B, clear B
        if (LoopEndMs.HasValue && LoopStartMs >= LoopEndMs)
            LoopEndMs = null;
        _logger.LogInformation("Loop A set at {Ms}ms", LoopStartMs);
    }

    [RelayCommand]
    private void SetLoopB()
    {
        if (!LoopStartMs.HasValue)
        {
            // Set A first if not set
            LoopStartMs = 0;
        }
        LoopEndMs = (long)SeekPosition;
        // A loop needs two different points
        if (LoopEndMs == LoopStartMs)
        {
            LoopEndMs = null;
            return;
        }
        // If B is before A, swap
        if (LoopEndMs < LoopStartMs)
        {
            (LoopStartMs, LoopEndMs) = (LoopEndMs, LoopStartMs);
        }
        _logger.LogInformation("Loop B set at {Ms}ms, looping {Start}-{End}", LoopEndMs, LoopStartMs, LoopEndMs);
    }

    [RelayCommand]
    private void ClearLoop()
    {
        LoopStartMs = null;
        LoopEndMs = null;
        _logger.LogInformation("Loop cleared");
    }

    public void ToggleOverridePanel() => OverrideControls.TogglePanelCommand.Execute(null);

    private double _preMuteVolume;

    /// <summary>The volume cap changed: move the slider so the video stays as loud as it was.</summary>
    public void RescaleVolume(double factor)
    {
        _preMuteVolume = Math.Min(1.0, _preMuteVolume * factor);
        Volume = Math.Min(1.0, Volume * factor);
        if (_volumeRestored && Volume == 0) _ = SaveVolumeSoonAsync(); // muted: only the level before changed
    }

    public void HandleVolumeUp() => Volume = Math.Min(1.0, Volume + 0.05);
    public void HandleVolumeDown() => Volume = Math.Max(0.0, Volume - 0.05);
    public void HandleToggleMute()
    {
        if (Volume > 0)
        {
            _preMuteVolume = Volume;
            Volume = 0;
        }
        else
        {
            Volume = _preMuteVolume > 0 ? _preMuteVolume : 0.5;
        }
    }

    private static string FormatTime(long posMs, long durMs)
    {
        var pos = TimeSpan.FromMilliseconds(Math.Max(0, posMs));
        var dur = TimeSpan.FromMilliseconds(Math.Max(0, durMs));
        if (dur.TotalHours >= 1)
            return $"{(int)pos.TotalHours}:{pos.Minutes:D2}:{pos.Seconds:D2} / {(int)dur.TotalHours}:{dur.Minutes:D2}:{dur.Seconds:D2}";
        return $"{pos.Minutes:D2}:{pos.Seconds:D2} / {dur.Minutes:D2}:{dur.Seconds:D2}";
    }

    private static string FormatTimeShort(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    /// <summary>Fire-and-forget with exception logging — prevents unobserved task exceptions.</summary>
    private void SafeFireAndForget(Task task, [System.Runtime.CompilerServices.CallerMemberName] string? caller = null)
    {
        task.ContinueWith(t =>
            _logger.LogWarning(t.Exception, "Fire-and-forget failed in {Caller}", caller),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private static double InterpolateScriptPosition(long posMs, FunscriptDocument script)
        => HandyPlaylistPlayer.Core.Services.FunscriptInterpolator.GetNormalizedPosition(posMs, script.Actions);
}
