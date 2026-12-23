using Avalonia.Threading;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Features.Library.UpdatePairingOffset;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Devices.HandyApi;
using HandyPlaylistPlayer.Media.Mpv;
using HandyPlaylistPlayer.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static HandyPlaylistPlayer.Tests.ViewModelTestHelpers;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// Regression tests for the adaptive-offset pin: RTT probes must never overwrite a manual,
/// saved-pairing or non-zero default offset; only the auto/0 fallback leaves it adjustable.
/// </summary>
[Collection("Avalonia")]
public sealed class PlayerViewModelOffsetTests : IClassFixture<AvaloniaTestFixture>
{
    private readonly AvaloniaTestFixture _avalonia;
    public PlayerViewModelOffsetTests(AvaloniaTestFixture avalonia) => _avalonia = avalonia;

    private static Dictionary<string, string?> Settings(string? defaultOffset = null) =>
        new() { [SettingKeys.DefaultOffsetMs] = defaultOffset };

    [Fact]
    public void SavedPairingOffset_BlocksAdaptiveRttProbe()
    {
        var pairingRepo = Substitute.For<IPairingRepository>();
        pairingRepo.GetForVideoAsync(1).Returns(new Pairing
        {
            VideoFileId = 1, ScriptFileId = 2, IsManual = false, OffsetMs = -120
        });

        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings()), CreateHandy(), pairingRepo);
            player.ApplyPairingOffsetAsync(MakeQueueItem()).GetAwaiter().GetResult();
            Assert.Equal(-120, player.OverrideControls.OffsetMs);

            // Drift 200ms > 20ms threshold: an unpinned offset would be replaced by 100.
            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(-120, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void APresetWithoutOffset_AndAReset_KeepTheAutomaticOffset()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings()), CreateHandy());
            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(100, player.OverrideControls.OffsetMs);

            player.OverrideControls.SelectedPreset = new Preset { Name = "Late", OffsetMs = -80 };
            Assert.Equal(-80, player.OverrideControls.OffsetMs);

            foreach (var choose in new Action[]
                     {
                         () => player.OverrideControls.SelectedPreset = new Preset { Name = "Soft", RangeMax = 60 },
                         () => player.OverrideControls.ResetToDefaultsCommand.Execute(null)
                     })
            {
                choose();
                Dispatcher.UIThread.RunJobs();
                Assert.True(player.OverrideControls.IsOffsetAutomatic);
                player.HandleRttProbe(300);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(150, player.OverrideControls.OffsetMs);
                player.HandleRttProbe(200);
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    /// <summary>With HSSP every change moves the device, so 0 in between was felt.</summary>
    [Fact]
    public void Reset_GoesToTheUsualOffset_WithoutAMomentOfZero()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings("-75")), CreateHandy());
            player.OverrideControls.OffsetMs = 42;
            var seen = new List<int>();
            player.OverrideControls.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OverrideControlsViewModel.OffsetMs)) seen.Add(player.OverrideControls.OffsetMs);
            };

            player.OverrideControls.ResetToDefaultsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([-75], seen);
        });
    }

    [Fact]
    public void ChoosingDefaultOffsetZero_ReturnsToTheAutomaticOffset()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings()), CreateHandy());
            player.ApplyDefaultOffset(-75);
            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(-75, player.OverrideControls.OffsetMs);

            player.ApplyDefaultOffset(0);
            player.HandleRttProbe(300);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(150, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void NonZeroDefaultOffset_BlocksAdaptiveRttProbe()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings("-75")), CreateHandy());
            player.ApplyDefaultSettingsOnConnect().GetAwaiter().GetResult();
            Assert.Equal(-75, player.OverrideControls.OffsetMs);

            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(-75, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void ManualOffsetChange_BlocksAdaptiveRttProbe()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings()), CreateHandy());
            // Simulates the user moving the offset slider / nudge buttons.
            player.OverrideControls.OffsetMs = 42;

            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(42, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void AutoZeroFallback_LeavesOffsetAdjustableByRtt()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings("0")), CreateHandy());
            player.ApplyPairingOffsetAsync(MakeQueueItem()).GetAwaiter().GetResult();
            Assert.Equal(0, player.OverrideControls.OffsetMs);

            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(100, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void InHsspMode_TheClockAlreadyContainsTheDelay()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var handy = CreateHandy();
            handy.SetProtocol(HandyProtocol.HSSP);
            var player = CreatePlayer(CreateDispatcher(Settings("0")), handy);
            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, player.OverrideControls.OffsetMs);
        });
    }

    /// <summary>With no round trip time yet, an old default offset stayed, pinned: later probes never took over.</summary>
    [Fact]
    public void ConnectWithoutARoundTripTime_DropsTheOldDefaultOffset()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings("0")), CreateHandy());
            player.ApplyDefaultOffset(150);

            player.ApplyDefaultSettingsOnConnect().GetAwaiter().GetResult();

            Assert.Equal(0, player.OverrideControls.OffsetMs);
            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(100, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void ManualChangeAfterAutoFallback_PinsAgain()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings("0")), CreateHandy());
            player.ApplyPairingOffsetAsync(MakeQueueItem()).GetAwaiter().GetResult();
            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(100, player.OverrideControls.OffsetMs);

            player.OverrideControls.OffsetMs = 33; // user takes over
            player.HandleRttProbe(400);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(33, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void ZeroPairingOffset_FallsBackToNonZeroDefault_AndPins()
    {
        var pairingRepo = Substitute.For<IPairingRepository>();
        pairingRepo.GetForVideoAsync(1).Returns(new Pairing
        {
            VideoFileId = 1, ScriptFileId = 2, IsManual = false, OffsetMs = 0
        });

        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings("-75")), CreateHandy(), pairingRepo);
            player.ApplyPairingOffsetAsync(MakeQueueItem()).GetAwaiter().GetResult();
            Assert.Equal(-75, player.OverrideControls.OffsetMs);

            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(-75, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public async Task AutoOffsetFromMeasuredRtt_StaysAdjustableByLaterProbes()
    {
        // Real probe against an offline handler with a known delay seeds AvgRoundTripMs.
        var handy = CreateHandy(httpDelayMs: 40);
        var rtt = await handy.ProbeRttAsync(TestContext.Current.CancellationToken);
        Assert.True(rtt > 20, $"expected a measurable RTT, got {rtt}ms");

        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings()), handy);
            player.ApplyDefaultSettingsOnConnect().GetAwaiter().GetResult();
            Assert.Equal((int)(rtt / 2), player.OverrideControls.OffsetMs);

            var newRtt = rtt + 100;
            player.HandleRttProbe(newRtt);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((int)(newRtt / 2), player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void AutoHideSeconds_RaisesPropertyChanged()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings()), CreateHandy());
            var changed = new List<string?>();
            player.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            player.AutoHideSeconds = 7;

            Assert.Contains(nameof(PlayerViewModel.AutoHideSeconds), changed);
            Assert.Equal(7, player.AutoHideSeconds);
        });
    }

    [Fact]
    public void Reconnect_ReappliesActivePairingOffset_OverDefault()
    {
        var pairingRepo = Substitute.For<IPairingRepository>();
        pairingRepo.GetForVideoAsync(1).Returns(new Pairing
        {
            VideoFileId = 1, ScriptFileId = 2, IsManual = true, OffsetMs = -150
        });

        _avalonia.RunOnUiThread(() =>
        {
            var coordinator = Substitute.For<IPlaybackCoordinator>();
            var queue = Substitute.For<IQueueService>();
            queue.Items.Returns(new System.Collections.ObjectModel.ObservableCollection<QueueItem>());
            queue.CurrentItem.Returns(MakeQueueItem());
            var mpv = Substitute.For<IVideoPlayer>();
            mpv.GetTracks().Returns(new List<HandyPlaylistPlayer.Media.Mpv.MpvTrack>());
            var dispatcher = CreateDispatcher(Settings("-25"));
            var overrides = new OverrideControlsViewModel(coordinator, dispatcher, Microsoft.Extensions.Logging.Abstractions.NullLogger<OverrideControlsViewModel>.Instance);
            var queuePanel = new QueuePanelViewModel(queue, dispatcher);
            var player = new PlayerViewModel(dispatcher, coordinator, queue, CreateHandy(), mpv, overrides, queuePanel,
                Substitute.For<IMediaFileRepository>(), Substitute.For<IPlaybackHistoryRepository>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlayerViewModel>.Instance, pairingRepo);

            // C09: initial volume pushed to adapter
            mpv.Received(1).Volume = player.Volume;

            player.ApplyDefaultSettingsOnConnect().GetAwaiter().GetResult();
            Assert.Equal(-150, player.OverrideControls.OffsetMs);

            // The Wi-Fi was away for a moment: what the user has just corrected stays
            player.OverrideControls.OffsetMs = -90;
            coordinator.DeviceState.Returns(DeviceConnectionState.Connected);
            coordinator.DeviceStateChanged += Raise.Event<EventHandler<DeviceConnectionState>>(coordinator, DeviceConnectionState.Connected);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(-90, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public void ANewDefaultOffset_LeavesTheOwnOffsetOfTheOpenVideo()
    {
        var pairingRepo = Substitute.For<IPairingRepository>();
        pairingRepo.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 2, OffsetMs = -150 });

        _avalonia.RunOnUiThread(() =>
        {
            var coordinator = Substitute.For<IPlaybackCoordinator>();
            var queue = Substitute.For<IQueueService>();
            queue.Items.Returns(new System.Collections.ObjectModel.ObservableCollection<QueueItem>());
            queue.CurrentItem.Returns(MakeQueueItem());
            var mpv = Substitute.For<IVideoPlayer>();
            mpv.GetTracks().Returns(new List<MpvTrack>());
            var dispatcher = CreateDispatcher(Settings());
            var handy = CreateHandy();
            var player = new PlayerViewModel(dispatcher, coordinator, queue, handy, mpv,
                new OverrideControlsViewModel(coordinator, dispatcher, NullLogger<OverrideControlsViewModel>.Instance),
                new QueuePanelViewModel(queue, dispatcher), Substitute.For<IMediaFileRepository>(),
                Substitute.For<IPlaybackHistoryRepository>(), NullLogger<PlayerViewModel>.Instance, pairingRepo);
            var settings = new SettingsViewModel(dispatcher, handy, player, mpv, new DatabaseConfig(":memory:"),
                Substitute.For<IPlaylistRepository>(), Substitute.For<IPresetRepository>(), coordinator,
                NullLogger<SettingsViewModel>.Instance);
            player.ApplyPairingOffsetAsync(MakeQueueItem()).GetAwaiter().GetResult();

            settings.DefaultOffsetMs = -30;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(-150, player.OverrideControls.OffsetMs);
        });
    }

    /// <summary>The automatic offset follows the network; saved as a number it stayed for ever.</summary>
    [Fact]
    public void SaveToVideo_WithTheAutomaticOffset_SavesNoOwnOffset()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var dispatcher = CreateDispatcher(Settings());
            var player = CreatePlayer(dispatcher, CreateHandy());
            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            (player.OverrideControls.CurrentVideoId, player.OverrideControls.CurrentScriptId) = (1, 2);

            player.OverrideControls.SaveOffsetToVideoCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            dispatcher.Received(1).SendAsync(Arg.Is<UpdatePairingOffsetCommand>(c => c.OffsetMs == 0), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public void SavingZeroToTheVideo_BringsTheUsualOffsetBack()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(Settings("-75")), CreateHandy());
            player.OverrideControls.OffsetMs = 0;
            (player.OverrideControls.CurrentVideoId, player.OverrideControls.CurrentScriptId) = (1, 2);

            player.OverrideControls.SaveOffsetToVideoCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(-75, player.OverrideControls.OffsetMs);
        });
    }

    [Fact]
    public async Task StoppedState_DoesNotSendDevicePositionCommand()
    {
        var requests = new List<string>();
        var handy = new HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new HandyPlaylistPlayer.Devices.HandyApi.ServerTimeSyncService(Microsoft.Extensions.Logging.Abstractions.NullLogger<HandyPlaylistPlayer.Devices.HandyApi.ServerTimeSyncService>.Instance),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HandyPlaylistPlayer.Devices.HandyApi.HandyApiClient>.Instance,
            () => new RecordingHandler(requests));
        handy.SetConnectionKey("test-key");
        Assert.True(await handy.ConnectAsync(TestContext.Current.CancellationToken));
        requests.Clear();

        var coordinator = Substitute.For<IPlaybackCoordinator>();
        _avalonia.RunOnUiThread(() =>
        {
            var queue = Substitute.For<IQueueService>();
            queue.Items.Returns(new System.Collections.ObjectModel.ObservableCollection<QueueItem>());
            var mpv = Substitute.For<IVideoPlayer>();
            mpv.GetTracks().Returns(new List<HandyPlaylistPlayer.Media.Mpv.MpvTrack>());
            var dispatcher = CreateDispatcher(Settings());
            var overrides = new OverrideControlsViewModel(coordinator, dispatcher, Microsoft.Extensions.Logging.Abstractions.NullLogger<OverrideControlsViewModel>.Instance);
            var queuePanel = new QueuePanelViewModel(queue, dispatcher);
            _ = new PlayerViewModel(dispatcher, coordinator, queue, handy, mpv, overrides, queuePanel,
                Substitute.For<IMediaFileRepository>(), Substitute.For<IPlaybackHistoryRepository>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlayerViewModel>.Instance);

            coordinator.PlaybackStateChanged += Raise.Event<EventHandler<PlaybackState>>(coordinator, PlaybackState.Stopped);
            Dispatcher.UIThread.RunJobs();
        });

        await Task.Delay(150, TestContext.Current.CancellationToken); // no move may be sent
        Assert.DoesNotContain(requests, r => r.EndsWith("/hdsp/xpt", StringComparison.Ordinal));
    }

    private sealed class RecordingHandler(List<string> paths) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (paths) paths.Add(path);
            var body = path.EndsWith("/connected", StringComparison.Ordinal) ? """{"connected":true}"""
                : path.EndsWith("/hstp/time", StringComparison.Ordinal) ? """{"time":1700000000000}"""
                : """{"result":0}""";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
