using HandyPlaylistPlayer.App;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Media.Mpv;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class ComputerSleepTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sleep_PausesTheVideoAndTheDevice(bool isBusy)
    {
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        using var sleep = new ComputerSleep(coordinator, () => isBusy);
        await sleep.PauseAsync();
        await coordinator.Received(1).PauseForSleepAsync(isBusy);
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
