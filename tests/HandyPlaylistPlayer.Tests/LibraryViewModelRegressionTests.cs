using HandyPlaylistPlayer.Core.Features.Presets.DeletePreset;
using HandyPlaylistPlayer.Core.Features.Presets.CreatePreset;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Features.Presets.GetAllPresets;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core.Features.Library.AddLibraryRoot;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using HandyPlaylistPlayer.App;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.App.Views;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Features.Playlists.DeletePlaylist;
using HandyPlaylistPlayer.Core.Features.Playlists.RemovePlaylistItem;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Core.Features.Playback.LoadMedia;
using HandyPlaylistPlayer.Core.Features.Playback.PlayPause;
using HandyPlaylistPlayer.Core.Features.Playback.Seek;
using HandyPlaylistPlayer.Core.Features.Playback.Stop;
using HandyPlaylistPlayer.Media.Mpv;
using HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;
using HandyPlaylistPlayer.Core.Features.Library.FindDuplicates;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryItems;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryRoots;
using HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;
using HandyPlaylistPlayer.Core.Features.Library.RelocateMediaFile;
using HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Features.Library.ToggleWatched;
using HandyPlaylistPlayer.Core.Features.Library.UpdatePairingOffset;
using HandyPlaylistPlayer.Core.Features.Playlists.GetAllPlaylists;
using HandyPlaylistPlayer.Core.Features.Playlists.GetPlaylistItems;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;
using Unit = HandyPlaylistPlayer.Core.Dispatching.Unit;

namespace HandyPlaylistPlayer.Tests;

[Collection("Avalonia")]
public sealed class LibraryViewModelRegressionTests : IClassFixture<AvaloniaTestFixture>
{
    private readonly AvaloniaTestFixture _avalonia;
    public LibraryViewModelRegressionTests(AvaloniaTestFixture avalonia) => _avalonia = avalonia;

    private static void WaitFor(Task task, int? timeoutMs = null)
    {
        Waits.Block(() => task.IsCompleted, "the view model", () => Dispatcher.UIThread.RunJobs(),
            timeoutMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        task.GetAwaiter().GetResult();
    }

    /// <summary>Also for work that a page does on another thread.</summary>
    private static void Settle(Func<bool>? until = null)
    {
        if (until != null) Waits.Block(until, "the page", () => Dispatcher.UIThread.RunJobs());
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5); // for what must not happen; what must happen is waited for
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Removing a big folder froze the window, and with it Emergency Stop.</summary>
    [Fact]
    public void RemovingAFolder_DoesNotRunOnTheWindowsThread() => _avalonia.RunOnUiThread(() =>
    {
        var (vm, dispatcher, _, _) = CreateLibraryVm();
        var worker = 0;
        dispatcher.SendAsync(Arg.Any<HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot.RemoveLibraryRootCommand>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            worker = Environment.CurrentManagedThreadId;
            return Task.FromResult(default(Unit));
        });
        var caller = Environment.CurrentManagedThreadId;

        WaitFor(vm.RemoveRootCommand.ExecuteAsync(new LibraryRoot { Id = 1, Path = "/r" }));

        Assert.NotEqual(0, worker);
        Assert.NotEqual(caller, worker);
    });

    /// <summary>After a scan the row can point to another copy of the file: the question has to say which one goes.</summary>
    [Fact]
    public void DeleteFromDiskInTheQueue_NamesTheFileThatGoes() => _avalonia.RunOnUiThread(() =>
    {
        var panel = new QueuePanelViewModel(new QueueService(), Substitute.For<IDispatcher>());
        var asked = "";
        panel.ConfirmAction = question => { asked = question; return Task.FromResult(false); };
        var path = Path.GetFullPath("other/copy/clip.mp4");

        WaitFor(panel.DeleteFromDiskCommand.ExecuteAsync(new QueueItemViewModel(
            new QueueItem { Video = new MediaItem { Id = 1, FullPath = path, Filename = "clip.mp4", Extension = ".mp4" } }, false)));

        Assert.Contains(path, asked);
    });

    private static (LibraryViewModel Vm, IDispatcher Dispatcher, IPairingRepository PairingRepo, IQueueService Queue)
        CreateLibraryVm(List<MediaItem>? videos = null, IPlaylistRepository? playlistRepo = null, string? look = null,
            IThumbnailService? thumbs = null, IMediaFileRepository? media = null)
    {
        var dispatcher = Substitute.For<IDispatcher>();
        dispatcher.QueryAsync(Arg.Any<GetLibraryItemsQuery>()).Returns(videos ?? []);
        dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        dispatcher.QueryAsync(Arg.Any<GetSettingQuery>()).Returns(look);
        var pairingRepo = Substitute.For<IPairingRepository>();
        pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>());
        playlistRepo ??= Substitute.For<IPlaylistRepository>();
        playlistRepo.GetAllAsync().Returns(new List<Playlist>());
        var mediaRepo = media ?? Substitute.For<IMediaFileRepository>();
        var parser = Substitute.For<IFunscriptParser>();
        thumbs ??= Substitute.For<IThumbnailService>();
        var queue = new QueueService();
        var queuePanel = new QueuePanelViewModel(queue, dispatcher);

