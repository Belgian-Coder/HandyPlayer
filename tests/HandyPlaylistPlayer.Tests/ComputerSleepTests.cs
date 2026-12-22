using HandyPlaylistPlayer.App;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Media.Mpv;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class ComputerSleepTests
{
    /// <summary>The lid of a laptop was closed: the video stopped, and the device played its script on.</summary>
    [Theory]
    [InlineData(PlaybackState.Playing, false, 1)]
    [InlineData(PlaybackState.Buffering, false, 1)]
    [InlineData(PlaybackState.Stopped, true, 1)]
    [InlineData(PlaybackState.Paused, false, 0)]
    public async Task Sleep_PausesWhatMoves(PlaybackState state, bool isMoving, int pauses)
    {
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        coordinator.State.Returns(state);
        using var sleep = new ComputerSleep(coordinator, () => isMoving);
        await sleep.PauseAsync();
        await coordinator.Received(pauses).PauseAsync();
    }

    [Fact]
    public void TheSystem_TellsWhenItSleeps_AndKeepsTheScreenOn()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "Windows and macOS only");
        using var sleep = new ComputerSleep(Substitute.For<IPlaybackCoordinator>(), () => false);
        Assert.True(sleep.IsListening);
        if (!OperatingSystem.IsMacOS()) return;
        Assert.True(sleep.KeepScreenOn(true));
        Assert.True(sleep.KeepScreenOn(true));
        Assert.False(sleep.KeepScreenOn(false));
    }

    /// <summary>For mpv a drive that is gone is the end of the video: the next one started, and the place was lost.</summary>
    [Fact]
    public async Task AVideoWhoseFileIsGone_DidNotEnd()
    {
        var limit = TimeSpan.FromSeconds(10);
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "video", TestContext.Current.CancellationToken);
            Assert.False(await MpvMediaPlayerAdapter.IsGoneAsync(file, limit));
        }
        finally { File.Delete(file); }
        Assert.True(await MpvMediaPlayerAdapter.IsGoneAsync(file, limit));
        Assert.True(await MpvMediaPlayerAdapter.IsGoneAsync(null, limit));
    }
}
