using Avalonia.Threading;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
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

            // Drift 200ms > 20ms threshold: an unpinned offset would be replaced by -100.
            player.HandleRttProbe(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(-120, player.OverrideControls.OffsetMs);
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
            Assert.Equal(-100, player.OverrideControls.OffsetMs);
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
            Assert.Equal(-100, player.OverrideControls.OffsetMs);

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
            Assert.Equal(-(int)(rtt / 2), player.OverrideControls.OffsetMs);

            var newRtt = rtt + 100;
            player.HandleRttProbe(newRtt);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(-(int)(newRtt / 2), player.OverrideControls.OffsetMs);
        });
    }
}
