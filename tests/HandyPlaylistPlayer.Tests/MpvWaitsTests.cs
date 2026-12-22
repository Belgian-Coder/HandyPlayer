using HandyPlaylistPlayer.Media.Mpv;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>Which events of mpv end the wait for a seek or a load. mpv itself is not needed.</summary>
public class MpvWaitsTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(1);
    private readonly MpvWaits _waits = new();

    [Fact]
    public async Task Seek_WaitsUntilMpvHasFinishedIt()
    {
        var seek = _waits.SeekAsync(600_000, () => true, Long);
        _waits.OnPlaybackRestart(0, seeking: false, atEnd: false);       // of an older seek
        _waits.OnPlaybackRestart(600_000, seeking: true, atEnd: false);  // the target, but still busy
        Assert.False(seek.IsCompleted);
        Assert.False(_waits.RunningSeek.IsCompleted); // a play that comes now waits too

        _waits.OnPlaybackRestart(600_010, seeking: false, atEnd: false);
        Assert.True(await seek);
        Assert.True(await _waits.RunningSeek);
    }

    [Fact]
    public async Task Seek_PastTheEnd_EndsAtTheLastFrame()
    {
        var seek = _waits.SeekAsync(70_000, () => true, Long);
        _waits.OnPlaybackRestart(59_967, seeking: false, atEnd: true);
        Assert.True(await seek);
    }

    [Fact]
    public async Task Seek_EndsAtItsLimit_WithoutAVideo_AndWhenANewerSeekComes()
    {
        Assert.True(await _waits.SeekAsync(1000, () => true, TimeSpan.FromMilliseconds(1)));
        Assert.True(await _waits.SeekAsync(1000, () => false, Long));

        var older = _waits.SeekAsync(1000, () => true, Long);
        var newer = _waits.SeekAsync(2000, () => true, Long);
        Assert.True(await older);
        Assert.False(newer.IsCompleted);
    }

    [Fact]
    public async Task StopLoadOrClose_EndsTheSeekAtOnce_AndALaterPlayIsNotHeldUp()
    {
        var seek = _waits.SeekAsync(1000, () => true, Long);
        _waits.End();
        Assert.False(await seek);
        Assert.True(await _waits.RunningSeek);
    }
}
