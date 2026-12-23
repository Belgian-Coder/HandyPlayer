using System.Collections.ObjectModel;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Runtime;

public class QueueService : IQueueService
{
    private readonly List<int> _history = [];

    public ObservableCollection<QueueItem> Items { get; } = [];
    public QueueItem? CurrentItem { get; private set; }
    public int CurrentIndex { get; private set; } = -1;
    public ShuffleMode ShuffleMode
    {
        get;
        set
        {
            field = value;
            _shuffledOnce = false;
        }
    } = ShuffleMode.Off;
    private bool _shuffledOnce; // in "shuffle once" mode: the queue is in its random order already
    public RepeatMode RepeatMode { get; set; } = RepeatMode.Off;

    public event EventHandler<QueueItem?>? CurrentItemChanged;

    /// <summary>Adds at the end; with shuffle on each one gets a random place among the videos still to come.</summary>
    public void Enqueue(IEnumerable<QueueItem> items)
    {
        var first = CurrentIndex + 1;
        if (ShuffleMode == ShuffleMode.Off || first > Items.Count)
        {
            foreach (var item in items)
            {
                item.QueueIndex = Items.Count;
                Items.Add(item);
            }
            return;
        }

        while (first < Items.Count && _playNext.Contains(Items[first])) first++; // "Play next" keeps its place
        var added = items.ToArray();
        if (added.Length == 0) return;
        Random.Shared.Shuffle(added);
        // One pass: inserting one by one moves millions of items in a large queue.
        var list = new List<QueueItem>(Items.Count + added.Length);
        list.AddRange(Items.Take(first));
        for (int old = first, next = 0; old < Items.Count || next < added.Length;)
        {
            var newLeft = added.Length - next;
            list.Add(Random.Shared.Next(Items.Count - old + newLeft) < newLeft ? added[next++] : Items[old++]);
        }
        Items.Clear();
        foreach (var item in list)
            Items.Add(item);
        ReindexFrom(0);
        _history.RemoveAll(index => index >= first); // the others stand where they stood
    }

    private readonly HashSet<QueueItem> _playNext = [];

    public void EnqueueNext(QueueItem item)
    {
        var insertIndex = CurrentIndex + 1;
        if (insertIndex > Items.Count) insertIndex = Items.Count;
        item.QueueIndex = insertIndex;
        _playNext.Add(item);
        Items.Insert(insertIndex, item);
        ReindexFrom(insertIndex);

        // Items at or after the insertion point moved down one slot; keep history pointing at the same items.
        for (int h = 0; h < _history.Count; h++)
        {
            if (_history[h] >= insertIndex)
                _history[h]++;
        }
    }

    public void KeepAsNext(QueueItem item) => _playNext.Add(item);

    public void Remove(int index)
    {
        if (index < 0 || index >= Items.Count) return;
        _playNext.Remove(Items[index]);
        Items.RemoveAt(index);
        ReindexFrom(index);

        // Adjust history entries to account for the removed index
        for (int h = _history.Count - 1; h >= 0; h--)
        {
            if (_history[h] == index)
                _history.RemoveAt(h);
            else if (_history[h] > index)
                _history[h]--;
        }

        if (index == CurrentIndex)
            SetCurrent(CurrentIndex < Items.Count ? CurrentIndex : -1, isRemoval: true);
        else if (index < CurrentIndex)
            CurrentIndex--;
    }

    /// <summary>Removes them in one go: one at a time takes long in a queue of thousands.</summary>
    public void Remove(IReadOnlySet<QueueItem> items)
    {
        var newIndexes = new int[Items.Count];
        var kept = new List<QueueItem>(Items.Count);
        for (int i = 0; i < newIndexes.Length; i++)
        {
            var gone = items.Contains(Items[i]);
            newIndexes[i] = gone ? -1 : kept.Count;
            if (!gone) kept.Add(Items[i]);
        }
        if (kept.Count == Items.Count) return;

        var current = CurrentIndex;
        var keptBeforeCurrent = newIndexes.Take(Math.Max(current, 0)).Count(i => i >= 0);
        Items.Clear();
        foreach (var item in kept) Items.Add(item);
        ReindexFrom(0);

        var history = _history.Where(i => newIndexes[i] >= 0).Select(i => newIndexes[i]).ToList();
        _history.Clear();
        _history.AddRange(history);
        _playNext.ExceptWith(items);

        if (current < 0) return;
        if (newIndexes[current] >= 0) CurrentIndex = newIndexes[current];
        else SetCurrent(keptBeforeCurrent < Items.Count ? keptBeforeCurrent : -1, isRemoval: true); // the next one that stays
    }

    public void Reorder(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= Items.Count) return;
        if (newIndex < 0 || newIndex >= Items.Count) return;

        var item = Items[oldIndex];
        Items.RemoveAt(oldIndex);
        Items.Insert(newIndex, item);
        ReindexFrom(Math.Min(oldIndex, newIndex));

        if (CurrentIndex == oldIndex)
            CurrentIndex = newIndex;
        else if (oldIndex < CurrentIndex && newIndex >= CurrentIndex)
            CurrentIndex--;
        else if (oldIndex > CurrentIndex && newIndex <= CurrentIndex)
            CurrentIndex++;

