using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandyPlaylistPlayer.Core.Dispatching;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;
using HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;
using HandyPlaylistPlayer.Core.Features.Playlists.AddPlaylistItems;
using HandyPlaylistPlayer.Core.Features.Playlists.CreatePlaylist;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.App.ViewModels;

public partial class QueuePanelViewModel : ObservableObject
{
    private readonly IQueueService _queue;
    private readonly IDispatcher _dispatcher;

    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private bool _isRightPosition = true;
    [ObservableProperty] private QueueItemViewModel? _selectedItem;
    /// <summary>The row whose menu is open. With more than one selected, the selected one is only the first of them.</summary>
    [ObservableProperty] private QueueItemViewModel? _menuItem;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(JumpToNextUnwatchedCommand))]
    private int _currentIndex = -1;
    [ObservableProperty] private string _saveStatus = string.Empty;

    private string? _thumbnailDir;

    public BatchObservableCollection<QueueItemViewModel> Items { get; } = [];

    /// <summary>Set by the View to show a confirmation dialog before destructive actions.</summary>
    public Func<string, Task<bool>>? ConfirmAction { get; set; }

    /// <summary>Says what is on now: the icon looks the same for both kinds of shuffle and of repeat.</summary>
    public string ShuffleModeText => _queue.ShuffleMode switch
    {
        ShuffleMode.ShuffleOnce => "Shuffle is on: once through the queue in random order",
        ShuffleMode.ContinuousShuffle => "Shuffle is on: again and again, each time in another order",
        _ => "Shuffle is off"
    };

    public string RepeatModeText => _queue.RepeatMode switch
    {
        RepeatMode.RepeatAll => "Repeat is on: the whole queue",
        RepeatMode.RepeatOne => "Repeat is on: this video",
        _ => "Repeat is off"
    };

    public string ShuffleBadge => _queue.ShuffleMode switch { ShuffleMode.ShuffleOnce => "1\u00d7", ShuffleMode.ContinuousShuffle => "\u221e", _ => "" };
    public string RepeatBadge => _queue.RepeatMode switch { RepeatMode.RepeatAll => "all", RepeatMode.RepeatOne => "1", _ => "" };

    public bool IsShuffleActive => _queue.ShuffleMode != ShuffleMode.Off;
    public bool IsRepeatActive => _queue.RepeatMode != RepeatMode.Off;

    public string HeaderText
    {
        get
        {
            var totalMs = Items.Sum(i => i.QueueItem.Video.DurationMs ?? 0);
            if (totalMs > 0)
            {
                var ts = TimeSpan.FromMilliseconds(totalMs);
                var dur = ts.TotalHours >= 1
                    ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                    : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
                return $"Queue ({Items.Count}) \u2022 {dur}";
            }
            return $"Queue ({Items.Count})";
        }
    }

    /// <summary>The length of this video became known.</summary>
    internal void SetDuration(int mediaFileId, long durationMs)
    {
        var found = false;
        foreach (var item in Items.Where(i => i.QueueItem.Video.Id == mediaFileId))
        {
            item.SetDuration(durationMs);
            found = true;
        }
        if (found) UpdateHeader();
    }

    public QueuePanelViewModel(IQueueService queue, IDispatcher dispatcher)
    {
        _queue = queue;
        _dispatcher = dispatcher;

        // Sync initial state
        SyncItems();
        CurrentIndex = _queue.CurrentIndex;

        // Listen for queue changes
        _queue.Items.CollectionChanged += OnQueueCollectionChanged;
        _queue.CurrentItemChanged += OnCurrentItemChanged;
    }

    /// <summary>Set by the main window.</summary>
    public Action? OnLibraryWanted { get; set; }

    [RelayCommand]
    private void OpenLibrary() => OnLibraryWanted?.Invoke();

    [RelayCommand]
    private void TogglePanel() => IsVisible = !IsVisible;

    [RelayCommand]
    private void TogglePosition() => IsRightPosition = !IsRightPosition;

    [RelayCommand]
    private void PlayItem(QueueItemViewModel? item)
    {
        if (item == null) return;
        var index = Items.IndexOf(item);
        if (index >= 0)
            _queue.JumpTo(index);
    }

    [RelayCommand]
    private void PlayNext(QueueItemViewModel? item)
    {
        if (item == null) return;
        var index = Items.IndexOf(item);
        if (index < 0 || index == _queue.CurrentIndex) return;
        // Removing an item before CurrentIndex shifts the current item left by one slot.
        var targetIndex = index < _queue.CurrentIndex ? _queue.CurrentIndex : _queue.CurrentIndex + 1;
        MoveItem(index, targetIndex);
        _queue.KeepAsNext(item.QueueItem);
    }

    [RelayCommand]
    private void RemoveItem(QueueItemViewModel? item)
    {
        if (item == null) return;
        var index = Items.IndexOf(item);
        if (index >= 0)
            _queue.Remove(index);
    }

    [RelayCommand]
    private void RemoveSelected(System.Collections.IList? selectedItems)
    {
        if (selectedItems == null || selectedItems.Count == 0) return;
        _queue.Remove(selectedItems.OfType<QueueItemViewModel>().Select(vm => vm.QueueItem).ToHashSet());
    }

    [RelayCommand]
    private async Task DeleteFromDisk(QueueItemViewModel? item)
    {
        if (item == null) return;
        var video  = item.QueueItem.Video;
        var script = item.QueueItem.Script;

        var message = script != null
            ? $"Delete '{item.DisplayName}' and its paired script from disk?\n\n{video.FullPath}\n\nThis cannot be undone. Its history and its places in playlists are removed too."
            : $"Delete '{item.DisplayName}' from disk?\n\n{video.FullPath}\n\nThis cannot be undone. Its history and its places in playlists are removed too.";

        if (ConfirmAction != null && !await ConfirmAction(message))
            return;

        var toDelete = new List<MediaItem> { video };
        if (script != null)
            toDelete.Add(script);

        var gone = await _dispatcher.SendAsync(new DeleteMediaFilesCommand(toDelete));

        if (gone.Contains(video.Id))
        {
            // By id: the list can be made again while the question is open, and the video can be in it twice.
            _queue.Remove(_queue.Items.Where(q => q == item.QueueItem || (video.Id > 0 && q.Video.Id == video.Id) || q.Video.FullPath == video.FullPath).ToHashSet());
        }
        else
        {
            SaveStatus = "Could not delete: in use, or the drive is not connected";
            _ = ClearSaveStatusAfterDelay();
        }
    }

    [RelayCommand]
    private void ClearQueue()
    {
        _queue.Clear();
    }

    public void MoveItem(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= _queue.Items.Count) return;
        if (newIndex < 0 || newIndex >= _queue.Items.Count) return;
        if (oldIndex == newIndex) return;

        // Unsubscribe before reorder: Reorder fires Remove+Insert events that get posted
        // deferred to the UI thread. If we let them run after our manual SyncItems() below,
        // they'll remove/re-add from the already-correct list → duplicate items displayed.
        _queue.Items.CollectionChanged -= OnQueueCollectionChanged;
        try
        {
            _queue.Reorder(oldIndex, newIndex);
        }
        finally
        {
            _queue.Items.CollectionChanged += OnQueueCollectionChanged;
        }

        SyncItems();
        CurrentIndex = _queue.CurrentIndex;
        UpdateCurrentHighlight();
        OnPropertyChanged(nameof(HeaderText));
    }

    [RelayCommand]
    private void CycleShuffleMode()
    {
        _queue.ShuffleMode = _queue.ShuffleMode switch
        {
            ShuffleMode.Off => ShuffleMode.ShuffleOnce,
            ShuffleMode.ShuffleOnce => ShuffleMode.ContinuousShuffle,
            _ => ShuffleMode.Off
        };

        // On first activation, shuffle the queue immediately
        if (_queue.ShuffleMode == ShuffleMode.ShuffleOnce)
        {
            _queue.Items.CollectionChanged -= OnQueueCollectionChanged;
            try { _queue.Shuffle(); }
            finally { _queue.Items.CollectionChanged += OnQueueCollectionChanged; }
            SyncItems();
            CurrentIndex = _queue.CurrentIndex;
            UpdateCurrentHighlight();
        }

        OnPropertyChanged(nameof(ShuffleModeText));
        OnPropertyChanged(nameof(ShuffleBadge));
        OnPropertyChanged(nameof(IsShuffleActive));
    }

    [RelayCommand]
    private async Task SaveAsPlaylist()
    {
        if (_queue.Items.Count == 0)
        {
            SaveStatus = "The queue is empty";
            _ = ClearSaveStatusAfterDelay(5000);
            return;
        }
        if (_queue.Items.All(i => i.Video.Id == 0)) // opened with Open Video
        {
            SaveStatus = "Not saved: add the folder of these videos to the library first";
            _ = ClearSaveStatusAfterDelay(8000);
            return;
        }
        try
        {
            var name = $"Queue {DateTime.Now:yyyy-MM-dd HH:mm}";
            var playlistId = await _dispatcher.SendAsync(new CreatePlaylistCommand(name));
            var ids = _queue.Items.Select(i => i.Video.Id).ToList();
            var left = await _dispatcher.SendAsync(new AddPlaylistItemsCommand(playlistId, ids));
            var isTwice = ids.Where(id => id != 0).GroupBy(id => id).Any(same => same.Count() > 1);
            SaveStatus = $"Saved as '{name}'" + (left == 0 ? "" : $", without {left} not in the library") + (isTwice ? ", each video once" : "");
            _ = ClearSaveStatusAfterDelay();
        }
        catch (Exception)
        {
            SaveStatus = "Save failed";
            _ = ClearSaveStatusAfterDelay(8000);
        }
    }

    private async Task ClearSaveStatusAfterDelay(int ms = 3000)
    {
        var shown = SaveStatus;
        await Task.Delay(ms);
        if (SaveStatus == shown) SaveStatus = string.Empty;
    }

    [RelayCommand]
    private void CycleRepeatMode()
    {
        _queue.RepeatMode = _queue.RepeatMode switch
        {
            RepeatMode.Off => RepeatMode.RepeatAll,
            RepeatMode.RepeatAll => RepeatMode.RepeatOne,
            _ => RepeatMode.Off
        };

        OnPropertyChanged(nameof(RepeatModeText));
        OnPropertyChanged(nameof(RepeatBadge));
        OnPropertyChanged(nameof(IsRepeatActive));
    }

    /// <summary>The library keeps names without extension, so "Show.S01E01" must stay whole; a video opened directly has one.</summary>
    internal static string NameOf(MediaItem video) =>
        LibraryIndexer.IsVideoFile(Path.GetExtension(video.Filename)) ? Path.GetFileNameWithoutExtension(video.Filename) : video.Filename;

    [RelayCommand]
    private void SortQueue(string? mode)
    {
        if (_queue.Items.Count < 2) return;

        Comparison<QueueItem> comparison = mode switch
        {
            "TitleDesc"    => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(NameOf(b.Video), NameOf(a.Video)),
            "Duration"     => (a, b) => (a.Video.DurationMs ?? 0).CompareTo(b.Video.DurationMs ?? 0),
            "DurationDesc" => (a, b) => (b.Video.DurationMs ?? 0).CompareTo(a.Video.DurationMs ?? 0),
            "Unwatched"    => (a, b) => (a.Video.WatchedAt.HasValue ? 1 : 0)
                                            .CompareTo(b.Video.WatchedAt.HasValue ? 1 : 0),
            "Watched"      => (a, b) => (b.Video.WatchedAt.HasValue ? 1 : 0)
                                            .CompareTo(a.Video.WatchedAt.HasValue ? 1 : 0),
            _              => (a, b) => StringComparer.OrdinalIgnoreCase.Compare(NameOf(a.Video), NameOf(b.Video)),
        };

        // Temporarily unsubscribe so deferred CollectionChanged posts don't duplicate items
        // after we manually call SyncItems() below.
        _queue.Items.CollectionChanged -= OnQueueCollectionChanged;
        try
        {
            _queue.SortByComparison(comparison);
        }
        finally
        {
            _queue.Items.CollectionChanged += OnQueueCollectionChanged;
        }

        SyncItems();
        CurrentIndex = _queue.CurrentIndex;
        UpdateCurrentHighlight();
        OnPropertyChanged(nameof(HeaderText));
    }

    [RelayCommand(CanExecute = nameof(HasNextUnwatched))]
    private void JumpToNextUnwatched()
    {
        var start = CurrentIndex + 1;
        var next  = Items.Skip(start).FirstOrDefault(i => !i.IsWatched)
                    ?? Items.Take(Math.Max(CurrentIndex, 0)).FirstOrDefault(i => !i.IsWatched);
        if (next != null) PlayItem(next);
    }

    private bool HasNextUnwatched() => Items.Where((item, index) => index != CurrentIndex && !item.IsWatched).Any();

    public void SetThumbnailDir(string dir) => _thumbnailDir = dir;

    /// <summary>The picture is only in memory while its tooltip is open.</summary>
    public void ShowPicture(QueueItemViewModel vm)
    {
        if (_thumbnailDir == null || vm.Thumbnail != null) return;
        var path = Path.Combine(_thumbnailDir, $"{vm.QueueItem.Video.Id}.jpg");
        if (File.Exists(path))
        {
            try { vm.Thumbnail = new Avalonia.Media.Imaging.Bitmap(path); }
            catch (Exception) { /* corrupt or locked thumbnail file — skip */ }
        }
    }

    public static void HidePicture(QueueItemViewModel vm)
    {
        var picture = vm.Thumbnail;
        vm.Thumbnail = null;
        picture?.Dispose();
    }

    /// <summary>Updates the watched indicator on queue items matching the given media file ID.</summary>
    public void MarkWatched(int mediaFileId) => MarkWatched([mediaFileId], watched: true);

    /// <summary>Clears the watched indicator on queue items matching the given media file ID.</summary>
    public void MarkUnwatched(int mediaFileId) => MarkWatched([mediaFileId], watched: false);

    public void MarkWatched(HashSet<int> mediaFileIds, bool watched)
    {
        // The video itself too: sorting and every rebuild of the list read it from there.
        foreach (var queued in _queue.Items.Where(q => mediaFileIds.Contains(q.Video.Id)))
            queued.Video.WatchedAt = watched ? queued.Video.WatchedAt ?? DateTime.UtcNow : null;
        foreach (var item in Items.Where(i => mediaFileIds.Contains(i.QueueItem.Video.Id)))
            item.IsWatched = watched;
        JumpToNextUnwatchedCommand.NotifyCanExecuteChanged();
    }

    private bool _syncWaits;
    private NotifyCollectionChangedEventArgs? _change;

    /// <summary>
    /// Changes that come together, such as a playlist of 5,000 videos, are shown with one rebuild. A single change
    /// is applied on its own.
    /// </summary>
    private void OnQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _change = _syncWaits ? null : e;
        if (_syncWaits) return;
        _syncWaits = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _syncWaits = false;
            CurrentIndex = _queue.CurrentIndex; // also when a video before the current one was removed
            SyncItems(_change);
            NotifyShuffleMode();
        });
    }

    /// <summary>The queue also changes its shuffle mode by itself, and so does playing a playlist.</summary>
    private void NotifyShuffleMode()
    {
        OnPropertyChanged(nameof(ShuffleModeText));
        OnPropertyChanged(nameof(ShuffleBadge));
        OnPropertyChanged(nameof(IsShuffleActive));
    }

    private bool _headerWaits;

    /// <summary>The total is counted once for all changes that come together, such as a playlist of 1,000 videos.</summary>
    private void UpdateHeader()
    {
        if (_headerWaits) return;
        _headerWaits = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _headerWaits = false;
            OnPropertyChanged(nameof(HeaderText));
            JumpToNextUnwatchedCommand.NotifyCanExecuteChanged();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void OnCurrentItemChanged(object? sender, QueueItem? item)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            CurrentIndex = _queue.CurrentIndex;
            UpdateCurrentHighlight();
            NotifyShuffleMode();
        });
    }

    private void SyncItems(NotifyCollectionChangedEventArgs? e = null)
    {
        // For simple add/remove, apply incremental updates to avoid full rebuild
        // but only if the view model count matches expectations (guards against stale events)
        // Guard: skip stale Add events that arrive after a Reset already rebuilt the correct state.
        // (e.g., Clear() + Enqueue() fires Reset then Add — by the time the deferred Add runs,
        // the Reset handler already populated Items from the queue's current state.)
        if (e is { Action: NotifyCollectionChangedAction.Add, NewItems: { Count: > 0 } newItems, NewStartingIndex: >= 0 }
            && e.NewStartingIndex <= Items.Count
            && Items.Count + newItems.Count <= _queue.Items.Count)
        {
            for (int i = 0; i < newItems.Count; i++)
            {
                if (newItems[i] is QueueItem qi)
                {
                    var vm = new QueueItemViewModel(qi, e.NewStartingIndex + i == _queue.CurrentIndex);
                    Items.Insert(e.NewStartingIndex + i, vm);
                }
            }
            UpdateHeader();
            return;
        }

        if (e is { Action: NotifyCollectionChangedAction.Remove, OldStartingIndex: >= 0, OldItems.Count: > 0 }
            // Not when the list already shows the queue as it is now: that would remove another video.
            && e.OldStartingIndex + e.OldItems.Count <= Items.Count
            && Items.Count - e.OldItems.Count == _queue.Items.Count
            && ReferenceEquals(Items[e.OldStartingIndex].QueueItem, e.OldItems[0]))
        {
            for (int i = e.OldItems.Count - 1; i >= 0; i--)
            {
                var idx = e.OldStartingIndex + i;
                if (idx < Items.Count)
                    Items.RemoveAt(idx);
            }
            UpdateCurrentHighlight();
            UpdateHeader();
            return;
        }

        // Full rebuild for reset/replace/move, when indices aren't available,
        // or when counts have diverged
        Items.ReplaceAll(_queue.Items.Select((qi, i) => new QueueItemViewModel(qi, i == _queue.CurrentIndex)).ToList());
        UpdateHeader();
    }

    private void UpdateCurrentHighlight()
    {
        for (int i = 0; i < Items.Count; i++)
            Items[i].IsCurrent = i == CurrentIndex;
    }
}

public partial class QueueItemViewModel : ObservableObject
{
    public QueueItem QueueItem { get; }

    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private bool _isWatched;
    [ObservableProperty] private bool _isDraggingThis;
    [ObservableProperty] private bool _isDropTarget;
    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _thumbnail;

    public string DisplayName => QueuePanelViewModel.NameOf(QueueItem.Video);
    public bool HasScript => QueueItem.Script != null;
    internal void SetDuration(long durationMs)
    {
        QueueItem.Video.DurationMs = durationMs;
        OnPropertyChanged(nameof(Duration));
    }

    public string Duration
    {
        get
        {
            if (!QueueItem.Video.DurationMs.HasValue) return "";
            var ts = TimeSpan.FromMilliseconds(QueueItem.Video.DurationMs.Value);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
    }

    public QueueItemViewModel(QueueItem queueItem, bool isCurrent)
    {
        QueueItem = queueItem;
        _isCurrent = isCurrent;
        _isWatched = queueItem.Video.WatchedAt.HasValue;
    }
}
