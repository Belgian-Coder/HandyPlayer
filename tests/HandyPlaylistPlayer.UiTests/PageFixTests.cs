using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.App.Views;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

[Collection(UiCollection.Name)]
public sealed class PageFixTests(UiFixture ui)
{
    [Fact]
    public Task KeyCapture_EndsOnAnotherShortcut_AndOnAnotherTab() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Settings");
        var settings = d.Service<SettingsViewModel>();
        await d.WaitUntilAsync(() => settings.Keybindings.Count > 1, "the shortcuts are loaded");
        var (first, second) = (settings.Keybindings[0], settings.Keybindings[1]);
        var key = first.Key;

        settings.StartKeyCaptureCommand.Execute(first);
        settings.StartKeyCaptureCommand.Execute(second);
        Assert.Equal(key, first.Key);

        settings.StatusText = "about the other tab";
        settings.SelectedTabIndex = settings.SelectedTabIndex == 0 ? 1 : 0;
        Assert.False(settings.IsCapturingKey);
        Assert.Empty(settings.StatusText);

        settings.StatusText = "Imported successfully.";
        foreach (var tab in Enumerable.Range(0, d.FindByName<TabControl>("SettingsTabs").ItemCount))
        {
            settings.SelectedTabIndex = tab;
            settings.StatusText = "Imported successfully.";
            Assert.NotNull(d.TryFind("Settings.Status"));
        }
        settings.StatusText = "";
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>After a slider was moved, choosing the shown preset once more did nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ChoosingTheShownPresetAgain_AppliesItAgain(bool byKey) => ui.RunAsync(async d =>
    {
        var vm = d.Service<OverrideControlsViewModel>();
        var (panel, confirm) = (vm.IsPanelVisible, vm.ConfirmAction);
        var preset = new Preset { Id = -5, Name = "Short", RangeMax = 60 };
        vm.Presets.Add(preset);
        vm.IsPanelVisible = true;
        var view = new OverrideControlsView { DataContext = vm };
        var window = new Window { Content = view, Width = 500, Height = 700 };
        window.Show();
        try
        {
            vm.SelectedPreset = preset;
            vm.RangeMax = 80;
            UiDriver.Pump();
            var combo = view.GetVisualDescendants().OfType<ComboBox>().First(c => c.ItemsSource == vm.Presets);
            combo.IsDropDownOpen = true;
            await d.WaitUntilAsync(() => combo.ContainerFromItem(preset) is { IsEffectivelyVisible: true, Bounds.Height: > 0 }, "the list is open");
            var item = combo.ContainerFromItem(preset)!;
            var top = TopLevel.GetTopLevel(item)!;
            if (byKey)
            {
                item.Focus();
                top.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            }
            else
            {
                var middle = item.TranslatePoint(new(item.Bounds.Width / 2, item.Bounds.Height / 2), top)!.Value;
                top.MouseDown(middle, MouseButton.Left);
                top.MouseUp(middle, MouseButton.Left);
            }
            UiDriver.Pump();

            Assert.False(combo.IsDropDownOpen);
            Assert.Equal(60, vm.RangeMax);
        }
        finally
        {
            window.Close();
            vm.ResetToDefaultsCommand.Execute(null);
            vm.Presets.Remove(preset);
            (vm.IsPanelVisible, vm.ConfirmAction) = (panel, confirm);
        }
    });

