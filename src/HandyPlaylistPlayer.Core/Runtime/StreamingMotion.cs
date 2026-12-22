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
        var there = pipeline.Map(FunscriptInterpolator.GetPositionAtTimeCore(mediaTimeMs, actions));
        var isAway = Math.Max(Math.Abs(there - low), Math.Abs(there - high)) > DevicePlace.Tolerance;
        var settings = pipeline.Settings;
        _with = (pipeline.Map(0), pipeline.Map(25), pipeline.Map(100), settings.SpeedLimit, settings.EdgeThreshold, settings.EdgeReduction, playbackRate);
        _losses = place.Losses;
        var sinceMs = place.SinceMs;
        // The video jumped, or goes on after it waited for data. While it waits the clock stands still, and so does this.
        var isElsewhere = mediaTimeMs != _mediaMs && Math.Abs(mediaTimeMs - _sentMediaMs - sinceMs * playbackRate) > JumpMs;
        var isLost = !place.IsKnown && place.RestMs == 0;
        _mediaMs = mediaTimeMs;
        // A long move under way goes to the wrong place or at the wrong speed, or was lost: do not wait for the next keyframe.
        if (LastSentIndex >= 0 && sinceMs >= (isLost ? LostAgainMs : AgainMs) && (isLost || isElsewhere || _with != _sentWith))
            _planner.SendAgain();
        Decision = _planner.Plan(mediaTimeMs, actions, playbackRate, isAway);
        if (Decision.Outcome != TickOutcome.Send) return null;

        // Where the script is when this move begins: the keyframe before, or a place on the way. Not what is long past.
        var startsAt = Math.Max(Decision.EndsAtMs - (long)(Decision.DurationMs * playbackRate), mediaTimeMs - TickPlanner.CatchUpWindowMs);
        var scriptDistance = Math.Abs(pipeline.Map(Decision.Position)
            - pipeline.Map(FunscriptInterpolator.GetPositionAtTimeCore(startsAt, actions)));
        var position = pipeline.Transform(Decision.Position, mediaTimeMs, Decision.DurationMs, (low + high) / 2);
        _output = pipeline.LastOutput;
        return (position, place.DurationTo(_output, Decision.DurationMs, scriptDistance, pipeline.Settings.SpeedLimit));
    }

    public void Sent(int durationMs)
    {
        _planner.MarkSent(Decision.Index);
        place.MovesTo(_output, durationMs, _losses);
        (_sentWith, _sentMediaMs) = (_with, _mediaMs);
    }
}
