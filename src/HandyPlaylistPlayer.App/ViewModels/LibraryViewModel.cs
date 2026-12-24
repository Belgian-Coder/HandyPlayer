using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Dispatching;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;
using HandyPlaylistPlayer.Core.Features.Library.SaveVideoDuration;
using HandyPlaylistPlayer.Core.Features.Library.AddLibraryRoot;
using HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;
using HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptForVideo;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryItems;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryRoots;
using HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Features.Library.ToggleWatched;
using HandyPlaylistPlayer.Core.Features.Library.FindDuplicates;
using HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;
using HandyPlaylistPlayer.Core.Features.Library.RelocateMediaFile;
using HandyPlaylistPlayer.Core.Features.Library.UpdatePairingOffset;
using HandyPlaylistPlayer.Core.Features.Playlists.GetAllPlaylists;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.App.ViewModels;

public partial class LibraryViewModel : ObservableObject
{
    private readonly IDispatcher _dispatcher;
    private readonly IPairingRepository _pairingRepo;
    private readonly IPlaylistRepository _playlistRepo;
    private readonly IMediaFileRepository _mediaFileRepo;
    private readonly IFunscriptParser _scriptParser;
    private readonly IQueueService _queue;
    private readonly QueuePanelViewModel _queuePanel;
    private readonly IPlaybackCoordinator _coordinator;
    private readonly IThumbnailService _thumbnailService;
    private readonly ILogger<LibraryViewModel> _logger;
    /// <summary>Cards on screen in the grid. While the page fades, the old and the new page can both show a card.</summary>
    private readonly Dictionary<LibraryItemViewModel, (CancellationTokenSource Load, int Views)> _cards = [];
    private CancellationTokenSource? _bgThumbnailCts;   // background .jpg file generation

    [ObservableProperty] private string _statusText = "Library";
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _scanStatus = string.Empty;
    [ObservableProperty] private LibraryItemViewModel? _selectedItem;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _emptyText = string.Empty;
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _selectAllChecked;
    /// <summary>The video whose menu is open. A reload can select another one, or none, while the menu is shown.</summary>
    [ObservableProperty] private LibraryItemViewModel? _menuItem;
    [ObservableProperty] private FunscriptDocument? _previewScript;
    [ObservableProperty] private bool _hasPreviewScript;
    [ObservableProperty] private string _lastSyncText = "";
    [ObservableProperty] private bool _isGridView;
    [ObservableProperty] private bool _isDuplicateScan;

