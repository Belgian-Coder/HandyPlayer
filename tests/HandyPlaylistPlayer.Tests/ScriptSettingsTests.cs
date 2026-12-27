using HandyPlaylistPlayer.App.Controls;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Features.PatternMode.GeneratePattern;
using HandyPlaylistPlayer.Core.Features.Presets.GetAllPresets;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

[Collection("Avalonia")]
public sealed class ScriptSettingsTests(AvaloniaTestFixture avalonia) : IClassFixture<AvaloniaTestFixture>
{
    [Fact]
    public void AnotherPreset_ReplacesTheEdging()
    {
        avalonia.RunOnUiThread(() =>
        {
            var coordinator = Substitute.For<IPlaybackCoordinator>();
            var vm = new OverrideControlsViewModel(coordinator, ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>()),
                NullLogger<OverrideControlsViewModel>.Instance) { EdgeThreshold = 200, EdgeReduction = 30 };

            vm.SelectedPreset = new Preset { Name = "Full" };
            Assert.Null(coordinator.TransformSettings.EdgeThreshold);

            vm.SelectedPreset = new Preset { Name = "Soft", EdgeThreshold = 150, EdgeReduction = 0.3 };
            Assert.Equal((150, 0.3), (coordinator.TransformSettings.EdgeThreshold, coordinator.TransformSettings.EdgeReduction));
        });
    }

    /// <summary>With the lowest position above the highest one the movement turned around, although Invert was off.</summary>
    [Fact]
    public void RangeSliders_PushEachOther()
    {
        avalonia.RunOnUiThread(() =>
        {
            var coordinator = Substitute.For<IPlaybackCoordinator>();
            var vm = new OverrideControlsViewModel(coordinator, ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>()),
                NullLogger<OverrideControlsViewModel>.Instance) { RangeMax = 60 };

            vm.RangeMin = 80;
            Assert.Equal((80, 80), (coordinator.TransformSettings.RangeMin, coordinator.TransformSettings.RangeMax));
            vm.RangeMax = 30;
            Assert.Equal((30, 30), (coordinator.TransformSettings.RangeMin, coordinator.TransformSettings.RangeMax));

            Assert.False(vm.IsEdgingOn);
            vm.EdgeThreshold = 100;
            Assert.True(vm.IsEdgingOn);
        });
    }

    [Fact]
    public void OldPresetWithACrossedRange_MovesTheSame_AndShowsInvert()
    {
        avalonia.RunOnUiThread(() =>
        {
            var coordinator = Substitute.For<IPlaybackCoordinator>();
            var vm = new OverrideControlsViewModel(coordinator, ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>()),
                NullLogger<OverrideControlsViewModel>.Instance);

            var preset = new Preset { Id = 1, Name = "Old", RangeMin = 80, RangeMax = 20 };
            vm.SelectedPreset = preset;

            var now = coordinator.TransformSettings;
            Assert.Equal((20, 80, true), (now.RangeMin, now.RangeMax, now.Invert));
            foreach (var position in new[] { 0, 30, 100 })
                Assert.Equal(new ScriptTransformPipeline { Settings = new TransformSettings { RangeMin = 80, RangeMax = 20 } }.Transform(position, 0, 1000),
                    new ScriptTransformPipeline { Settings = now }.Transform(position, 0, 1000));
        });
    }

    [Theory]
    [InlineData(0.3, false)]
    [InlineData(1, true)]
    public void SpeedLimitAndEdging_AreOff_WhenTheyReadOff(double value, bool isOn)
    {
        avalonia.RunOnUiThread(() =>
        {
            var coordinator = Substitute.For<IPlaybackCoordinator>();
            var vm = new OverrideControlsViewModel(coordinator, ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>()),
                NullLogger<OverrideControlsViewModel>.Instance) { SpeedLimit = value, EdgeThreshold = value };

            Assert.Equal((isOn, isOn), (vm.SpeedLimitText != "Off", vm.EdgeThresholdText != "Off"));
            Assert.Equal((isOn, isOn), (coordinator.TransformSettings.SpeedLimit != null, coordinator.TransformSettings.EdgeThreshold != null));
        });
    }

    [Fact]
    public void TabAsASavedShortcut_IsReplaced_ButNotForEmergencyStop()
    {
        var map = KeybindingMap.FromJson(new KeybindingMap { ToggleMute = "Tab", NextTrack = "Tab", PlayPause = "N" }.ToJson());
        Assert.Equal(("M", "", "N"), (map.ToggleMute, map.NextTrack, map.PlayPause)); // N is in use
        Assert.Equal("Escape", KeybindingMap.FromJson(new KeybindingMap { Escape = "Tab" }.ToJson()).GetAction("Tab"));
    }

    /// <summary>An import and a new preset load the list again. The next video then lost the offset of the preset.</summary>
    [Fact]
    public async Task ChosenPreset_StaysChosen_WhenTheListIsLoadedAgain()
    {
        var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>());
        dispatcher.QueryAsync(Arg.Any<GetAllPresetsQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => new List<Preset> { new() { Id = 1, Name = "Soft", OffsetMs = 40, RangeMax = 60 } });
        OverrideControlsViewModel vm = null!;
        avalonia.RunOnUiThread(() =>
        {
            vm = new OverrideControlsViewModel(Substitute.For<IPlaybackCoordinator>(), dispatcher, NullLogger<OverrideControlsViewModel>.Instance);
            // As the box on the screen does it: no list, no choice
            vm.Presets.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) vm.SelectedPreset = null;
            };
        });
        async Task Load()
        {
            Task load = null!;
            avalonia.RunOnUiThread(() => load = vm.LoadPresetsAsync());
            await Waits.Until(() => load.IsCompleted, "the presets",
                () => avalonia.RunOnUiThread(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs()));
            Assert.True(load.IsCompletedSuccessfully);
        }
        await Load();
        avalonia.RunOnUiThread(() =>
        {
            vm.SelectedPreset = vm.Presets[0];
            vm.RangeMax = 80; // changed by the user since
        });

        await Load();

        Assert.Same(vm.Presets[0], vm.SelectedPreset);
        Assert.Equal(80, vm.RangeMax);
    }

    [Fact]
    public void Heatmap_StandsBelowTheSameTimeOfTheVideo()
    {
        // The script moves in the first half of the video only.
        var script = new FunscriptDocument { Actions = [new(0, 0), new(500, 100), new(1000, 0)] };

        var bars = FunscriptHeatmap.ComputeIntensity(script, 100, duration: 2000);

        Assert.All(bars[..50], b => Assert.NotEqual(0, b));
        Assert.All(bars[52..], b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task Coordinator_PassesTheSpeedOfTheVideoToTheMoves()
    {
        var player = Substitute.For<IMediaPlayer>();
        player.State.Returns(PlaybackState.Playing);
        player.PositionMs.Returns(0);
        var device = Substitute.For<IDeviceBackend>();
        device.IsStreamingMode.Returns(true);
        device.ConnectionState.Returns(DeviceConnectionState.Connected);
        var parser = Substitute.For<IFunscriptParser>();
        parser.ParseFileAsync(default!, default).ReturnsForAnyArgs(new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] });
        var coordinator = new PlaybackCoordinator(parser, NullLogger<PlaybackCoordinator>.Instance) { PlaybackRate = 2 };
        coordinator.SetMediaPlayer(player);
        coordinator.SetDeviceBackend(device);
        await coordinator.LoadAsync("video.mp4", "script.funscript", TestContext.Current.CancellationToken);

        await coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(device, nameof(IDeviceBackend.SendPositionAsync)) >= 1, "the move");
        await Task.Delay(300, TestContext.Current.CancellationToken); // and only that one
        await coordinator.StopAsync();

        await device.Received(1).SendPositionAsync(100, 500, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AfterAnEmergencyStop_TheDeviceGoesDownSlowly_BeforeItFollowsTheScript()
    {
        var player = Substitute.For<IMediaPlayer>();
        player.State.Returns(PlaybackState.Playing);
        var device = Substitute.For<IDeviceBackend>();
        device.IsStreamingMode.Returns(true);
        device.ConnectionState.Returns(DeviceConnectionState.Connected);
        var parser = Substitute.For<IFunscriptParser>();
        parser.ParseFileAsync(default!, default).ReturnsForAnyArgs(new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] });
        var coordinator = new PlaybackCoordinator(parser, NullLogger<PlaybackCoordinator>.Instance)
        {
            TransformSettings = new TransformSettings { SpeedLimit = 200 }
        };
        coordinator.SetMediaPlayer(player);
        coordinator.SetDeviceBackend(device);
        await coordinator.LoadAsync("video.mp4", "script.funscript", TestContext.Current.CancellationToken);
        await coordinator.EmergencyStopAsync();
        device.ClearReceivedCalls();

        await coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(device, nameof(IDeviceBackend.SendPositionAsync)) >= 2, "the move");
        await Task.Delay(300, TestContext.Current.CancellationToken); // the slow move down must not come twice
        var moves = device.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IDeviceBackend.SendPositionAsync))
            .Select(call => (call.GetArguments()[0], call.GetArguments()[1])).ToList();
        await coordinator.StopAsync();

        Assert.Equal((0, 500), moves[0]);
        Assert.Single(moves, move => move.Equals((0, 500)));
        Assert.True(moves.Count > 1);

        // A normal stop leaves it at 0: no detour, and that move keeps the limit too
        device.ClearReceivedCalls();
        coordinator.TransformSettings = new TransformSettings { SpeedLimit = 50 };
        await coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(device, nameof(IDeviceBackend.SendPositionAsync)) >= 1, "the move");
        await Task.Delay(300, TestContext.Current.CancellationToken); // no slow move down may come
        await device.DidNotReceive().SendPositionAsync(0, 2000, Arg.Any<CancellationToken>());
        await coordinator.StopAsync();
        await device.Received(1).SendPositionAsync(0, 2000, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APattern_RunsAtItsOwnSpeed_AndTheVideoAtItsOwnAgain()
    {
        var device = Substitute.For<IDeviceBackend>();
        var coordinator = new PlaybackCoordinator(Substitute.For<IFunscriptParser>(), NullLogger<PlaybackCoordinator>.Instance);
        coordinator.SetMediaPlayer(Substitute.For<IMediaPlayer>());
        coordinator.SetDeviceBackend(device);
        coordinator.PlaybackRate = 2;
        await device.Received(1).SetPlaybackRateAsync(2);

        await coordinator.LoadPatternAsync(new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] }, TestContext.Current.CancellationToken);
        await device.Received(1).SetPlaybackRateAsync(1);
        device.ClearReceivedCalls();

        await coordinator.LoadAsync("video.mp4", null, TestContext.Current.CancellationToken);
        await device.Received(1).SetPlaybackRateAsync(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APattern_StartsOnlyItself_AndNotAfterAStop(bool stopped)
    {
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        coordinator.LoadPatternAsync(default!, default).ReturnsForAnyArgs(_ =>
        {
            if (stopped) coordinator.StopCount.Returns(1);
            return Task.CompletedTask;
        });

        var pattern = await new GeneratePatternHandler(coordinator).HandleAsync(
            new GeneratePatternCommand(HandyPlaylistPlayer.Core.Services.PatternType.Sine), TestContext.Current.CancellationToken);

        await coordinator.Received(stopped ? 0 : 1).PlayAsync(pattern);
        await coordinator.DidNotReceive().PlayAsync();
    }

    /// <summary>The video that is being opened first stops the device. A pattern that starts in that time must not start the video.</summary>
    [Fact]
    public async Task APattern_DoesNotStartTheVideo_ThatIsBeingOpened()
    {
        var player = Substitute.For<IMediaPlayer>();
        var device = Substitute.For<IDeviceBackend>();
        device.ConnectionState.Returns(DeviceConnectionState.Connected);
        var coordinator = new PlaybackCoordinator(Substitute.For<IFunscriptParser>(), NullLogger<PlaybackCoordinator>.Instance);
        coordinator.SetMediaPlayer(player);
        coordinator.SetDeviceBackend(device);
        var pattern = new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] };
        await coordinator.LoadPatternAsync(pattern, TestContext.Current.CancellationToken);
        var stopping = new TaskCompletionSource();
        device.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(stopping.Task);

        var open = coordinator.LoadAsync("video.mp4", null, TestContext.Current.CancellationToken);
        var play = coordinator.PlayAsync(pattern);
        Assert.False(open.IsCompleted);
        stopping.SetResult();
        await open;
        await play;

        await player.DidNotReceive().PlayAsync();
        Assert.NotEqual(PlaybackState.Playing, coordinator.State);
    }

    [Fact]
    public async Task ALostConnection_StopsTheMoves()
    {
        var player = Substitute.For<IMediaPlayer>();
        player.State.Returns(PlaybackState.Playing);
        var device = Substitute.For<IDeviceBackend>();
        device.IsStreamingMode.Returns(true);
        device.ConnectionState.Returns(DeviceConnectionState.Connected);
        var parser = Substitute.For<IFunscriptParser>();
        parser.ParseFileAsync(default!, default).ReturnsForAnyArgs(new FunscriptDocument { Actions = [new(0, 0), new(1000, 100), new(2000, 0)] });
        var coordinator = new PlaybackCoordinator(parser, NullLogger<PlaybackCoordinator>.Instance);
        coordinator.SetMediaPlayer(player);
        coordinator.SetDeviceBackend(device);
        await coordinator.LoadAsync("video.mp4", "script.funscript", TestContext.Current.CancellationToken);
        await coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(device, nameof(IDeviceBackend.SendPositionAsync)) >= 1, "the move");

        device.ConnectionState.Returns(DeviceConnectionState.Connecting);
        device.ConnectionStateChanged += Raise.Event<EventHandler<DeviceConnectionState>>(device, DeviceConnectionState.Connecting);
        await Task.Delay(100, TestContext.Current.CancellationToken); // a move that was on its way at the loss may still end
        device.ClearReceivedCalls();
        player.PositionMs.Returns(1500);
        await Task.Delay(200, TestContext.Current.CancellationToken); // no move may follow

        await device.DidNotReceiveWithAnyArgs().SendPositionAsync(default, default, default);
    }

    /// <summary>A pause sent the device to 0, but it is not there: the first move of the next play may not be a fast one.</summary>
    [Theory]
    [InlineData("the command got lost")]
    [InlineData("another device")]
    [InlineData("the calibration moved it")]
    [InlineData("an emergency stop")]
    public async Task ThePlayAfterSomethingElse_StartsSlowly(string what)
    {
        var player = Substitute.For<IMediaPlayer>();
        player.State.Returns(PlaybackState.Playing);
        player.PositionMs.Returns(1990);
        var device = Substitute.For<IDeviceBackend>();
        device.IsStreamingMode.Returns(true);
        device.ConnectionState.Returns(DeviceConnectionState.Connected);
        var parser = Substitute.For<IFunscriptParser>();
        parser.ParseFileAsync(default!, default).ReturnsForAnyArgs(new FunscriptDocument { Actions = [new(0, 0), new(1000, 100), new(2000, 0), new(3000, 100)] });
        var coordinator = new PlaybackCoordinator(parser, NullLogger<PlaybackCoordinator>.Instance);
        coordinator.SetMediaPlayer(player);
        coordinator.SetDeviceBackend(device);
        await coordinator.LoadAsync("video.mp4", "script.funscript", TestContext.Current.CancellationToken);
        await coordinator.MoveToBottomAsync();
        await Task.Delay(600, TestContext.Current.CancellationToken); // an elapsed time under test: down, as far as the app knows
        if (what == "another device")
        {
            device = Substitute.For<IDeviceBackend>();
            device.IsStreamingMode.Returns(true);
            device.ConnectionState.Returns(DeviceConnectionState.Connected);
            coordinator.SetDeviceBackend(device);
        }
        else if (what == "the command got lost") device.LostMoves.Returns(1);
        else if (what == "an emergency stop") await coordinator.EmergencyStopAsync();
        else coordinator.DeviceMovesElsewhere();
        device.ClearReceivedCalls();

        await coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(device, nameof(IDeviceBackend.SendPositionAsync)) >= 1, "the move");
        await coordinator.StopAsync();

        var first = device.ReceivedCalls().First(call => call.GetMethodInfo().Name == nameof(IDeviceBackend.SendPositionAsync));
        Assert.Equal((0, 500), (first.GetArguments()[0], first.GetArguments()[1]));
    }

    /// <summary>
    /// A pause cancelled the move that was on its way. That counted as lost, so with a speed limit the next play sent the
    /// device to 0 again, where it was already, and waited up to 10 seconds.
    /// </summary>
    [Fact]
    public async Task APause_DoesNotCancelTheMoveOnItsWay()
    {
        var player = Substitute.For<IMediaPlayer>();
        player.State.Returns(PlaybackState.Playing);
        var device = Substitute.For<IDeviceBackend>();
        var tokens = new System.Collections.Concurrent.ConcurrentQueue<CancellationToken>();
        device.SendPositionAsync(default, default, default).ReturnsForAnyArgs(Task.CompletedTask).AndDoes(call => tokens.Enqueue(call.Arg<CancellationToken>()));
        foreach (var limit in (double?[])[null, 200])
        {
            var pipeline = new ScriptTransformPipeline { Settings = new() { SpeedLimit = limit } };
            using var engine = new StreamingTickEngine(player, device, new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] }, pipeline, NullLogger.Instance, tickRateMs: 10);
            var wanted = tokens.Count + (limit == null ? 1 : 2); // with a limit: the slow move, and the one after it
            await engine.StartAsync(TestContext.Current.CancellationToken);
            await Waits.Until(() => tokens.Count >= wanted, "the move on its way");
            await engine.StopAsync();
        }

        Assert.True(tokens.Count > 2);
        Assert.DoesNotContain(tokens, token => token.IsCancellationRequested);
    }

    [Fact]
    public async Task ATickThatWaitedForTheVideo_DoesNotMoveTheDevice_AfterAStop()
    {
        using var asked = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var player = Substitute.For<IMediaPlayer>();
        player.State.Returns(PlaybackState.Playing);
        player.PositionMs.Returns(_ =>
        {
            asked.Set();
            goOn.Wait(5000);
            return 100L;
        });
        var device = Substitute.For<IDeviceBackend>();
        using var engine = new StreamingTickEngine(player, device, new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] },
            new ScriptTransformPipeline(), NullLogger.Instance, tickRateMs: 10);
        await engine.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(asked.Wait(5000, TestContext.Current.CancellationToken));
        var stopping = engine.StopAsync();
        goOn.Set();
        await stopping;
        await device.DidNotReceiveWithAnyArgs().SendPositionAsync(default, default, default);
    }

    /// <summary>Stop could return between the look at "is it stopped" and the first slow move, which then still went out.</summary>
    [Fact]
    public async Task TheFirstSlowMove_UsesTheSameSendGateAsStop()
    {
        var player = Substitute.For<IMediaPlayer>();
        var device = Substitute.For<IDeviceBackend>();
        using var engine = new StreamingTickEngine(player, device, new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] },
            new ScriptTransformPipeline { Settings = new() { SpeedLimit = 200 } }, NullLogger.Instance, tickRateMs: 10);
        var gate = typeof(StreamingTickEngine).GetField("_sendGate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(engine)!;
        var sentUnderGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        device.SendPositionAsync(default, default, default).ReturnsForAnyArgs(Task.CompletedTask)
            .AndDoes(_ => sentUnderGate.TrySetResult(Monitor.IsEntered(gate)));

        await engine.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(await sentUnderGate.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await engine.StopAsync();
    }

    /// <summary>A stop while the first slow move is on its way: the move down of the stop is the newer one.</summary>
    [Fact]
    public async Task AStop_DuringTheFirstSlowMove_ForgetsWhereTheDeviceIs()
    {
        var now = 0L;
        var player = Substitute.For<IMediaPlayer>();
        var device = Substitute.For<IDeviceBackend>();
        var arrives = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.SendPositionAsync(default, default, default).ReturnsForAnyArgs(arrives.Task);
        var place = new DevicePlace(() => Volatile.Read(ref now));
        using var engine = new StreamingTickEngine(player, device, new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] },
            new ScriptTransformPipeline { Settings = new() { SpeedLimit = 200 } }, NullLogger.Instance, tickRateMs: 10) { Place = place };
        await engine.StartAsync(TestContext.Current.CancellationToken);
        await Waits.Until(() => Waits.Calls(device, nameof(IDeviceBackend.SendPositionAsync)) == 1, "the move");

        var firstStop = engine.StopAsync();
        var secondStop = engine.StopAsync();
        var returnedEarly = secondStop.IsCompleted;
        arrives.SetResult();
        await Task.WhenAll(firstStop, secondStop);
        Volatile.Write(ref now, 60_000);

        Assert.False(returnedEarly);
        Assert.False(place.IsKnown);
    }

    [Fact]
    public async Task TheNextPlay_WaitsUntilTheDeviceIsDown_WithASpeedLimit()
    {
        var player = Substitute.For<IMediaPlayer>();
        player.State.Returns(PlaybackState.Playing);
        var device = Substitute.For<IDeviceBackend>();
        device.IsStreamingMode.Returns(true);
        device.ConnectionState.Returns(DeviceConnectionState.Connected);
        var parser = Substitute.For<IFunscriptParser>();
        parser.ParseFileAsync(default!, default).ReturnsForAnyArgs(new FunscriptDocument { Actions = [new(0, 80), new(1000, 100)] });
        var coordinator = new PlaybackCoordinator(parser, NullLogger<PlaybackCoordinator>.Instance)
        {
            TransformSettings = new TransformSettings { SpeedLimit = 100 }
        };
        coordinator.SetMediaPlayer(player);
        coordinator.SetDeviceBackend(device);
        await coordinator.LoadAsync("video.mp4", "script.funscript", TestContext.Current.CancellationToken); // down in 1 s
        device.ClearReceivedCalls();

        await coordinator.PlayAsync();
        await Task.Delay(400, TestContext.Current.CancellationToken); // an elapsed time under test: it is not down yet
        await device.DidNotReceiveWithAnyArgs().SendPositionAsync(default, default, default);
        await Waits.Until(() => Waits.Calls(device, nameof(IDeviceBackend.SendPositionAsync)) >= 1, "the move");
        await device.ReceivedWithAnyArgs().SendPositionAsync(default, default, default);
        await coordinator.StopAsync();
    }

    [Theory]
    [InlineData(null, 500)]
    [InlineData(400.0, 500)]
    [InlineData(100.0, 1000)]
    [InlineData(1.0, 10_000)]
    public void MoveToTheBottom_KeepsTheSpeedLimit(double? limit, int expected) =>
        Assert.Equal(expected, new TransformSettings { SpeedLimit = limit }.MoveToBottomMs);

    /// <summary>"Save to Video" stayed hidden.</summary>
    [Fact]
    public void ANewVideoAndScript_ShowSaveToVideo()
    {
        avalonia.RunOnUiThread(() =>
        {
            var vm = new OverrideControlsViewModel(Substitute.For<IPlaybackCoordinator>(),
                ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>()), NullLogger<OverrideControlsViewModel>.Instance);
            var shown = new List<bool>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.HasPairing)) shown.Add(vm.HasPairing); };

            vm.CurrentVideoId = 1;
            vm.CurrentScriptId = 2;

            Assert.Equal([false, true], shown);
        });
    }
}
