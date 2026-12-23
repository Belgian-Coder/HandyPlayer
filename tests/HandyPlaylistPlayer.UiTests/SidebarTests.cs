using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.App.Views;
using HandyPlaylistPlayer.Core.Models;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

[Collection(UiCollection.Name)]
public sealed class SidebarTests(UiFixture ui)
{
    /// <summary>The help text of a page button must not open over the next button and take its click.</summary>
    [Fact]
    public Task NextPageButton_StaysClickable_WhileTheMouseRests() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        // Leave and come back: after a click the tooltip stays closed while the mouse does not move away.
        var item = d.Find("Nav.NowPlaying");
        d.Window.MouseMove(new(700, 20));
        UiDriver.Pump();
        d.Window.MouseMove(item.TranslatePoint(new(item.Bounds.Width / 2, item.Bounds.Height / 2), d.Window)!.Value);
        var rest = Stopwatch.StartNew();
        await d.WaitUntilAsync(() => rest.ElapsedMilliseconds > 1000, "the time a tooltip needs to open");
        d.Screenshot("mouse rests");
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>The sidebar and the key list name the keys that are set, not the standard ones.</summary>
    [Fact]
    public Task ShortcutTexts_FollowTheKeysOfTheUser() => ui.RunAsync(d =>
    {
        var window = (MainWindow)d.Window;
        var vm = (MainViewModel)window.DataContext!;
        try
        {
            window.ReloadKeybindings(new KeybindingMap { PlayPause = "K", Escape = "OemPeriod" });
            UiDriver.Pump();
            Assert.Contains("K: Play / Pause", vm.ShortcutHints);
            Assert.Contains(".: Emergency Stop", vm.ShortcutHints);
            Assert.Contains(new ShortcutHelpEntry("K", "Play / Pause"), vm.ShortcutHelp);
            Assert.Contains("Press F11 / F to leave", vm.FullscreenHint); // another stop key would also stop
            Assert.Equal("Emergency Stop (.)", ToolTip.GetTip(d.Find("Sidebar.EmergencyStop")));
        }
        finally
        {
            window.ReloadKeybindings(new KeybindingMap());
        }
        vm.ShowShortcutHelp = true;
        UiDriver.Pump();
        d.Screenshot("key list");
        vm.ShowShortcutHelp = false;
        return Task.CompletedTask;
    });
}
