namespace HandyPlaylistPlayer.Media.Mpv;

/// <summary>What the player waits for, and which events of mpv end the wait. Holds no mpv handle, so it can be tested.</summary>
internal sealed class MpvWaits
{
    private readonly Lock _lock = new();
    private TaskCompletionSource<bool>? _seek;
    private long _seekTargetMs;

    /// <summary>
    /// Sends a seek and waits until mpv has finished it, for at most <paramref name="limit"/>. A newer seek takes over
    /// and ends the wait. Returns false when a stop, another load or closing ended it.
    /// </summary>
    public async Task<bool> SeekAsync(long targetMs, Func<bool> send, TimeSpan limit)
    {
        var seek = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _seek?.TrySetResult(true);
            _seek = null;
            if (!send()) return true; // no video to seek in: no event will come
            _seek = seek;
            _seekTargetMs = targetMs;
        }
        if (await Task.WhenAny(seek.Task, Task.Delay(limit)) != seek.Task) seek.TrySetResult(true);
        return await seek.Task;
    }

    /// <summary>The seek that is still running, if any. The result is that of <see cref="SeekAsync"/>.</summary>
    public Task<bool> RunningSeek
    {
        get { lock (_lock) return _seek?.Task ?? Task.FromResult(true); }
    }

    /// <summary>Ends every wait at once: a stop, another load or closing.</summary>
    public void End()
    {
        lock (_lock)
        {
            _seek?.TrySetResult(false);
            _seek = null;
        }
    }

    /// <summary>mpv shows a frame again. After an older seek, the position is not yet that of the last one.</summary>
    public void OnPlaybackRestart(long positionMs, bool seeking, bool atEnd)
    {
        lock (_lock)
        {
            if (!seeking && (atEnd || Math.Abs(positionMs - _seekTargetMs) <= 500)) _seek?.TrySetResult(true);
        }
    }
}