    private static readonly double[] _cardWidthPresets = [120, 150, 180, 240, 300];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GrowCardsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShrinkCardsCommand))]
    [NotifyPropertyChangedFor(nameof(CardWidth))]
    [NotifyPropertyChangedFor(nameof(CardHeight))]
    private int _cardSizeStep = 3;

    private const double CardGap = 8;
    /// <summary>Space for one card in the grid, with the gap around it.</summary>
    public double CardWidth => _cardWidthPresets[CardSizeStep - 1] + CardGap;
    public double CardHeight => _cardWidthPresets[CardSizeStep - 1] * 2.0 / 3.0 + CardGap;
    [ObservableProperty] private string _duplicateStatus = string.Empty;
    [ObservableProperty] private bool _showDuplicates;

    public ObservableCollection<DuplicateGroupViewModel> DuplicateGroups { get; } = [];

    [ObservableProperty] private bool   _showMissingFiles;
    [ObservableProperty] private int    _missingCount;

    public ObservableCollection<MissingFileViewModel> MissingFiles { get; } = [];

    // Sorting state
    private string _sortColumn = "Name";
    private bool _sortAscending = true;

    public Func<string, Task<bool>>? ConfirmAction { get; set; }
    public Func<Task<string?>>? PickScriptAction { get; set; }
    public Func<Task<string?>>? PickVideoFileAction { get; set; }
    public Func<string, string, Task<string?>>? PromptAction { get; set; }
    public Func<Task>? OnScanCompleted { get; set; }

    /// <summary>
    /// Relocate gave the data to the number of the file that a scan had found: the queue goes to that one too.
    /// </summary>
    internal async Task MoveQueueToAsync(int oldId, string newPath)
    {
        if (await _mediaFileRepo.GetByPathAsync(newPath) is not { } row) return;
        var queued = _queue.Items.Where(q => q.Video.Id == oldId).ToList();
        if (queued.Count == 0) return;
        foreach (var item in queued) item.Video = row;
        if (RemoveGoneFromQueue != null) await RemoveGoneFromQueue(); // the open one gets its new number
    }

    /// <summary>The player also gives the video that is open its new number.</summary>
    public Func<Task>? RemoveGoneFromQueue { get; set; }

    internal IDispatcher Dispatcher => _dispatcher;
    internal ILogger<LibraryViewModel> Logger => _logger;

    public BatchObservableCollection<LibraryItemViewModel> Items { get; } = [];
    public ObservableCollection<LibraryRoot> Roots { get; } = [];
    public ObservableCollection<Playlist> Playlists { get; } = [];

    // Sort indicator properties for column headers
    public string SortIndicator_Name => GetSortIndicator("Name");
    public string SortIndicator_Watched => GetSortIndicator("Watched");
    public string SortIndicator_Script => GetSortIndicator("Script");
    public string SortIndicator_Duration => GetSortIndicator("Duration");
    public string SortIndicator_Type => GetSortIndicator("Type");
    public string SortIndicator_Folder => GetSortIndicator("Folder");
    public string SortIndicator_DateAdded => GetSortIndicator("Date Added");

    private string GetSortIndicator(string column)
    {
        if (_sortColumn != column) return column;
        return _sortAscending ? $"{column} \u25B2" : $"{column} \u25BC";
    }

    public LibraryViewModel(
        IDispatcher dispatcher,
        IPairingRepository pairingRepo,
        IPlaylistRepository playlistRepo,
        IMediaFileRepository mediaFileRepo,
        IFunscriptParser scriptParser,
        IThumbnailService thumbnailService,
        IQueueService queue,
        QueuePanelViewModel queuePanel,
        IPlaybackCoordinator coordinator,
        ILogger<LibraryViewModel> logger)
    {
        _dispatcher = dispatcher;
        _pairingRepo = pairingRepo;
        _playlistRepo = playlistRepo;
        _mediaFileRepo = mediaFileRepo;
        _scriptParser = scriptParser;
        _thumbnailService = thumbnailService;
        _queue = queue;
        _queuePanel = queuePanel;
        _coordinator = coordinator;
        _logger = logger;

        _ = LoadAsync();
    }

    public async Task RefreshAsync(bool checkFiles = false) => await LoadAsync(checkFiles);

    [RelayCommand]
    private async Task Load() => await LoadAsync();

    private static readonly TimeSpan FileCheckInterval = TimeSpan.FromMinutes(5);
    private HashSet<int> _checkedIds = [];
    private long _checkedAt;

    [ObservableProperty] private string _title = "Library";
    private void UpdateTitle() => Title = $"Library - {Plural.Of(Items.Count, "item")}";

    private bool _hasLook; // what the user chose the last time is shown; from now on a change is saved
    private static readonly string[] _sortColumns = ["Name", "Watched", "Script", "Duration", "Type", "Folder", "Date Added"];

    private async Task<string?> ReadLookAsync()
    {
        try { return await Task.Run(() => _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.LibraryLook))); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read how the library was shown");
            return null;
        }
    }

    private void ShowLook(string? look)
    {
        if (_hasLook) return;
        if (look?.Split(';') is [var view, var size, var column, var order])
        {
            IsGridView = view == "grid";
            if (int.TryParse(size, out var step) && step >= 1 && step <= _cardWidthPresets.Length) CardSizeStep = step;
            if (_sortColumns.Contains(column)) (_sortColumn, _sortAscending) = (column, order != "down");
            NotifySortIndicators();
        }
        _hasLook = true;
    }

    private Task _savingLook = Task.CompletedTask; // the last choice must be written last

    private async Task SaveLookAsync()
    {
        if (!_hasLook) return;
        var save = new SaveSettingCommand(SettingKeys.LibraryLook, $"{(IsGridView ? "grid" : "list")};{CardSizeStep};{_sortColumn};{(_sortAscending ? "up" : "down")}");
        var before = _savingLook;
        // Not on the thread of the window: a scan can hold the database, and Emergency Stop must work meanwhile.
        try { await (_savingLook = Task.Run(async () => { await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); await _dispatcher.SendAsync(save); })); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not save how the library is shown"); }
    }

    partial void OnCardSizeStepChanged(int value) => _ = SaveLookAsync();

    private int _loadsStarted, _loadShown;
    private readonly Dictionary<int, int> _removed = []; // the last load that can still have read this video

    private async Task LoadAsync(bool checkFiles = false)
    {
        var load = Interlocked.Increment(ref _loadsStarted);
        try
        {
            if (!_hasLook)
            {
                var look = await ReadLookAsync(); // first: with many videos the rest takes long, and the user can choose already
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => ShowLook(look));
            }

            // Run all DB queries on thread pool to keep UI responsive
            var videos = await Task.Run(() => _dispatcher.QueryAsync(new GetLibraryItemsQuery()));
            var roots = await Task.Run(() => _dispatcher.QueryAsync(new GetLibraryRootsQuery()));
            var pairings = await Task.Run(() => _pairingRepo.GetAllPairingsAsync());
            var scriptPaths = (await Task.Run(() => _mediaFileRepo.GetAllScriptsAsync()) ?? []).ToDictionary(m => m.Id, m => m.FullPath);
            var playlists = await Task.Run(() => _playlistRepo.GetAllAsync());

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Opening the page and a scan can both load: a slower, older list must not replace a newer one.
                if (load < _loadShown) return;
                _loadShown = load;
                var selectedId = SelectedItem?.MediaItem.Id;
                var pictures = new Dictionary<int, Avalonia.Media.Imaging.Bitmap>();
                var selected = _allItems.Where(i => i.IsSelected).Select(i => i.MediaItem.Id).ToHashSet();
                foreach (var old in _allItems)
                {
                    if (old.Thumbnail is not { } picture) continue;
                    old.Thumbnail = null;
                    pictures[old.MediaItem.Id] = picture;
                }

                _allItems = videos.Where(video => _removed.GetValueOrDefault(video.Id) < load).Select(video =>
                {
                    pairings.TryGetValue(video.Id, out var pairing);
                    pictures.Remove(video.Id, out var picture);
                    return new LibraryItemViewModel(video)
                    {
                        IsPaired = pairing != null && scriptPaths.ContainsKey(pairing.ScriptFileId),
                        ScriptPath = pairing == null ? null : scriptPaths.GetValueOrDefault(pairing.ScriptFileId),
                        PairingConfidence = pairing?.Confidence ?? 0,
                        IsManualPairing = pairing?.IsManual ?? false,
                        IsWatched = video.WatchedAt != null,
                        IsSelected = selected.Contains(video.Id), // a scan can end while the user checks videos
                        Thumbnail = picture
                    };
                }).ToList();
                foreach (var picture in pictures.Values) picture.Dispose();

                Roots.Clear();
                foreach (var root in roots)
                    Roots.Add(root);

                Playlists.Clear();
                foreach (var p in playlists)
                    Playlists.Add(p);

                UpdateLastSyncText(roots);
                ShowItems();
                // Back at the video the user was at, for example after watching it.
                SelectedItem = selectedId is { } id ? Items.FirstOrDefault(i => i.MediaItem.Id == id) : null;
                ReleaseHiddenPictures();
            });

            // Everything below looks at files on disk. The page reloads on every visit, so do that only when the
            // library changed or some time has passed.
            // Use the unfiltered query result so an active search filter never purges valid thumbnails.
            // And the newest list, also when a newer load was shown: an older one misses the pictures of new videos.
            var activeIds = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                _allItems.Where(i => !i.MediaItem.IsScript).Select(i => i.MediaItem.Id).ToHashSet());
            if (!checkFiles && activeIds.SetEquals(_checkedIds) && Stopwatch.GetElapsedTime(_checkedAt) < FileCheckInterval) return;
            _checkedIds = activeIds;
            _checkedAt = Stopwatch.GetTimestamp();

            // Clean up thumbnail files for items no longer in the library
            _ = Task.Run(() => _thumbnailService.DeleteOrphanedThumbnails(activeIds));

            // Refresh missing-file count in the background so the "Fix Missing" button reflects disk state
            _ = Task.Run(async () =>
            {
                try
                {
                    var missing = await _dispatcher.QueryAsync(new GetMissingFilesQuery());
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        MissingCount = missing.Count);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to compute missing file count");
                }
            });

            // Always generate .jpg files in the background so they are ready
            // before the user opens grid view (startup, scan, add folder)
            var pictureFiles = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token); // two loads can be here at once
            Interlocked.Exchange(ref _bgThumbnailCts, pictureFiles)?.Cancel();
            _ = EnsureThumbnailFilesAsync(pictureFiles.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load library");
            Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = "Error loading library");
        }
    }

    [RelayCommand]
    private Task ScanAll() => ScanAsync((progress, ct) => _dispatcher.SendAsync(new ScanLibraryCommand(progress), ct), _ => true);

    private readonly Queue<int> _waitingRoots = [];

    private Task ScanRoot(int rootId) =>
        ScanAsync((progress, ct) => _dispatcher.SendAsync(new ScanLibraryRootCommand(rootId, progress), ct), root => root.Id == rootId);

    private async Task ScanAsync(Func<IProgress<ScanProgress>, CancellationToken, Task> scan, Func<LibraryRoot, bool> scanned)
    {
        if (IsScanning) return;
        IsScanning = true;
        ScanStatus = "Scanning...";
        try
        {
            var skipped = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(); // each folder reports its own files
            var progress = new Progress<ScanProgress>(p =>
            {
                foreach (var file in p.ErrorFiles ?? []) skipped[file] = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!IsScanning) return;
                    ScanStatus = p.Errors > 0
                        ? $"Scanned {p.ProcessedFiles}/{p.TotalFiles} ({p.Errors} errors)"
                        : $"Scanned {p.ProcessedFiles}/{p.TotalFiles}";
                });
            });

            // Run scan on thread pool to keep UI responsive
            await Task.Run(() => scan(progress, _closing.Token));
            await LoadAsync(checkFiles: true);
            if (OnScanCompleted != null) await OnScanCompleted();
            ScanStatus = ScanResult(Roots.Where(scanned), [.. skipped.Keys.Order().Select(f => Path.GetFileName(f))]);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan failed");
            ScanStatus = "Scan failed";
        }
        finally
        {
            IsScanning = false;
        }
        if (!_closing.IsCancellationRequested && _waitingRoots.TryDequeue(out var next)) await ScanRoot(next);
    }

    /// <summary>A folder that is away is skipped without an error, so say it here.</summary>
    internal static string ScanResult(IEnumerable<LibraryRoot> roots, IReadOnlyList<string>? skippedFiles = null)
    {
        var missed = roots.Where(r => r.Status is "offline" or "error" or "partial" or "empty")
            .Select(r => r.Status switch
            {
                "partial" => $"a part of {r.Path}",
                "empty" => $"{r.Path} (empty; its videos stay in the library)",
                _ => r.Path,
            }).ToList();
        var result = missed.Count == 0 ? "Scan complete" : $"Scan complete, but not all folders could be read: {string.Join(", ", missed)}";
        if (skippedFiles is not { Count: > 0 }) return result;
        var more = skippedFiles.Count > 5 ? $" (+{skippedFiles.Count - 5} more)" : "";
        return $"{result}. {Plural.Of(skippedFiles.Count, "file")} skipped (in use or not readable): {string.Join(", ", skippedFiles.Take(5))}{more}";
    }

    /// <summary>
    /// Shows the folder picker; returns the chosen local path or null. Replaceable so UI tests can drive the real
    /// "Add Folder" button without an OS dialog.
    /// </summary>
    public Func<Window, Task<string?>> PickFolderAsync { get; set; } = async window =>
    {
        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Library Folder",
            AllowMultiple = false
        });
        return folders.Count > 0 ? folders[0].Path.LocalPath : null;
    };

    private readonly CancellationTokenSource _closing = new();

    /// <summary>A scan can hold the database while the position and the queue are saved.</summary>
    public void CancelScan() => _closing.Cancel();

    [RelayCommand]
    private async Task AddRoot(Window window)
    {
        try
        {
            var path = await PickFolderAsync(window);
            if (path != null) await AddFolderAsync(path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add library root");
            StatusText = $"Could not add the folder: {ex.Message}";
        }
    }

    /// <summary>A folder that the user picked, or dropped on the window.</summary>
    internal async Task AddFolderAsync(string path)
    {
        try
        {
            var rootId = await _dispatcher.SendAsync(new AddLibraryRootCommand(path));
            if (IsScanning)
            {
                // The running scan can have read the list of folders before this one was in it.
                _waitingRoots.Enqueue(rootId);
                await LoadAsync();
                StatusText = "Folder added. It is scanned after this scan.";
            }
            else await ScanRoot(rootId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add library root");
            StatusText = $"Could not add the folder: {ex.Message}";
        }
    }

    public Action<ProcessStartInfo> StartProcess { get; set; } = info => Process.Start(info)?.Dispose();

    [RelayCommand]
    private async Task ShowInFolder(LibraryItemViewModel? item)
    {
        if (item == null) return;
        var path = item.MediaItem.FullPath;
        try
        {
            // Not on the window's thread: a drive that is away can take long to answer.
            if (!await Task.Run(() => File.Exists(path)))
            {
                StatusText = "The file is not there. Its drive may not be connected.";
                return;
            }
            StartProcess(FileManagerFor(Path.GetFullPath(path))); // never read as an option
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show the file in its folder");
            StatusText = $"Could not open the folder: {ex.Message}";
        }
    }

    /// <summary>Explorer and Finder select the file; other systems open its folder.</summary>
    internal static ProcessStartInfo FileManagerFor(string path)
    {
        // Explorer reads its own command line: the quotes go around the path only.
        if (OperatingSystem.IsWindows())
            return new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{path}\"");
        var mac = OperatingSystem.IsMacOS();
        var info = new ProcessStartInfo(mac ? "open" : "xdg-open");
        if (mac) info.ArgumentList.Add("-R");
        info.ArgumentList.Add(mac ? path : Path.GetDirectoryName(path)!);
        return info;
    }

    [RelayCommand]
    private async Task RemoveRoot(LibraryRoot root)
    {
        var message = $"Remove library folder '{root.Path}'?\n\n" +
                      "All scanned media, pairings, playlist entries and playback history under this folder are removed from the library, except files that another library folder also holds.\n\n" +
                      "Files on disk are not deleted.";
        if (ConfirmAction != null && !await ConfirmAction(message))
            return;

        try
        {
            // Not on the window's thread: a big folder takes long, and Emergency Stop has to work meanwhile.
            await Task.Run(() => _dispatcher.SendAsync(new RemoveLibraryRootCommand(root.Id)));
            await (RemoveGoneFromQueue?.Invoke() ?? _queue.RemoveGoneAsync(_mediaFileRepo));
            await LoadAsync(checkFiles: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove library root");
            StatusText = $"Could not remove the folder: {ex.Message}";
        }
    }

    [RelayCommand]
    private Task PlayItem(LibraryItemViewModel item) => PlayVideoAsync(item.MediaItem, item.IsPaired);

    public int StopCount => _coordinator.StopCount;

    /// <summary>Plays this video alone, with its script when it has one.</summary>
    public async Task PlayVideoAsync(MediaItem video, bool paired = true)
    {
        var stops = _coordinator.StopCount;
        // Look up paired script for this video
        MediaItem? script = null;
        if (paired)
        {
            try { script = await _dispatcher.QueryAsync(new FindScriptForVideoQuery(video.Id)); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to find script for video"); }
        }

        if (_coordinator.StopCount != stops) return; // stopped meanwhile
        var queueItem = new QueueItem { Video = video, Script = script };
        OnPlaylistEnds?.Invoke();
        _queue.Clear();
        _queue.Enqueue([queueItem]);
        _queue.Next();
        OnPlaybackStarted?.Invoke();
    }

    /// <summary>Set by the main window: a playlist can have its own script settings, and this video is not of a playlist.</summary>
    public Action? OnPlaylistEnds { get; set; }

    /// <summary>Set by the main window: shows the video, which plays behind this page.</summary>
    public Action? OnPlaybackStarted { get; set; }

    [RelayCommand]
    private async Task DeleteItem(LibraryItemViewModel? item)
    {
        if (item == null) return;

        // Looked up before the question: a scan can pair another script while it is open.
        MediaItem? script = null;
        try { if (item.IsPaired) script = await _dispatcher.QueryAsync(new FindScriptForVideoQuery(item.MediaItem.Id)); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to find the paired script; it stays"); }
        var message = script != null
            ? $"Delete '{item.DisplayName}' and its paired script from disk?\n\nThis cannot be undone. Its history and its places in playlists are removed too."
            : $"Delete '{item.DisplayName}' from disk?\n\nThis cannot be undone. Its history and its places in playlists are removed too.";

        if (ConfirmAction != null && !await ConfirmAction(message))
            return;

        try
        {
            var itemsToDelete = new List<MediaItem> { item.MediaItem };
            if (script != null) itemsToDelete.Add(script);

            var gone = await _dispatcher.SendAsync(new DeleteMediaFilesCommand(itemsToDelete));

            // Only remove from UI if the file was actually deleted
            if (gone.Contains(item.MediaItem.Id))
            {
                RemoveFromList([item.MediaItem.Id]);
                StatusText = "";
                _thumbnailService.DeleteThumbnail(item.MediaItem.Id);
            }
            else
            {
                StatusText = "Could not delete. The file is in use, or its drive is not connected.";
                await OfferToRemoveAsync(item);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete item");
        }
    }

    /// <summary>
    /// A share whose clock is behind makes a deleted video look like one of a drive that is away, and the scan keeps it.
    /// Only the user knows which it is.
    /// </summary>
    private async Task OfferToRemoveAsync(LibraryItemViewModel item)
    {
        var path = item.MediaItem.FullPath;
        if (ConfirmAction == null || !await Task.Run(() => !File.Exists(path) && Directory.Exists(Path.GetDirectoryName(path)))) return;
        if (!await ConfirmAction($"'{item.DisplayName}' is not there, but its folder is.\n\nRemove it from the library only? Its history and its places in playlists are removed too. Choose Cancel if it is on a drive that is not connected."))
            return;
        await _dispatcher.SendAsync(new RemoveMediaFromLibraryCommand(item.MediaItem));
        RemoveFromList([item.MediaItem.Id]);
        _thumbnailService.DeleteThumbnail(item.MediaItem.Id);
        StatusText = $"Removed '{item.DisplayName}' from library";
    }

    [RelayCommand]
    private async Task MarkWatched(LibraryItemViewModel? item)
    {
        if (item == null) return;
        try
        {
            await _dispatcher.SendAsync(new ToggleWatchedCommand(item.MediaItem.Id, true));
            item = InList(item);
            item.MediaItem.WatchedAt = DateTime.UtcNow;
            item.IsWatched = true;
            _queuePanel.MarkWatched(item.MediaItem.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to mark as watched");
        }
    }

    [RelayCommand]
    private async Task AddToQueue(LibraryItemViewModel? item)
    {
        if (item == null) return;
        MediaItem? script = null;
        if (item.IsPaired)
        {
            try { script = await _dispatcher.QueryAsync(new FindScriptForVideoQuery(item.MediaItem.Id)); }
            catch (Exception ex) { _logger.LogDebug(ex, "Pairing lookup failed"); }
        }
        _queue.Enqueue([new QueueItem { Video = item.MediaItem, Script = script }]);
        StatusText = $"Added '{item.DisplayName}' to queue";
    }

    [RelayCommand]
    private async Task PlayNextItem(LibraryItemViewModel? item)
    {
        if (item == null) return;
        MediaItem? script = null;
        if (item.IsPaired)
        {
            try { script = await _dispatcher.QueryAsync(new FindScriptForVideoQuery(item.MediaItem.Id)); }
            catch (Exception ex) { _logger.LogDebug(ex, "Pairing lookup failed"); }
        }
        _queue.EnqueueNext(new QueueItem { Video = item.MediaItem, Script = script });
        StatusText = $"'{item.DisplayName}' will play next";
    }

    /// <summary>The checked videos when the menu was opened on one of them, otherwise only that one.</summary>
    private List<LibraryItemViewModel> ItemsOfMenu()
    {
        if (MenuItem is not { } clicked || InList(clicked).IsSelected) return Items.Where(i => i.IsSelected).ToList();
        return [clicked];
    }

    /// <summary>The row that is shown now for the same video: a reload makes new rows.</summary>
    private LibraryItemViewModel InList(LibraryItemViewModel item) =>
        _allItems.FirstOrDefault(i => i.MediaItem.Id == item.MediaItem.Id) ?? item;

    [RelayCommand]
    private async Task CreatePlaylistAndAdd()
    {
        var itemsToAdd = ItemsOfMenu();
        if (itemsToAdd.Count == 0) return;

        try
        {
            var defaultName = $"Playlist ({DateTime.Now:MMM d HH:mm})";
            var playlistName = PromptAction != null
                ? await PromptAction("Enter playlist name:", defaultName)
                : defaultName;
            if (string.IsNullOrWhiteSpace(playlistName)) return;
            var playlistId = await Task.Run(() => _playlistRepo.CreateAsync(playlistName));
            var ids = itemsToAdd.Select(i => i.MediaItem.Id).ToList();
            await Task.Run(() => _playlistRepo.AddItemsBatchAsync(playlistId, ids));

            // Refresh playlists so the new one appears in future menus
            var playlists = await Task.Run(() => _playlistRepo.GetAllAsync());
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                Playlists.Clear();
                foreach (var p in playlists) Playlists.Add(p);
            });

            StatusText = $"Created '{playlistName}' with {Plural.Of(ids.Count, "item")}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create playlist");
            StatusText = "Failed to create playlist";
        }
    }

    [RelayCommand]
    private async Task AddToPlaylist(Playlist? playlist)
    {
        if (playlist == null) return;

        var itemsToAdd = ItemsOfMenu();
        if (itemsToAdd.Count == 0) return;

        try
        {
            var ids = itemsToAdd.Select(i => i.MediaItem.Id).ToList();
            var added = await Task.Run(() => _playlistRepo.AddItemsBatchAsync(playlist.Id, ids));
            var skipped = itemsToAdd.Count - added;
            StatusText = skipped > 0
                ? $"Added {added} to '{playlist.Name}' ({skipped} already in playlist)"
                : $"Added {Plural.Of(added, "item")} to '{playlist.Name}'";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add to playlist");
            StatusText = "Failed to add to playlist";
        }
    }

    [RelayCommand]
    private async Task MarkUnwatched(LibraryItemViewModel? item)
    {
        if (item == null) return;
        try
        {
            await _dispatcher.SendAsync(new ToggleWatchedCommand(item.MediaItem.Id, false));
            item = InList(item);
            item.MediaItem.WatchedAt = null;
            item.IsWatched = false;
            _queuePanel.MarkUnwatched(item.MediaItem.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to mark as unwatched");
        }
    }

    [RelayCommand]
    private async Task PairWithScript(LibraryItemViewModel? item)
    {
        if (item == null || PickScriptAction == null) return;
        try
        {
            var scriptPath = await PickScriptAction();
            if (string.IsNullOrEmpty(scriptPath)) return;

            // Find the script in media_files by path
            var scriptFile = await Task.Run(() => _mediaFileRepo.GetByPathAsync(scriptPath));
            if (scriptFile is null or { MissingSince: not null })
            {
                StatusText = "Script not in library — scan first or add the folder";
                return;
            }
            if (!scriptFile.IsScript)
            {
                StatusText = "That file is not a script";
                return;
            }

            await _pairingRepo.UpsertAsync(item.MediaItem.Id, scriptFile.Id, isManual: true, confidence: 1.0);
            item = InList(item);
            item.IsPaired = true;
            item.PairingConfidence = 1.0;
            item.IsManualPairing = true;
            item.ScriptPath = scriptFile.FullPath;
            if (SelectedItem?.MediaItem.Id == item.MediaItem.Id) _ = LoadPreviewScriptAsync(item);
            StatusText = $"Manually paired '{item.DisplayName}' with '{Path.GetFileName(scriptPath)}'{NextTimeNote(item)}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to pair with script");
            StatusText = "Failed to pair with script";
        }
    }

    [RelayCommand]
    private async Task FindDuplicates()
    {
        if (IsDuplicateScan) return;
        using var closed = _duplicateScan = new CancellationTokenSource();
        IsDuplicateScan = true;
        DuplicateStatus = "Scanning for duplicates...";
        ShowMissingFiles = false;
        ShowDuplicates = true;

        try
        {
            var groups = await Task.Run(() => _dispatcher.QueryAsync(new FindDuplicatesQuery(), closed.Token));

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (closed.IsCancellationRequested) return;
                DuplicateGroups.Clear();
                foreach (var g in groups)
                {
                    DuplicateGroups.Add(new DuplicateGroupViewModel
                    {
                        FileSize = g.FileSize,
                        Items = g.Items.Select(i => new LibraryItemViewModel(i)
                        {
                            IsWatched = i.WatchedAt != null
                        }).ToList()
                    });
                }

                DuplicateStatus = groups.Count > 0
                    ? $"Found {Plural.Of(groups.Count, "duplicate group")} ({Plural.Of(groups.Sum(g => g.Items.Count), "file")})"
                    : "No duplicates found";
            });
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { /* the user closed it */ }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Duplicate scan failed");
            DuplicateStatus = "Duplicate scan failed";
        }
        finally
        {
            _duplicateScan = null;
            IsDuplicateScan = false;
        }
    }

    private CancellationTokenSource? _duplicateScan;

    /// <summary>Where the video can be played or deleted.</summary>
    [RelayCommand]
    private void ShowInLibrary(LibraryItemViewModel? item)
    {
        if (item == null) return;
        CloseDuplicates();
        SearchText = "";
        SelectedItem = Items.FirstOrDefault(i => i.MediaItem.Id == item.MediaItem.Id);
    }

    [RelayCommand]
    private void CloseDuplicates()
    {
        _duplicateScan?.Cancel();
        ShowDuplicates = false;
        DuplicateGroups.Clear();
        DuplicateStatus = string.Empty;
    }

    [RelayCommand]
    private async Task ShowMissingFilesPanel()
    {
        CloseDuplicates(); // one list at a time: they cover each other
        StatusText = "Checking for missing files..."; // a slow drive takes long to answer
        List<MediaItem> missing;
        try { missing = await Task.Run(() => _dispatcher.QueryAsync(new GetMissingFilesQuery())); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to check for missing files");
            StatusText = $"Could not check for missing files: {ex.Message}";
            return;
        }
        MissingFiles.Clear();
        foreach (var item in missing)
            MissingFiles.Add(new MissingFileViewModel(item, this));
        MissingCount = MissingFiles.Count;
        ShowMissingFiles = MissingFiles.Count > 0;
        StatusText = ShowMissingFiles ? "" : "No files are missing";
    }

    internal void RemoveMissingFile(MissingFileViewModel file)
    {
        MissingFiles.Remove(file);
        MissingCount = MissingFiles.Count;
        if (MissingCount == 0) ShowMissingFiles = false;
    }

    [RelayCommand]
    private void CloseMissingFiles() { ShowMissingFiles = false; }

    [RelayCommand]
    private async Task SetScriptOffset(LibraryItemViewModel? item)
    {
        if (item == null) return;
        var pairing = item.IsPaired ? await _pairingRepo.GetForVideoAsync(item.MediaItem.Id) : null;
        if (pairing == null)
        {
            StatusText = $"'{item.DisplayName}' has no script. Pair it with a script first.";
            return;
        }
        var current = pairing.OffsetMs.ToString(CultureInfo.InvariantCulture);
        var input = PromptAction != null
            ? await PromptAction.Invoke(
                $"Offset in ms for this video's script, from -500 to 500 (current: {current}).\nDevice late? Use +. Device early? Use -.",
                current)
            : null;
        if (input == null) return;
        if (!int.TryParse(input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var offsetMs))
        {
            StatusText = "Offset must be a whole number of milliseconds";
            return;
        }
        if (offsetMs is < -500 or > 500) // the range of the slider in the player
        {
            StatusText = "Offset must be between -500 and 500 ms";
            return;
        }
        try
        {
            await _dispatcher.SendAsync(
                new UpdatePairingOffsetCommand(item.MediaItem.Id, pairing.ScriptFileId, offsetMs));
            StatusText = $"Saved script offset: {offsetMs} ms{NextTimeNote(item)}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save the script offset");
            StatusText = $"Offset not saved: {ex.Message}";
        }
    }

    /// <summary>The player keeps the script and offset that it opened the video with.</summary>
    private string NextTimeNote(LibraryItemViewModel item) =>
        _queue.CurrentItem?.Video.Id == item.MediaItem.Id ? ". It is used the next time this video opens." : "";

    private bool _showsSelection; // the box follows the videos, not the other way round

    partial void OnSelectAllCheckedChanged(bool value)
    {
        if (_showsSelection) return;
        if (value)
        {
            foreach (var item in Items)
                item.IsSelected = true;
        }
        else
        {
            foreach (var item in _allItems)
                item.IsSelected = false;
        }
        UpdateSelectionState();
    }

    [RelayCommand]
    private void DeselectAll()
    {
        // Deselect all items including those filtered out by search
        foreach (var item in _allItems)
            item.IsSelected = false;
        foreach (var item in Items)
            item.IsSelected = false;
        SelectAllChecked = false;
        UpdateSelectionState();
    }

    private async Task<IReadOnlyDictionary<int, MediaItem>> FindScriptsAsync(List<LibraryItemViewModel> items)
    {
        var ids = items.Where(i => i.IsPaired).Select(i => i.MediaItem.Id).ToList();
        if (ids.Count == 0) return new Dictionary<int, MediaItem>();
        try { return await Task.Run(() => _dispatcher.QueryAsync(new FindScriptsForVideosQuery(ids))); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Script lookup failed");
            return new Dictionary<int, MediaItem>();
        }
    }

    [RelayCommand]
    private async Task AddSelectedToQueue()
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;

        var scripts = await FindScriptsAsync(selected);
        var queueItems = selected
            .Select(i => new QueueItem { Video = i.MediaItem, Script = scripts.GetValueOrDefault(i.MediaItem.Id) }).ToList();
        _queue.Enqueue(queueItems);
        StatusText = $"Added {Plural.Of(selected.Count, "item")} to queue";
    }

    [RelayCommand]
    private Task MarkSelectedWatched() => MarkSelectedAsync(true);

    [RelayCommand]
    private Task MarkSelectedUnwatched() => MarkSelectedAsync(false);

    private async Task MarkSelectedAsync(bool watched)
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;
        var word = watched ? "watched" : "unwatched";
        try
        {
            await _dispatcher.SendAsync(new ToggleWatchedCommand(selected.Select(i => i.MediaItem.Id).ToList(), watched));
            var rows = _allItems.ToDictionary(i => i.MediaItem.Id); // InList for each one takes minutes with many videos
            foreach (var item in selected.Select(i => rows.GetValueOrDefault(i.MediaItem.Id, i)))
            {
                item.MediaItem.WatchedAt = watched ? DateTime.UtcNow : null;
                item.IsWatched = watched;
            }
            _queuePanel.MarkWatched(selected.Select(i => i.MediaItem.Id).ToHashSet(), watched);
            StatusText = $"Marked {Plural.Of(selected.Count, "item")} as {word}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to mark {Count} videos as {Word}", selected.Count, word);
            StatusText = $"Could not mark the videos as {word}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteSelected()
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;

        try
        {
            var itemsToDelete = new List<MediaItem>();
            var seenScriptIds = new HashSet<int>();
            int scriptCount = 0;
            var scripts = await FindScriptsAsync(selected);
            foreach (var item in selected)
            {
                itemsToDelete.Add(item.MediaItem);
                if (scripts.TryGetValue(item.MediaItem.Id, out var script) && seenScriptIds.Add(script.Id))
                {
                    itemsToDelete.Add(script);
                    scriptCount++;
                }
            }

            var message = scriptCount > 0
                ? $"Delete {Plural.Of(selected.Count, "item")} and {scriptCount} paired {(scriptCount == 1 ? "script" : "scripts")} from disk?\n\nThis cannot be undone. Their history and their places in playlists are removed too."
                : $"Delete {Plural.Of(selected.Count, "item")} from disk?\n\nThis cannot be undone. Their history and their places in playlists are removed too.";
            if (ConfirmAction != null && !await ConfirmAction(message))
                return;

            var gone = await _dispatcher.SendAsync(new DeleteMediaFilesCommand(itemsToDelete));

            var deleted = selected.Where(i => gone.Contains(i.MediaItem.Id)).ToList();
            var failedCount = selected.Count - deleted.Count;
            RemoveFromList(deleted.Select(i => i.MediaItem.Id).ToHashSet());
            foreach (var item in deleted)
                _thumbnailService.DeleteThumbnail(item.MediaItem.Id);

            StatusText = failedCount > 0
                ? $"Deleted {Plural.Of(deleted.Count, "item")}, {failedCount} could not be deleted (in use, or the drive is not connected)"
                : $"Deleted {Plural.Of(deleted.Count, "item")}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete selected items");
        }
    }

    [RelayCommand]
    private async Task AddSelectedToPlaylist(Playlist? playlist)
    {
        if (playlist == null) return;
        var selected = Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;

        try
        {
            var ids = selected.Select(i => i.MediaItem.Id).ToList();
            var added = await Task.Run(() => _playlistRepo.AddItemsBatchAsync(playlist.Id, ids));
            var skipped = selected.Count - added;
            StatusText = skipped > 0
                ? $"Added {added} to '{playlist.Name}' ({skipped} already in playlist)"
                : $"Added {Plural.Of(added, "item")} to '{playlist.Name}'";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add selected to playlist");
        }
    }

    public void OnItemSelectionChanged()
    {
        UpdateSelectionState();
    }

    private void UpdateSelectionState()
    {
        var count = Items.Count(i => i.IsSelected);
        SelectedCount = count;
        HasSelection = count > 0;
        _showsSelection = true;
        SelectAllChecked = count > 0 && count == Items.Count;
        _showsSelection = false;
    }

    [RelayCommand]
    private void SortBy(string column)
    {
        if (_sortColumn == column)
            _sortAscending = !_sortAscending;
        else
        {
            _sortColumn = column;
            _sortAscending = true;
        }
        _ = SaveLookAsync();

        NotifySortIndicators();
        ShowItemsAgain();
    }

    /// <summary>The same videos in another order: the selected one stays selected.</summary>
    private void ShowItemsAgain()
    {
        var selected = SelectedItem;
        ShowItems();
        if (selected != null && Items.Contains(selected)) SelectedItem = selected;
    }

    private void NotifySortIndicators()
    {
        OnPropertyChanged(nameof(SortIndicator_Name));
        OnPropertyChanged(nameof(SortIndicator_Watched));
        OnPropertyChanged(nameof(SortIndicator_Script));
        OnPropertyChanged(nameof(SortIndicator_Duration));
        OnPropertyChanged(nameof(SortIndicator_Type));
        OnPropertyChanged(nameof(SortIndicator_Folder));
        OnPropertyChanged(nameof(SortIndicator_DateAdded));
    }

    /// <summary>Shows the videos that match the search, in the chosen order, with one update of the list.</summary>
    private void ShowItems()
    {
        var search = SearchText;
        var matching = string.IsNullOrWhiteSpace(search)
            ? _allItems
            : _allItems.Where(i =>
                TextMatch.Contains(i.DisplayName, search) || TextMatch.Contains(i.Folder, search));

        var sorted = _sortColumn switch
        {
            "Name" => _sortAscending
                ? matching.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                : matching.OrderByDescending(i => i.DisplayName, StringComparer.OrdinalIgnoreCase),
            "Watched" => _sortAscending
                ? matching.OrderBy(i => i.IsWatched)
                : matching.OrderByDescending(i => i.IsWatched),
            "Script" => _sortAscending
                ? matching.OrderBy(i => i.IsPaired)
                : matching.OrderByDescending(i => i.IsPaired),
            "Duration" => _sortAscending
                ? matching.OrderBy(i => i.MediaItem.DurationMs ?? 0)
                : matching.OrderByDescending(i => i.MediaItem.DurationMs ?? 0),
            "Type" => _sortAscending
                ? matching.OrderBy(i => i.Extension, StringComparer.OrdinalIgnoreCase)
                : matching.OrderByDescending(i => i.Extension, StringComparer.OrdinalIgnoreCase),
            "Folder" => _sortAscending
                ? matching.OrderBy(i => i.Folder, StringComparer.OrdinalIgnoreCase)
                : matching.OrderByDescending(i => i.Folder, StringComparer.OrdinalIgnoreCase),
            "Date Added" => _sortAscending
                ? matching.OrderBy(i => i.MediaItem.CreatedAt)
                : matching.OrderByDescending(i => i.MediaItem.CreatedAt),
            _ => matching.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
        };

        Items.ReplaceAll(sorted.ToList());
        UpdateTitle();
        StatusText = "";
        UpdateEmpty();
        UpdateSelectionState(); // the buttons for the selection only act on videos that are shown
    }

    private void UpdateEmpty()
    {
        IsEmpty = Items.Count == 0;
        EmptyText = Roots.Count == 0 ? "Add a folder with videos to begin, or drop one on this window."
            : _allItems.Count > 0 ? "No video matches your search."
            : $"No videos in your library folders. HandyPlayer finds {string.Join(", ", LibraryIndexer.VideoTypes)}.";
    }

    private void UpdateLastSyncText(List<LibraryRoot> roots)
    {
        var mostRecent = roots
            .Where(r => r.LastScan.HasValue)
            .OrderByDescending(r => r.LastScan!.Value)
            .FirstOrDefault();

        if (mostRecent?.LastScan is { } lastScan)
        {
            var localTime = lastScan.Kind == DateTimeKind.Utc
                ? lastScan.ToLocalTime()
                : lastScan;
            var elapsed = DateTime.UtcNow - lastScan.ToUniversalTime(); // local time jumps in spring and autumn
            LastSyncText = elapsed.TotalMinutes < 1 ? "Synced just now"
                : elapsed.TotalMinutes < 60 ? $"Synced {(int)elapsed.TotalMinutes}m ago"
                : elapsed.TotalHours < 24 ? $"Synced {(int)elapsed.TotalHours}h ago"
                : $"Synced {localTime:g}";
        }
        else
        {
            LastSyncText = "Never synced";
        }
    }

    private List<LibraryItemViewModel> _allItems = [];

    partial void OnSelectedItemChanged(LibraryItemViewModel? value)
    {
        _ = LoadPreviewScriptAsync(value);
    }

    private int _previewVersion;

    private async Task LoadPreviewScriptAsync(LibraryItemViewModel? item)
    {
        var version = ++_previewVersion; // a slow file must not replace the script of a video selected later
        if (item == null || !item.IsPaired)
        {
            PreviewScript = null;
            HasPreviewScript = false;
            return;
        }

        try
        {
            var script = await _dispatcher.QueryAsync(new FindScriptForVideoQuery(item.MediaItem.Id));
            if (script != null && await Task.Run(() => File.Exists(script.FullPath)))
            {
                var doc = await Task.Run(() => _scriptParser.ParseFileAsync(script.FullPath));
                if (version != _previewVersion) return;
                PreviewScript = doc;
                HasPreviewScript = doc.Actions.Count > 1;
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load preview script");
        }

        if (version != _previewVersion) return;
        PreviewScript = null;
        HasPreviewScript = false;
    }

    partial void OnIsGridViewChanged(bool value)
    {
        _ = SaveLookAsync();
        foreach (var item in _cards.Keys.ToList())
        {
            if (value) StartLoading(item, _cards[item].Views);
            else ReleasePicture(item);
        }
    }

    internal int ShownCards => _cards.Count;

    /// <summary>A card came on screen: load its picture.</summary>
    public void ShowCard(LibraryItemViewModel item)
    {
        if (_cards.TryGetValue(item, out var shown)) _cards[item] = shown with { Views = shown.Views + 1 };
        else StartLoading(item, views: 1);
    }

    private void StartLoading(LibraryItemViewModel item, int views)
    {
        if (_cards.TryGetValue(item, out var old)) old.Load.Cancel();
        var cts = new CancellationTokenSource();
        _cards[item] = (cts, views);
        if (IsGridView && item.Thumbnail == null && !item.MediaItem.IsScript) _ = LoadPictureAsync(item, cts.Token);
    }

    /// <summary>A card left the screen: free its picture.</summary>
    public void HideCard(LibraryItemViewModel item)
    {
        if (!_cards.TryGetValue(item, out var card)) return;
        if (card.Views > 1)
        {
            _cards[item] = card with { Views = card.Views - 1 };
            return;
        }
        _cards.Remove(item);
        card.Load.Cancel();
        // A new search or a deleted video builds all cards again: keep the pictures of those that come back at once.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_cards.ContainsKey(item)) ReleasePicture(item);
        }, DispatcherPriority.Background);
    }

    private void ReleasePicture(LibraryItemViewModel item)
    {
        if (_cards.TryGetValue(item, out var card)) card.Load.Cancel();
        var picture = item.Thumbnail;
        item.Thumbnail = null;
        picture?.Dispose();
    }

    private void ReloadPicture(LibraryItemViewModel item)
    {
        ReleasePicture(item);
        if (_cards.TryGetValue(item, out var card)) StartLoading(item, card.Views);
    }

    /// <summary>After a reload, pictures move to the new items. Free those that did not come on screen again.</summary>
    private void ReleaseHiddenPictures() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        foreach (var item in _allItems)
            if (item.Thumbnail != null && !_cards.ContainsKey(item)) ReleasePicture(item);
    }, DispatcherPriority.Background);

    private async Task LoadPictureAsync(LibraryItemViewModel item, CancellationToken ct)
    {
        try
        {
            var picture = await Task.Run(async () =>
            {
                var path = await _thumbnailService.GetOrGenerateThumbnailAsync(item.MediaItem.Id, item.MediaItem.FullPath, ct);
                return path == null || ct.IsCancellationRequested ? null : new Avalonia.Media.Imaging.Bitmap(path);
            }, ct);
            if (picture == null) return;
            // Back on the UI thread, where cards are shown and hidden.
            if (ct.IsCancellationRequested || item.Thumbnail != null) picture.Dispose();
            else item.Thumbnail = picture;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load the picture of {Id}", item.MediaItem.Id);
        }
    }

    /// <summary>
    /// Generates .jpg thumbnail files for all non-script items without loading
    /// them as Bitmaps. Runs in the background regardless of grid view state so
    /// thumbnails are ready on disk before the user opens grid view.
    /// </summary>
    internal void RemoveMediaItemFromList(int mediaItemId) => RemoveFromList([mediaItemId]);

    /// <summary>By id: a reload during a question replaced the rows that were chosen.</summary>
    private void RemoveFromList(HashSet<int> ids)
    {
        var gone = _allItems.Concat(Items).Where(i => ids.Contains(i.MediaItem.Id)).Distinct().ToList();
        if (gone.Count > 20) Items.ReplaceAll(Items.Where(i => !ids.Contains(i.MediaItem.Id)).ToList());
        else foreach (var item in gone) Items.Remove(item);
        _allItems.RemoveAll(i => ids.Contains(i.MediaItem.Id));
        var queued = _queue.Items.Where(q => ids.Contains(q.Video.Id)).ToHashSet();
        if (queued.Count > 0) _queue.Remove(queued);
        foreach (var id in ids) _removed[id] = Volatile.Read(ref _loadsStarted);
        foreach (var item in gone)
        {
            var thumb = item.Thumbnail;
            item.Thumbnail = null;
            thumb?.Dispose();
        }
        UpdateTitle();
        UpdateEmpty();
        UpdateSelectionState();
    }

    private async Task EnsureThumbnailFilesAsync(CancellationToken ct)
    {
        var items = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () => _allItems.Where(i => !i.MediaItem.IsScript).ToList());
        var lengths = 0;
        try
        {
            await Parallel.ForEachAsync(items,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                async (item, token) =>
                {
                    try
                    {
                        var video = item.MediaItem;
                        if (await _thumbnailService.PrepareAsync(video.Id, video.FullPath, video.DurationMs is not > 0, token) is not { } length)
                            return;
                        await _dispatcher.SendAsync(new SaveVideoDurationCommand(video.Id, video.FileSize, length));
                        Interlocked.Increment(ref lengths);
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            // The page can have been loaded again meanwhile, with new items.
                            if (_allItems.Find(i => i.MediaItem.Id == video.Id) is { } shown && shown.MediaItem.FileSize == video.FileSize)
                            {
                                shown.SetDuration(length);
                                ReloadPicture(shown); // of another file, when the video was replaced
                            }
                            _queuePanel.SetDuration(video.Id, length);
                        });
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Background thumbnail generation failed for {Id}", item.MediaItem.Id);
                    }
                });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogDebug(ex, "Background thumbnail generation loop failed"); }
        if (lengths > 0)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_sortColumn == "Duration") ShowItemsAgain(); });
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    [RelayCommand(CanExecute = nameof(CanGrowCards))]
    private void GrowCards() => CardSizeStep++;
    private bool CanGrowCards() => CardSizeStep < 5;

    [RelayCommand(CanExecute = nameof(CanShrinkCards))]
    private void ShrinkCards() => CardSizeStep--;
    private bool CanShrinkCards() => CardSizeStep > 1;

    partial void OnSearchTextChanged(string value) => ShowItems();
}

