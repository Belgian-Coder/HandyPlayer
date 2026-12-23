using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HandyPlaylistPlayer.App.Views;

public partial class InputDialog : Window
{
    public InputDialog()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, (_, e) => (Owner as MainWindow)?.OnKeyInDialog(e), RoutingStrategies.Tunnel);
        Opened += (_, _) => (Owner as MainWindow)?.OfferStop(this, StopButton);
    }

    public InputDialog(string prompt, string defaultValue = "") : this()
    {
        PromptText.Text = prompt;
        InputText.Text = defaultValue;
        InputText.SelectAll();
        InputText.AttachedToVisualTree += (_, _) => InputText.Focus();
    }

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(InputText.Text?.Trim());
    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
