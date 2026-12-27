using HandyPlaylistPlayer.Core.Features.Playback.PlayPause;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class PlaybackCoordinatorTests
{
    private readonly IFunscriptParser _parser = Substitute.For<IFunscriptParser>();
    private readonly ILogger<PlaybackCoordinator> _logger = Substitute.For<ILogger<PlaybackCoordinator>>();
    private readonly IMediaPlayer _player = Substitute.For<IMediaPlayer>();
    private readonly IDeviceBackend _backend = Substitute.For<IDeviceBackend>();
    private readonly PlaybackCoordinator _coordinator;

    public PlaybackCoordinatorTests()
    {
        _coordinator = new PlaybackCoordinator(_parser, _logger);
        _backend.Name.Returns("Handy API");
        _backend.ConnectionState.Returns(DeviceConnectionState.Connected);
    }

    [Fact]
    public void OnlyANewOffset_IsSentSoon()
    {
        _coordinator.SetDeviceBackend(_backend);
        _coordinator.TransformSettings = new TransformSettings { OffsetMs = 50 };
        _coordinator.TransformSettings = new TransformSettings { OffsetMs = 50, RangeMax = 80 };
        _backend.Received(1).ResyncSoon();
    }

    [Fact]
    public void InitialState_IsStopped()
    {
        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
    }

    [Fact]
    public void SetMediaPlayer_SubscribesToEvents()
    {
        _coordinator.SetMediaPlayer(_player);
        Assert.Equal(0, _coordinator.CurrentPositionMs);
    }

    [Fact]
    public void SetDeviceBackend_SetsHsspModeForHandyApi()
    {
        _coordinator.SetDeviceBackend(_backend);
        Assert.False(_coordinator.IsStreamingMode);
    }

    [Fact]
    public void SetDeviceBackend_SetsStreamingModeForIntiface()
    {
        var intifaceBackend = Substitute.For<IDeviceBackend>();
        intifaceBackend.Name.Returns("Intiface Central");
        intifaceBackend.IsStreamingMode.Returns(true);

        _coordinator.SetDeviceBackend(intifaceBackend);
        Assert.True(_coordinator.IsStreamingMode);
    }

    [Fact]
    public async Task LoadAsync_ThrowsWhenNoMediaPlayer()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _coordinator.LoadAsync("video.mp4", null));
    }

    [Fact]
    public async Task LoadAsync_LoadsVideoAndScript()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);

        var script = new FunscriptDocument
        {
            Actions = [new FunscriptAction(0, 0), new FunscriptAction(1000, 100)]
        };
        _parser.ParseFileAsync("script.funscript", Arg.Any<CancellationToken>()).Returns(script);

        await _coordinator.LoadAsync("video.mp4", "script.funscript");

        await _player.Received(1).LoadAsync("video.mp4");
        await _backend.Received(1).SetupScriptAsync(script, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoadAsync_NoScript_SkipsSetup()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);

        await _coordinator.LoadAsync("video.mp4", null);

        await _player.Received(1).LoadAsync("video.mp4");
        await _backend.DidNotReceive().SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlayAsync_SetsStatePlaying()
    {
        _coordinator.SetMediaPlayer(_player);

        PlaybackState? fired = null;
        _coordinator.PlaybackStateChanged += (_, s) => fired = s;

        await _coordinator.PlayAsync();

        Assert.Equal(PlaybackState.Playing, _coordinator.State);
        Assert.Equal(PlaybackState.Playing, fired);
    }

    [Fact]
    public async Task PauseAsync_SetsStatePaused()
    {
        _coordinator.SetMediaPlayer(_player);
        await _coordinator.PlayAsync();

        await _coordinator.PauseAsync();

        Assert.Equal(PlaybackState.Paused, _coordinator.State);
    }

    [Fact]
    public async Task StopAsync_SetsStateStopped()
    {
        _coordinator.SetMediaPlayer(_player);
        await _coordinator.PlayAsync();

        await _coordinator.StopAsync();

        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
    }

    [Fact]
    public async Task SeekAsync_CallsMediaPlayerSeek()
    {
        _coordinator.SetMediaPlayer(_player);

        await _coordinator.SeekAsync(5000);

        await _player.Received(1).SeekAsync(5000);
    }

    [Fact]
    public async Task ConnectDeviceAsync_ThrowsWhenNoBackend()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _coordinator.ConnectDeviceAsync());
    }

    [Fact]
    public async Task ConnectDeviceAsync_CallsBackend()
    {
        _coordinator.SetDeviceBackend(_backend);

        await _coordinator.ConnectDeviceAsync();

        await _backend.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void TransformSettings_CanBeSetAndRead()
    {
        var settings = new TransformSettings { RangeMin = 10, RangeMax = 90 };
        _coordinator.TransformSettings = settings;

        Assert.Equal(10, _coordinator.TransformSettings.RangeMin);
        Assert.Equal(90, _coordinator.TransformSettings.RangeMax);
    }

    [Fact]
    public void DeviceState_ReturnsDisconnectedWhenNoBackend()
    {
        Assert.Equal(DeviceConnectionState.Disconnected, _coordinator.DeviceState);
    }

    [Fact]
    public async Task PlayAsync_WithHsspBackendAndScript_StartsPlayback()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        _player.PositionMs.Returns(500L);

        var script = new FunscriptDocument
        {
            Actions = [new FunscriptAction(0, 0)]
        };
        _parser.ParseFileAsync("s.funscript", Arg.Any<CancellationToken>()).Returns(script);
        await _coordinator.LoadAsync("v.mp4", "s.funscript");

        await _coordinator.PlayAsync();

        await _backend.Received(1).StartPlaybackAsync(500L);
    }

    /// <summary>
    /// Until the device answered the stop, the player still said "playing": Play counted as one more Pause.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Play_JustAfterPauseOrStop_Plays_AfterTheDeviceTookTheStop(bool stop)
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        var answer = new TaskCompletionSource();
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(answer.Task);
        var starts = () => _backend.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IDeviceBackend.StartPlaybackAsync));
        var before = starts();

        var stopping = stop ? _coordinator.StopAsync() : _coordinator.PauseAsync();
        var running = _coordinator.State is PlaybackState.Playing or PlaybackState.Buffering; // as the play button asks
        var playing = new PlayPauseHandler(_coordinator).HandleAsync(new PlayPauseCommand(running), TestContext.Current.CancellationToken);

        Assert.False(running);
        Assert.Equal(before, starts()); // not before the stop: the server could take that one last
        answer.SetResult();
        await stopping;
        await playing;
        Assert.Equal(before + 1, starts());
        Assert.Equal(PlaybackState.Playing, _coordinator.State);
    }

    /// <summary>The time on screen must not wait for the pause's answer.</summary>
    [Fact]
    public async Task Seek_JustAfterPause_DoesNotWaitForTheDevice()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        var answer = new TaskCompletionSource();
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(answer.Task);
        var pausing = _coordinator.PauseAsync();

        var seeking = _coordinator.SeekAsync(1000);

        Assert.True(seeking.IsCompleted);
        answer.SetResult();
        await pausing;
    }

    /// <summary>The computer must not sleep while the stop of a pause is still on its way.</summary>
    [Fact]
    public async Task PauseForSleep_WaitsForAStopThatIsStillOnItsWay()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        var answer = new TaskCompletionSource();
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(answer.Task);
        var pausing = _coordinator.PauseAsync();

        var sleeping = _coordinator.PauseForSleepAsync(isBusy: false);

        Assert.False(sleeping.IsCompleted);
        answer.SetResult();
        await pausing;
        await sleeping;
    }

    [Fact]
    public async Task StopAsync_StopsDevicePlayback()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);

        var script = new FunscriptDocument
        {
            Actions = [new FunscriptAction(0, 0)]
        };
        _parser.ParseFileAsync("s.funscript", Arg.Any<CancellationToken>()).Returns(script);
        await _coordinator.LoadAsync("v.mp4", "s.funscript");
        await _coordinator.PlayAsync();
        await _coordinator.StopAsync();

        await _backend.Received().StopPlaybackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StopAsync_StopsTheDevice_WhileTheVideoStillSeeksToTheStart()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();
        _player.SeekAsync(0).Returns(new TaskCompletionSource().Task);

        await _coordinator.StopAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await _backend.Received().StopPlaybackAsync(Arg.Any<CancellationToken>());
        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
    }

    /// <summary>The Play that failed took back the emergency stop, and the next pause or stop moved the device down.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAnEmergencyStop_APlayThatFails_LeavesTheDeviceWhereItIs(bool stops)
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.EmergencyStopAsync();
        _player.PlayAsync().Returns(Task.FromException(new IOException("the drive is gone")));
        await Assert.ThrowsAsync<IOException>(() => _coordinator.PlayAsync());

        await (stops ? _coordinator.StopAsync() : _coordinator.PauseAsync());
        await _coordinator.PauseForSleepAsync(isBusy: false);

        await _backend.DidNotReceiveWithAnyArgs().SendPositionAsync(default, default, default);
    }

    /// <summary>On a network folder that hangs, the video does not pause, and the device went on until it did.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APauseOrStop_StopsTheDevice_BeforeTheVideoAnswers(bool stops)
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.PlayAsync();
        var video = new TaskCompletionSource();
        _player.PauseAsync().Returns(video.Task);

        var pause = stops ? _coordinator.StopAsync() : _coordinator.PauseAsync();

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
        Assert.False(pause.IsCompleted);
        video.SetResult();
        await pause;
        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>()); // once is enough
    }

    /// <summary>A script on a slow disk was read on the caller's thread: no events and no Emergency Stop until it was done.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASlowScriptFile_DoesNotHoldTheCaller_AndTheNewerVideoWins(bool isPrepared)
    {
        var cancel = TestContext.Current.CancellationToken;
        var older = new FunscriptDocument { Actions = [new(0, 0)] };
        var newer = new FunscriptDocument { Actions = [new(0, 100)] };
        using var disk = new ManualResetEventSlim();
        _parser.ParseFileAsync("slow", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            disk.Wait(TimeSpan.FromSeconds(30)); // as a read that does not return
            return Task.FromResult(older);
        });
        _parser.ParseFileAsync("new", Arg.Any<CancellationToken>()).Returns(newer);
        _coordinator.SetMediaPlayer(_player);

        try
        {
            var call = Task.Factory.StartNew(() => isPrepared ? _coordinator.PrepareNextAsync("slow", cancel)
                : _coordinator.LoadAsync("old.mp4", "slow", cancel), cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var slow = await call.WaitAsync(TimeSpan.FromSeconds(10), cancel);
            await _coordinator.LoadAsync("new.mp4", "new", cancel).WaitAsync(TimeSpan.FromSeconds(10), cancel);
            disk.Set();
            await slow;

            Assert.Same(newer, _coordinator.CurrentScript);
        }
        finally { disk.Set(); }
    }

    [Fact]
    public async Task EmergencyStop_MediaPlayerThrows_StillStopsDevice()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        _player.StopAsync().Returns(Task.FromException(new IOException("mpv gone")));

        await _coordinator.EmergencyStopAsync();

        await _backend.Received(1).EmergencyStopAsync();
        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
    }

    [Fact]
    public async Task EmergencyStop_StopsDeviceBeforeMediaPlayer()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);

        await _coordinator.EmergencyStopAsync();

        Received.InOrder(() =>
        {
            _backend.EmergencyStopAsync();
            _player.StopAsync();
        });
    }

    [Theory]
    [InlineData(DeviceConnectionState.Connecting)]
    [InlineData(DeviceConnectionState.Error)]
    public async Task EmergencyStop_DeviceNotFullyConnected_StillAttemptsStop(DeviceConnectionState state)
    {
        _coordinator.SetDeviceBackend(_backend);
        _backend.ConnectionState.Returns(state);

        await _coordinator.EmergencyStopAsync();

        await _backend.Received(1).EmergencyStopAsync();
    }

    private async Task LoadScriptAsync()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        var script = new FunscriptDocument { Actions = [new FunscriptAction(0, 0), new FunscriptAction(60_000, 100)] };
        _parser.ParseFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(script);
        await _coordinator.LoadAsync("video.mp4", "video.funscript");
        _backend.ClearReceivedCalls();
    }

    private void RaiseConnection(DeviceConnectionState state)
    {
        _backend.ConnectionState.Returns(state);
        _backend.ConnectionStateChanged += Raise.Event<EventHandler<DeviceConnectionState>>(_backend, state);
    }

    [Theory]
    [InlineData(DeviceConnectionState.Connecting)]
    [InlineData(DeviceConnectionState.Error)]
    public async Task PauseAndStop_WhileTheConnectionIsLost_StillStopTheDevice(DeviceConnectionState state)
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        RaiseConnection(state);

        await _coordinator.PauseAsync();
        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());

        await _coordinator.StopAsync();
        await _backend.Received(2).StopPlaybackAsync(Arg.Any<CancellationToken>());
        await _backend.DidNotReceive().SendPositionAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EndOfVideo_WhileTheConnectionIsLost_StopsTheDevice_AndAReconnectDoesNotStartIt()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        _backend.ClearReceivedCalls();

        _player.MediaEnded += Raise.Event<EventHandler>(_player, EventArgs.Empty);
        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());

        RaiseConnection(DeviceConnectionState.Connected);
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("disconnect", 0)]
    [InlineData("pause", 0)]
    [InlineData("other video", 0)]
    [InlineData("pause and play", 1)]
    public async Task DuringTheScriptSetupOfAReconnect_TheLastActionWins(string action, int starts)
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        _backend.ClearReceivedCalls();
        var setup = new TaskCompletionSource();
        _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>())
            .Returns(c => setup.Task.WaitAsync(c.Arg<CancellationToken>()));
        RaiseConnection(DeviceConnectionState.Connected); // the setup now hangs on a slow network

        if (action == "disconnect")
        {
            await _coordinator.DisconnectDeviceAsync();
            _backend.ConnectionState.Returns(DeviceConnectionState.Disconnected);
        }
        else if (action == "other video") await _coordinator.LoadAsync("other.mp4", null);
        else await _coordinator.PauseAsync();
        if (action == "pause and play") await _coordinator.PlayAsync();
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()); // no script yet
        setup.SetResult();
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.StartPlaybackAsync)) >= starts, "the start of the device");
        await Task.Delay(50, TestContext.Current.CancellationToken); // no start, or no further one, may follow

        await _backend.Received(starts).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reconnect_WhileAVideoWithoutScriptPlays_StopsTheOldScript()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        await _coordinator.LoadAsync("other.mp4", null);
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();

        RaiseConnection(DeviceConnectionState.Connected);

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("setup")]
    [InlineData("start")]
    public async Task Reconnect_WhenTheFirstTryFails_TriesAgain(string failing)
    {
        await LoadScriptAsync();
        _coordinator.SyncRetryDelay = TimeSpan.FromMilliseconds(1);
        await _coordinator.PlayAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        _backend.ClearReceivedCalls();
        var refused = Task.FromException(new HttpRequestException("busy"));
        if (failing == "setup")
            _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>()).Returns(refused, Task.CompletedTask);
        else
            _backend.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(refused, Task.CompletedTask);

        RaiseConnection(DeviceConnectionState.Connected);
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.StartPlaybackAsync)) >= (failing == "start" ? 2 : 1) && Waits.Calls(_backend, nameof(IDeviceBackend.SetupScriptAsync)) >= 2, "the second try");
        await Task.Delay(200, TestContext.Current.CancellationToken); // and no third one

        await _backend.Received(2).SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>());
        await _backend.Received(failing == "start" ? 2 : 1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Play_ThatTheDeviceRefuses_IsTriedAgainInTheBackground()
    {
        await LoadScriptAsync();
        _coordinator.SyncRetryDelay = TimeSpan.FromMilliseconds(1);
        _backend.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new HttpRequestException("busy")), Task.CompletedTask);

        await _coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.StartPlaybackAsync)) >= 2, "the second start");
        await Task.Delay(200, TestContext.Current.CancellationToken); // and no third one

        Assert.Equal(PlaybackState.Playing, _coordinator.State);
        await _backend.Received(2).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScriptThatTheDeviceDoesNotTake_IsReported_UntilItWorks()
    {
        await LoadScriptAsync();
        var reports = new List<bool>();
        _coordinator.ScriptSetupFailedChanged += (_, _) => { lock (reports) reports.Add(_coordinator.ScriptSetupFailed); };
        _coordinator.SyncRetryDelay = TimeSpan.FromMilliseconds(20);
        var tries = 0;
        _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++tries < 3 ? Task.FromException(new HttpRequestException("no internet")) : Task.CompletedTask);

        RaiseConnection(DeviceConnectionState.Connected);
        await Waits.Until(() => reports.Count >= 2, "both reports");
        await Task.Delay(500, TestContext.Current.CancellationToken); // and nothing is reported after them

        Assert.Equal([true, false], reports);
    }

    /// <summary>The device took the script and refused to play it: nothing moved, and nothing said why.</summary>
    [Fact]
    public async Task AStartThatTheDeviceRefuses_IsReported_UntilItWorks()
    {
        await LoadScriptAsync();
        RaiseConnection(DeviceConnectionState.Connected);
        var reports = new List<bool>();
        _coordinator.ScriptSetupFailedChanged += (_, _) => { lock (reports) reports.Add(_coordinator.ScriptSetupFailed); };
        _coordinator.SyncRetryDelay = TimeSpan.FromMilliseconds(20);
        var tries = 0;
        bool Reported(int count) { lock (reports) return reports.Count >= count; }
        _backend.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++tries < 5 ? Task.FromException(new HttpRequestException("refused")) : Task.CompletedTask);

        await _coordinator.PlayAsync();
        // Waits for the state: a loaded build machine takes longer for the retries than a quiet one.
        await Waits.Until(() => Reported(2), "the report that it works");
        await Task.Delay(100, TestContext.Current.CancellationToken); // no sixth try after the one that worked

        Assert.Equal(5, tries);
        Assert.Equal([true, false], reports);

        tries = -100;
        reports.Clear();
        await _coordinator.StopAsync();
        await _coordinator.PlayAsync();
        await Waits.Until(() => Reported(1), "the report of the refused start");
        await _coordinator.StopAsync(); // nothing is tried any more, so nothing says so
        Assert.Equal([true, false], reports);
    }

    /// <summary>Play after the video was taken from the queue brought it back, and the device followed its script.</summary>
    [Fact]
    public async Task Play_AfterTheVideoWasForgotten_StartsNothing()
    {
        await LoadScriptAsync();
        RaiseConnection(DeviceConnectionState.Connected);
        _coordinator.ForgetVideo();

        await _coordinator.PlayAsync();

        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        Assert.NotEqual(PlaybackState.Playing, _coordinator.State);
    }

    /// <summary>The script of a removed video still went to the script server at the next connect.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Connect_AfterTheVideoWasForgotten_DoesNotSendItsScript(bool byItself)
    {
        _backend.ConnectionState.Returns(DeviceConnectionState.Disconnected);
        await LoadScriptAsync();
        _coordinator.ForgetVideo();

        if (byItself) RaiseConnection(DeviceConnectionState.Connected);
        else
        {
            _backend.ConnectAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                _backend.ConnectionState.Returns(DeviceConnectionState.Connected);
                return Task.FromResult(true);
            });
            await _coordinator.ConnectDeviceAsync();
        }
        await _coordinator.PlayAsync(); // waits for nothing: the video is gone

        Assert.Null(_coordinator.CurrentScript);
        await _backend.DidNotReceive().SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>());

        var pattern = new FunscriptDocument { Actions = [new(0, 0), new(60_000, 100)] };
        await _coordinator.LoadPatternAsync(pattern); // a pattern still works
        Assert.Same(pattern, _coordinator.CurrentScript);
        await _backend.Received().SetupScriptAsync(pattern, Arg.Any<CancellationToken>());
    }

    /// <summary>Removed while it still opens, and the next video opens later: neither may send the removed script.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForgottenScript_IsNotSent_WhileAVideoOpens(bool removedWhileItOpens)
    {
        if (!removedWhileItOpens)
        {
            await LoadScriptAsync();
            _coordinator.ForgetVideo();
        }
        else
        {
            _coordinator.SetMediaPlayer(_player);
            _coordinator.SetDeviceBackend(_backend);
            _parser.ParseFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new FunscriptDocument { Actions = [new(0, 0), new(60_000, 100)] });
        }
        var opening = new TaskCompletionSource();
        // Held where it has a moment: in the file, or before that in the stop of the video before.
        if (removedWhileItOpens) _player.LoadAsync("next.mp4").Returns(opening.Task);
        else _player.PauseAsync().Returns(opening.Task);
        var load = _coordinator.LoadAsync("next.mp4", removedWhileItOpens ? "video.funscript" : null);
        if (removedWhileItOpens) _coordinator.ForgetVideo();
        else
        {
            Assert.Null(_coordinator.CurrentScript); // the removed one does not come back while the next one opens
            RaiseConnection(DeviceConnectionState.Connected);
        }
        opening.SetResult();
        await load;

        Assert.Null(_coordinator.CurrentScript);
        await _backend.DidNotReceive().SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Disconnect_WhilePlayWaitsForTheScript_DoesNotStartTheDevice()
    {
        await LoadScriptAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>())
            .Returns(c => Task.Delay(Timeout.Infinite, c.Arg<CancellationToken>())); // the setup never ends: this is the slow network
        RaiseConnection(DeviceConnectionState.Connected);
        await _coordinator.PlayAsync(); // waits for the setup in the background
        var stopping = new TaskCompletionSource();
        _backend.DisconnectAsync().Returns(stopping.Task);

        var disconnect = _coordinator.DisconnectDeviceAsync();
        await Task.Delay(100, TestContext.Current.CancellationToken); // still "connected" while the stop is on its way, and time for a start that must not come
        stopping.SetResult();
        await disconnect;

        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EndOfVideo_WhileTheDeviceIsBeingStarted_StopsItAgain()
    {
        await LoadScriptAsync();
        var start = new TaskCompletionSource();
        _backend.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(start.Task);
        var play = _coordinator.PlayAsync();
        _player.MediaEnded += Raise.Event<EventHandler>(_player, EventArgs.Empty);
        _backend.ClearReceivedCalls();

        start.SetResult(); // the play reaches the device after the stop of the end
        await play;

        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reconnect_WhilePlayIsStarting_StartsTheDevice()
    {
        await LoadScriptAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        _backend.ClearReceivedCalls();
        // The connection is back right after Play found the device not ready.
        _logger.When(l => l.Log(LogLevel.Warning, Arg.Any<EventId>(), Arg.Any<Arg.AnyType>(), Arg.Any<Exception?>(),
            Arg.Any<Func<Arg.AnyType, Exception?, string>>())).Do(_ => RaiseConnection(DeviceConnectionState.Connected));

        await _coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.StartPlaybackAsync)) >= 1, "the start of the device");

        Assert.Contains(_backend.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(IDeviceBackend.StartPlaybackAsync));
    }

    [Fact]
    public async Task Disconnect_JustBeforeTheStreamStarts_KeepsTheDeviceStill()
    {
        _backend.IsStreamingMode.Returns(true);
        await LoadScriptAsync();
        _player.State.Returns(PlaybackState.Playing); // the stream only sends while the video plays
        _logger.When(l => l.Log(LogLevel.Information, Arg.Any<EventId>(),
            Arg.Is<Arg.AnyType>((object o) => o.ToString()!.StartsWith("Starting streaming tick engine")), Arg.Any<Exception?>(),
            Arg.Any<Func<Arg.AnyType, Exception?, string>>())).Do(_ =>
        {
            _coordinator.DisconnectDeviceAsync().GetAwaiter().GetResult();
            _backend.ConnectionState.Returns(DeviceConnectionState.Disconnected);
        });

        await _coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.DisconnectAsync)) >= 1, "the disconnect");
        await Task.Delay(100, TestContext.Current.CancellationToken); // time for a move of the stream, which must not come

        await _backend.Received(1).DisconnectAsync();
        await _backend.DidNotReceive().SendPositionAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseAndStop_OfAStreamedDevice_MoveItDownBeforeTheVideoPlayerAnswers(bool stop)
    {
        _backend.IsStreamingMode.Returns(true);
        await LoadScriptAsync();
        _backend.ClearReceivedCalls();
        var hangs = new TaskCompletionSource();
        _player.PauseAsync().Returns(hangs.Task);

        var done = stop ? _coordinator.StopAsync() : _coordinator.PauseAsync();
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.SendPositionAsync)) >= 1, "the move down");
        Assert.False(done.IsCompleted);

        hangs.SetResult();
        await done;
        await _backend.Received(1).SendPositionAsync(Arg.Is(0), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Play_WhileTheScriptIsSetUp_LeavesTheStartToANewerSync()
    {
        await LoadScriptAsync();
        _backend.ClearReceivedCalls();
        var second = new TaskCompletionSource();
        var setups = 0;
        _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>()).Returns(ci =>
            Interlocked.Increment(ref setups) == 1 ? Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>()) : second.Task); // the first setup never ends
        RaiseConnection(DeviceConnectionState.Connected);
        await _coordinator.PlayAsync();
        RaiseConnection(DeviceConnectionState.Connected); // cancels the first sync
        await Waits.Until(() => setups >= 2, "the second setup");
        await Task.Delay(100, TestContext.Current.CancellationToken); // the device must not start before that setup is done
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        second.SetResult();
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.StartPlaybackAsync)) >= 1, "the start of the device");
        await Task.Delay(100, TestContext.Current.CancellationToken); // and only one

        Assert.Equal(2, setups);
        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    private async Task PlayWithScriptAsync()
    {
        _parser.ParseFileAsync("script.funscript").Returns(new FunscriptDocument { Actions = [new(0, 0), new(60_000, 100)] });
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.LoadAsync("video.mp4", "script.funscript");
        await _coordinator.PlayAsync();
        Assert.Equal(PlaybackState.Playing, _coordinator.State);
        _backend.ClearReceivedCalls();
    }

    private void RaiseVideo(PlaybackState state) =>
        _player.StateChanged += Raise.EventWith(_player, new PlaybackStateChangedEventArgs(state));

    /// <summary>In HSSP the device plays by itself: it went on while a slow network folder kept the video waiting.</summary>
    [Fact]
    public async Task AVideoThatWaitsForData_StopsTheDevice_UntilItGoesOn()
    {
        await PlayWithScriptAsync();
        _player.PositionMs.Returns(20_000);

        RaiseVideo(PlaybackState.Buffering);
        Assert.Equal(PlaybackState.Buffering, _coordinator.State);
        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());

        RaiseVideo(PlaybackState.Playing);
        Assert.Equal(PlaybackState.Playing, _coordinator.State);
        await _backend.Received(1).StartPlaybackAsync(20_000, Arg.Any<CancellationToken>());
    }

    /// <summary>The slow start of an older play took the place of the newer one, and then nothing started the device.</summary>
    [Fact]
    public async Task AVideoThatWaitsForData_StartsTheDevice_WhenAnOlderStartArrivesLate()
    {
        await PlayWithScriptAsync();
        await _coordinator.PauseAsync();
        var slow = new TaskCompletionSource();
        _backend.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(slow.Task, Task.CompletedTask);
        var older = _coordinator.PlayAsync();
        await _coordinator.PauseAsync();
        RaiseVideo(PlaybackState.Buffering);
        var newer = _coordinator.PlayAsync();
        RaiseVideo(PlaybackState.Buffering);
        slow.SetResult();
        await Task.WhenAll(older, newer);
        _backend.ClearReceivedCalls();

        RaiseVideo(PlaybackState.Playing);

        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The device was started again before the stop, and then stood still beside a video that played.</summary>
    [Fact]
    public async Task AVideoThatGoesOn_JustWhenTheDeviceIsStoppedForIt_EndsWithAStart()
    {
        await PlayWithScriptAsync();
        await _coordinator.PauseAsync();
        var slow = new TaskCompletionSource();
        var calls = new List<string>();
        _backend.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            calls.Add("start");
            return calls.Count == 1 ? slow.Task : Task.CompletedTask;
        });
        var play = _coordinator.PlayAsync();
        var goesOn = true;
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (!slow.Task.IsCompleted) return Task.CompletedTask; // the first stop, when the video begins to wait
            if (goesOn) { goesOn = false; RaiseVideo(PlaybackState.Playing); }
            calls.Add("stop");
            return Task.CompletedTask;
        });
        RaiseVideo(PlaybackState.Buffering);

        slow.SetResult();
        await play;

        Assert.Equal(["start", "stop", "start"], calls);
    }

    [Fact]
    public async Task AVideoThatWaitsForData_AfterASeek_StartsTheDeviceWhenItGoesOn()
    {
        await PlayWithScriptAsync();
        var video = new TaskCompletionSource();
        _player.SeekAsync(20_000).Returns(video.Task);
        var seek = _coordinator.SeekAsync(20_000);
        RaiseVideo(PlaybackState.Buffering);
        _player.PositionMs.Returns(20_000);
        video.SetResult();
        await seek;
        Assert.Equal(PlaybackState.Buffering, _coordinator.State);
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        RaiseVideo(PlaybackState.Playing);
        await _backend.Received(1).StartPlaybackAsync(20_000, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AVideoThatWaitsForData_AndIsPaused_DoesNotStartTheDevice()
    {
        await PlayWithScriptAsync();
        RaiseVideo(PlaybackState.Buffering);
        await _coordinator.PauseAsync();

        RaiseVideo(PlaybackState.Playing); // mpv reports late
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        Assert.Equal(PlaybackState.Paused, _coordinator.State);
    }

    [Fact]
    public async Task AVideoThatBreaksOff_StopsTheDevice_AndIsNotSeenAsWatched()
    {
        await PlayWithScriptAsync();
        var (ended, reason) = (false, "");
        _coordinator.MediaEnded += (_, _) => ended = true;
        _coordinator.MediaFailed += (_, text) => reason = text;

        _player.MediaFailed += Raise.Event<EventHandler<string>>(_player, "loading failed");

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
        Assert.Equal("loading failed", reason);
        Assert.False(ended);
    }

    /// <summary>When mpv refuses the seek, the video goes on where it was, and so must the device.</summary>
    [Fact]
    public async Task ASeekThatDoesNotHappen_LeavesTheDeviceWithTheVideo()
    {
        await PlayWithScriptAsync();
        _player.PositionMs.Returns(3000);
        await _coordinator.SeekAsync(40_000);
        await _backend.Received(1).StartPlaybackAsync(3000, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// In HDSP a move that failed is sent again. After a seek before the first action no newer move follows, so the old
    /// one moved the device.
    /// </summary>
    [Fact]
    public async Task Seek_WithHdsp_WhilePaused_LeavesTheWayDownAlone()
    {
        // A stop of the sends would end the retry of the pause's move down, and the running stroke would be finished.
        _backend.IsStreamingMode.Returns(true);
        await LoadScriptAsync();
        _player.State.Returns(PlaybackState.Playing);
        await _coordinator.PlayAsync();
        await _coordinator.PauseAsync();
        _backend.ClearReceivedCalls();

        await _coordinator.SeekAsync(0);

        await _backend.DidNotReceive().StopPlaybackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Seek_WithHdsp_EndsTheMovesThatAreSentAgain()
    {
        _backend.IsStreamingMode.Returns(true);
        await LoadScriptAsync();
        _player.State.Returns(PlaybackState.Playing);
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();
        var seek = new TaskCompletionSource();
        _player.SeekAsync(0).Returns(seek.Task);

        var seeking = _coordinator.SeekAsync(0);

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>()); // before the video is there
        seek.SetResult();
        await seeking;
    }

    /// <summary>The same after the end of the video, while the way down still waits for earlier moves.</summary>
    [Fact]
    public async Task MediaEnded_WithHdsp_EndsTheMovesThatAreSentAgain()
    {
        _backend.IsStreamingMode.Returns(true);
        await LoadScriptAsync();
        _player.State.Returns(PlaybackState.Playing);
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();
        var ended = false;
        _coordinator.MediaEnded += (_, _) => ended = true;

        _player.MediaEnded += Raise.Event<EventHandler>(_player, EventArgs.Empty);
        await Waits.Until(() => ended, "the end of the video");

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>In HSSP the device plays by itself. It went on at the old place while a slow video was still seeking.</summary>
    [Fact]
    public async Task Seek_StopsTheDeviceFirst_AndOnlyTheNewestSeekStartsIt()
    {
        await PlayWithScriptAsync();
        var (first, second) = (new TaskCompletionSource(), new TaskCompletionSource());
        _player.SeekAsync(5000).Returns(first.Task);
        _player.SeekAsync(9000).Returns(second.Task);

        var older = _coordinator.SeekAsync(5000);
        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
        var newer = _coordinator.SeekAsync(9000);
        first.SetResult();
        await older;
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        _player.PositionMs.Returns(9010);
        second.SetResult();
        await newer;
        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _backend.Received(1).StartPlaybackAsync(9010, Arg.Any<CancellationToken>());
    }

    /// <summary>A start that waited for something else must not run while the video is still seeking.</summary>
    [Fact]
    public async Task AStartThatWaits_IsLeftToTheSeek()
    {
        var position = 0L;
        _player.PositionMs.Returns(_ => Interlocked.Read(ref position));
        _coordinator.TransformSettings = new TransformSettings { OffsetMs = -300 };
        _parser.ParseFileAsync("script.funscript").Returns(new FunscriptDocument { Actions = [new(0, 0), new(60_000, 100)] });
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.LoadAsync("video.mp4", "script.funscript");
        var play = _coordinator.PlayAsync(); // waits for the script to begin
        var video = new TaskCompletionSource();
        _player.SeekAsync(30_000).Returns(video.Task);

        var seek = _coordinator.SeekAsync(30_000);
        Interlocked.Exchange(ref position, 30_000); // mpv names the target before the picture is there
        await play;
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        video.SetResult();
        await seek;
        await _backend.Received(1).StartPlaybackAsync(29_700, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Seek_InTheVideoBefore_DoesNotMoveTheDevice_InTheNextOne()
    {
        await PlayWithScriptAsync();
        var stopping = new TaskCompletionSource();
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(stopping.Task, Task.CompletedTask);
        var seek = _coordinator.SeekAsync(5000);
        await _coordinator.LoadAsync("next.mp4", "script.funscript");
        var play = _coordinator.PlayAsync();

        stopping.SetResult();
        await seek;
        await play;

        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The device cannot start before 0, so it started up to half a second too early.</summary>
    [Fact]
    public async Task NegativeOffset_AtTheStartOfTheVideo_StartsTheDeviceLater()
    {
        var position = 0L;
        _player.PositionMs.Returns(_ => Interlocked.Read(ref position));
        _parser.ParseFileAsync("script.funscript").Returns(new FunscriptDocument { Actions = [new(0, 0), new(60_000, 100)] });
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        _coordinator.TransformSettings = new TransformSettings { OffsetMs = -300 };
        await _coordinator.LoadAsync("video.mp4", "script.funscript");

        var play = _coordinator.PlayAsync();
        await Task.Delay(100, TestContext.Current.CancellationToken); // the video stays before 0, so the device must not start
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        Interlocked.Exchange(ref position, 310);
        await play;
        await _backend.Received(1).StartPlaybackAsync(10, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AScriptThatChangedAfterItWasPrepared_IsReadAgain()
    {
        var path = Path.GetTempFileName();
        try
        {
            _coordinator.SetMediaPlayer(_player);
            _parser.ParseFileAsync(path, Arg.Any<CancellationToken>()).Returns(new FunscriptDocument());
            await _coordinator.PrepareNextAsync(path, TestContext.Current.CancellationToken);
            await _coordinator.LoadAsync("video.mp4", path);
            await _parser.Received(1).ParseFileAsync(path, Arg.Any<CancellationToken>()); // as prepared

            await _coordinator.PrepareNextAsync(path, TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(path, "edited", TestContext.Current.CancellationToken);
            await _coordinator.LoadAsync("video.mp4", path);
            await _parser.Received(3).ParseFileAsync(path, Arg.Any<CancellationToken>());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AVideoThatHangsWhileItOpens_DoesNotHoldUpTheNextOne()
    {
        var opening = new TaskCompletionSource();
        _player.LoadAsync("slow.mp4").Returns(opening.Task);
        _player.StopAsync().Returns(_ => { opening.TrySetResult(); return Task.CompletedTask; }); // as mpv ends the load
        _coordinator.SetMediaPlayer(_player);

        var slow = _coordinator.LoadAsync("slow.mp4", null);
        Assert.False(slow.IsCompleted);
        await _coordinator.LoadAsync("next.mp4", null).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await slow;
        await _player.Received(1).LoadAsync("next.mp4");
    }

    /// <summary>A player on a network folder can answer late: the device must have its stop before that.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PauseAndStop_ReachTheDevice_BeforeASlowPlayerAnswers(bool streams, bool stop)
    {
        _backend.IsStreamingMode.Returns(streams);
        await LoadScriptAsync();
        _player.State.Returns(PlaybackState.Playing);
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();
        var player = new TaskCompletionSource();
        _player.PauseAsync().Returns(player.Task);

        var done = stop ? _coordinator.StopAsync() : _coordinator.PauseAsync();

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
        player.SetResult();
        await done;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseAndStop_ReachTheDevice_WhileTheScriptFileHangs(bool stop)
    {
        await PlayWithScriptAsync();
        var read = new TaskCompletionSource<FunscriptDocument>();
        _parser.ParseFileAsync("hangs.funscript", Arg.Any<CancellationToken>()).Returns(read.Task);
        var load = _coordinator.LoadAsync("next.mp4", "hangs.funscript");
        await Waits.Until(() => Waits.Calls(_parser, nameof(IFunscriptParser.ParseFileAsync)) >= 2, "the read");
        _backend.ClearReceivedCalls();

        await (stop ? _coordinator.StopAsync() : _coordinator.PauseAsync()).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await _backend.Received().StopPlaybackAsync(Arg.Any<CancellationToken>());
        read.SetResult(new FunscriptDocument());
        await load;
    }

    [Fact]
    public async Task Seek_ThatTheDeviceRefuses_SetsUpTheScriptAgain()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();
        _backend.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("no script")), Task.CompletedTask);

        await _coordinator.SeekAsync(500);
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.StartPlaybackAsync)) >= 2, "the second start");
        await Task.Delay(50, TestContext.Current.CancellationToken); // and nothing more is sent

        await _backend.Received(1).SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>());
        await _backend.Received(2).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Connect_DoesNotWaitForAScriptThatDoesNotArrive()
    {
        await LoadScriptAsync();
        _coordinator.SyncRetryDelay = TimeSpan.FromMinutes(1);
        await _coordinator.PlayAsync();
        _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new HttpRequestException("hosting is down")));

        await _coordinator.ConnectDeviceAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await _coordinator.StopAsync();
    }

    [Fact]
    public async Task Sync_GoesOnWhileTheVideoPlays_AndEndsAfterAPause()
    {
        await LoadScriptAsync();
        _coordinator.SyncRetryDelay = TimeSpan.FromMilliseconds(1);
        var setups = 0;
        var online = false;
        _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref setups);
            return Volatile.Read(ref online) ? Task.CompletedTask : Task.FromException(new HttpRequestException("no network"));
        });
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();
        RaiseConnection(DeviceConnectionState.Connected);
        await Waits.Until(() => Volatile.Read(ref setups) > 5, "more than five tries");
        Assert.True(setups > 5, $"{setups} tries");

        await _coordinator.PauseAsync();
        await Task.Delay(100, TestContext.Current.CancellationToken); // a try that was on its way at the pause may still end
        var tries = setups;
        await Task.Delay(200, TestContext.Current.CancellationToken); // no further try after the pause
        Assert.Equal(tries, setups);

        Volatile.Write(ref online, true);
        await _coordinator.PlayAsync();
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.StartPlaybackAsync)) >= 1, "the start of the device");
        await Task.Delay(100, TestContext.Current.CancellationToken); // and only one
        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Load_WhenTheDeviceDoesNotTakeTheScript_NeverPlaysTheOldScript()
    {
        await LoadScriptAsync();
        _coordinator.SyncRetryDelay = TimeSpan.FromMilliseconds(1);
        var next = new FunscriptDocument { Actions = [new FunscriptAction(0, 100), new FunscriptAction(9_000, 0)] };
        _parser.ParseFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(next);
        var refused = Task.FromException(new HttpRequestException("busy"));
        var order = new List<string>();
        _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>()).Returns(refused, refused, Task.CompletedTask);
        _backend.When(b => b.SetupScriptAsync(next, Arg.Any<CancellationToken>())).Do(_ => order.Add("setup"));
        _backend.When(b => b.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())).Do(_ => order.Add("start"));
        await _coordinator.LoadAsync("next.mp4", "next.funscript");

        await _coordinator.PlayAsync();
        await Waits.Until(() => order.Count >= 4, "the start after the setups");
        await Task.Delay(200, TestContext.Current.CancellationToken); // and nothing after it

        Assert.Equal(["setup", "setup", "setup", "start"], order);
    }

    [Fact]
    public async Task Seek_WhileDisconnecting_DoesNotStartTheDeviceAgain()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        var stopping = new TaskCompletionSource();
        _backend.DisconnectAsync().Returns(stopping.Task);

        var disconnect = _coordinator.DisconnectDeviceAsync();
        _backend.ClearReceivedCalls();
        await _coordinator.SeekAsync(5000);
        stopping.SetResult();
        await disconnect;

        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Disconnect_ThatComesDuringASeek_StopsTheDevice()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();
        var seeking = new TaskCompletionSource();
        _backend.StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(seeking.Task);

        var seek = _coordinator.SeekAsync(5000);
        _backend.ClearReceivedCalls(); // the stop that begins the seek
        await _coordinator.DisconnectDeviceAsync();
        _backend.ConnectionState.Returns(DeviceConnectionState.Disconnected);
        seeking.SetResult(); // the play of the seek reaches the device last
        await seek;

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EmergencyStop_AfterADisconnect_StillReachesTheBackend()
    {
        await LoadScriptAsync();
        RaiseConnection(DeviceConnectionState.Disconnected);

        await _coordinator.EmergencyStopAsync();

        await _backend.Received(1).EmergencyStopAsync();
    }

    [Fact]
    public async Task NewPlay_WhileTheEndOfTheVideoIsHandled_StartsTheDeviceAfterAReconnect()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        var stop = new TaskCompletionSource();
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(stop.Task, Task.CompletedTask);
        _player.MediaEnded += Raise.Event<EventHandler>(_player, EventArgs.Empty); // hangs in the stop
        RaiseConnection(DeviceConnectionState.Connecting);
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();

        RaiseConnection(DeviceConnectionState.Connected);
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.StartPlaybackAsync)) >= 1, "the start of the device");
        await Task.Delay(50, TestContext.Current.CancellationToken); // and only one

        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        stop.SetResult();
    }

    [Fact]
    public async Task Reconnect_WhileTheEndOfTheVideoIsHandled_DoesNotStartTheDevice()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        _backend.ClearReceivedCalls();
        var stop = new TaskCompletionSource();
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(stop.Task, Task.CompletedTask);

        _player.MediaEnded += Raise.Event<EventHandler>(_player, EventArgs.Empty); // hangs in the stop
        RaiseConnection(DeviceConnectionState.Connecting);
        RaiseConnection(DeviceConnectionState.Connected);
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.SetupScriptAsync)) >= 1, "the setup");
        await Task.Delay(50, TestContext.Current.CancellationToken); // no second setup, and no start while the video is at its end
        await _backend.Received(1).SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>());
        stop.SetResult();

        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reconnect_WhileTheVideoBuffers_StartsTheDeviceWhenTheVideoGoesOn()
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        _player.StateChanged += Raise.EventWith(_player, new PlaybackStateChangedEventArgs(PlaybackState.Buffering));
        Assert.Equal(PlaybackState.Buffering, _coordinator.State);
        _backend.ClearReceivedCalls();

        RaiseConnection(DeviceConnectionState.Connected);

        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        RaiseVideo(PlaybackState.Playing);
        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reconnect_WhileTheVideoPlays_StartsTheDeviceAgain()
    {
        await LoadScriptAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        await _coordinator.PlayAsync();
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        RaiseConnection(DeviceConnectionState.Connected);

        await _backend.Received(1).SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>());
        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("setup fails")]
    [InlineData("no script")]
    public async Task Reconnect_WhileNothingPlays_StopsTheDevice(string situation)
    {
        await LoadScriptAsync();
        await _coordinator.PlayAsync();
        RaiseConnection(DeviceConnectionState.Connecting);
        if (situation == "no script") await _coordinator.LoadAsync("other.mp4", null);
        if (situation == "setup fails")
            _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new HttpRequestException("upload failed")));
        await _coordinator.PauseAsync();
        _backend.ClearReceivedCalls();

        RaiseConnection(DeviceConnectionState.Connected);

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EmergencyStop_DeviceThrows_StillStopsMediaPlayer()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        _backend.EmergencyStopAsync().Returns(Task.FromException(new HttpRequestException("offline")));

        await _coordinator.EmergencyStopAsync();

        await _player.Received(1).StopAsync();
    }

    [Fact]
    public async Task PatternMode_StreamsPositionsWithIndependentClock_WithoutResumingVideo()
    {
        _coordinator.SetMediaPlayer(_player);
        _backend.IsStreamingMode.Returns(true);
        _coordinator.SetDeviceBackend(_backend);

        var sentPositions = new List<int>();
        _backend.SendPositionAsync(Arg.Do<int>(p => sentPositions.Add(p)), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var pattern = new FunscriptDocument
        {
            Actions =
            [
                new FunscriptAction(0, 0),
                new FunscriptAction(30, 100),
                new FunscriptAction(60, 0),
                new FunscriptAction(90, 100),
                new FunscriptAction(500, 0)
            ]
        };

        await _coordinator.LoadPatternAsync(pattern);
        await _coordinator.PlayAsync();

        await _player.DidNotReceive().PlayAsync();
        await Waits.Until(() => _coordinator.CurrentPositionMs > 0 && sentPositions.Count > 0, "the moves of the pattern");
        Assert.True(_coordinator.CurrentPositionMs > 0);
        Assert.NotEmpty(sentPositions);

        await _coordinator.StopAsync();
    }

    private FunscriptDocument UseScript(string path = "a.funscript")
    {
        var script = new FunscriptDocument { Actions = [new FunscriptAction(0, 0), new FunscriptAction(1000, 100)] };
        _parser.ParseFileAsync(path, Arg.Any<CancellationToken>()).Returns(script);
        return script;
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("pause")]
    [InlineData("emergency")]
    public async Task PlayDuringLoad_IsDroppedWhenStopFollows(string how)
    {
        UseScript();
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        var loading = new TaskCompletionSource();
        _player.LoadAsync("a.mp4").Returns(loading.Task);

        var load = _coordinator.LoadAsync("a.mp4", "a.funscript");
        var play = _coordinator.PlayAsync();
        await (how switch
        {
            "stop" => _coordinator.StopAsync(),
            "pause" => _coordinator.PauseAsync(),
            _ => _coordinator.EmergencyStopAsync(),
        });
        loading.SetResult();
        await load;
        await play;

        await _player.DidNotReceive().PlayAsync();
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        Assert.NotEqual(PlaybackState.Playing, _coordinator.State);
        Assert.Equal(1, _coordinator.StopCount);
    }

    [Fact]
    public async Task PlayDuringLoad_StartsOnceLoaded()
    {
        UseScript();
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        var loading = new TaskCompletionSource();
        _player.LoadAsync("a.mp4").Returns(loading.Task);

        var load = _coordinator.LoadAsync("a.mp4", "a.funscript");
        var play = _coordinator.PlayAsync();
        await _player.DidNotReceive().PlayAsync();
        loading.SetResult();
        await load;
        await play;

        await _backend.Received(1).StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        Assert.Equal(PlaybackState.Playing, _coordinator.State);
    }

    [Fact]
    public async Task Pause_MediaPlayerThrows_StillStopsDevice()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        _player.PauseAsync().Returns(Task.FromException(new IOException("mpv gone")));

        await Assert.ThrowsAsync<IOException>(_coordinator.PauseAsync);

        await _backend.Received(1).StopPlaybackAsync(Arg.Any<CancellationToken>());
        Assert.Equal(PlaybackState.Paused, _coordinator.State);
    }

    [Fact]
    public async Task FailedLoad_DoesNotKeepThePreviousScript()
    {
        UseScript();
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.LoadAsync("a.mp4", "a.funscript");
        _player.LoadAsync("missing.mp4").Returns(Task.FromException(new FileNotFoundException()));

        await Assert.ThrowsAsync<FileNotFoundException>(() => _coordinator.LoadAsync("missing.mp4", null));
        await _coordinator.PlayAsync();

        Assert.Null(_coordinator.CurrentScript);
        await _backend.DidNotReceive().StartPlaybackAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MediaEnded_AfterTheUserStartedSomethingElse_IsNotReported()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.PlayAsync();
        var stopping = new TaskCompletionSource();
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(stopping.Task);
        var ended = 0;
        _coordinator.MediaEnded += (_, _) => ended++;

        _player.MediaEnded += Raise.Event<EventHandler>(_player, EventArgs.Empty);
        await _coordinator.PlayAsync();
        stopping.SetResult();
        await Task.Delay(50, TestContext.Current.CancellationToken); // the end of the earlier video must not be reported

        Assert.Equal(0, ended);
        Assert.Equal(PlaybackState.Playing, _coordinator.State);
    }

    /// <summary>Clearing the queue asks this. While the device still stopped for the pattern, it stopped the pattern too.</summary>
    [Fact]
    public async Task PatternMode_StartsBeforeTheDeviceHasStopped()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        var stopping = new TaskCompletionSource();
        _backend.StopPlaybackAsync(Arg.Any<CancellationToken>()).Returns(stopping.Task);

        var load = _coordinator.LoadPatternAsync(new FunscriptDocument { Actions = [new(0, 0), new(200, 100)] }, TestContext.Current.CancellationToken);
        Assert.False(load.IsCompleted);
        Assert.True(_coordinator.IsPatternMode);

        stopping.SetResult();
        await load;
        Assert.True(_coordinator.IsPatternMode);
    }

    /// <summary>
    /// The device goes down after a pause or a stop, once more when an earlier move was answered late, and never after
    /// something newer. "At once" is in the moment in which the pause is reported.
    /// </summary>
    [Theory]
    [InlineData("pause", false, "", 1)]
    [InlineData("pause", false, "emergency at once", 0)]
    [InlineData("pause", false, "play at once", 0)]
    [InlineData("pause", true, "", 2)]
    [InlineData("pause", true, "emergency at once", 0)]
    [InlineData("pause", true, "emergency", 1)]
    [InlineData("pause", true, "play", 1)]
    [InlineData("pause", true, "pause", 3)] // each pause sends it down, only the last one again
    [InlineData("stop", false, "", 1)]
    [InlineData("stop", true, "", 2)]
    [InlineData("stop", true, "emergency", 1)]
    public async Task TheDeviceGoesDown_AfterAPauseOrStop_UnlessSomethingNewerCame(string first, bool isLate, string next, int moves)
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.PlayAsync();
        var earlier = new TaskCompletionSource();
        _backend.MovesAnsweredAsync().Returns(isLate ? earlier.Task : Task.CompletedTask);
        _backend.ClearReceivedCalls();
        Task Next(string what) => what switch
        {
            "emergency" => _coordinator.EmergencyStopAsync(),
            "play" => _coordinator.PlayAsync(),
            "pause" => _coordinator.PauseAsync(),
            _ => Task.CompletedTask,
        };
        var atOnce = Task.CompletedTask;
        if (next.EndsWith("at once"))
            _coordinator.PlaybackStateChanged += (_, state) =>
            {
                if (state == PlaybackState.Paused) atOnce = Next(next.Split(' ')[0]);
            };

        await (first == "pause" ? _coordinator.PauseAsync() : _coordinator.StopAsync());
        await atOnce;
        if (isLate) await Task.Delay(1300, TestContext.Current.CancellationToken); // an elapsed time under test: it waits a second for the answer
        if (!next.EndsWith("at once")) await Next(next);
        if (isLate && next == "pause") await Task.Delay(1300, TestContext.Current.CancellationToken); // an elapsed time under test: the earlier pause gives up on its answer
        earlier.TrySetException(new HttpRequestException("lost")); // that counts as an answer
        await Waits.Until(() => Waits.Calls(_backend, nameof(IDeviceBackend.SendPositionAsync)) >= moves, "the moves down");
        await Task.Delay(100, TestContext.Current.CancellationToken); // and no more of them
        await _backend.Received(moves).SendPositionAsync(Arg.Is(0), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The queue would start the next video, and with it the device.</summary>
    [Theory]
    [InlineData("emergency")]
    [InlineData("stop")]
    [InlineData("pause")]
    public async Task TheEndOfAVideo_JustAfterAStop_DoesNotGoOn(string how)
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        var ended = 0;
        _coordinator.MediaEnded += (_, _) => ended++;
        await _coordinator.PlayAsync();
        if (how == "stop") await _coordinator.StopAsync();
        if (how == "pause") await _coordinator.PauseAsync();
        if (how == "emergency") await _coordinator.EmergencyStopAsync();
        _backend.ClearReceivedCalls();
        _player.MediaEnded += Raise.Event<EventHandler>(_player, EventArgs.Empty);
        await Task.Delay(50, TestContext.Current.CancellationToken); // the end must not be reported
        Assert.Equal(0, ended);
        await _backend.DidNotReceiveWithAnyArgs().SendPositionAsync(default, default, default); // no move after an emergency stop

        await _coordinator.PlayAsync();
        _player.MediaEnded += Raise.Event<EventHandler>(_player, EventArgs.Empty);
        await Waits.Until(() => ended > 0, "the end of the video");
        Assert.Equal(1, ended);
    }

    /// <summary>The video engine can take long to say where it is. A stop in that time must not be followed by a start.</summary>
    [Fact]
    public async Task AnEmergencyStop_WhileThePositionIsRead_IsNotFollowedByAStart()
    {
        UseScript();
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.LoadAsync("a.mp4", "a.funscript", TestContext.Current.CancellationToken);
        var reads = 0;
        var stop = Task.CompletedTask;
        _player.PositionMs.Returns(_ =>
        {
            if (++reads == 2) stop = _coordinator.EmergencyStopAsync(); // the first read is for a negative offset
            return 500L;
        });
        await _coordinator.PlayAsync();
        await stop;
        Assert.True(reads >= 2);
        await _backend.DidNotReceiveWithAnyArgs().StartPlaybackAsync(default, default);
    }

    [Fact]
    public async Task AfterAPauseOfAPattern_PlayGoesOnWithIt()
    {
        _backend.IsStreamingMode.Returns(true);
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.LoadPatternAsync(new FunscriptDocument { Actions = [new(0, 0), new(5000, 100)] }, TestContext.Current.CancellationToken);
        await _coordinator.PlayAsync();
        await _coordinator.PauseAsync();
        await _coordinator.PlayAsync();
        Assert.True(_coordinator.IsPatternMode);
        await _player.DidNotReceive().PlayAsync();
        await _coordinator.StopAsync();
    }

    [Fact]
    public async Task PlayingASpecificPattern_DoesNotPlayAVideoEvenWithTheSameScript()
    {
        var script = new FunscriptDocument { Actions = [new(0, 0), new(5000, 100)] };
        _coordinator.SetMediaPlayer(_player);
        await _coordinator.LoadPatternAsync(script);
        await _coordinator.PauseAsync();
        _parser.ParseFileAsync("video.funscript", Arg.Any<CancellationToken>()).Returns(script);
        await _coordinator.LoadAsync("video.mp4", "video.funscript");
        Assert.Same(script, _coordinator.CurrentScript);

        await _coordinator.PlayAsync(onlyThis: script);

        await _player.DidNotReceive().PlayAsync();
        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
    }

    [Fact]
    public async Task PatternMode_StopsAtTheEndOfThePattern()
    {
        _backend.IsStreamingMode.Returns(true);
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.LoadPatternAsync(new FunscriptDocument
        {
            Actions = [new FunscriptAction(0, 0), new FunscriptAction(200, 100)]
        });

        await _coordinator.PlayAsync();
        Assert.Equal(PlaybackState.Playing, _coordinator.State);

        await Waits.Until(() => _coordinator.State != PlaybackState.Playing, "the end of the pattern");
        Assert.Equal(PlaybackState.Stopped, _coordinator.State);
    }

    /// <summary>After Disconnect, or when the reconnect gave up, a later connection moved the device again, without Play.</summary>
    [Theory]
    [InlineData(DeviceConnectionState.Disconnected)]
    [InlineData(DeviceConnectionState.Error)]
    [InlineData(DeviceConnectionState.Connecting)] // lost for a moment, for example switched off and on again
    public async Task APattern_EndsWhenTheDeviceIsGone(DeviceConnectionState gone)
    {
        _backend.IsStreamingMode.Returns(true);
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.LoadPatternAsync(new FunscriptDocument
        {
            Actions = [new FunscriptAction(0, 0), new FunscriptAction(30_000, 100)]
        });
        await _coordinator.PlayAsync();
        Assert.True(_coordinator.IsPatternMode);

        RaiseConnection(gone);

        await Waits.Until(() => !_coordinator.IsPatternMode, "the end of the pattern mode");
        Assert.False(_coordinator.IsPatternMode);
        Assert.NotEqual(PlaybackState.Playing, _coordinator.State);
        _backend.ClearReceivedCalls();
        RaiseConnection(DeviceConnectionState.Connected);
        await Task.Delay(200, TestContext.Current.CancellationToken); // no move may follow the new connection
        await _backend.DidNotReceive().SendPositionAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The pattern was not stopped yet: it was still being sent to the device.</summary>
    [Fact]
    public async Task APattern_ThatStillLoads_EndsWhenTheDeviceIsGone()
    {
        var sending = new TaskCompletionSource();
        _backend.SetupScriptAsync(Arg.Any<FunscriptDocument>(), Arg.Any<CancellationToken>()).Returns(sending.Task);
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        var stops = _coordinator.StopCount;
        var load = _coordinator.LoadPatternAsync(new FunscriptDocument
        {
            Actions = [new FunscriptAction(0, 0), new FunscriptAction(30_000, 100)]
        });

        RaiseConnection(DeviceConnectionState.Disconnected);
        sending.SetResult();
        await load;

        Assert.NotEqual(stops, _coordinator.StopCount); // by this, whoever loaded it does not play it
        Assert.False(_coordinator.IsPatternMode);
    }

    /// <summary>The loss comes while the video before the pattern is stopped: the pattern was not there yet.</summary>
    [Fact]
    public async Task APattern_WhoseVideoIsStillStopping_EndsWhenTheConnectionIsLost()
    {
        var stopping = new TaskCompletionSource();
        _player.PauseAsync().Returns(stopping.Task);
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        var load = _coordinator.LoadPatternAsync(new FunscriptDocument
        {
            Actions = [new FunscriptAction(0, 0), new FunscriptAction(30_000, 100)]
        });
        var stops = _coordinator.StopCount;

        RaiseConnection(DeviceConnectionState.Connecting);
        stopping.SetResult();
        await load;

        Assert.NotEqual(stops, _coordinator.StopCount);
        Assert.False(_coordinator.IsPatternMode);
        await _player.DidNotReceive().SeekAsync(Arg.Any<long>()); // the video stays where it was
    }

    /// <summary>Lost just before the handler calls Play: the pattern then started at the next connection.</summary>
    [Fact]
    public async Task APattern_ThatIsLoadedButNotPlayed_EndsWhenTheConnectionIsLost()
    {
        _coordinator.SetMediaPlayer(_player);
        _coordinator.SetDeviceBackend(_backend);
        await _coordinator.LoadPatternAsync(new FunscriptDocument
        {
            Actions = [new FunscriptAction(0, 0), new FunscriptAction(30_000, 100)]
        });
        var stops = _coordinator.StopCount;

        RaiseConnection(DeviceConnectionState.Connecting);

        await Waits.Until(() => !_coordinator.IsPatternMode, "the end of the pattern mode");
        Assert.NotEqual(stops, _coordinator.StopCount); // by this the handler does not play it
        Assert.False(_coordinator.IsPatternMode);
    }
}