public partial class LibraryItemViewModel : ObservableObject
{
    public MediaItem MediaItem { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PairingStatus))]
    [NotifyPropertyChangedFor(nameof(PairingHint))]
    private bool _isPaired;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PairingStatus))]
    [NotifyPropertyChangedFor(nameof(PairingHint))]
    private double _pairingConfidence;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PairingStatus))]
    [NotifyPropertyChangedFor(nameof(PairingHint))]
    private bool _isManualPairing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PairingHint))]
    private string? _scriptPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WatchedStatus))]
    private bool _isWatched;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _thumbnail;

    public string DisplayName => MediaItem.Filename;
    public string Folder { get; }
    public string Extension => MediaItem.Extension;
    public string DateAddedDisplay => DateTime.SpecifyKind(MediaItem.CreatedAt, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd");

    /// <summary>What <see cref="PairingStatus"/> means, for a tooltip.</summary>
    public string PairingHint => !IsPaired ? "No script found for this video. To choose one: right-click, Pair with Script."
        : ScriptPath == null ? PairingReason : $"{PairingReason}\n{ScriptPath}";

    private string PairingReason => IsManualPairing ? "You chose this script yourself"
        : PairingConfidence >= 1 ? "The script has the same name as the video"
        : PairingConfidence >= 0.9 ? "The script is in the same folder and has almost the same name"
        : "The script has almost the same name, but it is in another folder. To choose another: right-click, Pair with Script.";

    public string PairingStatus
    {
        get
        {
            if (!IsPaired) return "No script";
            return IsManualPairing || PairingConfidence >= 0.9 ? "Script" : "Check script"; // from another folder
        }
    }

    public string WatchedStatus
    {
        get
        {
            if (!IsWatched || MediaItem.WatchedAt == null) return "";
            var local = MediaItem.WatchedAt.Value.Kind == DateTimeKind.Utc
                ? MediaItem.WatchedAt.Value.ToLocalTime()
                : MediaItem.WatchedAt.Value;
            var elapsed = DateTime.UtcNow - MediaItem.WatchedAt.Value.ToUniversalTime(); // local time jumps in spring and autumn
            if (elapsed.TotalMinutes < 1) return "Just now";
            if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes}m ago";
            if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours}h ago";
            if (elapsed.TotalDays < 7) return $"{(int)elapsed.TotalDays}d ago";
            return local.ToString("MMM d");
        }
    }

    internal void SetDuration(long durationMs)
    {
        MediaItem.DurationMs = durationMs;
        OnPropertyChanged(nameof(DurationDisplay));
    }

    public string DurationDisplay
    {
        get
        {
            if (MediaItem.DurationMs is not > 0) return "";
            var ts = TimeSpan.FromMilliseconds(MediaItem.DurationMs.Value);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
    }

    public LibraryItemViewModel(MediaItem mediaItem)
    {
        MediaItem = mediaItem;
        Folder = Path.GetDirectoryName(mediaItem.FullPath) ?? "";
    }
}

