using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Devices.HandyApi;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// Offline wire-protocol tests for <see cref="HandyApiClient"/>: requests go to a recording handler, never the network.
/// </summary>
public class HandyApiClientTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(HttpMethod Method, string Path, string Body, string? Key)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            request.Headers.TryGetValues("X-Connection-Key", out var keys);
            Requests.Enqueue((request.Method, request.RequestUri!.AbsolutePath, body, keys?.FirstOrDefault()));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") };
        }

        public IEnumerable<JsonElement> PlayBodies() => Requests
            .Where(r => r.Path.EndsWith("/hssp/play", StringComparison.Ordinal))
            .Select(r => JsonDocument.Parse(r.Body).RootElement);
    }

    private static (HandyApiClient Client, RecordingHandler Http) CreateHssp()
    {
        var http = new RecordingHandler();
        var client = new HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance,
            () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);
        return (client, http);
    }

    [Fact]
    public async Task StartPlayback_SendsHsspPlay_WithKeyHeaderAndStartTime()
    {
        var (client, http) = CreateHssp();

        await client.StartPlaybackAsync(1234, TestContext.Current.CancellationToken);

        var play = Assert.Single(http.Requests, r => r.Path.EndsWith("/hssp/play", StringComparison.Ordinal));
        Assert.Equal(HttpMethod.Put, play.Method);
        Assert.Equal("test-key", play.Key);
        var body = JsonDocument.Parse(play.Body).RootElement;
        Assert.InRange(body.GetProperty("startTime").GetInt64(), 1234, 1734); // it goes on while the play waits
        Assert.False(body.GetProperty("loop").GetBoolean());
    }

    [Fact]
    public async Task HardResync_KeepsTheSelectedPlaybackRate()
    {
        var (client, http) = CreateHssp();
        await client.SetPlaybackRateAsync(1.5);
        await client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);

        // Media is far from where the device should be: > 500 ms drift forces stop + play.
        await client.ResyncAsync(100_000, TestContext.Current.CancellationToken);

        Assert.Contains(http.Requests, r => r.Path.EndsWith("/hssp/stop", StringComparison.Ordinal));
        var plays = http.PlayBodies().ToList();
        Assert.Equal(2, plays.Count);
        Assert.InRange(plays[1].GetProperty("startTime").GetInt64(), 100_000, 100_500);
        Assert.Equal(1.5, plays[1].GetProperty("playbackRate").GetDouble());
    }

    [Fact]
    public async Task ANewOffset_ReachesTheDeviceSoon()
    {
        var (client, http) = CreateHssp();
        await client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
        client.ResyncSoon();
        await client.ResyncAsync(50, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(http.Requests, r => r.Path.EndsWith("/hssp/synctime", StringComparison.Ordinal)); // the slider can still move

        await Task.Delay(600, TestContext.Current.CancellationToken); // an elapsed time under test: the slider has stopped
        await client.ResyncAsync(700, TestContext.Current.CancellationToken);
        await client.ResyncAsync(710, TestContext.Current.CancellationToken);

        Assert.Single(http.Requests, r => r.Path.EndsWith("/hssp/synctime", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALargeNewOffset_WaitsForTheSlider_AndRestartsOnce()
    {
        var (client, http) = CreateHssp();
        await client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
        client.ResyncSoon();
        await client.ResyncAsync(1000, TestContext.Current.CancellationToken);
        Assert.Single(http.PlayBodies());

        await Task.Delay(600, TestContext.Current.CancellationToken); // an elapsed time under test: the slider has stopped
        await client.ResyncAsync(1600, TestContext.Current.CancellationToken);
        await client.ResyncAsync(1610, TestContext.Current.CancellationToken);

        Assert.InRange(http.PlayBodies().Last().GetProperty("startTime").GetInt64(), 1600, 2100);
        Assert.Equal(2, http.PlayBodies().Count());
    }

    /// <summary>A device restart or the mode button: nothing moved and no message showed.</summary>
    [Fact]
    public async Task ADeviceThatRefusesItsScript_IsReported_WithoutAReconnectOrANewPlay()
    {
        var (refuses, plays) = (true, 0);
        var http = new ScriptedHandler((request, _) =>
        {
            var sync = request.RequestUri!.AbsolutePath.EndsWith("/hssp/synctime", StringComparison.Ordinal);
            if (request.RequestUri.AbsolutePath.EndsWith("/hssp/play", StringComparison.Ordinal)) plays++;
            var body = sync && refuses ? """{"error":{"code":1003,"name":"MethodNotFound","connected":true}}""" : """{"result":0}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        });
        var client = new HandyApiClient(Substitute.For<IScriptHostingService>(), new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);
        var changes = 0;
        client.ScriptRefusedChanged += () => changes++;
        await client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
        var video = System.Diagnostics.Stopwatch.StartNew();

        async Task Resync()
        {
            client.ResyncSoon();
            await Task.Delay(2100, TestContext.Current.CancellationToken); // elapsed times under test: the slider and the retry
            await client.ResyncAsync(video.ElapsedMilliseconds, TestContext.Current.CancellationToken);
        }

        await Resync();
        Assert.False(client.IsScriptRefused); // one can be a glitch
        await Resync();
        Assert.True(client.IsScriptRefused);
        Assert.Equal(1, plays);

        refuses = false;
        await Resync();
        Assert.False(client.IsScriptRefused);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task AScriptTheDeviceTakesAfterRefusingIt_EndsTheWarning()
    {
        var refuses = true;
        var http = new ScriptedHandler((request, _) =>
        {
            var setup = request.RequestUri!.AbsolutePath.EndsWith("/hssp/setup", StringComparison.Ordinal);
            var body = setup && refuses ? """{"error":{"code":1003,"name":"MethodNotFound","connected":true}}""" : """{"result":0}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        });
        var hosting = Substitute.For<IScriptHostingService>();
        hosting.UploadScriptAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(("https://example.test/s.csv", "abc"));
        var client = new HandyApiClient(hosting, new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);
        var script = new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] };

        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => client.SetupScriptAsync(script, TestContext.Current.CancellationToken));
        Assert.True(client.IsScriptRefused);

        refuses = false;
        await client.SetupScriptAsync(script, TestContext.Current.CancellationToken);
        Assert.False(client.IsScriptRefused);
    }

    [Fact]
    public async Task ASpeedAndOffset_ChosenWhilePlayIsOnItsWay_ReachTheDevice()
    {
        var reply = new TaskCompletionSource();
        var plays = new List<string>();
        var sent = new TaskCompletionSource();
        var syncs = 0;
        var http = new ScriptedHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/hssp/play", StringComparison.Ordinal))
            {
                plays.Add(await request.Content!.ReadAsStringAsync(ct));
                sent.TrySetResult();
                await reply.Task;
            }
            if (path.EndsWith("/hssp/synctime", StringComparison.Ordinal)) syncs++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") };
        });
        var client = new HandyApiClient(Substitute.For<IScriptHostingService>(), new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);

        var start = client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        client.ResyncSoon();
        await client.SetPlaybackRateAsync(0.5);
        reply.SetResult();
        await start;
        await Task.Delay(600, TestContext.Current.CancellationToken); // an elapsed time under test: the slider has stopped
        await client.ResyncAsync(300, TestContext.Current.CancellationToken);

        Assert.Equal(2, plays.Count);
        Assert.Equal(0.5, JsonDocument.Parse(plays[1]).RootElement.GetProperty("playbackRate").GetDouble());

        client.ResyncSoon();
        await Task.Delay(600, TestContext.Current.CancellationToken); // an elapsed time under test: the slider has stopped
        await client.ResyncAsync(600, TestContext.Current.CancellationToken);
        Assert.Equal(1, syncs);
    }

    [Fact]
    public async Task AnOffset_ChosenWhilePlayIsOnItsWay_ReachesTheDeviceSoon()
    {
        var reply = new TaskCompletionSource();
        var syncs = 0;
        var http = new ScriptedHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/hssp/play", StringComparison.Ordinal)) await reply.Task;
            if (path.EndsWith("/hssp/synctime", StringComparison.Ordinal)) syncs++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") };
        });
        var client = new HandyApiClient(Substitute.For<IScriptHostingService>(), new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);

        var start = client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
        client.ResyncSoon();
        reply.SetResult();
        await start;
        await Task.Delay(600, TestContext.Current.CancellationToken); // an elapsed time under test: the slider has stopped
        await client.ResyncAsync(600, TestContext.Current.CancellationToken);

        Assert.Equal(1, syncs);
    }

    /// <summary>The second change counted the time before the first one at the new speed: the script jumped ahead.</summary>
    [Fact]
    public async Task TwoQuickSpeedChanges_DoNotMoveTheScriptAhead()
    {
        var reply = new TaskCompletionSource();
        var plays = new ConcurrentQueue<string>();
        var http = new ScriptedHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/hssp/play", StringComparison.Ordinal))
            {
                plays.Enqueue(await request.Content!.ReadAsStringAsync(ct));
                if (plays.Count > 1) await reply.Task;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") };
        });
        var client = new HandyApiClient(Substitute.For<IScriptHostingService>(), new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);
        await client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
        await Task.Delay(600, TestContext.Current.CancellationToken); // an elapsed time under test: played at the old speed

        var first = client.SetPlaybackRateAsync(4); // its play is not answered yet
        var second = client.SetPlaybackRateAsync(2);
        reply.SetResult();
        await first;
        await second;

        var last = JsonDocument.Parse(plays.Last()).RootElement;
        Assert.Equal(2, last.GetProperty("playbackRate").GetDouble());
        Assert.InRange(last.GetProperty("startTime").GetInt64(), 600, 1800); // at 4x from the start it were 2400 and more
    }

    [Fact]
    public async Task Resync_SmallDriftWithinInterval_SendsNothing()
    {
        var (client, http) = CreateHssp();
        await client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
        var before = http.Requests.Count;

        await client.ResyncAsync(50, TestContext.Current.CancellationToken);

        Assert.Equal(before, http.Requests.Count);
    }

    [Fact]
    public async Task Hdsp_StartPlayback_IsNoOp()
    {
        var (client, http) = CreateHssp();
        client.SetProtocol(HandyProtocol.HDSP);

        await client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);

        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData(10_000)]
    [InlineData(5_000)] // the device seemed to be there already, and stood still for the rest of the video
    public async Task HardResync_FailureRestoresPlayingAndRetriesOnNextTick(long to)
    {
        int playCount = 0;
        var failNextPlay = true;
        var http = new ScriptedHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/hssp/play", StringComparison.Ordinal))
            {
                playCount++;
                if (playCount == 2 && failNextPlay)
                {
                    failNextPlay = false;
                    throw new HttpRequestException("transient network error");
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") };
        });
        var client = new HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance,
            () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);

        await client.StartPlaybackAsync(0, TestContext.Current.CancellationToken);
        await client.ResyncAsync(to, TestContext.Current.CancellationToken); // fails on play #2
        await client.ResyncAsync(to + 100, TestContext.Current.CancellationToken); // must retry play #3

        Assert.Equal(3, playCount);
    }

    [Fact]
    public async Task ConnectAsync_Hssp_FailsWhenTimeSyncFails()
    {
        var http = new ScriptedHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/connected", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"connected":true}""") });
            if (path.EndsWith("/hstp/time", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") });
        });
        var client = new HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance,
            () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);

        var connected = await client.ConnectAsync(TestContext.Current.CancellationToken);

        Assert.False(connected);
        Assert.Equal(HandyPlaylistPlayer.Core.Models.DeviceConnectionState.Error, client.ConnectionState);
    }

    [Fact]
    public async Task Hssp_IsNotConnectedAgain_WithoutTheServerTime()
    {
        var isDown = false;
        var isTimeKnown = true;
        var timeAsked = 0;
        var http = new ScriptedHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/hstp/time", StringComparison.Ordinal)) Interlocked.Increment(ref timeAsked);
            if (isDown && path.EndsWith("/hssp/setup", StringComparison.Ordinal)) throw new HttpRequestException("drop");
            var reply = path.EndsWith("/connected", StringComparison.Ordinal) ? """{"connected":true}"""
                : path.EndsWith("/hstp/time", StringComparison.Ordinal) ? isTimeKnown ? """{"time":1700000000000}""" : "{}"
                : """{"result":0}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) });
        });
        var client = new HandyApiClient(Substitute.For<IScriptHostingService>(), new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(TestContext.Current.CancellationToken));

        isDown = true;
        isTimeKnown = false;
        var states = new ConcurrentQueue<DeviceConnectionState>();
        client.ConnectionStateChanged += (_, state) => states.Enqueue(state);
        for (var i = 0; i < 3 && states.IsEmpty; i++)
            await Record.ExceptionAsync(() => client.SetupScriptAsync(new FunscriptDocument { Actions = [new(0, 0)] }, TestContext.Current.CancellationToken));
        var asked = Volatile.Read(ref timeAsked);
        await Waits.Until(() => Volatile.Read(ref timeAsked) > asked, "the first attempt"); // it comes after 1 s
        await Task.Delay(600, TestContext.Current.CancellationToken); // and it must not report "Connected"

        Assert.Contains(DeviceConnectionState.Connecting, states);
        Assert.DoesNotContain(DeviceConnectionState.Connected, states);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task DisconnectAsync_CancelsAutoReconnect()
    {
        var http = new ScriptedHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/connected", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"connected":true}""") });
            if (path.EndsWith("/hstp/time", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"time":1700000000000}""") });
            if (path.EndsWith("/hdsp/xpt", StringComparison.Ordinal))
                throw new HttpRequestException("drop");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") });
        });
        var client = new HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance,
            () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HDSP);

        Assert.True(await client.ConnectAsync(TestContext.Current.CancellationToken));

        // 3 consecutive failures trigger auto-reconnect (1s initial backoff)
        for (int i = 0; i < 3; i++)
            await client.SendPositionAsync(50, 100, TestContext.Current.CancellationToken);
        await Waits.Until(() => client.ConnectionState == HandyPlaylistPlayer.Core.Models.DeviceConnectionState.Connecting, "the reconnect");

        await client.DisconnectAsync();
        Assert.Equal(HandyPlaylistPlayer.Core.Models.DeviceConnectionState.Disconnected, client.ConnectionState);

        await Task.Delay(1400, TestContext.Current.CancellationToken); // past the first attempt: none may come
        Assert.Equal(HandyPlaylistPlayer.Core.Models.DeviceConnectionState.Disconnected, client.ConnectionState);
    }

    [Fact]
    public async Task Hssp_StartPlayback_WaitsForSendPositionModeRestore()
    {
        var events = new ConcurrentQueue<string>();
        var http = new ScriptedHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            events.Enqueue(path.EndsWith("/mode", StringComparison.Ordinal)
                ? $"mode:{JsonDocument.Parse(body).RootElement.GetProperty("mode").GetInt32()}"
                : path[(path.LastIndexOf('/') + 1)..]);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"result":0}""") };
        });
        var client = new HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance,
            () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);

        var sendTask = client.SendPositionAsync(0, 50, TestContext.Current.CancellationToken);
        await Waits.Until(() => events.Contains("xpt"), "the move"); // the play comes before the mode is restored
        var playTask = client.StartPlaybackAsync(1000, TestContext.Current.CancellationToken);
        await Task.WhenAll(sendTask, playTask);

        var order = events.ToList();
        var restoreIdx = order.LastIndexOf("mode:1"); // HSSP mode = 1
        var playIdx = order.LastIndexOf("play");
        Assert.True(restoreIdx >= 0 && playIdx > restoreIdx,
            $"Expected hssp/play after HSSP mode restore, got: {string.Join(" -> ", order)}");
    }

    /// <summary>
    /// After a new connection the address of the script before was set up again beside a move or an emergency stop,
    /// also that of a video that was removed meanwhile.
    /// </summary>
    [Fact]
    public async Task AfterANewConnect_TheScriptBefore_IsNotSetUpAgain()
    {
        var hosting = Substitute.For<IScriptHostingService>();
        hosting.UploadScriptAsync(default!, default, default).ReturnsForAnyArgs(("url", "sha"));
        var setups = 0;
        var http = new ScriptedHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/hssp/setup", StringComparison.Ordinal)) Interlocked.Increment(ref setups);
            var reply = path.EndsWith("/connected", StringComparison.Ordinal) ? """{"connected":true}"""
                : path.EndsWith("/time", StringComparison.Ordinal) ? """{"time":1700000000000}""" : """{"result":0}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) });
        });
        var client = new HandyApiClient(hosting, new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(TestContext.Current.CancellationToken));
        await client.SetupScriptAsync(new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] }, TestContext.Current.CancellationToken);
        await client.DisconnectAsync();
        client.SetConnectionKey("test-key");
        Assert.True(await client.ConnectAsync(TestContext.Current.CancellationToken));

        await client.SendPositionAsync(0, 50, TestContext.Current.CancellationToken);
        await client.EmergencyStopAsync();

        Assert.Equal(1, setups);
        await client.DisconnectAsync();
    }

    /// <summary>A saved address that the server has dropped must not keep the script off the device forever.</summary>
    [Fact]
    public async Task RefusedScript_IsUploadedAgain_Once()
    {
        var hosting = Substitute.For<IScriptHostingService>();
        hosting.UploadScriptAsync(default!, default, default).ReturnsForAnyArgs(call => (call.ArgAt<bool>(1) ? "new" : "saved", "sha"));
        var setups = new List<string>();
        var refuseAll = false;
        var http = new ScriptedHandler(async (request, ct) =>
        {
            var reply = """{"result":0}""";
            if (request.RequestUri!.AbsolutePath.EndsWith("/hssp/setup", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                setups.Add(body);
                if (refuseAll || body.Contains("saved", StringComparison.Ordinal)) reply = """{"error":{"code":2000,"message":"download failed","connected":true}}""";
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) };
        });
        var client = new HandyApiClient(hosting, new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(HandyProtocol.HSSP);

        await client.SetupScriptAsync(new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] }, TestContext.Current.CancellationToken);

        Assert.Contains("new", setups[^1]);
        await hosting.Received(1).UploadScriptAsync(Arg.Any<string>(), true, Arg.Any<CancellationToken>());

        // The new address is refused as well: one more upload, not one for every attempt
        refuseAll = true;
        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => client.SetupScriptAsync(
                new FunscriptDocument { Actions = [new(0, 0), new(1000, 100)] }, TestContext.Current.CancellationToken));
        await hosting.Received(2).UploadScriptAsync(Arg.Any<string>(), true, Arg.Any<CancellationToken>());
    }

    /// <summary>With a reason in the answer, a busy server looked like a device that does not take the script.</summary>
    [Theory]
    [InlineData(429, false)]
    [InlineData(503, true)]
    public void ABusyServerWithAReason_IsNotARefusal(int status, bool unreachable)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status);
        var error = HandyApiException.FromResponse(response, """{"error":{"code":1000,"message":"busy"}}""")!;

        Assert.Equal(((HttpStatusCode?)(HttpStatusCode)status, unreachable, false), (error.Status, error.IsDeviceUnreachable, error.IsRefused));
        Assert.Contains("busy", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Every failure said "Check the key", also when the key was right.</summary>
    [Theory]
    [InlineData(200, """{"connected":false}""", HandyConnectProblem.DeviceOffline, "Check the key")]
    [InlineData(400, "", HandyConnectProblem.DeviceOffline, "Check the key")]
    [InlineData(429, "", HandyConnectProblem.TooManyRequests, "Wait a minute")]
    [InlineData(503, "", HandyConnectProblem.ServerProblem, "server has a problem")]
    [InlineData(0, "", HandyConnectProblem.NoInternet, "internet connection")]
    public async Task AFailedConnect_SaysWhatToCheck(int status, string body, HandyConnectProblem problem, string text)
    {
        var http = new ScriptedHandler((_, _) => status == 0
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("no such host"))
            : Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }));
        var client = new HandyApiClient(Substitute.For<IScriptHostingService>(), new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");

        Assert.False(await client.ConnectAsync(TestContext.Current.CancellationToken));

        Assert.Equal(problem, client.ConnectProblem);
        Assert.Contains(text, HandyPlaylistPlayer.App.ViewModels.PlayerViewModel.CouldNotConnectText(problem), StringComparison.Ordinal);
    }

    /// <summary>A range that the user narrowed on the Handy was opened to full strokes by every HSSP connect.</summary>
    [Theory]
    [InlineData(HandyProtocol.HSSP, 0)]
    [InlineData(HandyProtocol.HDSP, 2)] // the app sends positions itself: they need the full range
    public async Task OnlyStreaming_ResetsTheStrokeRange_AtAConnectAndAReconnect(HandyProtocol protocol, int resets)
    {
        var isDown = false;
        var ranges = 0;
        var http = new ScriptedHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && path.EndsWith("/slide", StringComparison.Ordinal)) Interlocked.Increment(ref ranges);
            if (isDown && (path.EndsWith("/hssp/setup", StringComparison.Ordinal) || path.EndsWith("/hdsp/xpt", StringComparison.Ordinal)))
                throw new HttpRequestException("drop");
            var reply = path.EndsWith("/connected", StringComparison.Ordinal) ? """{"connected":true}"""
                : path.EndsWith("/hstp/time", StringComparison.Ordinal) ? """{"time":1700000000000}""" : """{"result":0}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) });
        });
        var client = new HandyApiClient(Substitute.For<IScriptHostingService>(), new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance),
            NullLogger<HandyApiClient>.Instance, () => http);
        client.SetConnectionKey("test-key");
        client.SetProtocol(protocol);
        Assert.True(await client.ConnectAsync(TestContext.Current.CancellationToken));

        isDown = true;
        var states = new ConcurrentQueue<DeviceConnectionState>();
        client.ConnectionStateChanged += (_, state) => states.Enqueue(state);
        for (var i = 0; i < 3 && states.IsEmpty; i++)
        {
            if (protocol == HandyProtocol.HDSP) await client.SendPositionAsync(50, 100, TestContext.Current.CancellationToken);
            else await Record.ExceptionAsync(() => client.SetupScriptAsync(new FunscriptDocument { Actions = [new(0, 0)] }, TestContext.Current.CancellationToken));
        }
        await Waits.Until(() => states.Contains(DeviceConnectionState.Connected), "the reconnect");

        Assert.Equal(resets, Volatile.Read(ref ranges));
        await client.DisconnectAsync();
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => handler(request, ct);
    }
}
