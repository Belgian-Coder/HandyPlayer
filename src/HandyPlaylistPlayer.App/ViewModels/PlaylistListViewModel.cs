using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;
using HandyPlaylistPlayer.Core.Features.Playlists.CreatePlaylist;
using HandyPlaylistPlayer.Core.Features.Playlists.DeletePlaylist;
using HandyPlaylistPlayer.Core.Features.Playlists.GetAllPlaylists;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptForVideo;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryItems;
using HandyPlaylistPlayer.Core.Features.Playlists.GetPlaylistItems;
using HandyPlaylistPlayer.Core.Features.Playlists.RemovePlaylistItem;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.App.ViewModels;

public partial class PlaylistListViewModel : ObservableObject
{
    private readonly IDispatcher _dispatcher;
    private readonly IPlaylistRepository _playlistRepo;
    private readonly IQueueService _queue;
    private readonly OverrideControlsViewModel _overrideControls;
    private readonly IPlaybackCoordinator _coordinator;
    private readonly ILogger<PlaylistListViewModel> _logger;
    private int _loadItemsVersion;

    [ObservableProperty] private string _statusText = "Playlists";
    [ObservableProperty] private string _newPlaylistName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStaticPlaylist))]
    [NotifyPropertyChangedFor(nameof(PlaylistInfo))]
    private Playlist? _selectedPlaylist;
    [ObservableProperty] private MediaItem? _selectedPlaylistItem;
    /// <summary>The video whose menu is open. With more than one selected, the selected one is only the first of them.</summary>
    [ObservableProperty] private MediaItem? _menuItem;
    [ObservableProperty] private bool _isRenaming;
    [ObservableProperty] private string _renameText = string.Empty;
    [ObservableProperty] private string _playlistItemFilter = string.Empty;

    public ObservableCollection<Playlist> Playlists { get; } = [];
    public ObservableCollection<MediaItem> SelectedPlaylistItems { get; } = [];
    public BatchObservableCollection<MediaItem> FilteredPlaylistItems { get; } = [];
    public Action? OnPlaybackStarted { get; set; }
    public Func<string, Task<string?>>? SaveFileAction { get; set; }
    public Func<Task<string?>>? OpenFileAction { get; set; }
    public Func<string, string, Task<string?>>? PromptAction { get; set; }
    public Func<string, Task<bool>>? ConfirmAction { get; set; }

    /// <summary>Folder and smart playlists make their list themselves, so it cannot be edited.</summary>
    public bool IsStaticPlaylist => SelectedPlaylist?.Type == PlaylistTypes.Static;

    private static readonly (string Name, string Filter)[] _smartFilters =
    [
        ("Unwatched", """{"watched":"no"}"""),
        ("Watched", """{"watched":"yes"}"""),
        ("With a script", """{"paired":"yes"}"""),
        ("Without a script", """{"paired":"no"}"""),
        ("With more than one script", """{"paired":"multiple"}""")
    ];

    /// <summary>What a folder or smart playlist holds. Nothing else says why it cannot be edited.</summary>
    public string? PlaylistInfo => SelectedPlaylist switch
    {
        { Type: PlaylistTypes.Folder } p => $"Always the library videos in {p.FolderPath}",
        { Type: PlaylistTypes.Smart } p when _smartFilters.FirstOrDefault(f => f.Filter == p.FilterJson).Name is { } name => $"Always the library videos of this kind: {name.ToLowerInvariant()}",
        _ => null
    };

    /// <summary>Why the list on the right is empty; nothing while it loads.</summary>
    [ObservableProperty] private string _emptyText = string.Empty;

    private void UpdateEmptyText() => EmptyText = this switch
    {
        { SelectedPlaylist: null, Playlists.Count: 0 } => "Make a playlist on the left, or import an M3U file.",
        { SelectedPlaylist: null } => "Choose a playlist on the left.",
        { FilteredPlaylistItems.Count: > 0 } => "",
        { SelectedPlaylistItems.Count: > 0 } => "No video matches your search.",
        { IsStaticPlaylist: true } => "This playlist is empty. Right-click a video in the Library to add it.",
        _ => "No video in the library fits this playlist now."
    };

    public PlaylistListViewModel(
        IDispatcher dispatcher,
        IPlaylistRepository playlistRepo,
        IQueueService queue,
        OverrideControlsViewModel overrideControls,
        IPlaybackCoordinator coordinator,
        ILogger<PlaylistListViewModel> logger)
    {
        _dispatcher = dispatcher;
        _playlistRepo = playlistRepo;
        _queue = queue;
        _overrideControls = overrideControls;
        _coordinator = coordinator;
        _logger = logger;
        _ = LoadAsync();
    }

    public async Task ReloadAsync()
    {
        await LoadAsync();
        // Also refresh items for the currently selected playlist
        if (SelectedPlaylist != null)
            await LoadPlaylistItemsAsync(SelectedPlaylist);
    }

    private int _loads;

    private async Task LoadAsync()
    {
        var load = Interlocked.Increment(ref _loads);
        try
        {
            // Off the UI thread: the database can take long with many videos.
            var playlists = await Task.Run(() => _dispatcher.QueryAsync(new GetAllPlaylistsQuery()));
            var counts = await Task.Run(() => _playlistRepo.GetItemCountsAsync());
            foreach (var p in playlists)
                p.ItemCount = counts.GetValueOrDefault(p.Id);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (load != Volatile.Read(ref _loads)) return; // a newer one is on its way
                // Clearing the list also clears the selection. The playlist that is open stays open.
                var selectedId = SelectedPlaylist?.Id;
                _reloading = true;
                try
                {
                    Playlists.Clear();
                    foreach (var p in playlists) Playlists.Add(p);
                    SelectedPlaylist = Playlists.FirstOrDefault(p => p.Id == selectedId);
                }
                finally { _reloading = false; }
                if (SelectedPlaylist == null)
                {
                    OnSelectedPlaylistChanged(null);
                    UpdateEmptyText();
                }
                StatusText = $"Playlists ({Playlists.Count})";
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load playlists");
        }
    }

    [RelayCommand]
    private async Task CreatePlaylist()
    {
        if (string.IsNullOrWhiteSpace(NewPlaylistName)) return;
        try
        {
            await _dispatcher.SendAsync(new CreatePlaylistCommand(NewPlaylistName.Trim()));
            NewPlaylistName = string.Empty;
            await LoadAsync();
        }
        catch (ValidationException ex)
        {
            StatusText = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeletePlaylist(Playlist playlist)
    {
        if (playlist == null) return;
        if (ConfirmAction != null && !await ConfirmAction($"Delete the playlist '{playlist.Name}'?\n\nThe videos stay in the library and on disk.")) return;
        try
        {
            await _dispatcher.SendAsync(new DeletePlaylistCommand(playlist.Id));
            if (SelectedPlaylist?.Id == playlist.Id)
            {
                SelectedPlaylist = null;
                SelectedPlaylistItems.Clear();
            }
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete playlist");
            StatusText = $"Delete failed: {ex.Message}";
        }
    }

    private bool _reloading;

    /// <summary>Stays true while a reload clears the list: a box that is disabled for a moment loses the keyboard.</summary>
    [ObservableProperty] private bool _hasSelectedPlaylist;

    partial void OnSelectedPlaylistChanged(Playlist? value)
    {
        if (_reloading) return;
        HasSelectedPlaylist = value != null;
        IsRenaming = false; // the name in the box belongs to the playlist before
        PlaylistItemFilter = string.Empty;
        // At once: until the new list is there, the buttons would act on the videos of the other playlist.
        Interlocked.Increment(ref _loadItemsVersion);
        SelectedPlaylistItems.Clear();
        FilteredPlaylistItems.Clear();
        EmptyText = string.Empty;
        if (value != null) _ = LoadPlaylistItemsAsync(value);
    }

    partial void OnPlaylistItemFilterChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var filter = PlaylistItemFilter;
        var filtered = string.IsNullOrWhiteSpace(filter)
            ? SelectedPlaylistItems.ToList()
            : SelectedPlaylistItems.Where(i =>
                TextMatch.Contains(i.Filename, filter) || TextMatch.Contains(i.FullPath, filter)).ToList();
        FilteredPlaylistItems.ReplaceAll(filtered);
        UpdateEmptyText();
    }

    private async Task LoadPlaylistItemsAsync(Playlist playlist)
    {
        var version = Interlocked.Increment(ref _loadItemsVersion);
        try
        {
            _logger.LogInformation("Loading items for playlist {Id} '{Name}' (type={Type})", playlist.Id, playlist.Name, playlist.Type);
            var items = await Task.Run(() => _dispatcher.QueryAsync(new GetPlaylistItemsQuery(playlist.Id, playlist)));
            if (version != Volatile.Read(ref _loadItemsVersion))
                return;
            _logger.LogInformation("Playlist {Id} returned {Count} items", playlist.Id, items.Count);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != Volatile.Read(ref _loadItemsVersion) || SelectedPlaylist?.Id != playlist.Id)
                    return;
                SelectedPlaylistItems.Clear();
                foreach (var item in items) SelectedPlaylistItems.Add(item);
                ApplyFilter();
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load playlist items for playlist {Id}", playlist.Id);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (version == Volatile.Read(ref _loadItemsVersion)) StatusText = $"Cannot load '{playlist.Name}': {ex.Message}";
            });
        }
    }

    [RelayCommand]
    private void StartRename()
    {
        if (SelectedPlaylist == null) return;
        RenameText = SelectedPlaylist.Name;
        IsRenaming = true;
    }

    [RelayCommand]
    private async Task ConfirmRename()
    {
        if (SelectedPlaylist == null || string.IsNullOrWhiteSpace(RenameText)) return;
        try
        {
            await _playlistRepo.RenameAsync(SelectedPlaylist.Id, RenameText.Trim());
            SelectedPlaylist.Name = RenameText.Trim();
            IsRenaming = false;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rename playlist");
            StatusText = $"Rename failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void CancelRename() => IsRenaming = false;

    [RelayCommand]
    private async Task RemovePlaylistItem(MediaItem? item)
    {
        if (item == null || SelectedPlaylist == null || !IsStaticPlaylist) return;
        try
        {
            await _dispatcher.SendAsync(new RemovePlaylistItemCommand(SelectedPlaylist.Id, item.Id));
            SelectedPlaylistItems.Remove(item);
            ApplyFilter();
            await LoadAsync(); // the number beside the name
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove playlist item");
            StatusText = $"Remove failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedItems(List<MediaItem>? items)
    {
        if (items == null || items.Count == 0 || SelectedPlaylist == null || !IsStaticPlaylist) return;
        var playlistId = SelectedPlaylist.Id; // another one can be selected while this runs
        var ids = items.Select(i => i.Id).ToHashSet();
        try
        {
            await _dispatcher.SendAsync(new RemovePlaylistItemCommand(playlistId, [.. ids]));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove {Count} playlist items", ids.Count);
            StatusText = $"Remove failed: {ex.Message}";
            return;
        }
        if (SelectedPlaylist?.Id == playlistId)
        {
            var kept = SelectedPlaylistItems.Where(i => !ids.Contains(i.Id)).ToList();
            SelectedPlaylistItems.Clear();
            foreach (var item in kept) SelectedPlaylistItems.Add(item);
        }
        ApplyFilter();
        await LoadAsync();
    }

    public async void MoveItem(int oldIndex, int newIndex) => await MoveItemAsync(oldIndex, newIndex);

    private Task _moving = Task.CompletedTask;
    private bool _moveFailed;

    private async Task MoveItemAsync(int oldIndex, int newIndex)
    {
        if (SelectedPlaylist == null || !IsStaticPlaylist) return;
        if (oldIndex == newIndex) return;
        if (oldIndex < 0 || oldIndex >= SelectedPlaylistItems.Count) return;
        if (newIndex < 0 || newIndex >= SelectedPlaylistItems.Count) return;

        SelectedPlaylistItems.Move(oldIndex, newIndex);
        ApplyFilter();

        // All positions are written: removed items leave gaps, so a list index is not a position.
        var ids = SelectedPlaylistItems.Select(i => i.Id).ToList();
        var playlistId = SelectedPlaylist.Id;
        var before = _moving;
        var moving = new TaskCompletionSource();
        _moving = moving.Task;
        try
        {
            await before; // quick moves: the last order must be written last
            await Task.Run(() => _playlistRepo.ReorderItemsAsync(playlistId, ids));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist playlist reorder");
            StatusText = $"Move failed: {ex.Message}";
            _moveFailed = true;
        }
        finally { moving.SetResult(); }
        if (!_moveFailed || _moving != moving.Task) return; // a later move still writes its order
        _moveFailed = false;
        if (SelectedPlaylist is { } shown) await LoadPlaylistItemsAsync(shown); // the order that is saved
    }

    [RelayCommand]
    private Task MoveItemUp(MediaItem? item) => MoveItemPastAsync(item, -1);

    [RelayCommand]
    private Task MoveItemDown(MediaItem? item) => MoveItemPastAsync(item, 1);

    /// <summary>Past the next one that is shown: with a search, the ones between them are not.</summary>
    private async Task MoveItemPastAsync(MediaItem? item, int step)
    {
        if (item == null) return;
        var shown = FilteredPlaylistItems.IndexOf(item);
        if (shown < 0 || shown + step < 0 || shown + step >= FilteredPlaylistItems.Count) return;
        await MoveItemAsync(SelectedPlaylistItems.IndexOf(item), SelectedPlaylistItems.IndexOf(FilteredPlaylistItems[shown + step]));
    }

    [RelayCommand]
    private async Task PlayAll()
    {
        await PlaySelectedPlaylistAsync(shuffle: false);
    }

    [RelayCommand]
    private async Task ShufflePlay()
    {
        await PlaySelectedPlaylistAsync(shuffle: true);
    }

    private int _playRequest, _starting;
    /// <summary>The scripts are looked up, and then it plays: Emergency Stop must already count this.</summary>
    public bool IsStarting => _starting > 0;

    /// <summary>The whole playlist goes in the queue, as with Play All, and starts at this video.</summary>
    [RelayCommand]
    private async Task PlayFromItem(MediaItem? item)
    {
        if (item != null) await PlaySelectedPlaylistAsync(shuffle: false, item);
    }

    private async Task PlaySelectedPlaylistAsync(bool shuffle, MediaItem? first = null)
    {
        var start = first == null ? 0 : SelectedPlaylistItems.IndexOf(first);
        if (start < 0) return;
        if (SelectedPlaylistItems.Count == 0) return;
        var stops = _coordinator.StopCount;
        var playlist = SelectedPlaylist; // another one can be selected during the lookup
        var request = ++_playRequest;
        List<QueueItem> items;
        _starting++;
        try { items = await BuildQueueItemsAsync(SelectedPlaylistItems); }
        finally { _starting--; }
        if (_coordinator.StopCount != stops || request != _playRequest) return; // stopped, or something else chosen meanwhile
        _overrideControls.ApplyPlaylistPreset(playlist?.Id);
        // Play All plays in order, also when shuffle was on.
        _queue.ShuffleMode = ShuffleMode.Off; // else adding shuffles too
        _queue.Clear();
        _queue.Enqueue(items);
        if (shuffle)
        {
            _queue.ShuffleMode = ShuffleMode.ShuffleOnce;
            _queue.Shuffle();
        }
        if (first != null) _queue.JumpTo(start);
        else _queue.Next();
        OnPlaybackStarted?.Invoke();
    }

    [RelayCommand]
    private async Task PlayNextItem(MediaItem? item)
    {
        if (item == null) return;
        MediaItem? script = null;
        try { script = await _dispatcher.QueryAsync(new FindScriptForVideoQuery(item.Id)); }
        catch { /* pairing may not exist */ }
        _queue.EnqueueNext(new QueueItem { Video = item, Script = script });
        StatusText = $"'{item.Filename}' will play next";
    }

    [RelayCommand]
    private async Task CreateFolderPlaylist(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        try
        {
            var name = Path.GetFileName(folderPath.TrimEnd('/', '\\'));
            if (string.IsNullOrEmpty(name)) name = folderPath;
            await _playlistRepo.CreateAsync(name, PlaylistTypes.Folder, folderPath.Trim());
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create folder playlist");
            StatusText = $"Could not make the playlist: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CreateSmartPlaylist(string kind)
    {
        try
        {
            var filter = _smartFilters.First(f => f.Name == kind).Filter;
            var defaultName = string.IsNullOrWhiteSpace(NewPlaylistName) ? kind : NewPlaylistName.Trim();
            var name = PromptAction != null
                ? await PromptAction("Name of the smart playlist:", defaultName)
                : defaultName;
            if (name == null || string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            var id = await _playlistRepo.CreateAsync(name, PlaylistTypes.Smart);
            await _playlistRepo.UpdateFilterAsync(id, filter);
            NewPlaylistName = string.Empty;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create smart playlist");
            StatusText = $"Could not make the playlist: {ex.Message}";
        }
    }

    /// <summary>A playlist can be called "A/B: best?", a file cannot. Windows forbids the most, and the file can go there.</summary>
    internal static string FileName(string name) => string.Join('_', name.Split(['/', '\\', ':', '*', '?', '"', '<', '>', '|']));

    [RelayCommand]
    private async Task ExportM3U()
    {
        if (SelectedPlaylist == null) return;
        try
        {
            var playlist = SelectedPlaylist; // another one can be selected during the lookup
            var items = await Task.Run(() => _dispatcher.QueryAsync(new GetPlaylistItemsQuery(playlist.Id, playlist)));
            var path = SaveFileAction != null ? await SaveFileAction.Invoke(FileName(playlist.Name) + ".m3u") : null;
            if (path == null) return;
            var sb = new System.Text.StringBuilder("#EXTM3U\n");
            foreach (var item in items)
            {
                var dur = item.DurationMs.HasValue
                    ? ((int)(item.DurationMs.Value / 1000)).ToString() : "-1";
                sb.AppendLine($"#EXTINF:{dur},{item.Filename}"); // it has no extension: another dot belongs to the name
                sb.AppendLine(item.FullPath);
            }
            await File.WriteAllTextAsync(path, sb.ToString());
            StatusText = $"Exported {Plural.Of(items.Count, "item")} to M3U";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export M3U");
            StatusText = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportM3U()
    {
        try
        {
            var path = OpenFileAction != null ? await OpenFileAction.Invoke() : null;
            if (path == null) return;
            var lines = await Task.Run(() => M3uReader.ReadLines(path));
            var notFound = new HashSet<string>();
            var matched = await Task.Run(async () => M3uReader.Match(lines, Path.GetDirectoryName(Path.GetFullPath(path))!,
                await _dispatcher.QueryAsync(new GetLibraryItemsQuery()), notFound));
            if (matched.Count == 0)
            {
                StatusText = "No matching library items found";
                return;
            }
            var playlistName = Path.GetFileNameWithoutExtension(path);
            var ids = matched.Select(m => m.Id).ToList();
            await Task.Run(async () => await _playlistRepo.AddItemsBatchAsync(await _playlistRepo.CreateAsync(playlistName), ids));
            await LoadAsync();
            StatusText = notFound.Count == 0
                ? $"Imported {Plural.Of(matched.Count, "item")} into '{playlistName}'"
                : $"Imported {matched.Count} of {matched.Count + notFound.Count} videos into '{playlistName}'";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to import M3U");
            StatusText = $"Import failed: {ex.Message}";
        }
    }

    private async Task<List<QueueItem>> BuildQueueItemsAsync(IEnumerable<MediaItem> items)
    {
        var videos = items.ToList();
        IReadOnlyDictionary<int, MediaItem> scripts = new Dictionary<int, MediaItem>();
        try { scripts = await Task.Run(() => _dispatcher.QueryAsync(new FindScriptsForVideosQuery(videos.Select(v => v.Id).ToList()))); }
        catch (Exception ex) { _logger.LogWarning(ex, "Script lookup failed; the videos play without a script"); }
        return videos.Select(v => new QueueItem { Video = v, Script = scripts.GetValueOrDefault(v.Id) }).ToList();
    }
}
