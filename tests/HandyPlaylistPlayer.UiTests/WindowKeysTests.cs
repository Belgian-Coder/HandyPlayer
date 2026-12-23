using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.App.Views;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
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

    /// <summary>Page Down on a page that scrolls started the next video, and with it the device.</summary>
    [Fact]
    public Task PageDown_OnAnotherPage_DoesNotStartTheNextVideo() => ui.RunAsync(async d =>
    {
        var queue = d.Service<IQueueService>();
        queue.Clear();
        queue.Enqueue([Item("a"), Item("b")]);
        await d.ClickAsync("Nav.Settings");
        // Not the sidebar: a list keeps this key for itself
        Assert.True(d.Window.GetVisualDescendants().OfType<SettingsView>().Last().GetVisualDescendants().OfType<TabItem>().First(t => t.IsEffectivelyVisible).Focus());
        d.Press(Key.PageUp, PhysicalKey.PageUp);
        d.Press(Key.PageDown, PhysicalKey.PageDown);
        await Task.Delay(100); // the key must start nothing: a moment in which it could
        UiDriver.Pump();
        Assert.Equal(-1, queue.CurrentIndex);

        await d.ClickAsync("Nav.NowPlaying"); // there it is the shortcut
        Assert.True(d.Find("Player.PlayPause").Focus());
        d.Press(Key.PageDown, PhysicalKey.PageDown);
        await d.WaitUntilAsync(() => queue.CurrentIndex >= 0, "the first video");
        await d.Service<IPlaybackCoordinator>().StopAsync();
        queue.Clear();
        UiDriver.Pump();

        static QueueItem Item(string name) => new() { Video = new MediaItem { Filename = name, FullPath = $"/none/{name}.mp4", Extension = ".mp4" } };
    });

    /// <summary>The list of shortcuts covers the video: a key tried there started it, and the device.</summary>
    [Fact]
    public Task UnderTheShortcutHelp_AKeyDoesNotStartAVideo() => ui.RunAsync(async d =>
    {
        var queue = d.Service<IQueueService>();
        queue.Clear();
        queue.Enqueue([new() { Video = new MediaItem { Filename = "a", FullPath = "/none/a.mp4", Extension = ".mp4" } }]);
        await d.ClickAsync("Nav.NowPlaying");
        Assert.True(d.Find("Player.PlayPause").Focus());
        d.Main.ShowShortcutHelp = true;
        try
        {
            d.Press(Key.N, PhysicalKey.N);
            d.Press(Key.Space, PhysicalKey.Space);
            await Task.Delay(100); // the key must start nothing: a moment in which it could
            UiDriver.Pump();
            Assert.Equal(-1, queue.CurrentIndex);
            Assert.False(d.Main.Player.IsPlaying);
        }
        finally
        {
            d.Main.ShowShortcutHelp = false;
            await d.Service<IPlaybackCoordinator>().StopAsync();
            queue.Clear();
        }
    });

    /// <summary>The focus stays on a hidden button or in the sidebar: Space pressed it, and Page Down left the page.</summary>
    [Fact]
    public Task UnderTheShortcutHelp_NoKeyReachesAHiddenControl() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        await PlayAsync(d, ui);
        await d.ClickAsync("Nav.Library");
        var library = (LibraryViewModel)d.Main.OverlayPage!;
        var grid = library.IsGridView;
        d.Window.GetVisualDescendants().OfType<LibraryView>().Last().GetVisualDescendants().OfType<ToggleButton>().First(b => b.IsEffectivelyVisible).Focus();
        try
        {
            d.Main.ShowShortcutHelp = true;
            d.Press(Key.Space, PhysicalKey.Space);
            await d.WaitUntilAsync(() => !d.Main.Player.IsPlaying, "it pauses");
            Assert.Equal(grid, library.IsGridView);

            d.Main.ShowShortcutHelp = false;
            await d.ClickAsync("Nav.NowPlaying"); // its row keeps the focus
            d.Main.ShowShortcutHelp = true;
            d.Press(Key.PageDown, PhysicalKey.PageDown);
            UiDriver.Pump();
            Assert.Null(d.Main.OverlayPage);
        }
        finally
        {
            d.Main.ShowShortcutHelp = false;
            library.IsGridView = grid;
            await d.Service<IPlaybackCoordinator>().StopAsync();
        }
    });

    /// <summary>Full screen and back leaves the focus on the player under the page: Space started it unseen.</summary>
    [Fact]
    public Task AFocusedControlOfTheCoveredPlayer_IsNotPressed() => ui.RunAsync(async d =>
    {
        var queue = d.Service<IQueueService>();
        queue.Clear();
        queue.Enqueue([new() { Video = new MediaItem { Filename = "a", FullPath = "/none/a.mp4", Extension = ".mp4" } }]);
        await d.ClickAsync("Nav.NowPlaying");
        var play = d.Find("Player.PlayPause");
        await d.ClickAsync("Nav.Library");
        Assert.True(play.Focus());
        d.Press(Key.Space, PhysicalKey.Space);
        d.Press(Key.Enter, PhysicalKey.Enter);
        await Task.Delay(100); // the key must start nothing: a moment in which it could
        UiDriver.Pump();
        Assert.Equal(-1, queue.CurrentIndex);
        queue.Clear();
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>After a click on the volume or a list, Space did nothing; a held Space paused and played again and again.</summary>
    [Fact]
    public Task Space_WorksAfterASliderOrAClosedList_AndAHeldKeyCountsOnce() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        await PlayAsync(d, ui);
        var player = d.Window.GetVisualDescendants().OfType<PlayerView>().First();
        var volume = player.GetVisualDescendants().OfType<Slider>().First(s => Avalonia.Automation.AutomationProperties.GetName(s) == "Volume" && s.IsEffectivelyVisible);
        var list = new ComboBox { ItemsSource = new[] { "one", "two" }, SelectedIndex = 0 };
        var panel = (Panel)volume.GetVisualParent()!;
        panel.Children.Add(list);
        UiDriver.Pump();
        try
        {
            foreach (var control in new Control[] { volume, list })
            {
                Assert.True(control.Focus(NavigationMethod.Pointer));
                var played = d.Main.Player.IsPlaying;
                d.Press(Key.Space, PhysicalKey.Space);
                await d.WaitUntilAsync(() => d.Main.Player.IsPlaying != played, $"Space on the {control.GetType().Name}");
            }
            Assert.False(list.IsDropDownOpen);

            var before = d.Main.Player.IsPlaying;
            d.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            await d.WaitUntilAsync(() => d.Main.Player.IsPlaying != before, "the first press");
            d.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null); // held down
            d.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            await Task.Delay(100); // the repeat must do nothing: a moment in which it could
            UiDriver.Pump();
            Assert.NotEqual(before, d.Main.Player.IsPlaying);
            d.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            d.Press(Key.Space, PhysicalKey.Space); // released and pressed again: it counts
            await d.WaitUntilAsync(() => d.Main.Player.IsPlaying == before, "the next press");
        }
        finally
        {
            panel.Children.Remove(list);
            await d.Service<IPlaybackCoordinator>().StopAsync();
        }
    });

    [Fact]
    public Task AHeldFullscreenKey_SwitchesOnce() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        try
        {
            d.Window.KeyPress(Key.F, RawInputModifiers.None, PhysicalKey.F, null);
            UiDriver.Pump();
            d.Window.KeyPress(Key.F, RawInputModifiers.None, PhysicalKey.F, null); // held down
            UiDriver.Pump();
            Assert.True(d.Main.IsFullscreen);
        }
        finally
        {
            d.Window.KeyRelease(Key.F, RawInputModifiers.None, PhysicalKey.F, null);
            d.Press(Key.F, PhysicalKey.F);
        }
        Assert.False(d.Main.IsFullscreen);
    });

    /// <summary>"-" typed on the library moved the script, unseen.</summary>
    [Fact]
    public Task OnAnotherPage_TheOffsetKeysDoNothing() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Settings");
        Assert.True(d.Window.GetVisualDescendants().OfType<SettingsView>().Last().GetVisualDescendants().OfType<TabItem>().First(t => t.IsEffectivelyVisible).Focus());
        var offset = d.Main.Player.OverrideControls.OffsetMs;
        d.Press(Key.OemPlus, PhysicalKey.Equal);
        Assert.Equal(offset, d.Main.Player.OverrideControls.OffsetMs);
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>On another page nobody sees the video: N started the next one, and with it the device.</summary>
    [Fact]
    public Task OnAnotherPage_AKeyDoesNotStartAVideo() => ui.RunAsync(async d =>
    {
        var queue = d.Service<IQueueService>();
        queue.Clear();
        queue.Enqueue([new() { Video = new MediaItem { Filename = "a", FullPath = "/none/a.mp4", Extension = ".mp4" } }]);
        await d.ClickAsync("Nav.Library");
        d.Press(Key.N, PhysicalKey.N);
        await Task.Delay(100); // the key must start nothing: a moment in which it could
        UiDriver.Pump();
        Assert.Equal(-1, queue.CurrentIndex);
        queue.Clear();

        await d.ClickAsync("Nav.Settings"); // a list keeps Space for itself
        Assert.True(d.Window.GetVisualDescendants().OfType<SettingsView>().Last().GetVisualDescendants().OfType<TabItem>().First(t => t.IsEffectivelyVisible).Focus());
        await PlayAsync(d, ui); // what plays can be paused from there, not played again
        await d.WaitUntilAsync(() => d.Main.Player.IsPlaying, "it plays");
        d.Press(Key.Space, PhysicalKey.Space);
        await d.WaitUntilAsync(() => !d.Main.Player.IsPlaying, "it pauses");
        d.Press(Key.Space, PhysicalKey.Space);
        await Task.Delay(100); // the key must start nothing: a moment in which it could
        UiDriver.Pump();
        Assert.False(d.Main.Player.IsPlaying);
        await d.Service<IPlaybackCoordinator>().StopAsync();
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>Tab to Emergency Stop and Space: the shortcut played the video, and the button did nothing.</summary>
    [Fact]
    public Task Space_OnTheEmergencyStopButton_StopsAndNeverPlays() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        await PlayAsync(d, ui);
        await d.Service<IPlaybackCoordinator>().PauseAsync();
        await d.WaitUntilAsync(() => !d.Main.Player.IsPlaying, "it pauses");
        ui.Device.Calls.Clear();
        Assert.True(d.Find("Player.EmergencyStop").Focus());
        d.Press(Key.Space, PhysicalKey.Space);
        await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        Assert.False(d.Main.Player.IsPlaying);
    });

    /// <summary>With another key for Emergency Stop there was none while typing, and Escape did nothing.</summary>
    [Fact]
    public Task Escape_StopsWhileSomethingMoves_AlsoWithAnotherKeyForThat() => ui.RunAsync(async d =>
    {
        SettingsViewModel? settings = null;
        try
        {
            await WithKeyCaptureAsync(d, (page, entry, _) =>
            {
                settings = page;
                d.Press(Key.K, PhysicalKey.K);
                Assert.Equal("K", entry.Key);
                return Task.CompletedTask;
            }, "Escape");
            await d.ClickAsync("Nav.NowPlaying");
            ui.Device.Calls.Clear();
            await PlayAsync(d, ui);
            await d.WaitUntilAsync(() => d.Main.Player.IsPlaying, "it plays");
            d.Press(Key.Escape, PhysicalKey.Escape);
            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        }
        finally
        {
            if (settings != null) settings.ConfirmAction = _ => Task.FromResult(true);
            settings?.ResetKeybindingsCommand.Execute(null);
            await d.Service<IPlaybackCoordinator>().StopAsync();
            await d.ClickAsync("Nav.NowPlaying");
        }
    });

    /// <summary>A key of its own for Emergency Stop only left full screen, and the device went on.</summary>
    [Fact]
    public Task AnotherStopKey_InFullScreen_StopsAtTheFirstPress() => ui.RunAsync(async d =>
    {
        SettingsViewModel? settings = null;
        try
        {
            await WithKeyCaptureAsync(d, (page, entry, _) =>
            {
                settings = page;
                d.Press(Key.K, PhysicalKey.K);
                return Task.CompletedTask;
            }, "Escape");
            await d.ClickAsync("Nav.NowPlaying");
            await PlayAsync(d, ui);
            ((MainWindow)d.Window).SetFullscreen(d.Main, true);
            UiDriver.Pump();
            ui.Device.Calls.Clear();
            d.Press(Key.K, PhysicalKey.K);
            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
            Assert.False(d.Main.IsFullscreen);
        }
        finally
        {
            ((MainWindow)d.Window).SetFullscreen(d.Main, false);
            if (settings != null) settings.ConfirmAction = _ => Task.FromResult(true);
            settings?.ResetKeybindingsCommand.Execute(null);
            await d.Service<IPlaybackCoordinator>().StopAsync();
            await d.ClickAsync("Nav.NowPlaying");
        }
    });

    /// <summary>While another script was being loaded nothing counted as moving: Escape was ignored on another page.</summary>
    [Fact]
    public Task Escape_OnAnotherPage_StopsWhileAScriptIsOpening() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Library");
        var opening = typeof(PlayerViewModel).GetField("_scriptsOpening", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        try
        {
            opening.SetValue(d.Main.Player, 1);
            ui.Device.Calls.Clear();
            d.Press(Key.Escape, PhysicalKey.Escape);
            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        }
        finally
        {
            opening.SetValue(d.Main.Player, 0);
            await d.Service<IPlaybackCoordinator>().StopAsync();
            await d.ClickAsync("Nav.NowPlaying");
        }
    });

    /// <summary>While the pattern was uploaded nothing counted as moving: Escape was ignored, and the pattern started.</summary>
    [Fact]
    public Task Escape_StopsWhileAPatternIsStarting() => ui.RunAsync(async d =>
    {
        var upload = new TaskCompletionSource();
        await d.ClickAsync("Nav.Patterns");
        try
        {
            ui.Device.Calls.Clear();
            ui.Device.Upload = upload.Task;
            _ = d.Service<PatternModeViewModel>().PlayPatternCommand.ExecuteAsync(null);
            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("SetupScript"), "the upload");
            d.Press(Key.Escape, PhysicalKey.Escape);
            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        }
        finally
        {
            ui.Device.Upload = null;
            upload.TrySetResult();
            await d.Service<IPlaybackCoordinator>().StopAsync();
            await d.ClickAsync("Nav.NowPlaying");
        }
    });

    /// <summary>With the focus in a box under the list of shortcuts, a stop key of one letter only typed there.</summary>
    [Fact]
    public Task AStopKeyOfOneLetter_StopsUnderTheHelp_AlsoFromAHiddenTextBox() => ui.RunAsync(async d =>
    {
        SettingsViewModel? settings = null;
        try
        {
            await WithKeyCaptureAsync(d, (page, entry, _) =>
            {
                settings = page;
                d.Press(Key.K, PhysicalKey.K);
                return Task.CompletedTask;
            }, "Escape");
            await d.ClickAsync("Nav.NowPlaying");
            await PlayAsync(d, ui);
            await d.ClickAsync("Nav.Library");
            var box = d.Window.GetVisualDescendants().OfType<LibraryView>().Last().GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible);
            Assert.True(box.Focus());
            d.Main.ShowShortcutHelp = true;
            ui.Device.Calls.Clear();
            d.Press(Key.K, PhysicalKey.K);
            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        }
        finally
        {
            d.Main.ShowShortcutHelp = false;
            if (settings != null) settings.ConfirmAction = _ => Task.FromResult(true);
            settings?.ResetKeybindingsCommand.Execute(null);
            await d.Service<IPlaybackCoordinator>().StopAsync();
            await d.ClickAsync("Nav.NowPlaying");
        }
    });

    /// <summary>The video was still opening: Space was ignored, and it then played with the device, unseen.</summary>
    [Fact]
    public Task Space_UnderTheHelp_HoldsBackAVideoThatIsStillOpening() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        var loading = typeof(PlayerViewModel).GetField("_loading", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var coordinator = d.Service<IPlaybackCoordinator>();
        d.Main.ShowShortcutHelp = true;
        try
        {
            loading.SetValue(d.Main.Player, 1);
            var stops = coordinator.StopCount;
            d.Press(Key.Space, PhysicalKey.Space);
            await d.WaitUntilAsync(() => coordinator.StopCount != stops, "the pause");
        }
        finally
        {
            loading.SetValue(d.Main.Player, 0);
            d.Main.ShowShortcutHelp = false;
            await coordinator.StopAsync();
        }
    });

    /// <summary>Full screen and back can leave the focus on a slider under the page: the arrows moved the range.</summary>
    [Fact]
    public Task Arrows_DoNotMoveASliderOfTheCoveredPlayer() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        var overrides = d.Main.Player.OverrideControls;
        var (shown, range) = (overrides.IsPanelVisible, overrides.RangeMax);
        try
        {
            overrides.IsPanelVisible = true;
            overrides.RangeMax = 80;
            UiDriver.Pump();
            var slider = d.Window.GetVisualDescendants().OfType<Slider>()
                .First(s => Avalonia.Automation.AutomationProperties.GetName(s) == "Highest position");
            await d.ClickAsync("Nav.Library");
            Assert.True(slider.Focus());
            d.Press(Key.Left, PhysicalKey.ArrowLeft);
            UiDriver.Pump();
            Assert.Equal(80, overrides.RangeMax);
        }
        finally
        {
            overrides.RangeMax = range;
            overrides.IsPanelVisible = shown;
            await d.ClickAsync("Nav.NowPlaying");
        }
    });

    /// <summary>Space is the only key for a check box, and it played the video.</summary>
    [Fact]
    public Task Space_ChangesACheckBox_ThatWasReachedWithTab() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        var settings = d.Main.Player.OverrideControls;
        settings.IsPanelVisible = true;
        try
        {
            CheckBox? FindBox() => d.Window.GetVisualDescendants().OfType<OverrideControlsView>().LastOrDefault()?.GetVisualDescendants()
                .OfType<CheckBox>().FirstOrDefault(x => x.IsEffectivelyVisible && x.IsEffectivelyEnabled);
            await d.WaitUntilAsync(() => FindBox() != null, "the panel with its check boxes");
            var box = FindBox()!;
            var before = box.IsChecked;
            Assert.True(box.Focus(NavigationMethod.Tab));
            d.Press(Key.Space, PhysicalKey.Space);
            Assert.NotEqual(before, box.IsChecked);
            Assert.False(d.Main.Player.IsPlaying);
            box.IsChecked = before;
        }
        finally { settings.IsPanelVisible = false; }
    });

    /// <summary>In fullscreen both buttons were hidden: with the mouse there was no way to stop the device at once.</summary>
    [Fact]
    public Task Fullscreen_HasAnEmergencyStop() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        await PlayAsync(d, ui);
        var window = (MainWindow)d.Window;
        window.SetFullscreen(d.Main, true);
        try
        {
            UiDriver.Pump();
            d.Screenshot("fullscreen stop");
            await d.ClickAsync("Fullscreen.EmergencyStop");
            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        }
        finally { window.SetFullscreen(d.Main, false); }
        UiDriver.Pump();
        Assert.Throws<InvalidOperationException>(() => d.Find("Fullscreen.EmergencyStop")); // it is hidden again
    });

    /// <summary>With nothing moving, Escape in the search box closed the paused video.</summary>
    [Fact]
    public Task Escape_InASearchBox_LeavesThePausedVideo() => ui.RunAsync(async d =>
    {
        await d.Service<IPlaybackCoordinator>().StopAsync();
        await d.WaitUntilAsync(() => !d.Main.Player.IsPlaying, "nothing plays");
        await d.ClickAsync("Nav.Library");
        ui.Device.Calls.Clear();
        Assert.True(d.Window.GetVisualDescendants().OfType<LibraryView>().Last().GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible).Focus());
        d.Press(Key.Escape, PhysicalKey.Escape);
        await Task.Delay(100); // the key must start nothing: a moment in which it could
        UiDriver.Pump();
        Assert.DoesNotContain("EmergencyStop", ui.Device.Calls);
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

    private static async Task PlayAsync(UiDriver d, UiFixture ui)
    {
        await d.Main.Player.PlayPauseCommand.ExecuteAsync(null);
        if (!d.Main.Player.IsPlaying) await d.Service<IPlaybackCoordinator>().LoadPatternAsync(
            new FunscriptDocument { Actions = [new(0, 0), new(60_000, 100)] });
        if (!d.Main.Player.IsPlaying) await d.Service<IPlaybackCoordinator>().PlayAsync();
        await d.WaitUntilAsync(() => d.Main.Player.IsPlaying, "it plays");
        ui.Device.Calls.Clear();
    }

    /// <summary>The key was only marked as used after the play had finished, so the focused button got it too and paused.</summary>
    [Fact]
    public Task Space_WhileThePlayTakesLong_DoesNotAlsoPressTheButton() => ui.RunAsync(async d =>
    {
        await PlayAsync(d, ui);
        var coordinator = d.Service<IPlaybackCoordinator>();
        await coordinator.StopAsync();
        d.Main.Player.CurrentVideoPath = "/none/slow.mp4";
        await coordinator.LoadAsync("/none/slow.mp4", null);
        await d.WaitUntilAsync(() => !d.Main.Player.IsPlaying, "it is paused");
        await d.ClickAsync("Nav.NowPlaying");
        Assert.True(d.Find("Player.PlayPause").Focus());
        var play = new TaskCompletionSource();
        ui.Player.PlayTakes = play.Task;
        ui.Player.Calls.Clear();
        try
        {
            d.Press(Key.Space, PhysicalKey.Space);
            await d.WaitUntilAsync(() => ui.Player.Calls.Contains("Play"), "the play");
        }
        finally
        {
            ui.Player.PlayTakes = Task.CompletedTask;
            play.SetResult();
        }
        UiDriver.Pump();
        Assert.Equal(["Play"], ui.Player.Calls); // the button would play or pause again
        await coordinator.StopAsync();
    });

    [Fact]
    public Task Tab_StaysOutOfThePlayer_BehindAnotherPage() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Statistics");
        for (var i = 0; i < 60; i++)
        {
            d.Press(Key.Tab, PhysicalKey.Tab);
            var focused = d.Window.FocusManager?.GetFocusedElement() as Avalonia.Visual;
            Assert.Null(focused?.FindAncestorOfType<PlayerView>());
        }
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>A question is a window of its own: the key did nothing while it was open.</summary>
    [Fact]
    public Task EmergencyStop_WorksWhileAQuestionIsOpen() => ui.RunAsync(async d =>
    {
        await PlayAsync(d, ui);
        var question = new ConfirmDialog("Remove this?");
        var answer = question.ShowDialog<bool?>(d.Window);
        UiDriver.Pump();

        question.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

        await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        await d.WaitUntilAsync(() => answer.IsCompleted, "the question closes");
        Assert.NotEqual(true, await answer);

        ui.Device.Calls.Clear();
        await d.WaitUntilAsync(() => !d.Main.Player.IsPlaying, "it stopped");
        var other = new ConfirmDialog("Remove this?");
        _ = other.ShowDialog<bool?>(d.Window);
        UiDriver.Pump();
        other.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        UiDriver.Pump();
        Assert.DoesNotContain("EmergencyStop", ui.Device.Calls); // nothing moved: Escape only closes the question
        Assert.False(other.FindControl<Button>("StopButton")?.IsVisible ?? false);
    });

    /// <summary>A question covers the red button of the sidebar: with only a mouse, stopping took two clicks.</summary>
    [Fact]
    public Task AQuestion_HasItsOwnStopButton_WhileSomethingPlays() => ui.RunAsync(async d =>
    {
        await PlayAsync(d, ui);
        var question = new ConfirmDialog("Remove this?");
        var answer = question.ShowDialog<bool?>(d.Window);
        UiDriver.Pump();
        var stop = question.FindControl<Button>("StopButton")!;
        Assert.True(stop.IsVisible);

        stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        await d.WaitUntilAsync(() => answer.IsCompleted, "the question closes");
        Assert.NotEqual(true, await answer);
    });

    [Fact]
    public Task EmergencyStop_WorksWhileADatabaseErrorIsShown() => ui.RunAsync(async d =>
    {
        await PlayAsync(d, ui);
        StartupProblem.ShowDatabaseError(d.Window, new Microsoft.Data.Sqlite.SqliteException("database or disk is full", 13), "data");
        UiDriver.Pump();
        var message = Assert.Single(d.Window.OwnedWindows);

        message.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

        await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
        await d.WaitUntilAsync(() => d.Window.OwnedWindows.Count == 0, "the message closes");
    });

    /// <summary>After a click in the sidebar its row keeps the focus, and no shortcut worked any more.</summary>
    [Fact]
    public Task Shortcuts_WorkAfterAClickInTheSidebar() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Nav.NowPlaying");
        Assert.IsType<ListBoxItem>(d.Window.FocusManager?.GetFocusedElement());
        var volume = d.Main.Player.Volume;

        d.Press(Key.M, PhysicalKey.M);
        Assert.NotEqual(volume, d.Main.Player.Volume);
        d.Press(Key.M, PhysicalKey.M);
        Assert.Equal(volume, d.Main.Player.Volume);

        d.Press(Key.Down, PhysicalKey.ArrowDown); // the list itself uses this one
        Assert.Equal(1, d.Main.SelectedNavIndex);
        await d.ClickAsync("Nav.NowPlaying");
    });

    [Fact]
    public Task KeyHelp_ClosesWithEscape() => ui.RunAsync(d =>
    {
        ui.Device.Calls.Clear();
        d.Main.ShowShortcutHelp = true;
        d.Screenshot("help");
        d.Press(Key.Escape, PhysicalKey.Escape);
        Assert.False(d.Main.ShowShortcutHelp);
        Assert.DoesNotContain("EmergencyStop", ui.Device.Calls);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FullScreen_LeftWithAButtonOfTheSystem_ShowsTheSidebarAgain() => ui.RunAsync(async d =>
    {
        var window = (MainWindow)d.Window;
        window.SetFullscreen(d.Main, true);
        window.WindowState = WindowState.Normal;
        await d.WaitUntilAsync(() => !d.Main.IsFullscreen, "the app is out of fullscreen too");
        Assert.False(d.Main.Player.IsFullscreen);
    });

    [Fact]
    public Task QueueAndScriptSettings_SayWhatIsOn() => ui.RunAsync(async d =>
    {
        var queue = d.Service<IQueueService>();
        var panel = d.Main.Player.QueuePanel;
        var wasVisible = panel.IsVisible;
        panel.IsVisible = true;
        try
        {
            queue.Clear(); // another test can have left a video
            d.Screenshot("queue empty");
            await d.ClickAsync("Queue.OpenLibrary");
            Assert.IsType<LibraryViewModel>(d.Main.OverlayPage);
            await d.ClickAsync("Nav.NowPlaying");
            queue.Enqueue(Enumerable.Range(1, 6).Select(i => new QueueItem
            {
                Video = new MediaItem { Id = 9000 + i, Filename = $"Holiday part {i}.mp4", FullPath = $"/none/Holiday part {i}.mp4", Extension = ".mp4", DurationMs = 60_000 * i },
            }));
            UiDriver.Pump();
            panel.CycleShuffleModeCommand.Execute(null);
            panel.CycleRepeatModeCommand.Execute(null);
            panel.CycleRepeatModeCommand.Execute(null);
            d.Screenshot("queue modes");
            Assert.Contains("this video", panel.RepeatModeText, StringComparison.Ordinal);

            var settings = d.Main.Player.OverrideControls;
            settings.IsPanelVisible = settings.OnlyOffsetWorks = true;
            await d.WaitUntilAsync(() => d.TryFind("Overrides.OnlyOffset") is { Bounds.Height: > 10 }, "the panel");
            await Task.Delay(400); // the panel slides open: for the picture only
            d.Screenshot("script settings HSSP");
            Assert.True(d.Find("Overrides.OnlyOffset").Bounds.Height > 10);
            var sliders = d.Find("Overrides.OnlyOffset").FindAncestorOfType<OverrideControlsView>()!.GetVisualDescendants().OfType<Slider>().ToList();
            Assert.Equal(500, Assert.Single(sliders, x => x.IsEffectivelyEnabled).Maximum); // the offset
            settings.IsPanelVisible = settings.OnlyOffsetWorks = false;
        }
        finally
        {
            queue.Clear();
            queue.ShuffleMode = ShuffleMode.Off;
            queue.RepeatMode = RepeatMode.Off;
            panel.IsVisible = wasVisible;
            UiDriver.Pump();
        }
    });

    /// <summary>Script settings can be closed, or the player fullscreen: the keys changed the offset without a sign of it.</summary>
    [Fact]
    public Task OffsetKeys_ShowTheNewOffset() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        var player = d.Main.Player;
        var before = player.OverrideControls.OffsetMs;
        try
        {
            player.OverrideControls.OffsetMs = 480;
            player.HandleNudgeOffsetPlus();
            UiDriver.Pump();
            Assert.Equal("Offset +490 ms", player.KeyMessage);
            Assert.True(d.Find("KeyMessage").IsEffectivelyVisible);
            // The video is a window of the system on Windows and Linux: only another window is above it, and clicks go through.
            Assert.False(d.Find("KeyMessage").FindLogicalAncestorOfType<Avalonia.Controls.Primitives.Popup>()!.IsHitTestVisible);
            d.Screenshot("offset key");
            player.HandleNudgeOffsetPlus();
            Assert.Equal("Offset +500 ms (the limit)", player.KeyMessage);
            await d.WaitUntilAsync(() => player.KeyMessage.Length == 0, "the message goes away");
        }
        finally { player.OverrideControls.OffsetMs = before; }
    });

    /// <summary>Tab as a shortcut made every page unusable without a mouse.</summary>
    [Fact]
    public Task Tab_CannotBecomeAShortcut() => ui.RunAsync(d => WithKeyCaptureAsync(d, (settings, entry, key) =>
    {
        d.Press(Key.Tab, PhysicalKey.Tab);

        Assert.False(settings.IsCapturingKey);
        Assert.Equal(key, entry.Key);
        return Task.CompletedTask;
    }));

    /// <summary>The page that waits for a key kept every key, also the one that stops the device.</summary>
    [Fact]
    public Task EmergencyStop_WorksWhileAPageWaitsForAShortcut() => ui.RunAsync(async d =>
    {
        await PlayAsync(d, ui);
        await WithKeyCaptureAsync(d, async (settings, entry, key) =>
        {
            d.Press(Key.Escape, PhysicalKey.Escape);

            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "the emergency stop");
            Assert.False(settings.IsCapturingKey);
            Assert.Equal(key, entry.Key);
        });
        await d.Service<IPlaybackCoordinator>().StopAsync();
    });

    private static async Task WithKeyCaptureAsync(UiDriver d, Func<SettingsViewModel, KeybindingEntry, string, Task> scenario, string? ofKey = null)
    {
        await d.ClickAsync("Nav.Settings");
        var settings = (SettingsViewModel)d.Main.OverlayPage!;
        var tab = settings.SelectedTabIndex;
        try
        {
            var page = d.Window.GetVisualDescendants().OfType<SettingsView>().Last();
            settings.SelectedTabIndex = page.GetVisualDescendants().OfType<TabItem>().ToList().FindIndex(t => t.Header as string == "Keys");
            UiDriver.Pump();
            var entry = settings.Keybindings.First(k => ofKey == null || k.Key == ofKey);
            var key = entry.Key;
            // As after a click on its button
            Assert.True(page.GetVisualDescendants().OfType<Button>().First(x => x.IsEffectivelyVisible && x.Focusable).Focus());
            settings.StartKeyCaptureCommand.Execute(entry);
            UiDriver.Pump();
            Assert.True(settings.IsCapturingKey);
            await scenario(settings, entry, key);
        }
        finally
        {
            settings.SelectedTabIndex = tab;
            await d.ClickAsync("Nav.NowPlaying");
        }
    }

    /// <summary>In fullscreen the button did nothing: there are no other pages.</summary>
    [Fact]
    public Task OpenLibrary_FromTheEmptyQueue_LeavesFullscreen() => ui.RunAsync(async d =>
    {
        ((MainWindow)d.Window).SetFullscreen(d.Main, true);
        d.Main.Player.QueuePanel.OpenLibraryCommand.Execute(null);
        UiDriver.Pump();
        Assert.False(d.Main.IsFullscreen);
        Assert.Equal(1, d.Main.SelectedNavIndex);
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>On Windows and Linux the video is a window of the system and covered the list of keys.</summary>
    [Fact]
    public Task KeyHelp_HidesTheVideo() => ui.RunAsync(d =>
    {
        var (main, player) = (d.Main, d.Main.Player);
        main.ShowShortcutHelp = true;
        Assert.False(player.IsVideoVisible);
        main.SelectedNavIndex = 1;
        main.SelectedNavIndex = 0; // F does this too
        Assert.False(main.Player.IsVideoVisible);
        main.ShowShortcutHelp = false;
        Assert.True(player.IsVideoVisible);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Enter_PlaysTheVideoOfTheQueueThatHasTheFocus() => ui.RunAsync(async d =>
    {
        var queue = d.Service<IQueueService>();
        var panel = d.Main.Player.QueuePanel;
        var wasVisible = panel.IsVisible;
        panel.IsVisible = true;
        // Real files: the queue skips a missing one by itself.
        var folder = Directory.CreateTempSubdirectory("handyplayer-enter-");
        try
        {
            queue.Clear();
            queue.Enqueue(Enumerable.Range(1, 3).Select(i =>
            {
                var path = Path.Combine(folder.FullName, $"Part {i}.mp4");
                File.WriteAllText(path, "");
                return new QueueItem { Video = new MediaItem { Id = 9100 + i, Filename = Path.GetFileName(path), FullPath = path, Extension = ".mp4" } };
            }));
            UiDriver.Pump();
            var list = d.FindByName<ListBox>("QueueList");
            // The menu takes the video under the pointer, not the first of the selected ones.
            var third = (ListBoxItem)list.ContainerFromIndex(2)!;
            list.SelectAll();
            var place = third.TranslatePoint(new(third.Bounds.Width / 2, third.Bounds.Height / 2), d.Window)!.Value;
            d.Window.MouseDown(place, MouseButton.Right);
            d.Window.MouseUp(place, MouseButton.Right);
            UiDriver.Pump();
            Assert.Equal(9103, d.Service<QueuePanelViewModel>().MenuItem?.QueueItem.Video.Id);
            list.ContextMenu!.Close();
            list.UnselectAll();
            UiDriver.Pump();
            Assert.True(list.ContainerFromIndex(2)!.Focus());

            d.Press(Key.Enter, PhysicalKey.Enter);

            await d.WaitUntilAsync(() => queue.CurrentIndex == 2, "the third video plays");

            // Held down, the key repeats: the video must not start again and again.
            Assert.True(list.ContainerFromIndex(0)!.Focus());
            d.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            UiDriver.Pump();
            Assert.Equal(0, queue.CurrentIndex);
            Assert.True(list.ContainerFromIndex(1)!.Focus());
            d.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            UiDriver.Pump();
            Assert.Equal(0, queue.CurrentIndex);
            d.Window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            d.Press(Key.Enter, PhysicalKey.Enter);
            Assert.Equal(1, queue.CurrentIndex);
        }
        finally
        {
            await d.Service<IPlaybackCoordinator>().StopAsync();
            queue.Clear();
            panel.IsVisible = wasVisible;
            UiDriver.Pump();
            folder.Delete(true);
        }
    });

    /// <summary>The closed panel was only out of view: its slider kept the focus, and arrow keys changed the device range.</summary>
    [Fact]
    public Task ASliderOfTheClosedScriptSettings_DoesNotTakeTheArrowKeys() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        var overrides = d.Main.Player.OverrideControls;
        var range = overrides.RangeMax;
        overrides.IsPanelVisible = true;
        try
        {
            UiDriver.Pump();
            var slider = d.Window.GetVisualDescendants().OfType<Slider>().First(s => Avalonia.Automation.AutomationProperties.GetName(s) == "Highest position");
            Assert.True(slider.Focus(NavigationMethod.Pointer));

            overrides.IsPanelVisible = false;
            UiDriver.Pump();
            d.Press(Key.Left, PhysicalKey.ArrowLeft);

            Assert.Equal(range, overrides.RangeMax);
        }
        finally
        {
            overrides.IsPanelVisible = false;
            overrides.RangeMax = range;
        }
    });

    /// <summary>The click on the video waits for a second one: it still paused or played after the page was left.</summary>
    [Fact]
    public Task AClickOnTheVideo_DoesNothingAfterThePageWasLeft() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        await PlayAsync(d, ui);
        try
        {
            var video = d.FindByName<Panel>("VideoContainer");
            var place = video.TranslatePoint(new(video.Bounds.Width / 2, video.Bounds.Height / 2), d.Window)!.Value;
            d.Window.MouseDown(place, MouseButton.Left);
            d.Window.MouseUp(place, MouseButton.Left);
            d.Main.SelectedNavIndex = 1;
            await Task.Delay(700); // longer than the wait for a second click
            UiDriver.Pump();

            Assert.Empty(ui.Device.Calls);
            Assert.True(d.Main.Player.IsPlaying);
        }
        finally
        {
            await d.ClickAsync("Nav.NowPlaying");
            await d.Service<IPlaybackCoordinator>().StopAsync();
        }
    });

    /// <summary>Up and Down in the history of the statistics changed the volume instead of the selected row.</summary>
    [Fact]
    public Task ArrowKeys_InTheHistoryGrid_MoveTheSelection() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Statistics");
        var stats = (StatsViewModel)d.Main.OverlayPage!;
        await d.WaitUntilAsync(() => stats.HasHistory || stats.HasNoHistory, "the statistics");
        stats.RecentHistory.Clear();
        foreach (var name in (string[])["a", "b", "c"]) stats.RecentHistory.Add(new PlaybackHistoryEntry { Filename = name });
        (stats.HasHistory, stats.HasNoHistory) = (true, false);
        UiDriver.Pump();
        var grid = d.Window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsEffectivelyVisible);
        grid.SelectedIndex = 0;
        Assert.True(grid.Focus());
        var volume = d.Main.Player.Volume;

        d.Press(Key.Down, PhysicalKey.ArrowDown);

        Assert.Equal(volume, d.Main.Player.Volume);
        Assert.Equal(1, grid.SelectedIndex);
        await d.ClickAsync("Nav.NowPlaying");
    });
}
