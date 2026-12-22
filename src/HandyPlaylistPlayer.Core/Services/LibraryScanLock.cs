namespace HandyPlaylistPlayer.Core.Services;

/// <summary>
/// Serializes manual library scans and background watcher scans so they never overlap.
/// </summary>
public sealed class LibraryScanLock
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public Task WaitAsync(CancellationToken ct = default) => _semaphore.WaitAsync(ct);

    public void Release() => _semaphore.Release();
}
