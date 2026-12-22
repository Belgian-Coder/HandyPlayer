using System.Collections.ObjectModel;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Runtime;

public interface IQueueService
{
    ObservableCollection<QueueItem> Items { get; }
    QueueItem? CurrentItem { get; }
    int CurrentIndex { get; }
    ShuffleMode ShuffleMode { get; set; }
    RepeatMode RepeatMode { get; set; }

    void Enqueue(IEnumerable<QueueItem> items);
    void EnqueueNext(QueueItem item);
    void Remove(int index);
    void Remove(IReadOnlySet<QueueItem> items);
    void Reorder(int oldIndex, int newIndex);
    void Clear();
    /// <param name="byUser">The user wants the next one, also while one video is repeated.</param>
    QueueItem? Next(bool byUser = false);
    QueueItem? Previous();
    QueueItem? JumpTo(int index);
    void Shuffle();
    void SortByComparison(Comparison<QueueItem> comparison);

    event EventHandler<QueueItem?> CurrentItemChanged;
    /// <summary>During CurrentItemChanged: the current video was removed, nobody asked for the next one.</summary>
    bool IsRemovingCurrent { get; }
}
