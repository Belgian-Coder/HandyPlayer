using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;

namespace HandyPlaylistPlayer.App.Views;

public partial class LibraryView : UserControl
{
    private readonly Dictionary<Control, LibraryItemViewModel> _cards = [];

    public LibraryView()
    {
        InitializeComponent();
        LibraryList.DoubleTapped += OnListDoubleTapped;
        LibraryGrid.DoubleTapped += OnListDoubleTapped;
        LibraryList.AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);
        LibraryGrid.AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
        ShowSelectionWhenShown(LibraryList);
        ShowSelectionWhenShown(LibraryGrid);

        // Only the cards on screen keep their picture in memory.
        LibraryGrid.ContainerPrepared += (_, e) =>
        {
            if (DataContext is not LibraryViewModel vm || e.Index >= vm.Items.Count) return;
            ShowCard(vm, e.Container, e.Index);
        };
        LibraryGrid.ContainerClearing += (_, e) =>
        {
            if (_cards.Remove(e.Container, out var item)) _shownBy?.HideCard(item);
        };

        // Bubble-routed event for all checkboxes in the list
        LibraryList.AddHandler(ToggleButton.IsCheckedChangedEvent, OnItemCheckChanged, RoutingStrategies.Bubble);
        LibraryGrid.AddHandler(ToggleButton.IsCheckedChangedEvent, OnItemCheckChanged, RoutingStrategies.Bubble);

        if (LibraryList.ContextMenu is { } contextMenu)
            contextMenu.Opening += OnContextMenuOpening;

        if (LibraryGrid.ContextMenu is { } gridContextMenu)
            gridContextMenu.Opening += OnGridContextMenuOpening;
    }

    /// <summary>Switching between list and grid keeps the selected video in view.</summary>
    private static void ShowSelectionWhenShown(ListBox list) => list.PropertyChanged += (_, e) =>
    {
        if (e.Property != IsVisibleProperty || !list.IsVisible) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (list.IsVisible && list.SelectedIndex >= 0) list.ScrollIntoView(list.SelectedIndex);
        }, DispatcherPriority.Background); // after the first layout
    };

    private LibraryViewModel? _shownBy;

    private void ShowCard(LibraryViewModel vm, Control card, int index)
    {
        var item = vm.Items[index];
        if (_cards.TryGetValue(card, out var before))
        {
            if (ReferenceEquals(before, item)) return;
            _shownBy?.HideCard(before);
        }
        _shownBy = vm;
        _cards[card] = item;
        vm.ShowCard(item);
    }

    /// <summary>Leaving the page does not clear the cards, so their pictures are freed here.</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (var item in _cards.Values) _shownBy?.HideCard(item);
        _cards.Clear();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is not LibraryViewModel vm) return;
        foreach (var card in LibraryGrid.GetRealizedContainers())
            if (LibraryGrid.IndexFromContainer(card) is >= 0 and var index && index < vm.Items.Count) ShowCard(vm, card, index);
    }

    private void OnItemCheckChanged(object? sender, RoutedEventArgs e)
    {
        // Only process item checkboxes (inside ListBoxItems), not the header checkbox
        if (e.Source is not ToggleButton { DataContext: LibraryItemViewModel item } box || box.FindAncestorOfType<ListBoxItem>() == null
            || DataContext is not LibraryViewModel vm) return;
        item.IsSelected = box.IsChecked == true; // the binding only does this after the event
        vm.OnItemSelectionChanged();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is LibraryViewModel vm)
        {
            // Only assign delegates once — ViewModel is a singleton, so subsequent
            // DataContextChanged calls would accumulate closures capturing this view.
            vm.ConfirmAction ??= async message =>
            {
                var window = this.FindAncestorOfType<Window>();
                if (window == null) return false;
                var dialog = new ConfirmDialog(message);
                var result = await dialog.ShowDialog<bool?>(window);
                return result == true;
            };

            vm.PickScriptAction ??= async () =>
            {
                var window = this.FindAncestorOfType<Window>();
                if (window == null) return null;
                var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Select Funscript File",
                    FileTypeFilter =
                    [
                        new FilePickerFileType("Funscript Files") { Patterns = ["*.funscript"] },
                        new FilePickerFileType("All Files") { Patterns = ["*"] }
                    ],
                    AllowMultiple = false
                });
                return files.Count > 0 ? files[0].Path.LocalPath : null;
            };

            vm.PromptAction ??= async (prompt, defaultValue) =>
            {
                var window = this.FindAncestorOfType<Window>();
                if (window == null) return null;
                var dialog = new InputDialog(prompt, defaultValue);
                return await dialog.ShowDialog<string?>(window);
            };

            vm.PickVideoFileAction ??= async () =>
            {
                var window = this.FindAncestorOfType<Window>();
                if (window == null) return null;
                var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Locate Video File",
                    FileTypeFilter =
                    [
                        new FilePickerFileType("Video Files") { Patterns = ["*.mp4", "*.mkv", "*.avi", "*.mov", "*.wmv", "*.webm", "*.flv", "*.m4v"] },
                        new FilePickerFileType("All Files") { Patterns = ["*"] }
                    ],
                    AllowMultiple = false
                });
                return files.Count > 0 ? files[0].Path.LocalPath : null;
            };
        }
    }

    private void OnContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm || vm.SelectedItem == null)
        {
            e.Cancel = true;
            return;
        }

        vm.MenuItem = vm.SelectedItem;
        PopulatePlaylistSubmenu(AddToPlaylistMenu, vm);
    }

    private void OnGridContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm || vm.SelectedItem == null)
        {
            e.Cancel = true;
            return;
        }

        vm.MenuItem = vm.SelectedItem;
        PopulatePlaylistSubmenu(AddToPlaylistMenuGrid, vm);
    }

    private static void PopulatePlaylistSubmenu(MenuItem menuItem, LibraryViewModel vm)
    {
        menuItem.Items.Clear();

        // Folder and smart playlists make their list themselves, so nothing can be added to them.
        foreach (var playlist in vm.Playlists.Where(p => p.Type == PlaylistTypes.Static))
        {
            menuItem.Items.Add(new MenuItem
            {
                Header = playlist.Name,
                Command = vm.AddToPlaylistCommand,
                CommandParameter = playlist
            });
        }

        if (menuItem.Items.Count > 0)
            menuItem.Items.Add(new Separator());

        menuItem.Items.Add(new MenuItem
        {
            Header = "New Playlist...",
            Command = vm.CreatePlaylistAndAddCommand
        });
    }

    /// <summary>Enter plays the video, like a double-click. Space checks it, like a click on its box.</summary>
    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || DataContext is not LibraryViewModel vm
            || e.Source is not ListBoxItem { DataContext: LibraryItemViewModel item }) return;
        if (e.Key == Key.Enter && vm.PlayItemCommand.CanExecute(item))
            vm.PlayItemCommand.Execute(item);
        else if (e.Key == Key.Space)
        {
            item.IsSelected = !item.IsSelected;
            vm.OnItemSelectionChanged();
        }
        else return;
        e.Handled = true;
    }

    private void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is LibraryViewModel vm)
        {
            // Only on a video: not on a column header, a checkbox, the scroll bar or the empty space.
            if (e.Source is not Visual source || source.FindAncestorOfType<Button>(includeSelf: true) != null) return;
            var selectedItem = source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as LibraryItemViewModel;
            if (selectedItem != null && vm.PlayItemCommand.CanExecute(selectedItem))
                vm.PlayItemCommand.Execute(selectedItem);
        }
    }
}
