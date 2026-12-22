using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.App.Views;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

/// <summary>At the smallest window size every button of the player can still be reached, also with the queue open.</summary>
[Collection(UiCollection.Name)]
public sealed class NarrowWindowTests(UiFixture ui)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PlayerButtons_FitInTheSmallestWindow(bool queueOpen) => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        var player = d.Window.GetVisualDescendants().OfType<PlayerView>().Single();
        var vm = (PlayerViewModel)player.DataContext!;
        var queue = vm.QueuePanel;
        var (width, height, wasOpen) = (d.Window.Width, d.Window.Height, queue.IsVisible);
        try
        {
            (d.Window.Width, d.Window.Height) = (d.Window.MinWidth, d.Window.MinHeight);
            queue.IsVisible = queueOpen;
            // Everything that can be in the bar
            vm.IsDeviceConnected = true;
            vm.CurrentScript = new() { Actions = [new(0, 0), new(1000, 100)] };
            (vm.LoopStartMs, vm.LoopEndMs) = (3_600_000, 3_700_000);
            UiDriver.Pump();
            d.Screenshot(queueOpen ? "queue open" : "queue closed");
            var bar = player.FindControl<StackPanel>("TransportControls")!;
            var area = new Rect(bar.TranslatePoint(default, d.Window)!.Value, bar.Bounds.Size).Inflate(1);
            var controls = bar.GetVisualDescendants().OfType<Control>().Where(c => c is Button or Slider && c.IsEffectivelyVisible && c.TemplatedParent == null).ToList();
            var cut = controls
                .Select(c => (Name: ToolTip.GetTip(c) ?? c.GetType().Name, Place: new Rect(c.TranslatePoint(default, d.Window)!.Value, c.Bounds.Size)))
                .Where(c => c.Place.Width < 8 || !area.Contains(c.Place)).Select(c => $"{c.Name}: {c.Place} outside {area}").ToList();
            Assert.True(controls.Count > 8, $"only {controls.Count} controls found");
            Assert.True(cut.Count == 0, string.Join("\n", cut));
        }
        finally
        {
            (d.Window.Width, d.Window.Height) = (width, height);
            queue.IsVisible = wasOpen;
            vm.IsDeviceConnected = false;
            vm.CurrentScript = null;
            vm.LoopStartMs = vm.LoopEndMs = null;
            UiDriver.Pump();
        }
    });

    /// <summary>In a wide window the bar is one line, and a screen reader can name every button in it.</summary>
    [Fact]
    public Task PlayerButtons_StandOnOneLine_AndHaveNames() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        var player = d.Window.GetVisualDescendants().OfType<PlayerView>().Single();
        var vm = (PlayerViewModel)player.DataContext!;
        var (width, wasOpen, settingsOpen) = (d.Window.Width, vm.QueuePanel.IsVisible, vm.OverrideControls.IsPanelVisible);
        try
        {
            d.Window.Width = 1600;
            vm.QueuePanel.IsVisible = false;
            vm.IsDeviceConnected = true;
            UiDriver.Pump();
            d.Screenshot("wide");
            var bar = player.FindControl<StackPanel>("TransportControls")!;
            var buttons = bar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.TemplatedParent == null).ToList();
            Assert.True(buttons.Count > 8, $"only {buttons.Count} buttons found");
            var middles = buttons.Select(b => b.TranslatePoint(new(0, b.Bounds.Height / 2), d.Window)!.Value.Y).ToList();
            Assert.True(middles.Max() - middles.Min() <= 2, $"buttons stand between {middles.Min()} and {middles.Max()}");
            Assert.All(buttons, b => Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(b)), $"{ToolTip.GetTip(b)} has no name"));
            vm.OverrideControls.IsPanelVisible = true;
            UiDriver.Pump();
            d.Screenshot("script settings");
        }
        finally
        {
            d.Window.Width = width;
            vm.QueuePanel.IsVisible = wasOpen;
            vm.OverrideControls.IsPanelVisible = settingsOpen;
            vm.IsDeviceConnected = false;
            UiDriver.Pump();
        }
    });
}
