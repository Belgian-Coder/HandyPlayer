using System.Collections.ObjectModel;
using System.Net;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Features.Playlists.GetAllPlaylists;
using HandyPlaylistPlayer.Core.Features.Presets.GetAllPresets;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Devices.HandyApi;
using HandyPlaylistPlayer.Media.Mpv;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// Construction helpers for view-model regression tests: real view models over substituted edges
/// (dispatcher, coordinator, queue, mpv) and a real <see cref="HandyApiClient"/> wired to an offline
/// HTTP handler. Run construction and assertions on the headless Avalonia UI thread.
/// </summary>
internal static class ViewModelTestHelpers
{
    private sealed class DelayHandler(int delayMs) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (delayMs > 0) await Task.Delay(delayMs, ct); // a slow connection, on purpose
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") };
        }
    }

    internal static HandyApiClient CreateHandy(int httpDelayMs = 0)
    {
        var client = new HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance,
            () => new DelayHandler(httpDelayMs));
        client.SetConnectionKey("test-key");
        return client;
    }

    internal static IDispatcher CreateDispatcher(IReadOnlyDictionary<string, string?> settings)
    {
        var dispatcher = Substitute.For<IDispatcher>();
        dispatcher.QueryAsync(Arg.Any<GetSettingQuery>()).Returns(ci =>
            settings.TryGetValue(((GetSettingQuery)ci[0]).Key, out var value) ? value : null);
        dispatcher.QueryAsync(Arg.Any<GetAllPresetsQuery>()).Returns(new List<Preset>());
        dispatcher.QueryAsync(Arg.Any<GetAllPlaylistsQuery>()).Returns(new List<Playlist>());
        return dispatcher;
    }

    internal static PlayerViewModel CreatePlayer(
        IDispatcher dispatcher, HandyApiClient handy, IPairingRepository? pairingRepo = null,
        IPlaybackCoordinator? coordinator = null)
    {
        coordinator ??= Substitute.For<IPlaybackCoordinator>();
        var queue = Substitute.For<IQueueService>();
        queue.Items.Returns(new ObservableCollection<QueueItem>());
        var mpv = Substitute.For<IVideoPlayer>();
        mpv.GetTracks().Returns(new List<MpvTrack>());
        var overrides = new OverrideControlsViewModel(coordinator, dispatcher, NullLogger<OverrideControlsViewModel>.Instance);
        var queuePanel = new QueuePanelViewModel(queue, dispatcher);
        return new PlayerViewModel(dispatcher, coordinator, queue, handy, mpv, overrides, queuePanel,
            Substitute.For<IMediaFileRepository>(), Substitute.For<IPlaybackHistoryRepository>(),
            NullLogger<PlayerViewModel>.Instance, pairingRepo);
    }

    internal static QueueItem MakeQueueItem(int videoId = 1, int scriptId = 2) => new()
    {
        Video = new MediaItem { Id = videoId, FullPath = "/v/a.mp4", Filename = "a.mp4", Extension = ".mp4" },
        Script = new MediaItem
        {
            Id = scriptId, FullPath = "/v/a.funscript", Filename = "a.funscript",
            Extension = ".funscript", IsScript = true
        },
    };
}
