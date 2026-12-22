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
        var script = new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] };
        using var engine = new StreamingTickEngine(player, device, script, new ScriptTransformPipeline(), NullLogger.Instance);
        engine.UpdatePlaybackRate(2);

        await engine.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await engine.StopAsync();

        await device.Received(1).SendPositionAsync(100, 500, Arg.Any<CancellationToken>());
    }
}
