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
    private bool _disposed;

    public event EventHandler? LibraryChanged;

    public LibraryWatcher(
        ILibraryRootRepository rootRepo,
        IDispatcher dispatcher,
        ILogger<LibraryWatcher> logger,
        TimeSpan? debounceDelay = null)
    {
        _rootRepo = rootRepo;
        _dispatcher = dispatcher;
        _logger = logger;
        _debounceDelay = debounceDelay ?? TimeSpan.FromSeconds(2);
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
        await Task.WhenAll(roots.Where(r => r.IsEnabled).Select(root => Task.Run(() => Watch(root))));
    }

    private void Watch(Models.LibraryRoot root)
    {
        lock (_lock)
        {
            if (_disposed) return;
        }

        try
        {
            if (!Directory.Exists(root.Path))
            {
                _logger.LogWarning("Skipping watcher for offline root: {Path}", root.Path);
                return;
            }

            var watcher = new FileSystemWatcher(root.Path)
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

            if (!Keep(watcher)) return;
            watcher.EnableRaisingEvents = true;

            // Folders have their own watcher: their events carry no extension to tell them apart by.
            var folderWatcher = new FileSystemWatcher(root.Path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.DirectoryName,
                InternalBufferSize = BufferSize
            };

            folderWatcher.Created += OnFolderChanged; // also a folder moved in
            folderWatcher.Deleted += OnFolderChanged;
            folderWatcher.Renamed += OnFolderChanged;
            folderWatcher.Error += OnWatcherError;

            if (!Keep(folderWatcher)) return;
            folderWatcher.EnableRaisingEvents = true;
            _logger.LogInformation("Watching library root: {Path}", root.Path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create watcher for {Path} (network share?)", root.Path);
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
        if (e.GetException() is InternalBufferOverflowException) DebouncedRescan();
    }

    private void DebouncedRescan()
    {
        CancellationTokenSource cts;
        lock (_lock)
        {
            if (_disposed) return;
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
                lock (_lock) { if (_disposed || ct.IsCancellationRequested) return; }
                _logger.LogInformation("File changes detected, running incremental scan");
                await _dispatcher.SendAsync(new ScanLibraryCommand(), ct);
                lock (_lock) { if (_disposed || ct.IsCancellationRequested) return; }
                LibraryChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException) { /* superseded by newer change or disposed */ }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background rescan failed");
            }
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

    private void StopWatchers()
    {
        List<FileSystemWatcher> old;
        lock (_lock)
        {
            old = [.. _watchers];
            _watchers.Clear();
        }
        // Outside the lock: a network folder that is gone can hold this up, and closing must not wait for it.
        foreach (var w in old)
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
        }
        StopWatchers();
    }
}
