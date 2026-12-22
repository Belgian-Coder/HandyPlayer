using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>A pattern lies over the video: every stop takes it away, and the video is as it was. One test per situation.</summary>
public class PatternOverVideoTests
{
    private const long Place = 600_000;
    private readonly IMediaPlayer _player = Substitute.For<IMediaPlayer>();
    private readonly IDeviceBackend _device = Substitute.For<IDeviceBackend>();
    private readonly PlaybackCoordinator _coordinator;
    private readonly FunscriptDocument _script = new() { Actions = [new(0, 0), new(1_200_000, 100)] };
    private readonly FunscriptDocument _pattern = new() { Actions = [new(0, 0), new(60_000, 100)] };
    private long _place;
    private bool _plays;

    public PatternOverVideoTests()
    {
        var parser = Substitute.For<IFunscriptParser>();
        parser.ParseFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_script);
        _coordinator = new PlaybackCoordinator(parser, NullLogger<PlaybackCoordinator>.Instance);
        _player.PositionMs.Returns(_ => _place);
        _player.DurationMs.Returns(1_200_000);
        _player.SeekAsync(Arg.Do<long>(ms => _place = ms)).Returns(Task.CompletedTask);
        _player.PlayAsync().Returns(_ => { _plays = true; return Task.CompletedTask; });
        _player.PauseAsync().Returns(_ => { _plays = false; return Task.CompletedTask; });
        _player.StopAsync().Returns(_ => { _plays = false; return Task.CompletedTask; }); // mpv goes back to its place at the next play
        _device.ConnectionState.Returns(DeviceConnectionState.Connected);
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_device);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task PlayTheVideoAsync()
    {
        await _coordinator.LoadAsync("video.mp4", "video.funscript", Ct);
        await _coordinator.PlayAsync();
        _place = Place;
    }

    private async Task PlayThePatternAsync(FunscriptDocument? pattern = null)
    {
        await _coordinator.LoadPatternAsync(pattern ?? _pattern, Ct);
        await _coordinator.PlayAsync(pattern ?? _pattern);
    }

    /// <summary>The video plays from its place, and the device its script from there.</summary>
    private async Task AssertPlayStartsTheVideoAsync(long place = Place)
    {
        Assert.False(_coordinator.IsPatternMode);
        Assert.Same(_script, _coordinator.CurrentScript);
        Assert.Equal(place, _coordinator.CurrentPositionMs);
        _device.ClearReceivedCalls();
        await _coordinator.PlayAsync();
        Assert.True(_plays);
        for (var i = 0; i < 100 && !_device.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IDeviceBackend.StartPlaybackAsync)); i++)
            await Task.Delay(10, Ct);
        Received.InOrder(() =>
        {
            _device.SetupScriptAsync(_script, Arg.Any<CancellationToken>());
            _device.StartPlaybackAsync(place, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task APattern_PausesTheVideo_AtItsPlace()
    {
        await PlayTheVideoAsync();
        await PlayThePatternAsync();
        Assert.False(_plays);
        Assert.Equal(Place, _place);
        Assert.Same(_pattern, _coordinator.CurrentScript);
        Assert.Equal(PlaybackState.Playing, _coordinator.State);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("emergency stop")]
    [InlineData("its end")]
    [InlineData("another pattern")]
    public async Task AfterAPattern_PlayStartsTheVideo_AtItsPlace(string how)
    {
        await PlayTheVideoAsync();
        await PlayThePatternAsync(how == "its end" ? new() { Actions = [new(0, 0), new(150, 100)] } : null);
        if (how == "another pattern")
        {
            await PlayThePatternAsync(new() { Actions = [new(0, 0), new(5000, 100)] });
            await _coordinator.StopAsync();
        }
        else if (how == "stop") await _coordinator.StopAsync();
        else if (how == "emergency stop") await _coordinator.EmergencyStopAsync();
        for (var i = 0; i < 300 && _coordinator.State != PlaybackState.Stopped; i++) await Task.Delay(10, Ct);
        await AssertPlayStartsTheVideoAsync();
    }

    [Fact]
    public async Task ASecondStop_BringsTheVideoToItsStart()
    {
        await PlayTheVideoAsync();
        await PlayThePatternAsync();
        await _coordinator.StopAsync();
        Assert.Equal(Place, _place);
        await _coordinator.StopAsync();
        Assert.Equal(0, _place);
    }

    [Fact]
    public async Task AfterAPauseOfThePattern_PlayGoesOnWithThePattern()
    {
        await PlayTheVideoAsync();
        await PlayThePatternAsync();
        await _coordinator.PauseAsync();
        await _coordinator.PlayAsync();
        Assert.Same(_pattern, _coordinator.CurrentScript);
        Assert.False(_plays);
    }

    [Fact]
    public async Task ASeekInThePattern_DoesNotMoveTheVideo()
    {
        await PlayTheVideoAsync();
        await PlayThePatternAsync();
        await _coordinator.SeekAsync(30_000);
        Assert.InRange(_coordinator.CurrentPositionMs, 30_000, 35_000);
        Assert.Equal(Place, _place);
        await _coordinator.StopAsync();
        await AssertPlayStartsTheVideoAsync();
    }

    [Fact]
    public async Task ASeekAfterThePattern_MovesTheVideo()
    {
        await PlayTheVideoAsync();
        await PlayThePatternAsync();
        await _coordinator.StopAsync();
        await _coordinator.SeekAsync(700_000);
        await AssertPlayStartsTheVideoAsync(700_000);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("emergency stop")]
    public async Task AStop_WhileTheDeviceTakesThePattern_LeavesIt(string how)
    {
        await PlayTheVideoAsync();
        var taking = new TaskCompletionSource();
        _device.SetupScriptAsync(_pattern, Arg.Any<CancellationToken>()).Returns(taking.Task);
        var pattern = PlayThePatternAsync();
        await (how == "stop" ? _coordinator.StopAsync() : _coordinator.EmergencyStopAsync());
        taking.SetResult();
        await pattern;
        Assert.NotEqual(PlaybackState.Playing, _coordinator.State);
        await AssertPlayStartsTheVideoAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStopOrAVideo_BeforeThePatternIsThere_Wins(bool isVideo)
    {
        await PlayTheVideoAsync();
        var stopping = new TaskCompletionSource();
        _device.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(stopping.Task);
        var pattern = PlayThePatternAsync();
        var next = isVideo ? _coordinator.LoadAsync("other.mp4", "other.funscript", Ct) : _coordinator.StopAsync();
        stopping.SetResult();
        await pattern;
        await next;
        Assert.False(_coordinator.IsPatternMode);
        Assert.Same(_script, _coordinator.CurrentScript);
        Assert.NotEqual(PlaybackState.Playing, _coordinator.State);
        Assert.False(_plays);
    }

    [Fact]
    public async Task AnotherVideo_EndsThePattern()
    {
        await PlayTheVideoAsync();
        await PlayThePatternAsync();
        await _coordinator.LoadAsync("other.mp4", "other.funscript", Ct);
        _place = 0;
        Assert.False(_coordinator.IsPatternMode);
        Assert.Same(_script, _coordinator.CurrentScript);
        await _coordinator.PlayAsync();
        Assert.True(_plays);
    }

    [Fact]
    public async Task WithoutAVideo_NothingIsLeft()
    {
        var coordinator = new PlaybackCoordinator(Substitute.For<IFunscriptParser>(), NullLogger<PlaybackCoordinator>.Instance);
        coordinator.SetDeviceBackend(_device);
        await coordinator.LoadPatternAsync(_pattern, Ct);
        await coordinator.PlayAsync(_pattern);
        Assert.Equal(PlaybackState.Playing, coordinator.State);
        await coordinator.StopAsync();
        Assert.Null(coordinator.CurrentScript);
        await coordinator.PlayAsync();
        Assert.Equal(PlaybackState.Stopped, coordinator.State);
    }

    [Fact]
    public async Task AfterThePattern_TheVideoHasItsOwnSpeedAgain()
    {
        await PlayTheVideoAsync();
        _coordinator.PlaybackRate = 1.5;
        _device.ClearReceivedCalls();
        await PlayThePatternAsync();
        await _device.Received(1).SetPlaybackRateAsync(1);
        await _coordinator.StopAsync();
        await AssertPlayStartsTheVideoAsync();
        await _device.Received(1).SetPlaybackRateAsync(1.5);
    }
}
