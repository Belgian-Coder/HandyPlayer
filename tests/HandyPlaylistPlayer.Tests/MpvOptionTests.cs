using System.Runtime.InteropServices;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Media.Mpv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class MpvOptionTests
{
    /// <summary>Else a file dropped on the picture plays behind the app's back, with the old script on the device.</summary>
    [Fact]
    public void TheVideoWindow_TakesNoDroppedFiles()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll")), "needs libmpv");
        using var player = new MpvMediaPlayerAdapter(new MpvSettings(), NullLogger<MpvMediaPlayerAdapter>.Instance);
        player.SetWindowHandle(IntPtr.Zero); // starts mpv; no window before a video loads
        Assert.Equal("no", player.Option("drag-and-drop"));
    }

    /// <summary>mpv keeps a drop target on its window also then, so a drop on the picture did nothing.</summary>
    [Fact]
    public async Task TheVideoWindow_LeavesDropsToTheApp()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows drop targets");
        Assert.SkipUnless(File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll")), "needs libmpv");
        // mpv opens a picture as a video of one frame.
        var video = Path.Combine(Path.GetTempPath(), $"drop-{Guid.NewGuid():N}.bmp");
        File.WriteAllBytes(video, Convert.FromBase64String(
            "Qk1GAAAAAAAAADYAAAAoAAAAAgAAAAIAAAABABgAAAAAABAAAAATCwAAEwsAAAAAAAAAAAAA/wAA/wAAAAD/AAD/AAAAAA=="));
        using var host = new HostWindow();
        try
        {
            using var player = new MpvMediaPlayerAdapter(new MpvSettings(), NullLogger<MpvMediaPlayerAdapter>.Instance);
            player.SetWindowHandle(host.Handle);
            await player.LoadAsync(video).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            var windows = host.Children();
            Assert.SkipUnless(windows.Count > 0, "no video output on this computer");
            Assert.All(windows, w => Assert.Equal(IntPtr.Zero, GetProp(w, "OleDropTargetInterface")));
        }
        finally { File.Delete(video); }
    }

    /// <summary>A hidden window with its own message loop, as the app's window has.</summary>
    private sealed class HostWindow : IDisposable
    {
        private readonly Thread _thread;
        private uint _threadId;
        public IntPtr Handle { get; private set; }

        public HostWindow()
        {
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                Handle = CreateWindowEx(0, "STATIC", null, unchecked((int)0x80000000), 0, 0, 64, 64, // WS_POPUP
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                _threadId = GetCurrentThreadId();
                ready.Set();
                while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0) DispatchMessage(in message);
                DestroyWindow(Handle);
            }) { IsBackground = true };
            _thread.Start();
            ready.Wait();
        }

        public List<IntPtr> Children()
        {
            var windows = new List<IntPtr>();
            EnumChildWindows(Handle, (w, _) => { windows.Add(w); return true; }, IntPtr.Zero);
            return windows;
        }

        public void Dispose()
        {
            PostThreadMessage(_threadId, 0x0012, IntPtr.Zero, IntPtr.Zero); // WM_QUIT
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public IntPtr Window; public uint Id; public IntPtr W, L; public uint Time; public int X, Y; }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string? name, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr window, string name);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(in Message message);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")] private static extern bool PostThreadMessage(uint thread, uint message, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
