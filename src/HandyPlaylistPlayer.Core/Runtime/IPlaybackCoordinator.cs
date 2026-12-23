using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Runtime;

public interface IPlaybackCoordinator
{
    PlaybackState State { get; }
    long CurrentPositionMs { get; }
    long DurationMs { get; }
    DeviceConnectionState DeviceState { get; }
    TransformSettings TransformSettings { get; set; }
    bool IsStreamingMode { get; }

    /// <summary>A pattern is loaded, also when it is paused or still on its way to the device.</summary>
    bool IsPatternMode { get; }

    /// <summary>Speed of the video. In streaming mode the moves of the device take that much less or more time.</summary>
    double PlaybackRate { get; set; }
    FunscriptDocument? CurrentScript { get; }

    /// <summary>
    /// The connected device did not take the script, so it stands still while the video plays. It is tried again while
    /// the video plays, and at the next play.
    /// </summary>
    bool ScriptSetupFailed { get; }
    event EventHandler? ScriptSetupFailedChanged;

    /// <summary>
    /// How often the user stopped or paused playback, emergency stops included. Compare it before and after slow
    /// work such as loading, to avoid starting playback the user has cancelled meanwhile.
    /// </summary>
    int StopCount { get; }

    /// <summary>Sends the device to 0, within the speed limit. The next play waits until it is there.</summary>
    Task MoveToBottomAsync();
    void DeviceMovesElsewhere();

    event EventHandler<PlaybackState> PlaybackStateChanged;
    event EventHandler<long> PositionChanged;
    event EventHandler<DeviceConnectionState> DeviceStateChanged;
    event EventHandler? MediaEnded;
    /// <summary>The video broke off; the text is the reason. Play opens it again at the same place.</summary>
    event EventHandler<string>? MediaFailed;

    Task LoadAsync(string videoPath, string? scriptPath, CancellationToken ct = default);
    /// <summary>The loaded video was taken away: Play does nothing until another one is loaded. A pattern goes on.</summary>
    void ForgetVideo();

    /// <summary>
    /// Pre-parse and pre-upload the next script in the background.
    /// Safe to call during active playback — does not touch current playback state.
    /// </summary>
    Task PrepareNextAsync(string? scriptPath, CancellationToken ct = default);
    Task LoadPatternAsync(FunscriptDocument pattern, CancellationToken ct = default);
    /// <param name="onlyThis">Play only when this script is still the loaded one, and not a video that was opened since.</param>
    Task PlayAsync(FunscriptDocument? onlyThis = null);
    Task PauseAsync();
    /// <summary>A pause whose move down is also sent after an emergency stop.</summary>
    Task PauseAndMoveDownAsync();
    /// <summary>Pauses what plays or is about to, and waits until the device has its last move.</summary>
    /// <param name="isBusy">The app opens a video, or something else moves the device.</param>
    Task PauseForSleepAsync(bool isBusy);
    Task StopAsync();
    Task EmergencyStopAsync();
    Task SeekAsync(long positionMs);
    Task ConnectDeviceAsync(CancellationToken ct = default);
    Task DisconnectDeviceAsync();
    void SetDeviceBackend(IDeviceBackend backend);
    void SetMediaPlayer(IMediaPlayer mediaPlayer);
}
