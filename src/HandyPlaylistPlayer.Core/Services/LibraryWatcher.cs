using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Core.Services;

/// <summary>
/// Watches library root folders for file changes and triggers incremental re-indexing.
/// Falls back gracefully on network shares where FileSystemWatcher is unreliable.
/// </summary>
public class LibraryWatcher : IDisposable
{
    private readonly ILibraryRootRepository _rootRepo;
    private readonly IDispatcher _dispatcher;
    private readonly ILogger<LibraryWatcher> _logger;
    private readonly TimeSpan _debounceDelay;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private CancellationTokenSource? _debounceCts;
    private readonly CancellationTokenSource _closing = new(); // not disposed: a scan can still ask it
    private long? _waitsSince; // of the first change that no scan has seen
    private bool _isScanning, _scanAgain;
    private bool _disposed;

    public event EventHandler? LibraryChanged;

    public LibraryWatcher(
        ILibraryRootRepository rootRepo,
        IDispatcher dispatcher,
        ILogger<LibraryWatcher> logger,
        TimeSpan? debounceDelay = null,
        TimeSpan? retryDelay = null)
    {
        _rootRepo = rootRepo;
        _dispatcher = dispatcher;
        _logger = logger;
        _debounceDelay = debounceDelay ?? TimeSpan.FromSeconds(2);
        _retryDelay = retryDelay ?? TimeSpan.FromMinutes(1);
    }