    /// <summary>Grey bars for an empty library showed behind the videos on every scan.</summary>
    [Fact]
    public Task ScanOfAFullLibrary_ShowsNoPlaceholders() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Library");
        var vm = d.Service<LibraryViewModel>();
        var (empty, scanning) = (vm.IsEmpty, vm.IsScanning);
        int Shown() => d.Window.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("skeleton") && b.IsEffectivelyVisible);
        try
        {
            // Set again on each look: the page can still be coming in, and its load ends at any moment.
            bool Look(bool isEmpty)
            {
                (vm.IsEmpty, vm.IsScanning) = (isEmpty, true);
                UiDriver.Pump();
                return Shown() > 0;
            }
            await d.WaitUntilAsync(() => Look(isEmpty: true), "placeholders for an empty library");
            await d.WaitUntilAsync(() => !Look(isEmpty: false), "none behind the videos");
        }
        finally { (vm.IsEmpty, vm.IsScanning) = (empty, scanning); }
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>Escape only ended the choice, so Emergency Stop could not get its usual key back.</summary>
    [Fact]
    public Task Escape_CanBeChosenAgain_ForEmergencyStop() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Settings");
        var settings = d.Service<SettingsViewModel>();
        await d.WaitUntilAsync(() => settings.Keybindings.Count > 1, "the shortcuts are loaded");
        var tabs = d.FindByName<TabControl>("SettingsTabs");
        var tab = settings.SelectedTabIndex;
        settings.SelectedTabIndex = Enumerable.Range(0, tabs.ItemCount)
            .First(i => ((TabItem)tabs.Items[i]!).Header is string header && header.Contains("Key", StringComparison.OrdinalIgnoreCase));
        KeybindingEntry Stop() => settings.Keybindings.First(k => k.Action == "Escape");
        async Task ChooseAsync(Key key, PhysicalKey physical)
        {
            UiDriver.Pump();
            var button = d.Window.GetVisualDescendants().OfType<Button>().First(b => b.CommandParameter == Stop());
            button.BringIntoView();
            await d.ClickAsync(button);
            Assert.True(settings.IsCapturingKey);
            d.Press(key, physical);
            Assert.False(settings.IsCapturingKey);
        }

        await ChooseAsync(Key.F8, PhysicalKey.F8);
        Assert.Equal("F8", Stop().Key);
        await ChooseAsync(Key.Escape, PhysicalKey.Escape);
        Assert.Equal("Escape", Stop().Key);

        settings.SelectedTabIndex = tab;
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>Every visit of the page and every scan loads the list again. That closed the playlist that was open.</summary>
    [Fact]
    public Task OpenPlaylist_StaysOpen_WhenTheListIsLoadedAgain() => ui.RunAsync(async d =>
    {
        var repo = d.Service<IPlaylistRepository>();
        var id = await repo.CreateAsync("stays open");
        await d.ClickAsync("Nav.Playlists");
        var vm = d.Service<PlaylistListViewModel>();
        try
        {
            await d.WaitUntilAsync(() => vm.Playlists.Any(p => p.Id == id), "the playlist is listed");
            vm.SelectedPlaylist = vm.Playlists.First(p => p.Id == id);
            UiDriver.Pump();
            vm.PlaylistItemFilter = "abc";

            await vm.ReloadAsync();
            UiDriver.Pump();

            Assert.Equal(id, vm.SelectedPlaylist?.Id);
            Assert.Equal("abc", vm.PlaylistItemFilter);
        }
        finally
        {
            await repo.DeleteAsync(id);
            await vm.ReloadAsync();
        }
        Assert.Null(vm.SelectedPlaylist);
        await d.ClickAsync("Nav.NowPlaying");
    });

    [Fact]
    public Task Questions_FitTheirWindow_NameTheAction_AndCloseWithEscape() => ui.RunAsync(d =>
    {
        var text = "Remove library root 'D:\\a long path'?\n\n" + string.Join("\n", Enumerable.Repeat("A line of text that says what will happen.", 9));
        var confirm = new ConfirmDialog(text);
        confirm.Show(d.Window);
        UiDriver.Pump();
        Assert.Equal("Remove", confirm.FindControl<Button>("ConfirmButton")!.Content);
        AssertInside(confirm, confirm.FindControl<TextBlock>("MessageText")!);
        AssertInside(confirm, confirm.FindControl<Button>("ConfirmButton")!);
        confirm.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        UiDriver.Pump();
        Assert.False(confirm.IsVisible);

        var input = new InputDialog(text, "name");
        input.Show(d.Window);
        UiDriver.Pump();
        AssertInside(input, input.FindControl<TextBlock>("PromptText")!);
        AssertInside(input, input.FindControl<TextBox>("InputText")!);
        input.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        UiDriver.Pump();
        Assert.False(input.IsVisible);
        return Task.CompletedTask;
    });

    private static void AssertInside(Window window, Control control)
    {
        var place = new Rect(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
        Assert.True(new Rect(window.ClientSize).Contains(place) && place.Height > 0, $"{control.Name} at {place} is outside {window.ClientSize}");
        Assert.True(control.DesiredSize.Height <= place.Height + control.Margin.Top + control.Margin.Bottom + 1, $"{control.Name} is cut off");
    }

    /// <summary>A double click beside the videos started the selected one, and replaced the whole queue with it.</summary>
    [Fact]
    public Task DoubleClickBesideTheVideos_PlaysNothing() => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder("doubleclick", """{"actions":[{"at":0,"pos":0},{"at":1000,"pos":100}]}""");
        var library = d.Service<LibraryViewModel>();
        library.PickFolderAsync = _ => Task.FromResult<string?>(folder);
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Library.AddFolder");
        await d.WaitUntilAsync(() => library.Items.Any(i => i.MediaItem.Filename == "doubleclick"), "doubleclick.mp4 listed");
        var (search, grid) = (library.SearchText, library.IsGridView);
        try
        {
            library.SearchText = "doubleclick";
            library.IsGridView = false;
            await d.WaitUntilAsync(() => library.Items.Count == 1, "one video shown");
            var list = d.FindByName<ListBox>("LibraryList");
            await d.WaitUntilAsync(() => list.ContainerFromIndex(0) != null, "its row is shown");
            list.SelectedItem = library.Items[0];
            ui.Player.Calls.Clear();

            DoubleClick(d, list.TranslatePoint(new(list.Bounds.Width / 2, list.Bounds.Height - 10), d.Window)!.Value);
            Assert.IsType<LibraryViewModel>(d.Main.OverlayPage);
            Assert.Empty(ui.Player.Calls);

            var row = list.ContainerFromIndex(0)!;
            DoubleClick(d, row.TranslatePoint(new(row.Bounds.Width / 2, row.Bounds.Height / 2), d.Window)!.Value);
            await d.WaitUntilAsync(() => ui.Player.LoadedPath == Path.Combine(folder, "doubleclick.mp4"), "a double click on the video plays it");
        }
        finally { (library.SearchText, library.IsGridView) = (search, grid); } // the next tests look for their own videos
        await d.ClickAsync("Nav.NowPlaying");
        await d.ClickAsync("Player.EmergencyStop");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PlaylistRow_PlaysFromThere(bool withEnter) => ui.RunAsync(async d =>
    {
        var vm = d.Service<PlaylistListViewModel>();
        vm.StatusText = "";
        await d.ClickAsync("Nav.Playlists");
        // The page loads in its own time, and that empties the list: fill it only after that.
        await d.WaitUntilAsync(() => vm.StatusText.StartsWith("Playlists ("), "the playlists page is loaded");
        // The status can come from an earlier load while another still runs: the newest one wins, so wait for one of our own.
        await vm.ReloadAsync();
        var queue = d.Service<HandyPlaylistPlayer.Core.Runtime.IQueueService>();
        var list = d.FindByName<ListBox>("PlaylistItemsList");
        var videos = new[] { 901, 902, 903 }.Select(id => new HandyPlaylistPlayer.Core.Models.MediaItem { Id = id, Filename = $"{id}", FullPath = $"X:/{id}.mp4" }).ToList();
        // The middle of the second row, once it is laid out and under the pointer
        Point? Place() => list.ContainerFromIndex(1) is ListBoxItem { Bounds.Height: > 0 } item
            && item.TranslatePoint(new(item.Bounds.Width / 2, item.Bounds.Height / 2), d.Window) is { } middle
            && (d.Window.InputHitTest(middle) as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) == item ? middle : null;
        try
        {
            // On a busy computer a load that ends late or a new layout can swallow a click: then all of it again.
            var menuFor = 0;
            for (var attempt = 0; attempt < 6 && queue.CurrentItem?.Video.Id != 902; attempt++)
            {
                list.ContextMenu?.Close();
                queue.Clear();
                await d.ClickAsync("Nav.Playlists"); // a start of the attempt before can have left the page
                await vm.ReloadAsync();
                vm.SelectedPlaylistItems.Clear();
                foreach (var video in videos) vm.SelectedPlaylistItems.Add(video);
                vm.FilteredPlaylistItems.ReplaceAll(videos);
                list.SelectAll(); // first: a selection can move the rows
                for (var i = 0; i < 100 && Place() == null; i++)
                {
                    UiDriver.Pump();
                    await Task.Delay(20); // the row is laid out in its own time; else the next attempt returns to the page
                }
                if (Place() is not { } first) continue;
                d.Window.MouseDown(first, MouseButton.Right);
                d.Window.MouseUp(first, MouseButton.Right);
                UiDriver.Pump();
                menuFor = vm.MenuItem?.Id ?? 0;
                list.ContextMenu!.Close();
                UiDriver.Pump();
                if (menuFor != 902 || Place() is not { } second) continue;
                if (withEnter)
                {
                    ((ListBoxItem)list.ContainerFromIndex(1)!).Focus();
                    d.Press(Key.Enter, PhysicalKey.Enter);
                }
                else DoubleClick(d, second);
                for (var i = 0; i < 100 && queue.CurrentItem?.Video.Id != 902; i++)
                {
                    UiDriver.Pump();
                    await Task.Delay(20); // the start runs on its own: give it time before another attempt
                }
            }
            Assert.Equal(902, menuFor); // the first of the selected ones is 901

            await d.WaitUntilAsync(() => queue.Items.Count == 3, "the playlist is in the queue");
            Assert.Equal(902, queue.CurrentItem?.Video.Id);
        }
        finally
        {
            list.ContextMenu?.Close(); // a failed run must not leave the menu over the next tests
            queue.Clear();
            vm.SelectedPlaylistItems.Clear();
            vm.FilteredPlaylistItems.ReplaceAll([]);
        }
        await d.ClickAsync("Nav.NowPlaying");
    });

    /// <summary>In full screen the bar faded away under a pointer that rested on it, so a click there did nothing.</summary>
    [Fact]
    public Task FullScreenControls_StayUnderTheRestingPointer() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        var view = d.Window.GetVisualDescendants().OfType<HandyPlaylistPlayer.App.Views.PlayerView>().First();
        var bar = view.GetVisualDescendants().OfType<Control>().First(x => x.Name == "TransportControls");
        var tick = typeof(HandyPlaylistPlayer.App.Views.PlayerView).GetMethod("OnAutoHideTimerTick",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var player = d.Service<PlayerViewModel>();
        try
        {
            player.IsFullscreen = true;
            UiDriver.Pump();
            var button = d.Find("Player.PlayPause");
            d.Window.MouseMove(button.TranslatePoint(new(button.Bounds.Width / 2, button.Bounds.Height / 2), d.Window)!.Value);
            UiDriver.Pump();
            tick.Invoke(view, [null, EventArgs.Empty]);
            Assert.True(bar.IsHitTestVisible);

            d.Window.MouseMove(new Point(d.Window.Width / 2, 40));
            UiDriver.Pump();
            tick.Invoke(view, [null, EventArgs.Empty]);
            Assert.False(bar.IsHitTestVisible);
        }
        finally
        {
            player.IsFullscreen = false;
            UiDriver.Pump();
        }
    });

    private static void DoubleClick(UiDriver d, Point point)
    {
        for (var i = 0; i < 2; i++)
        {
            d.Window.MouseDown(point, MouseButton.Left);
            d.Window.MouseUp(point, MouseButton.Left);
        }
        UiDriver.Pump();
    }
}