public class DuplicateGroupViewModel
{
    public long FileSize { get; init; }
    public List<LibraryItemViewModel> Items { get; init; } = [];

    public string SizeDisplay
    {
        get
        {
            if (FileSize < 1024) return $"{FileSize} B";
            if (FileSize < 1024 * 1024) return $"{FileSize / 1024.0:F1} KB";
            if (FileSize < 1024L * 1024 * 1024) return $"{FileSize / (1024.0 * 1024):F1} MB";
            return $"{FileSize / (1024.0 * 1024 * 1024):F2} GB";
        }
    }
}

public partial class MissingFileViewModel : ObservableObject
{
    public MediaItem MediaItem { get; }
    private readonly LibraryViewModel _parent;

    public string DisplayName => Path.GetFileName(MediaItem.ShownPath); // a video and its script can both be missing
    public string FullPath    => MediaItem.FullPath;

    public MissingFileViewModel(MediaItem item, LibraryViewModel parent)
    {
        MediaItem = item;
        _parent   = parent;
    }

    [RelayCommand]
    private async Task Relocate()
    {
        var pick = MediaItem.IsScript ? _parent.PickScriptAction : _parent.PickVideoFileAction;
        var file = pick != null ? await pick() : null;
        if (file == null) return;
        try
        {
            await _parent.Dispatcher.SendAsync(new RelocateMediaFileCommand(MediaItem.Id, file));
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            _parent.StatusText = "That file is already in the library.";
            return;
        }
        catch (Exception ex)
        {
            _parent.Logger.LogError(ex, "Failed to relocate media file {Id} to {Path}", MediaItem.Id, file);
            _parent.StatusText = $"Failed to relocate file: {ex.Message}";
            return;
        }

        await _parent.MoveQueueToAsync(MediaItem.Id, file);
        _parent.RemoveMissingFile(this);
        await _parent.RefreshAsync(checkFiles: true);
        _parent.StatusText = $"Relocated '{DisplayName}'";
    }

