using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;

namespace HandyPlaylistPlayer.App.Controls;

/// <summary>
/// Items panel that places cards of one size in rows and only creates the cards in or near the visible part, so a
/// library of thousands of videos opens at once.
/// </summary>
public sealed class CardPanel : VirtualizingPanel
{
    public static readonly StyledProperty<double> ItemWidthProperty =
        AvaloniaProperty.Register<CardPanel, double>(nameof(ItemWidth), 188);

    public static readonly StyledProperty<double> ItemHeightProperty =
        AvaloniaProperty.Register<CardPanel, double>(nameof(ItemHeight), 128);

    public double ItemWidth { get => GetValue(ItemWidthProperty); set => SetValue(ItemWidthProperty, value); }
    public double ItemHeight { get => GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }

    private readonly Dictionary<int, Control> _realized = [];
    private readonly Stack<Control> _unused = [];
    private Rect _viewport = new(0, 0, 0, 1000); // until the first layout tells the real one
    private int _columns = 1;

    static CardPanel() => AffectsMeasure<CardPanel>(ItemWidthProperty, ItemHeightProperty);

    public CardPanel() => EffectiveViewportChanged += (_, e) =>
    {
        if (e.EffectiveViewport == _viewport) return;
        _viewport = e.EffectiveViewport;
        InvalidateMeasure();
    };

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = Items.Count;
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : ItemWidth;
        _columns = Math.Max(1, (int)(width / ItemWidth));

        // One extra row on both sides, so scrolling a little shows finished cards.
        var firstRow = Math.Max(0, (int)Math.Floor(_viewport.Top / ItemHeight) - 1);
        var lastRow = Math.Max(firstRow, (int)Math.Floor(_viewport.Bottom / ItemHeight) + 1);
        var first = Math.Min(count, firstRow * _columns);
        var end = Math.Min(count, (lastRow + 1) * _columns);

        // The card with the keyboard focus stays, or the arrow keys would lose their place.
        foreach (var (index, card) in _realized.ToList())
            if ((index < first || index >= end) && !card.IsKeyboardFocusWithin) Recycle(index);
        for (var index = first; index < end; index++) Realize(index);

        var size = new Size(ItemWidth, ItemHeight);
        foreach (var card in _realized.Values) card.Measure(size);
        return new Size(width, Math.Ceiling(count / (double)_columns) * ItemHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (index, card) in _realized) card.Arrange(CardRect(index));
        return finalSize;
    }

    private Rect CardRect(int index) =>
        new(index % _columns * ItemWidth, index / _columns * ItemHeight, ItemWidth, ItemHeight);

    private Control Realize(int index)
    {
        if (_realized.TryGetValue(index, out var card)) return card;
        var generator = ItemContainerGenerator!;
        var item = Items[index];
        generator.NeedsContainer(item, index, out var recycleKey);
        if (_unused.TryPop(out card))
        {
            generator.PrepareItemContainer(card, item, index);
            card.SetCurrentValue(IsVisibleProperty, true);
        }
        else
        {
            card = generator.CreateContainer(item, index, recycleKey);
            generator.PrepareItemContainer(card, item, index);
            AddInternalChild(card);
        }
        generator.ItemContainerPrepared(card, item, index);
        return _realized[index] = card;
    }

    private void Recycle(int index)
    {
        if (!_realized.Remove(index, out var card)) return;
        ItemContainerGenerator!.ClearItemContainer(card);
        card.SetCurrentValue(IsVisibleProperty, false);
        _unused.Push(card);
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        // Only the cards in view are built again, so there is no need to follow single changes.
        foreach (var (index, card) in _realized.ToList())
        {
            if (card.IsKeyboardFocusWithin) Dispatcher.UIThread.Post(() => FocusAgain(index), DispatcherPriority.Background);
            Recycle(index);
        }
        InvalidateMeasure();
    }

    /// <summary>The card with the keyboard focus was built again: go on at the selected card, or else at the same place.</summary>
    private void FocusAgain(int index)
    {
        if (Items.Count == 0 || !IsEffectivelyVisible || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is ListBoxItem) return;
        var selected = (ItemsControl as SelectingItemsControl)?.SelectedIndex ?? -1;
        ScrollIntoView(selected >= 0 ? selected : Math.Min(index, Items.Count - 1))?.Focus();
    }

    protected override Control? ScrollIntoView(int index)
    {
        // The list view shares the selection: while the grid is hidden nothing would free the cards built here.
        if (index < 0 || index >= Items.Count || !IsEffectivelyVisible) return null;
        var card = Realize(index);
        card.Measure(new Size(ItemWidth, ItemHeight));
        card.Arrange(CardRect(index));
        card.BringIntoView();
        return card;
    }

    protected override Control? ContainerFromIndex(int index) => _realized.GetValueOrDefault(index);

    protected override int IndexFromContainer(Control container)
    {
        foreach (var (index, card) in _realized)
            if (ReferenceEquals(card, container)) return index;
        return -1;
    }

    protected override IEnumerable<Control> GetRealizedContainers() => _realized.Values;

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var count = Items.Count;
        if (count == 0) return null;
        var current = from is Control card ? IndexFromContainer(card) : -1;
        var page = Math.Max(1, (int)(_viewport.Height / ItemHeight)) * _columns;
        var next = direction switch
        {
            NavigationDirection.First => 0,
            NavigationDirection.Last => count - 1,
            NavigationDirection.Left or NavigationDirection.Previous => current - 1,
            NavigationDirection.Right or NavigationDirection.Next => current + 1,
            NavigationDirection.Up => current - _columns,
            NavigationDirection.Down => current + _columns,
            NavigationDirection.PageUp => Math.Max(current % _columns, current - page),
            NavigationDirection.PageDown => Math.Min(count - 1, current + page),
            _ => current,
        };
        if (current < 0 && direction != NavigationDirection.Last) next = 0;
        if (wrap) next = (next % count + count) % count;
        return next >= 0 && next < count ? ScrollIntoView(next) : from;
    }
}
