namespace HandyPlaylistPlayer.Core.Runtime;

/// <summary>
/// Where the device is, in its own positions, from the moves that were sent to it and the real time. The one place that
/// decides how fast a move may be, whatever was wrong before it: a jump of the video, other settings, a lost command.
/// <para>
/// The place is a range: 0 to 100 when nobody knows, and it narrows while the device goes to a known position. Every
/// decision counts from the end of the range that is the furthest away.
/// </para>
/// </summary>
/// <param name="clock">Milliseconds; only differences count.</param>
public sealed class DevicePlace(Func<long>? clock = null)
{
    /// <summary>A whole stroke takes at least half a second, unless the script itself asks for a faster one.</summary>
    public const int MsPerPosition = 5;
    /// <summary>
    /// Also when the script asks for it: a whole stroke takes at least 150 ms, about the fastest that the device can do.
    /// Scripts can hold two positions at the same moment.
    /// </summary>
    public const double FastestMsPerPosition = 1.5;
    /// <summary>How far the device can be from where the script expects it, because commands come a little late.</summary>
    public const int Tolerance = 15;

    private const int LongestMs = 10_000; // what the device accepts, also for a very low speed limit

    private readonly Func<long> _clock = clock ?? (() => (long)System.Diagnostics.Stopwatch.GetElapsedTime(0).TotalMilliseconds);
    private readonly Lock _lock = new();
    private double _low, _high = 100; // at the start of the last move
    private double _to;
    private long _startMs;
    private int _durationMs; // 0 = no move
    private int _lostMoves;
    private int _losses;

    /// <summary>The lowest and the highest position where the device can be now.</summary>
    public (double Low, double High) Range
    {
        get { lock (_lock) return RangeAt(_clock()); }
    }

    /// <summary>False when nobody knows where the device is.</summary>
    public bool IsKnown => Range is var (low, high) && high - low <= Tolerance;

    /// <summary>How long ago the last move was sent.</summary>
    public long SinceMs
    {
        get { lock (_lock) return _clock() - _startMs; }
    }

    /// <summary>How long the last move still takes.</summary>
    public int RestMs
    {
        get { lock (_lock) return _durationMs == 0 ? 0 : (int)Math.Max(0, _startMs + _durationMs - _clock()); }
    }

    /// <summary>How often <see cref="Lose"/> was called.</summary>
    public int Losses
    {
        get { lock (_lock) return _losses; }
    }

    /// <summary>The device was sent to a position.</summary>
    /// <param name="losses">Of when this move was decided: a loss since then can be a loss of this move too.</param>
    public void MovesTo(double position, int durationMs, int? losses = null)
    {
        lock (_lock)
        {
            if (losses is { } then && then != _losses) return;
            var now = _clock();
            (_low, _high) = RangeAt(now);
            (_to, _startMs, _durationMs) = (position, now, Math.Max(1, durationMs));
        }
    }

    /// <summary>Something else moved it, or a command did not arrive.</summary>
    public void Lose()
    {
        lock (_lock) (_low, _high, _durationMs, _losses) = (0, 100, 0, _losses + 1);
    }

    /// <param name="lostMoves">Of the device: <see cref="Interfaces.IDeviceBackend.LostMoves"/>.</param>
    public void LoseWhenChanged(int lostMoves)
    {
        if (Interlocked.Exchange(ref _lostMoves, lostMoves) != lostMoves) Lose();
    }

    /// <summary>
    /// How long a move must take. As long as the script asks, when the device is known to be about where the script expects
    /// it; else at least <see cref="MsPerPosition"/>. With a speed limit it never goes faster than that.
    /// </summary>
    /// <param name="scriptDistance">How far the script itself goes in that time.</param>
    public int DurationTo(double position, int durationMs, double scriptDistance, double? speedLimit = null)
    {
        var (low, high) = Range;
        var distance = Math.Max(Math.Abs(position - low), Math.Abs(position - high));
        var least = distance * (high - low <= Tolerance && distance <= scriptDistance + Tolerance ? FastestMsPerPosition : MsPerPosition);
        if (speedLimit is > 0 and var limit) least = Math.Max(least, distance * 1000 / limit);
        return Math.Max(durationMs, (int)Math.Ceiling(Math.Min(least, LongestMs)));
    }

    private (double Low, double High) RangeAt(long nowMs)
    {
        if (_durationMs == 0) return (_low, _high);
        var part = Math.Clamp((nowMs - _startMs) / (double)_durationMs, 0, 1);
        return (_low + (_to - _low) * part, _high + (_to - _high) * part);
    }
}
