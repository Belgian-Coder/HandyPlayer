using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// Tick-by-tick tests for the streaming (HDSP / Intiface) keyframe planner. No timers: each test drives
/// <see cref="TickPlanner.Plan"/> with explicit media times, the way <see cref="StreamingTickEngine"/> does.
/// </summary>
public class TickPlannerTests
{
    private static readonly FunscriptAction[] Strokes =
        [new(0, 0), new(1000, 100), new(2000, 0), new(3000, 100), new(4000, 0), new(5000, 100), new(6000, 0)];

    /// <summary>Simulates the engine loop: plans every tick and marks every Send as delivered.</summary>
    private static List<(long Time, TickDecision Decision)> Run(
        TickPlanner planner, FunscriptAction[] actions, long from, long to, long step = 10)
    {
        var sent = new List<(long, TickDecision)>();
        for (var t = from; t <= to; t += step)
        {
            var d = planner.Plan(t, actions);
            if (d.Outcome != TickOutcome.Send) continue;
            planner.MarkSent(d.Index);
            sent.Add((t, d));
        }
        return sent;
    }

    [Fact]
    public void SteadyPlayback_SendsEachKeyframeExactlyOnce_InOrder()
    {
        var sent = Run(new TickPlanner(), Strokes, 0, 6500);

        Assert.Equal([0, 1, 2, 3, 4, 5, 6], sent.Select(s => s.Decision.Index));
    }

    [Fact]
    public void SteadyPlayback_DurationIsTheScriptGap()
    {
        var sent = Run(new TickPlanner(), Strokes, 0, 6500);

        // First keyframe: move there quickly (min duration); then each move takes the scripted gap.
        Assert.Equal(TickPlanner.MinDurationMs, sent[0].Decision.DurationMs);
        Assert.All(sent.Skip(1), s => Assert.Equal(1000, s.Decision.DurationMs));
        Assert.DoesNotContain(sent, s => s.Decision.Resynced);
    }

    [Fact]
    public void NextKeyframeIsSentOnlyAfterTheMediaCrossesThePreviousOne()
    {
        var sent = Run(new TickPlanner(), Strokes, 0, 6500);

        foreach (var (time, d) in sent.Skip(1))
            Assert.InRange(time, Strokes[d.Index - 1].At, Strokes[d.Index - 1].At + 10);
    }

    /// <summary>The device stood still for the rest of such a loop: it was at the end of the stroke already.</summary>
    [Theory]
    [InlineData(2500, 2900)] // in the middle of the script
    [InlineData(5500, 5900)] // in its last stroke
    [InlineData(2100, 3050)] // just past the turn
    public void ShortLoop_MovesBackAndForth_EveryTime(int from, int until)
    {
        var planner = new TickPlanner();
        Run(planner, Strokes, 0, until);
        for (var i = 0; i < 3; i++)
        {
            var sent = Run(planner, Strokes, from, until);
            var (time, back) = sent[0];
            Assert.Equal(from, time);
            // Back to the script first, not faster than a whole stroke in half a second. Then on to the end of the stroke.
            var here = FunscriptInterpolator.GetPositionAtTime(until, Strokes);
            Assert.Equal(FunscriptInterpolator.GetPositionAtTime(from + back.DurationMs, Strokes), back.Position);
            Assert.InRange(Math.Abs(here - back.Position), 10, back.DurationMs / 5);
            var (then, on) = sent[1];
            Assert.InRange(then, from + back.DurationMs, from + back.DurationMs + 10);
            Assert.Equal(from / 1000 + 1, on.Index);
            Assert.Equal(Strokes[on.Index].Pos, on.Position);
            Assert.Equal(Strokes[on.Index].At - then, on.DurationMs);
        }
    }

    [Fact]
    public void JumpBack_WithLittleTimeLeftInTheStroke_GoesStraightToItsEnd()
    {
        var planner = new TickPlanner();
        Run(planner, Strokes, 0, 5900);
        var (_, move) = Run(planner, Strokes, 2900, 2950)[0];
        Assert.Equal((3, Strokes[3].Pos, 100), (move.Index, move.Position, move.DurationMs));
    }

    [Fact]
    public void StepBack_ToBeforeTheScript_BeginsAgainAtTheFirstKeyframe()
    {
        FunscriptAction[] late = [new(1000, 0), new(2000, 100)];
        var planner = new TickPlanner();
        Run(planner, late, 0, 1900); // the device is at 90

        var sent = Run(planner, late, 500, 1900);

        // Slowly to the start of the script while it is still to come, not in 20 ms at that moment.
        Assert.Equal([(500L, 0, 500), (1000L, 1, 1000)], sent.Select(s => (s.Time, s.Decision.Index, s.Decision.DurationMs)));
        Assert.Equal((0, 450), Run(planner, late, 900, 950).Select(s => (s.Decision.Position, s.Decision.DurationMs)).Single());
    }

    [Fact]
    public void SmallJitterOfTheClock_SendsNothingAgain()
    {
        var planner = new TickPlanner();
        Run(planner, Strokes, 0, 2500);
        Assert.Empty(Run(planner, Strokes, 2420, 2900));
    }

