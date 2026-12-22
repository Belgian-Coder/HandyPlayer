using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HandyPlaylistPlayer.App.Views;

public partial class InputDialog : Window
{
    public InputDialog()
    {
        InitializeComponent();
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
