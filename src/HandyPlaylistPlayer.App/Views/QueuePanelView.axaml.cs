using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;

namespace HandyPlaylistPlayer.App.Views;

public partial class QueuePanelView : UserControl
{
    private static readonly DataFormat<string> DragFormat = DataFormat.CreateInProcessFormat<string>("HandyPlayer.QueueItemIndex");
    private const double DragThresholdPixels = 8;
    private Point _dragStartPoint;
    private PointerPressedEventArgs? _dragStartArgs;
    private bool _isDragging;
    private QueueItemViewModel? _draggingItem;
    private int _dropInsertIndex = -1;

    public QueuePanelView()
    {
        InitializeComponent();
        QueueList.DoubleTapped += OnDoubleTapped;
        QueueList.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || DataContext is not QueuePanelViewModel vm
                || e.Source is not ListBoxItem { DataContext: QueueItemViewModel item }) return;
            e.Handled = true;
            if (_enterIsDown) return; // held down: it would start the video again and again
            _enterIsDown = true;
            vm.PlayItemCommand.Execute(item); // like a double-click
        }, RoutingStrategies.Tunnel);
        // On the window: the focus can be elsewhere when the key goes up, also in another app.
        AttachedToVisualTree += (_, _) =>
        {
            _window = TopLevel.GetTopLevel(this) as Window;
            if (_window == null) return;
            _window.AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel, true);
            _window.Deactivated += OnWindowDeactivated;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_window == null) return;
            _window.RemoveHandler(KeyUpEvent, OnKeyUp);
            _window.Deactivated -= OnWindowDeactivated;
            _window = null;
            _enterIsDown = false;
        };
        DataContextChanged += OnDataContextChanged;

        QueueList.AddHandler(ContextRequestedEvent, (_, e) =>
        {
            if (DataContext is QueuePanelViewModel vm)
                vm.MenuItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as QueueItemViewModel;
        }, RoutingStrategies.Tunnel);

        // Drag-drop setup
        QueueList.AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        QueueList.AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);

        DragDrop.SetAllowDrop(QueueList, true);
        QueueList.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        QueueList.AddHandler(DragDrop.DropEvent, OnDrop);
        QueueList.AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
    }

    private bool _enterIsDown;
    private Window? _window;

    private void OnWindowDeactivated(object? sender, EventArgs e) => _enterIsDown = false;

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _enterIsDown = false;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is QueuePanelViewModel vm)
        {
            vm.ConfirmAction ??= async message =>
            {
                var window = this.FindAncestorOfType<Window>();
                if (window == null) return false;
                var dialog = new ConfirmDialog(message);
                var result = await dialog.ShowDialog<bool?>(window);
                return result == true;
            };
        }
    }

    private QueueItemViewModel? _pictureItem;
    private Control? _pictureRow;

    private void OnPictureOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (DataContext is not QueuePanelViewModel vm || sender is not Control { DataContext: QueueItemViewModel item } row) return;
        FreePicture();
        _pictureItem = item;
        _pictureRow = row;
        row.DetachedFromVisualTree += OnPictureRowGone;
        vm.ShowPicture(item);
        e.Cancel = item.Thumbnail == null; // no empty box
    }

    private void OnPictureClosing(object? sender, RoutedEventArgs e) => FreePicture();

    // A row that is scrolled away closes its tooltip without the closing event.
    private void OnPictureRowGone(object? sender, VisualTreeAttachmentEventArgs e) => FreePicture();

    /// <summary>Frees the picture that was opened, not the one of the row: the row can have moved on to another video.</summary>
    private void FreePicture()
    {
        if (_pictureRow != null) _pictureRow.DetachedFromVisualTree -= OnPictureRowGone;
        if (_pictureItem != null) QueuePanelViewModel.HidePicture(_pictureItem);
        _pictureRow = null;
        _pictureItem = null;
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is QueuePanelViewModel vm &&
            (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is QueueItemViewModel item)
        {
            vm.PlayItemCommand.Execute(item);
        }
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragStartPoint = e.GetPosition(QueueList);
        _dragStartArgs = e;
        _isDragging = false;
    }

    private async void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDragging) return;
        if (!e.GetCurrentPoint(QueueList).Properties.IsLeftButtonPressed) return;

        var pos = e.GetPosition(QueueList);
        var diff = pos - _dragStartPoint;
        if (Math.Abs(diff.Y) < DragThresholdPixels) return;

        var listBoxItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (listBoxItem?.DataContext is not QueueItemViewModel item) return;

        var index = FindItemIndex(item);
        if (index < 0) return;

        var pressArgs = _dragStartArgs;
        // Only start from the press that began this gesture (stale args from an earlier press are ignored).
        if (pressArgs == null || pressArgs.Pointer != e.Pointer) return;

        _isDragging = true;
        _draggingItem = item;
        item.IsDraggingThis = true;

        // Set up drag ghost text
        DragGhostText.Text = item.DisplayName;
        DragGhost.IsVisible = true;

        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(DragFormat, index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            await DragDrop.DoDragDropAsync(pressArgs, data, DragDropEffects.Move);
        }
        catch (Exception) { /* drag cancelled or failed — not critical */ }
        finally
        {
            _isDragging = false;
            _dragStartArgs = null;
            if (_draggingItem != null) { _draggingItem.IsDraggingThis = false; _draggingItem = null; }
            HideDragVisuals();
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DragFormat))
        {
            e.DragEffects = DragDropEffects.None;
            HideDragVisuals();
            return;
        }
        e.DragEffects = DragDropEffects.Move;

        if (!int.TryParse(e.DataTransfer.TryGetValue(DragFormat), out var srcIndex)) return;
        if (DataContext is not QueuePanelViewModel vm) return;

        var pos = e.GetPosition(QueueList);

        // Position the drag ghost near the cursor
        DragGhost.Margin = new Thickness(Math.Max(0, pos.X + 16), Math.Max(0, pos.Y - 12), 0, 0);

        // Find the ListBoxItem under the cursor and determine above/below
        var hovered = QueueList.GetVisualAt(pos)?.FindAncestorOfType<ListBoxItem>();
        if (hovered?.DataContext is QueueItemViewModel targetVm)
        {
            var tgtIndex = FindItemIndex(targetVm);
            if (tgtIndex < 0) { HideDropIndicator(); return; }

            // Translate item top to the overlay Panel's coordinate space
            var itemTopInList = hovered.TranslatePoint(new Point(0, 0), QueueList);
            if (itemTopInList == null) { HideDropIndicator(); return; }

            var itemH = hovered.Bounds.Height;
            var relY = pos.Y - itemTopInList.Value.Y;
            bool dropBelow = relY >= itemH / 2;

            // Calculate indicator Y position (relative to the Panel which matches QueueList size)
            double lineY = dropBelow ? itemTopInList.Value.Y + itemH : itemTopInList.Value.Y;

            // Calculate the actual Reorder newIndex accounting for remove-then-insert semantics
            if (dropBelow)
                _dropInsertIndex = srcIndex < tgtIndex ? tgtIndex : tgtIndex + 1;
            else
                _dropInsertIndex = srcIndex < tgtIndex ? tgtIndex - 1 : tgtIndex;

            // Clamp to valid range
            _dropInsertIndex = Math.Clamp(_dropInsertIndex, 0, vm.Items.Count - 1);

            // Don't show indicator if dropping in same position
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
            var last = QueueList.ContainerFromIndex(vm.Items.Count - 1);
            if (last?.TranslatePoint(new Point(0, last.Bounds.Height), QueueList) is { } end && pos.Y >= end.Y) ShowDropAt(vm.Items.Count - 1, end.Y);
            else if (QueueList.ContainerFromIndex(0)?.TranslatePoint(default, QueueList) is { } start && pos.Y <= start.Y) ShowDropAt(0, start.Y);

            void ShowDropAt(int index, double lineY)
            {
                _dropInsertIndex = index;
                DropIndicator.Margin = new Thickness(0, Math.Max(0, lineY), 0, 0);
                DropIndicator.IsVisible = index != srcIndex;
            }
        }
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        HideDropIndicator();
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var target = _dropInsertIndex;
        HideDragVisuals();
        if (!e.DataTransfer.Contains(DragFormat)) return;
        if (DataContext is not QueuePanelViewModel vm) return;
        if (!int.TryParse(e.DataTransfer.TryGetValue(DragFormat), out var oldIndex)) return;
        if (target < 0) return;

        vm.MoveItem(oldIndex, target);
    }

    private void HideDragVisuals()
    {
        DragGhost.IsVisible = false;
        HideDropIndicator();
    }

    private void HideDropIndicator()
    {
        _dropInsertIndex = -1; // no line, so a drop here moves nothing
        DropIndicator.IsVisible = false;
    }

    private int FindItemIndex(QueueItemViewModel item)
    {
        if (DataContext is not QueuePanelViewModel vm) return -1;
        return vm.Items.IndexOf(item);
    }
}
