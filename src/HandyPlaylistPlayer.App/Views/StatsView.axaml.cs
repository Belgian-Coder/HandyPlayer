using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.App.Views;

public partial class StatsView : UserControl
{
    public StatsView()
    {
        InitializeComponent();
        // Only on a row: a double click on the header sorts.
        HistoryGrid.DoubleTapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true) != null) PlaySelected();
        };
        // Before the grid: it uses Enter to go to the next row.
        HistoryGrid.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            PlaySelected();
        }, RoutingStrategies.Tunnel);
    }

    private void PlaySelected() => (DataContext as StatsViewModel)?.PlayAgainCommand.Execute(HistoryGrid.SelectedItem as PlaybackHistoryEntry);
}
