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
public readonly record struct TickDecision(TickOutcome Outcome, int Index = -1, int DurationMs = 0, bool Resynced = false, int Position = 0);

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

    private int _lastSentIndex = -1;
    private Part? _planned, _sent; // a part of a long move
    private long _lastMediaMs;
    private long? _backFromMs; // the media jumped back from here, and no command for its new place has reached the device yet

    /// <summary>After a jump back the device returns to the script at no more than a whole stroke in half a second.</summary>
    private const int ReturnMsPerPosition = 5;
    private const int MinReturnMs = 100;
    private const int MinReturn = 5;

    /// <summary>The device is on its way to keyframe <see cref="Index"/> while the media is between these times.</summary>
    private readonly record struct Part(int Index, long FromMs, long UntilMs, double PlaybackRate);

    /// <summary>Index of the last keyframe confirmed sent, or -1.</summary>
    public int LastSentIndex => _lastSentIndex;

    /// <summary>Record that the keyframe from the last <see cref="TickOutcome.Send"/> decision reached the device.</summary>
    public void MarkSent(int index)
    {
        _backFromMs = null;
        _sent = _planned is { } part && part.Index == index ? part : null;
        _lastSentIndex = _sent == null ? index : index - 1;
    }

    public void Reset()
    {
        _lastSentIndex = -1;
        _planned = _sent = null;
        _lastMediaMs = 0;
        _backFromMs = null;
    }

    /// <param name="playbackRate">Speed of the video: at 2 the media reaches the next keyframe in half the time.</param>
    public TickDecision Plan(long mediaTimeMs, ReadOnlySpan<FunscriptAction> actions, double playbackRate = 1.0)
    {
        // Last keyframe whose timestamp <= media time: the media is in segment [mediaIndex, mediaIndex + 1].
        var mediaIndex = FunscriptInterpolator.FindCurrentIndexCore(mediaTimeMs, actions);
        // A step or loop back can stay inside one stroke, where the keyframe to send is one that was sent already.
        if (mediaTimeMs < _lastMediaMs - CatchUpWindowMs) _backFromMs ??= _lastMediaMs;
        _lastMediaMs = mediaTimeMs;
        if (mediaIndex < 0)
        {
            if (_backFromMs is not { } fromMs) return new TickDecision(TickOutcome.SkipBefore);
            // The script begins again. Go to its first keyframe now: at its own time that would be a jump at full speed.
            var first = actions[0];
            return new TickDecision(TickOutcome.Send, 0, (int)Math.Clamp((first.At - mediaTimeMs) / playbackRate,
                Math.Max(MinReturnMs, ReturnMs(fromMs, first.At, actions)), MaxDurationMs), true, first.Pos);
        }

        var resynced = false;
        var sendIdx = _lastSentIndex + 1;

        // Steady state: after sending keyframe k the media is still in segment [k-1, k], so
        // mediaIndex == _lastSentIndex - 1. A smaller mediaIndex is always a backward seek. A part of a long move
        // counts as its keyframe here: the device is on its way there.
        // Forward: the next keyframe is already further behind the media clock than the catch-up window
        // (seek forward, resume mid-script, long stall) — jump to the current segment.
        if (_backFromMs != null || mediaIndex < (_sent?.Index ?? _lastSentIndex) - 1
            || (sendIdx < Math.Min(mediaIndex + 1, actions.Length - 1) && actions[sendIdx].At < mediaTimeMs - CatchUpWindowMs))
        {
            sendIdx = mediaIndex + 1;
            resynced = true;
        }

        if (sendIdx >= actions.Length)
            return new TickDecision(TickOutcome.SkipEnd);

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
        var mediaMs = resynced || goesOn
            ? target.At - mediaTimeMs
            : target.At - (sendIdx > 0 ? actions[sendIdx - 1].At : target.At);

        var position = target.Pos;
        var longest = (long)(MaxDurationMs * playbackRate);
        _planned = null;
        // The media can already be halfway, after a small seek or a start in the middle.
        var isAhead = target.At > mediaTimeMs;
        if (mediaMs > longest && isAhead) mediaMs = target.At - mediaTimeMs;
        if (_backFromMs is { } backFromMs && isAhead && ReturnMs(backFromMs, mediaTimeMs, actions) * playbackRate is > 0 and var returnMs
            && returnMs <= mediaMs / 2.0)
        {
            // The device is still where the video came from. Without this it goes on from there to the end of the stroke,
            // and in a loop inside one stroke it is there already and stands still.
            mediaMs = (long)returnMs;
            _planned = new Part(sendIdx, mediaTimeMs, mediaTimeMs + mediaMs, playbackRate);
            position = FunscriptInterpolator.GetPositionAtTimeCore(mediaTimeMs + mediaMs, actions);
        }
        else if (mediaMs > longest && isAhead)
        {
            mediaMs = longest;
            _planned = new Part(sendIdx, mediaTimeMs, mediaTimeMs + longest, playbackRate);
            position = FunscriptInterpolator.GetPositionAtTimeCore(mediaTimeMs + longest, actions);
        }

        return new TickDecision(TickOutcome.Send, sendIdx,
            (int)Math.Clamp(mediaMs / playbackRate, MinDurationMs, MaxDurationMs), resynced, position);
    }

    /// <summary>0 when the device is about there already.</summary>
    private static int ReturnMs(long fromMs, long toMs, ReadOnlySpan<FunscriptAction> actions)
    {
        var distance = Math.Abs(FunscriptInterpolator.GetPositionAtTimeCore(fromMs, actions) - FunscriptInterpolator.GetPositionAtTimeCore(toMs, actions));
        return distance < MinReturn ? 0 : Math.Max(MinReturnMs, distance * ReturnMsPerPosition);
    }
}
