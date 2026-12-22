using System.Reflection;
using HandyPlaylistPlayer.Core.Features.Playback.LoadMedia;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>After an emergency stop only a play moves the device again, and a slow device holds up nothing.</summary>
public class DeviceStaysStillTests
{
    private readonly IMediaPlayer _player = Substitute.For<IMediaPlayer>();
    private readonly IDeviceBackend _device = Substitute.For<IDeviceBackend>();
    private readonly PlaybackCoordinator _coordinator;
    private readonly FunscriptDocument _script = new() { Actions = [new(0, 0), new(1000, 100), new(600_000, 0)] };

    public DeviceStaysStillTests()
    {
        var parser = Substitute.For<IFunscriptParser>();
        parser.ParseFileAsync(default!, default).ReturnsForAnyArgs(_script);
        _coordinator = new PlaybackCoordinator(parser, NullLogger<PlaybackCoordinator>.Instance);
        _device.ConnectionState.Returns(DeviceConnectionState.Connected);
        _device.MovesAnsweredAsync().Returns(Task.CompletedTask);
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_device);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private int Moves => _device.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IDeviceBackend.SendPositionAsync));

    [Theory]
    [InlineData("a video that waited")]
    [InlineData("another video")]
    [InlineData("stop")]
    [InlineData("pause")]
    public async Task AfterAnEmergencyStop_NothingMovesTheDevice_UntilThePlay(string next)
    {
        var slow = new TaskCompletionSource();
        _device.SetupScriptAsync(default!, default).ReturnsForAnyArgs(slow.Task, Task.CompletedTask);
        var first = _coordinator.LoadAsync("1.mp4", "1.funscript", Ct);
        var second = next == "a video that waited" ? _coordinator.LoadAsync("2.mp4", "2.funscript", Ct) : Task.CompletedTask;
        if (next != "a video that waited") { slow.SetResult(); await first; await _coordinator.PlayAsync(); }
        _device.ClearReceivedCalls();
        await _coordinator.EmergencyStopAsync();
        slow.TrySetResult();
        await first;
        await second;
        if (next == "another video") await _coordinator.LoadAsync("3.mp4", "3.funscript", Ct);
        else if (next == "stop") await _coordinator.StopAsync();
        else if (next == "pause") await _coordinator.PauseAsync();
        await Task.Delay(30, Ct);
        Assert.Equal(0, Moves);

        await _coordinator.PlayAsync();
        await _coordinator.StopAsync();
        await Task.Delay(30, Ct);
        Assert.Equal(1, Moves); // as always
    }

    /// <summary>A slow share: the tick of the app waits for the place of the video, and a long stroke goes on meanwhile.</summary>
    [Fact]
    public async Task AnEmergencyStop_DoesNotWaitForTheVideo()
    {
        using var asked = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        _device.IsStreamingMode.Returns(true);
        await _coordinator.LoadAsync("1.mp4", "1.funscript", Ct);
        _player.State.Returns(PlaybackState.Playing);
        _player.PositionMs.Returns(_ =>
        {
            asked.Set();
            goOn.Wait(3000);
            return 100L;
        });
        await _coordinator.PlayAsync();
        Assert.True(asked.Wait(5000, Ct));
        var stop = Task.Run(_coordinator.EmergencyStopAsync, Ct);
        await Task.Delay(300, Ct);
        var isSent = _device.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IDeviceBackend.EmergencyStopAsync));
        goOn.Set();
        await stop;
        Assert.True(isSent);
        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
    }

    /// <summary>The internet is slow: the first video stood still for half a minute, and the next one waited for that too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AScriptThatIsSlowToArrive_HoldsUpNoVideo(bool anotherVideo)
    {
        typeof(PlaybackCoordinator).GetProperty("SetUpInLoadLimit", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.SetValue(_coordinator, anotherVideo ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(100));
        var setups = 0;
        _device.SetupScriptAsync(default!, default).ReturnsForAnyArgs(call =>
            Interlocked.Increment(ref setups) == 1 ? Task.Delay(20_000, call.Arg<CancellationToken>()) : Task.CompletedTask);
        var first = _coordinator.LoadAsync("1.mp4", "1.funscript", Ct);
        if (anotherVideo) await _coordinator.LoadAsync("2.mp4", "2.funscript", Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await first.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await _coordinator.PlayAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await _player.Received().PlayAsync();
        for (var i = 0; i < 300 && !_device.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IDeviceBackend.StartPlaybackAsync)); i++) await Task.Delay(10, Ct);
        await _device.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        Assert.False(_coordinator.ScriptSetupFailed);
    }

    /// <summary>The move down waits a moment for the move before it; the user disconnects in that time.</summary>
    [Fact]
    public async Task ADisconnect_CancelsTheMoveDown_ThatStillWaits()
    {
        var earlier = new TaskCompletionSource();
        await _coordinator.LoadAsync("1.mp4", "1.funscript", Ct);
        await _coordinator.PlayAsync();
        _device.MovesAnsweredAsync().Returns(earlier.Task);
        _device.DisconnectAsync().Returns(_ => { _device.ConnectionState.Returns(DeviceConnectionState.Disconnected); return Task.CompletedTask; });
        await _coordinator.PauseAsync();
        await _coordinator.DisconnectDeviceAsync();
        _device.ClearReceivedCalls();
        earlier.SetResult();
        await Task.Delay(100, Ct);
        Assert.Equal(0, Moves);
    }

    /// <summary>The check came before the stop: the video and script before it went on, while the user saw the new one.</summary>
    [Fact]
    public void AMissingVideo_IsForThePlayer_WhichStopsTheOneBefore() =>
        Assert.True(new LoadMediaValidator().Validate(new LoadMediaCommand("/gone/1.mp4", null)).IsValid);
}
