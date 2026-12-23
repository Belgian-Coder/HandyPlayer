namespace HandyPlaylistPlayer.Storage;

/// <summary>
/// The writes the window starts run here: off the caller's thread, one after another. SQLite's "async" calls block,
/// so a write that waits for a scan would hold up the window, and Emergency Stop with it.
/// </summary>
public sealed class DatabaseWrites
{
    private readonly object _gate = new();
    private Task _last = Task.CompletedTask;

    /// <summary>Done when every write asked for so far has ended, also the ones that failed.</summary>
    public Task Pending
    {
        get { lock (_gate) return Settled(_last); }
    }

    public Task Run(Func<Task> write)
    {
        lock (_gate) return _last = After(_last, write);
    }

    private static async Task After(Task earlier, Func<Task> write)
    {
        await earlier.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);
        await write().ConfigureAwait(false);
    }

    private static async Task Settled(Task task) => await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
}
