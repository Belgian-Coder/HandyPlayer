using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.App.Controls;

public class FunscriptHeatmap : Control
{
    public static readonly StyledProperty<FunscriptDocument?> ScriptProperty =
        AvaloniaProperty.Register<FunscriptHeatmap, FunscriptDocument?>(nameof(Script));

    public static readonly StyledProperty<double> PositionProperty =
        AvaloniaProperty.Register<FunscriptHeatmap, double>(nameof(Position));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<FunscriptHeatmap, double>(nameof(Maximum));

    public static readonly StyledProperty<long?> LoopStartProperty =
        AvaloniaProperty.Register<FunscriptHeatmap, long?>(nameof(LoopStart));

    public static readonly StyledProperty<long?> LoopEndProperty =
        AvaloniaProperty.Register<FunscriptHeatmap, long?>(nameof(LoopEnd));

    public FunscriptDocument? Script
    {
        get => GetValue(ScriptProperty);
        set => SetValue(ScriptProperty, value);
    }

    public double Position
    {
        get => GetValue(PositionProperty);
        set => SetValue(PositionProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public long? LoopStart
    {
        get => GetValue(LoopStartProperty);
        set => SetValue(LoopStartProperty, value);
    }

    public long? LoopEnd
    {
        get => GetValue(LoopEndProperty);
        set => SetValue(LoopEndProperty, value);
    }

    private WriteableBitmap? _cachedBars; // one pixel high, stretched when it is drawn
    private int _cachedWidth;
    private FunscriptDocument? _cachedScript;
    private long _cachedDuration;

    private static readonly IPen PositionPen = new Pen(Brushes.White, 2).ToImmutable();
    private static readonly IPen LoopMarkerPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 200, 0)), 3).ToImmutable();
    private static readonly ImmutableSolidColorBrush LoopRegionBrush = new(Color.FromArgb(80, 255, 215, 0));
    private static readonly ImmutableSolidColorBrush EmptyBrush = new(Color.FromRgb(30, 30, 50));

    public FunscriptHeatmap()
    {
        // The strip alone looks like a progress bar.
        ToolTip.SetTip(this, "How fast the script moves, from start to end: blue is slow, red is fast");
        ToolTip.SetPlacement(this, PlacementMode.Top); // not over the buttons below
    }

    static FunscriptHeatmap()
    {
        AffectsRender<FunscriptHeatmap>(ScriptProperty, PositionProperty, MaximumProperty, LoopStartProperty, LoopEndProperty);
    }

    private void FreeBars()
    {
        _cachedBars?.Dispose();
        _cachedBars = null;
        _cachedScript = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        FreeBars();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width < 1 || bounds.Height < 1) return;

        int width = Math.Max(1, (int)bounds.Width);
        int height = Math.Max(1, (int)bounds.Height);

        var script = Script;
        if (script == null || script.Actions.Count < 2)
        {
            FreeBars();
            context.FillRectangle(EmptyBrush, new Rect(bounds.Size));
        }
        else
        {
            // With a video, the bars stand below the same time on the seek bar: a script can end before the video.
            var duration = Maximum >= 1000 ? (long)Maximum : script.DurationMs; // less than a second: no video yet
            if (_cachedBars == null || _cachedWidth != width || _cachedScript != script || _cachedDuration != duration)
            {
                _cachedBars?.Dispose();
                _cachedBars = DrawBars(ComputeIntensity(script, width, duration));
                _cachedWidth = width;
                _cachedScript = script;
                _cachedDuration = duration;
            }
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
                context.DrawImage(_cachedBars, new Rect(0, 0, width, 1), new Rect(0, 0, width, height));
        }

        // Draw A-B loop region and markers (always, even without a script)
        if (Maximum > 0)
        {
            var loopA = LoopStart;
            var loopB = LoopEnd;
            if (loopA.HasValue && loopB.HasValue)
            {
                double ax = (loopA.Value / Maximum) * width;
                double bx = (loopB.Value / Maximum) * width;
                context.FillRectangle(LoopRegionBrush, new Rect(ax, 0, bx - ax, height));
                context.DrawLine(LoopMarkerPen, new Point(ax, 0), new Point(ax, height));
                context.DrawLine(LoopMarkerPen, new Point(bx, 0), new Point(bx, height));
                DrawLoopTriangle(context, ax, height, true);
                DrawLoopTriangle(context, bx, height, false);
            }
            else if (loopA.HasValue)
            {
                double ax = (loopA.Value / Maximum) * width;
                context.DrawLine(LoopMarkerPen, new Point(ax, 0), new Point(ax, height));
                DrawLoopTriangle(context, ax, height, true);
            }
        }

        // Draw playback position indicator (always, even without a script)
        if (Maximum > 0 && Position >= 0)
        {
            double posX = (Position / Maximum) * width;
            context.DrawLine(PositionPen, new Point(posX, 0), new Point(posX, height));
        }
    }

    private static readonly ImmutableSolidColorBrush LoopMarkerFill = new(Color.FromRgb(255, 200, 0));

    // Loop-boundary triangles are built once in local coordinates and positioned with a transform,
    // so Render() allocates no geometry per frame. Index: [isStart ? 0 : 1].
    private const double TriangleSize = 6;
    // Created lazily (on the render thread) rather than in a static initializer, so touching the type before the
    // Avalonia platform is up cannot leave it permanently broken with a TypeInitializationException.
    private static StreamGeometry[]? _topTriangles, _bottomTriangles;
    private static StreamGeometry[] TopTriangles => _topTriangles ??= [CreateTriangle(1, 1), CreateTriangle(-1, 1)];
    private static StreamGeometry[] BottomTriangles => _bottomTriangles ??= [CreateTriangle(1, -1), CreateTriangle(-1, -1)];

    private static StreamGeometry CreateTriangle(int dirX, int dirY)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true);
            ctx.LineTo(new Point(TriangleSize * dirX, 0));
            ctx.LineTo(new Point(0, TriangleSize * dirY));
            ctx.EndFigure(true);
        }
        return geo;
    }

    private static void DrawLoopTriangle(DrawingContext context, double x, double height, bool isStart)
    {
        var idx = isStart ? 0 : 1;

        // Top triangle pointing inward to mark loop boundary
        using (context.PushTransform(Matrix.CreateTranslation(x, 0)))
            context.DrawGeometry(LoopMarkerFill, null, TopTriangles[idx]);

        // Bottom triangle
        using (context.PushTransform(Matrix.CreateTranslation(x, height)))
            context.DrawGeometry(LoopMarkerFill, null, BottomTriangles[idx]);
    }

    /// <summary>The bars as one picture: the position line moves many times per second, the bars never change.</summary>
    private static WriteableBitmap DrawBars(byte[] intensity)
    {
        var bitmap = new WriteableBitmap(new PixelSize(intensity.Length, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        var pixels = new int[intensity.Length];
        for (var x = 0; x < pixels.Length; x++) pixels[x] = (int)IntensityToColor(intensity[x]).ToUInt32();
        using var frame = bitmap.Lock();
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, frame.Address, pixels.Length);
        return bitmap;
    }

    internal static byte[] ComputeIntensity(FunscriptDocument script, int width, long duration)
    {
        var result = new byte[width];
        if (script.Actions.Count < 2 || width < 1) return result;

        if (duration <= 0) return result;

        double msPerPixel = (double)duration / width;

        var actions = script.Actions;
        int actionIdx = 0;

        for (int x = 0; x < width; x++)
        {
            long startMs = (long)(x * msPerPixel);
            long endMs = (long)((x + 1) * msPerPixel);

            // Find max speed (position change per time) in this bucket
            double maxSpeed = 0;

            // Advance action index to start of this bucket
            while (actionIdx > 0 && actions[actionIdx].At > startMs) actionIdx--;
            while (actionIdx < actions.Count - 1 && actions[actionIdx + 1].At < startMs) actionIdx++;

            for (int i = Math.Max(0, actionIdx); i < actions.Count - 1; i++)
            {
                var a = actions[i];
                var b = actions[i + 1];

                if (a.At > endMs) break;
                if (b.At < startMs) continue;

                double dt = b.At - a.At;
                if (dt <= 0) continue;
                double dp = Math.Abs(b.Pos - a.Pos);
                double speed = dp / dt * 1000; // positions per second
                if (speed > maxSpeed) maxSpeed = speed;
            }

            // Clamp speed to 0-255 range (500 pos/s is very fast)
            result[x] = (byte)Math.Min(255, maxSpeed * 255.0 / 500.0);
        }

        return result;
    }

    private static Color IntensityToColor(byte intensity)
    {
        // 5-stop gradient: Dark Blue → Blue → Cyan → Green → Yellow → Orange → Red
        double t = intensity / 255.0;
        if (t < 0.05)
        {
            // Near-zero: dark muted blue
            return Color.FromRgb(20, 20, 50);
        }
        if (t < 0.2)
        {
            // Dark blue → Bright blue
            double s = (t - 0.05) / 0.15;
            return Color.FromRgb((byte)(20 + 10 * s), (byte)(20 + 80 * s), (byte)(50 + 205 * s));
        }
        if (t < 0.4)
        {
            // Blue → Cyan
            double s = (t - 0.2) / 0.2;
            return Color.FromRgb((byte)(30 * s), (byte)(100 + 155 * s), 255);
        }
        if (t < 0.6)
        {
            // Cyan → Green
            double s = (t - 0.4) / 0.2;
            return Color.FromRgb((byte)(30 + 50 * s), 255, (byte)(255 - 255 * s));
        }
        if (t < 0.8)
        {
            // Green → Yellow/Orange
            double s = (t - 0.6) / 0.2;
            return Color.FromRgb((byte)(80 + 175 * s), 255, 0);
        }
        {
            // Orange → Red
            double s = (t - 0.8) / 0.2;
            return Color.FromRgb(255, (byte)(255 - 200 * s), 0);
        }
    }
}
