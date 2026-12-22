using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

/// <summary>The library page with thousands of videos. Times go to ui-artifacts/large-library.txt.</summary>
[Collection(UiCollection.Name)]
public sealed class LargeLibraryTests(UiFixture ui)
{
    private const int Count = 5000;

    [Fact]
    public Task Library_WithThousandsOfVideos_OnlyBuildsTheCardsInView() => ui.RunAsync(async d =>
    {
        var repo = d.Service<IMediaFileRepository>();
        var roots = d.Service<ILibraryRootRepository>();
        var rootId = await roots.AddAsync(Path.Combine(ui.DataDir, "large"), "Large");
        await Task.Run(() => repo.UpsertBatchAsync(Enumerable.Range(0, Count).Select(i => new MediaItem
        {
            LibraryRootId = rootId,
            FullPath = Path.Combine(ui.DataDir, "large", $"folder {i % 40}", $"video {i:D5}.mp4"),
            Filename = $"video {i:D5}.mp4", Extension = ".mp4", DurationMs = 60_000 + i,
        }).ToList()));
        var log = new List<string>();
        void Measure(string what, Action action)
        {
            var watch = Stopwatch.StartNew();
            action();
            UiDriver.Pump();
            log.Add($"{what}: {watch.ElapsedMilliseconds} ms");
        }
        try
        {
            await d.ClickAsync("Nav.Library");
            var library = (LibraryViewModel)d.Main.OverlayPage!;
            await library.RefreshAsync();
            Assert.True(library.Items.Count >= Count);
            Measure("type 1 letter", () => library.SearchText = "v");
            Measure("type 2 letters", () => library.SearchText = "vi");
            Measure("clear search", () => library.SearchText = "");
            Measure("sort", () => library.SortByCommand.Execute("Duration"));
            Measure("open grid", () => library.IsGridView = true);
            var grid = d.FindByName<ListBox>("LibraryGrid");
            d.Screenshot("grid");
            var cards = grid.GetVisualDescendants().OfType<ListBoxItem>().Count();
            log.Add($"cards built: {cards}");
            Assert.InRange(cards, 10, 200);
        }
        finally
        {
            await File.WriteAllLinesAsync(Path.Combine(ui.ArtifactsDir, "large-library.txt"), log);
            d.Service<LibraryViewModel>().IsGridView = false;
            await repo.DeleteByRootAsync(rootId, []);
            await roots.RemoveAsync(rootId);
            await d.Service<LibraryViewModel>().RefreshAsync();
            await d.ClickAsync("Nav.NowPlaying");
        }
    });
}
