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
        await Task.Delay(30, Ct); // nothing may move it
        Assert.Equal(0, Moves);

        await _coordinator.PlayAsync();
        await _coordinator.StopAsync();
        await Waits.Until(() => Moves >= 1, "the move down");
        await Task.Delay(30, Ct); // and only one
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
            goOn.Wait(30_000); // longer than the wait for the stop below
            return 100L;
        });
        await _coordinator.PlayAsync();
        Assert.True(asked.Wait(5000, Ct));
        var stop = Task.Run(_coordinator.EmergencyStopAsync, Ct);
        // Short: a stop that only waits a while for the video must fail here too.
        Waits.Block(() => Waits.Calls(_device, nameof(IDeviceBackend.EmergencyStopAsync)) > 0, "the emergency stop",
            deadline: TimeSpan.FromSeconds(1));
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
            Interlocked.Increment(ref setups) == 1 ? Task.Delay(20_000, call.Arg<CancellationToken>()) : Task.CompletedTask); // a slow upload
        var first = _coordinator.LoadAsync("1.mp4", "1.funscript", Ct);
        if (anotherVideo)
        {
            await Waits.Until(() => Volatile.Read(ref setups) == 1, "the upload of the first script");
            await _coordinator.LoadAsync("2.mp4", "2.funscript", Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }
        await first.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await _coordinator.PlayAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await _player.Received().PlayAsync();
        await Waits.Until(() => Waits.Calls(_device, nameof(IDeviceBackend.StartPlaybackAsync)) > 0, "the start of the device");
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
        await Task.Delay(100, Ct); // the move down must not come
        Assert.Equal(0, Moves);
    }

    /// <summary>The button for it: a pause alone does not move the device after an emergency stop.</summary>
    [Fact]
    public async Task PauseAndMoveDown_AlsoMovesAfterAnEmergencyStop()
    {
        await _coordinator.LoadAsync("1.mp4", "1.funscript", Ct);
        await _coordinator.EmergencyStopAsync();
        _device.ClearReceivedCalls();
        await _coordinator.PauseAndMoveDownAsync();
        await Waits.Until(() => Moves >= 1, "the move down");
        await Task.Delay(50, Ct); // and only one
        await _device.Received(1).SendPositionAsync(Arg.Is(0), Arg.Any<int>(), Arg.Any<CancellationToken>());

        await _coordinator.EmergencyStopAsync();
        _device.ClearReceivedCalls();
        await _coordinator.PauseAsync();
        await Task.Delay(50, Ct); // a pause alone moves nothing now
        await _device.DidNotReceiveWithAnyArgs().SendPositionAsync(default, default);
    }

    /// <summary>The lid of a laptop was closed: the video stopped, and the device played its script on, or began after the sleep.</summary>
    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("plays", 1)]
    [InlineData("opens", 1)]        // the app is still opening a video
    [InlineData("about to play", 1)] // Play waits for a slow drive
    public async Task Sleep_PausesWhatPlays_OrIsAboutTo(string what, int stops)
    {
        await _coordinator.LoadAsync("1.mp4", "1.funscript", Ct);
        var slow = new TaskCompletionSource();
        if (what == "about to play") _player.PlayAsync().Returns(slow.Task);
        var play = what is "plays" or "about to play" ? _coordinator.PlayAsync() : Task.CompletedTask;
        if (what == "plays") await play;
        _device.ClearReceivedCalls();
        var before = _coordinator.StopCount; // what opens a video or script looks at it before it plays
        var move = new TaskCompletionSource();
        _device.SendPositionAsync(default, default).ReturnsForAnyArgs(move.Task);

        var sleep = _coordinator.PauseForSleepAsync(isBusy: what == "opens");
        await Waits.Until(() => sleep.IsCompleted || Moves > 0, "the move down, or the end");
        await Task.Delay(50, Ct); // it must not end while that move is on its way
        Assert.Equal(stops == 0, sleep.IsCompleted); // it waits for the move down
        move.SetResult();
        await sleep;
        await _device.Received(stops).StopPlaybackAsync(Arg.Any<CancellationToken>());
        Assert.NotEqual(before, _coordinator.StopCount);
        slow.SetResult();
        await play;
        await _device.DidNotReceiveWithAnyArgs().StartPlaybackAsync(default, default);
    }

    /// <summary>The check came before the stop: the video and script before it went on, while the user saw the new one.</summary>
    [Fact]
    public void AMissingVideo_IsForThePlayer_WhichStopsTheOneBefore() =>
        Assert.True(new LoadMediaValidator().Validate(new LoadMediaCommand("/gone/1.mp4", null)).IsValid);
}
