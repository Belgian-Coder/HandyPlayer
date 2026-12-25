using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.Controls;
using HandyPlaylistPlayer.App.ViewModels;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

[Collection(UiCollection.Name)]
public sealed class ScriptStripTests(UiFixture ui)
{
    [Fact]
    public Task TheColourStripOfAScript_SaysWhatItShows() => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder("strip", """{"actions":[{"at":0,"pos":0},{"at":1000,"pos":100},{"at":9000,"pos":0}]}""");
        var library = d.Service<LibraryViewModel>();
        library.PickFolderAsync = _ => Task.FromResult<string?>(folder);
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Library.AddFolder");
        await d.WaitUntilAsync(() => library.Items.Any(i => i.MediaItem.Filename == "strip" && i.IsPaired), "strip.mp4 paired");
        library.SelectedItem = library.Items.First(i => i.MediaItem.Filename == "strip");
        FunscriptHeatmap? Strip()
        {
            UiDriver.Pump();
            return d.Window.GetVisualDescendants().OfType<FunscriptHeatmap>().FirstOrDefault(c => c.IsEffectivelyVisible && c.Bounds.Height > 20);
        }
        await d.WaitUntilAsync(() => Strip() != null, "the strip");
        var strip = Strip()!;

        d.Window.MouseMove(strip.TranslatePoint(new(strip.Bounds.Width / 2, strip.Bounds.Height / 2), d.Window)!.Value);

        await d.WaitUntilAsync(() => ToolTip.GetIsOpen(strip), "the explanation");
        Assert.Contains("red is fast", Assert.IsType<string>(ToolTip.GetTip(strip)));
        d.Screenshot("tooltip");
        d.Window.MouseMove(new(1, 1));
    });
}
