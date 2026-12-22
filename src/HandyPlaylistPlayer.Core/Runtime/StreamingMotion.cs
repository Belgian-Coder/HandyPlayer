using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Runtime;

/// <summary>
/// One move for a streaming device: the planner says which one the script asks for, the pipeline applies the settings of
/// the user, and <see cref="DevicePlace"/> decides how long it takes at least. No I/O, so it is tested tick by tick.
/// </summary>
public sealed class StreamingMotion(ScriptTransformPipeline pipeline, DevicePlace place)
{
    private readonly TickPlanner _planner = new();
    private const int AgainMs = 250; // not for every step of a slider
    private const int LostAgainMs = 500; // the server may refuse because there are too many
    private const int JumpMs = 250; // more than the steps and the jitter of a video clock
    private const int LagMs = 80; // commands come up to two pictures of the video late
    private double _output;
    private int _losses;
    private long _mediaMs, _sentMediaMs;
    /// <summary>All that decides where and how fast a move goes, besides the script: where 0, 25 and 100 are for the device,
    /// the limits, and the speed of the video.</summary>
    private (double, double, double, double?, double?, double, double) _sentWith, _with;

    /// <summary>The last decision of <see cref="Plan"/>.</summary>
    public TickDecision Decision { get; private set; }
    public int LastSentIndex => _planner.LastSentIndex;

    /// <summary>The move to send now, or null when there is nothing to do.</summary>
    public (int Position, int DurationMs)? Plan(long mediaTimeMs, ReadOnlySpan<FunscriptAction> actions, double playbackRate = 1.0)
    {
        var (low, high) = place.Range;
        var isKnown = high - low <= DevicePlace.Tolerance;
        var settings = pipeline.Settings;
        // These keep the device behind the script on purpose: that is no reason to bring it back.
        var staysBehind = settings.SpeedLimit != null || settings.EdgeThreshold != null;
        _with = (pipeline.Map(0), pipeline.Map(25), pipeline.Map(100), settings.SpeedLimit, settings.EdgeThreshold, settings.EdgeReduction, playbackRate);
        _losses = place.Losses;
        var sinceMs = place.SinceMs;
        // The video jumped, or goes on after it waited for data. While it waits the clock stands still, and so does this.
        var isElsewhere = mediaTimeMs != _mediaMs && Math.Abs(mediaTimeMs - _sentMediaMs - sinceMs * playbackRate) > JumpMs;
        var isLost = !isKnown && place.RestMs == 0;
        _mediaMs = mediaTimeMs;
        // A long move under way goes to the wrong place or at the wrong speed, or was lost: do not wait for the next keyframe.
        var isOther = isLost || isElsewhere || _with != _sentWith;
        var isAgain = isOther && LastSentIndex >= 0 && sinceMs >= (isLost ? LostAgainMs : AgainMs);
        if (isAgain) _planner.SendAgain();
        var there = pipeline.Map(FunscriptInterpolator.GetPositionAtTimeCore(mediaTimeMs, actions));
        var isArriving = !isAgain && place.RestMs is > 0 and <= TickPlanner.JoinMs && Math.Abs(_output - there) <= DevicePlace.Tolerance;
        var isAway = !isKnown || (FurthestFrom(there) > DevicePlace.Tolerance && !isArriving && (isOther || !staysBehind));
        Decision = _planner.Plan(mediaTimeMs, actions, playbackRate, isAway);
        if (Decision.Outcome != TickOutcome.Send) return null;
        // A fast stroke that is a little late first gets where it goes: a long move from halfway would take its place.
        if (isArriving && Decision.DurationMs > TickPlanner.JoinMs && FurthestFrom(_output) > DevicePlace.Tolerance)
        {
            Decision = new TickDecision(TickOutcome.SkipWait);
            return null;
        }

        // When this move begins in the script: at the keyframe before, or on the way. Not what is long past.
        var startsAt = Math.Max(Decision.EndsAtMs - (long)(Decision.DurationMs * playbackRate), mediaTimeMs - TickPlanner.CatchUpMs(playbackRate));
        var position = pipeline.Transform(Decision.Position, mediaTimeMs, Decision.DurationMs, (low + high) / 2);
        // With the fraction, which the device does not get: at a low speed limit every step is less than one, and they add up.
        _output = pipeline.LastOutput;
        // A device that stays behind on purpose follows as long as nothing jumped, and it goes no further than the script.
        var isFollowing = isKnown && (IsOnScript(actions, startsAt, playbackRate, low, high)
            || (staysBehind && !isOther && !Decision.Resynced && FurthestFrom(_output) <= DevicePlace.Tolerance
                + Math.Abs(pipeline.Map(Decision.Position) - pipeline.Map(FunscriptInterpolator.GetPositionAtTimeCore(startsAt, actions)))));
        return (position, place.DurationTo(_output, Decision.DurationMs, isFollowing, settings.SpeedLimit));

        double FurthestFrom(double target) => Math.Max(Math.Abs(target - low), Math.Abs(target - high));
    }

    /// <summary>The device is about where the script is at this moment, or was just before it.</summary>
    private bool IsOnScript(ReadOnlySpan<FunscriptAction> actions, long untilMs, double playbackRate, double low, double high)
    {
        var fromMs = untilMs - (long)(LagMs * playbackRate);
        var lowest = pipeline.Map(FunscriptInterpolator.GetPositionAtTimeCore(fromMs, actions));
        var highest = lowest;
        Add(pipeline.Map(FunscriptInterpolator.GetPositionAtTimeCore(untilMs, actions)));
        for (var i = FunscriptInterpolator.FindCurrentIndexCore(untilMs, actions); i >= 0 && actions[i].At >= fromMs; i--)
            Add(pipeline.Map(actions[i].Pos));
        return low >= lowest - DevicePlace.Tolerance && high <= highest + DevicePlace.Tolerance;

        void Add(double position) => (lowest, highest) = (Math.Min(lowest, position), Math.Max(highest, position));
    }

    public void Sent(int durationMs)
    {
        _planner.MarkSent(Decision.Index);
        place.MovesTo(_output, durationMs, _losses);
        (_sentWith, _sentMediaMs) = (_with, _mediaMs);
    }
}
