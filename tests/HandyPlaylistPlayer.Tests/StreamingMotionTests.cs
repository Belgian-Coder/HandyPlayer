using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// The whole way of a move for a streaming device, with a device that moves in real time: whatever happens to the video,
/// the settings or the commands, no move is much faster than the script or half a second for a whole stroke.
/// </summary>
public class StreamingMotionTests
{
    private static readonly FunscriptAction[] Strokes = Script("0:0 1000:100 2000:0 3000:100 4000:0 5000:100 6000:0");

    private static FunscriptAction[] Script(string text) =>
        [.. text.Split(' ').Select(a => a.Split(':')).Select(a => new FunscriptAction(long.Parse(a[0]), int.Parse(a[1])))];

    /// <summary>A device and a clock. <see cref="Real"/> is where the device truly is.</summary>
    private sealed class Rig
    {
        public readonly ScriptTransformPipeline Pipeline = new();
        public readonly DevicePlace Place;
        public readonly StreamingMotion Motion;
        public readonly List<(long Now, double From, int To, int Ms)> Moves = [];
        public long Now;
        private double _from, _to;
        private long _start;
        private int _ms = 1;

        public Rig(double at = 0, bool isKnown = true)
        {
            Place = new DevicePlace(() => Now);
            Motion = new StreamingMotion(Pipeline, Place);
            PutAt(at);
            if (isKnown) Place.MovesTo(at, 1);
            Now = 10;
        }

        public double Real => _from + (_to - _from) * Math.Clamp((Now - _start) / (double)_ms, 0, 1);

        /// <summary>Something else moved the device.</summary>
        public void PutAt(double position) => (_from, _to, _start, _ms) = (position, position, Now, 1);

        /// <returns>The move of this tick, or null.</returns>
        public (int Position, int DurationMs)? Tick(long mediaMs, FunscriptAction[] script, double rate = 1, bool arrives = true)
        {
            if (Motion.Plan(mediaMs, script, rate) is not { } move) return null;
            Motion.Sent(move.DurationMs);
            if (!arrives) return move;
            Moves.Add((Now, Real, move.Position, move.DurationMs));
            (_from, _to, _start, _ms) = (Real, move.Position, Now, move.DurationMs);
            return move;
        }

        public void Play(long fromMs, long untilMs, FunscriptAction[] script, double rate = 1)
        {
            for (double media = fromMs; media < untilMs; media += 10 * rate, Now += 10) Tick((long)media, script, rate);
        }
    }

    [Fact]
    public void NormalPlayback_KeepsTheTimesOfTheScript()
    {
        var rig = new Rig();
        rig.Play(0, 5990, Strokes);
        Assert.Equal([(0, 20), (100, 1000), (0, 1000), (100, 1000), (0, 1000), (100, 1000), (0, 1000)], rig.Moves.Select(m => (m.To, m.Ms)));
    }

    /// <summary>The device stayed behind, or stood still at the end of the stroke, until the next keyframe.</summary>
    [Theory]
    [InlineData(100, 4000)] // a jump forward
    [InlineData(1000, 1000)] // the video waited for data
    public void AfterAJumpOrAWait_InsideOneStroke_TheDeviceIsBackSoon(long from, long to)
    {
        var script = Script("0:0 5000:100 10000:0");
        var rig = new Rig();
        rig.Play(0, from, script);
        for (var i = 0; i < 300; i++, rig.Now += 10) rig.Tick(from, script); // the clock stands still
        Assert.True(rig.Moves.Count <= 4);

        rig.Play(to, to + 1000, script);

        Assert.InRange(rig.Real, (to + 1000) / 50.0 - DevicePlace.Tolerance, (to + 1000) / 50.0 + DevicePlace.Tolerance);
        Assert.All(rig.Moves.Skip(1), AssertNoFastMove);
    }

