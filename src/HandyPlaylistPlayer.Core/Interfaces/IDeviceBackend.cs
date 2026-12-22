using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Interfaces;

public interface IDeviceBackend : IDisposable
{
    string Name { get; }
    bool IsStreamingMode { get; }
    DeviceConnectionState ConnectionState { get; }
    event EventHandler<DeviceConnectionState> ConnectionStateChanged;

    Task<bool> ConnectAsync(CancellationToken ct = default);
    Task DisconnectAsync();

    Task SetupScriptAsync(FunscriptDocument script, CancellationToken ct = default);

    /// <summary>
    /// Pre-upload script to hosting service without configuring the device.
    /// Safe to call during active playback. Default implementation is no-op.
    /// </summary>
    Task PreUploadScriptAsync(FunscriptDocument script, CancellationToken ct = default) => Task.CompletedTask;
    Task StartPlaybackAsync(long startTimeMs, CancellationToken ct = default);
    Task StopPlaybackAsync(CancellationToken ct = default);
    /// <summary>
    /// Another number than before means that a move of <see cref="SendPositionAsync"/> did not arrive, or that its answer
    /// takes too long: nobody knows where the device is.
    /// </summary>
    int LostMoves => 0;
    /// <summary>Waits until every move of <see cref="SendPositionAsync"/> has its answer, but not longer than a second.</summary>
    Task MovesAnsweredAsync() => Task.CompletedTask;
    /// <summary>The last move brings the device to rest: when an older one arrives after it, it is sent again.</summary>
    void LastMoveIsRest() { }
    Task SendPositionAsync(int position, int durationMs, CancellationToken ct = default);
    Task ResyncAsync(long mediaTimeMs, CancellationToken ct = default);

    /// <summary>The offset changed: send the new time soon instead of at the next regular resync.</summary>
    void ResyncSoon() { }

    /// <summary>For a device that plays the script by itself: how fast the script must run.</summary>
    Task SetPlaybackRateAsync(double rate) => Task.CompletedTask;
    Task EmergencyStopAsync();
}
