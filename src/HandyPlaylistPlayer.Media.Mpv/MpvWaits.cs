namespace HandyPlaylistPlayer.Media.Mpv;

/// <summary>What the player waits for, and which events of mpv end the wait. Holds no mpv handle, so it can be tested.</summary>
internal sealed class MpvWaits
{
    private readonly Lock _lock = new();
    private TaskCompletionSource<bool>? _load;
    private long _loadId;    // mpv's number for the file being loaded; 0 when it gave none
    private long _startedId; // the file that the events without a number are about
    private bool _opened;
    private TaskCompletionSource<bool>? _seek;
    private long _seekTargetMs;

    /// <summary>
    /// Sends a load and waits until mpv shows the first frame. <paramref name="send"/> returns mpv's number for the file,
    /// so late events of an earlier file do not count. Returns false when a stop, another load or closing ended it.
    /// After <paramref name="limit"/> a file that mpv has open counts as loaded, only its first frame is late. A file
    /// that is still opening gets <paramref name="openLimit"/> more; then <paramref name="giveUp"/> is called and the load fails.
    /// </summary>
    public async Task<bool> LoadAsync(Func<long> send, Action giveUp, TimeSpan limit, TimeSpan openLimit)
    {
        var load = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) // held while sending: the first events can come before the number is known
        {
            End();
            _loadId = send();
            _opened = false;
            _load = load;
        }
        if (await Task.WhenAny(load.Task, Task.Delay(limit)) != load.Task && !CompleteIfOpen(load)
            && await Task.WhenAny(load.Task, Task.Delay(openLimit)) != load.Task && !CompleteIfOpen(load))
        {
            lock (_lock) // no other load can begin between the two steps
            {
                if (load.TrySetException(new IOException("This video did not open in time."))) giveUp();
            }
        }
        return await load.Task;
    }

    private bool CompleteIfOpen(TaskCompletionSource<bool> load)
    {
        lock (_lock)
        {
            if (_load == load && !_opened) return false;
            load.TrySetResult(true); // no effect when it was ended already
            return true;
        }
    }

    /// <summary>
    /// Sends a seek and waits until mpv has finished it. Every <paramref name="limit"/> it asks whether mpv is still
    /// busy, for an event that never comes. A newer seek takes over and ends the wait. Returns false when a stop,
    /// another load or closing ended it.
    /// </summary>
    public async Task<bool> SeekAsync(long targetMs, Func<bool> send, Func<bool> stillSeeking, TimeSpan limit)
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
        while (await Task.WhenAny(seek.Task, Task.Delay(limit)) != seek.Task)
        {
            if (!stillSeeking()) seek.TrySetResult(true);
        }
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
            _load?.TrySetResult(false);
            _load = null;
            _seek?.TrySetResult(false);
            _seek = null;
        }
    }

    private bool IsLoading(long id) => _loadId == 0 || id == _loadId;

    public void OnStartFile(long id)
    {
        lock (_lock) _startedId = id;
    }

    public void OnFileLoaded()
    {
        lock (_lock)
        {
            if (IsLoading(_startedId)) _opened = true;
        }
    }

    /// <summary>Returns the load that failed, for the caller to complete with the reason; null when it was another file.</summary>
    public TaskCompletionSource<bool>? OnEndFile(long id, MpvEndFileReason reason, long redirectId)
    {
        lock (_lock)
        {
            if (!IsLoading(id)) return null;
            if (reason == MpvEndFileReason.Redirect)
            {
                _loadId = redirectId; // the file was a list: mpv goes on with what is in it
                return null;
            }
            _seek?.TrySetResult(false);
            _seek = null;
            if (reason == MpvEndFileReason.Error) return _load;
            _load?.TrySetResult(false);
            return null;
        }
    }

    /// <summary>mpv shows a frame again. After an older seek, the position is not yet that of the last one.</summary>
    public void OnPlaybackRestart(long positionMs, bool seeking, bool atEnd)
    {
        lock (_lock)
        {
            // Not before the file is open: a seek in the previous file ends with this event too.
            if (_opened) _load?.TrySetResult(true);
            if (!seeking && (atEnd || Math.Abs(positionMs - _seekTargetMs) <= 500)) _seek?.TrySetResult(true);
        }
    }
}
