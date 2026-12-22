using System.Diagnostics;
using Avalonia;
using Avalonia.Headless;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

[Collection(UiCollection.Name)]
public sealed class SidebarTests(UiFixture ui)
{
    /// <summary>The help text of a page button must not open over the next button and take its click.</summary>
    [Fact]
    public Task NextPageButton_StaysClickable_WhileTheMouseRests() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.NowPlaying");
        // Leave and come back: after a click the tooltip stays closed while the mouse does not move away.
        var item = d.Find("Nav.NowPlaying");
        d.Window.MouseMove(new(700, 20));
        UiDriver.Pump();
        d.Window.MouseMove(item.TranslatePoint(new(item.Bounds.Width / 2, item.Bounds.Height / 2), d.Window)!.Value);
        var rest = Stopwatch.StartNew();
        await d.WaitUntilAsync(() => rest.ElapsedMilliseconds > 1000, "the time a tooltip needs to open");
        d.Screenshot("mouse rests");
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Nav.NowPlaying");
    });
}