    [Fact]
    public void StartMidScript_JumpsToCurrentSegment_InsteadOfReplayingFromZero()
    {
        var planner = new TickPlanner();

        var d = planner.Plan(2600, Strokes);

        Assert.Equal(TickOutcome.Send, d.Outcome);
        Assert.Equal(3, d.Index);              // heading for the keyframe at 3000 ms
        Assert.Equal(400, d.DurationMs);       // time left until it, not the full 1000 ms gap
        Assert.True(d.Resynced);
    }

    [Fact]
    public void ResumeAfterLongPause_DoesNotReplayMissedKeyframes()
    {
        var planner = new TickPlanner();
        Run(planner, Strokes, 0, 1200);        // sent 0, 1, 2
        Assert.Equal(2, planner.LastSentIndex);

        var sent = Run(planner, Strokes, 4300, 6500);

        Assert.Equal([5, 6], sent.Select(s => s.Decision.Index));
        Assert.True(sent[0].Decision.Resynced);
        Assert.Equal(700, sent[0].Decision.DurationMs);
    }

    [Fact]
    public void BackwardSeek_RestartsFromTheNewSegment()
    {
        var planner = new TickPlanner();
        Run(planner, Strokes, 0, 4500);        // sent 0..5
        Assert.Equal(5, planner.LastSentIndex);

        var d = planner.Plan(1500, Strokes);

        Assert.Equal(TickOutcome.Send, d.Outcome);
        Assert.Equal(2, d.Index);
        Assert.Equal(500, d.DurationMs);
        Assert.True(d.Resynced);
    }

    [Fact]
    public void FastKeyframesWithinOneTick_AreAllSentSequentially()
    {
        // Vibration burst: 3 keyframes 4 ms apart, much faster than the 10 ms tick.
        FunscriptAction[] burst = [new(0, 0), new(1000, 50), new(1004, 60), new(1008, 40), new(1012, 60), new(2000, 0)];

        var sent = Run(new TickPlanner(), burst, 0, 2100);

        Assert.Equal([0, 1, 2, 3, 4, 5], sent.Select(s => s.Decision.Index));
        Assert.All(sent, s => Assert.InRange(s.Decision.DurationMs, TickPlanner.MinDurationMs, TickPlanner.MaxDurationMs));
    }

    [Fact]
    public void FailedSend_IsRetriedOnTheNextTick()
    {
        var planner = new TickPlanner();
        planner.MarkSent(0);

        var first = planner.Plan(10, Strokes);    // not marked: the device call failed
        var retry = planner.Plan(20, Strokes);

        Assert.Equal(1, first.Index);
        Assert.Equal(1, retry.Index);
    }

    [Fact]
    public void BeforeFirstAction_AndAfterLast_SendNothing()
    {
        FunscriptAction[] late = [new(500, 0), new(1000, 100)];
        var planner = new TickPlanner();

        Assert.Equal(TickOutcome.SkipBefore, planner.Plan(100, late).Outcome);
        Run(planner, late, 500, 1500);
        Assert.Equal(TickOutcome.SkipEnd, planner.Plan(1600, late).Outcome);
    }

    [Theory]
    [InlineData(5, TickPlanner.MinDurationMs)]
    [InlineData(60_000, TickPlanner.MaxDurationMs)]
    public void Duration_IsClamped(long gapMs, int expected)
    {
        FunscriptAction[] actions = [new(0, 0), new(gapMs, 100)];
        var planner = new TickPlanner();
        planner.MarkSent(0);

        Assert.Equal(expected, planner.Plan(0, actions).DurationMs);
    }

    [Theory]
    [InlineData(1.0, 1000)]
    [InlineData(2.0, 500)]
    [InlineData(0.5, 2000)]
    public void Duration_FollowsTheSpeedOfTheVideo(double rate, int expected)
    {
        var planner = new TickPlanner();
        planner.MarkSent(0);

        Assert.Equal(expected, planner.Plan(0, Strokes, rate).DurationMs);
    }

    [Theory]
    [InlineData(1.0, new[] { 0, 5000, 10000 }, new[] { 42, 83, 100 }, new[] { 5000, 5000, 2000 })]
    [InlineData(2.0, new[] { 0, 10000 }, new[] { 83, 100 }, new[] { 5000, 1000 })]
    public void VeryLongMove_IsSentInParts_AtTheSpeedOfTheScript(double rate, int[] times, int[] positions, int[] durations)
    {
        FunscriptAction[] slow = [new(0, 0), new(12_000, 100), new(13_000, 0)];
        var planner = new TickPlanner();
        planner.MarkSent(0);
        var sent = new List<(long Time, TickDecision Decision)>();
        for (long t = 0; t < 12_000; t += 10)
        {
            var d = planner.Plan(t, slow, rate);
            if (d.Outcome != TickOutcome.Send) continue;
            planner.MarkSent(d.Index);
            sent.Add((t, d));
        }

        Assert.Equal(times, sent.Select(s => (int)s.Time));
        Assert.Equal(positions, sent.Select(s => s.Decision.Position));
        Assert.Equal(durations, sent.Select(s => s.Decision.DurationMs));
        Assert.Equal(2, planner.Plan(12_000, slow, rate).Index); // and then the next keyframe
    }