    /// <summary>A server that refuses because there are too many commands must not get more of them.</summary>
    [Fact]
    public void WhenEveryCommandIsRefused_FewerAreSent()
    {
        var script = Script("0:0 9000:100");
        var rig = new Rig();
        rig.Play(0, 100, script);
        var count = 0;
        for (long media = 100; media < 8100; media += 10, rig.Now += 10)
        {
            if (count > 0 || media == 100) rig.Place.Lose();
            if (rig.Tick(media, script, arrives: false) != null) count++;
        }
        Assert.InRange(count, 5, 17); // at most two in a second
    }

    /// <summary>The connection got lost between the decision and the command: the place stays unknown.</summary>
    [Fact]
    public void ALossWhileAMoveIsSent_IsNotForgotten()
    {
        var script = Script("0:0 5000:100");
        var rig = new Rig();
        Assert.NotNull(rig.Motion.Plan(0, script));
        rig.Place.Lose();
        rig.Motion.Sent(20);
        rig.Now += 100;
        Assert.False(rig.Place.IsKnown);
    }

    [Fact]
    public void FromAnUnknownPlace_AFastStrokeOfTheScript_IsSlowToo()
    {
        var script = Script("0:0 1000:0 1100:100");
        var rig = new Rig(at: 0, isKnown: false);
        rig.Tick(1100, script);
        AssertNoFastMove(rig.Moves[0]);
    }

    /// <summary>A long move under way is replaced soon when a setting changes that has an effect on it.</summary>
    [Theory]
    [InlineData("speed limit")]
    [InlineData("intensity")]
    [InlineData("edging")]
    public void ALongMove_IsSentAgain_WithEverySetting(string what)
    {
        var script = Script("0:0 5000:100");
        var rig = new Rig();
        rig.Play(0, 1000, script);
        var before = rig.Moves.Count;

        rig.Pipeline.Settings = what switch
        {
            "speed limit" => new() { SpeedLimit = 5 },
            "intensity" => new() { Intensity = 1.5 },
            _ => new() { EdgeThreshold = 5 },
        };
        rig.Play(1000, 1100, script);

        Assert.Equal(before + 1, rig.Moves.Count);
        if (what == "speed limit") Assert.True((rig.Moves[^1].To - rig.Moves[^1].From) * 1000 / 5 <= rig.Moves[^1].Ms + 200);
    }

    [Fact]
    public void AVibration_KeepsItsSpeed()
    {
        var script = Script("0:0 500:50 550:70 600:50 650:70 700:50 750:70 800:50");
        var rig = new Rig();
        rig.Play(0, 790, script);
        Assert.Equal([20, 500, 50, 50, 50, 50, 50, 50], rig.Moves.Select(m => m.Ms));
    }

    [Fact]
    public void AJumpToAKeyframe_TakesHalfASecondForAWholeStroke()
    {
        var rig = new Rig();
        rig.Play(0, 1000, Strokes); // at 100
        var move = rig.Tick(3950, Strokes);
        Assert.Equal((0, 495), (move!.Value.Position, move.Value.DurationMs));
    }

