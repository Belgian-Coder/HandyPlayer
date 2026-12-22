using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.App.Views;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

[Collection(UiCollection.Name)]
public sealed class WindowKeysTests(UiFixture ui)
{
    /// <summary>Without a mouse, Space was play or pause on every page and never pressed the button that had the focus.</summary>
    [Fact]
    public Task Space_PressesTheFocusedButton_OutsideThePlayer() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Library");
        var library = (LibraryViewModel)d.Main.OverlayPage!;
        var before = library.IsGridView;
        d.Window.GetVisualDescendants().OfType<LibraryView>().Last().GetVisualDescendants().OfType<ToggleButton>().First(b => b.IsEffectivelyVisible).Focus();

        d.Press(Key.Space, PhysicalKey.Space);

        Assert.NotEqual(before, library.IsGridView);
        library.IsGridView = before;
        await d.ClickAsync("Nav.NowPlaying");
    });

    [Fact]
    public Task LeavingFullScreen_GoesBackToAMaximizedWindow() => ui.RunAsync(d =>
    {
        var window = (MainWindow)d.Window;
        try
        {
            window.WindowState = WindowState.Maximized;
            window.SetFullscreen(d.Main, true);
            Assert.Equal(WindowState.FullScreen, window.WindowState);
            window.SetFullscreen(d.Main, false);
            Assert.Equal(WindowState.Maximized, window.WindowState);
        }
        finally { window.WindowState = WindowState.Normal; }
        return Task.CompletedTask;
    });
}
