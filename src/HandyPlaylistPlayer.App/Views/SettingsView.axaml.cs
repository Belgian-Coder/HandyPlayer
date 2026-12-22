using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.GetWindow = () => this.FindAncestorOfType<Window>();

            // Only assign once — ViewModel is a singleton, so subsequent
            // DataContextChanged calls would accumulate closures capturing this view.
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

    private void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // A choice in a list on the page comes here too, and moved the page away from it.
        if (!ReferenceEquals(e.Source, sender)) return;
        // Scroll each newly selected tab's ScrollViewer to the top
        if (sender is TabControl tc && tc.SelectedItem is TabItem tab)
        {
            var sv = tab.FindDescendantOfType<ScrollViewer>();
            sv?.ScrollToHome();
        }

        if (DataContext is SettingsViewModel { FocusConnectionKey: true } vm)
        {
            vm.FocusConnectionKey = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ConnectionKeyBox.Focus(), Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || !vm.IsCapturingKey) return;

        if (e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            // A modifier on its own is not a shortcut: keep waiting.
        }
        // Escape is the usual Emergency Stop key, so that shortcut takes it.
        else if (e.Key == Key.Tab || e.Key == Key.Escape && vm.EditingKeybinding?.Action != nameof(KeybindingMap.Escape))
        {
            vm.CancelKeyCaptureCommand.Execute(null);
            if (e.Key == Key.Tab) return; // it goes to the next field, here and on every page
        }
        else
        {
            vm.ApplyCapturedKey(e.Key.ToString());
        }
        e.Handled = true;
    }
}
