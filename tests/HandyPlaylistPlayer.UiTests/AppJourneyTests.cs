using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.App.Views;
using Avalonia.Headless;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Models;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

/// <summary>
/// End-to-end user journeys through the real UI. Scenarios share one app instance (and database), so each one seeds
/// its own uniquely named media and asserts only on that.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class AppJourneyTests(UiFixture ui)
{
    private const string StrokeScript = """{"actions":[{"at":0,"pos":0},{"at":1000,"pos":100},{"at":2000,"pos":0},{"at":3000,"pos":100}]}""";

    [Fact]
    public Task Startup_ShowsMainWindow_WithIsolatedDatabase() => ui.RunAsync(d =>
    {
        Assert.True(d.Window.IsVisible);
        Assert.Equal("HandyPlayer", d.Window.Title);
        Assert.True(File.Exists(Path.Combine(ui.DataDir, "handy.db")), "database should be created in the test data dir");
        d.Screenshot("startup");
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("Nav.Library", 1, typeof(LibraryViewModel))]
    [InlineData("Nav.Playlists", 2, typeof(PlaylistListViewModel))]
    [InlineData("Nav.Patterns", 3, typeof(PatternModeViewModel))]
    [InlineData("Nav.Settings", 4, typeof(SettingsViewModel))]
    [InlineData("Nav.Statistics", 5, typeof(StatsViewModel))]
    public Task Navigation_EveryPageOpensFromTheSidebar(string navItem, int index, Type page) => ui.RunAsync(async d =>
    {
        await d.ClickAsync(navItem);

        await d.WaitUntilAsync(() => d.Main.SelectedNavIndex == index && d.Main.IsOverlayVisible, $"{navItem} selected");
        Assert.IsType(page, d.Main.OverlayPage);
        d.Screenshot(navItem);

        await d.ClickAsync("Nav.NowPlaying");
        await d.WaitUntilAsync(() => !d.Main.IsOverlayVisible, "back on the player");
    }, $"Navigation_{navItem}");

    [Fact]
    public Task AddFolder_IndexesVideo_AndPairsItWithItsScript() => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder("addfolder", StrokeScript);
        var library = d.Service<LibraryViewModel>();
        library.PickFolderAsync = _ => Task.FromResult<string?>(folder);

        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Library.AddFolder");

        await d.WaitUntilAsync(
            () => library.Items.Any(i => i.MediaItem.Filename == "addfolder" && i.IsPaired),
            "addfolder.mp4 listed and paired");
        var list = d.FindByName<ListBox>("LibraryList");
        Assert.Contains(list.Items.OfType<LibraryItemViewModel>(), i => i.MediaItem.Filename == "addfolder");
        Assert.DoesNotContain(library.Items, i => i.MediaItem.Extension == ".funscript");
        d.Screenshot("library");

        await d.ClickAsync("Nav.NowPlaying");
    });

    [Fact]
    public Task PlayPairedVideo_PlayerClockDrivesDevice_EmergencyStopHaltsBoth() => ui.RunAsync(async d =>
    {
        ui.Device.Positions.Clear();
        ui.Device.Calls.Clear();
        var folder = UiDriver.SeedFolder("playback", StrokeScript);
        var library = d.Service<LibraryViewModel>();
        library.PickFolderAsync = _ => Task.FromResult<string?>(folder);
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Library.AddFolder");
        await d.WaitUntilAsync(() => library.Items.Any(i => i.MediaItem.Filename == "playback" && i.IsPaired),
            "playback.mp4 paired");
        var item = library.Items.First(i => i.MediaItem.Filename == "playback");

        // Same command the library list's "Play" context-menu item and double-click invoke.
        await library.PlayItemCommand.ExecuteAsync(item);

        var video = Path.Combine(folder, "playback.mp4");
        await d.WaitUntilAsync(() => ui.Player.LoadedPath == video && ui.Player.State == PlaybackState.Playing,
            "fake player loaded and playing the video");
        Assert.Equal(PlaybackState.Playing, d.Service<IPlaybackCoordinator>().State);

        // The streaming tick engine reads the player clock and sends the script to the device. Nobody knows where the
        // device is at the start, so it first goes in half a second to where the script is then (halfway the stroke
        // to 100). It goes on to 100 when the clock is there, and down again once the clock passes 1000 ms.
        await d.WaitUntilAsync(() => ui.Device.Positions.Any(p => p.Position is > 30 and < 80), "device joined the script");
        Assert.All(ui.Device.Positions, p => Assert.True(p.Position < 80 && p.DurationMs >= 500, $"{p}"));
        ui.Player.AdvanceTo(500);
        await d.WaitUntilAsync(() => ui.Device.Positions.LastOrDefault().Position == 100, "device sent the 1000 ms keyframe");
        ui.Player.AdvanceTo(1100);
        await d.WaitUntilAsync(() => ui.Device.Positions.LastOrDefault().Position < 50, "device goes down to the 2000 ms keyframe");

        await d.ClickAsync("Nav.NowPlaying");
        d.Screenshot("playing");
        await d.ClickAsync("Player.EmergencyStop");

        await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "device emergency stop");
        await d.WaitUntilAsync(() => ui.Player.State == PlaybackState.Stopped, "player stopped");
        Assert.Equal(PlaybackState.Stopped, d.Service<IPlaybackCoordinator>().State);
    });

    [Fact]
    public Task Shortcuts_IgnoreCtrl_ButEmergencyStopDoesNot() => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder("modifiers", StrokeScript);
        var library = d.Service<LibraryViewModel>();
        library.PickFolderAsync = _ => Task.FromResult<string?>(folder);
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Library.AddFolder");
        await d.WaitUntilAsync(() => library.Items.Any(i => i.MediaItem.Filename == "modifiers"), "modifiers.mp4 listed");
        await library.PlayItemCommand.ExecuteAsync(library.Items.First(i => i.MediaItem.Filename == "modifiers"));
        await d.WaitUntilAsync(() => ui.Player.State == PlaybackState.Playing, "playing");
        await d.ClickAsync("Nav.NowPlaying");
        Assert.True(d.Find("Player.PlayPause").Focus());
        ui.Player.Calls.Clear();
        ui.Device.Calls.Clear();

        d.Window.KeyPress(Key.M, RawInputModifiers.Control, PhysicalKey.M, null);
        d.Window.KeyPress(Key.Space, RawInputModifiers.Alt, PhysicalKey.Space, null);
        UiDriver.Pump();
        Assert.True(d.Main.Player.Volume > 0, "Ctrl+M must not mute");
        Assert.DoesNotContain("Pause", ui.Player.Calls);

        d.Window.KeyPress(Key.Escape, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Escape, null);
        await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "device emergency stop");
        await d.WaitUntilAsync(() => ui.Player.State == PlaybackState.Stopped, "player stopped");
    });

    [Fact]
    public Task KeyCapture_WaitsPastAModifierKey() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Settings");
        var settings = d.Service<SettingsViewModel>();
        await d.WaitUntilAsync(() => d.Window.GetVisualDescendants().OfType<SettingsView>().Any()
            && settings.Keybindings.Count > 0, "settings page");
        var view = d.Window.GetVisualDescendants().OfType<SettingsView>().First();
        var entry = settings.Keybindings.First(k => k.Action == "ToggleMute");

        settings.StartKeyCaptureCommand.Execute(entry);
        view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.LeftShift });
        Assert.True(settings.IsCapturingKey);

        settings.CancelKeyCaptureCommand.Execute(null);
        Assert.Equal("M", entry.Key);
        await d.ClickAsync("Nav.NowPlaying");
    });

    [Fact]
    public Task SpaceKey_TogglesPlayPause() => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder("spacekey", StrokeScript);
        var library = d.Service<LibraryViewModel>();
        library.PickFolderAsync = _ => Task.FromResult<string?>(folder);
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Library.AddFolder");
        await d.WaitUntilAsync(() => library.Items.Any(i => i.MediaItem.Filename == "spacekey"), "spacekey.mp4 listed");
        await library.PlayItemCommand.ExecuteAsync(library.Items.First(i => i.MediaItem.Filename == "spacekey"));
        await d.WaitUntilAsync(() => ui.Player.State == PlaybackState.Playing, "playing");
        await d.ClickAsync("Nav.NowPlaying");
        // Clicking the sidebar leaves focus on its ListBoxItem, where the app deliberately ignores Space (it selects
        // items there). Put focus on the transport bar, as a user would after clicking a player control. The window's
        // tunnelling key handler runs first and marks Space handled, so the button itself does not also fire.
        Assert.True(d.Find("Player.PlayPause").Focus());

        d.Press(Key.Space, PhysicalKey.Space);
        // The coordinator, not the player: that one is paused first, and a Space in between pauses again.
        await d.WaitUntilAsync(() => d.Service<IPlaybackCoordinator>().State == PlaybackState.Paused, "paused by Space");

        d.Press(Key.Space, PhysicalKey.Space);
        await d.WaitUntilAsync(() => ui.Player.State == PlaybackState.Playing, "resumed by Space");

        await d.Service<IPlaybackCoordinator>().StopAsync();
    });

    [Theory]
    [InlineData("list")]
    [InlineData("text")]
    public Task EscapeKey_StopsEverything_WhereverTheFocusIs(string focus) => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder($"escape{focus}", StrokeScript);
        var library = d.Service<LibraryViewModel>();
        library.PickFolderAsync = _ => Task.FromResult<string?>(folder);
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Library.AddFolder");
        await d.WaitUntilAsync(() => library.Items.Any(i => i.MediaItem.Filename == $"escape{focus}"), "video listed");
        await library.PlayItemCommand.ExecuteAsync(library.Items.First(i => i.MediaItem.Filename == $"escape{focus}"));
        await d.WaitUntilAsync(() => ui.Player.State == PlaybackState.Playing, "playing");
        await d.ClickAsync("Nav.Library");
        UiDriver.Pump();
        ui.Device.Calls.Clear();
        Control target = focus == "list"
            ? d.Window.GetVisualDescendants().OfType<ListBoxItem>().First(i => i.IsEffectivelyVisible)
            : d.Window.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible);
        Assert.True(target.Focus());

        d.Press(Key.Escape, PhysicalKey.Escape);

        await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), "device emergency stop");
        await d.WaitUntilAsync(() => ui.Player.State == PlaybackState.Stopped, "player stopped");
        await d.ClickAsync("Nav.NowPlaying");
    }, $"EscapeKey_{focus}");

    [Fact]
    public Task Connect_WithoutAKey_OpensTheKeyField() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        await d.ClickAsync("Player.Connect");

        await d.WaitUntilAsync(() => d.Main.OverlayPage is SettingsViewModel, "settings open");
        await d.WaitUntilAsync(() => d.TryFind("Settings.ConnectionKey") != null, "connection key field visible");
        await d.WaitUntilAsync(() => d.Find("Settings.ConnectionKey").IsFocused, "focus in the key field");
        await d.ClickAsync("Settings.Connect"); // still empty: says what is missing, does not connect
        Assert.Equal("Enter your connection key first.", ((SettingsViewModel)d.Main.OverlayPage!).ConnectionKeyHint);
        d.Screenshot("key-field");

        await d.ClickAsync("Nav.NowPlaying");
        ((SettingsViewModel)d.Service<SettingsViewModel>()).SelectedTabIndex = 0;
    });

    [Fact]
    public Task EmergencyStop_IsReachableFromEveryPage() => ui.RunAsync(async d =>
    {
        foreach (var page in new[] { "Nav.NowPlaying", "Nav.Library", "Nav.Playlists", "Nav.Patterns", "Nav.Settings", "Nav.Statistics" })
        {
            await d.ClickAsync(page);
            await d.WaitUntilAsync(() => d.TryFind("Sidebar.EmergencyStop") != null, $"stop button on {page}");
            Assert.True(d.Find("Sidebar.EmergencyStop").Bounds.Height >= 44);
            ui.Device.Calls.Clear();
            await d.ClickAsync("Sidebar.EmergencyStop");
            await d.WaitUntilAsync(() => ui.Device.Calls.Contains("EmergencyStop"), $"device emergency stop from {page}");
        }
        await d.ClickAsync("Nav.NowPlaying");
        Assert.True(d.Find("Player.EmergencyStop").Bounds.Height >= 44);
    });

    /// <summary>Opens Settings → Keys and returns the capture button for the PlayPause binding.</summary>
    private static async Task<(SettingsViewModel Settings, KeybindingEntry Entry, Button Capture)> OpenKeyCaptureAsync(UiDriver d)
    {
        await d.ClickAsync("Nav.Settings");
        await d.WaitUntilAsync(() => d.Main.OverlayPage is SettingsViewModel, "settings overlay open");
        var settings = (SettingsViewModel)d.Main.OverlayPage!;
        var tabs = d.FindByName<TabControl>("SettingsTabs");
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().First(t => Equals(t.Header, "Keys"));
        UiDriver.Pump();
        var entry = settings.Keybindings.First(e => e.Action == nameof(KeybindingMap.PlayPause));
        var capture = d.Window.GetVisualDescendants().OfType<Button>()
            .First(b => ReferenceEquals(b.DataContext, entry));
        return (settings, entry, capture);
    }

    [Fact]
    public Task KeyCapture_Escape_CancelsCapture_WithoutEmergencyStop() => ui.RunAsync(async d =>
    {
        ui.Device.Calls.Clear();
        var (settings, entry, capture) = await OpenKeyCaptureAsync(d);
        d.Screenshot("keys");
        var originalKey = entry.Key;

        // Real click starts capture and leaves focus inside SettingsView, as a user's would.
        await d.ClickAsync(capture);
        Assert.True(settings.IsCapturingKey);

        d.Press(Key.Escape, PhysicalKey.Escape);

        await d.WaitUntilAsync(() => !settings.IsCapturingKey, "Escape cancelled the capture");
        Assert.Equal(originalKey, entry.Key);
        Assert.DoesNotContain("EmergencyStop", ui.Device.Calls);
        await d.ClickAsync("Nav.NowPlaying");
    });
}
