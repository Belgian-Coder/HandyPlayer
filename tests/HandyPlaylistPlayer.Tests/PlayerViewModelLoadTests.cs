using System.Collections.ObjectModel;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryRoots;
using HandyPlaylistPlayer.Core.Features.Library.ToggleWatched;
using HandyPlaylistPlayer.Core.Features.PatternMode.GeneratePattern;
using HandyPlaylistPlayer.Core.Features.Playback.LoadMedia;
using HandyPlaylistPlayer.Core.Features.Playback.PlayPause;
using HandyPlaylistPlayer.Core.Features.Playback.Seek;
using HandyPlaylistPlayer.Core.Features.Playback.Stop;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Media.Mpv;
using HandyPlaylistPlayer.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static HandyPlaylistPlayer.Tests.ViewModelTestHelpers;
using Dispatcher = Avalonia.Threading.Dispatcher;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;

namespace HandyPlaylistPlayer.Tests;

/// <summary>Loading a queue item: skipping quickly, stopping during a load, and saved positions.</summary>
[Collection("Avalonia")]
public sealed class PlayerViewModelLoadTests(AvaloniaTestFixture avalonia) : IClassFixture<AvaloniaTestFixture>
{
    private readonly IPlaybackCoordinator _coordinator = Substitute.For<IPlaybackCoordinator>();
    private readonly IQueueService _queue = Substitute.For<IQueueService>();
    private readonly IMediaFileRepository _media = Substitute.For<IMediaFileRepository>();
    private readonly IDispatcher _dispatcher = CreateDispatcher(
        new Dictionary<string, string?> { [SettingKeys.SaveLastPosition] = "true" });
    private PlayerViewModel _player = null!;
    private readonly IVideoPlayer _mpv = Substitute.For<IVideoPlayer>();
    private List<MpvTrack> _tracks = [];

    private readonly IPairingRepository _pairs = Substitute.For<IPairingRepository>();

    private void CreateViewModel(IQueueService? queue = null, HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient? handy = null) => avalonia.RunOnUiThread(() =>
    {
        _queue.Items.Returns(new ObservableCollection<QueueItem>());
        queue ??= _queue;
        var mpv = _mpv;
        mpv.GetTracks().Returns(_ => _tracks);
        _player = new PlayerViewModel(_dispatcher, _coordinator, queue, handy ?? CreateHandy(), mpv,
            new OverrideControlsViewModel(_coordinator, _dispatcher, NullLogger<OverrideControlsViewModel>.Instance),
            new QueuePanelViewModel(queue, _dispatcher), _media,
            Substitute.For<IPlaybackHistoryRepository>(), NullLogger<PlayerViewModel>.Instance, _pairs);
        Dispatcher.UIThread.RunJobs();
    });

    private static QueueItem Item(int id, long? position = null) => new()
    {
        Video = new MediaItem
        {
            Id = id, FullPath = $"/v/{id}.mp4", Filename = $"{id}.mp4", Extension = ".mp4",
            DurationMs = 600_000, LastPositionMs = position,
        }
    };

