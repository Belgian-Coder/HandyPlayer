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

    public async Task StartAsync()
    {
        lock (_lock)
        {
            if (_disposed) return;
        }

        StopWatchers();

        var roots = await _rootRepo.GetAllAsync();
        foreach (var root in roots.Where(r => r.IsEnabled))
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
                    continue;
                }

                var watcher = new FileSystemWatcher(root.Path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };

                watcher.Created += OnFileChanged;
                watcher.Changed += OnFileChanged;
                watcher.Deleted += OnFileChanged;
                watcher.Renamed += OnFileRenamed;
                watcher.Error += OnWatcherError;

                lock (_lock)
                {
                    if (_disposed)
                    {
                        watcher.EnableRaisingEvents = false;
                        watcher.Dispose();
                        return;
                    }
                    _watchers.Add(watcher);
                }
                _logger.LogInformation("Watching library root: {Path}", root.Path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to create watcher for {Path} (network share?)", root.Path);
            }
        }
    }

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
        _logger.LogWarning(e.GetException(), "FileSystemWatcher error — may need manual rescan");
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
        lock (_lock)
        {
            foreach (var w in _watchers)
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            _watchers.Clear();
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
