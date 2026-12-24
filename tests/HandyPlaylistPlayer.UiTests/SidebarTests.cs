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

    /// <summary>"The device can still move" showed on the player page only: on the other pages nobody knew.</summary>
    [Fact]
    public Task StopWarning_ShowsOnEveryPage_AndCanBeDismissed() => ui.RunAsync(async d =>
    {
        var player = d.Main.Player;
        // The app looks twice a second whether a stop is missing, and none is here: so set it again at each look.
        Control? Warning()
        {
            player.IsStopWarningShown = true;
            return d.TryFind("Sidebar.StopWarning");
        }
        try
        {
            foreach (var page in new[] { "Nav.Library", "Nav.Playlists", "Nav.Patterns", "Nav.Settings", "Nav.Statistics", "Nav.NowPlaying" })
            {
                await d.ClickAsync(page);
                Control? shown = null; // the one that was seen: a second look can fall just after the app hid it again
                await d.WaitUntilAsync(() => (shown = Warning()) != null, $"the warning on {page}");
                Assert.Equal(PlayerViewModel.StopMissingText, Assert.IsType<TextBlock>(shown).Text);
                d.Screenshot(page);
            }
            await d.ClickAsync("Nav.Library");
            player.ErrorText = "Something else";
            await d.WaitUntilAsync(() => Warning() != null, "the warning");
            // The app's own look can hide the warning in the middle of a click: it then has to be clicked again.
            for (var i = 0; i < 5 && player.ErrorText.Length > 0; i++)
            {
                Warning();
                await d.ClickAsync("Sidebar.DismissStopWarning");
            }
            Assert.Null(d.TryFind("Sidebar.StopWarning"));
            Assert.Equal("", player.ErrorText); // as the X on the player page
        }
        finally
        {
            player.DismissErrorCommand.Execute(null);
            await d.ClickAsync("Nav.NowPlaying");
        }
    });
}
