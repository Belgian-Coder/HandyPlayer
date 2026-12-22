using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace HandyPlaylistPlayer.App.ViewModels;

/// <summary>Replaces its whole content with one notification, so a list of thousands of rows is laid out once.</summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyCollection<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        ((List<T>)Items).AddRange(items);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
