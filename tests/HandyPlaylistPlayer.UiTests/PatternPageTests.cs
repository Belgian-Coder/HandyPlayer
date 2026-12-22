using Xunit;

namespace HandyPlaylistPlayer.UiTests;

[Collection(UiCollection.Name)]
public sealed class PatternPageTests(UiFixture ui)
{
    /// <summary>Without a device a pattern moves nothing, so the page says what to do first.</summary>
    [Fact]
    public Task WithoutADevice_PlayIsOff_AndThePageSaysWhy() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Patterns");
        d.Screenshot("no device");
        Assert.False(d.Find("Pattern.Play").IsEffectivelyEnabled);
        Assert.True(d.Find("Pattern.ConnectFirst").IsEffectivelyVisible);
        await d.ClickAsync("Nav.NowPlaying");
    });
}
