using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

/// <summary>Thousands of videos in the library, for the tests of one class.</summary>
public sealed class LargeLibrary(UiFixture ui) : IAsyncLifetime
{
    public const int Count = 5000;
    private int _rootId;

    public async ValueTask InitializeAsync() => await ui.RunAsync(async d =>
    {
        var folder = Path.Combine(ui.DataDir, "large");
        _rootId = await d.Service<ILibraryRootRepository>().AddAsync(folder, "Large");
        await Task.Run(() => d.Service<IMediaFileRepository>().UpsertBatchAsync(Enumerable.Range(0, Count).Select(i => new MediaItem
        {
            LibraryRootId = _rootId,
            FullPath = Path.Combine(folder, $"folder {i % 40}", $"video {i:D5}.mp4"),
            Filename = $"video {i:D5}.mp4", Extension = ".mp4", DurationMs = 60_000 + i,
        }).ToList()));
    });

    public async ValueTask DisposeAsync() => await ui.RunAsync(async d =>
    {
        await d.Service<IMediaFileRepository>().DeleteByRootAsync(_rootId, []);
        await d.Service<ILibraryRootRepository>().RemoveAsync(_rootId);
        await d.Service<LibraryViewModel>().RefreshAsync();
    });
}

/// <summary>The library page with thousands of videos. Times go to ui-artifacts/large-library.txt.</summary>
[Collection(UiCollection.Name)]
public sealed class LargeLibraryTests(UiFixture ui) : IClassFixture<LargeLibrary>
{
    private const int Count = LargeLibrary.Count;

    /// <summary>Opens the grid of the library page, and leaves the page as it was.</summary>
    private Task InGridAsync(Func<UiDriver, LibraryViewModel, ListBox, Task> scenario, string name) => ui.RunAsync(async d =>
    {
        try
        {
            await d.ClickAsync("Nav.Library");
            var library = (LibraryViewModel)d.Main.OverlayPage!;
            await library.RefreshAsync();
            Assert.True(library.Items.Count >= Count);
            library.IsGridView = true;
            await scenario(d, library, d.FindByName<ListBox>("LibraryGrid"));
        }
        finally
        {
            var library = d.Service<LibraryViewModel>();
            library.IsGridView = false;
            library.SearchText = "";
            await d.ClickAsync("Nav.NowPlaying");
        }
    }, name);

    private static int CardsIn(ListBox grid) => grid.GetVisualDescendants().OfType<ListBoxItem>().Count();

    [Fact]
    public Task Grid_OnlyBuildsTheCardsInView() => InGridAsync(async (d, library, grid) =>
    {
        d.Screenshot("grid");
        Assert.InRange(CardsIn(grid), 10, 200);

        // Scrolling uses the same cards again, for the right videos.
        grid.ScrollIntoView(Count / 2);
        UiDriver.Pump();
        var middle = Assert.IsType<ListBoxItem>(grid.ContainerFromIndex(Count / 2));
        Assert.Same(library.Items[Count / 2], middle.DataContext);
        Assert.InRange(CardsIn(grid), 10, 200);

        var log = new List<string>();
        void Measure(string what, Action action)
        {
            var watch = Stopwatch.StartNew();
            action();
            UiDriver.Pump();
            log.Add($"{what}: {watch.ElapsedMilliseconds} ms");
        }
        Measure("type 1 letter", () => library.SearchText = "v");
        Measure("type 2 letters", () => library.SearchText = "vi");
        Measure("clear search", () => library.SearchText = "");
        Measure("sort", () => library.SortByCommand.Execute("Duration"));
        Measure("close grid", () => library.IsGridView = false);
        Measure("open grid", () => library.IsGridView = true);
        await File.WriteAllLinesAsync(Path.Combine(ui.ArtifactsDir, "large-library.txt"), log);
    }, nameof(Grid_OnlyBuildsTheCardsInView));

    [Fact]
    public Task Keyboard_GoesOnAtTheSameVideo_AfterARefresh() => InGridAsync(async (_, library, grid) =>
    {
        grid.ScrollIntoView(Count / 2);
        UiDriver.Pump();
        grid.SelectedIndex = Count / 2;
        Assert.IsType<ListBoxItem>(grid.ContainerFromIndex(Count / 2)).Focus();
        var selected = library.SelectedItem!.MediaItem.Id;

        await library.RefreshAsync();
        UiDriver.Pump();

        var focused = Assert.IsType<ListBoxItem>(TopLevel.GetTopLevel(grid)!.FocusManager!.GetFocusedElement());
        Assert.Equal(selected, ((LibraryItemViewModel)focused.DataContext!).MediaItem.Id);
    }, nameof(Keyboard_GoesOnAtTheSameVideo_AfterARefresh));

