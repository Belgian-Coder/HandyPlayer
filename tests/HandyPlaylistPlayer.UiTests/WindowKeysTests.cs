using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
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
            await Task.Delay(400); // the panel slides open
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
}
