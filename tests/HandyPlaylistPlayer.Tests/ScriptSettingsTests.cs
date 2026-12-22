using HandyPlaylistPlayer.App.Controls;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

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
        await Task.Delay(300, TestContext.Current.CancellationToken);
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
        await Task.Delay(800, TestContext.Current.CancellationToken);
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
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await device.DidNotReceive().SendPositionAsync(0, 2000, Arg.Any<CancellationToken>());
        await coordinator.StopAsync();
        await device.Received(1).SendPositionAsync(0, 2000, Arg.Any<CancellationToken>());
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
        await Task.Delay(400, TestContext.Current.CancellationToken);
        await device.DidNotReceiveWithAnyArgs().SendPositionAsync(default, default, default);
        await Task.Delay(1000, TestContext.Current.CancellationToken);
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
}