        var vm = new LibraryViewModel(
            dispatcher, pairingRepo, playlistRepo, mediaRepo, parser, thumbs, queue, queuePanel,
            Substitute.For<IPlaybackCoordinator>(), NullLogger<LibraryViewModel>.Instance);
        WaitFor(vm.RefreshAsync());
        return (vm, dispatcher, pairingRepo, queue);
    }

    private static (PlaylistListViewModel Vm, IDispatcher Dispatcher, IPlaylistRepository PlaylistRepo)
        CreatePlaylistVm(List<Playlist>? playlists = null, IPlaybackCoordinator? coordinator = null, QueueService? queue = null)
    {
        var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>());
        dispatcher.QueryAsync(Arg.Any<GetAllPlaylistsQuery>()).Returns(playlists ?? []);
        var playlistRepo = Substitute.For<IPlaylistRepository>();
        playlistRepo.GetItemCountsAsync().Returns(new Dictionary<int, int>());
        coordinator ??= Substitute.For<IPlaybackCoordinator>();
        var overrides = new OverrideControlsViewModel(
            coordinator, dispatcher, NullLogger<OverrideControlsViewModel>.Instance);
        var vm = new PlaylistListViewModel(
            dispatcher, playlistRepo, queue ?? new QueueService(), overrides, coordinator, NullLogger<PlaylistListViewModel>.Instance);
        // The list is read on another thread, and what comes later would undo what a test sets.
        Settle(() => vm.StatusText.StartsWith("Playlists (", StringComparison.Ordinal));
        return (vm, dispatcher, playlistRepo);
    }

    private static QueueItem Queued(int id) => new() { Video = new MediaItem { Id = id, Filename = $"{id}.mp4" } };

    private static (PlaylistListViewModel Vm, IDispatcher Dispatcher, IPlaylistRepository PlaylistRepo) SelectPlaylist(
        string type, params Playlist[] others)
    {
        var playlist = new Playlist { Id = 1, Name = "A", Type = type };
        var created = CreatePlaylistVm([playlist, .. others]);
        created.Dispatcher.QueryAsync(Arg.Any<GetPlaylistItemsQuery>()).Returns(_ => Task.FromResult(
            new List<MediaItem> { new() { Id = 10, Filename = "a" }, new() { Id = 11, Filename = "b" }, new() { Id = 12, Filename = "c" } }));
        created.Vm.SelectedPlaylist = playlist;
        Settle(() => created.Vm.SelectedPlaylistItems.Count == 3);
        return created;
    }

    [Fact]
    public void ReloadingThePlaylists_NeverDisablesTheSearchForAMoment()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, _) = SelectPlaylist(PlaylistTypes.Static);
            Assert.True(vm.HasSelectedPlaylist);
            var changes = new List<bool>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.HasSelectedPlaylist)) changes.Add(vm.HasSelectedPlaylist); };

            WaitFor(vm.ReloadAsync());
            Settle();

            Assert.Empty(changes);
            Assert.True(vm.HasSelectedPlaylist);
        });
    }

    /// <summary>"Play All" and "Delete Selected" acted on the videos of the playlist before.</summary>
    [Fact]
    public void AnotherPlaylist_ShowsNoVideosOfTheOneBefore_AlsoWhenItCannotBeLoaded()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var other = new Playlist { Id = 2, Name = "B" };
            var (vm, dispatcher, _) = SelectPlaylist(PlaylistTypes.Static, other);
            Assert.Equal(3, vm.FilteredPlaylistItems.Count);
            var slow = new TaskCompletionSource<List<MediaItem>>();
            dispatcher.QueryAsync(Arg.Any<GetPlaylistItemsQuery>()).Returns(slow.Task);

            vm.SelectedPlaylist = other;

            Assert.Empty(vm.SelectedPlaylistItems);
            Assert.Empty(vm.FilteredPlaylistItems);
            slow.SetException(new IOException("disk"));
            Settle();
            Assert.Empty(vm.FilteredPlaylistItems);
            Assert.Contains("'B'", vm.StatusText, StringComparison.Ordinal);
        });
    }

    /// <summary>The next playlist kept the range, limit and intensity of the playlist before.</summary>
    [Fact]
    public void ThePresetOfAPlaylist_EndsWithThatPlaylist()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var overrides = new OverrideControlsViewModel(Substitute.For<IPlaybackCoordinator>(),
                ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>()), NullLogger<OverrideControlsViewModel>.Instance);
            var mine = new Preset { Id = 1, RangeMin = 20, RangeMax = 60, Intensity = 0.7 };
            overrides.Presets.Add(mine);
            overrides.Presets.Add(new Preset { Id = 2, PlaylistId = 5, RangeMax = 90, SpeedLimit = 300, Intensity = 1.5 });
            overrides.Presets.Add(new Preset { Id = 3, PlaylistId = 6, RangeMax = 80 });
            overrides.SelectedPreset = mine;
            overrides.SpeedLimit = 150; // changed since
            (int, int, double, double) Now() => (overrides.RangeMin, overrides.RangeMax, overrides.SpeedLimit, Math.Round(overrides.Intensity));

            overrides.ApplyPlaylistPreset(5);
            Assert.Equal((0, 90, 300, 150), Now());
            overrides.ApplyPlaylistPreset(6);
            Assert.Equal((0, 80, 0, 100), Now());
            overrides.ApplyPlaylistPreset(7);

            Assert.Equal((20, 60, 150, 70), Now());
            overrides.RangeMax = 50;
            overrides.ApplyPlaylistPreset(8);
            Assert.Equal((20, 50, 150, 70), Now());

            // Too strong, so lowered: that choice stays, also when something else than a playlist starts.
            overrides.ApplyPlaylistPreset(5);
            overrides.Intensity = 40;
            overrides.ApplyPlaylistPreset(null);
            Assert.Equal((20, 50, 150, 40), Now());

            // The old minimum is above the new maximum: the device would not move any more.
            overrides.RangeMin = 45;
            overrides.ApplyPlaylistPreset(6);
            overrides.RangeMax = 30;
            overrides.ApplyPlaylistPreset(null);
            Assert.Equal((0, 30), (overrides.RangeMin, overrides.RangeMax));
            (overrides.RangeMin, overrides.RangeMax) = (20, 50);

            overrides.ApplyPlaylistPreset(5);
            WaitFor(overrides.DeletePresetCommand.ExecuteAsync(null));
            Assert.Equal((20, 50, 150, 40), Now());
        });
    }

    /// <summary>One click removed a preset for good.</summary>
    [Fact]
    public void Presets_AskBeforeRemove_AndSaveKeepsTheChoice()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>());
            var saved = new List<Preset> { new() { Id = 1, Name = "Old", RangeMax = 100 } };
            dispatcher.QueryAsync(Arg.Any<GetAllPresetsQuery>()).Returns(_ => saved.ToList());
            dispatcher.SendAsync(Arg.Any<CreatePresetCommand>()).Returns(call =>
            {
                var preset = call.Arg<CreatePresetCommand>().Preset;
                preset.Id = 2;
                saved.Add(preset);
                return 2;
            });
            var overrides = new OverrideControlsViewModel(Substitute.For<IPlaybackCoordinator>(), dispatcher, NullLogger<OverrideControlsViewModel>.Instance);
            Settle();
            overrides.SelectedPreset = overrides.Presets[0];
            overrides.NewPresetName = "New";
            WaitFor(overrides.SavePresetCommand.ExecuteAsync("New"));
            // Choosing the new one would apply it later: to other videos, with its offset and its playlist.
            Assert.Equal((1, ""), (overrides.SelectedPreset?.Id, overrides.NewPresetName));

            var asked = "";
            overrides.ConfirmAction = question => { asked = question; return Task.FromResult(false); };
            WaitFor(overrides.DeletePresetCommand.ExecuteAsync(null));
            Assert.Contains("Old", asked);
            dispatcher.DidNotReceive().SendAsync(Arg.Any<DeletePresetCommand>());
        });
    }

    /// <summary>Saving chose the new preset, and then the playlist's stronger settings stayed for good.</summary>
    [Fact]
    public void Presets_SavedDuringAPlaylistPreset_TheOwnSettingsStillComeBack()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>());
            var saved = new List<Preset> { new() { Id = 1, Name = "Strong", PlaylistId = 5, RangeMax = 100 } };
            dispatcher.QueryAsync(Arg.Any<GetAllPresetsQuery>()).Returns(_ => saved.ToList());
            dispatcher.SendAsync(Arg.Any<CreatePresetCommand>()).Returns(call =>
            {
                var preset = call.Arg<CreatePresetCommand>().Preset;
                preset.Id = 2;
                saved.Add(preset);
                return 2;
            });
            var overrides = new OverrideControlsViewModel(Substitute.For<IPlaybackCoordinator>(), dispatcher, NullLogger<OverrideControlsViewModel>.Instance);
            Settle();
            (overrides.RangeMin, overrides.RangeMax, overrides.SpeedLimit) = (20, 60, 150);
            overrides.ApplyPlaylistPreset(5);
            WaitFor(overrides.SavePresetCommand.ExecuteAsync("Copy"));

            overrides.ApplyPlaylistPreset(null);

            Assert.Equal((20, 60, 150), (overrides.RangeMin, overrides.RangeMax, overrides.SpeedLimit));
        });
    }

    /// <summary>A duplicate was only a line of text: no way to play or delete it.</summary>
    [Fact]
    public void Library_ShowsADuplicateInTheList_AndNamesTheScript()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var videos = new List<MediaItem>
            {
                new() { Id = 1, Filename = "a", FullPath = "X:/one/a.mp4" },
                new() { Id = 2, Filename = "b", FullPath = "X:/one/b.mp4" }
            };
            var (vm, _, pairings, _) = CreateLibraryVm(videos);
            vm.SearchText = "b";
            vm.ShowDuplicates = true;

            vm.ShowInLibraryCommand.Execute(new LibraryItemViewModel(videos[0]));

            Assert.False(vm.ShowDuplicates);
            Assert.Equal(1, vm.SelectedItem?.MediaItem.Id);
            var item = vm.Items[0];
            item.IsPaired = true;
            item.ScriptPath = "X:/two/a.funscript";
            Assert.EndsWith("X:/two/a.funscript", item.PairingHint);
        });
    }

    /// <summary>The box kept the name of the first playlist, and Enter gave it to the second.</summary>
    [Fact]
    public void Rename_Ends_WhenAnotherPlaylistIsChosen()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var other = new Playlist { Id = 2, Name = "B" };
            var (vm, _, _) = SelectPlaylist(PlaylistTypes.Static, other);
            vm.StartRenameCommand.Execute(null);
            Assert.True(vm.IsRenaming);

            vm.SelectedPlaylist = other;

            Assert.False(vm.IsRenaming);
        });
    }

    [Fact]
    public void DeletePlaylist_AsksFirst()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var playlist = new Playlist { Id = 1, Name = "A" };
            var (vm, dispatcher, _) = CreatePlaylistVm([playlist]);
            var answer = false;
            string? question = null;
            vm.ConfirmAction = text => { question = text; return Task.FromResult(answer); };

            WaitFor(vm.DeletePlaylistCommand.ExecuteAsync(playlist));
            Assert.Contains("'A'", question, StringComparison.Ordinal);
            Assert.DoesNotContain(dispatcher.ReceivedCalls(), c => c.GetArguments().Any(a => a is DeletePlaylistCommand));

            answer = true;
            WaitFor(vm.DeletePlaylistCommand.ExecuteAsync(playlist));
            Assert.Contains(dispatcher.ReceivedCalls(), c => c.GetArguments().Any(a => a is DeletePlaylistCommand));
        });
    }

    [Fact]
    public void ScanResult_NamesTheFoldersThatWereNotRead()
    {
        LibraryRoot Root(string path, string status) => new() { Path = path, Status = status };
        Assert.Equal("Scan complete", LibraryViewModel.ScanResult([Root("X:/a", "online")]));
        var text = LibraryViewModel.ScanResult([Root("X:/a", "online"), Root("X:/b", "offline"), Root("X:/c", "partial")]);
        Assert.Contains("X:/b, a part of X:/c", text, StringComparison.Ordinal);
        Assert.DoesNotContain("X:/a", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NextUnwatched_IsOff_WhenOnlyTheCurrentVideoIsUnwatched()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            queue.Enqueue([Queued(1), Queued(2)]);
            queue.JumpTo(0);
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());
            Settle();
            Assert.True(panel.JumpToNextUnwatchedCommand.CanExecute(null));

            panel.MarkWatched(2);
            Assert.False(panel.JumpToNextUnwatchedCommand.CanExecute(null));
        });
    }

    [Fact]
    public void Queue_ReplacedByALargeList_IsRebuiltOnce()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            queue.Enqueue([Queued(1)]);
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());
            var rebuilds = 0;
            var added = 0;
            panel.Items.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) rebuilds++;
                else added++;
            };

            queue.Clear();
            queue.Enqueue(Enumerable.Range(1, 5000).Select(Queued).ToList());
            queue.Shuffle();
            Settle();

            Assert.Equal(1, rebuilds);
            Assert.Equal(0, added); // one message for the whole list
            Assert.Equal(queue.Items, panel.Items.Select(i => i.QueueItem));
        });
    }

    [Fact]
    public void Queue_ChangedAgainBeforeTheScreenUpdates_ShowsWhatIsQueued()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());

            queue.Clear();
            queue.Enqueue([Queued(1), Queued(2)]);
            queue.Remove(0);
            Settle();

            Assert.Equal([2], panel.Items.Select(i => i.QueueItem.Video.Id));

            queue.Enqueue([Queued(3), Queued(4)]);
            Settle();
            queue.Remove(0); // not shown yet when the next command rebuilds the list
            panel.SortQueueCommand.Execute("Title");
            Settle();

            Assert.Equal([3, 4], panel.Items.Select(i => i.QueueItem.Video.Id));
        });
    }

    /// <summary>The library keeps names without extension, so a dot in one is a part of it.</summary>
    [Fact]
    public void Queue_ShowsAndSortsTheWholeName()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            queue.Enqueue(new[] { "Show.S01E02", "Show.S01E01", "Opened.mp4" }.Select(name => new QueueItem { Video = new MediaItem { Filename = name } }));
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());

            panel.SortQueueCommand.Execute("Title");

            Assert.Equal(["Opened", "Show.S01E01", "Show.S01E02"], panel.Items.Select(i => i.DisplayName));
        });
    }

    [Fact]
    public void Queue_WatchedMarks_StayAfterSorting()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            queue.Enqueue([Queued(1), Queued(2)]);
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());

            panel.MarkWatched(1);
            panel.SortQueueCommand.Execute("Unwatched");

            Assert.Equal([2, 1], panel.Items.Select(i => i.QueueItem.Video.Id));
            Assert.Equal([false, true], panel.Items.Select(i => i.IsWatched));

            panel.MarkUnwatched(1);
            panel.SortQueueCommand.Execute("Title");

            Assert.All(panel.Items, i => Assert.False(i.IsWatched));
        });
    }

    [Fact]
    public void ShuffleButton_FollowsTheQueue()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            queue.Enqueue([Queued(1), Queued(2)]);
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());
            var shown = panel.IsShuffleActive;
            panel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(panel.IsShuffleActive)) shown = panel.IsShuffleActive; };

            panel.CycleShuffleModeCommand.Execute(null);
            Assert.True(shown);
            queue.JumpTo(1);
            Assert.Null(queue.Next()); // once is once
            queue.ShuffleMode = ShuffleMode.Off;
            queue.JumpTo(0);
            Settle();
            Assert.False(shown);

            var (vm, _, _) = CreatePlaylistVm(null, null, queue);
            vm.SelectedPlaylistItems.Add(new MediaItem { Id = 1, Filename = "a" });
            WaitFor(vm.ShufflePlayCommand.ExecuteAsync(null));
            Settle();
            Assert.True(shown);

            WaitFor(vm.PlayAllCommand.ExecuteAsync(null));
            Settle(() => !shown);
            Assert.False(shown);
            Assert.Equal(ShuffleMode.Off, queue.ShuffleMode);
        });
    }

    [Fact]
    public void DeleteSelected_WhenAnotherPlaylistIsChosenMeanwhile_RemovesOnlyFromTheFirst()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var other = new Playlist { Id = 2, Name = "B" };
            var (vm, dispatcher, _) = SelectPlaylist(PlaylistTypes.Static, other);
            var first = new TaskCompletionSource<Unit>();
            var removed = new List<int>();
            dispatcher.SendAsync(Arg.Any<RemovePlaylistItemCommand>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                removed.Add(((RemovePlaylistItemCommand)ci[0]).PlaylistId);
                return first.Task;
            });

            var deleting = vm.DeleteSelectedItemsCommand.ExecuteAsync(vm.SelectedPlaylistItems.ToList());
            vm.SelectedPlaylist = other;
            Settle();
            first.SetResult(Unit.Value);
            WaitFor(deleting);

            Assert.Equal([1], removed);
            Assert.Equal(3, vm.SelectedPlaylistItems.Count);
        });
    }

    [Fact]
    public void MoveUpAndDown_AfterARemoval_SaveTheShownOrder()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, repo) = SelectPlaylist(PlaylistTypes.Static);
            var saved = new List<int>();
            repo.ReorderItemsAsync(1, Arg.Do<IReadOnlyList<int>>(ids => saved = ids.ToList())).Returns(Task.CompletedTask);
            WaitFor(vm.RemovePlaylistItemCommand.ExecuteAsync(vm.SelectedPlaylistItems[0]));

            WaitFor(vm.MoveItemUpCommand.ExecuteAsync(vm.SelectedPlaylistItems[1]));
            Assert.Equal([12, 11], saved);

            WaitFor(vm.MoveItemDownCommand.ExecuteAsync(vm.SelectedPlaylistItems[0]));
            Assert.Equal([11, 12], saved);
        });
    }

    /// <summary>With a search it changed places with a video that was not shown, so nothing seemed to happen.</summary>
    [Fact]
    public void MoveUpAndDown_WithASearch_GoPastTheNextOneThatIsShown()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, _) = SelectPlaylist(PlaylistTypes.Static);
            foreach (var (item, name) in vm.SelectedPlaylistItems.Zip(["clip1", "other", "clip2"])) item.Filename = name;
            vm.PlaylistItemFilter = "clip";
            WaitFor(vm.MoveItemUpCommand.ExecuteAsync(vm.SelectedPlaylistItems[2]));
            Assert.Equal(["clip2", "clip1"], vm.FilteredPlaylistItems.Select(i => i.Filename));
            WaitFor(vm.MoveItemDownCommand.ExecuteAsync(vm.FilteredPlaylistItems[0]));
            Assert.Equal(["clip1", "clip2"], vm.FilteredPlaylistItems.Select(i => i.Filename));
        });
    }

    [Fact]
    public void DateAdded_IsTheDayOfTheUser()
    {
        var utc = new DateTime(2026, 6, 1, 23, 30, 0);
        foreach (var added in (DateTime[])[utc, utc.AddHours(1), utc.AddHours(12)])
            Assert.Equal(DateTime.SpecifyKind(added, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd"),
                new LibraryItemViewModel(new MediaItem { Filename = "a", CreatedAt = added }).DateAddedDisplay);
    }

    [Fact]
    public void Playlist_QuickMoves_AreSavedInOrder()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, repo) = SelectPlaylist(PlaylistTypes.Static);
            var slow = new TaskCompletionSource();
            var saved = new List<int[]>();
            repo.ReorderItemsAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>()).Returns(call =>
            {
                saved.Add([.. call.Arg<IReadOnlyList<int>>()]);
                return saved.Count == 1 ? slow.Task : Task.CompletedTask;
            });

            var first = vm.MoveItemDownCommand.ExecuteAsync(vm.SelectedPlaylistItems[0]);
            vm.MoveItem(1, 2);
            Assert.True(SpinWait.SpinUntil(() => saved.Count > 0, 5000)); // it is saved on another thread
            Thread.Sleep(20); // the second one must not be saved yet
            Assert.Single(saved); // the second one waits for the first
            slow.SetResult();
            WaitFor(first);
            Settle(() => saved.Count >= 2);

            Assert.Equal(2, saved.Count);
            Assert.Equal([11, 12, 10], saved[1]);
        });
    }

    [Fact]
    public void Playlist_FailedMoveOrDelete_IsShown()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, repo) = SelectPlaylist(PlaylistTypes.Static);
            var locked = new InvalidOperationException("db locked");
            repo.ReorderItemsAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>()).Returns(Task.FromException(locked));
            repo.UpdateItemPositionAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>()).Returns(Task.FromException(locked));
            dispatcher.SendAsync(Arg.Any<DeletePlaylistCommand>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<Unit>(locked));

            WaitFor(vm.MoveItemUpCommand.ExecuteAsync(vm.SelectedPlaylistItems[1]));
            Assert.Contains("db locked", vm.StatusText);

            vm.StatusText = "";
            WaitFor(vm.MoveItemDownCommand.ExecuteAsync(vm.SelectedPlaylistItems[0]));
            Assert.Contains("db locked", vm.StatusText);

            vm.StatusText = "";
            WaitFor(vm.DeletePlaylistCommand.ExecuteAsync(vm.SelectedPlaylist!));
            Assert.Contains("db locked", vm.StatusText);
        });
    }

    [Theory]
    [InlineData(PlaylistTypes.Smart)]
    [InlineData(PlaylistTypes.Folder)]
    public void SelfMadePlaylist_CannotBeEdited(string type)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, repo) = SelectPlaylist(type);
            var items = vm.SelectedPlaylistItems.ToList();

            WaitFor(vm.RemovePlaylistItemCommand.ExecuteAsync(items[0]));
            WaitFor(vm.DeleteSelectedItemsCommand.ExecuteAsync(items));
            WaitFor(vm.MoveItemUpCommand.ExecuteAsync(items[1]));
            WaitFor(vm.MoveItemDownCommand.ExecuteAsync(items[1]));

            Assert.Equal(items, vm.SelectedPlaylistItems);
            dispatcher.DidNotReceive().SendAsync(Arg.Any<RemovePlaylistItemCommand>(), Arg.Any<CancellationToken>());
            repo.DidNotReceive().ReorderItemsAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>());
            repo.DidNotReceive().UpdateItemPositionAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>());
        });
    }

    [Fact]
    public void AddToPlaylistMenu_ListsOnlyPlaylistsThatCanBeEdited()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, _, _) = CreateLibraryVm();
            vm.Playlists.Clear();
            vm.Playlists.Add(new Playlist { Id = 1, Name = "Mine", Type = PlaylistTypes.Static });
            vm.Playlists.Add(new Playlist { Id = 2, Name = "Smart", Type = PlaylistTypes.Smart });
            vm.Playlists.Add(new Playlist { Id = 3, Name = "Folder", Type = PlaylistTypes.Folder });
            var menu = new MenuItem();

            typeof(LibraryView).GetMethod("PopulatePlaylistSubmenu", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [menu, vm]);

            Assert.Equal(["Mine", "New Playlist..."], menu.Items.OfType<MenuItem>().Select(i => i.Header));
        });
    }

    [Theory]
    [InlineData(ShuffleMode.Off)]
    [InlineData(ShuffleMode.ContinuousShuffle)] // chosen before the queue was back
    public void RestoredQueue_OpensTheSameVideo_WhenEarlierOnesAreGone(ShuffleMode shuffle)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>
            {
                [SettingKeys.RestoreQueueOnStartup] = "true",
                [SettingKeys.QueueState] = """{"VideoIds":[1,2,3,4,5,6,7,8,9,10,11,12],"CurrentIndex":2,"WasPlaying":true}""",
            });
            var media = Substitute.For<IMediaFileRepository>();
            media.GetByIdsAsync(default!).ReturnsForAnyArgs(Enumerable.Range(3, 10).Select(i => Queued(i).Video).ToList());
            var queue = new QueueService { ShuffleMode = shuffle };
            var main = new MainViewModel(
                ViewModelTestHelpers.CreatePlayer(dispatcher, ViewModelTestHelpers.CreateHandy()),
                CreateLibraryVm().Vm, CreatePlaylistVm().Vm, null!, null!, null!, dispatcher, media, queue,
                new LibraryWatcher(Substitute.For<ILibraryRootRepository>(), dispatcher, NullLogger<LibraryWatcher>.Instance),
                Substitute.For<IPlaybackCoordinator>(), NullLogger<MainViewModel>.Instance);

            var delay = MainViewModel.QueueSaveDelay;
            MainViewModel.QueueSaveDelay = TimeSpan.FromMilliseconds(20);
            try
            {
                WaitFor(main.RestoreQueueOnStartupAsync(0));
                Assert.Equal(3, queue.CurrentItem?.Video.Id);
                // After a crash it must be there again, and paused: it was emptied here, and only written again when the app closed.
                dispatcher.DidNotReceive().SendAsync(new SaveSettingCommand(SettingKeys.QueueState, ""), Arg.Any<CancellationToken>());
                WaitForSave("[");
                dispatcher.ClearReceivedCalls();
                queue.Clear();
                queue.Enqueue([Queued(12)]);
                WaitForSave("[12]");
            }
            finally { MainViewModel.QueueSaveDelay = delay; }

            void WaitForSave(string ids) => Waits.Block(
                () => dispatcher.ReceivedCalls().Any(call => call.GetArguments()[0] is SaveSettingCommand { Key: SettingKeys.QueueState } save
                    && save.Value.Contains(ids, StringComparison.Ordinal) && save.Value.Contains("\"WasPlaying\":false", StringComparison.Ordinal)),
                $"the save of the queue {ids}", () => Dispatcher.UIThread.RunJobs());
        });
    }

    /// <summary>A full disk or a busy database behind a button ended the app.</summary>
    [Fact]
    public void ADatabaseErrorBehindAButton_ShowsAMessage_AndTheAppGoesOn()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var ui = Avalonia.Threading.Dispatcher.UIThread;
            var shown = new List<int>();
            StartupProblem.KeepRunningWithoutTheDatabase(ui, error => shown.Add(error.SqliteErrorCode));
            var button = new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(async () =>
            {
                await Task.Yield();
                throw new Microsoft.Data.Sqlite.SqliteException("database or disk is full", 13);
            });
            button.Execute(null);
            ui.RunJobs();
            Assert.Equal([13], shown);
        });
    }

    /// <summary>Closing waits on the UI thread: the save waited for that thread too, so every close took 2 seconds more.</summary>
    [Fact]
    public void TheScriptSettings_AreSavedWhileTheUiThreadWaits()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var settings = new OverrideControlsViewModel(Substitute.For<IPlaybackCoordinator>(),
                ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>()), NullLogger<OverrideControlsViewModel>.Instance);
            WaitFor(settings.SettingsRestored);
            settings.OffsetMs = 50;
            settings.RangeMin = 20;
            Assert.True(settings.SaveSettingsAsync().Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        });
    }

    /// <summary>After a restart the device moved over its whole range without a speed limit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the user was faster than the database
    public void TheScriptSettings_AreThereAfterARestart(bool changedMeanwhile)
    {
        _avalonia.RunOnUiThread(() =>
        {
            List<Preset> presets = [new() { Id = 1, RangeMin = 20, RangeMax = 60 }, new() { Id = 2, PlaylistId = 5, RangeMax = 90, SpeedLimit = 300 }];
            var settings = new Dictionary<string, string?>();
            OverrideControlsViewModel Start(IPlaybackCoordinator coordinator, Task? before = null)
            {
                var dispatcher = ViewModelTestHelpers.CreateDispatcher(settings);
                dispatcher.QueryAsync(Arg.Any<GetAllPresetsQuery>()).Returns(async _ =>
                {
                    if (before != null) await before;
                    return presets;
                });
                dispatcher.SendAsync(Arg.Any<SaveSettingCommand>(), Arg.Any<CancellationToken>()).Returns(call =>
                {
                    settings[call.Arg<SaveSettingCommand>().Key] = call.Arg<SaveSettingCommand>().Value;
                    return Unit.Value;
                });
                return new OverrideControlsViewModel(coordinator, dispatcher, NullLogger<OverrideControlsViewModel>.Instance);
            }

            var first = Start(Substitute.For<IPlaybackCoordinator>());
            WaitFor(first.SettingsRestored);
            first.SelectedPreset = first.Presets[0];
            first.Invert = true;
            first.OffsetMs = 40;
            first.ApplyPlaylistPreset(5);
            WaitFor(first.SaveSettingsAsync());

            var coordinator = Substitute.For<IPlaybackCoordinator>();
            var hold = new TaskCompletionSource();
            var second = Start(coordinator, hold.Task);
            if (changedMeanwhile) second.RangeMax = 10;
            hold.SetResult();
            WaitFor(second.SettingsRestored);
            if (changedMeanwhile)
            {
                Assert.Equal((0, 10), (second.RangeMin, second.RangeMax));
                return;
            }
            Assert.Equal((0, 90, 300, 2, 0), (second.RangeMin, second.RangeMax, second.SpeedLimit, second.SelectedPreset?.Id, second.OffsetMs));
            Assert.Equal((90, 300), (coordinator.TransformSettings.RangeMax, coordinator.TransformSettings.SpeedLimit));
            second.ApplyPlaylistPreset(null); // the settings from before the playlist
            Assert.Equal((20, 60, 0, true), (second.RangeMin, second.RangeMax, second.SpeedLimit, second.Invert));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlayAll_IsCancelledByAStopDuringTheScriptLookup(bool stop)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var coordinator = Substitute.For<IPlaybackCoordinator>();
            var queue = new QueueService();
            var (vm, dispatcher, _) = CreatePlaylistVm(null, coordinator, queue);
            vm.SelectedPlaylistItems.Add(new MediaItem { Id = 1, Filename = "a" });
            var lookup = new TaskCompletionSource<IReadOnlyDictionary<int, MediaItem>>();
            dispatcher.QueryAsync(Arg.Any<FindScriptsForVideosQuery>()).Returns(lookup.Task);

            var playing = vm.PlayAllCommand.ExecuteAsync(null);
            if (stop) coordinator.StopCount.Returns(1);
            lookup.SetResult(new Dictionary<int, MediaItem>());
            WaitFor(playing);

            Assert.Equal(stop ? 0 : 1, queue.Items.Count);
        });
    }

    /// <summary>The data went to another number, and the queue kept the old one: Play said "File not found".</summary>
    /// <summary>Emergency Stop before the queue came back, the active video gone, and a pattern started at once.</summary>
    [Theory]
    [InlineData("stopped")]
    [InlineData("gone")]
    [InlineData("pattern")]
    [InlineData("settings")] // the range and speed limit could not be read
    public void RestoredQueue_DoesNotPlayByItself(string what)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>
            {
                [SettingKeys.RestoreQueueOnStartup] = "true",
                [SettingKeys.QueueState] = """{"VideoIds":[1,2],"CurrentIndex":1,"WasPlaying":true}""",
            });
            var media = Substitute.For<IMediaFileRepository>();
            media.GetByIdsAsync(default!).ReturnsForAnyArgs(what == "gone" ? [Queued(1).Video] : [Queued(1).Video, Queued(2).Video]);
            var queue = new QueueService();
            var stopCount = 0;
            var coordinator = Substitute.For<IPlaybackCoordinator>();
            coordinator.StopCount.Returns(_ => stopCount);
            coordinator.IsPatternMode.Returns(what == "pattern");
            if (what == "settings")
                dispatcher.QueryAsync(Arg.Is<GetSettingQuery>(q => q.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>())
                    .Returns(Task.FromException<string?>(new IOException("locked")));
            var player = ViewModelTestHelpers.CreatePlayer(dispatcher, ViewModelTestHelpers.CreateHandy());
            var main = new MainViewModel(player, CreateLibraryVm().Vm, CreatePlaylistVm().Vm, null!, null!, null!, dispatcher, media, queue,
                new LibraryWatcher(Substitute.For<ILibraryRootRepository>(), dispatcher, NullLogger<LibraryWatcher>.Instance),
                coordinator, NullLogger<MainViewModel>.Instance);

            var restore = main.RestoreQueueOnStartupAsync(50);
            if (what == "stopped") stopCount = 1; // while it still waits
            WaitFor(restore);

            if (what == "pattern") Assert.Null(queue.CurrentItem);
            else Assert.True(player.LoadNextItemPaused);
            Assert.NotEmpty(queue.Items);
        });
    }

    /// <summary>The queue came back before the scan, without the videos whose files had returned meanwhile.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // another file is at that path now
    public void RestoredQueue_HasTheVideoThatReturned_AndDoesNotPlayIt(bool sameFile)
    {
        var file = Path.GetTempFileName();
        try
        {
            _avalonia.RunOnUiThread(() =>
            {
                var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>
                {
                    [SettingKeys.RestoreQueueOnStartup] = "true",
                    [SettingKeys.QueueState] = """{"VideoIds":[1,2],"CurrentIndex":0,"WasPlaying":true}""",
                });
                var media = Substitute.For<IMediaFileRepository>();
                media.GetByIdsAsync(default!).ReturnsForAnyArgs([Queued(2).Video]);
                media.GetByIdAsync(1).Returns(new MediaItem
                {
                    Id = 1, FullPath = file, Filename = "1", Extension = ".mp4", FileSize = 0,
                    ModifiedAt = File.GetLastWriteTimeUtc(file).AddDays(sameFile ? 0 : -1), MissingSince = DateTime.UtcNow,
                });
                var queue = new QueueService();
                var player = ViewModelTestHelpers.CreatePlayer(dispatcher, ViewModelTestHelpers.CreateHandy());
                var main = new MainViewModel(player, CreateLibraryVm().Vm, CreatePlaylistVm().Vm, null!, null!, null!, dispatcher, media, queue,
                    new LibraryWatcher(Substitute.For<ILibraryRootRepository>(), dispatcher, NullLogger<LibraryWatcher>.Instance),
                    Substitute.For<IPlaybackCoordinator>(), NullLogger<MainViewModel>.Instance);
                main.CancelStartupScan();

                WaitFor(main.RestoreQueueOnStartupAsync(0));

                Assert.Equal(sameFile ? [1, 2] : new[] { 2 }, queue.Items.Select(q => q.Video.Id));
                Assert.True(player.LoadNextItemPaused);
            });
        }
        finally { File.Delete(file); }
    }

    /// <summary>"Remove" said that the file stays, and it stayed marked missing: it was in no list but this one.</summary>
    [Fact]
    public void FixMissing_AReturnedFile_IsNoLongerMarkedMissing()
    {
        var file = Path.GetTempFileName();
        try
        {
            _avalonia.RunOnUiThread(() =>
            {
                var video = new MediaItem
                {
                    Id = 7, FullPath = file, Filename = "clip", FileSize = 0,
                    ModifiedAt = File.GetLastWriteTimeUtc(file), MissingSince = DateTime.UtcNow,
                };
                var (vm, dispatcher, _, _) = CreateLibraryVm([video]);
                vm.ConfirmAction = _ => Task.FromResult(true);

                WaitFor(new MissingFileViewModel(video, vm).RemoveCommand.ExecuteAsync(null));

                dispatcher.Received(1).SendAsync(
                    new HandyPlaylistPlayer.Core.Features.Library.RelocateMediaFile.RelocateMediaFileCommand(7, file), Arg.Any<CancellationToken>());
                dispatcher.DidNotReceive().SendAsync(Arg.Any<RemoveMediaFromLibraryCommand>(), Arg.Any<CancellationToken>());
                Assert.Contains("there again", vm.StatusText);
            });
        }
        finally { File.Delete(file); }
    }

    /// <summary>A scan that found the open video in another place left it with its old number: place and history were lost.</summary>
    [Theory]
    [InlineData("button", true)]
    [InlineData("watcher", true)]
    [InlineData("button", false)] // gone without a trace: a video that plays still goes on
    public void AfterAScan_TheOpenVideoFollowsItsRow_AndNothingIsStopped(string scan, bool moved)
    {
        var file = Path.GetTempFileName();
        try
        {
            _avalonia.RunOnUiThread(() =>
            {
                var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>());
                var media = Substitute.For<IMediaFileRepository>();
                var queue = new QueueService();
                var coordinator = Substitute.For<IPlaybackCoordinator>();
                var mpv = Substitute.For<IVideoPlayer>();
                mpv.GetTracks().Returns(new List<MpvTrack>());
                var player = new PlayerViewModel(dispatcher, coordinator, queue, ViewModelTestHelpers.CreateHandy(), mpv,
                    new OverrideControlsViewModel(coordinator, dispatcher, NullLogger<OverrideControlsViewModel>.Instance),
                    new QueuePanelViewModel(queue, dispatcher), media,
                    Substitute.For<IPlaybackHistoryRepository>(), NullLogger<PlayerViewModel>.Instance);
                var library = CreateLibraryVm().Vm;
                var watcher = new LibraryWatcher(Substitute.For<ILibraryRootRepository>(), dispatcher, NullLogger<LibraryWatcher>.Instance);
                var main = new MainViewModel(player, library, CreatePlaylistVm().Vm, null!, null!, null!, dispatcher, media, queue,
                    watcher, coordinator, NullLogger<MainViewModel>.Instance);
                main.CancelStartupScan();
                var open = Queued(1);
                (open.Video.FullPath, open.Video.Extension, open.Video.FileSize) = ("/old/1.mp4", ".mp4", 5);
                queue.Enqueue([open]);
                queue.JumpTo(0);
                Waits.Block(() => player.OverrideControls.CurrentVideoId == 1 && !player.IsLoading, "the video to open",
                    () => Dispatcher.UIThread.RunJobs());
                dispatcher.ClearReceivedCalls();
                media.GetByIdsAsync(default!).ReturnsForAnyArgs([]);
                if (moved)
                    media.FindByFilenameAsync("1.mp4", false).Returns([new MediaItem { Id = 9, FullPath = file, Filename = "1.mp4", Extension = ".mp4", FileSize = 5 }]);

                if (scan == "button") WaitFor(library.ScanAllCommand.ExecuteAsync(null));
                else ((EventHandler)typeof(LibraryWatcher).GetField("LibraryChanged", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(watcher)!).Invoke(watcher, EventArgs.Empty);

                var id = moved ? 9 : 1;
                Waits.Block(() => player.OverrideControls.CurrentVideoId == id, "the new number", () => Dispatcher.UIThread.RunJobs());
                Assert.Equal(id, Assert.Single(queue.Items).Video.Id);
                Assert.DoesNotContain(dispatcher.ReceivedCalls(), c => c.GetArguments()[0] is LoadMediaCommand or PlayPauseCommand or SeekCommand or StopPlaybackCommand);
            });
        }
        finally { File.Delete(file); }
    }

    /// <summary>Changes during the startup scan were missed: the folders were watched only after it.</summary>
    [Fact]
    public async Task StartupScan_WatchesTheFoldersBeforeItLooks()
    {
        var roots = Substitute.For<ILibraryRootRepository>();
        roots.GetAllAsync().Returns(new List<LibraryRoot>());
        var watchedAtScan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>());
        dispatcher.SendAsync(Arg.Any<ScanLibraryCommand>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            watchedAtScan.TrySetResult(Waits.Calls(roots, nameof(ILibraryRootRepository.GetAllAsync)) > 0);
            return Unit.Value;
        });
        using var watcher = new LibraryWatcher(roots, dispatcher, NullLogger<LibraryWatcher>.Instance);
        _avalonia.RunOnUiThread(() => _ = new MainViewModel(
            ViewModelTestHelpers.CreatePlayer(dispatcher, ViewModelTestHelpers.CreateHandy()),
            CreateLibraryVm().Vm, CreatePlaylistVm().Vm, null!, null!, null!, dispatcher,
            Substitute.For<IMediaFileRepository>(), new QueueService(), watcher,
            Substitute.For<IPlaybackCoordinator>(), NullLogger<MainViewModel>.Instance));

        await Waits.Until(() => watchedAtScan.Task.IsCompleted, "the startup scan",
            () => _avalonia.RunOnUiThread(() => Dispatcher.UIThread.RunJobs()));

        Assert.True(await watchedAtScan.Task);
    }

    /// <summary>With the drive off, the restored queue skipped to the last video and saved that as the place.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the file was deleted: the next one, as before
    public void RestoredQueue_DoesNotSkipOn_WhileTheDriveIsAway(bool away)
    {
        var folder = Directory.CreateTempSubdirectory("hp-restore-").FullName;
        var there = Path.Combine(folder, "2.mp4");
        File.WriteAllText(there, "video");
        try
        {
            _avalonia.RunOnUiThread(() =>
            {
                var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>
                {
                    [SettingKeys.RestoreQueueOnStartup] = "true",
                    [SettingKeys.QueueState] = """{"VideoIds":[1,2],"CurrentIndex":0,"WasPlaying":false}""",
                });
                var root = away ? Path.Combine(folder, "unplugged") : folder;
                var first = new MediaItem { Id = 1, LibraryRootId = 3, FullPath = Path.Combine(root, "1.mp4"), Filename = "1.mp4" };
                var second = new MediaItem { Id = 2, FullPath = there, Filename = "2.mp4" };
                dispatcher.SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == first.FullPath), Arg.Any<CancellationToken>())
                    .Returns(Task.FromException<Unit>(new FileNotFoundException("not there")));
                var media = Substitute.For<IMediaFileRepository>();
                media.GetByIdsAsync(default!).ReturnsForAnyArgs([first, second]);
                var roots = Substitute.For<ILibraryRootRepository>();
                roots.GetAllAsync().Returns([new LibraryRoot { Id = 3, Path = root }]);
                var queue = new QueueService();
                var coordinator = Substitute.For<IPlaybackCoordinator>();
                var mpv = Substitute.For<IVideoPlayer>();
                mpv.GetTracks().Returns(new List<MpvTrack>());
                var player = new PlayerViewModel(dispatcher, coordinator, queue, ViewModelTestHelpers.CreateHandy(), mpv,
                    new OverrideControlsViewModel(coordinator, dispatcher, NullLogger<OverrideControlsViewModel>.Instance),
                    new QueuePanelViewModel(queue, dispatcher), media,
                    Substitute.For<IPlaybackHistoryRepository>(), NullLogger<PlayerViewModel>.Instance, rootRepo: roots);
                var main = new MainViewModel(player, CreateLibraryVm().Vm, CreatePlaylistVm().Vm, null!, null!, null!, dispatcher, media, queue,
                    new LibraryWatcher(roots, dispatcher, NullLogger<LibraryWatcher>.Instance), coordinator, NullLogger<MainViewModel>.Instance);
                main.CancelStartupScan();

                WaitFor(main.RestoreQueueOnStartupAsync(0));
                Waits.Block(() => away ? player.ErrorText.Length > 0 : queue.CurrentIndex == 1 && !player.IsLoading, "the restored video",
                    () => Dispatcher.UIThread.RunJobs());

                Assert.Equal(away ? 0 : 1, queue.CurrentIndex);
                dispatcher.Received(away ? 0 : 1).SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == there), Arg.Any<CancellationToken>());
            });
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void RestoreDoesNotOvertakeAnExplicitVideoLookup() => _avalonia.RunOnUiThread(() =>
    {
        var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>
        {
            [SettingKeys.RestoreQueueOnStartup] = "true",
            [SettingKeys.QueueState] = """{"VideoIds":[1],"CurrentIndex":0,"WasPlaying":true}""",
        });
        var media = Substitute.For<IMediaFileRepository>();
        media.GetByIdsAsync(default!).ReturnsForAnyArgs([Queued(1).Video]);
        var lookup = new TaskCompletionSource<MediaItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
        media.GetByPathAsync("/chosen.mp4").Returns(lookup.Task);
        var queue = new QueueService();
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        var mpv = Substitute.For<IVideoPlayer>();
        mpv.GetTracks().Returns(new List<MpvTrack>());
        var player = new PlayerViewModel(dispatcher, coordinator, queue, ViewModelTestHelpers.CreateHandy(), mpv,
            new OverrideControlsViewModel(coordinator, dispatcher, NullLogger<OverrideControlsViewModel>.Instance),
            new QueuePanelViewModel(queue, dispatcher), media,
            Substitute.For<IPlaybackHistoryRepository>(), NullLogger<PlayerViewModel>.Instance);
        var main = new MainViewModel(player, CreateLibraryVm().Vm, CreatePlaylistVm().Vm,
            null!, null!, null!, dispatcher, media, queue,
            new LibraryWatcher(Substitute.For<ILibraryRootRepository>(), dispatcher, NullLogger<LibraryWatcher>.Instance),
            coordinator, NullLogger<MainViewModel>.Instance);
        main.CancelStartupScan();

        var open = player.OpenVideoFileAsync("/chosen.mp4");
        Waits.Block(() => Waits.Calls(media, nameof(IMediaFileRepository.GetByPathAsync)) > 0,
            "the explicit lookup", () => Dispatcher.UIThread.RunJobs());
        WaitFor(main.RestoreQueueOnStartupAsync(0));
        lookup.SetResult(null);
        WaitFor(open);
        Waits.Block(() => !player.IsLoading, "the chosen video", () => Dispatcher.UIThread.RunJobs());

        Assert.Equal("/chosen.mp4", queue.CurrentItem?.Video.FullPath);
        dispatcher.Received(1).SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    });

    /// <summary>A click on another page right after the start: the video of last time started there, unseen.</summary>
    [Theory]
    [InlineData("seen", true)]
    [InlineData("hidden before", false)]
    [InlineData("hidden while loading", false)]
    [InlineData("missing, then hidden", false)] // the next one takes its place
    public void RestoredQueue_DoesNotPlay_WhereTheVideoIsNotSeen(string what, bool plays) => _avalonia.RunOnUiThread(() =>
    {
        var dispatcher = ViewModelTestHelpers.CreateDispatcher(new Dictionary<string, string?>
        {
            [SettingKeys.RestoreQueueOnStartup] = "true",
            [SettingKeys.QueueState] = """{"VideoIds":[1,2],"CurrentIndex":0,"WasPlaying":true}""",
        });
        var first = new MediaItem { Id = 1, FullPath = "/gone/1.mp4", Filename = "1.mp4" };
        var second = new MediaItem { Id = 2, FullPath = "/gone/2.mp4", Filename = "2.mp4" };
        var load = new TaskCompletionSource<Unit>();
        dispatcher.SendAsync(Arg.Is<LoadMediaCommand>(c => c.VideoPath == first.FullPath), Arg.Any<CancellationToken>()).Returns(load.Task);
        var media = Substitute.For<IMediaFileRepository>();
        media.GetByIdsAsync(default!).ReturnsForAnyArgs([first, second]);
        var queue = new QueueService();
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        var mpv = Substitute.For<IVideoPlayer>();
        mpv.GetTracks().Returns(new List<MpvTrack>());
        var player = new PlayerViewModel(dispatcher, coordinator, queue, ViewModelTestHelpers.CreateHandy(), mpv,
            new OverrideControlsViewModel(coordinator, dispatcher, NullLogger<OverrideControlsViewModel>.Instance),
            new QueuePanelViewModel(queue, dispatcher), media,
            Substitute.For<IPlaybackHistoryRepository>(), NullLogger<PlayerViewModel>.Instance);
        var main = new MainViewModel(player, CreateLibraryVm().Vm, CreatePlaylistVm().Vm, null!, null!, null!, dispatcher, media, queue,
            new LibraryWatcher(Substitute.For<ILibraryRootRepository>(), dispatcher, NullLogger<LibraryWatcher>.Instance),
            coordinator, NullLogger<MainViewModel>.Instance);
        main.CancelStartupScan();
        if (what == "hidden before") player.IsVideoVisible = false;

        WaitFor(main.RestoreQueueOnStartupAsync(0));
        Settle(() => dispatcher.ReceivedCalls().Any(c => c.GetArguments()[0] is LoadMediaCommand));
        if (what is "hidden while loading" or "missing, then hidden") player.IsVideoVisible = false;
        if (what == "missing, then hidden") load.SetException(new FileNotFoundException());
        else load.SetResult(Unit.Value);
        Settle(() => !player.IsLoading && queue.CurrentIndex == (what == "missing, then hidden" ? 1 : 0));

        dispatcher.Received(plays ? 1 : 0).SendAsync(Arg.Any<PlayPauseCommand>(), Arg.Any<CancellationToken>());
    });

    [Theory]
    [InlineData(9)]
    [InlineData(7)] // no scan found it yet: the same number with the new path
    public void Relocate_ToAFileThatHasItsOwnNumber_MovesTheQueueToIt(int rowId)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var video = new MediaItem { Id = 7, FullPath = "/missing/a.mp4", Filename = "a" };
            var media = Substitute.For<IMediaFileRepository>();
            media.GetByPathAsync("/new/b.mp4").Returns(new MediaItem { Id = rowId, FullPath = "/new/b.mp4", Filename = "b" });
            var (vm, _, _, queue) = CreateLibraryVm([video], media: media);
            queue.Enqueue([new QueueItem { Video = video }]);
            vm.PickVideoFileAction = () => Task.FromResult<string?>("/new/b.mp4");

            WaitFor(new MissingFileViewModel(video, vm).RelocateCommand.ExecuteAsync(null));

            Assert.Equal((rowId, "/new/b.mp4"), (queue.Items[0].Video.Id, queue.Items[0].Video.FullPath));
        });
    }

    [Fact]
    public void MissingFileRemove_UsesLibraryOnlyCommand_RemovesFromParentLists_AndShowsErrors()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var video = new MediaItem { Id = 7, FullPath = "/missing/clip.mp4", Filename = "clip" };
            var (vm, dispatcher, _, _) = CreateLibraryVm([video]);
            var missing = new MissingFileViewModel(video, vm);
            vm.MissingFiles.Add(missing);
            vm.MissingCount = 1;
            vm.ShowMissingFiles = true;
            Assert.Equal("clip.mp4", missing.DisplayName);

            string? question = null;
            vm.ConfirmAction = q => { question = q; return Task.FromResult(false); };
            WaitFor(missing.RemoveCommand.ExecuteAsync(null));
            Assert.Contains("playback history", question);
            Assert.Single(vm.MissingFiles);

            vm.ConfirmAction = _ => Task.FromResult(true);
            WaitFor(missing.RemoveCommand.ExecuteAsync(null));
            Assert.False(vm.ShowMissingFiles); // it stayed open without files

            dispatcher.Received(1).SendAsync(
                Arg.Is<RemoveMediaFromLibraryCommand>(c => c.Item.Id == 7), Arg.Any<CancellationToken>());
            dispatcher.DidNotReceive().SendAsync(
                Arg.Any<DeleteMediaFilesCommand>(), Arg.Any<CancellationToken>());
            Assert.Empty(vm.MissingFiles);
            Assert.Equal(0, vm.MissingCount);
            Assert.Empty(vm.Items);
            Assert.Contains("Removed", vm.StatusText);
            // Searching clears/repopulates Items from _allItems — confirming _allItems was also updated.
            vm.SearchText = "clip";
            Assert.Empty(vm.Items);

            var failing = new MissingFileViewModel(video, vm);
            dispatcher.SendAsync(Arg.Any<RemoveMediaFromLibraryCommand>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<Unit>(new InvalidOperationException("db locked")));
            WaitFor(failing.RemoveCommand.ExecuteAsync(null));
            Assert.Contains("db locked", vm.StatusText);
        });
    }

    [Fact]
    public void FixMissing_KeepsAFileThatIsThereAgain()
    {
        var file = Path.GetTempFileName();
        try
        {
            _avalonia.RunOnUiThread(() =>
            {
                var video = new MediaItem { Id = 7, FullPath = file, Filename = "clip" };
                var (vm, dispatcher, _, _) = CreateLibraryVm([video]);
                vm.ConfirmAction = _ => Task.FromResult(true);

                WaitFor(new MissingFileViewModel(video, vm).RemoveCommand.ExecuteAsync(null));

                Assert.DoesNotContain(dispatcher.ReceivedCalls(), call => call.GetArguments().Any(a => a is RemoveMediaFromLibraryCommand));
                Assert.Contains("there again", vm.StatusText);
            });
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void DeleteSelected_ConfirmsPairedScriptCount_AndReportsFailedCount()
    {
        var dir = Path.Combine(Path.GetTempPath(), "not there"); // what is gone comes from the command, not from the disk
        _avalonia.RunOnUiThread(() =>
        {
            var v1 = new MediaItem { Id = 1, FullPath = Path.Combine(dir, "gone.mp4"), Filename = "gone" };
            var v2 = new MediaItem { Id = 2, FullPath = Path.Combine(dir, "locked.mp4"), Filename = "locked" };
            var script = new MediaItem { Id = 3, FullPath = Path.Combine(dir, "s.funscript"), Filename = "s", IsScript = true };
            var (vm, dispatcher, _, _) = CreateLibraryVm([v1, v2]);
            vm.Items[0].IsSelected = true;
            vm.Items[0].IsPaired = true;
            vm.Items[1].IsSelected = true;
            dispatcher.QueryAsync(Arg.Is<FindScriptsForVideosQuery>(q => q.VideoFileIds.Single() == 1))
                .Returns(new Dictionary<int, MediaItem> { [1] = script });
            dispatcher.SendAsync(Arg.Any<DeleteMediaFilesCommand>(), Arg.Any<CancellationToken>()).Returns(new HashSet<int> { 1, 3 });

            string? confirmText = null;
            vm.ConfirmAction = msg =>
            {
                confirmText = msg;
                return Task.FromResult(true);
            };

            WaitFor(vm.DeleteSelectedCommand.ExecuteAsync(null));

            Assert.NotNull(confirmText);
            Assert.Contains("2 items", confirmText);
            Assert.Contains("1 paired script", confirmText);
            Assert.Equal("Deleted 1 item, 1 could not be deleted (in use, or the drive is not connected)", vm.StatusText);
        });
    }

    private static List<MediaItem> Videos(int count) =>
        Enumerable.Range(1, count).Select(i => new MediaItem { Id = i, FullPath = $"/v/{i:D2}.mp4", Filename = $"{i:D2}" }).ToList();

    /// <summary>A scan during the question makes new rows, and the deleted video stayed in the list.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(40)] // these go in one step
    public void DeleteSelected_AfterAReloadDuringTheQuestion_RemovesTheVideos(int count)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, _, queue) = CreateLibraryVm(Videos(count + 1));
            queue.Enqueue([Queued(1), Queued(count + 1)]);
            foreach (var item in vm.Items.Take(count)) item.IsSelected = true;
            vm.OnItemSelectionChanged();
            dispatcher.SendAsync(Arg.Any<DeleteMediaFilesCommand>(), Arg.Any<CancellationToken>()).Returns(Enumerable.Range(1, count).ToHashSet());
            vm.ConfirmAction = async _ =>
            {
                await vm.RefreshAsync();
                Assert.Equal(count, vm.SelectedCount); // the checks stay
                return true;
            };

            WaitFor(vm.DeleteSelectedCommand.ExecuteAsync(null));

            Assert.Equal(count + 1, Assert.Single(vm.Items).MediaItem.Id);
            Assert.False(vm.HasSelection);
            vm.SearchText = "0";
            vm.SearchText = "";
            Assert.Single(vm.Items);
            Assert.Equal([count + 1], queue.Items.Select(q => q.Video.Id)); // a deleted video stayed in the queue
        });
    }

    [Theory]
    [InlineData(3, new[] { 3 })]    // not checked: only this one
    [InlineData(2, new[] { 1, 2 })] // one of the checked ones
    public void AddToPlaylist_OfTheMenu_TakesTheVideoThatWasClicked(int clicked, int[] expected)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var playlists = Substitute.For<IPlaylistRepository>();
            var (vm, _, _, _) = CreateLibraryVm(Videos(3), playlists);
            vm.Items[0].IsSelected = vm.Items[1].IsSelected = true;
            vm.MenuItem = vm.Items[clicked - 1];
            vm.SelectedItem = null; // a reload while the menu is open

            WaitFor(vm.AddToPlaylistCommand.ExecuteAsync(new Playlist { Id = 5, Name = "Mine" }));

            playlists.Received(1).AddItemsBatchAsync(5, Arg.Is<IReadOnlyList<int>>(ids => ids.SequenceEqual(expected)));
        });
    }

    [Fact]
    public void SelectAll_SaysWhetherAllShownVideosAreChecked()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, _, _) = CreateLibraryVm(Videos(12));
            vm.SearchText = "01";
            vm.SelectAllChecked = true;
            Assert.Equal(1, vm.SelectedCount);

            vm.SearchText = "";
            Assert.False(vm.SelectAllChecked);
            Assert.Equal(1, vm.SelectedCount); // only the box changed

            vm.SelectAllChecked = true;
            Assert.Equal(12, vm.SelectedCount);
        });
    }

    [Fact]
    public void CloseDuplicates_StopsTheSearch()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, _, _) = CreateLibraryVm([]);
            dispatcher.QueryAsync(Arg.Any<FindDuplicatesQuery>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()); // ends only when cancelled
                return new List<DuplicateGroup>();
            });

            var search = vm.FindDuplicatesCommand.ExecuteAsync(null);
            vm.CloseDuplicatesCommand.Execute(null);
            WaitFor(search);

            Assert.False(vm.IsDuplicateScan);
            Assert.False(vm.ShowDuplicates);
            Assert.Empty(vm.DuplicateStatus);
        });
    }

    [Fact]
    public void VideoDeletedDuringAReload_DoesNotComeBack()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, _, _) = CreateLibraryVm([new() { Id = 1, Filename = "a" }, new() { Id = 2, Filename = "b" }]);
            WaitFor(vm.RefreshAsync());
            var roots = new TaskCompletionSource<List<LibraryRoot>>();
            dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(roots.Task);

            var loading = vm.RefreshAsync();
            vm.RemoveMediaItemFromList(1);
            roots.SetResult([]);
            WaitFor(loading);

            Assert.Equal([2], vm.Items.Select(i => i.MediaItem.Id));
        });
    }

    /// <summary>Only the files of the folder that reported last were named, and then not the folder that was gone.</summary>
    [Fact]
    public void ScanAll_NamesTheSkippedFilesOfEveryFolder_AndTheMissingFolder()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, _, _) = CreateLibraryVm([]);
            dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>())
                .Returns([new LibraryRoot { Id = 1, Path = "A", Status = "online" }, new LibraryRoot { Id = 2, Path = "B", Status = "offline" }]);
            dispatcher.SendAsync(Arg.Do<ScanLibraryCommand>(command =>
            {
                command.Progress!.Report(new ScanProgress(1, 1, 1, null, ["one.mp4"]));
                command.Progress.Report(new ScanProgress(1, 1, 1, null, ["/a/two.mp4", "/b/two.mp4"]));
            }), Arg.Any<CancellationToken>());

            WaitFor(vm.ScanAllCommand.ExecuteAsync(null));

            Assert.Contains("B", vm.ScanStatus);
            Assert.Contains("3 files skipped (in use or not readable): two.mp4, two.mp4, one.mp4", vm.ScanStatus);
        });
    }

    /// <summary>The panel went on from the old place after videos before it were removed.</summary>
    [Fact]
    public void Queue_WhenEarlierVideosAreRemoved_KeepsTheRightCurrentVideo()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            queue.Enqueue(Enumerable.Range(1, 5).Select(i => new QueueItem { Video = new MediaItem { Id = i } }));
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());
            queue.JumpTo(3);
            Settle();

            panel.RemoveSelectedCommand.Execute(panel.Items.Take(2).ToList());
            Settle();

            Assert.Equal(1, panel.CurrentIndex);
            Assert.Equal([false, true, false], panel.Items.Select(i => i.IsCurrent));

            queue.Remove(0); // one at a time goes another way
            Settle();
            Assert.Equal([true, false], panel.Items.Select(i => i.IsCurrent));
        });
    }

    [Fact]
    public void Queue_DeleteFromDisk_RemovesTheVideo_AlsoWhenTheListWasMadeAgainDuringTheQuestion()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            queue.Enqueue(Enumerable.Range(1, 3).Select(i => new QueueItem { Video = new MediaItem { Id = i, Filename = $"v{i}", FullPath = $"/v/{i}.mp4" } }));
            var dispatcher = Substitute.For<IDispatcher>();
            dispatcher.SendAsync(Arg.Any<DeleteMediaFilesCommand>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlySet<int>>(new HashSet<int> { 2 }));
            var panel = new QueuePanelViewModel(queue, dispatcher)
            {
                ConfirmAction = _ =>
                {
                    queue.SortByComparison((a, b) => b.Video.Id - a.Video.Id);
                    Settle();
                    return Task.FromResult(true);
                }
            };

            WaitFor(panel.DeleteFromDiskCommand.ExecuteAsync(panel.Items[1]));

            Assert.Equal([3, 1], queue.Items.Select(i => i.Video.Id));
        });
    }

    [Fact]
    public void MissingScriptRelocate_AsksForAScript()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var script = new MediaItem { Id = 1, FullPath = "/missing/a.funscript", Filename = "a", IsScript = true };
            var (vm, dispatcher, _, _) = CreateLibraryVm([]);
            vm.PickVideoFileAction = () => Task.FromResult<string?>("/lib/a.mp4");
            vm.PickScriptAction = () => Task.FromResult<string?>("/lib/a.funscript");

            WaitFor(new MissingFileViewModel(script, vm).RelocateCommand.ExecuteAsync(null));

            dispatcher.Received(1).SendAsync(new RelocateMediaFileCommand(1, "/lib/a.funscript"), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public void MissingFileRelocate_DuplicatePath_ShowsClearMessageAndKeepsItem()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var video = new MediaItem { Id = 1, FullPath = "/missing/a.mp4", Filename = "a" };
            var (vm, dispatcher, _, _) = CreateLibraryVm([video]);
            vm.PickVideoFileAction = () => Task.FromResult<string?>("/lib/existing.mp4");
            dispatcher.SendAsync(Arg.Any<RelocateMediaFileCommand>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<Unit>(new SqliteException("UNIQUE constraint failed: media_files.full_path", 19)));

            var missing = new MissingFileViewModel(video, vm);
            vm.MissingFiles.Add(missing);
            vm.MissingCount = 1;

            WaitFor(missing.RelocateCommand.ExecuteAsync(null));

            Assert.Single(vm.MissingFiles);
            Assert.Equal(1, vm.MissingCount);
            Assert.Equal("That file is already in the library.", vm.StatusText);
        });
    }

    [Fact]
    public void ShowMissingFiles_RunsTheCheckOffTheWindowThread()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, _, _) = CreateLibraryVm([]);
            var windowThread = Environment.CurrentManagedThreadId;
            var queryThread = 0;
            dispatcher.QueryAsync(Arg.Any<GetMissingFilesQuery>()).Returns(_ =>
            {
                queryThread = Environment.CurrentManagedThreadId;
                return Task.FromResult(new List<MediaItem>());
            });

            WaitFor(vm.ShowMissingFilesPanelCommand.ExecuteAsync(null));

            Assert.NotEqual(0, queryThread);
            Assert.NotEqual(windowThread, queryThread);
        });
    }

    /// <summary>A share whose clock is behind: the scan takes a deleted video for one of a drive that is away.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DeletingAVideoThatIsNotThere_InAFolderThatIs_CanRemoveItFromTheLibrary(bool hasFolder, bool agrees) => _avalonia.RunOnUiThread(() =>
    {
        var folder = Directory.CreateTempSubdirectory("hp-gone-").FullName;
        try
        {
            var video = new MediaItem { Id = 1, FullPath = Path.Combine(folder, hasFolder ? "" : "away", "a.mp4"), Filename = "a", Extension = ".mp4" };
            var (vm, dispatcher, _, _) = CreateLibraryVm([video]);
            dispatcher.SendAsync(Arg.Any<DeleteMediaFilesCommand>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlySet<int>>(new HashSet<int>()));
            var questions = 0;
            vm.ConfirmAction = _ => Task.FromResult(++questions == 1 || agrees); // the first one is "Delete from disk?"

            WaitFor(vm.DeleteItemCommand.ExecuteAsync(vm.Items[0]));

            var isRemoved = hasFolder && agrees;
            Assert.Equal(hasFolder ? 2 : 1, questions);
            dispatcher.Received(isRemoved ? 1 : 0).SendAsync(Arg.Any<RemoveMediaFromLibraryCommand>(), Arg.Any<CancellationToken>());
            Assert.Equal(isRemoved ? 0 : 1, vm.Items.Count);
        }
        finally { Directory.Delete(folder, recursive: true); }
    });

    /// <summary>On a slow drive the check takes long, and nothing showed that it ran.</summary>
    [Fact]
    public void FixMissing_SaysThatItChecks_AndWhenNothingIsMissing() => _avalonia.RunOnUiThread(() =>
    {
        var (vm, dispatcher, _, _) = CreateLibraryVm([]);
        var check = new TaskCompletionSource<List<MediaItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.QueryAsync(Arg.Any<GetMissingFilesQuery>()).Returns(check.Task);

        var shown = vm.ShowMissingFilesPanelCommand.ExecuteAsync(null);
        Assert.Equal("Checking for missing files...", vm.StatusText);

        check.SetResult([]);
        WaitFor(shown);
        Assert.Equal("No files are missing", vm.StatusText);
    });

    [Fact]
    public void PlaylistList_SlowLoadOfA_DoesNotOverwriteSelectedPlaylistB()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var a = new Playlist { Id = 1, Name = "A" };
            var b = new Playlist { Id = 2, Name = "B" };
            var (vm, dispatcher, _) = CreatePlaylistVm([a, b]);

            var loadA = new TaskCompletionSource<List<MediaItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var itemA = new MediaItem { Id = 10, Filename = "fromA" };
            var itemB = new MediaItem { Id = 20, Filename = "fromB" };
            dispatcher.QueryAsync(Arg.Is<GetPlaylistItemsQuery>(q => q.PlaylistId == 1)).Returns(loadA.Task);
            dispatcher.QueryAsync(Arg.Is<GetPlaylistItemsQuery>(q => q.PlaylistId == 2)).Returns(Task.FromResult(new List<MediaItem> { itemB }));

            vm.SelectedPlaylist = a;
            vm.SelectedPlaylist = b;
            Settle(() => vm.SelectedPlaylistItems.Count > 0);
            Assert.Equal(["fromB"], vm.SelectedPlaylistItems.Select(i => i.Filename));

            loadA.SetResult([itemA]);
            Thread.Sleep(20); // the older list must not take the place of the newer one
            Settle();
            Assert.Equal(["fromB"], vm.SelectedPlaylistItems.Select(i => i.Filename));
        });
    }

    [Fact]
    public void PlaylistList_ImportM3U_UsesReturnedPlaylistId_NotExistingSameName()
    {
        var tempDir = Directory.CreateTempSubdirectory("hp-m3u-").FullName;
        var m3uPath = Path.Combine(tempDir, "Mix.m3u");
        var videoPath = Path.Combine(tempDir, "clip.mp4");
        File.WriteAllLines(m3uPath, ["#EXTM3U", videoPath]);
        try
        {
            _avalonia.RunOnUiThread(() =>
            {
                var existing = new Playlist { Id = 1, Name = "Mix" };
                var (vm, dispatcher, playlistRepo) = CreatePlaylistVm([existing]);
                vm.OpenFileAction = () => Task.FromResult<string?>(m3uPath);
                dispatcher.QueryAsync(Arg.Any<GetLibraryItemsQuery>()).Returns([
                    new MediaItem { Id = 55, FullPath = videoPath, Filename = "clip", Extension = ".mp4" }
                ]);
                playlistRepo.CreateAsync("Mix").Returns(42);

                WaitFor(vm.ImportM3UCommand.ExecuteAsync(null));

                playlistRepo.Received(1).AddItemsBatchAsync(
                    42, Arg.Is<IReadOnlyList<int>>(ids => ids.SequenceEqual(new[] { 55 })));
                playlistRepo.DidNotReceive().AddItemsBatchAsync(1, Arg.Any<IReadOnlyList<int>>());
            });
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PlaylistList_CreateSmartPlaylist_AsksAName_AndCancelStops()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, playlistRepo) = CreatePlaylistVm();
            playlistRepo.CreateAsync(default!, default!, default).ReturnsForAnyArgs(7);

            vm.PromptAction = (_, _) => Task.FromResult<string?>(null);
            WaitFor(vm.CreateSmartPlaylistCommand.ExecuteAsync("With a script"));
            playlistRepo.DidNotReceiveWithAnyArgs().CreateAsync(default!, default!, default);

            vm.PromptAction = (_, suggested) => Task.FromResult<string?>(suggested);
            WaitFor(vm.CreateSmartPlaylistCommand.ExecuteAsync("With a script"));
            playlistRepo.Received().CreateAsync("With a script", PlaylistTypes.Smart, null);
            playlistRepo.Received().UpdateFilterAsync(7, """{"paired":"yes"}""");
        });
    }

    /// <summary>A playlist could only play from its first video.</summary>
    [Fact]
    public void PlaylistList_PlaysFromOneVideo_WithTheRestAroundIt()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService { ShuffleMode = ShuffleMode.ShuffleOnce };
            var playlist = new Playlist { Id = 1, Name = "A" };
            var (vm, dispatcher, _) = CreatePlaylistVm([playlist], queue: queue);
            dispatcher.QueryAsync(Arg.Any<GetPlaylistItemsQuery>()).Returns(
                new List<MediaItem> { new() { Id = 10, Filename = "a" }, new() { Id = 11, Filename = "b" }, new() { Id = 12, Filename = "c" } });
            Assert.Contains("Choose", vm.EmptyText);
            vm.SelectedPlaylist = playlist;
            Settle(() => vm.SelectedPlaylistItems.Count == 3);
            Assert.Equal("", vm.EmptyText);
            vm.PlaylistItemFilter = "b";

            WaitFor(vm.PlayFromItemCommand.ExecuteAsync(vm.FilteredPlaylistItems.Single()));

            Assert.Equal([10, 11, 12], queue.Items.Select(q => q.Video.Id));
            Assert.Equal(11, queue.CurrentItem?.Video.Id);
            vm.PlaylistItemFilter = "nothing";
            Assert.Contains("search", vm.EmptyText);
        });
    }

    /// <summary>The lookup of a long playlist can end after that of the one that was chosen later.</summary>
    [Fact]
    public void PlaylistList_TheLastChoicePlays_AndCountsAtOnceForEmergencyStop()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            var playlist = new Playlist { Id = 1, Name = "A" };
            var (vm, dispatcher, _) = CreatePlaylistVm([playlist], queue: queue);
            dispatcher.QueryAsync(Arg.Any<GetPlaylistItemsQuery>()).Returns(new List<MediaItem> { new() { Id = 10, Filename = "a" }, new() { Id = 11, Filename = "b" } });
            vm.SelectedPlaylist = playlist;
            Settle(() => vm.SelectedPlaylistItems.Count == 2);
            var lookups = new List<TaskCompletionSource<IReadOnlyDictionary<int, MediaItem>>>();
            dispatcher.QueryAsync(Arg.Any<FindScriptsForVideosQuery>()).Returns(_ => { lock (lookups) { lookups.Add(new()); return lookups[^1].Task; } });

            var all = vm.PlayAllCommand.ExecuteAsync(null);
            Settle(() => { lock (lookups) return lookups.Count >= 1; });
            var one = vm.PlayFromItemCommand.ExecuteAsync(vm.SelectedPlaylistItems[1]);
            Settle(() => { lock (lookups) return lookups.Count >= 2; });
            Assert.True(vm.IsStarting);
            lookups[1].SetResult(new Dictionary<int, MediaItem>());
            WaitFor(one);
            lookups[0].SetResult(new Dictionary<int, MediaItem>());
            WaitFor(all);

            Assert.Equal(11, queue.CurrentItem?.Video.Id);
            Assert.False(vm.IsStarting);
        });
    }

    /// <summary>The lengths that are read in the background put the list in order again, and the selection was gone.</summary>
    [Fact]
    public void Library_SortedByLength_KeepsTheSelection_WhenTheLengthsArrive()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var length = new TaskCompletionSource<long?>();
            var thumbs = Substitute.For<IThumbnailService>();
            thumbs.PrepareAsync(default, default!, default, default).ReturnsForAnyArgs(length.Task);
            var (vm, _, _, _) = CreateLibraryVm([new MediaItem { Id = 1, Filename = "a" }], look: "list;5;Duration;up", thumbs: thumbs);
            Settle();
            vm.SelectedItem = vm.Items[0];
            var resets = 0;
            vm.Items.CollectionChanged += (_, e) =>
            {
                if (e.Action != NotifyCollectionChangedAction.Reset) return;
                resets++;
                vm.SelectedItem = null; // as the list on the screen does
            };

            length.SetResult(60_000);
            Settle(() => resets > 0);

            Assert.Equal(1, resets);
            Assert.Equal(1, vm.SelectedItem?.MediaItem.Id);
        });
    }

    /// <summary>After every restart the library was a list again, in the order of the names.</summary>
    [Theory]
    [InlineData("grid;5;Duration;down", true, 5, "Duration \u25BC")]
    [InlineData("grid;9;Size;up", true, 3, "Name \u25B2")] // of another version
    [InlineData("x", false, 3, "Name \u25B2")]
    [InlineData(null, false, 3, "Name \u25B2")]
    public void Library_LooksAsTheLastTime(string? saved, bool grid, int size, string order)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, _, _) = CreateLibraryVm(look: saved);
            Assert.Equal((grid, size), (vm.IsGridView, vm.CardSizeStep));
            Assert.Contains(order, new[] { vm.SortIndicator_Duration, vm.SortIndicator_Name });
            dispatcher.DidNotReceive().SendAsync(Arg.Any<SaveSettingCommand>());

            vm.IsGridView = !grid;
            vm.SortByCommand.Execute("Folder");
            Settle(() => dispatcher.ReceivedCalls().Any(call => call.GetArguments()[0] is SaveSettingCommand { Key: SettingKeys.LibraryLook } save
                && save.Value.EndsWith(";Folder;up", StringComparison.Ordinal)));
            dispatcher.Received().SendAsync(new SaveSettingCommand(SettingKeys.LibraryLook, $"{(grid ? "list" : "grid")};{size};Folder;up"));
        });
    }

    [Fact]
    public void Library_SaysWhyItIsEmpty()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, _, _) = CreateLibraryVm();
            Assert.Contains("Add a folder", vm.EmptyText);
            Assert.Contains("drop", vm.EmptyText);
            dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns([new LibraryRoot { Id = 1, Path = "X:/a" }]);
            WaitFor(vm.RefreshAsync());
            Assert.Contains(".mp4", vm.EmptyText);
            dispatcher.QueryAsync(Arg.Any<GetLibraryItemsQuery>()).Returns([new MediaItem { Id = 1, Filename = "a", FullPath = "X:/a/a.mp4" }]);
            WaitFor(vm.RefreshAsync());
            vm.SearchText = "nothing";
            Assert.Contains("search", vm.EmptyText);
        });
    }

    [Fact]
    public void Stats_SayThatTheyCouldNotBeRead()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var media = Substitute.For<IMediaFileRepository>();
            media.GetAllVideosAsync().Returns<List<MediaItem>>(_ => throw new InvalidOperationException("busy"));
            var vm = new StatsViewModel(media, Substitute.For<IPairingRepository>(), Substitute.For<IPlaybackHistoryRepository>(),
                Substitute.For<IPlaylistRepository>(), NullLogger<StatsViewModel>.Instance);
            WaitFor(vm.Refresh());
            Settle();
            Assert.Contains("busy", vm.ErrorText);
            Assert.False(vm.HasNoHistory);
        });
    }

    [Theory]
    [InlineData(null, null, "Not known yet", "Library Duration")]
    [InlineData(60_000L, null, "1m 00s", "Library Duration (1 of 2 videos)")]
    [InlineData(60_000L, 60_000L, "2m 00s", "Library Duration")]
    public void Statistics_NeverShowsATotalOfUnknownLengths(long? first, long? second, string total, string label)
    {
        _avalonia.RunOnUiThread(() =>
        {
            var media = Substitute.For<IMediaFileRepository>();
            media.GetAllVideosAsync().Returns(Task.FromResult(new List<MediaItem> { new() { Id = 1, DurationMs = first }, new() { Id = 2, DurationMs = second } }));
            media.GetAllScriptsAsync().Returns(Task.FromResult(new List<MediaItem>()));
            var pairings = Substitute.For<IPairingRepository>();
            pairings.GetPairedVideoIdsAsync().Returns(Task.FromResult(new HashSet<int>()));
            var history = Substitute.For<IPlaybackHistoryRepository>();
            history.GetRecentAsync(50).Returns(Task.FromResult(new List<PlaybackHistoryEntry>()));
            var playlists = Substitute.For<IPlaylistRepository>();
            playlists.GetAllAsync().Returns(Task.FromResult(new List<Playlist>()));
            var vm = new StatsViewModel(media, pairings, history, playlists, NullLogger<StatsViewModel>.Instance);

            WaitFor(vm.Refresh());
            Settle();

            Assert.Null(vm.ErrorText);
            Assert.Equal(total, vm.TotalLibraryDuration);
            Assert.Equal(label, vm.LibraryDurationLabel);
        });
    }

    [Fact]
    public void Statistics_PlaysAVideoFromItsHistory_AndSaysWhenItIsGone()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var media = Substitute.For<IMediaFileRepository>();
            media.GetByIdAsync(1).Returns(new MediaItem { Id = 1 });
            media.GetByIdAsync(2).Returns(new MediaItem { Id = 2, MissingSince = DateTime.UtcNow });
            var vm = new StatsViewModel(media, Substitute.For<IPairingRepository>(), Substitute.For<IPlaybackHistoryRepository>(),
                Substitute.For<IPlaylistRepository>(), NullLogger<StatsViewModel>.Instance);
            var played = new List<int>();
            vm.PlayRequested = video => { played.Add(video.Id); return Task.CompletedTask; };

            WaitFor(vm.PlayAgainCommand.ExecuteAsync(new PlaybackHistoryEntry { MediaFileId = 1, Filename = "a" }));
            WaitFor(vm.PlayAgainCommand.ExecuteAsync(new PlaybackHistoryEntry { MediaFileId = 2, Filename = "b" }));

            Assert.Equal([1], played);
            Assert.Contains("'b' is not in the library", vm.ErrorText);
        });
    }

    [Fact]
    public void QueuePanel_PlayNext_FromBeforeCurrent_AndWhenCurrentIsLast()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            var q0 = new QueueItem { Video = new MediaItem { Id = 1, Filename = "a" } };
            var q1 = new QueueItem { Video = new MediaItem { Id = 2, Filename = "b" } };
            var q2 = new QueueItem { Video = new MediaItem { Id = 3, Filename = "c" } };
            var q3 = new QueueItem { Video = new MediaItem { Id = 4, Filename = "d" } };
            queue.Enqueue([q0, q1, q2, q3]);
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());

            // Current is index 2 (c); moving index 0 (a) should land right after c -> [b, c, a, d] with current=1.
            queue.JumpTo(2);
            panel.PlayNextCommand.Execute(panel.Items[0]);
            Assert.Equal([2, 3, 1, 4], queue.Items.Select(i => i.Video.Id));
            Assert.Equal(1, queue.CurrentIndex);
            Settle();
            Assert.Equal([2, 3, 1, 4], panel.Items.Select(i => i.QueueItem.Video.Id));
            Assert.Equal(3, Assert.Single(panel.Items, i => i.IsCurrent).QueueItem.Video.Id);

            // Current is last (index 3 = d); moving index 0 (b) should land right after d -> [c, a, d, b] with current=2.
            queue.JumpTo(3);
            Settle();
            panel.PlayNextCommand.Execute(panel.Items[0]);
            Assert.Equal([3, 1, 4, 2], queue.Items.Select(i => i.Video.Id));
            Assert.Equal(2, queue.CurrentIndex);
        });
    }

    [Fact]
    public void Queue_WithManyVideosAtOnce_CountsTheTotalOnce_AndLoadsPicturesOnlyWhenAsked()
    {
        var pictures = Directory.CreateTempSubdirectory("hp-queue-").FullName;
        // 1x1 PNG
        File.WriteAllBytes(Path.Combine(pictures, "1.jpg"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());
            panel.SetThumbnailDir(pictures);
            var headers = 0;
            panel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(panel.HeaderText)) headers++; };
            Settle();
            headers = 0;

            queue.Enqueue(Enumerable.Range(1, 2000).Select(i => new QueueItem { Video = new MediaItem { Id = i, DurationMs = 60_000 } }));
            Settle();

            Assert.Equal(2000, panel.Items.Count);
            Assert.InRange(headers, 1, 2);
            Assert.StartsWith("Queue (2000)", panel.HeaderText);
            Assert.All(panel.Items, i => Assert.Null(i.Thumbnail));
            panel.ShowPicture(panel.Items[0]);
            Assert.NotNull(panel.Items[0].Thumbnail);
            QueuePanelViewModel.HidePicture(panel.Items[0]);
            Assert.Null(panel.Items[0].Thumbnail);
        });
        Directory.Delete(pictures, recursive: true);
    }

    [Fact]
    public void QueueItem_Duration_FormatsHoursAndMinutes()
    {
        var oneHour = new QueueItemViewModel(
            new QueueItem { Video = new MediaItem { Id = 1, DurationMs = (1 * 3600 + 5 * 60 + 30) * 1000L } }, false);
        var shortClip = new QueueItemViewModel(
            new QueueItem { Video = new MediaItem { Id = 2, DurationMs = (5 * 60 + 30) * 1000L } }, false);

        Assert.Equal("1:05:30", oneHour.Duration);
        Assert.Equal("05:30", shortClip.Duration);
    }

    [Fact]
    public void SetScriptOffset_UsesRealOffsetAsDefault_AndValidatesInput()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var video = new MediaItem { Id = 1, FullPath = "/v/a.mp4", Filename = "a" };
            var (vm, dispatcher, pairingRepo, _) = CreateLibraryVm([video]);
            vm.Items[0].IsPaired = true;
            pairingRepo.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 9, OffsetMs = -125 });

            string? gotPrompt = null, gotDefault = null;
            vm.PromptAction = (p, d) =>
            {
                gotPrompt = p;
                gotDefault = d;
                return Task.FromResult<string?>("not-a-number");
            };
            WaitFor(vm.SetScriptOffsetCommand.ExecuteAsync(vm.Items[0]));
            Assert.Contains("-125", gotPrompt);
            Assert.Equal("-125", gotDefault);
            Assert.Equal("Offset must be a whole number of milliseconds", vm.StatusText);

            vm.PromptAction = (_, _) => Task.FromResult<string?>("-900"); // the player would make -500 of it
            WaitFor(vm.SetScriptOffsetCommand.ExecuteAsync(vm.Items[0]));
            Assert.Equal("Offset must be between -500 and 500 ms", vm.StatusText);
            dispatcher.DidNotReceive().SendAsync(Arg.Any<UpdatePairingOffsetCommand>(), Arg.Any<CancellationToken>());

            vm.Items[0].IsPaired = false;
            WaitFor(vm.SetScriptOffsetCommand.ExecuteAsync(vm.Items[0])); // nothing happened, without a word
            Assert.Contains("has no script", vm.StatusText);
            vm.Items[0].IsPaired = true;

            vm.PromptAction = (_, _) => Task.FromResult<string?>("250");
            WaitFor(vm.SetScriptOffsetCommand.ExecuteAsync(vm.Items[0]));
            dispatcher.Received(1).SendAsync(
                Arg.Is<UpdatePairingOffsetCommand>(c => c.VideoId == 1 && c.ScriptId == 9 && c.OffsetMs == 250),
                Arg.Any<CancellationToken>());
            Assert.Contains("250", vm.StatusText);
        });
    }

    [Fact]
    public void MarkWatchedAndUnwatched_UpdatesWatchedAtAndShowsJustNow()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var video = new MediaItem { Id = 1, FullPath = "/v/a.mp4", Filename = "a" };
            var (vm, _, _, _) = CreateLibraryVm([video]);
            var item = vm.Items[0];

            WaitFor(vm.MarkWatchedCommand.ExecuteAsync(item));
            Assert.NotNull(item.MediaItem.WatchedAt);
            Assert.Equal("Just now", item.WatchedStatus);

            WaitFor(vm.MarkUnwatchedCommand.ExecuteAsync(item));
            Assert.Null(item.MediaItem.WatchedAt);
            Assert.Equal("", item.WatchedStatus);
        });
    }

    /// <summary>"Add Folder" during "Scan All" saved the folder and never scanned it.</summary>
    [Fact]
    public void AddFolder_DuringAScan_ScansItAfterThatScan()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, dispatcher, _, _) = CreateLibraryVm([]);
            var all = new TaskCompletionSource<Unit>();
            dispatcher.SendAsync(Arg.Any<ScanLibraryCommand>(), Arg.Any<CancellationToken>()).Returns(all.Task);
            dispatcher.SendAsync(Arg.Any<AddLibraryRootCommand>(), Arg.Any<CancellationToken>()).Returns(4);
            vm.PickFolderAsync = _ => Task.FromResult<string?>("/new");
            var scanning = vm.ScanAllCommand.ExecuteAsync(null);

            WaitFor(vm.AddRootCommand.ExecuteAsync(null!));
            dispatcher.DidNotReceive().SendAsync(Arg.Any<ScanLibraryRootCommand>(), Arg.Any<CancellationToken>());
            Assert.Contains("after this scan", vm.StatusText);

            all.SetResult(Unit.Value);
            WaitFor(scanning);
            dispatcher.Received(1).SendAsync(Arg.Is<ScanLibraryRootCommand>(c => c.RootId == 4), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public void SetScriptOffset_OfTheOpenVideo_SaysWhenItIsUsed()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var video = new MediaItem { Id = 1, FullPath = "/v/a.mp4", Filename = "a" };
            var (vm, _, pairingRepo, queue) = CreateLibraryVm([video]);
            vm.Items[0].IsPaired = true;
            pairingRepo.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 9 });
            vm.PromptAction = (_, _) => Task.FromResult<string?>("50");

            WaitFor(vm.SetScriptOffsetCommand.ExecuteAsync(vm.Items[0]));
            Assert.Equal("Saved script offset: 50 ms", vm.StatusText);

            queue.Enqueue([new QueueItem { Video = video }]);
            queue.Next();
            WaitFor(vm.SetScriptOffsetCommand.ExecuteAsync(vm.Items[0]));
            Assert.Equal("Saved script offset: 50 ms. It is used the next time this video opens.", vm.StatusText);
        });
    }

    /// <summary>The window stopped while 20,000 videos were read.</summary>
    [Fact]
    public void Playlists_ReadAndReorder_OffTheWindowThread()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var playlist = new Playlist { Id = 1, Name = "A", Type = PlaylistTypes.Static };
            var (vm, dispatcher, repo) = CreatePlaylistVm([playlist]);
            var onWindowThread = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
            T Read<T>(string what, T value)
            {
                onWindowThread[what] = Dispatcher.UIThread.CheckAccess();
                return value;
            }
            dispatcher.QueryAsync(Arg.Any<GetAllPlaylistsQuery>()).Returns(_ => Task.FromResult(Read("playlists", new List<Playlist> { playlist })));
            repo.GetItemCountsAsync().Returns(_ => Task.FromResult(Read("counts", new Dictionary<int, int>())));
            dispatcher.QueryAsync(Arg.Any<GetPlaylistItemsQuery>()).Returns(_ => Task.FromResult(Read("items",
                new List<MediaItem> { new() { Id = 10, Filename = "a" }, new() { Id = 11, Filename = "b" } })));
            repo.ReorderItemsAsync(1, Arg.Any<IReadOnlyList<int>>()).Returns(_ => Read("reorder", Task.CompletedTask));

            WaitFor(vm.ReloadAsync());
            vm.SelectedPlaylist = vm.Playlists[0];
            Settle(() => vm.SelectedPlaylistItems.Count == 2);
            WaitFor(vm.MoveItemDownCommand.ExecuteAsync(vm.SelectedPlaylistItems[0]));

            Assert.Equal(["counts", "items", "playlists", "reorder"], onWindowThread.Keys.Order());
            Assert.DoesNotContain(true, onWindowThread.Values);
        });
    }

    /// <summary>Each video was searched in the whole list.</summary>
    [Fact]
    public void MarkingVeryManyVideos_IsQuick()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, _, _) = CreateLibraryVm(Enumerable.Range(1, 60_000)
                .Select(i => new MediaItem { Id = i, FullPath = $"/v/{i}.mp4", Filename = $"{i}" }).ToList());
            vm.SelectAllChecked = true;
            var time = Stopwatch.StartNew();

            WaitFor(vm.MarkSelectedWatchedCommand.ExecuteAsync(null), 120_000);

            Assert.True(time.Elapsed < TimeSpan.FromSeconds(5), $"{time.Elapsed}");
            Assert.All(vm.Items, i => Assert.True(i.IsWatched));
        });
    }

    [Fact]
    public void ImportM3U_SaysHowManyWereFound()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.m3u");
        File.WriteAllLines(path, ["#EXTM3U", "clip.mp4", "gone.mp4", "also gone.mp4"]);
        try
        {
            _avalonia.RunOnUiThread(() =>
            {
                var (vm, dispatcher, _) = CreatePlaylistVm();
                vm.OpenFileAction = () => Task.FromResult<string?>(path);
                dispatcher.QueryAsync(Arg.Any<GetLibraryItemsQuery>())
                    .Returns([new MediaItem { Id = 1, FullPath = "/v/clip.mp4", Filename = "clip", Extension = ".mp4" }]);

                WaitFor(vm.ImportM3UCommand.ExecuteAsync(null));

                Assert.StartsWith("Imported 1 of 3 videos", vm.StatusText);
            });
        }
        finally { File.Delete(path); }
    }

    /// <summary>The queue was shuffled when the videos were added, and then again.</summary>
    [Fact]
    public void ShufflePlay_ShufflesOnce()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            var (vm, _, _) = CreatePlaylistVm(queue: queue);
            foreach (var i in Enumerable.Range(1, 5)) vm.SelectedPlaylistItems.Add(new MediaItem { Id = i, Filename = $"{i}" });
            var resets = 0;
            queue.Items.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };

            WaitFor(vm.ShufflePlayCommand.ExecuteAsync(null));

            Assert.Equal(2, resets); // emptied, and shuffled
            Assert.Equal(ShuffleMode.ShuffleOnce, queue.ShuffleMode);
        });
    }

    /// <summary>A shuffled add could put videos in front of the one chosen with "Play Next" in the queue panel.</summary>
    [Fact]
    public void QueuePanel_PlayNext_StaysInFront_WhenVideosAreAddedWithShuffle()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var queue = new QueueService();
            queue.Enqueue([Queued(1), Queued(2), Queued(3)]);
            var panel = new QueuePanelViewModel(queue, Substitute.For<IDispatcher>());
            queue.JumpTo(0);
            panel.PlayNextCommand.Execute(panel.Items[2]);
            queue.ShuffleMode = ShuffleMode.ContinuousShuffle;

            queue.Enqueue(Enumerable.Range(10, 100).Select(Queued).ToList());

            Assert.Equal(3, queue.Items[1].Video.Id);
        });
    }
}
