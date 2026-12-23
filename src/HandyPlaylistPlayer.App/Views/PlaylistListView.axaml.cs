using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.App.Views;

public partial class PlaylistListView : UserControl
{
    private static readonly DataFormat<string> DragFormat = DataFormat.CreateInProcessFormat<string>("HandyPlayer.PlaylistItemIndex");
    private const double DragThresholdPixels = 8;
    private Point _dragStartPoint;
    private PointerPressedEventArgs? _dragStartArgs;
    private bool _isDragging;
    private int _dropInsertIndex = -1;

    public PlaylistListView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        RenameBox.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty || !RenameBox.IsVisible) return;
            RenameBox.Focus();
            RenameBox.SelectAll();
        };

        PlaylistItemsList.DoubleTapped += (_, e) => PlayFrom((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true));
        PlaylistItemsList.AddHandler(KeyDownEvent, (_, e) => // before the list, which selects with Enter
        {
            if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.None } && PlayFrom(e.Source as ListBoxItem)) e.Handled = true;
        }, RoutingStrategies.Tunnel);

        PlaylistItemsList.AddHandler(ContextRequestedEvent, (_, e) =>
        {
            if (DataContext is PlaylistListViewModel vm)
                vm.MenuItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as MediaItem ?? vm.SelectedPlaylistItem;
        }, RoutingStrategies.Tunnel);

        // Drag-drop setup for playlist items reorder
        PlaylistItemsList.AddHandler(PointerPressedEvent, OnItemPointerPressed, RoutingStrategies.Tunnel);
        PlaylistItemsList.AddHandler(PointerMovedEvent, OnItemPointerMoved, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(PlaylistItemsList, true);
        PlaylistItemsList.AddHandler(DragDrop.DragOverEvent, OnItemDragOver);
        PlaylistItemsList.AddHandler(DragDrop.DropEvent, OnItemDrop);
        PlaylistItemsList.AddHandler(DragDrop.DragLeaveEvent, OnItemDragLeave);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not PlaylistListViewModel vm) return;

        vm.SaveFileAction ??= async suggestedName =>
        {
            var window = this.FindAncestorOfType<Window>();
            if (window == null) return null;
            var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Playlist",
                SuggestedFileName = suggestedName,
                FileTypeChoices =
                [
                    new FilePickerFileType("M3U Playlist") { Patterns = ["*.m3u"] }
                ]
            });
            return file?.Path.LocalPath;
        };

        vm.OpenFileAction ??= async () =>
        {
            var window = this.FindAncestorOfType<Window>();
            if (window == null) return null;
            var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import Playlist",
                FileTypeFilter =
                [
                    new FilePickerFileType("M3U Playlist") { Patterns = ["*.m3u"] },
                    new FilePickerFileType("All Files") { Patterns = ["*"] }
                ],
                AllowMultiple = false
            });
            return files.Count > 0 ? files[0].Path.LocalPath : null;
        };

        vm.ConfirmAction ??= async message =>
            this.FindAncestorOfType<Window>() is { } window && await new ConfirmDialog(message).ShowDialog<bool?>(window) == true;

        vm.PromptAction ??= async (prompt, defaultValue) =>
        {
            var window = this.FindAncestorOfType<Window>();
            if (window == null) return null;
            var dialog = new InputDialog(prompt, defaultValue);
            return await dialog.ShowDialog<string?>(window);
        };
    }

    private bool PlayFrom(ListBoxItem? row)
    {
        if (row?.DataContext is not MediaItem item || DataContext is not PlaylistListViewModel vm || !vm.PlayFromItemCommand.CanExecute(item)) return false;
        vm.PlayFromItemCommand.Execute(item);
        return true;
    }

    private void OnSelectAllClick(object? sender, RoutedEventArgs e)
    {
        PlaylistItemsList.SelectAll();
    }

    private async void OnDeleteSelectedClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlaylistListViewModel vm) return;
        var selected = PlaylistItemsList.SelectedItems?
            .Cast<MediaItem>()
            .ToList();
        if (selected?.Count > 0)
            await vm.DeleteSelectedItemsCommand.ExecuteAsync(selected);
        PlaylistItemsList.SelectedItems?.Clear();
    }

    private async void OnCreateFolderPlaylistClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select folder for playlist",
                AllowMultiple = false
            });

            if (folders.Count > 0 && DataContext is PlaylistListViewModel vm)
            {
                var path = folders[0].TryGetLocalPath();
                if (!string.IsNullOrEmpty(path))
                    await vm.CreateFolderPlaylistCommand.ExecuteAsync(path);
            }
        }
        catch { /* folder picker cancelled or failed */ }
    }

    // --- Drag-to-reorder for playlist items (static playlists only) ---

    private bool IsStaticPlaylist =>
        DataContext is PlaylistListViewModel vm &&
        vm.SelectedPlaylist?.Type == PlaylistTypes.Static;

    private void OnItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragStartPoint = e.GetPosition(PlaylistItemsList);
        _dragStartArgs = e;
        _isDragging = false;
    }

    private async void OnItemPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDragging || !IsStaticPlaylist) return;
        if (!e.GetCurrentPoint(PlaylistItemsList).Properties.IsLeftButtonPressed) return;

        var pos = e.GetPosition(PlaylistItemsList);
        var diff = pos - _dragStartPoint;
        if (Math.Abs(diff.Y) < DragThresholdPixels) return;

        var listBoxItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (listBoxItem?.DataContext is not MediaItem item) return;

        if (DataContext is not PlaylistListViewModel vm) return;
        var index = vm.FilteredPlaylistItems.IndexOf(item);
        if (index < 0) return;

        var pressArgs = _dragStartArgs;
        // Only start from the press that began this gesture (stale args from an earlier press are ignored).
        if (pressArgs == null || pressArgs.Pointer != e.Pointer) return;

        _isDragging = true;
        DragGhostText.Text = item.Filename;
        DragGhost.IsVisible = true;

        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(DragFormat, index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            await DragDrop.DoDragDropAsync(pressArgs, data, DragDropEffects.Move);
        }
        catch { /* drag cancelled */ }
        finally
        {
            _isDragging = false;
            _dragStartArgs = null;
            HideDragVisuals();
        }
    }

    private void OnItemDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DragFormat))
        {
            e.DragEffects = DragDropEffects.None;
            HideDragVisuals();
            return;
        }
        e.DragEffects = DragDropEffects.Move;

        if (!int.TryParse(e.DataTransfer.TryGetValue(DragFormat), out var srcIndex)) return;
        if (DataContext is not PlaylistListViewModel vm) return;

        var pos = e.GetPosition(PlaylistItemsList);
        DragGhost.Margin = new Thickness(Math.Max(0, pos.X + 16), Math.Max(0, pos.Y - 12), 0, 0);

        var hovered = PlaylistItemsList.GetVisualAt(pos)?.FindAncestorOfType<ListBoxItem>();
        if (hovered?.DataContext is MediaItem targetItem)
        {
            var tgtIndex = vm.FilteredPlaylistItems.IndexOf(targetItem);
            if (tgtIndex < 0) { HideDropIndicator(); return; }

            var itemTopInList = hovered.TranslatePoint(new Point(0, 0), PlaylistItemsList);
            if (itemTopInList == null) { HideDropIndicator(); return; }

            var itemH = hovered.Bounds.Height;
            var relY = pos.Y - itemTopInList.Value.Y;
            bool dropBelow = relY >= itemH / 2;

            double lineY = dropBelow ? itemTopInList.Value.Y + itemH : itemTopInList.Value.Y;

            if (dropBelow)
                _dropInsertIndex = srcIndex < tgtIndex ? tgtIndex : tgtIndex + 1;
            else
                _dropInsertIndex = srcIndex < tgtIndex ? tgtIndex - 1 : tgtIndex;

            _dropInsertIndex = Math.Clamp(_dropInsertIndex, 0, vm.FilteredPlaylistItems.Count - 1);

            if (_dropInsertIndex == srcIndex)
            {
                HideDropIndicator();
                return;
            }

            DropIndicator.Margin = new Thickness(0, lineY, 0, 0);
            DropIndicator.IsVisible = true;
        }
        else
        {
            // Above the first row or below the last one. Between two rows the place of the last row counts.
            var last = PlaylistItemsList.ContainerFromIndex(vm.FilteredPlaylistItems.Count - 1);
            if (last?.TranslatePoint(new Point(0, last.Bounds.Height), PlaylistItemsList) is { } end && pos.Y >= end.Y) ShowDropAt(vm.FilteredPlaylistItems.Count - 1, end.Y);
            else if (PlaylistItemsList.ContainerFromIndex(0)?.TranslatePoint(default, PlaylistItemsList) is { } start && pos.Y <= start.Y) ShowDropAt(0, start.Y);

            void ShowDropAt(int index, double lineY)
            {
                _dropInsertIndex = index;
                DropIndicator.Margin = new Thickness(0, Math.Max(0, lineY), 0, 0);
                DropIndicator.IsVisible = index != srcIndex;
            }
        }
    }

    private void OnItemDragLeave(object? sender, DragEventArgs e) => HideDropIndicator();

    private void OnItemDrop(object? sender, DragEventArgs e)
    {
        HideDragVisuals();
        if (!e.DataTransfer.Contains(DragFormat)) return;
        if (DataContext is not PlaylistListViewModel vm) return;
        if (!int.TryParse(e.DataTransfer.TryGetValue(DragFormat), out var oldFilteredIndex)) return;
        var newFilteredIndex = _dropInsertIndex;
        _dropInsertIndex = -1;

        if (oldFilteredIndex < 0 || oldFilteredIndex >= vm.FilteredPlaylistItems.Count) return;
        if (newFilteredIndex < 0 || newFilteredIndex >= vm.FilteredPlaylistItems.Count) return;

        // Map filtered list indices back to the backing unfiltered SelectedPlaylistItems list
        var srcItem = vm.FilteredPlaylistItems[oldFilteredIndex];
        var tgtItem = vm.FilteredPlaylistItems[newFilteredIndex];
        var oldIndex = vm.SelectedPlaylistItems.IndexOf(srcItem);
        var newIndex = vm.SelectedPlaylistItems.IndexOf(tgtItem);
        if (oldIndex < 0 || newIndex < 0) return;

        vm.MoveItem(oldIndex, newIndex);
    }

    private void HideDragVisuals()
    {
        DragGhost.IsVisible = false;
        HideDropIndicator();
    }

    private void HideDropIndicator() => DropIndicator.IsVisible = false;
}