    [Fact]
    public void SeekBackInsideAVeryLongMove_PlansItAgain()
    {
        FunscriptAction[] slow = [new(0, 0), new(20_000, 100)];
        var planner = new TickPlanner();
        planner.MarkSent(0);
        planner.MarkSent(planner.Plan(12_000, slow).Index);
        Assert.Equal(TickOutcome.SkipWait, planner.Plan(12_500, slow).Outcome);

        var back = planner.Plan(2_000, slow);

        // From 62 to the script first, then on in parts at its own speed.
        Assert.Equal((TickOutcome.Send, 11, 260), (back.Outcome, back.Position, back.DurationMs));
        planner.MarkSent(back.Index);
        Assert.Equal(TickOutcome.SkipWait, planner.Plan(2_200, slow).Outcome);
        Assert.Equal((36, 5000), (planner.Plan(2_260, slow).Position, planner.Plan(2_260, slow).DurationMs));
    }

    [Fact]
    public void SeekIntoAVeryLongMove_GoesToItsEnd_NotPastIt()
    {
        FunscriptAction[] script = [new(0, 0), new(1000, 100), new(21_000, 0), new(22_000, 100)];
        var planner = new TickPlanner();
        planner.MarkSent(planner.Plan(0, script).Index);
        planner.MarkSent(planner.Plan(500, script).Index);

        var sought = planner.Plan(19_000, script);

        Assert.Equal((2, 0, 2000), (sought.Index, sought.Position, sought.DurationMs));
    }

    [Fact]
    public void SeekBackFromAVeryLongMove_FollowsTheScriptAtOnce()
    {
        FunscriptAction[] script = [new(0, 0), new(10_000, 100), new(30_000, 0)];
        var planner = new TickPlanner();
        planner.MarkSent(planner.Plan(15_000, script).Index);

        var back = planner.Plan(6_000, script);

        Assert.Equal((TickOutcome.Send, 1, 61, 100), (back.Outcome, back.Index, back.Position, back.DurationMs));
        planner.MarkSent(back.Index);
        var on = planner.Plan(6_100, script);
        Assert.Equal((TickOutcome.Send, 1, 100, 3900), (on.Outcome, on.Index, on.Position, on.DurationMs));
    }

    [Fact]
    public void NewSpeedInAVeryLongMove_PlansTheRestAgain()
    {
        FunscriptAction[] script = [new(0, 0), new(12_000, 100)];
        var planner = new TickPlanner();
        planner.MarkSent(planner.Plan(0, script, 0.5).Index);
        planner.MarkSent(planner.Plan(10, script, 0.5).Index);
        Assert.Equal(TickOutcome.SkipWait, planner.Plan(500, script, 0.5).Outcome);

        var faster = planner.Plan(500, script, 2.0);

        Assert.Equal((TickOutcome.Send, 5000), (faster.Outcome, faster.DurationMs));
        Assert.InRange(faster.Position, 86, 89); // where the script is at 10.5 s
    }

    [Theory]
    [InlineData(500)] // the long move had not begun
    [InlineData(2000)] // halfway
    public void SeekPastTheEndOfAVeryLongMove_FollowsTheScript(long before)
    {
        FunscriptAction[] script = [new(0, 0), new(1000, 100), new(21_000, 0), new(23_000, 100)];
        var planner = new TickPlanner();
        foreach (var time in new[] { 0, 500, before }) if (planner.Plan(time, script) is { Outcome: TickOutcome.Send } move) planner.MarkSent(move.Index);

        var sought = planner.Plan(21_500, script);

        Assert.Equal((TickOutcome.Send, 3, 100, 1500), (sought.Outcome, sought.Index, sought.Position, sought.DurationMs));
    }

    [Fact]
    public void SeekPastTheLastMove_IsSlow_WhenThatMoveIsLong()
    {
        FunscriptAction[] script = [new(0, 0), new(1000, 100), new(21_000, 0)];
        var planner = new TickPlanner();
        planner.MarkSent(planner.Plan(0, script).Index);
        planner.MarkSent(planner.Plan(500, script).Index);

        var sought = planner.Plan(25_000, script);

        Assert.Equal((TickOutcome.Send, 0, TickPlanner.MaxDurationMs), (sought.Outcome, sought.Position, sought.DurationMs));
    }

    [Fact]
    public void RealScript_EveryKeyframeSentOnceWithScriptedTargets()
    {
        FunscriptAction[] real =
        [
            new(0, 50), new(162, 42), new(325, 25), new(487, 7), new(650, 0),
            new(983, 13), new(1316, 44), new(1649, 76), new(1983, 90),
            new(2358, 79), new(2733, 55), new(3108, 30), new(3483, 20),
            new(3587, 25), new(3691, 40), new(3795, 54), new(3900, 60),
            new(3966, 55), new(4033, 45), new(4099, 34)
        ];

        var sent = Run(new TickPlanner(), real, 0, 4200, step: 50);

        Assert.Equal(Enumerable.Range(0, real.Length), sent.Select(s => s.Decision.Index));
    }
}
