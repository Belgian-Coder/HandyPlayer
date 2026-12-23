using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.App.Views;

public partial class OverrideControlsView : UserControl
{
    public OverrideControlsView()
    {
        InitializeComponent();
        // The list reports no change when the preset that is shown is chosen again, such as after a slider was moved.
        // Before the list itself sees the input: it closes then.
        PresetBox.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && ItemOf(e.Source) is { } item
                && new Rect(item.Bounds.Size).Contains(e.GetPosition(item))) ApplyAgain(item);
        }, RoutingStrategies.Tunnel);
        PresetBox.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space && ItemOf(e.Source) is { } item) ApplyAgain(item);
        }, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is OverrideControlsViewModel vm)
                vm.ConfirmAction ??= async message =>
                    TopLevel.GetTopLevel(this) is Window window && await new ConfirmDialog(message).ShowDialog<bool?>(window) == true;
        };
    }

    private static ComboBoxItem? ItemOf(object? source) =>
        (source as Visual)?.FindAncestorOfType<ComboBoxItem>(includeSelf: true);

    private void ApplyAgain(ComboBoxItem item)
    {
        if (DataContext is OverrideControlsViewModel vm && item.DataContext is Preset preset) vm.ApplyAgain(preset);
    }
}
