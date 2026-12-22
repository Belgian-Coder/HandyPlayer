using System.Diagnostics;
using Avalonia.Threading;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryItems;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryRoots;
using HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;
using HandyPlaylistPlayer.Core.Features.Library.RelocateMediaFile;
using HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;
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

    private static void WaitFor(Task task, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("Timed out waiting for async ViewModel operation.");
            if (!task.IsCompleted) Thread.Sleep(1);
        }
        task.GetAwaiter().GetResult();
    }

    private static (LibraryViewModel Vm, IDispatcher Dispatcher, IPairingRepository PairingRepo, IQueueService Queue)
        CreateLibraryVm(List<MediaItem>? videos = null)
    {
        var dispatcher = Substitute.For<IDispatcher>();
        dispatcher.QueryAsync(Arg.Any<GetLibraryItemsQuery>()).Returns(videos ?? []);
        dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        var pairingRepo = Substitute.For<IPairingRepository>();
        pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>());
        var playlistRepo = Substitute.For<IPlaylistRepository>();
        playlistRepo.GetAllAsync().Returns(new List<Playlist>());
        var mediaRepo = Substitute.For<IMediaFileRepository>();
        var parser = Substitute.For<IFunscriptParser>();
        var thumbs = Substitute.For<IThumbnailService>();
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
        Dispatcher.UIThread.RunJobs();
        return (vm, dispatcher, playlistRepo);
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

            WaitFor(missing.RemoveCommand.ExecuteAsync(null));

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
    public void DeleteSelected_ConfirmsPairedScriptCount_AndReportsFailedCount()
    {
        var dir = Directory.CreateTempSubdirectory("hp-vm-del-").FullName;
        var lockedPath = Path.Combine(dir, "locked.mp4");
        File.WriteAllText(lockedPath, "locked");
        try
        {
            _avalonia.RunOnUiThread(() =>
            {
                var v1 = new MediaItem { Id = 1, FullPath = Path.Combine(dir, "gone.mp4"), Filename = "gone" };
                var v2 = new MediaItem { Id = 2, FullPath = lockedPath, Filename = "locked" };
                var script = new MediaItem { Id = 3, FullPath = Path.Combine(dir, "s.funscript"), Filename = "s", IsScript = true };
                var (vm, dispatcher, _, _) = CreateLibraryVm([v1, v2]);
                vm.Items[0].IsSelected = true;
                vm.Items[0].IsPaired = true;
                vm.Items[1].IsSelected = true;
                dispatcher.QueryAsync(Arg.Is<FindScriptsForVideosQuery>(q => q.VideoFileIds.Single() == 1))
                    .Returns(new Dictionary<int, MediaItem> { [1] = script });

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
                Assert.Equal("Deleted 1 items, 1 could not be deleted (in use?)", vm.StatusText);
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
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
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["fromB"], vm.SelectedPlaylistItems.Select(i => i.Filename));

            loadA.SetResult([itemA]);
            Thread.Sleep(20);
            Dispatcher.UIThread.RunJobs();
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
    public void PlaylistList_CreateSmartPlaylist_PromptOrder_CancelStops_InvalidShowsError()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _, playlistRepo) = CreatePlaylistVm();
            var prompts = new List<(string Prompt, string Default)>();

            // Cancel on first dialog stops.
            vm.PromptAction = (prompt, def) =>
            {
                prompts.Add((prompt, def));
                return Task.FromResult<string?>(null);
            };
            WaitFor(vm.CreateSmartPlaylistCommand.ExecuteAsync(null));
            Assert.Single(prompts);
            Assert.Contains("0 = Unwatched", prompts[0].Prompt);
            Assert.Equal("0", prompts[0].Default);
            playlistRepo.DidNotReceive().CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());

            // Unknown number shows error and does not create.
            vm.PromptAction = (_, _) => Task.FromResult<string?>("9");
            WaitFor(vm.CreateSmartPlaylistCommand.ExecuteAsync(null));
            Assert.Contains("Invalid filter type", vm.StatusText);
            playlistRepo.DidNotReceive().CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());

            // Cancel on second dialog stops.
            int step = 0;
            vm.PromptAction = (_, _) => Task.FromResult<string?>(step++ == 0 ? "1" : null);
            WaitFor(vm.CreateSmartPlaylistCommand.ExecuteAsync(null));
            playlistRepo.DidNotReceive().CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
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
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([2, 3, 1, 4], panel.Items.Select(i => i.QueueItem.Video.Id));
            Assert.Equal(3, Assert.Single(panel.Items, i => i.IsCurrent).QueueItem.Video.Id);

            // Current is last (index 3 = d); moving index 0 (b) should land right after d -> [c, a, d, b] with current=2.
            queue.JumpTo(3);
            Dispatcher.UIThread.RunJobs();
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
            Dispatcher.UIThread.RunJobs();
            headers = 0;

            queue.Enqueue(Enumerable.Range(1, 2000).Select(i => new QueueItem { Video = new MediaItem { Id = i, DurationMs = 60_000 } }));
            Dispatcher.UIThread.RunJobs();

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
}