    private TaskCompletionSource<Unit> HoldLoad(int id)
    {
        var hold = new TaskCompletionSource<Unit>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == $"/v/{id}.mp4"), Arg.Any<CancellationToken>())
            .Returns(hold.Task);
        return hold;
    }

    private void Select(QueueItem item) => avalonia.RunOnUiThread(() =>
    {
        _queue.CurrentItem.Returns(item);
        _queue.CurrentItemChanged += Raise.Event<EventHandler<QueueItem?>>(_queue, item);
    });

    /// <summary>For a state that a background loop brings: the UI thread of the tests runs only when pumped.</summary>
    private Task Until(Func<bool> condition, string what = "the player") =>
        Waits.Until(condition, what, () => avalonia.RunOnUiThread(() => Dispatcher.UIThread.RunJobs()));

    private Task LoadSent() =>
        Until(() => _dispatcher.ReceivedCalls().Any(call => call.GetArguments()[0] is LoadMediaCommand), "the load");

    /// <summary>A task of the UI thread ends only while that thread is pumped: awaiting it alone can hang.</summary>
    private async Task Done(Task task)
    {
        await Until(() => task.IsCompleted, "the end of the task");
        await task;
    }

    /// <summary>The volume of last time is read on another thread; until then a change of the volume is not saved.</summary>
    private Task VolumeRestored() => Until(() => (bool)typeof(PlayerViewModel)
        .GetField("_volumeRestored", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .GetValue(_player)!, "the volume of last time");

    private async Task Pump()
    {
        for (var i = 0; i < 6; i++)
        {
            avalonia.RunOnUiThread(() => Dispatcher.UIThread.RunJobs());
            await Task.Delay(10, TestContext.Current.CancellationToken); // lets other threads run; what must happen is waited for with Until
        }
    }

    private async Task<QueueService> PlayFromAQueue()
    {
        var queue = new QueueService();
        CreateViewModel(queue);
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(1)]);
            queue.JumpTo(0);
        });
        await Pump();
        _dispatcher.ClearReceivedCalls();
        return queue;
    }

    /// <summary>A click near the end of the seek bar while paused marked the video watched.</summary>
    [Theory]
    [InlineData(PlaybackState.Paused, false)]
    [InlineData(PlaybackState.Playing, true)]
    public async Task APositionNearTheEnd_MarksTheVideoWatched_OnlyWhilePlaying(PlaybackState state, bool marks)
    {
        await PlayFromAQueue();
        _coordinator.State.Returns(state);
        _coordinator.DurationMs.Returns(600_000);

        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 590_000L);
        await Pump();

        await _dispatcher.Received(marks ? 1 : 0).SendAsync(Arg.Any<ToggleWatchedCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The next video of the queue started, and with it the device, also after an emergency stop.</summary>
    [Theory]
    [InlineData(PlaybackState.Playing, true)]
    [InlineData(PlaybackState.Paused, false)]
    [InlineData(PlaybackState.Stopped, false)]
    public async Task RemovingTheCurrentVideo_PlaysTheNextOne_OnlyWhenItPlayed(PlaybackState state, bool plays)
    {
        var queue = await PlayFromAQueue();
        _coordinator.State.Returns(state);
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(2)]);
            queue.Remove(0);
        });
        await Pump();
        Assert.Equal("/v/2.mp4", _player.CurrentVideoPath);
        await _dispatcher.Received(plays ? 1 : 0).SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());

        _dispatcher.ClearReceivedCalls(); // what the user chooses plays
        avalonia.RunOnUiThread(() => queue.JumpTo(0));
        await Pump();
        await _dispatcher.Received(1).SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Play_StartsAQueue_ThatWasFilledInTheLibrary()
    {
        var queue = new QueueService();
        CreateViewModel(queue);
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(1), Item(2)]);
            _ = _player.PlayPauseCommand.ExecuteAsync(null);
        });
        await Pump();
        Assert.Equal("/v/1.mp4", _player.CurrentVideoPath);
    }

    /// <summary>Open Video knew nothing of the library: no script that the user chose, no offset, and nothing was saved.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenVideo_OfTheLibrary_PlaysItAsTheLibraryDoes(bool isInLibrary)
    {
        var path = Path.GetFullPath("x/1.mp4");
        if (isInLibrary)
        {
            var video = Item(1).Video;
            video.FullPath = path;
            _media.GetByPathAsync(path).Returns(video);
            _media.GetByIdAsync(1).Returns(video);
            _media.GetByIdAsync(7).Returns(new MediaItem { Id = 7, FullPath = "/s/chosen.funscript", IsScript = true });
            _pairs.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 7, IsManual = true });
        }
        var queue = new QueueService();
        CreateViewModel(queue);
        avalonia.RunOnUiThread(() => _ = _player.OpenVideoFileAsync(path));
        await Until(() => queue.CurrentItem != null && _dispatcher.ReceivedCalls().Any(call => call.GetArguments()[0] is LoadMediaCommand),
            "the video to be loaded");
        await Pump();
        Assert.Equal(isInLibrary ? 1 : 0, queue.CurrentItem!.Video.Id);
        await _dispatcher.Received(1).SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == path
            && c.ScriptPath == (isInLibrary ? "/s/chosen.funscript" : null)), Arg.Any<CancellationToken>());
    }

    /// <summary>A drive that wakes up takes seconds: the video played, and the device moved, after the stop.</summary>
    [Fact]
    public async Task OpenVideo_StoppedWhileItLooksForTheFile_DoesNotPlay()
    {
        var path = Path.GetFullPath("x/1.mp4");
        var slow = new TaskCompletionSource<MediaItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _media.GetByPathAsync(path).Returns(slow.Task);
        var queue = new QueueService();
        CreateViewModel(queue);
        var open = Task.CompletedTask;
        avalonia.RunOnUiThread(() => open = _player.OpenVideoFileAsync(path));
        await Pump();
        _coordinator.StopCount.Returns(1);
        slow.SetResult(null);
        await Until(() => open.IsCompleted, "the end of the open");
        Assert.True(open.IsCompletedSuccessfully);
        Assert.Null(queue.CurrentItem);
    }

    /// <summary>Dropped just after a video: the script went to the video before it, and the device followed it there.</summary>
    [Fact]
    public async Task UseScript_WhileTheNextVideoIsLookedFor_LeavesTheOpenOne()
    {
        var path = Path.GetFullPath("x/1.mp4");
        var slow = new TaskCompletionSource<MediaItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _media.GetByPathAsync(path).Returns(slow.Task);
        var queue = new QueueService();
        CreateViewModel(queue);
        avalonia.RunOnUiThread(() => { queue.Enqueue([Item(2)]); queue.JumpTo(0); });
        await LoadSent();
        await Pump();
        _dispatcher.ClearReceivedCalls();
        var open = Task.CompletedTask;
        avalonia.RunOnUiThread(() => open = _player.OpenVideoFileAsync(path));
        await Pump();
        var use = Task.CompletedTask;
        avalonia.RunOnUiThread(() => use = _player.UseScriptAsync("/s/new.funscript"));
        await Done(use);
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<LoadMediaCommand>(), Arg.Any<CancellationToken>());
        Assert.Contains("still opening", _player.ErrorText);
        slow.SetResult(null);
        await Done(open);
    }

    /// <summary>The next video waits for the database: a script dropped then went to the video that was left.</summary>
    [Fact]
    public async Task UseScript_WhileTheNextVideoLoads_LeavesTheLastOne()
    {
        var queue = new QueueService();
        CreateViewModel(queue);
        avalonia.RunOnUiThread(() => { queue.Enqueue([Item(1), Item(2)]); queue.JumpTo(0); });
        await LoadSent();
        await Pump();
        _dispatcher.ClearReceivedCalls();
        var slow = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.QueryAsync(Arg.Is<GetSettingQuery>(q => q.Key == SettingKeys.SaveLastPosition), Arg.Any<CancellationToken>())
            .Returns(slow.Task);
        avalonia.RunOnUiThread(() => queue.JumpTo(1));
        await Pump();
        var use = Task.CompletedTask;
        avalonia.RunOnUiThread(() => use = _player.UseScriptAsync("/s/new.funscript"));
        await Done(use);
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<LoadMediaCommand>(), Arg.Any<CancellationToken>());
        Assert.Contains("still opening", _player.ErrorText);
        slow.SetResult(null);
    }

    /// <summary>A dead share can take minutes to answer: the video chosen instead takes its scripts.</summary>
    [Fact]
    public async Task UseScript_AfterAnotherVideoReplacedASlowOne_IsUsed()
    {
        var path = Path.GetFullPath("x/1.mp4");
        var slow = new TaskCompletionSource<MediaItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _media.GetByPathAsync(path).Returns(slow.Task);
        var queue = new QueueService();
        CreateViewModel(queue);
        var open = Task.CompletedTask;
        avalonia.RunOnUiThread(() => open = _player.OpenVideoFileAsync(path));
        await Pump();
        avalonia.RunOnUiThread(() => { queue.Enqueue([Item(2)]); queue.JumpTo(0); });
        await LoadSent();
        await Pump();
        var use = Task.CompletedTask;
        avalonia.RunOnUiThread(() => use = _player.UseScriptAsync("/s/new.funscript"));
        await Done(use);
        await _dispatcher.Received(1).SendAsync(Arg.Is<LoadMediaCommand>(c => c.ScriptPath == "/s/new.funscript"),
            Arg.Any<CancellationToken>());
        slow.SetResult(null);
        await Done(open);
    }

    /// <summary>A slow share: the video that was asked for first came after, and replaced, the one chosen meanwhile.</summary>
    [Fact]
    public async Task OpenVideo_AnotherChosenWhileItLooksForTheFile_KeepsThatOne()
    {
        var path = Path.GetFullPath("x/1.mp4");
        var slow = new TaskCompletionSource<MediaItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _media.GetByPathAsync(path).Returns(slow.Task);
        var queue = new QueueService();
        CreateViewModel(queue);
        var open = Task.CompletedTask;
        avalonia.RunOnUiThread(() => open = _player.OpenVideoFileAsync(path));
        await Pump();
        Assert.True(_player.IsOpeningVideoOrScript); // so Escape and Stop act on it
        var chosen = Item(2);
        avalonia.RunOnUiThread(() => { queue.Enqueue([chosen]); queue.JumpTo(0); });
        await LoadSent();
        slow.SetResult(null);
        await Done(open);
        await Pump();
        Assert.Same(chosen, queue.CurrentItem);
        Assert.False(_player.IsOpeningVideoOrScript);
    }

    /// <summary>On another page nobody sees the video: one that was still looked up must not start there.</summary>
    [Fact]
    public async Task OpenVideo_PageLeftWhileItLooksForTheFile_OpensPaused()
    {
        var path = Path.GetFullPath("x/1.mp4");
        var slow = new TaskCompletionSource<MediaItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _media.GetByPathAsync(path).Returns(slow.Task);
        var queue = new QueueService();
        CreateViewModel(queue);
        var open = Task.CompletedTask;
        avalonia.RunOnUiThread(() => open = _player.OpenVideoFileAsync(path));
        await Pump();
        avalonia.RunOnUiThread(() => _player.IsVideoVisible = false);
        slow.SetResult(null);
        await Done(open);
        await LoadSent();
        await Pump();
        Assert.Equal(path, queue.CurrentItem?.Video.FullPath);
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The video before ended during the look: the next one of the queue must not push the chosen one away.</summary>
    [Fact]
    public async Task OpenVideo_TheVideoBeforeEndsWhileItLooks_StillOpensTheChosenOne()
    {
        var path = Path.GetFullPath("x/1.mp4");
        var slow = new TaskCompletionSource<MediaItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _media.GetByPathAsync(path).Returns(slow.Task);
        var queue = new QueueService();
        CreateViewModel(queue);
        avalonia.RunOnUiThread(() => { queue.Enqueue([Item(2), Item(3)]); queue.JumpTo(0); });
        await LoadSent();
        await Pump();
        var open = Task.CompletedTask;
        avalonia.RunOnUiThread(() => open = _player.OpenVideoFileAsync(path));
        await Pump();
        _coordinator.DurationMs.Returns(600_000);
        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 599_000L);
        await Pump();
        _media.ClearReceivedCalls(); // saved while it played
        _coordinator.MediaEnded += Raise.Event();
        await Pump();
        Assert.Equal(0, queue.CurrentIndex);
        slow.SetResult(null);
        await Done(open);
        await Pump();
        // The video had ended: its place near the end must not be saved over the cleared one.
        await _media.DidNotReceive().SaveLastPositionAsync(2, Arg.Is<long?>(ms => ms != null));
        Assert.Equal(path, queue.CurrentItem?.Video.FullPath);
    }

    /// <summary>After an emergency stop the length is unknown: a step forward made the place 0, and Play began again.</summary>
    [Fact]
    public async Task SeekForward_AfterAnEmergencyStop_KeepsThePlace()
    {
        await PlayFromAQueue();
        _coordinator.DurationMs.Returns(0);
        avalonia.RunOnUiThread(() => _ = _player.HandleSeekForward());
        await Pump();
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>After a stop: a step back made the place 0, and Play began again.</summary>
    [Fact]
    public async Task SeekBackward_AfterAStop_KeepsThePlace()
    {
        await PlayFromAQueue();
        _coordinator.DurationMs.Returns(0);
        avalonia.RunOnUiThread(() => _ = _player.HandleSeekBackward());
        await Pump();
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The folder with its script was removed from the library: the device still played that script.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a video that the library does not know keeps what it has
    public async Task AVideoOfTheQueue_WithoutAPairNow_HasNoScript(bool isInLibrary)
    {
        var video = Item(1).Video;
        if (isInLibrary) _media.GetByIdAsync(1).Returns(video);
        var queue = new QueueService();
        CreateViewModel(queue);
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([new QueueItem { Video = video, Script = new MediaItem { Id = 7, FullPath = "/s/1.funscript", IsScript = true } }]);
            queue.JumpTo(0);
        });
        await Pump();
        await _dispatcher.Received(1).SendAsync(Arg.Is<LoadMediaCommand>(c => c.ScriptPath == (isInLibrary ? null : "/s/1.funscript")), Arg.Any<CancellationToken>());
    }

    /// <summary>The list of tracks was filled again while the video played: the subtitles went off and on.</summary>
    [Fact]
    public async Task ShowingTheTracks_ChangesNothingInTheVideo()
    {
        _tracks = [new("audio", 1, "", "en", "", true), new("sub", 1, "", "en", "", true)];
        await PlayFromAQueue();
        await Until(() => Waits.Calls(_mpv, nameof(IVideoPlayer.GetTracks)) >= 2, "the second read of the tracks"); // that must change nothing
        await Pump();

        Assert.Equal((1, 1), (_player.SelectedAudioTrack?.Id, _player.SelectedSubtitleTrack?.Id));
        _mpv.DidNotReceive().DisableSubtitles();
        _mpv.DidNotReceive().SelectSubtitleTrack(Arg.Any<int>());
        _mpv.DidNotReceive().SelectAudioTrack(Arg.Any<int>());

        avalonia.RunOnUiThread(() => _player.SelectedSubtitleTrack = _player.SubtitleTracks[0]); // the user
        _mpv.Received(1).DisableSubtitles();
    }

    [Fact]
    public async Task AVideoThatCannotBeOpened_DoesNotShowTheScriptAndTracksOfTheOneBefore()
    {
        _tracks = [new("audio", 1, "", "en", "", true), new("audio", 2, "", "nl", "", false)];
        _coordinator.CurrentScript.Returns(new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] });
        var queue = await PlayFromAQueue();
        Assert.NotNull(_player.CurrentScript);
        Assert.True(_player.HasMultipleTracks);

        _dispatcher.SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == "/v/2.mp4"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Unit>(new InvalidOperationException("cannot be opened")));
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(2)]);
            queue.Next();
        });
        await Pump();

        Assert.Equal("/v/2.mp4", _player.CurrentVideoPath);
        Assert.Null(_player.CurrentScript);
        Assert.False(_player.HasMultipleTracks);
    }

    /// <summary>The time in the pattern was saved as the place in the video.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the pattern is over before the next video
    public async Task ASeekInAPattern_IsNotThePlaceOfTheVideo(bool isOver)
    {
        _media.GetByIdAsync(1).Returns(Item(1, 60_000).Video);
        var queue = await PlayFromAQueue();
        avalonia.RunOnUiThread(() => _player.SeekPosition = 70_000);
        _coordinator.IsPatternMode.Returns(true);
        _coordinator.CurrentPositionMs.Returns(20_000);
        _coordinator.DurationMs.Returns(120_000);
        avalonia.RunOnUiThread(() => _ = _player.HandleSeekForward());
        await Pump();
        avalonia.RunOnUiThread(() => _ = _player.HandleSeekForward());
        await Pump();
        Assert.InRange(_player.SeekPosition, 20_001, 60_000);
        if (isOver)
        {
            _coordinator.IsPatternMode.Returns(false);
            _coordinator.PlaybackStateChanged += Raise.Event<EventHandler<PlaybackState>>(_coordinator, PlaybackState.Stopped);
            await Pump();
            Assert.Equal(70_000, _player.SeekPosition);
        }
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(2)]);
            queue.JumpTo(1);
        });
        await Pump();
        Assert.Equal(2, queue.CurrentItem?.Video.Id);
        await _media.Received().SaveLastPositionAsync(1, 70_000);
        await _media.DidNotReceive().SaveLastPositionAsync(1, Arg.Is<long?>(ms => ms != 70_000));
    }

    /// <summary>It would leave the video half opened: without its script, its tracks and its place.</summary>
    [Fact]
    public async Task APattern_WaitsUntilTheVideoIsOpen()
    {
        CreateViewModel();
        var hold = HoldLoad(1);
        Select(Item(1));
        await Pump();
        PatternModeViewModel patterns = null!;
        avalonia.RunOnUiThread(() =>
        {
            patterns = new PatternModeViewModel(_dispatcher, _coordinator, _player, NullLogger<PatternModeViewModel>.Instance);
            patterns.PlayPatternCommand.Execute(null);
        });
        await Pump();
        Assert.StartsWith("A video is still opening", patterns.StatusText);
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<GeneratePatternCommand>(), Arg.Any<CancellationToken>());

        hold.SetResult(Unit.Value);
        await Pump();
        avalonia.RunOnUiThread(() => patterns.PlayPatternCommand.Execute(null));
        await Pump();
        await _dispatcher.Received(1).SendAsync(Arg.Any<GeneratePatternCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>It said "Pattern stopped", without a Stop button.</summary>
    [Fact]
    public async Task APausedPattern_SaysSo_AndCanBeStopped()
    {
        CreateViewModel();
        var script = new FunscriptDocument();
        _dispatcher.SendAsync(Arg.Any<GeneratePatternCommand>(), Arg.Any<CancellationToken>()).Returns(script);
        _coordinator.CurrentScript.Returns(script);
        _coordinator.DeviceState.Returns(DeviceConnectionState.Connected);
        PatternModeViewModel patterns = null!;
        avalonia.RunOnUiThread(() => patterns = new PatternModeViewModel(_dispatcher, _coordinator, _player, NullLogger<PatternModeViewModel>.Instance));
        _coordinator.State.Returns(PlaybackState.Playing);
        avalonia.RunOnUiThread(() => patterns.PlayPatternCommand.Execute(null));
        await Pump();
        foreach (var (state, text, canStop) in new[] { (PlaybackState.Paused, "Pattern paused", true), (PlaybackState.Playing, "Playing", true), (PlaybackState.Stopped, "Pattern stopped", false) })
        {
            _coordinator.State.Returns(state);
            _coordinator.PlaybackStateChanged += Raise.Event<EventHandler<PlaybackState>>(_coordinator, state);
            await Pump();
            Assert.StartsWith(text, patterns.StatusText);
            Assert.Equal(canStop, patterns.IsPlaying);
        }
    }

    /// <summary>After a pause with Space the page had only Stop.</summary>
    [Fact]
    public async Task APausedPattern_CanBeResumed()
    {
        CreateViewModel();
        var script = new FunscriptDocument();
        _dispatcher.SendAsync(Arg.Any<GeneratePatternCommand>(), Arg.Any<CancellationToken>()).Returns(script);
        _coordinator.CurrentScript.Returns(script);
        PatternModeViewModel patterns = null!;
        avalonia.RunOnUiThread(() => patterns = new PatternModeViewModel(_dispatcher, _coordinator, _player, NullLogger<PatternModeViewModel>.Instance));
        _coordinator.State.Returns(PlaybackState.Playing);
        avalonia.RunOnUiThread(() => patterns.PlayPatternCommand.Execute(null));
        await Pump();
        Assert.False(patterns.IsPaused);

        _coordinator.State.Returns(PlaybackState.Paused);
        _coordinator.PlaybackStateChanged += Raise.Event<EventHandler<PlaybackState>>(_coordinator, PlaybackState.Paused);
        await Pump();
        Assert.True(patterns.IsPaused);

        _coordinator.PlayAsync(script).Returns(_ => { _coordinator.State.Returns(PlaybackState.Playing); return Task.CompletedTask; });
        avalonia.RunOnUiThread(() => patterns.ResumePatternCommand.Execute(null));
        await Pump();

        await _coordinator.Received(1).PlayAsync(script);
        Assert.False(patterns.IsPaused);
        Assert.StartsWith("Playing", patterns.StatusText);
    }

    /// <summary>The video is hidden behind the page: a device that connected joined it unseen.</summary>
    [Fact]
    public async Task Patterns_Connect_PausesAPlayingVideoFirst()
    {
        CreateViewModel();
        PatternModeViewModel patterns = null!;
        avalonia.RunOnUiThread(() => patterns = new PatternModeViewModel(_dispatcher, _coordinator, _player, NullLogger<PatternModeViewModel>.Instance));
        _coordinator.State.Returns(PlaybackState.Playing);

        avalonia.RunOnUiThread(() => patterns.ConnectCommand.Execute(null));
        await Pump();

        await _coordinator.Received(1).PauseForSleepAsync(Arg.Any<bool>());
    }

    /// <summary>A lost connection ends the pattern, and the page only said "Pattern stopped" beside "Connected".</summary>
    [Fact]
    public async Task APattern_ThatEndsWithoutTheDevice_SaysWhy()
    {
        CreateViewModel();
        var script = new FunscriptDocument();
        _dispatcher.SendAsync(Arg.Any<GeneratePatternCommand>(), Arg.Any<CancellationToken>()).Returns(script);
        _coordinator.CurrentScript.Returns(script);
        PatternModeViewModel patterns = null!;
        avalonia.RunOnUiThread(() => patterns = new PatternModeViewModel(_dispatcher, _coordinator, _player, NullLogger<PatternModeViewModel>.Instance));
        _coordinator.State.Returns(PlaybackState.Playing);
        avalonia.RunOnUiThread(() => patterns.PlayPatternCommand.Execute(null));
        await Pump();

        _coordinator.DeviceState.Returns(DeviceConnectionState.Connecting);
        _coordinator.State.Returns(PlaybackState.Stopped);
        _coordinator.PlaybackStateChanged += Raise.Event<EventHandler<PlaybackState>>(_coordinator, PlaybackState.Stopped);
        await Pump();

        Assert.Equal("Pattern stopped: the device is not connected.", patterns.StatusText);
    }

    /// <summary>
    /// Its old folder was removed: Play failed on the old path, and what was saved after it went to a number that is gone.
    /// </summary>
    /// <summary>Its row moved: the numbers follow. Nothing is loaded again, so the device does not move.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOpenVideo_ThatMoved_TakesItsNewNumbers_WithoutALoad(bool userOpenedTheScript)
    {
        var file = Path.GetTempFileName();
        var script = Path.GetTempFileName();
        var opened = Path.GetTempFileName();
        try
        {
            var time = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var queue = new QueueService();
            CreateViewModel(queue);
            var item = Item(1);
            item.Video.FileSize = 5;
            item.Script = new MediaItem { Id = 2, FullPath = "/v/1.funscript", Filename = "1", Extension = ".funscript", FileSize = 3, ModifiedAt = time, IsScript = true };
            _media.GetByIdAsync(2).Returns(item.Script);
            avalonia.RunOnUiThread(() => { queue.Enqueue([item]); queue.JumpTo(0); });
            await Pump();
            if (userOpenedTheScript)
            {
                avalonia.RunOnUiThread(() => _ = _player.UseScriptAsync(opened));
                await Pump();
            }
            else avalonia.RunOnUiThread(() => _player.CurrentScriptPath = item.Script.FullPath);
            _dispatcher.ClearReceivedCalls();
            _media.GetByIdsAsync(default!).ReturnsForAnyArgs([]);
            _media.FindByFilenameAsync(item.Video.Filename, false).Returns([new MediaItem { Id = 9, FullPath = file, Filename = item.Video.Filename, Extension = ".mp4", FileSize = 5 }]);
            _media.FindByFilenameAsync("1", true).Returns([new MediaItem { Id = 8, FullPath = script, Filename = "1", Extension = ".funscript", FileSize = 3, ModifiedAt = time, IsScript = true }]);

            Task removed = null!;
            avalonia.RunOnUiThread(() => removed = _player.RemoveGoneFromQueueAsync());
            await Pump();
            await Done(removed);
            await Pump();

            Assert.Equal(9, _player.OverrideControls.CurrentVideoId);
            Assert.Equal(userOpenedTheScript ? 0 : 8, _player.OverrideControls.CurrentScriptId);
            Assert.Equal(userOpenedTheScript ? opened : script, _player.CurrentScriptPath);
            await _dispatcher.DidNotReceive().SendAsync(Arg.Any<LoadMediaCommand>(), Arg.Any<CancellationToken>());
            await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
            await _dispatcher.DidNotReceive().SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>());
        }
        finally { File.Delete(file); File.Delete(script); File.Delete(opened); }
    }

    /// <summary>A scan kept the number of a renamed video, and Play went on to fail with "Video file not found".</summary>
    [Fact]
    public async Task ARenamedVideo_KeepsItsNumber_AndPlayOpensItAtItsNewPath()
    {
        var time = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var queue = new QueueService();
        CreateViewModel(queue);
        var item = Item(1);
        (item.Video.FileSize, item.Video.ModifiedAt) = (5, time);
        item.Script = new MediaItem { Id = 2, FullPath = "/v/1.funscript", Filename = "1", Extension = ".funscript", FileSize = 3, ModifiedAt = time, IsScript = true };
        avalonia.RunOnUiThread(() => { queue.Enqueue([item]); queue.JumpTo(0); });
        await Pump();
        _coordinator.State.Returns(PlaybackState.Stopped);
        _dispatcher.ClearReceivedCalls();
        _media.GetByIdsAsync(default!).ReturnsForAnyArgs(
        [
            new MediaItem { Id = 1, FullPath = "/v/new.mp4", Filename = "new", Extension = ".mp4", FileSize = 5, ModifiedAt = time },
            new MediaItem { Id = 2, FullPath = "/v/new.funscript", Filename = "new", Extension = ".funscript", FileSize = 3, ModifiedAt = time, IsScript = true },
        ]);

        Task followed = null!;
        avalonia.RunOnUiThread(() => followed = _player.FollowQueueAfterScanAsync());
        await Done(followed);
        await Pump();

        Assert.Equal("/v/new.mp4", queue.Items[0].Video.FullPath);
        Assert.Equal("/v/new.mp4", _player.CurrentVideoPath);
        Assert.Equal("/v/new.funscript", _player.CurrentScriptPath);
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<LoadMediaCommand>(), Arg.Any<CancellationToken>());

        avalonia.RunOnUiThread(() => _player.PlayPauseCommand.Execute(null));
        await LoadSent();
        await _dispatcher.Received(1).SendAsync(
            Arg.Is<LoadMediaCommand>(c => c.VideoPath == "/v/new.mp4" && c.ScriptPath == "/v/new.funscript"), Arg.Any<CancellationToken>());
    }

    /// <summary>The library was copied to another drive and the old folder removed: the copies were not found.</summary>
    [Fact]
    public async Task AQueuedVideo_WhoseRowIsGone_TakesTheCopy_WhileTheOldFileIsStillThere()
    {
        var old = Path.GetTempFileName();
        var copy = Path.GetTempFileName();
        try
        {
            var queue = new QueueService();
            var item = Item(1);
            item.Video.FullPath = old;
            item.Video.FileSize = 5;
            queue.Enqueue([item]);
            _media.GetByIdsAsync(default!).ReturnsForAnyArgs([]);
            _media.FindByFilenameAsync(item.Video.Filename, false).Returns([new MediaItem { Id = 9, FullPath = copy, Filename = item.Video.Filename, Extension = item.Video.Extension, FileSize = 5 }]);

            await queue.RemoveGoneAsync(_media);

            Assert.Equal(9, Assert.Single(queue.Items).Video.Id);
        }
        finally { File.Delete(old); File.Delete(copy); }
    }

    /// <summary>The old folder was removed while the copy was queued too: each video was then in the queue twice.</summary>
    [Fact]
    public async Task AQueuedVideo_WhoseCopyIsQueuedAlready_IsNotQueuedTwice()
    {
        var copy = Path.GetTempFileName();
        try
        {
            var queue = new QueueService();
            var item = Item(1);
            item.Video.FileSize = 5;
            var other = new MediaItem { Id = 9, FullPath = copy, Filename = item.Video.Filename, Extension = item.Video.Extension, FileSize = 5 };
            queue.Enqueue([item, new QueueItem { Video = other }]);
            _media.GetByIdsAsync(default!).ReturnsForAnyArgs([other]);
            _media.FindByFilenameAsync(item.Video.Filename, false).Returns([other]);

            await queue.RemoveGoneAsync(_media);

            Assert.Equal(9, Assert.Single(queue.Items).Video.Id);
        }
        finally { File.Delete(copy); }
    }

    /// <summary>Every start set the volume back to 80%.</summary>
    [Fact]
    public async Task TheVolume_IsThatOfLastTime_AndAChangeIsSaved()
    {
        _dispatcher.QueryAsync(Arg.Is<GetSettingQuery>(q => q.Key == "player_volume"), Arg.Any<CancellationToken>()).Returns("0.3");
        CreateViewModel();
        await VolumeRestored();
        await Pump();
        Assert.Equal(0.3, _player.Volume, 3);

        avalonia.RunOnUiThread(() => _player.Volume = 0.6);
        await Until(() => Waits.Calls(_dispatcher, "SendAsync") > 0 && _dispatcher.ReceivedCalls()
            .Any(call => call.GetArguments()[0] is SaveSettingCommand { Key: "player_volume" }), "the saved volume");
        await Task.Delay(700, TestContext.Current.CancellationToken); // saved once, not once more, also after the delay of a save
        await Pump();

        await _dispatcher.Received(1).SendAsync(new SaveSettingCommand("player_volume", "0.6"), Arg.Any<CancellationToken>());
    }

    /// <summary>The next video started and nothing said that one was left out.</summary>
    [Fact]
    public async Task AMissingQueuedFile_ThatIsSkipped_IsNamed()
    {
        _dispatcher.SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == "/v/1.mp4"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<HandyPlaylistPlayer.Core.Dispatching.Unit>(new FileNotFoundException("gone")));
        var queue = new QueueService();
        CreateViewModel(queue);
        avalonia.RunOnUiThread(() => { queue.Enqueue([Item(1), Item(2)]); queue.JumpTo(0); });
        await Until(() => _player.ErrorText.Contains("skipped"), "the name of the skipped video");

        Assert.Equal(2, queue.CurrentItem?.Video.Id);
        Assert.Contains("skipped", _player.ErrorText);
    }

    [Theory]
    [InlineData("last")] // nothing after it: the message must not turn up over a later video
    [InlineData("warning")] // a warning that must stay counts more
    public async Task TheSkipNotice_DoesNotStayOrCoverAWarning(string what)
    {
        if (what == "warning")
            _dispatcher.QueryAsync(Arg.Is<GetSettingQuery>(q => q.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<string?>(new IOException("locked")));
        _dispatcher.SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == "/v/1.mp4"), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<HandyPlaylistPlayer.Core.Dispatching.Unit>(new FileNotFoundException("gone")));
        var queue = new QueueService();
        CreateViewModel(queue);
        await Pump();
        avalonia.RunOnUiThread(() => { queue.Enqueue(what == "last" ? [Item(1)] : [Item(1), Item(2)]); queue.JumpTo(0); });
        await LoadSent();
        for (var i = 0; i < 5; i++) await Pump();
        if (what == "last")
        {
            avalonia.RunOnUiThread(() => { queue.Enqueue([Item(2)]); queue.JumpTo(1); });
            for (var i = 0; i < 5; i++) await Pump();
        }

        await Until(() => queue.CurrentItem?.Video.Id == 2 && (what != "warning" || _player.ErrorText.Contains("speed limit")),
            "the next video, and its warning");
        Assert.Equal(2, queue.CurrentItem?.Video.Id);
        Assert.DoesNotContain("skipped", _player.ErrorText);
        if (what == "warning") Assert.Contains("speed limit", _player.ErrorText);
    }

    /// <summary>Muted, a new highest volume was not kept: unmuted after a restart it was twice as loud.</summary>
    [Fact]
    public async Task ANewHighestVolume_WhileMuted_IsKeptForTheNextStart()
    {
        CreateViewModel();
        await VolumeRestored();
        avalonia.RunOnUiThread(() =>
        {
            _player.Volume = 0.4;
            _player.HandleToggleMute();
        });
        await _player.SaveVolumeAsync();

        avalonia.RunOnUiThread(() => _player.RescaleVolume(0.5));
        await _player.SaveVolumeAsync();

        await _dispatcher.Received(1).SendAsync(new SaveSettingCommand("player_volume", "-0.2"), Arg.Any<CancellationToken>());
    }

    /// <summary>A muted start lost the level, and the save waited on the thread of the window.</summary>
    [Fact]
    public async Task Mute_KeepsTheLevel_AndTheVolumeIsSavedAtCloseAwayFromTheWindow()
    {
        _dispatcher.QueryAsync(Arg.Is<GetSettingQuery>(q => q.Key == "player_volume"), Arg.Any<CancellationToken>()).Returns("-0.2");
        bool? onWindowThread = null;
        _dispatcher.When(x => x.SendAsync(Arg.Is<SaveSettingCommand>(c => c.Key == "player_volume"), Arg.Any<CancellationToken>()))
            .Do(_ => onWindowThread = Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
        CreateViewModel();
        await VolumeRestored();
        await Pump();
        Assert.Equal(0, _player.Volume);

        avalonia.RunOnUiThread(() => _player.HandleToggleMute());
        Assert.Equal(0.2, _player.Volume, 3);
        avalonia.RunOnUiThread(() => _player.HandleToggleMute());
        Task closing = null!;
        avalonia.RunOnUiThread(() => closing = _player.SaveVolumeAsync()); // at once, as when the app closes
        await Done(closing);

        await _dispatcher.Received(1).SendAsync(new SaveSettingCommand("player_volume", "-0.2"), Arg.Any<CancellationToken>());
        Assert.False(onWindowThread);
    }

    /// <summary>The range was not kept, and after a restart the device used the old, wider one without a word.</summary>
    [Fact]
    public async Task ScriptSettingsThatCannotBeSaved_AreSaid_UntilASaveWorks()
    {
        _dispatcher.SendAsync(Arg.Is<SaveSettingCommand>(c => c.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<HandyPlaylistPlayer.Core.Dispatching.Unit>(new IOException("full")),
                Task.FromResult(default(HandyPlaylistPlayer.Core.Dispatching.Unit)));
        CreateViewModel();
        await Pump();

        avalonia.RunOnUiThread(() => _player.OverrideControls.RangeMax = 70);
        await _player.OverrideControls.SaveSettingsAsync();
        await Pump();
        Assert.Contains("could not be saved", _player.ErrorText);

        await _player.OverrideControls.SaveSettingsAsync(); // tried again
        await Pump();
        Assert.Equal("", _player.ErrorText);
    }

    /// <summary>The old value put back was not written, so the warning stayed for ever.</summary>
    [Fact]
    public async Task AFailedSave_OfTheScriptSettings_IsRepeated_WhenTheOldValueIsBack()
    {
        _dispatcher.SendAsync(Arg.Is<SaveSettingCommand>(c => c.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(default(HandyPlaylistPlayer.Core.Dispatching.Unit)),
                Task.FromException<HandyPlaylistPlayer.Core.Dispatching.Unit>(new IOException("full")),
                Task.FromResult(default(HandyPlaylistPlayer.Core.Dispatching.Unit)));
        CreateViewModel();
        await Pump();
        avalonia.RunOnUiThread(() => _player.OverrideControls.RangeMax = 90);
        await _player.OverrideControls.SaveSettingsAsync();
        avalonia.RunOnUiThread(() => _player.OverrideControls.RangeMax = 70);
        await _player.OverrideControls.SaveSettingsAsync();
        await Pump();
        Assert.Contains("could not be saved", _player.ErrorText);

        avalonia.RunOnUiThread(() => _player.OverrideControls.RangeMax = 90);
        await _player.OverrideControls.SaveSettingsAsync();
        await Pump();
        Assert.Equal("", _player.ErrorText);
    }

    /// <summary>Two writes ran beside each other: the older range could land last, and was used after a restart.</summary>
    [Fact]
    public async Task ScriptSettings_AreWrittenOneAfterAnother()
    {
        var first = new TaskCompletionSource<HandyPlaylistPlayer.Core.Dispatching.Unit>();
        var written = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _dispatcher.SendAsync(Arg.Is<SaveSettingCommand>(c => c.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                written.Enqueue(ci.Arg<SaveSettingCommand>().Value);
                return written.Count == 1 ? first.Task : Task.FromResult(default(HandyPlaylistPlayer.Core.Dispatching.Unit));
            });
        CreateViewModel();
        await Pump();
        Task older = null!, newer = null!;
        avalonia.RunOnUiThread(() =>
        {
            _player.OverrideControls.RangeMax = 70;
            older = _player.OverrideControls.SaveSettingsAsync();
            _player.OverrideControls.RangeMax = 50;
            newer = _player.OverrideControls.SaveSettingsAsync();
        });
        await Until(() => !written.IsEmpty, "the first write");
        await Task.Delay(300, TestContext.Current.CancellationToken); // the newer one must wait for it
        Assert.Single(written);

        first.SetResult(default);
        await Done(Task.WhenAll(older, newer));
        Assert.Equal(2, written.Count);
        Assert.Contains("\"RangeMax\":50", written.Last());
    }

    /// <summary>The range and the speed limit were not read: the defaults must not be saved over them.</summary>
    [Fact]
    public async Task ScriptSettingsThatCannotBeRead_AreNotOverwritten_AndItIsSaid()
    {
        _dispatcher.QueryAsync(Arg.Is<GetSettingQuery>(q => q.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string?>(new IOException("locked")));
        CreateViewModel();
        await Pump();

        avalonia.RunOnUiThread(() => _player.OverrideControls.RangeMax = 70);
        await _player.OverrideControls.SaveSettingsAsync();

        await _dispatcher.DidNotReceive().SendAsync(Arg.Is<SaveSettingCommand>(c => c.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>());
        Assert.Contains("speed limit", _player.ErrorText);
        Assert.Contains("not be kept", _player.ErrorText);

        // A device problem that is solved must not take the warning with it.
        avalonia.RunOnUiThread(() =>
        {
            var show = typeof(PlayerViewModel).GetMethod("ShowDeviceProblem", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            show.Invoke(_player, ["Could not connect"]);
            show.Invoke(_player, [null]);
        });
        Assert.Contains("speed limit", _player.ErrorText);
    }

    /// <summary>Closing waited for nothing while the write of a moment ago was still on its way.</summary>
    [Fact]
    public async Task SavingTheScriptSettingsAgain_WaitsForTheWriteThatRuns()
    {
        var written = new TaskCompletionSource<HandyPlaylistPlayer.Core.Dispatching.Unit>();
        _dispatcher.SendAsync(Arg.Is<SaveSettingCommand>(c => c.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>()).Returns(written.Task);
        CreateViewModel();
        await Pump();
        avalonia.RunOnUiThread(() => _player.OverrideControls.RangeMax = 70);

        var first = _player.OverrideControls.SaveSettingsAsync();
        var atClose = _player.OverrideControls.SaveSettingsAsync();

        Assert.False(atClose.IsCompleted);
        written.SetResult(default);
        await Done(Task.WhenAll(first, atClose));
    }

    /// <summary>Another video's script with the same name and size was taken for the moved one: Delete then deleted it.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(60, false)]
    public async Task AMovedScriptOfTheQueue_IsTheSameOnlyWithTheSameTime(int secondsLater, bool taken)
    {
        var video = Path.GetTempFileName();
        var script = Path.GetTempFileName();
        try
        {
            var time = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var queue = new QueueService();
            var item = Item(1);
            item.Video.FileSize = 5;
            item.Script = new MediaItem { Id = 2, FullPath = "/v/1.funscript", Filename = "1", Extension = ".funscript", FileSize = 3, ModifiedAt = time, IsScript = true };
            queue.Enqueue([item]);
            _media.GetByIdsAsync(default!).ReturnsForAnyArgs([]);
            _media.FindByFilenameAsync(item.Video.Filename, false).Returns([new MediaItem { Id = 9, FullPath = video, Filename = item.Video.Filename, Extension = ".mp4", FileSize = 5 }]);
            _media.FindByFilenameAsync("1", true).Returns([new MediaItem { Id = 8, FullPath = script, Filename = "1", Extension = ".funscript", FileSize = 3, ModifiedAt = time.AddSeconds(secondsLater), IsScript = true }]);

            await queue.RemoveGoneAsync(_media);

            Assert.Equal(taken ? 8 : 2, queue.Items[0].Script!.Id);
        }
        finally { File.Delete(video); File.Delete(script); }
    }

    /// <summary>The library was emptied or lost a folder: its videos stayed in the queue, with numbers that no longer exist.</summary>
    [Fact]
    public async Task VideosThatLeftTheLibrary_LeaveTheQueue()
    {
        var queue = new QueueService();
        queue.Enqueue([Item(1), Item(2), Item(0)]); // 0: opened as a file of its own
        _media.GetByIdsAsync(default!).ReturnsForAnyArgs([Item(2).Video]);
        await queue.RemoveGoneAsync(_media);
        Assert.Equal([2, 0], queue.Items.Select(q => q.Video.Id));

        // The drive got another letter, and the folder of the old one was removed: the same video has another number.
        var file = Path.GetTempFileName();
        try
        {
            queue.Items[0].Video.FileSize = 5;
            _media.GetByIdsAsync(default!).ReturnsForAnyArgs([]);
            _media.FindByFilenameAsync("2.mp4", false).Returns([new MediaItem { Id = 9, FullPath = file, Filename = "2.mp4", Extension = ".mp4", FileSize = 5 }]);
            await queue.RemoveGoneAsync(_media);
            Assert.Equal([9, 0], queue.Items.Select(q => q.Video.Id));
        }
        finally { File.Delete(file); }
    }

    /// <summary>The load looked for its saved position in that moment, and then played the pattern.</summary>
    [Fact]
    public async Task APattern_AtTheEndOfALoad_IsNotPlayedByThatLoad()
    {
        var reading = new TaskCompletionSource<MediaItem?>();
        var opened = HoldLoad(1);
        await PlayFromAQueue();
        _media.GetByIdAsync(1).Returns(reading.Task);
        opened.SetResult(Unit.Value);
        await Pump();
        _coordinator.IsPatternMode.Returns(true);
        reading.SetResult(Item(1, 60_000).Video);
        await Pump();
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>());
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlayWithoutAVideo_AsksForOne()
    {
        CreateViewModel();
        avalonia.RunOnUiThread(() => _player.PlayPauseCommand.Execute(null));
        await Pump();
        Assert.Equal("Open a video first", _player.StatusText);
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Swedish and some other languages write another minus, which the video engine does not know.</summary>
    [Fact]
    public void PictureBelowZero_WorksInEveryLanguage()
    {
        CreateViewModel();
        avalonia.RunOnUiThread(() =>
        {
            var before = System.Globalization.CultureInfo.CurrentCulture;
            var swedish = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            swedish.NumberFormat.NegativeSign = "\u2212";
            System.Globalization.CultureInfo.CurrentCulture = swedish;
            try
            {
                (_player.Brightness, _player.Contrast, _player.Saturation, _player.Gamma, _player.Hue) = (-1, -2, -3, -4, -5);
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = before; }
        });
        foreach (var (name, value) in new[] { ("brightness", "-1"), ("contrast", "-2"), ("saturation", "-3"), ("gamma", "-4"), ("hue", "-5") })
            _mpv.Received(1).SetLiveProperty(name, value);
    }

    [Fact]
    public void TheSpeedButtons_StopAtTheEnds()
    {
        CreateViewModel();
        avalonia.RunOnUiThread(() =>
        {
            var changes = 0;
            _player.IncreaseSpeedCommand.CanExecuteChanged += (_, _) => changes++;
            while (_player.CanIncreaseSpeed) _player.IncreaseSpeedCommand.Execute(null);
            Assert.False(_player.IncreaseSpeedCommand.CanExecute(null));
            Assert.True(changes > 0); // the button hears it
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingThePlayingVideo_StopsIt_AndKeepsItsPosition(bool clear)
    {
        var queue = await PlayFromAQueue();
        avalonia.RunOnUiThread(() =>
        {
            _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 123_000L);
            Dispatcher.UIThread.RunJobs();
            _media.ClearReceivedCalls();
            _player.OverrideControls.Presets.Add(new Preset { Id = 2, PlaylistId = 5, RangeMax = 60 });
            _player.OverrideControls.ApplyPlaylistPreset(5);
            _player.LoopStartMs = 1000;
            if (clear) queue.Clear();
            else queue.Remove(0);
        });
        await Pump();
        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 0L); // stopping goes back to 0
        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 123_000L); // one that was on its way
        await Pump();
        _coordinator.Received(1).ForgetVideo();
        Assert.Null(_player.LoopStartMs);

        await _dispatcher.Received(1).SendAsync(Arg.Any<StopPlaybackCommand>(), Arg.Any<CancellationToken>());
        await _media.Received(1).SaveLastPositionAsync(1, 123_000);
        await _media.DidNotReceive().SaveLastPositionAsync(1, 0);
        Assert.Empty(_player.CurrentVideoPath);
        Assert.Equal(100, _player.OverrideControls.RangeMax); // the playlist is over
        // Its picture, length and tracks went with it
        await _mpv.Received(1).StopAsync();
        Assert.Equal(("00:00 / 00:00", 0d), (_player.TimeDisplay, _player.SeekPosition));
        Assert.Empty(_player.AudioTracks);

        // The video engine still has it, but Play must not start it again
        avalonia.RunOnUiThread(() => _player.PlayPauseCommand.Execute(null));
        await Pump();
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
        Assert.Equal("Open a video first", _player.StatusText);
    }

    [Fact]
    public async Task ClearingTheQueue_WhileTheRemovalStillStops_StillUnloadsThePicture()
    {
        var queue = await PlayFromAQueue();
        var stopping = new TaskCompletionSource<Unit>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.SendAsync(Arg.Any<StopPlaybackCommand>(), Arg.Any<CancellationToken>()).Returns(stopping.Task);

        avalonia.RunOnUiThread(() =>
        {
            queue.Remove(0);
            queue.Clear();
        });
        stopping.SetResult(default);
        await Until(() => Waits.Calls(_mpv, nameof(IVideoPlayer.StopAsync)) > 0, "the unload");
    }

    /// <summary>Play during the load of a video that was removed brought the video and its script back.</summary>
    [Fact]
    public async Task Play_DuringTheLoadOfARemovedVideo_DoesNothing()
    {
        var queue = new QueueService();
        CreateViewModel(queue);
        HoldLoad(1);
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(1)]);
            queue.JumpTo(0);
        });
        await Pump();
        avalonia.RunOnUiThread(() => queue.Remove(0));
        await Pump();

        avalonia.RunOnUiThread(() => _player.PlayPauseCommand.Execute(null));
        await Pump();

        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A video that cannot be opened showed the length of the one before.</summary>
    [Fact]
    public async Task AFailedLoad_ShowsNoLengthOfTheVideoBefore()
    {
        var queue = new QueueService();
        CreateViewModel(queue);
        var second = HoldLoad(2);
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(1), Item(2)]);
            queue.JumpTo(0);
        });
        await Pump();
        _coordinator.DurationMs.Returns(600_000);
        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 60_000L);
        await Pump();
        avalonia.RunOnUiThread(() => queue.JumpTo(1));
        await Pump();

        second.SetException(new InvalidOperationException("broken file"));
        await Until(() => _player.ErrorText.Length > 0, "the error");

        Assert.Equal("00:00 / 00:00", _player.TimeDisplay);
    }

    /// <summary>A restored video on a drive that is back played without its script, and nothing was saved.</summary>
    [Fact]
    public async Task Play_AfterAFailedLoad_LoadsTheVideoAgain()
    {
        var queue = new QueueService();
        CreateViewModel(queue);
        var first = HoldLoad(1);
        avalonia.RunOnUiThread(() => { queue.Enqueue([Item(1)]); queue.JumpTo(0); });
        await Pump();
        first.SetException(new FileNotFoundException("the drive is away"));
        await Until(() => _player.ErrorText.Length > 0, "the error");
        _dispatcher.SendAsync(Arg.Any<LoadMediaCommand>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(default(Unit)));
        _dispatcher.ClearReceivedCalls();

        avalonia.RunOnUiThread(() => _player.PlayPauseCommand.Execute(null));
        await LoadSent();
    }

    /// <summary>The device still moves on a bad network: a second press on Pause must not start the video again.</summary>
    [Fact]
    public async Task PlayPause_WhileTheDeviceHasNotTakenTheStop_PausesAgain()
    {
        await PlayFromAQueue();
        _coordinator.State.Returns(PlaybackState.Paused);
        avalonia.RunOnUiThread(() =>
        {
            _player.IsStopWarningShown = true;
            _player.PlayPauseCommand.Execute(null);
        });
        await Pump();

        await _dispatcher.Received(1).SendAsync(Arg.Is<PlayPauseCommand>(c => c.IsCurrentlyPlaying), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SavingAnEmptyQueue_SaysSo()
    {
        var panel = new QueuePanelViewModel(new QueueService(), _dispatcher);

        await panel.SaveAsPlaylistCommand.ExecuteAsync(null);

        Assert.Equal("The queue is empty", panel.SaveStatus);
    }

    [Fact]
    public async Task ReplacingTheQueue_PlaysTheNewVideo_WithoutAStop()
    {
        var queue = await PlayFromAQueue();

        avalonia.RunOnUiThread(() =>
        {
            queue.Clear();
            queue.Enqueue([Item(2), Item(3)]);
            queue.Next();
        });
        await Pump();

        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<StopPlaybackCommand>(), Arg.Any<CancellationToken>());
        await _dispatcher.Received(1).SendAsync(Arg.Any<LoadMediaCommand>(), Arg.Any<CancellationToken>());
        Assert.Equal("/v/2.mp4", _player.CurrentVideoPath);
    }

    [Fact]
    public async Task MissingFileOfAPausedSession_IsSkipped_WithoutPlayingTheNextVideo()
    {
        var queue = new QueueService();
        CreateViewModel(queue);
        HoldLoad(1).SetException(new FileNotFoundException());

        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(1), Item(2)]);
            _player.LoadNextItemPaused = true;
            queue.JumpTo(0);
        });
        await Until(() => _player.CurrentVideoPath == "/v/2.mp4", "the next video");
        await Pump();

        Assert.Equal("/v/2.mp4", _player.CurrentVideoPath);
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoadNextItemPaused_LoadsWithoutPlaying_OnlyOnce()
    {
        CreateViewModel();
        _player.LoadNextItemPaused = true;

        Select(Item(1));
        await Pump();
        await _dispatcher.Received(1).SendAsync(Arg.Any<LoadMediaCommand>(), Arg.Any<CancellationToken>());
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());

        Select(Item(2));
        await Pump();
        await _dispatcher.Received(1).SendAsync(Arg.Is<PlayPauseCommand>(p => !p.IsCurrentlyPlaying), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stop_KeepsTheSavedPosition()
    {
        CreateViewModel();
        Select(Item(1));
        await Pump();
        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 120_000L);
        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 0L); // stop goes back to the start
        await Pump();
        Select(Item(2));
        await Pump();

        await _media.Received(1).SaveLastPositionAsync(1, 120_000);
        await _media.DidNotReceive().SaveLastPositionAsync(1, 0);
    }

    [Fact]
    public async Task SaveProgress_WhenTheAppCloses_KeepsThePosition_AndIgnoresTheStopThatFollows()
    {
        CreateViewModel();
        Select(Item(1));
        await Pump();
        var saving = Task.CompletedTask;
        avalonia.RunOnUiThread(() =>
        {
            _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 123_000L);
            Dispatcher.UIThread.RunJobs();
            _media.ClearReceivedCalls();
            saving = _player.SaveProgressAsync();
        });
        await Done(saving);
        await _media.Received(1).SaveLastPositionAsync(1, 123_000);
        _media.ClearReceivedCalls();

        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 0L); // stopping goes back to 0

        await _media.DidNotReceive().SaveLastPositionAsync(Arg.Any<int>(), Arg.Any<long?>());
    }

    [Fact]
    public async Task SaveProgress_BeforeTheResumePositionIsReached_KeepsTheSavedPosition()
    {
        CreateViewModel();
        var saved = new TaskCompletionSource<MediaItem?>();
        _media.GetByIdAsync(1).Returns(saved.Task);
        Select(Item(1, position: 200_000));
        await Pump();
        var saving = Task.CompletedTask;

        avalonia.RunOnUiThread(() => saving = _player.SaveProgressAsync());
        await Done(saving);

        await _media.DidNotReceive().SaveLastPositionAsync(Arg.Any<int>(), Arg.Any<long?>());
        saved.SetResult(null);
    }

    [Fact]
    public async Task IsVideoPlaying_IsFalse_WhileAPatternRuns()
    {
        CreateViewModel();
        Select(Item(1));
        await Pump();
        _coordinator.State.Returns(PlaybackState.Playing);
        Assert.True(_player.IsVideoPlaying);

        _coordinator.CurrentScript.Returns(new FunscriptDocument { Actions = [new FunscriptAction(0, 0)] });

        Assert.False(_player.IsVideoPlaying);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenScript_KeepsThePositionAndWhetherItPlays(bool playing)
    {
        CreateViewModel();
        Select(Item(1));
        await Pump();
        _coordinator.State.Returns(playing ? PlaybackState.Playing : PlaybackState.Paused);
        _dispatcher.ClearReceivedCalls();
        var done = Task.CompletedTask;

        avalonia.RunOnUiThread(() =>
        {
            _player.SeekPosition = 42_000;
            done = _player.UseScriptAsync("/v/other.funscript");
        });
        await Pump();
        await Done(done);

        await _dispatcher.Received(1).SendAsync(new LoadMediaCommand("/v/1.mp4", "/v/other.funscript"), Arg.Any<CancellationToken>());
        await _dispatcher.Received(1).SendAsync(new SeekCommand(42_000), Arg.Any<CancellationToken>());
        await _dispatcher.Received(playing ? 1 : 0).SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PlaybackState.Stopped)]
    [InlineData(PlaybackState.Paused)]
    public async Task OpenScript_WhenStopOrPauseIsPressedDuringTheLoad_DoesNotPlay(PlaybackState after)
    {
        CreateViewModel();
        Select(Item(1));
        await Pump();
        _coordinator.State.Returns(PlaybackState.Playing);
        _dispatcher.ClearReceivedCalls();
        var hold = HoldLoad(1);
        var done = Task.CompletedTask;

        avalonia.RunOnUiThread(() =>
        {
            _player.SeekPosition = 42_000;
            done = _player.UseScriptAsync("/v/other.funscript");
        });
        Assert.Equal("Script: other.funscript", _player.ScriptName); // still loading: not "cannot be read"
        _coordinator.StopCount.Returns(1);
        _coordinator.State.Returns(after);
        hold.SetResult(Unit.Value);
        await Pump();
        await Done(done);

        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
        await _dispatcher.Received(after == PlaybackState.Paused ? 1 : 0).SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>());
        Assert.Contains("cannot be read", _player.ScriptName, StringComparison.Ordinal); // the fake loads no script
    }

    /// <summary>The load ends the pause, so the video stayed at 0:00.</summary>
    [Fact]
    public async Task OpenScript_WhenPausedBeforeTheLoad_GoesBackToThePlace()
    {
        CreateViewModel();
        Select(Item(1));
        await Pump();
        _coordinator.State.Returns(PlaybackState.Playing);
        _dispatcher.ClearReceivedCalls();
        var offset = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.QueryAsync(Arg.Is<GetSettingQuery>(q => q.Key == SettingKeys.DefaultOffsetMs), Arg.Any<CancellationToken>()).Returns(offset.Task);
        var hold = HoldLoad(1);
        var done = Task.CompletedTask;
        avalonia.RunOnUiThread(() =>
        {
            _player.SeekPosition = 42_000;
            done = _player.UseScriptAsync("/v/other.funscript");
        });
        _coordinator.StopCount.Returns(1);
        _coordinator.State.Returns(PlaybackState.Paused);
        offset.SetResult(null);
        await LoadSent();
        _coordinator.State.Returns(PlaybackState.Stopped);
        hold.SetResult(Unit.Value);
        await Pump();
        await Done(done);

        await _dispatcher.Received(1).SendAsync(Arg.Is<SeekCommand>(c => c.PositionMs == 42_000), Arg.Any<CancellationToken>());
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OpenScript_WhenAPatternStartsDuringTheLoad_LeavesThePattern()
    {
        CreateViewModel();
        Select(Item(1));
        await Pump();
        _coordinator.State.Returns(PlaybackState.Playing);
        _dispatcher.ClearReceivedCalls();
        var hold = HoldLoad(1);
        var done = Task.CompletedTask;
        avalonia.RunOnUiThread(() =>
        {
            _player.SeekPosition = 42_000;
            done = _player.UseScriptAsync("/v/other.funscript");
        });
        _coordinator.IsPatternMode.Returns(true);
        hold.SetResult(Unit.Value);
        await Pump();
        await Done(done);

        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>());
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacingARestoredLoad_KeepsTheVisibilityCheck(bool changeScript)
    {
        var queue = new QueueService();
        CreateViewModel(queue);
        var first = HoldLoad(1);
        var second = HoldLoad(2);
        var replacement = new TaskCompletionSource<Unit>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.SendAsync(new LoadMediaCommand("/v/1.mp4", "/v/other.funscript"),
            Arg.Any<CancellationToken>()).Returns(replacement.Task);
        avalonia.RunOnUiThread(() =>
        {
            _player.LoadNextItemOnlyIfSeen = true;
            queue.Enqueue([Item(1), Item(2)]);
            queue.JumpTo(0);
        });
        await LoadSent();
        var changed = Task.CompletedTask;
        avalonia.RunOnUiThread(() =>
        {
            if (changeScript) changed = _player.UseScriptAsync("/v/other.funscript");
            else queue.Remove(0);
            _player.IsVideoVisible = false;
        });
        first.SetResult(Unit.Value);
        second.SetResult(Unit.Value);
        replacement.SetResult(Unit.Value);
        await Done(changed);
        await Until(() => !_player.IsLoading);
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The video was opened twice at once; the saved position was lost and the script called unreadable.</summary>
    [Fact]
    public async Task OpenScript_WhileTheVideoStillOpens_OpensItWithThatScript_AtTheSavedPosition()
    {
        CreateViewModel();
        var hold = HoldLoad(1);
        Select(Item(1, position: 123_000));
        await Pump();
        var again = new TaskCompletionSource<Unit>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.SendAsync(new LoadMediaCommand("/v/1.mp4", "/v/other.funscript"), Arg.Any<CancellationToken>()).Returns(again.Task);

        var done = Task.CompletedTask;
        avalonia.RunOnUiThread(() => done = _player.UseScriptAsync("/v/other.funscript"));
        await Pump();
        hold.SetResult(Unit.Value); // the first one ends because of the second
        await Pump();
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());

        again.SetResult(Unit.Value);
        await Pump();
        await Done(done);
        await _dispatcher.Received(1).SendAsync(new SeekCommand(123_000), Arg.Any<CancellationToken>());
        await _dispatcher.Received(1).SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlayPause_WhileTheVideoWaitsForData_Pauses()
    {
        CreateViewModel();
        Select(Item(1));
        await Pump();
        _coordinator.State.Returns(PlaybackState.Buffering);
        await _player.PlayPauseCommand.ExecuteAsync(null);
        await _dispatcher.Received(1).SendAsync(new PlayPauseCommand(true), Arg.Any<CancellationToken>());
        Assert.True(_player.IsPlaying);
    }

    [Fact]
    public async Task OpenScript_WithoutAVideo_SaysWhatToDo()
    {
        CreateViewModel();
        await _player.UseScriptAsync("/v/other.funscript");
        Assert.Contains("Open a video first", _player.ErrorText, StringComparison.Ordinal);
        Assert.Empty(_player.ScriptName);
    }

    [Fact]
    public async Task SkippingDuringALoad_PlaysOnlyTheLastTrack()
    {
        CreateViewModel();
        var first = HoldLoad(1);
        var second = HoldLoad(2);

        Select(Item(1));
        await Pump();
        Select(Item(2));
        await Pump();
        first.SetResult(Unit.Value);
        await Pump();
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());

        second.SetResult(Unit.Value);
        await Pump();
        await _dispatcher.Received(1).SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
        Assert.Equal("/v/2.mp4", _player.CurrentVideoPath);
    }

    [Fact]
    public async Task StopDuringALoad_DoesNotStartPlaybackAfterwards()
    {
        CreateViewModel();
        var load = HoldLoad(1);
        Select(Item(1));
        await Pump();

        _coordinator.StopCount.Returns(1);
        load.SetResult(Unit.Value);
        await Pump();

        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PositionReportedDuringALoad_IsNotSavedForTheNewVideo()
    {
        CreateViewModel();
        _coordinator.DurationMs.Returns(600_000);
        HoldLoad(2).SetResult(Unit.Value);
        Select(Item(2));
        await Pump();
        HoldLoad(3);
        avalonia.RunOnUiThread(() => _player.SeekPosition = 120_000);

        Select(Item(3));
        await Pump();
        _coordinator.PositionChanged += Raise.Event<EventHandler<long>>(_coordinator, 125_000L); // still video 2
        await Pump();

        await _media.Received(1).SaveLastPositionAsync(2, 120_000);
        await _media.DidNotReceive().SaveLastPositionAsync(3, Arg.Any<long?>());
    }

    /// <summary>The position is saved every five seconds, and the clearing at the end can come later than the new load.</summary>
    [Fact]
    public async Task Repeat_BeginsAtTheStart_NotNearTheEnd()
    {
        var queue = new QueueService { RepeatMode = RepeatMode.RepeatOne };
        CreateViewModel(queue);
        _media.GetByIdAsync(1).Returns(Item(1, position: 580_000).Video);
        avalonia.RunOnUiThread(() =>
        {
            queue.Enqueue([Item(1)]);
            queue.JumpTo(0);
        });
        await Pump();
        await _dispatcher.Received(1).SendAsync(new SeekCommand(580_000), Arg.Any<CancellationToken>());
        _dispatcher.ClearReceivedCalls();

        avalonia.RunOnUiThread(() => _coordinator.MediaEnded += Raise.Event());
        await Pump();

        await _dispatcher.Received(1).SendAsync(Arg.Any<LoadMediaCommand>(), Arg.Any<CancellationToken>());
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>());
    }

    private static MediaItem Script(int id) => new()
    {
        Id = id, FullPath = $"/v/{id}.funscript", Filename = $"{id}.funscript", Extension = ".funscript", IsScript = true
    };

    /// <summary>"Save to video" stored the offset of the opened script with the pair of the first one.</summary>
    [Fact]
    public async Task OpenScript_IsNotTheScriptOfThePair()
    {
        CreateViewModel();
        var item = Item(1);
        item.Script = Script(7);
        _pairs.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 7, OffsetMs = -120 });
        Select(item);
        await Pump();
        Assert.Equal((7, -120), (_player.OverrideControls.CurrentScriptId, _player.OverrideControls.OffsetMs));

        await UseScript("/v/other.funscript");
        Assert.Equal((0, 0), (_player.OverrideControls.CurrentScriptId, _player.OverrideControls.OffsetMs));

        await UseScript("/v/7.funscript");
        Assert.Equal((7, -120), (_player.OverrideControls.CurrentScriptId, _player.OverrideControls.OffsetMs));
    }

    [Fact]
    public async Task TheOffsetOfTheVideoBefore_ThatComesLate_IsNotUsed()
    {
        CreateViewModel();
        var item = Item(1);
        item.Script = Script(7);
        var slow = new TaskCompletionSource<Pairing?>();
        _pairs.GetForVideoAsync(1).Returns(slow.Task);
        var late = Task.CompletedTask;
        avalonia.RunOnUiThread(() => late = _player.ApplyPairingOffsetAsync(item));

        Select(Item(2));
        await Pump();
        avalonia.RunOnUiThread(() => slow.SetResult(new Pairing { VideoFileId = 1, ScriptFileId = 7, OffsetMs = -120 }));
        await Pump();
        await Done(late);

        Assert.Equal(0, _player.OverrideControls.OffsetMs);
    }

    private async Task UseScript(string path)
    {
        var done = Task.CompletedTask;
        avalonia.RunOnUiThread(() => done = _player.UseScriptAsync(path));
        await Pump();
        await Done(done);
    }

    [Fact]
    public async Task AVideoThatGotAnotherScriptWhileItWaitedInTheQueue_PlaysThatOne()
    {
        CreateViewModel();
        var item = Item(1);
        item.Script = Script(7);
        _pairs.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 8 });
        _media.GetByIdAsync(8).Returns(Script(8));

        Select(item);
        await Pump();

        await _dispatcher.Received(1).SendAsync(new LoadMediaCommand("/v/1.mp4", "/v/8.funscript"), Arg.Any<CancellationToken>());
        Assert.Equal(8, _player.OverrideControls.CurrentScriptId);
    }

    /// <summary>"Relocate" keeps the ids, so the queue went on with the old paths.</summary>
    [Fact]
    public async Task AVideoWhoseFilesWereMovedWhileItWaitedInTheQueue_PlaysFromTheNewPlace()
    {
        CreateViewModel();
        var item = Item(1);
        item.Script = Script(7);
        _pairs.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 7 });
        _media.GetByIdAsync(1).Returns(new MediaItem { Id = 1, FullPath = "/new/1.mp4" });
        _media.GetByIdAsync(7).Returns(new MediaItem { Id = 7, FullPath = "/new/7.funscript", IsScript = true });

        Select(item);
        await Pump();

        await _dispatcher.Received(1).SendAsync(new LoadMediaCommand("/new/1.mp4", "/new/7.funscript"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resume_UsesThePositionSavedLast_NotTheOneInTheQueue()
    {
        CreateViewModel();
        HoldLoad(1).SetResult(Unit.Value);
        _media.GetByIdAsync(1).Returns(Item(1, position: 200_000).Video);

        Select(Item(1, position: 50_000));
        await Pump();

        await _dispatcher.Received(1).SendAsync(Arg.Is<SeekCommand>(c => c.PositionMs == 200_000), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeviceProblems_AreShown_AndDisappearWhenSolved()
    {
        CreateViewModel();
        void State(DeviceConnectionState state) => _coordinator.DeviceStateChanged +=
            Raise.Event<EventHandler<DeviceConnectionState>>(_coordinator, state);

        _coordinator.DeviceState.Returns(DeviceConnectionState.Error);
        State(DeviceConnectionState.Error);
        await Pump();
        Assert.Equal(PlayerViewModel.ConnectionLostText, _player.ErrorText);
        Select(Item(1)); // the next video does not solve it
        await Pump();
        Assert.Equal(PlayerViewModel.ConnectionLostText, _player.ErrorText);
        _coordinator.ScriptSetupFailed.Returns(true); // it was so before the connection was lost
        _coordinator.DeviceState.Returns(DeviceConnectionState.Connected);
        State(DeviceConnectionState.Connected);
        await Pump();
        Assert.Equal(PlayerViewModel.ScriptNotOnDeviceText, _player.ErrorText);
        _coordinator.ScriptSetupFailed.Returns(false);
        State(DeviceConnectionState.Connected);
        await Pump();
        Assert.Empty(_player.ErrorText);

        _coordinator.ScriptSetupFailed.Returns(true);
        _coordinator.ScriptSetupFailedChanged += Raise.Event<EventHandler>(_coordinator, EventArgs.Empty);
        await Pump();
        Assert.Equal(PlayerViewModel.ScriptNotOnDeviceText, _player.ErrorText);

        avalonia.RunOnUiThread(() => _player.ErrorText = "Something else"); // another message stays
        _coordinator.ScriptSetupFailed.Returns(false);
        _coordinator.ScriptSetupFailedChanged += Raise.Event<EventHandler>(_coordinator, EventArgs.Empty);
        await Pump();
        Assert.Equal("Something else", _player.ErrorText);
    }

    /// <summary>The next video started, and moved the device, when Emergency Stop came in the same moment as the end.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheEndOfAVideo_StartsTheNext_UnlessAStopCameMeanwhile(bool stopped)
    {
        CreateViewModel();
        _queue.Items.Returns(new ObservableCollection<QueueItem> { Item(1), Item(2) });
        Select(Item(1));
        await Pump();
        avalonia.RunOnUiThread(() =>
        {
            _coordinator.MediaEnded += Raise.Event<EventHandler>(_coordinator, EventArgs.Empty);
            if (stopped) _coordinator.StopCount.Returns(1);
        });
        await Pump();

        _queue.Received(stopped ? 0 : 1).Next();
    }

    [Fact]
    public async Task Calibration_EndsWithoutANewMovement_AfterAnEmergencyStop()
    {
        CreateViewModel();
        _dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        var api = new MovementCounter();
        var handy = new HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new HandyPlaylistPlayer.Devices.HandyApi.ServerTimeSyncService(NullLogger<HandyPlaylistPlayer.Devices.HandyApi.ServerTimeSyncService>.Instance),
            NullLogger<HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient>.Instance, () => api);
        handy.SetConnectionKey("test-key");
        Assert.True(await handy.ConnectAsync(TestContext.Current.CancellationToken));
        SettingsViewModel settings = null!;
        avalonia.RunOnUiThread(() =>
        {
            settings = new SettingsViewModel(_dispatcher, handy, _player, Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), Substitute.For<IPlaylistRepository>(), Substitute.For<IPresetRepository>(),
                _coordinator, NullLogger<SettingsViewModel>.Instance);
            settings.StartCalibrationCommand.Execute(null);
        });
        await Pump();
        Assert.True(settings.IsCalibrationRunning);
        Assert.Equal(1, api.Movements);

        // Automatic: the first click starts from what videos use, and never ends on 0, which means automatic.
        avalonia.RunOnUiThread(() =>
        {
            settings.DefaultOffsetMs = 0;
            settings.NudgeCalibrationOffsetCommand.Execute("10");
            Assert.Equal(handy.AvgRoundTripMs / 2 + 10, settings.DefaultOffsetMs);
            settings.DefaultOffsetMs = 10;
            settings.NudgeCalibrationOffsetCommand.Execute("-10");
            Assert.Equal(-1, settings.DefaultOffsetMs);
        });

        _coordinator.StopCount.Returns(1);
        avalonia.RunOnUiThread(() => settings.OnCalibrationTick(null, EventArgs.Empty)); // the headless clock never fires it
        await Pump();

        Assert.False(settings.IsCalibrationRunning);
        Assert.Equal(1, api.Movements);

        // It must not go on behind another tab, where its Stop button is out of sight
        avalonia.RunOnUiThread(() =>
        {
            settings.StartCalibrationCommand.Execute(null);
            Assert.True(settings.IsCalibrationRunning);
            settings.SelectedTabIndex++;
            Assert.False(settings.IsCalibrationRunning);
        });
    }

    /// <summary>Calibration drove the whole stroke, also with a range of 20 to 60.</summary>
    [Fact]
    public async Task Calibration_StaysInTheChosenRange()
    {
        CreateViewModel();
        _dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        _coordinator.TransformSettings.Returns(new TransformSettings { RangeMin = 20, RangeMax = 60, Invert = true });
        var api = new MovementCounter();
        var handy = CreateRecordingHandy(api);
        Assert.True(await handy.ConnectAsync(TestContext.Current.CancellationToken));
        SettingsViewModel settings = null!;
        avalonia.RunOnUiThread(() =>
        {
            settings = new SettingsViewModel(_dispatcher, handy, _player, Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), Substitute.For<IPlaylistRepository>(), Substitute.For<IPresetRepository>(),
                _coordinator, NullLogger<SettingsViewModel>.Instance);
            settings.StartCalibrationCommand.Execute(null);
        });
        await Task.Delay(1700, TestContext.Current.CancellationToken); // an elapsed time under test: the first stroke is over
        avalonia.RunOnUiThread(() => settings.OnCalibrationTick(null, EventArgs.Empty));
        await Until(() => api.Movements >= 2, "the second stroke");
        avalonia.RunOnUiThread(() => settings.EndCalibration(moveToBottom: false));

        Assert.Equal("0.6 0.2", string.Join(' ', api.Moves.Take(2).Select(body =>
            System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("position").GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture))));
    }

    /// <summary>A limit below 10 a second: the strokes were capped at 10 seconds, faster than chosen.</summary>
    [Fact]
    public async Task Calibration_IsNoFasterThanAVeryLowSpeedLimit()
    {
        CreateViewModel();
        _dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        _coordinator.TransformSettings.Returns(new TransformSettings { SpeedLimit = 2 });
        var api = new MovementCounter();
        var handy = CreateRecordingHandy(api);
        Assert.True(await handy.ConnectAsync(TestContext.Current.CancellationToken));
        SettingsViewModel settings = null!;
        avalonia.RunOnUiThread(() =>
        {
            settings = new SettingsViewModel(_dispatcher, handy, _player, Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), Substitute.For<IPlaylistRepository>(), Substitute.For<IPresetRepository>(),
                _coordinator, NullLogger<SettingsViewModel>.Instance);
            settings.StartCalibrationCommand.Execute(null);
        });
        await Pump();
        avalonia.RunOnUiThread(() => settings.EndCalibration(moveToBottom: false));

        // A stroke would take longer than the 10 seconds that the device accepts
        Assert.Empty(api.Moves);
        Assert.False(settings.IsCalibrationRunning);
        Assert.Contains("speed limit", settings.CalibrationStatusText);
    }

    /// <summary>Only Emergency Stop said that a stop did not arrive. After Pause the device played on without a word.</summary>
    [Fact]
    public async Task AStopThatDoesNotArrive_IsSaid_AlsoAfterPause()
    {
        var delay = PlayerViewModel.StopWarningDelay;
        PlayerViewModel.StopWarningDelay = TimeSpan.FromMilliseconds(50);
        try
        {
            var api = new MovementCounter();
            var handy = CreateRecordingHandy(api);
            handy.SetProtocol(HandyPlaylistPlayer.Devices.HandyApi.HandyProtocol.HSSP);
            CreateViewModel(handy: handy);
            Assert.True(await handy.ConnectAsync(TestContext.Current.CancellationToken));
            await handy.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
            var answer = new TaskCompletionSource();
            api.HoldStop = answer.Task;
            // No event: a pause says that it paused only after the stop was answered or given up.
            var stop = handy.StopPlaybackAsync(TestContext.Current.CancellationToken);
            await Until(() => _player.BannerText == PlayerViewModel.StopMissingText);
            Assert.Equal(PlayerViewModel.StopMissingText, _player.BannerText);

            // Another message shows beside it, and takes nothing away
            avalonia.RunOnUiThread(() => _player.ErrorText = "Failed to open video");
            await Pump();
            Assert.Equal($"{PlayerViewModel.StopMissingText} Failed to open video", _player.BannerText);

            // Dismiss holds, also when the Handy never answers again, until the user stops once more
            avalonia.RunOnUiThread(() => _player.DismissErrorCommand.Execute(null));
            for (var i = 0; i < 5; i++) await Pump(); // some looks of the watcher
            Assert.Equal("", _player.BannerText);
            avalonia.RunOnUiThread(() => _player.EmergencyStopActionCommand.Execute(null));
            await Until(() => _player.BannerText == PlayerViewModel.StopMissingText);
            Assert.Equal(PlayerViewModel.StopMissingText, _player.BannerText);

            answer.SetResult();
            await Done(stop);
            await Until(() => _player.BannerText == "");
            Assert.Equal("", _player.BannerText);
            await handy.DisconnectAsync();
        }
        finally { PlayerViewModel.StopWarningDelay = delay; }
    }

    private static HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient CreateRecordingHandy(HttpMessageHandler api)
    {
        var handy = new HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new HandyPlaylistPlayer.Devices.HandyApi.ServerTimeSyncService(NullLogger<HandyPlaylistPlayer.Devices.HandyApi.ServerTimeSyncService>.Instance),
            NullLogger<HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient>.Instance, () => api);
        handy.SetConnectionKey("test-key");
        return handy;
    }

    /// <summary>A slow video takes a second for a seek. Quick steps in that time counted as one, and a drag was thrown back.</summary>
    [Fact]
    public async Task Seeks_WhileAnEarlierOneRuns_AddUp_AndDoNotDisturbADrag()
    {
        CreateViewModel();
        _coordinator.DurationMs.Returns(600_000);
        _coordinator.CurrentPositionMs.Returns(100_000);
        var running = new TaskCompletionSource<Unit>();
        var targets = new List<long>();
        _dispatcher.SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>())
            .Returns(ci => { targets.Add(ci.Arg<SeekCommand>().PositionMs); return running.Task; });

        avalonia.RunOnUiThread(() =>
        {
            _player.SeekForwardCommand.Execute(null);
            Assert.True(_player.SeekForwardCommand.CanExecute(null));
            _player.SeekForwardCommand.Execute(null);
            _player.SeekBackwardCommand.Execute(null);
            _ = _player.OnSeekCompleted(300_000);
            _player.OnSeekStarted();
            _player.SeekPosition = 400_000; // the drag
        });
        running.SetResult(Unit.Value);
        await Pump();

        var step = targets[0] - 100_000;
        Assert.True(step > 0);
        Assert.Equal([100_000 + step, 100_000 + 2 * step, 100_000 + step, 300_000], targets);
        Assert.Equal(400_000, _player.SeekPosition);
    }

    /// <summary>Paused, no position of the video follows the seek: the time kept showing the old place.</summary>
    [Fact]
    public async Task ASeekOnTheBar_WhilePaused_ShowsTheNewTime()
    {
        CreateViewModel();
        _coordinator.DurationMs.Returns(600_000);
        _coordinator.State.Returns(PlaybackState.Paused);
        Task seek = null!;
        avalonia.RunOnUiThread(() =>
        {
            _player.SeekMaximum = 600_000;
            _player.OnSeekStarted();
            seek = _player.OnSeekCompleted(300_000);
        });
        await Waits.Until(() => seek.IsCompleted, "the seek",
            () => avalonia.RunOnUiThread(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs()));

        Assert.Equal("05:00 / 10:00", _player.TimeDisplay);
    }

    /// <summary>The device can take seconds after the video is there; the next step then starts where the video is.</summary>
    [Fact]
    public void AStep_AfterTheVideoArrived_StartsAtTheVideo()
    {
        CreateViewModel();
        _coordinator.DurationMs.Returns(600_000);
        _coordinator.CurrentPositionMs.Returns(100_000);
        var targets = new List<long>();
        _dispatcher.SendAsync(Arg.Any<SeekCommand>(), Arg.Any<CancellationToken>())
            .Returns(ci => { targets.Add(ci.Arg<SeekCommand>().PositionMs); return new TaskCompletionSource<Unit>().Task; });

        avalonia.RunOnUiThread(() =>
        {
            _player.SeekForwardCommand.Execute(null);
            _coordinator.CurrentPositionMs.Returns(targets[0] + 400);
            _player.SeekForwardCommand.Execute(null);
        });

        Assert.Equal(targets[0] - 100_000 + 400, targets[1] - targets[0]);
    }

    /// <summary>Emergency Stop did nothing at this moment, because nothing plays yet.</summary>
    [Fact]
    public async Task WhileAVideoIsOpened_ThereIsSomethingToStop()
    {
        CreateViewModel();
        var hold = HoldLoad(1);
        Select(Item(1));
        await LoadSent();
        Assert.True(_player.IsLoading);

        hold.SetResult(Unit.Value);
        await Until(() => !_player.IsLoading, "the end of the load");

        Assert.False(_player.IsLoading);
    }

    /// <summary>"Relocate" and a scan make one row of two, and the queue had the one that is gone.</summary>
    [Fact]
    public async Task AQueuedVideo_WhoseRowIsGone_UsesTheOneWithTheSameFile()
    {
        CreateViewModel();
        var path = Path.GetTempFileName();
        try
        {
            var item = Item(1);
            item.Video.FileSize = 5;
            _media.GetByIdAsync(1).Returns((MediaItem?)null);
            _media.FindByFilenameAsync("1.mp4", false).Returns([new MediaItem { Id = 2, FullPath = path, Filename = "1.mp4", Extension = ".mp4", FileSize = 5 }]);

            Select(item);
            await LoadSent();
            await Pump();

            await _dispatcher.Received(1).SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == path), Arg.Any<CancellationToken>());
            Assert.Equal(2, item.Video.Id);
        }
        finally { File.Delete(path); }
    }

    /// <summary>The device knows the delay itself with HSSP, so the calibration must not count it twice.</summary>
    [Theory]
    [InlineData(HandyPlaylistPlayer.Devices.HandyApi.HandyProtocol.HSSP)]
    [InlineData(HandyPlaylistPlayer.Devices.HandyApi.HandyProtocol.HDSP)]
    public async Task TheAutomaticCalibration_UsesTheOffsetOfVideos(HandyPlaylistPlayer.Devices.HandyApi.HandyProtocol protocol)
    {
        CreateViewModel();
        _dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        var handy = new HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new HandyPlaylistPlayer.Devices.HandyApi.ServerTimeSyncService(NullLogger<HandyPlaylistPlayer.Devices.HandyApi.ServerTimeSyncService>.Instance),
            NullLogger<HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient>.Instance, () => new MovementCounter { DelayMs = 15 });
        handy.SetProtocol(protocol);
        handy.SetConnectionKey("test-key");
        Assert.True(await handy.ConnectAsync(TestContext.Current.CancellationToken));
        await handy.ProbeRttAsync(TestContext.Current.CancellationToken);
        Assert.True(handy.AvgRoundTripMs >= 10, $"{handy.AvgRoundTripMs}");

        avalonia.RunOnUiThread(() =>
        {
            var settings = new SettingsViewModel(_dispatcher, handy, _player, Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), Substitute.For<IPlaylistRepository>(), Substitute.For<IPresetRepository>(),
                _coordinator, NullLogger<SettingsViewModel>.Instance) { DefaultOffsetMs = 0 };
            var expected = protocol == HandyPlaylistPlayer.Devices.HandyApi.HandyProtocol.HSSP ? 0 : (int)(handy.AvgRoundTripMs / 2);
            Assert.Equal(expected, settings.CalibrationOffsetMs);
        });
    }

    private sealed class MovementCounter : HttpMessageHandler
    {
        public int DelayMs { get; init; }
        public Task? HoldStop { get; set; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Moves { get; } = new();
        private int _movements;
        public int Movements => Volatile.Read(ref _movements);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs, ct); // a slow connection, on purpose
            var path = request.RequestUri!.AbsolutePath;
            if (HoldStop != null && path.EndsWith("/stop", StringComparison.Ordinal)) await HoldStop;
            if (path.EndsWith("/hdsp/xpt", StringComparison.Ordinal))
            {
                Moves.Enqueue(await request.Content!.ReadAsStringAsync(ct));
                Interlocked.Increment(ref _movements);
            }
            var body = path.EndsWith("/connected", StringComparison.Ordinal) ? """{"connected":true}"""
                : path.EndsWith("/hstp/time", StringComparison.Ordinal) ? """{"time":1700000000000}"""
                : """{"result":0}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