    /// <summary>Watches the current library folders; call again after one is added or removed.</summary>
    public async Task StartAsync()
    {
        // One start at a time, so two of them cannot both add watchers.
        await _startLock.WaitAsync();
        try { await RestartWatchersAsync(); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to watch the library folders"); }
        finally { _startLock.Release(); }
    }

    /// <summary>Starts, and waits only a moment for it: a network folder that is gone can take half a minute.</summary>
    public Task StartSoonAsync() => Task.WhenAny(Task.Run(StartAsync), Task.Delay(TimeSpan.FromSeconds(3)));

    private async Task RestartWatchersAsync()
    {
        lock (_lock)
        {
            if (_disposed) return;
        }

        StopWatchers();

        var roots = await _rootRepo.GetAllAsync();
        // Beside each other: one that does not answer must not hold up the others.
        await Task.WhenAll(roots.Where(r => r.IsEnabled).Select(root => Task.Run(() => Watch(root.Path))));
    }

    private bool Watch(string path)
    {
        lock (_lock)
        {
            if (_disposed) return false;
        }

        try
        {
            if (!Directory.Exists(path))
            {
                _logger.LogWarning("Library folder is offline, it is watched when it is back: {Path}", path);
                Lose(path);
                return false;
            }

            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size, // reading or editing in place changes no list
                InternalBufferSize = BufferSize
            };

            watcher.Created += OnFileChanged;
            watcher.Changed += OnFileChanged;
            watcher.Deleted += OnFileChanged;
            watcher.Renamed += OnFileRenamed;
            watcher.Error += OnWatcherError;

            if (!Keep(watcher)) return false;
            watcher.EnableRaisingEvents = true;

            // Folders have their own watcher: their events carry no extension to tell them apart by.
            var folderWatcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.DirectoryName,
                InternalBufferSize = BufferSize
            };

            folderWatcher.Created += OnFolderChanged; // also a folder moved in
            folderWatcher.Deleted += OnFolderChanged;
            folderWatcher.Renamed += OnFolderChanged;
            folderWatcher.Error += OnWatcherError;

            if (!Keep(folderWatcher)) return false;
            folderWatcher.EnableRaisingEvents = true;
            _logger.LogInformation("Watching library root: {Path}", path);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create watcher for {Path} (network share?)", path);
            Stop(Take(path)); // one of the two can have started
            Lose(path);
            return false;
        }
    }

    private readonly HashSet<string> _lost = []; // folders that are offline, or whose watcher broke off
    private readonly TimeSpan _retryDelay;
    private bool _looksForLost;
    private readonly Dictionary<string, (int Count, long Since)> _errors = []; // of each folder

    // In an hour. A share that never gives messages, or a limit of Linux: each new try would only scan the folder again.
    private const int MostErrors = 5;

    private static bool IsThisHour(long since) => since != 0 && Environment.TickCount64 - since < 3_600_000;

    private List<FileSystemWatcher> Take(string path)
    {
        lock (_lock)
        {
            var watchers = _watchers.FindAll(w => w.Path == path);
            _watchers.RemoveAll(w => w.Path == path);
            return watchers;
        }
    }

    /// <summary>A network folder or an external drive went away, or the computer slept: watch it again when it is back.</summary>
    private void Lose(string path)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _lost.Add(path);
            if (_looksForLost) return;
            _looksForLost = true;
        }
        _ = Task.Run(FindLostAsync);
    }

    private async Task FindLostAsync()
    {
        while (true)
        {
            await Task.Delay(_retryDelay);
            string[] paths;
            lock (_lock)
            {
                if (_disposed || _lost.Count == 0)
                {
                    _looksForLost = false;
                    return;
                }
                paths = [.. _lost.Where(path => !_errors.TryGetValue(path, out var e) || e.Count <= MostErrors || !IsThisHour(e.Since))];
            }
            if (paths.Length == 0) continue;
            // Outside the start lock: a network folder that is gone can take half a minute to say so.
            var back = await Task.WhenAll(paths.Select(path => Task.Run(() => Directory.Exists(path) ? path : null)));
            var found = false;
            await _startLock.WaitAsync();
            try
            {
                foreach (var path in back)
                {
                    if (path == null) continue;
                    lock (_lock)
                    {
                        if (!_lost.Remove(path)) continue; // the watchers were started again meanwhile
                    }
                    found |= Watch(path);
                }
            }
            finally { _startLock.Release(); }
            if (found) DebouncedRescan(); // for what changed while nobody looked
        }
    }

    private const int BufferSize = 64 * 1024; // the most that also works for a network folder

    private bool Keep(FileSystemWatcher watcher)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
                return false;
            }
            _watchers.Add(watcher);
            return true;
        }
    }

    private void OnFolderChanged(object sender, FileSystemEventArgs e) => DebouncedRescan();

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        var ext = Path.GetExtension(e.FullPath).ToLowerInvariant();
        if (!LibraryIndexer.IsVideoFile(ext) && !LibraryIndexer.IsScriptFile(ext))
            return;

        DebouncedRescan();
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        var extOld = Path.GetExtension(e.OldFullPath).ToLowerInvariant();
        var extNew = Path.GetExtension(e.FullPath).ToLowerInvariant();
        if (!LibraryIndexer.IsVideoFile(extOld) && !LibraryIndexer.IsScriptFile(extOld) &&
            !LibraryIndexer.IsVideoFile(extNew) && !LibraryIndexer.IsScriptFile(extNew))
            return;

        DebouncedRescan();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _logger.LogWarning(e.GetException(), "FileSystemWatcher error");
        // Too many changes at once, for example a folder that is copied: some were not reported, so look at everything.
        if (e.GetException() is InternalBufferOverflowException)
        {
            DebouncedRescan();
            return;
        }
        // On Windows any other error ends this watcher for good, for example after sleep.
        if (sender is not FileSystemWatcher broken) return;
        var path = broken.Path;
        List<FileSystemWatcher> old;
        lock (_lock)
        {
            if (!_watchers.Contains(broken)) return;
            var hour = _errors.GetValueOrDefault(path);
            _errors[path] = IsThisHour(hour.Since) ? (hour.Count + 1, hour.Since) : (1, Environment.TickCount64);
            old = Take(path); // its twin for the same folder is as good as gone
        }
        _ = Task.Run(() => Stop(old)); // not inside its own event
        Lose(path);
    }

    /// <summary>
    /// Scans when nothing changed for a moment. A download changes its file all the time: then after half a minute.
    /// A scan that runs is not cancelled, or none would end during a long copy; another one follows it.
    /// </summary>
    private void DebouncedRescan()
    {
        CancellationTokenSource cts;
        lock (_lock)
        {
            if (_disposed) return;
            _waitsSince ??= Environment.TickCount64;
            if (_debounceCts != null && Environment.TickCount64 - _waitsSince > _debounceDelay.TotalMilliseconds * 15) return; // that one ends soon
            // Cancel under lock so the owning task cannot dispose the previous CTS beforehand.
            _debounceCts?.Cancel();
            cts = new CancellationTokenSource();
            _debounceCts = cts;
        }

        var ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_debounceDelay, ct);
                lock (_lock)
                {
                    if (_disposed || ct.IsCancellationRequested) return;
                    _debounceCts = null; // from here a new change waits for itself
                    _waitsSince = null;
                    _scanAgain = _isScanning;
                    if (_isScanning) return;
                    _isScanning = true;
                }
                await ScanAsync();
            }
            catch (OperationCanceledException) { /* a newer change, or closing */ }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_debounceCts, cts))
                        _debounceCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private async Task ScanAsync()
    {
        while (true)
        {
            try
            {
                _logger.LogInformation("File changes detected, running incremental scan");
                await _dispatcher.SendAsync(new ScanLibraryCommand(), _closing.Token);
                lock (_lock) { if (_disposed) return; }
                LibraryChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background rescan failed");
            }
            lock (_lock)
            {
                if (_scanAgain && !_disposed) { _scanAgain = false; continue; }
                _isScanning = false;
                return;
            }
        }
    }

    private void StopWatchers()
    {
        List<FileSystemWatcher> old;
        lock (_lock)
        {
            old = [.. _watchers];
            _watchers.Clear();
            _lost.Clear(); // a folder can have been removed from the library
        }
        // Outside the lock: a network folder that is gone can hold this up, and closing must not wait for it.
        Stop(old);
    }

    private static void Stop(List<FileSystemWatcher> watchers)
    {
        foreach (var w in watchers)
        {
            w.EnableRaisingEvents = false;
            w.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            // The running task clears _debounceCts and disposes the CTS in its finally block.
            _debounceCts?.Cancel();
            _debounceCts = null;
            _closing.Cancel();
        }
        StopWatchers();
    }
}
