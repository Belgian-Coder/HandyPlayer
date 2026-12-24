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
}
