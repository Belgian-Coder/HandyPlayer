using HandyPlaylistPlayer.Media.Mpv;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>Which events of mpv end the wait for a seek or a load. mpv itself is not needed.</summary>
public class MpvWaitsTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(1);
    private readonly MpvWaits _waits = new();
    private int _gaveUp;

    private Task<bool> LoadAsync(long id, TimeSpan? limit = null, TimeSpan? openLimit = null) =>
        _waits.LoadAsync(() => id, () => _gaveUp++, limit ?? Long, openLimit ?? Long);

    private Task<bool> SeekAsync(long target, Func<bool> send, TimeSpan limit, Func<bool>? stillSeeking = null) =>
        _waits.SeekAsync(target, send, stillSeeking ?? (() => false), limit);

    [Fact]
    public async Task Seek_ThatTakesLongerThanTheLimit_IsNotFinishedWhileMpvIsBusy()
    {
        var asked = 0;
        var seek = SeekAsync(1000, () => true, Short, () => Interlocked.Increment(ref asked) < 5);
        Assert.True(await seek);
        Assert.Equal(5, asked);
    }

    [Fact]
    public async Task Seek_WaitsUntilMpvHasFinishedIt()
    {
        var seek = SeekAsync(600_000, () => true, Long);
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
        var seek = SeekAsync(70_000, () => true, Long);
        _waits.OnPlaybackRestart(59_967, seeking: false, atEnd: true);
        Assert.True(await seek);
    }

    [Fact]
    public async Task Seek_EndsAtItsLimit_WithoutAVideo_AndWhenANewerSeekComes()
    {
        Assert.True(await SeekAsync(1000, () => true, TimeSpan.FromMilliseconds(1)));
        Assert.True(await SeekAsync(1000, () => false, Long));

        var older = SeekAsync(1000, () => true, Long);
        var newer = SeekAsync(2000, () => true, Long);
        Assert.True(await older);
        Assert.False(newer.IsCompleted);
    }

    [Fact]
    public async Task Load_IgnoresTheEventsOfAnEarlierFile()
    {
        var stopped = LoadAsync(1);
        _waits.End();
        Assert.False(await stopped); // not opened

        var load = LoadAsync(2);
        _waits.OnStartFile(1);
        _waits.OnFileLoaded();
        _waits.OnPlaybackRestart(0, seeking: false, atEnd: false);
        Assert.Null(_waits.OnEndFile(1, MpvEndFileReason.Error, 0));
        _waits.OnEndFile(1, MpvEndFileReason.Stop, 0);
        _waits.OnStartFile(2);
        _waits.OnPlaybackRestart(0, seeking: false, atEnd: false); // not open yet
        Assert.False(load.IsCompleted);

        _waits.OnFileLoaded();
        _waits.OnPlaybackRestart(0, seeking: false, atEnd: false);
        Assert.True(await load);
    }

    [Fact]
    public async Task Load_FailsWithItsOwnFile_AndFollowsAList()
    {
        var broken = LoadAsync(1);
        _waits.OnEndFile(1, MpvEndFileReason.Error, 0)!.SetException(new IOException());
        await Assert.ThrowsAsync<IOException>(() => broken);

        var list = LoadAsync(2);
        _waits.OnEndFile(2, MpvEndFileReason.Redirect, 3);
        _waits.OnStartFile(3);
        _waits.OnFileLoaded();
        _waits.OnPlaybackRestart(0, seeking: false, atEnd: false);
        Assert.True(await list);
    }

    [Fact]
    public async Task Load_ThatNeverOpens_Fails_AndMpvIsTold()
    {
        await Assert.ThrowsAsync<IOException>(() => LoadAsync(1, Short, Short));
        Assert.Equal(1, _gaveUp);
    }

    [Fact]
    public async Task Load_OfASlowFile_StillSucceeds()
    {
        // Open, but its first frame is later than the limit.
        var opened = LoadAsync(1, TimeSpan.FromMilliseconds(200));
        _waits.OnStartFile(1);
        _waits.OnFileLoaded();
        Assert.True(await opened);

        // Not even open at the limit.
        var opening = LoadAsync(2, Short);
        await Task.Delay(100, TestContext.Current.CancellationToken); // past the limit on purpose: it must not give up
        Assert.False(opening.IsCompleted);
        _waits.OnStartFile(2);
        _waits.OnFileLoaded();
        _waits.OnPlaybackRestart(0, seeking: false, atEnd: false);
        Assert.True(await opening);
        Assert.Equal(0, _gaveUp);
    }

    [Fact]
    public async Task StopLoadOrClose_EndsTheSeekAtOnce_AndALaterPlayIsNotHeldUp()
    {
        var seek = SeekAsync(1000, () => true, Long);
        _waits.End();
        Assert.False(await seek);
        Assert.True(await _waits.RunningSeek);
    }
}
