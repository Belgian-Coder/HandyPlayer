using System.Runtime.InteropServices;

namespace HandyPlaylistPlayer.Media.Mpv;

/// <summary>
/// mpv's window on Windows keeps a drop target of its own, also with drag-and-drop=no, and so takes
/// every file dropped on the picture. Without it the drop reaches the window of the app.
/// </summary>
internal static class MpvDropTarget
{
    /// <summary>Removes the drop target of every window in <paramref name="host"/>.</summary>
    public static void RemoveIn(IntPtr host)
    {
        if (host == IntPtr.Zero) return; // no window: macOS, or not started
        EnumChildWindows(host, (window, _) =>
        {
            // Says "wrong thread" for mpv's window, which another thread registered, but takes it off it.
            _ = RevokeDragDrop(window);
            return true;
        }, IntPtr.Zero);
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);

    [DllImport("ole32.dll")]
    private static extern int RevokeDragDrop(IntPtr window);
}
