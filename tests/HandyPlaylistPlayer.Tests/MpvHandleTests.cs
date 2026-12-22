using HandyPlaylistPlayer.Media.Mpv;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class MpvHandleTests
{
    [Fact]
    public void Mpv_IsDestroyedOnce_AfterTheLastCall_AndLaterCallsDoNothing()
    {
        var destroyed = 0;
        var mpv = new MpvHandle(42, _ => destroyed++);

        var result = mpv.Use(handle =>
        {
            mpv.Dispose(); // closing overtakes this call
            Assert.Equal(0, destroyed);
            return (int)handle;
        }, closed: -1);

        Assert.Equal(42, result);
        Assert.Equal(1, destroyed);
        Assert.Equal(-1, mpv.Use(_ => 1, closed: -1));
        mpv.Dispose();
        Assert.Equal(1, destroyed);
    }
}
