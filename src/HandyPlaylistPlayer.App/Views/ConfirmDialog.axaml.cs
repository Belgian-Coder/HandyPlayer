using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HandyPlaylistPlayer.App.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, (_, e) => (Owner as MainWindow)?.OnKeyInDialog(e), RoutingStrategies.Tunnel);
        Opened += (_, _) => (Owner as MainWindow)?.OfferStop(this, StopButton);
    }

    public ConfirmDialog(string message) : this()
    {
        MessageText.Text = message;
        // Every question starts with what it does. "Delete" is only for files on the disk.
        ConfirmButton.Content = message.Split(' ')[0] is "Remove" or "Clear" or "Empty" or "Reset" ? message.Split(' ')[0] : "Delete";
        CancelButton.AttachedToVisualTree += (_, _) => CancelButton.Focus();
    }

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);
    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
