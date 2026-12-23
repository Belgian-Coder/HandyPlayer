using Avalonia.Controls;
using HandyPlaylistPlayer.App.ViewModels;

namespace HandyPlaylistPlayer.App.Views;

public partial class OverrideControlsView : UserControl
{
    public OverrideControlsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is OverrideControlsViewModel vm)
                vm.ConfirmAction ??= async message =>
                    TopLevel.GetTopLevel(this) is Window window && await new ConfirmDialog(message).ShowDialog<bool?>(window) == true;
        };
    }
}
