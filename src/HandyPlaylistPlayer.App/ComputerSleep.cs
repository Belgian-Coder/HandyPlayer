using System.Runtime.InteropServices;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using Serilog;

namespace HandyPlaylistPlayer.App;

/// <summary>
/// In HSSP the device plays the script by itself. When the lid of a laptop is closed the video stops, and the device
/// would go on alone: this pauses both just before the computer sleeps. On macOS it also keeps the screen on during a
/// video, because mpv does not draw the window there and so does not do that itself.
/// </summary>
public sealed class ComputerSleep : IDisposable
{
    // Windows gives a program two seconds; macOS half a minute.
    private static readonly TimeSpan PauseTime = OperatingSystem.IsWindows() ? TimeSpan.FromSeconds(1.8) : TimeSpan.FromSeconds(10);

    private readonly IPlaybackCoordinator _coordinator;
    private readonly Func<bool> _isDeviceMoving;
    private readonly Lock _lock = new();
    private WindowsCallback? _windowsCallback; // Windows keeps only a pointer to them
    private MacCallback? _macCallback;
    private IntPtr _registration;
    private uint _macPort;
    private uint _screenOn;

    /// <summary>False when the system refused: then the app works as before.</summary>
    public bool IsListening { get; private set; }

    public ComputerSleep(IPlaybackCoordinator coordinator, Func<bool> isDeviceMoving)
    {
        _coordinator = coordinator;
        _isDeviceMoving = isDeviceMoving;
        try
        {
            if (OperatingSystem.IsWindows()) ListenOnWindows();
            else if (OperatingSystem.IsMacOS()) ListenOnMac();
        }
        catch (Exception ex) { Log.Warning(ex, "The app does not hear when the computer goes to sleep"); }
        if (OperatingSystem.IsMacOS()) _coordinator.PlaybackStateChanged += OnPlaybackStateChanged;
    }

    internal Task PauseAsync()
    {
        if (_coordinator.State is not (PlaybackState.Playing or PlaybackState.Buffering) && !_isDeviceMoving()) return Task.CompletedTask;
        Log.Information("The computer goes to sleep: pause");
        return Task.Run(_coordinator.PauseAsync);
    }

    // ── Windows ──────────────────────────────────────────────────────────

    private const uint DeviceNotifyCallback = 2, Suspend = 4;

    private delegate uint WindowsCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct Subscription
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref Subscription recipient, out IntPtr registration);

    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registration);

    private void ListenOnWindows()
    {
        _windowsCallback = (_, type, _) =>
        {
            try { if (type == Suspend) PauseAsync().Wait(PauseTime); }
            catch (Exception ex) { Log.Warning(ex, "The pause before the sleep failed"); }
            return 0;
        };
        var subscription = new Subscription { Callback = Marshal.GetFunctionPointerForDelegate(_windowsCallback) };
        IsListening = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, ref subscription, out _registration) == 0;
    }

    // ── macOS ────────────────────────────────────────────────────────────

    private const string IoKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint CanSleep = 0xE0000270, WillSleep = 0xE0000280;
    private const uint Utf8 = 0x08000100, LevelOn = 255;

    private delegate void MacCallback(IntPtr context, uint service, uint message, IntPtr argument);

    [DllImport(IoKit)]
    private static extern uint IORegisterForSystemPower(IntPtr context, out IntPtr port, IntPtr callback, out uint notifier);

    [DllImport(IoKit)]
    private static extern IntPtr IONotificationPortGetRunLoopSource(IntPtr port);

    [DllImport(IoKit)]
    private static extern int IOAllowPowerChange(uint kernelPort, IntPtr notification);

    [DllImport(IoKit)]
    private static extern int IOPMAssertionCreateWithName(IntPtr type, uint level, IntPtr name, out uint id);

    [DllImport(IoKit)]
    private static extern int IOPMAssertionRelease(uint id);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFRunLoopGetMain();

    [DllImport(CoreFoundation)]
    private static extern void CFRunLoopAddSource(IntPtr loop, IntPtr source, IntPtr mode);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr value);

    private void ListenOnMac()
    {
        _macCallback = OnMacPower;
        _macPort = IORegisterForSystemPower(IntPtr.Zero, out var port, Marshal.GetFunctionPointerForDelegate(_macCallback), out _);
        if (_macPort == 0) return;
        var commonModes = Marshal.ReadIntPtr(NativeLibrary.GetExport(NativeLibrary.Load(CoreFoundation), "kCFRunLoopCommonModes"));
        CFRunLoopAddSource(CFRunLoopGetMain(), IONotificationPortGetRunLoopSource(port), commonModes);
        IsListening = true;
    }

    /// <summary>On the UI thread, so it never waits here. macOS waits for the answer, at most half a minute.</summary>
    private void OnMacPower(IntPtr context, uint service, uint message, IntPtr argument)
    {
        if (message == CanSleep) _ = IOAllowPowerChange(_macPort, argument);
        else if (message == WillSleep) _ = PauseThenAllowAsync(argument);
    }

    private async Task PauseThenAllowAsync(IntPtr argument)
    {
        try { await Task.WhenAny(PauseAsync(), Task.Delay(PauseTime)).ConfigureAwait(false); }
        catch (Exception ex) { Log.Warning(ex, "The pause before the sleep failed"); }
        _ = IOAllowPowerChange(_macPort, argument);
    }

    private void OnPlaybackStateChanged(object? sender, PlaybackState state)
    {
        try { KeepScreenOn(state is PlaybackState.Playing or PlaybackState.Buffering); }
        catch (Exception ex) { Log.Warning(ex, "The screen could not be kept on"); }
    }

    /// <summary>macOS only.</summary>
    internal bool KeepScreenOn(bool on)
    {
        lock (_lock)
        {
            if (on == (_screenOn != 0)) return on;
            if (!on)
            {
                _ = IOPMAssertionRelease(_screenOn);
                _screenOn = 0;
                return false;
            }
            var type = CFStringCreateWithCString(IntPtr.Zero, "PreventUserIdleDisplaySleep", Utf8);
            var name = CFStringCreateWithCString(IntPtr.Zero, "HandyPlayer plays a video", Utf8);
            try { if (IOPMAssertionCreateWithName(type, LevelOn, name, out var id) == 0) _screenOn = id; }
            finally
            {
                CFRelease(type);
                CFRelease(name);
            }
            return _screenOn != 0;
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows() && _registration != IntPtr.Zero)
        {
            _ = PowerUnregisterSuspendResumeNotification(_registration);
            _registration = IntPtr.Zero;
        }
        if (!OperatingSystem.IsMacOS()) return;
        _coordinator.PlaybackStateChanged -= OnPlaybackStateChanged;
        KeepScreenOn(false);
    }
}