    /// <summary>A card has its own background, so the text color for the accent does not fit on it.</summary>
    [Fact]
    public Task SelectedCard_KeepsReadableText() => InGridAsync((d, library, grid) =>
    {
        library.SelectedItem = library.Items[0];
        UiDriver.Pump();
        var item = Assert.IsType<ListBoxItem>(grid.ContainerFromIndex(0));
        Assert.True(item.IsSelected);
        d.Screenshot("selected card");
        var card = item.GetVisualDescendants().OfType<Border>().First(x => x.Classes.Contains("library-card"));
        var name = card.GetVisualDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible && t.Text == library.Items[0].DisplayName);
        var (back, text) = (((ISolidColorBrush)card.Background!).Color, ((ISolidColorBrush)name.Foreground!).Color);
        Assert.True(HandyPlaylistPlayer.App.Themes.AccentColors.Contrast(back, text) >= 4.5, $"{text} on {back}");
        return Task.CompletedTask;
    }, nameof(SelectedCard_KeepsReadableText));

    [Fact]
    public Task HiddenGrid_BuildsNoCards_AndOpensAtTheSelectedVideo() => InGridAsync((_, library, grid) =>
    {
        library.IsGridView = false;
        UiDriver.Pump();
        var hidden = library.ShownCards;
        for (var i = 0; i < 5; i++)
        {
            library.SelectedItem = library.Items[Count - 1 - i * 300];
            UiDriver.Pump();
        }
        Assert.InRange(library.ShownCards, 0, hidden);
        library.IsGridView = true;
        UiDriver.Pump();
        Assert.NotNull(grid.ContainerFromItem(library.SelectedItem!));
        return Task.CompletedTask;
    }, nameof(HiddenGrid_BuildsNoCards_AndOpensAtTheSelectedVideo));

    [Fact]
    public Task SelectionBar_OnlyCountsVideosThatAreShown() => InGridAsync(async (_, library, _) =>
    {
        library.Items[0].IsSelected = library.Items[1].IsSelected = true;
        library.OnItemSelectionChanged();
        Assert.Equal(2, library.SelectedCount);
        library.SearchText = library.Items[0].DisplayName;
        Assert.Equal(1, library.SelectedCount);
        library.SearchText = "";
        Assert.Equal(2, library.SelectedCount);
        await library.RefreshAsync(); // a scan in the background does this too
        Assert.Equal(2, library.SelectedCount);
        library.Items[0].IsSelected = library.Items[1].IsSelected = false;
        library.OnItemSelectionChanged();
        Assert.False(library.HasSelection);
    }, nameof(SelectionBar_OnlyCountsVideosThatAreShown));

    /// <summary>Without a mouse no video could be played or checked.</summary>
    [Fact]
    public Task Keys_CheckAndPlayTheVideoThatHasTheFocus() => InGridAsync(async (d, library, grid) =>
    {
        library.SelectedItem = library.Items[0];
        UiDriver.Pump();
        library.StatusText = "A long message about a file that could not be found: " + new string('x', 300);
        library.ScanStatus = "Scan complete, but not all folders could be read: " + new string('y', 200);
        UiDriver.Pump();
        d.Screenshot("long messages");
        Assert.InRange(d.Find("Library.Status").Bounds.Width, 100, d.Window.Width);
        library.StatusText = library.ScanStatus = "";
        UiDriver.Pump();

        var card = grid.ContainerFromIndex(1)!;
        Assert.True(card.Focus());
        UiDriver.Pump();
        Assert.Same(card, d.Window.FocusManager!.GetFocusedElement());
        d.Press(Key.Space, PhysicalKey.Space);
        Assert.True(library.Items[1].IsSelected, $"focus: {d.Window.FocusManager!.GetFocusedElement()}, checked: {library.SelectedCount}");
        Assert.False(card.GetVisualDescendants().OfType<CheckBox>().Single().Focusable); // Tab would go to a box that nobody sees
        Assert.Equal(1, library.SelectedCount);
        d.Press(Key.Space, PhysicalKey.Space);
        Assert.False(library.HasSelection);

        var queue = d.Service<IQueueService>();
        try
        {
            var second = library.Items[1].MediaItem.Id;
            d.Press(Key.Enter, PhysicalKey.Enter);
            await d.WaitUntilAsync(() => queue.CurrentItem?.Video.Id == second, "it plays");
        }
        finally
        {
            await d.Service<IPlaybackCoordinator>().StopAsync();
            queue.Clear();
        }
    }, nameof(Keys_CheckAndPlayTheVideoThatHasTheFocus));

    /// <summary>"Delete" and the other buttons for the selection work in the grid too, so it must show what is checked.</summary>
    [Fact]
    public Task CheckedVideo_ShowsItInTheGrid() => InGridAsync((d, library, grid) =>
    {
        library.SelectedItem = library.Items[0]; // the grid opens where another test left it
        UiDriver.Pump();
        library.Items[1].IsSelected = true;
        library.OnItemSelectionChanged();
        UiDriver.Pump();
        d.Screenshot("checked card");
        CheckBox Box(int i) => Assert.Single(grid.ContainerFromIndex(i)!.GetVisualDescendants().OfType<CheckBox>());
        Assert.Equal((0, 1), (Box(0).Opacity, Box(1).Opacity));
        Box(1).IsChecked = false;
        UiDriver.Pump();
        Assert.False(library.Items[1].IsSelected);
        Assert.False(library.HasSelection);
        return Task.CompletedTask;
    }, nameof(CheckedVideo_ShowsItInTheGrid));

    [Fact]
    public Task LeavingThePage_FreesThePictures_AndComingBackShowsThem() => InGridAsync(async (d, library, _) =>
    {
        UiDriver.Pump();
        Assert.InRange(library.ShownCards, 10, 200);
        await d.ClickAsync("Nav.Settings");
        await d.WaitUntilAsync(() => library.ShownCards == 0, "pictures freed after the page has faded out");
        await d.ClickAsync("Nav.Library");
        await d.WaitUntilAsync(() => library.ShownCards is >= 10 and <= 200, "cards shown again");

        // Leaving and coming back while the page still fades: the old page must not take the pictures of the new one.
        d.Main.SelectedNavIndex = 4;
        UiDriver.Pump();
        d.Main.SelectedNavIndex = 1;
        var fade = Stopwatch.StartNew();
        await d.WaitUntilAsync(() => fade.ElapsedMilliseconds > 700, "the end of the fade");
        Assert.InRange(library.ShownCards, 10, 200);
    }, nameof(LeavingThePage_FreesThePictures_AndComingBackShowsThem));
}
