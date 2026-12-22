using System.Diagnostics;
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
        var rest = Stopwatch.StartNew();
        await d.WaitUntilAsync(() => rest.ElapsedMilliseconds > 1000, "the time a tooltip needs to open");
        d.Screenshot("mouse rests");
        await d.ClickAsync("Nav.Library");
        await d.ClickAsync("Nav.NowPlaying");
    });
}
