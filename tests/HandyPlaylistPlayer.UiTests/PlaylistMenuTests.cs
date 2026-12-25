using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

/// <summary>The menu of a playlist video and Export, clicked as a user does.</summary>
[Collection(UiCollection.Name)]
public sealed class PlaylistMenuTests(UiFixture ui)
{
    [Fact]
    public Task TheMenuOfARowThatWasNotChosen_ActsOnThatRow_AndExportWritesTheList() => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder("menu-a", """{"actions":[{"at":0,"pos":0}]}""");
        foreach (var other in new[] { "menu-b", "menu-c" }) File.WriteAllBytes(Path.Combine(folder, other + ".mp4"), new byte[1024]);
        var library = d.Service<LibraryViewModel>();
        library.PickFolderAsync = _ => Task.FromResult<string?>(folder);
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Library.AddFolder");
        await d.WaitUntilAsync(() => library.Items.Count(i => i.MediaItem.Filename.StartsWith("menu-")) == 3, "three videos");

        var repo = d.Service<IPlaylistRepository>();
        var id = await repo.CreateAsync("Menu test");
        await repo.AddItemsBatchAsync(id, library.Items.Select(i => i.MediaItem)
            .Where(m => m.Filename.StartsWith("menu-")).OrderBy(m => m.Filename).Select(m => m.Id).ToList());

        await d.ClickAsync("Nav.Playlists");
        var playlists = d.Service<PlaylistListViewModel>();
        await playlists.ReloadAsync();
        playlists.SelectedPlaylist = playlists.Playlists.Single(p => p.Id == id);
        await d.WaitUntilAsync(() => Rows(d).Count == 3, "three rows");
        string[] Shown() => playlists.FilteredPlaylistItems.Select(i => i.Filename).ToArray();

        // The first row is chosen; the menu is opened on the last one.
        await d.ClickAsync(Rows(d)[0]);
        await ChooseFromMenu(d, Rows(d)[2], "Move Up");
        await d.WaitUntilAsync(() => Shown().SequenceEqual(["menu-a", "menu-c", "menu-b"]), "the right-clicked video moved up");

        await d.ClickAsync(Rows(d)[0]);
        await ChooseFromMenu(d, Rows(d)[2], "Remove from Playlist");
        await d.WaitUntilAsync(() => Shown().SequenceEqual(["menu-a", "menu-c"]), "only the right-clicked video removed",
            () => string.Join(", ", Shown()));

        var target = Path.Combine(folder, "exported.m3u");
        var picker = playlists.SaveFileAction;
        string? suggested = null;
        playlists.SaveFileAction = name => { suggested = name; return Task.FromResult<string?>(target); };
        try
        {
            await d.ClickAsync(d.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Export M3U") && b.IsEffectivelyVisible));
            await d.WaitUntilAsync(() => playlists.StatusText == "Exported 2 items to M3U", "exported", () => playlists.StatusText);
        }
        finally { playlists.SaveFileAction = picker; }
        Assert.Equal("Menu test.m3u", suggested);
        Assert.Equal(
            ["#EXTM3U", "menu-a", Path.Combine(folder, "menu-a.mp4"), "menu-c", Path.Combine(folder, "menu-c.mp4")],
            File.ReadAllLines(target).Select(line => line.StartsWith("#EXTINF:") ? line[(line.IndexOf(',') + 1)..] : line));
    });

    private static List<ListBoxItem> Rows(UiDriver d)
    {
        UiDriver.Pump();
        return d.Window.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(row => row.IsEffectivelyVisible && row.DataContext is MediaItem { Filename: var name } && name.StartsWith("menu-")
                && row.FindAncestorOfType<ListBox>()?.Name == "PlaylistItemsList")
            .OrderBy(row => row.TranslatePoint(default, d.Window)!.Value.Y)
            .ToList();
    }

    private static async Task ChooseFromMenu(UiDriver d, ListBoxItem row, string header)
    {
        var center = row.TranslatePoint(new(row.Bounds.Width / 2, row.Bounds.Height / 2), d.Window)!.Value;
        d.Window.MouseDown(center, MouseButton.Right);
        d.Window.MouseUp(center, MouseButton.Right);
        var menu = row.FindAncestorOfType<ListBox>()!.ContextMenu!;
        await d.WaitUntilAsync(() => menu.IsOpen, "the menu");
        await d.ClickAsync(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header)));
        await d.WaitUntilAsync(() => !menu.IsOpen, "the menu closed");
    }
}