        // History indices are invalidated by reorder
        _history.Clear();
    }

    public void Clear()
    {
        Items.Clear();
        _playNext.Clear();
        CurrentIndex = -1;
        CurrentItem = null;
        _history.Clear();
        CurrentItemChanged?.Invoke(this, null);
    }

    public QueueItem? JumpTo(int index)
    {
        if (index < 0 || index >= Items.Count) return null;
        if (CurrentIndex >= 0 && CurrentIndex != index)
            _history.Add(CurrentIndex);
        SetCurrent(index);
        return CurrentItem;
    }

    public QueueItem? Next(bool byUser = false)
    {
        if (Items.Count == 0) return null;

        // RepeatOne: replay current track
        if (RepeatMode == RepeatMode.RepeatOne && CurrentIndex >= 0 && !byUser)
        {
            SetCurrent(CurrentIndex);
            return CurrentItem;
        }

        var nextIndex = CurrentIndex + 1;

        if (ShuffleMode == ShuffleMode.ShuffleOnce && nextIndex >= Items.Count && !_shuffledOnce)
        {
            // Shuffle once then switch to linear playback
            ShuffleForANewRound();
            ShuffleMode = ShuffleMode.Off;
            nextIndex = 0;
        }
        else if (ShuffleMode == ShuffleMode.ContinuousShuffle && nextIndex >= Items.Count)
        {
            ShuffleForANewRound();
            nextIndex = 0;
        }
        else if (RepeatMode == RepeatMode.RepeatAll && nextIndex >= Items.Count)
        {
            nextIndex = 0;
        }

        // End of the queue: stay on the current item and leave history untouched, so Previous() still goes back.
        if (nextIndex >= Items.Count) return null;

        // Recorded after any reshuffle above (which clears history and re-indexes the current item).
        if (CurrentIndex >= 0)
            _history.Add(CurrentIndex);

        SetCurrent(nextIndex);
        return CurrentItem;
    }

    public QueueItem? Previous()
    {
        if (_history.Count > 0)
        {
            var prevIndex = _history[^1];
            _history.RemoveAt(_history.Count - 1);

            // Validate the history index is still in bounds
            if (prevIndex >= 0 && prevIndex < Items.Count)
            {
                SetCurrent(prevIndex);
                return CurrentItem;
            }
            // Index was stale — fall through to linear navigation
        }

        if (CurrentIndex > 0)
        {
            SetCurrent(CurrentIndex - 1);
            return CurrentItem;
        }

        return null;
    }

    public void SortByComparison(Comparison<QueueItem> comparison)
    {
        var currentItem = CurrentItem;
        var sorted = Items.Order(Comparer<QueueItem>.Create(comparison)).ToList(); // stable: equal ones keep their order

        Items.Clear();
        foreach (var item in sorted)
            Items.Add(item);

        ReindexFrom(0);
        CurrentIndex = currentItem != null ? Items.IndexOf(currentItem) : -1;
        _history.Clear();
    }

    /// <summary>The current item goes to the front, so that every other one still gets its turn.</summary>
    public void Shuffle()
    {
        Shuffle(currentFirst: true);
        _shuffledOnce = true;
    }

    /// <summary>After the last item: any order, but not the video that just ended again.</summary>
    private void ShuffleForANewRound() => Shuffle(currentFirst: false);

    private void Shuffle(bool currentFirst)
    {
        var currentItem = CurrentIndex >= 0 && CurrentIndex < Items.Count ? Items[CurrentIndex] : null;

        // Copy, shuffle via Fisher-Yates, then clear+re-add (same pattern as SortByComparison)
        // to avoid per-swap CollectionChanged events that crash the UI.
        var list = Items.ToList();
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        if (currentItem != null && list.Count > 1)
        {
            var at = list.IndexOf(currentItem);
            var to = currentFirst ? 0 : at == 0 ? Random.Shared.Next(1, list.Count) : at;
            (list[at], list[to]) = (list[to], list[at]);
        }

        Items.Clear();
        foreach (var item in list)
            Items.Add(item);

        ReindexFrom(0);
        CurrentIndex = currentItem != null ? Items.IndexOf(currentItem) : -1;
        _history.Clear();
    }

    /// <summary>During CurrentItemChanged: the current video was removed, nobody asked for the next one.</summary>
    public bool IsRemovingCurrent { get; private set; }

    private void SetCurrent(int index, bool isRemoval = false)
    {
        CurrentIndex = index;
        CurrentItem = index >= 0 && index < Items.Count ? Items[index] : null;
        if (CurrentItem != null) _playNext.Remove(CurrentItem); // it had its turn
        IsRemovingCurrent = isRemoval;
        try { CurrentItemChanged?.Invoke(this, CurrentItem); }
        finally { IsRemovingCurrent = false; }
    }

    private void ReindexFrom(int startIndex)
    {
        for (int i = startIndex; i < Items.Count; i++)
            Items[i].QueueIndex = i;
    }
}
