using HandyPlaylistPlayer.Core.Runtime;
using Serilog;

namespace HandyPlaylistPlayer.App;

/// <summary>
/// Closing the app. The device must not go on moving without the app, so stopping it starts first and has its own
/// time: slow saving never shortens it. Every step can fail without holding up the others.
/// </summary>
internal static class AppShutdown
{
    internal static readonly TimeSpan DeviceTime = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan SaveTime = TimeSpan.FromSeconds(2);

    /// <param name="stopMovement">Runs on the calling (UI) thread, before anything else.</param>
    /// <param name="saves">Called on the calling (UI) thread, so they can read the state of the screen.</param>
    public static void Run(IPlaybackCoordinator coordinator, Action stopMovement, IReadOnlyList<Func<Task>> saves, Func<Task> dispose)
    {
        try { stopMovement(); }
        catch (Exception ex) { Log.Warning(ex, "Failed to end the calibration on shutdown"); }

        // Read the position before the emergency stop unloads the video.
        var saving = saves.Select(Start).ToArray();
        // Emergency stop also ends a stroke that is already running and tries when the connection is lost.
        var device = Task.Run(coordinator.EmergencyStopAsync);

        Wait(Task.WhenAll(saving), SaveTime, "save");
        Wait(device, DeviceTime, "stop the device");
        Wait(Task.Run(dispose), SaveTime, "dispose services");
    }

    private static Task Start(Func<Task> save)
    {
        try { return save(); }
        catch (Exception ex) { return Task.FromException(ex); }
    }

    private static void Wait(Task task, TimeSpan time, string what)
    {
        try
        {
            if (!task.Wait(time)) Log.Warning("Shutdown: no time left to {Step}", what);
        }
        catch (Exception ex) { Log.Warning(ex, "Shutdown: failed to {Step}", what); }
    }
}