    [Fact]
    public void AJump_WithASpeedLimit_CountsFromTheDevice_NotFromTheLastTarget()
    {
        var rig = new Rig();
        rig.Pipeline.Settings = new() { SpeedLimit = 100 };
        rig.Play(0, 100, Strokes); // on its way to 100, now at 10
        var move = rig.Tick(3900, Strokes)!.Value;
        Assert.InRange(move.Position, 0, 10);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(60, false)]
    public void OtherSettingsDuringPlay_GiveNoFastMove(int rangeMin, bool invert)
    {
        var rig = new Rig();
        rig.Play(0, 2000, Script("0:0 5000:0 5100:10 6000:0"));
        rig.Pipeline.Settings = new() { RangeMin = rangeMin, Invert = invert };
        rig.Play(2000, 5200, Script("0:0 5000:0 5100:10 6000:0"));
        Assert.All(rig.Moves, AssertNoFastMove);
        Assert.NotEqual(0, rig.Real);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALongMove_IsSentAgain_WhenTheSettingsChange_OrWhenItIsLost(bool isLost)
    {
        var script = Script("0:0 5000:100");
        var rig = new Rig();
        rig.Play(0, 1000, script);
        if (isLost) { rig.PutAt(rig.Real); rig.Place.Lose(); }
        else rig.Pipeline.Settings = new() { Invert = true };
        rig.Play(1000, 2500, script);
        Assert.InRange(rig.Real, 45, 55);
        rig.Play(2500, 4000, script);
        Assert.InRange(rig.Real, isLost ? 75 : 15, isLost ? 85 : 25);
        Assert.InRange(rig.Moves.Count, 3, 6);
    }

    [Fact]
    public void AfterALostCommand_TheNextMoveIsSlow()
    {
        var script = Script("0:0 1000:100 1040:95 2000:0");
        var rig = new Rig();
        rig.Tick(0, script);
        rig.Now += 10;
        Assert.Equal(100, rig.Tick(10, script, arrives: false)?.Position);
        rig.Now += 990;
        rig.Place.Lose(); // what the engine does when the device says so
        rig.Tick(1000, script);
        Assert.Equal(2, rig.Moves.Count);
        AssertNoFastMove(rig.Moves[1]);
    }

    [Fact]
    public void AfterSomethingElseMovedTheDevice_TheFirstMoveIsSlow()
    {
        var rig = new Rig();
        rig.PutAt(100);
        rig.Place.Lose();
        rig.Tick(1990, Strokes);
        Assert.Equal((0, 500), (rig.Moves[0].To, rig.Moves[0].Ms));
    }

    [Fact]
    public void TwoPositionsAtTheSameMoment_AreNotAHit()
    {
        var rig = new Rig();
        rig.Play(0, 1700, Script("0:0 1000:0 1000:100 3000:100"));
        Assert.All(rig.Moves, m => Assert.True(Math.Abs(m.To - m.From) * DevicePlace.FastestMsPerPosition <= m.Ms, $"{m}"));
        Assert.InRange(rig.Real, 100 - DevicePlace.Tolerance, 100);
    }

    /// <summary>At the end of the stroke there is not enough time left: the device is late then, not fast.</summary>
    [Fact]
    public void AStallUntilTheEndOfAStroke_GivesNoFastMove()
    {
        var script = Script("0:0 1000:100 5000:0 6000:0");
        var rig = new Rig();
        rig.Play(0, 1500, script);
        rig.PutAt(100);
        rig.Place.MovesTo(100, 1);
        rig.Now += 3400;
        rig.Play(4900, 5900, script);
        Assert.InRange(rig.Real, 0, 5);
        Assert.All(rig.Moves, AssertNoFastMove);
    }

    /// <summary>The script goes 45 up in 90 ms. The device is far above it, and must come down slowly.</summary>
    [Fact]
    public void AJump_ToAFastStroke_FromTheOtherSide_IsSlow()
    {
        var script = Script("0:100 1000:100 2000:0 2090:45 3000:45");
        var rig = new Rig(at: 100);
        rig.Play(0, 500, script);
        rig.Tick(2000, script);
        AssertNoFastMove(rig.Moves[^1]);
        Assert.InRange(rig.Moves[^1].From, 95, 100);
    }

    /// <summary>Edging held the device at 20. On the way down it must not go up to the script first.</summary>
    [Fact]
    public void WithEdging_ALongStrokeDown_GoesDown()
    {
        var script = Script("0:0 400:100 2400:0");
        var rig = new Rig();
        rig.Pipeline.Settings = new() { EdgeThreshold = 150, EdgeReduction = 0.2 };
        rig.Play(0, 2300, script);
        Assert.Equal([0, 20, 0], rig.Moves.Select(m => m.To));
    }

    /// <summary>A video clock with a picture every 40 ms is up to 40 ms late: that is no reason to change a move.</summary>
    [Theory]
    [InlineData("0:0 410:0 560:100 3560:0", 1, 40, "0:20 0:410 100:150 0:3000")]
    [InlineData("0:0 410:0 560:80 610:100 760:0", 1, 40, "0:20 0:410 80:150 100:54 0:150")]
    [InlineData("0:0 400:0 600:100 700:100 900:0", 2, 10, "0:20 0:200 100:150 100:51 0:150")]
    public void ALateClock_ChangesNoMove(string moves, double rate, int picture, string expected)
    {
        var script = Script(moves);
        var rig = new Rig();
        for (double media = 0; media < script[^1].At - 10; media += 10 * rate, rig.Now += 10) rig.Tick((long)media / picture * picture, script, rate);
        Assert.Equal(expected, string.Join(' ', rig.Moves.Select(m => $"{m.To}:{m.Ms}")));
    }

    [Fact]
    public void AStallInsideALongStroke_TakesOnlyTheTimeThatIsLeft()
    {
        var script = Script("0:0 1000:100 5000:0 6000:100");
        var rig = new Rig();
        rig.Play(0, 900, script);
        rig.Now += 3000;
        rig.Play(3900, 4990, script);
        Assert.InRange(rig.Real, 0, 5);
        Assert.All(rig.Moves, AssertNoFastMove);
    }

    [Fact]
    public void AStepBack_InsideOneStroke_MovesTheDeviceAgain()
    {
        var script = Script("0:0 4000:100 8000:0");
        var rig = new Rig();
        rig.Play(0, 3500, script);
        rig.Play(500, 3500, script);
        Assert.InRange(rig.Real, 80, 95); // the script is at 87
        Assert.All(rig.Moves, AssertNoFastMove);
    }

    [Fact]
    public void BackToBeforeTheScript_StartsItAgain()
    {
        var script = Script("1000:0 2000:100 3000:0");
        var rig = new Rig();
        rig.Play(1000, 1500, script);
        rig.Play(0, 1750, script);
        Assert.InRange(rig.Real, 75 - DevicePlace.Tolerance, 75 + DevicePlace.Tolerance);
        Assert.Contains(rig.Moves, m => m is { To: 0, From: > 40 }); // back at the start of the script
        Assert.All(rig.Moves.Where(m => m.To == 0), AssertNoFastMove);
    }

    [Fact]
    public void AnUnknownPlace_IsKnownAgain_AfterOneMove()
    {
        var place = new DevicePlace(() => _now);
        Assert.False(place.IsKnown);
        place.MovesTo(0, 500);
        _now = 250;
        Assert.Equal((0, 50), place.Range);
        _now = 500;
        Assert.True(place.IsKnown);
        Assert.Equal(0, place.RestMs);
    }
    private long _now;

    [Fact]
    public void ASpeedLimit_AlsoHolds_WhenNobodyKnowsWhereTheDeviceIs()
    {
        var place = new DevicePlace(() => 0);
        Assert.Equal(5000, place.DurationTo(0, 100, isFollowing: true, speedLimit: 20));
    }

    private static void AssertNoFastMove((long Now, double From, int To, int Ms) move) =>
        Assert.True(Math.Abs(move.To - move.From) <= DevicePlace.Tolerance + 1 || Math.Abs(move.To - move.From) * DevicePlace.MsPerPosition <= move.Ms + 10,
            $"from {move.From:F0} to {move.To} in {move.Ms} ms");

    /// <summary>
    /// Random scripts, settings and disturbances: the video jumps, waits, changes its speed and offset or shows its time in
    /// steps; the app stands still while the video goes on; ticks come late; commands fail or get lost; settings change;
    /// something else moves the device. One and a half seconds later the device is where the script is.
    /// </summary>
    [Fact]
    public void AnyScript_WithAnyDisturbance_IsFollowed_WithoutAFastMove()
    {
        for (var seed = 0; seed < 4000; seed++)
        {
            var random = new Random(seed);
            var actions = new List<FunscriptAction>();
            for (long at = random.Next(0, 2000); actions.Count < 40; at += random.Next(5) == 0 ? random.Next(0, 60) : random.Next(150, random.Next(4) == 0 ? 9000 : 1200))
                actions.Add(new(at, Math.Clamp((actions.Count > 0 ? actions[^1].Pos : 50) + random.Next(-100, 101), 0, 100)));
            var script = actions.ToArray();
            var end = script[^1].At + 1000;
            var picture = new[] { 10, 40, 100 }[random.Next(3)];
            var isKnown = random.Next(3) > 0;
            var rig = new Rig(isKnown ? 0 : random.Next(0, 101), isKnown);
            double rate = 1, media = 0;
            long calm = 0, waitsUntil = 0, lostUntil = 0, near = 0;
            var wasLost = false;
            while (rig.Now < 60_000)
            {
                var step = random.Next(8, 13);
                calm += step;
                switch (random.Next(1400))
                {
                    case 0 or 1 or 2: (media, calm) = (random.NextInt64(0, end), 0); break;
                    case 3 or 4: (media, calm) = (media + random.Next(-300, 300), 0); break;
                    case 5: (rate, calm) = (new[] { 0.5, 1.0, 2.0 }[random.Next(3)], 0); break;
                    case 6: (waitsUntil, calm) = (rig.Now + random.Next(100, 4000), 0); break;
                    case 7: (step, calm) = (random.Next(20, 5000), 0); break; // only the app stands still
                    case 8: lostUntil = rig.Now + random.Next(100, 2000); break;
                    case 9: rig.PutAt(random.Next(0, 101)); rig.Place.Lose(); calm = 0; break;
                    case 10:
                        rig.Pipeline.Settings = new() { Invert = random.Next(2) == 0, RangeMin = random.Next(0, 50), RangeMax = random.Next(50, 101), Intensity = random.Next(2) == 0 ? null : 0.5 + random.NextDouble() * 1.5,
                            SpeedLimit = random.Next(3) == 0 ? random.Next(20, 400) : null, EdgeThreshold = random.Next(3) == 0 ? random.Next(50, 400) : null, EdgeReduction = random.NextDouble() };
                        calm = 0;
                        break;
                }
                rig.Now += step;
                if (rig.Now < waitsUntil) calm = 0;
                else media += step * rate;
                if (media > end) (media, calm) = (0, 0);
                if (media < 0) media = 0;

                var shown = (long)media / picture * picture;
                if (wasLost) rig.Place.Lose(); // the device says so after the command
                var isLost = wasLost = rig.Now < lostUntil;
                if (isLost) calm = 0;
                var count = rig.Moves.Count;
                rig.Tick(shown, script, rate, arrives: !isLost);
                if (rig.Moves.Count > count)
                {
                    var (_, from, to, ms) = rig.Moves[^1];
                    var distance = Math.Abs(to - from);
                    var asked = 0.0; // the furthest the script goes in this time, around here
                    var target = rig.Pipeline.Map(rig.Motion.Decision.Position); // with edging the device goes less far
                    for (var t = shown - (long)(200 * Math.Max(1, rate)); t <= shown + 20; t += 5)
                        Ask(FunscriptInterpolator.GetPositionAtTime(t, script));
                    foreach (var a in script.Where(a => a.At >= shown - (long)(200 * Math.Max(1, rate)) && a.At <= shown + 20))
                        Ask(a.Pos);
                    void Ask(double position) => asked = Math.Max(asked, Math.Max(Math.Abs(rig.Pipeline.Map(position) - to), Math.Abs(rig.Pipeline.Map(position) - target)));
                    if (rig.Pipeline.Settings.SpeedLimit is { } limit)
                        Assert.True((distance - 2) * 1000 / limit <= ms, $"seed {seed}, {rig.Now}: from {from:F0} to {to} in {ms} ms, limit {limit}");
                    Assert.True((distance - 2) * DevicePlace.FastestMsPerPosition <= ms, $"seed {seed}, {rig.Now}: from {from:F0} to {to} in {ms} ms");
                    Assert.True(distance <= asked + 2 * DevicePlace.Tolerance + 2 || distance * DevicePlace.MsPerPosition <= ms + 10,
                        $"seed {seed}, {rig.Now}: from {from:F0} to {to} in {ms} ms, the script goes {asked:F0}, media {shown} x{rate} picture {picture} offset map {rig.Pipeline.Map(0):F0}-{rig.Pipeline.Map(100):F0}\n{string.Join("\n", rig.Moves.TakeLast(5))}\n{string.Join(" ", script.Where(a => Math.Abs(a.At - shown) < 5000).Select(a => $"{a.At}:{a.Pos}"))}");
                }
                if (rig.Moves.Count > count && rig.Pipeline.Settings is { SpeedLimit: null, EdgeThreshold: null })
                {
                    // A fast move only from where the script was just before.
                    var (_, from, to, ms) = rig.Moves[^1];
                    var since = shown - (long)(200 * Math.Max(1, rate));
                    var around = script.Where(a => a.At >= since && a.At <= shown).Select(a => (double)a.Pos)
                        .Append(FunscriptInterpolator.GetPositionAtTime(since, script)).Append(FunscriptInterpolator.GetPositionAtTime(shown, script)).Select(rig.Pipeline.Map).ToList();
                    Assert.True((from >= around.Min() - DevicePlace.Tolerance - 2 && from <= around.Max() + DevicePlace.Tolerance + 2) || (Math.Abs(to - from) - 2) * DevicePlace.MsPerPosition <= ms,
                        $"seed {seed}, {rig.Now}: from {from:F0} to {to} in {ms} ms, the script was at {around.Min():F0}-{around.Max():F0}, media {shown} x{rate} picture {picture}\n{string.Join("\n", rig.Moves.TakeLast(5))}");
                }
                var there = rig.Pipeline.Map(FunscriptInterpolator.GetPositionAtTime(shown, script));
                // Not at every moment: a script can hold a jump that no device can follow at once.
                // And a device with a limit stays behind on purpose.
                if (rig.Pipeline.Settings is { SpeedLimit: not null } or { EdgeThreshold: not null } || calm < 1500 || shown < script[0].At + 1500 * rate || Math.Abs(rig.Real - there) < (rig.Pipeline.Settings.Intensity > 1 ? 45 : 25)) near = rig.Now; // more intensity makes a corner inside a move
                if (rig.Now - near > 700)
                    Assert.Fail($"seed {seed}, {rig.Now}, media {shown} x{rate} picture {picture}: device {rig.Real:F0}, script {there:F0}, calm {calm}\n{string.Join("\n", rig.Moves.TakeLast(6))}\n{string.Join(" ", script.Where(a => Math.Abs(a.At - shown) < 9000).Select(a => $"{a.At}:{a.Pos}"))}");
            }
        }
    }

    /// <summary>Every step was less than one, and without its fraction it was none: the device stayed down.</summary>
    [Theory]
    [InlineData(25, 33)]
    [InlineData(15, 50)]
    [InlineData(40, 20)]
    public void ALowSpeedLimit_WithADenseScript_StillMovesTheDevice(int limit, int stepMs)
    {
        var rig = new Rig();
        rig.Pipeline.Settings.SpeedLimit = limit;
        FunscriptAction[] script = [.. Enumerable.Range(0, 20_000 / stepMs).Select(i => new FunscriptAction(i * stepMs, (int)(50 - 50 * Math.Cos(i * stepMs * Math.PI / 5000))))];
        var highest = 0.0;
        for (var media = 0L; media < 9_000; media += 10, rig.Now += 10)
        {
            rig.Tick(media, script);
            highest = Math.Max(highest, rig.Real);
        }
        Assert.InRange(highest, limit * 2, 100);
        Assert.All(rig.Moves, m => Assert.True(Math.Abs(m.To - m.From) <= limit * m.Ms / 1000.0 + 1.5, $"{m}"));
    }
}