    /// <summary>Without its mark gone it would be in no list until the next scan.</summary>
    private async Task KeepReturnedAsync()
    {
        if (MediaItem.MissingSince != null)
        {
            if (!await Task.Run(() => LibraryIndexer.IsStillThere(MediaItem)))
            {
                _parent.StatusText = $"Another file is at the path of '{DisplayName}' now. Scan the library.";
                return;
            }
            try { await _parent.Dispatcher.SendAsync(new RelocateMediaFileCommand(MediaItem.Id, FullPath)); }
            catch (Exception ex)
            {
                _parent.Logger.LogError(ex, "Failed to bring back media file {Id}", MediaItem.Id);
                _parent.StatusText = $"Could not bring the file back: {ex.Message}";
                return;
            }
        }
        _parent.RemoveMissingFile(this);
        await _parent.RefreshAsync(checkFiles: true);
        _parent.StatusText = $"'{DisplayName}' is there again, so it stays in the library";
    }

    [RelayCommand]
    private async Task Remove()
    {
        if (_parent.ConfirmAction != null && !await _parent.ConfirmAction(
                $"Remove '{DisplayName}' from the library?\n\nIts pairing, playlist entries and playback history are removed too.")) return;
        if (await Task.Run(() => File.Exists(FullPath))) // a network folder that is gone can take long to answer
        {
            await KeepReturnedAsync();
            return;
        }
        try
        {
            await _parent.Dispatcher.SendAsync(new RemoveMediaFromLibraryCommand(MediaItem));
            _parent.RemoveMissingFile(this);
            _parent.RemoveMediaItemFromList(MediaItem.Id);
            _parent.StatusText = $"Removed '{DisplayName}' from library";
        }
        catch (Exception ex)
        {
            _parent.Logger.LogError(ex, "Failed to remove media item {Id} from library", MediaItem.Id);
            _parent.StatusText = $"Failed to remove '{DisplayName}': {ex.Message}";
        }
    }
}
