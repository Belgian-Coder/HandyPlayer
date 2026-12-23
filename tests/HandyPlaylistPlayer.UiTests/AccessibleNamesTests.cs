using HandyPlaylistPlayer.App.Views;
using Avalonia.LogicalTree;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Models;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

/// <summary>What a screen reader says, and what a tab or a box looks like, on every page.</summary>
[Collection(UiCollection.Name)]
public sealed class AccessibleNamesTests(UiFixture ui)
{
    [Fact]
    public Task EveryControl_HasANameForScreenReaders() => ui.RunAsync(async d =>
    {
        var missing = new SortedSet<string>();
        var names = new Dictionary<Control, string>();
        var count = 0;
        await d.ClickAsync("Nav.NowPlaying");
        d.Main.Player.OverrideControls.IsPanelVisible = true;
        try { Look("Player"); }
        finally { d.Main.Player.OverrideControls.IsPanelVisible = false; }
        foreach (var page in (string[])["Library", "Playlists", "Patterns", "Settings", "Statistics"])
        {
            await d.ClickAsync($"Nav.{page}");
            if (d.Main.OverlayPage is not SettingsViewModel settings) Look(page);
            else for (settings.SelectedTabIndex = 0; ; settings.SelectedTabIndex++)
            {
                var tabs = d.Window.GetVisualDescendants().OfType<TabControl>().Single();
                Look($"{page}, {((TabItem)tabs.Items[settings.SelectedTabIndex]!).Header}");
                if (settings.SelectedTabIndex == tabs.ItemCount - 1) { settings.SelectedTabIndex = 0; break; }
            }
        }
        await d.ClickAsync("Nav.NowPlaying");
        // A name that is there can still be the name of something else.
        Assert.Equal("Position in the video", names.Single(n => n.Key.Name == "SeekSlider").Value);
        Assert.Contains(names, n => n is { Key: Slider, Value: "Volume" });
        Assert.Contains(names, n => n is { Key: Slider, Value: "Intensity" });
        Assert.DoesNotContain(names, n => n is { Key: Slider, Value: "Queue" or HandyPlaylistPlayer.App.ViewModels.PlayerViewModel.NothingOpenText });
        Assert.True(count > 60, $"only {count} controls found");
        Assert.True(missing.Count == 0, string.Join("\n", missing));

        void Look(string page)
        {
            UiDriver.Pump();
            var here = new List<string>();
            foreach (var control in d.Window.GetVisualDescendants().OfType<Control>().Where(c => c.TemplatedParent == null && c.IsEffectivelyVisible
                         && c is Button or Slider or ComboBox or TextBox or NumericUpDown))
            {
                count++;
                var name = AutomationProperties.GetName(control) is { Length: > 0 } own ? own
                    : AutomationProperties.GetLabeledBy(control) is TextBlock label ? label.Text
                    : control is Button ? ControlAutomationPeer.CreatePeerForElement(control).GetName() : null;
                if (string.IsNullOrWhiteSpace(name)) missing.Add($"{page}: {control.GetType().Name} {control.Name} {ToolTip.GetTip(control)} at {control.Bounds}");
                names[control] = name ?? "";
                if (control is not Button) here.Add(name ?? "");
            }
            foreach (var twice in here.GroupBy(n => n).Where(g => g.Count() > 1)) missing.Add($"{page}: {twice.Count()} fields have the name '{twice.Key}'");
        }
    });

    [Fact]
    public Task TheTabsOfSettings_StandOnOneLine_AndTheOpenOneHasTheAccentColor() => ui.RunAsync(async d =>
    {
        var width = d.Window.Width;
        try
        {
            d.Window.Width = 1000;
            await d.ClickAsync("Nav.Settings");
            UiDriver.Pump();
            var tabs = d.Window.GetVisualDescendants().OfType<TabItem>().Where(t => t.IsEffectivelyVisible).ToList();
            Assert.True(tabs.Count >= 6);
            Assert.Single(tabs.Select(t => t.TranslatePoint(default, d.Window)!.Value.Y).Distinct());
            var pipe = tabs.Single(t => t.IsSelected).GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_SelectedPipe");
            Assert.Equal(((ISolidColorBrush)Application.Current!.Resources["AccentBrush"]!).Color, ((ISolidColorBrush)pipe.Background!).Color);
        }
        finally
        {
            d.Window.Width = width;
            await d.ClickAsync("Nav.NowPlaying");
        }
    });

    /// <summary>"100%" under a video did not say what it was about, and "70%" not that the script can be the wrong one.</summary>
    [Theory]
    [InlineData(false, false, 0, "No script")]
    [InlineData(true, true, 0.7, "Script")]
    [InlineData(true, false, 1, "Script")]
    [InlineData(true, false, 0.9, "Script")]
    [InlineData(true, false, 0.7, "Check script")]
    public void ACard_SaysWhetherItHasAScript(bool isPaired, bool isManual, double confidence, string expected)
    {
        var item = new LibraryItemViewModel(new MediaItem { Filename = "a", FullPath = "/a.mp4", Extension = ".mp4" }) { IsPaired = isPaired, IsManualPairing = isManual, PairingConfidence = confidence };
        Assert.Equal(expected, item.PairingStatus);
        Assert.NotEmpty(item.PairingHint);
    }

    [Fact]
    public Task ErrorsAndStatusTexts_AreReadOut() => ui.RunAsync(d =>
    {
        (Control View, string Id, AutomationLiveSetting Setting)[] texts =
        [
            .. In(new PlayerView(), AutomationLiveSetting.Assertive, "Player.Error"),
            .. In(new SettingsView(), AutomationLiveSetting.Polite, "Settings.Status", "Settings.KeyHint", "Settings.KeyCapture"),
            .. In(new PlaylistListView(), AutomationLiveSetting.Polite, "Playlists.Status"),
            .. In(new PatternModeView(), AutomationLiveSetting.Polite, "Pattern.Problem", "Pattern.Status"),
            .. In(new QueuePanelView(), AutomationLiveSetting.Polite, "Queue.SaveStatus"),
            .. In(new OverrideControlsView(), AutomationLiveSetting.Polite, "Overrides.PresetStatus", "Overrides.VideoOffsetStatus"),
        ];
        Assert.All(texts, text =>
        {
            var control = Assert.Single(text.View.GetLogicalDescendants().OfType<TextBlock>(),
                t => AutomationProperties.GetAutomationId(t) == text.Id);
            Assert.Equal(text.Setting, AutomationProperties.GetLiveSetting(control));
        });
        return Task.CompletedTask;

        static IEnumerable<(Control, string, AutomationLiveSetting)> In(Control view, AutomationLiveSetting setting, params string[] ids) =>
            ids.Select(id => (view, id, setting));
    });
}
