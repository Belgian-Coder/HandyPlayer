using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Runtime;

public class ScriptTransformPipeline
{
    public TransformSettings Settings { get; set; } = TransformSettings.Default;

    // Not rounded: with a low speed limit a short move is less than 1%, and those steps must add up.
    private double _previousOutput; // pause, stop and the end of a video send the device to 0
    private long _previousTimeMs;

    /// <summary>The last position that came out, not rounded.</summary>
    public double LastOutput => Volatile.Read(ref _previousOutput);

    /// <summary>What the settings make of a position, without the speed: invert, range and intensity.</summary>
    public double Map(double position) => Map(position, Settings);

    private static double Map(double pos, TransformSettings settings)
    {
        // 1. Invert
        if (settings.Invert)
            pos = 100.0 - pos;

        // 2. Range scaling
        pos = settings.RangeMin + (pos / 100.0) * (settings.RangeMax - settings.RangeMin);

        // 3. Intensity (scale deltas around midpoint)
        if (settings.Intensity is { } intensity && intensity != 1.0)
        {
            var mid = (settings.RangeMin + settings.RangeMax) / 2.0;
            pos = mid + (pos - mid) * intensity;
        }

        // 4. Clamp: more intensity never leaves the chosen range
        return Math.Clamp(pos, Math.Clamp(Math.Min(settings.RangeMin, settings.RangeMax), 0, 100),
            Math.Clamp(Math.Max(settings.RangeMin, settings.RangeMax), 0, 100));
    }

    /// <param name="moveMs">How long the device takes for this move. Without it, the time since the previous call counts.</param>
    /// <param name="from">Where the device is now. Without it, where the previous call sent it.</param>
    public int Transform(int rawPosition, long currentTimeMs, int? moveMs = null, double? from = null)
    {
        // Read the settings object once: one consistent snapshot per call (and one property read instead of ~15).
        var settings = Settings;
        var pos = Map(rawPosition, settings);

        // 5. Edging throttle — reduce movement when speed exceeds threshold
        var prevTime = Interlocked.Read(ref _previousTimeMs);
        var prevOutput = from ?? Volatile.Read(ref _previousOutput);
        var dt = moveMs ?? (prevTime > 0 ? currentTimeMs - prevTime : 0);
        if (settings.EdgeThreshold.HasValue)
        {
            if (dt > 0)
            {
                var speed = Math.Abs(pos - prevOutput) / dt * 1000.0; // positions/sec
                if (speed > settings.EdgeThreshold.Value)
                {
                    // Blend toward previous output by reduction factor
                    pos = prevOutput + (pos - prevOutput) * settings.EdgeReduction;
                }
            }
        }

        // 6. Speed limit
        if (settings.SpeedLimit.HasValue)
        {
            if (dt > 0)
            {
                var maxDelta = settings.SpeedLimit.Value * dt / 1000.0;
                var actualDelta = pos - prevOutput;
                if (Math.Abs(actualDelta) > maxDelta)
                    pos = prevOutput + Math.Sign(actualDelta) * maxDelta;
            }
        }

        pos = Math.Clamp(pos, 0, 100);
        Volatile.Write(ref _previousOutput, pos);
        Interlocked.Exchange(ref _previousTimeMs, currentTimeMs);
        return (int)pos;
    }

    public void Reset()
    {
        Volatile.Write(ref _previousOutput, 0);
        Interlocked.Exchange(ref _previousTimeMs, 0);
    }
}
