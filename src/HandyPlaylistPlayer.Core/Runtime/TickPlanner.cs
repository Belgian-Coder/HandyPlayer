using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Runtime;

public enum TickOutcome
{
    /// <summary>Send <see cref="TickDecision.Index"/> to the device.</summary>
    Send,
    /// <summary>Media time is before the first action.</summary>
    SkipBefore,
    /// <summary>Every action has been sent.</summary>
    SkipEnd,
    /// <summary>The next target was already sent; wait for media time to cross into the next segment.</summary>
    SkipWait,
}

/// <param name="Position">The position to move to: the one of the keyframe, or one on the way there for a very long move.</param>
public readonly record struct TickDecision(TickOutcome Outcome, int Index = -1, int DurationMs = 0, bool Resynced = false, int Position = 0, long EndsAtMs = 0);

/// <summary>
/// Pure per-tick decision logic for <see cref="StreamingTickEngine"/>: given the media time, which keyframe
/// (if any) should be sent to a streaming device, and over what duration. No clocks, no I/O, so it can be
/// tested tick by tick.
/// <para>
/// Normal playback advances one keyframe at a time so fast transitions (vibrations) are never skipped when
/// several keyframes fall inside one tick. After a seek, a resume mid-script or a stall longer than
/// <see cref="CatchUpWindowMs"/>, it resynchronises to the segment the media is in instead of replaying
/// every missed keyframe.
/// </para>
/// <para>A move longer than <see cref="MaxDurationMs"/> is sent in parts, so the device keeps the speed of the script.</para>
/// </summary>
public sealed class TickPlanner
{
    /// <summary>Keyframes that fell behind the media clock by more than this are skipped rather than replayed.</summary>
    public const int CatchUpWindowMs = 100;
    public const int MinDurationMs = 20;
    public const int MaxDurationMs = 5000;

    /// <summary>A device that is not where the script is goes there first, in this time.</summary>
    public const int JoinMs = 500;
    private const int JitterMs = 40; // the clock of a video can step back a little

    private int _lastSentIndex = -1;
    private long _mediaMs;     // at the last tick
    private bool _again;       // send the move of this moment again
    private Part? _planned, _sent; // a part of a long move

    /// <summary>The device is on its way to keyframe <see cref="Index"/> while the media is between these times.</summary>
    private readonly record struct Part(int Index, long FromMs, long UntilMs, double PlaybackRate);

    /// <summary>Index of the last keyframe confirmed sent, or -1.</summary>
    public int LastSentIndex => _lastSentIndex;

    /// <summary>The catch-up window in media time: a faster video goes further in the same time.</summary>
    public static long CatchUpMs(double playbackRate) => (long)(CatchUpWindowMs * Math.Max(1, playbackRate));

    /// <summary>Record that the keyframe from the last <see cref="TickOutcome.Send"/> decision reached the device.</summary>
    public void MarkSent(int index)
    {
        _sent = _planned is { } part && part.Index == index ? part : null;
        _lastSentIndex = _sent == null ? index : index - 1;
        _again = false;
    }

    /// <summary>The device is not doing what was sent: plan the move of this moment again.</summary>
    public void SendAgain() => _again = true;

    public void Reset()
    {
        _lastSentIndex = -1;
        _planned = _sent = null;
        _again = false;
    }

    /// <param name="playbackRate">Speed of the video: at 2 the media reaches the next keyframe in half the time.</param>
    /// <param name="isAway">
    /// The device is not where the script is now. It can even be at the end of the stroke already, and would stand still
    /// until the next one: it goes to where the script is a little later, and then follows it.
    /// </param>
    public TickDecision Plan(long mediaTimeMs, ReadOnlySpan<FunscriptAction> actions, double playbackRate = 1.0, bool isAway = false)
    {
        // Last keyframe whose timestamp <= media time: the media is in segment [mediaIndex, mediaIndex + 1].
        var mediaIndex = FunscriptInterpolator.FindCurrentIndexCore(mediaTimeMs, actions);
        _again |= mediaTimeMs < _mediaMs - JitterMs;
        _mediaMs = mediaTimeMs;
        if (mediaIndex < 0)
        {
            Reset(); // when the first keyframe comes again, everything after it does too
            return new TickDecision(TickOutcome.SkipBefore);
        }

        var resynced = false;
        var sendIdx = _lastSentIndex + 1;

        // Steady state: after sending keyframe k the media is still in segment [k-1, k], so
        // mediaIndex == _lastSentIndex - 1. Only a smaller mediaIndex is a real backward seek. A part of a long move
        // counts as its keyframe here: the device is on its way there.
        // Forward: the next keyframe is already further behind the media clock than the catch-up window
        // (seek forward, resume mid-script, long stall) — jump to the current segment.
        if (_again || mediaIndex < (_sent?.Index ?? _lastSentIndex) - 1
            || (sendIdx < Math.Min(mediaIndex + 1, actions.Length - 1) && actions[sendIdx].At < mediaTimeMs - CatchUpMs(playbackRate)))
        {
            sendIdx = mediaIndex + 1;
            resynced = true;
        }

        if (sendIdx >= actions.Length)
        {
            if (_lastSentIndex == actions.Length - 1 && !_again) return new TickDecision(TickOutcome.SkipEnd);
            sendIdx = actions.Length - 1; // a jump past the end: the device also ends where the script ends
        }

        // Only move toward keyframe sendIdx once the media has reached the keyframe before it.
        if (sendIdx > 0 && mediaTimeMs < actions[sendIdx - 1].At)
            return new TickDecision(TickOutcome.SkipWait);

        var goesOn = _sent is { } sent && sent.Index == sendIdx && !resynced;
        if (goesOn && mediaTimeMs >= _sent!.Value.FromMs && mediaTimeMs < _sent.Value.UntilMs
            && _sent.Value.PlaybackRate == playbackRate) // at a new speed the rest is planned again
            return new TickDecision(TickOutcome.SkipWait);

        var target = actions[sendIdx];
        // Steady state: the script's inter-keyframe gap (MultiFunPlayer semantics). After a resync, or for the next part
        // of a long move, the device joins mid-segment, so use the time left until the target instead.
        var isLate = sendIdx > 0 && mediaTimeMs - actions[sendIdx - 1].At > CatchUpMs(playbackRate); // after a stall in a long stroke
        // The media can already be halfway, after a small seek or a start in the middle.
        var isAhead = target.At > mediaTimeMs;
        var mediaMs = goesOn || (isAhead && (resynced || isLate))
            ? target.At - mediaTimeMs
            : target.At - (sendIdx > 0 ? actions[sendIdx - 1].At : target.At);

        var position = target.Pos;
        var longest = (long)((isAway ? JoinMs : MaxDurationMs) * playbackRate);
        _planned = null;
        if (mediaMs > longest && isAhead) mediaMs = target.At - mediaTimeMs;
        if (mediaMs > longest && isAhead)
        {
            mediaMs = longest;
            _planned = new Part(sendIdx, mediaTimeMs, mediaTimeMs + longest, playbackRate);
            position = FunscriptInterpolator.GetPositionAtTimeCore(mediaTimeMs + longest, actions);
        }

        return new TickDecision(TickOutcome.Send, sendIdx,
            (int)Math.Clamp(mediaMs / playbackRate, MinDurationMs, MaxDurationMs), resynced, position,
            _planned?.UntilMs ?? target.At);
    }
}
