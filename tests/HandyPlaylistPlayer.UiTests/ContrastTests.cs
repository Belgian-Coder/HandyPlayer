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
        var thumbs = d.Window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>()
            .Where(t => t.FindAncestorOfType<Slider>() is { IsEffectivelyVisible: true } slider && slider.FindAncestorOfType<HandyPlaylistPlayer.App.Views.PatternModeView>() != null).ToList();
        var low = new List<string>();
        var stop = d.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("btn-danger") && b.IsEffectivelyVisible);
        MoveTo(stop);
        Check("", "Emergency Stop, mouse over", stop);
        try
        {
            foreach (var accent in AccentColors.Options.Append(new AccentColorOption("Dark custom", Color.Parse("#1A237E"), default)))
            {
                if (accent.Dark == default) AccentColors.ApplyCustomColor(accent.Primary);
                else AccentColors.Apply(accent);
                d.Window.MouseMove(new(700, 20));
                Check(accent.Name, "selected page", nav);
                MoveTo(nav);
                d.Window.MouseDown(nav.TranslatePoint(new(nav.Bounds.Width / 2, nav.Bounds.Height / 2), d.Window)!.Value, Avalonia.Input.MouseButton.Left);
                Check(accent.Name, "selected page, mouse down", nav);
                d.Window.MouseUp(nav.TranslatePoint(new(nav.Bounds.Width / 2, nav.Bounds.Height / 2), d.Window)!.Value, Avalonia.Input.MouseButton.Left);
                Check(accent.Name, "Connect", connect);
                var thumb = thumbs.First(t => t.IsEffectivelyVisible);
                if ((thumb.Background as ISolidColorBrush)?.Color != accent.Primary) low.Add($"{accent.Name}, slider: {thumb.Background}");
                MoveTo(connect);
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

        void MoveTo(Control control) =>
            d.Window.MouseMove(control.TranslatePoint(new(control.Bounds.Width / 2, control.Bounds.Height / 2), d.Window)!.Value);

        void Check(string accent, string what, Control control)
        {
            UiDriver.Pump();
            var presenter = control.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
            var fill = (ISolidColorBrush)presenter.Background!;
            var back = fill.Color;
            // A see-through color would lose the meaning of the button (it turned gray under the mouse).
            if (fill.Opacity * back.A < 255) low.Add($"{accent}, {what}: the background is see-through");
            // The text itself: a style can set it on the text and not on the control.
            var text = ((ISolidColorBrush)presenter.GetVisualDescendants().OfType<TextBlock>().First().Foreground!).Color;
            var ratio = Ratio(back, text);
            if (ratio < 4.5) low.Add($"{accent}, {what}: {ratio:F1} ({text} on {back})");
        }
    });

    /// <summary>What the settings page shows is not a choice of the user: the text stays readable on another accent.</summary>
    [Fact]
    public Task TextOnASelectedRow_FollowsTheAccent_UnlessChosen() => ui.RunAsync(d =>
    {
        try
        {
            foreach (var shown in (string[])["#FFFFFF", "#0D0D1A"])
            foreach (var accent in (string[])["#1A237E", "#4FC3F7"])
            {
                AccentColors.ApplyCustomColor(Color.Parse(accent));
                AppThemes.ApplyCustomColors(null, null, Color.Parse(shown));
                Assert.True(Ratio(Color.Parse(AppThemes.GetCurrentColors().highlightText), Color.Parse(accent)) >= 4.5, $"{shown} on {accent}");
            }
            AppThemes.ApplyCustomColors(null, null, Colors.Yellow);
            AccentColors.ApplyCustomColor(Color.Parse("#1A237E"));
            Assert.Equal("#FFFF00", AppThemes.GetCurrentColors().highlightText);
        }
        finally { AppThemes.Apply(AppThemeOption.DarkNavy); }
        return Task.CompletedTask;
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
