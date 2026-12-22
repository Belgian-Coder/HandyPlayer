using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.Themes;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

/// <summary>Text on the accent color must be readable in a dark room: at least 4.5:1 for every accent (WCAG AA).</summary>
[Collection(UiCollection.Name)]
public sealed class ContrastTests(UiFixture ui)
{
    [Fact]
    public Task TextOnTheAccentColor_IsReadable() => ui.RunAsync(async d =>
    {
        await d.ClickAsync("Nav.Patterns");
        var nav = d.Find("Nav.Patterns");
        var connect = d.Find("Pattern.Connect");
        var low = new List<string>();
        try
        {
            foreach (var accent in AccentColors.Options.Select(o => (Name: o.Name, Primary: o.Primary)).Append((Name: "Dark custom", Primary: Color.Parse("#1A237E"))))
            {
                AccentColors.ApplyCustomColor(accent.Primary);
                d.Window.MouseMove(new(700, 20));
                Check(accent.Name, "selected page", nav);
                Check(accent.Name, "Connect", connect);
                d.Window.MouseMove(connect.TranslatePoint(new(connect.Bounds.Width / 2, connect.Bounds.Height / 2), d.Window)!.Value);
                Check(accent.Name, "Connect, mouse over", connect);
                d.Screenshot(accent.Name);
            }
        }
        finally
        {
            AppThemes.Apply(AppThemeOption.DarkNavy);
            d.Window.MouseMove(new(700, 20));
            await d.ClickAsync("Nav.NowPlaying");
        }
        Assert.True(low.Count == 0, string.Join("\n", low));

        void Check(string accent, string what, Control control)
        {
            UiDriver.Pump();
            var presenter = control.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
            var back = ((ISolidColorBrush)presenter.Background!).Color;
            // The text itself: a style can set it on the text and not on the control.
            var text = ((ISolidColorBrush)presenter.GetVisualDescendants().OfType<TextBlock>().First().Foreground!).Color;
            var ratio = Ratio(back, text);
            if (ratio < 4.5) low.Add($"{accent}, {what}: {ratio:F1} ({text} on {back})");
        }
    });

    private static double Ratio(Color a, Color b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(Color c)
    {
        static double Part(byte v) { var s = v / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Part(c.R) + 0.7152 * Part(c.G) + 0.0722 * Part(c.B);
    }
}
