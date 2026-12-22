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
    /// <summary>
    /// The rest of the three attempts of a stop, for a device that can still move: with HSSP it goes on without the app.
    /// </summary>
    internal static readonly TimeSpan MoreDeviceTime = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan SaveTime = TimeSpan.FromSeconds(2);

    /// <param name="stopMovement">Runs on the calling (UI) thread, before anything else.</param>
    /// <param name="isStopMissing">The device can still move, because no stop has reached it.</param>
    /// <param name="saves">Called on the calling (UI) thread, so they can read the state of the screen.</param>
    public static void Run(IPlaybackCoordinator coordinator, Action stopMovement, IReadOnlyList<Func<Task>> saves, Func<Task> dispose,
        Func<bool> isStopMissing)
    {
        try { stopMovement(); }
        catch (Exception ex) { Log.Warning(ex, "Failed to end the calibration on shutdown"); }

        // Read the position before the emergency stop unloads the video.
        var saving = saves.Select(Start).ToArray();
        // Emergency stop also ends a stroke that is already running and tries when the connection is lost.
        var device = Task.Run(coordinator.EmergencyStopAsync);

        Wait(Task.WhenAll(saving), SaveTime, "save");
        WaitForTheDevice(device, isStopMissing, DeviceTime, MoreDeviceTime);
        Wait(Task.Run(dispose), SaveTime, "dispose services");
    }

    /// <summary>
    /// The app is about to end by an error. In HSSP the device plays the script by itself, so it would go on alone.
    /// </summary>
    public static void OnCrash(Func<IPlaybackCoordinator> coordinator, object error, Func<bool> isStopMissing)
    {
        try
        {
            Log.Fatal(error as Exception, "HandyPlayer ends by an error: {Error}", error);
            WaitForTheDevice(Task.Run(() => coordinator().EmergencyStopAsync()), isStopMissing, DeviceTime, MoreDeviceTime);
        }
        catch { /* nothing may hold up the end */ }
        Log.CloseAndFlush();
    }

    internal static void WaitForTheDevice(Task stop, Func<bool> isStopMissing, TimeSpan time, TimeSpan more)
    {
        if (!Wait(stop, time, "stop the device") && isStopMissing()) Wait(stop, more, "stop the device that still moves");
    }

    private static Task Start(Func<Task> save)
    {
        try { return save(); }
        catch (Exception ex) { return Task.FromException(ex); }
    }

    /// <summary>False when the task needs more time.</summary>
    private static bool Wait(Task task, TimeSpan time, string what)
    {
        try
        {
            if (task.Wait(time)) return true;
            Log.Warning("Shutdown: no time left to {Step}", what);
            return false;
        }
        catch (Exception ex) { Log.Warning(ex, "Shutdown: failed to {Step}", what); return true; }
    }
}
