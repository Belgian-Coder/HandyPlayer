using System.Reflection;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Devices.HandyApi;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// The device must be at rest after pause, stop and emergency stop, whatever was still on its way to it,
/// and an error the API reports with HTTP 200 must count as an error. Offline: no request leaves the process.
/// </summary>
public class DeviceSafetyTests
{
    private const string Ok = """{"result":0}""";
    private const string NotConnected = """{"error":{"code":1002,"name":"DeviceNotConnected","message":"Device not connected","connected":false}}""";
    private const string PlayFailed = """{"error":{"code":4004,"name":"PlayFailed","message":"Play failed","connected":true}}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records "play", "stop", "xpt", "setup", "mode:1" (HSSP) or "mode:2" (HDSP) when a request arrives.</summary>
    private sealed class FakeApi(Func<string, Task<string>>? respond = null) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Commands { get; } = new();
        public volatile bool TimeFails;
        public Func<string, bool>? Unreachable { get; set; } // by connection key
        public Func<Task>? OnTime { get; set; }
        public string LastPlay { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var command = path.EndsWith("/mode", StringComparison.Ordinal)
                ? $"mode:{JsonDocument.Parse(body).RootElement.GetProperty("mode").GetInt32()}"
                : path[(path.LastIndexOf('/') + 1)..];
            Commands.Enqueue(command);
            if (Unreachable?.Invoke(request.Headers.GetValues("X-Connection-Key").First()) == true)
                throw new HttpRequestException("no network");
            if (command == "play") LastPlay = body;
            if (command == "time" && OnTime is { } onTime) await onTime();
            var reply = command switch
            {
                "connected" => """{"connected":true}""",
                "time" => TimeFails ? NotConnected : """{"time":1700000000000}""",
                _ => respond is null ? Ok : await respond(command).WaitAsync(ct),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) };
        }

        public int Count(string command) => Commands.Count(c => c == command);
        public string Order => string.Join(" ", Commands);
    }

    private static HandyApiClient Create(FakeApi api, HandyProtocol protocol, Func<DateTimeOffset>? utcNow = null)
    {
        var client = new HandyApiClient(
            Substitute.For<IScriptHostingService>(),
            new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance) { UtcNow = utcNow ?? (() => DateTimeOffset.UtcNow) },
            NullLogger<HandyApiClient>.Instance,
            () => api);
        client.SetConnectionKey("test-key");
        client.SetProtocol(protocol);
        return client;
    }

    private static Task WaitFor(Func<bool> condition, string what) => Waits.Until(condition, what);

    [Theory]
    [InlineData("start")]
    [InlineData("resync")]
    public async Task Stop_WhilePlayIsOnItsWay_LeavesTheDeviceStopped(string source)
    {
        var hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockPlay = source == "start";
        var api = new FakeApi(command => command == "play" && Volatile.Read(ref blockPlay) ? hold.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        if (source != "start")
        {
            await client.StartPlaybackAsync(0, Ct);
            Volatile.Write(ref blockPlay, true);
        }
        var plays = api.Count("play");

        var play = source switch
        {
            "start" => client.StartPlaybackAsync(0, Ct),
            _ => client.ResyncAsync(60_000, Ct),
        };
        await WaitFor(() => api.Count("play") > plays, "the play command");
        var stops = api.Count("stop");
        await client.StopPlaybackAsync(Ct);
        hold.SetResult(Ok); // the device handles the late play only now
        await play;

        Assert.Equal("stop", api.Commands.Last());
        Assert.Equal(stops + 2, api.Count("stop")); // the user's stop, and one more after the late play
        // Nothing may start it again on the next position update.
        var before = api.Commands.Count;
        await client.ResyncAsync(90_000, Ct);
        Assert.Equal(before, api.Commands.Count);
    }

    [Fact]
    public async Task Stop_WhenTheNetworkDropsIt_IsSentAgain()
    {
        var stops = 0;
        var api = new FakeApi(command => command == "stop" && Interlocked.Increment(ref stops) == 1
            ? throw new HttpRequestException("network drop")
            : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        await client.StartPlaybackAsync(0, Ct);

        await client.StopPlaybackAsync(Ct);

        Assert.Equal(2, api.Count("stop"));
    }

    [Fact]
    public async Task Stop_WhilePlayFails_StopsAgain()
    {
        var hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeApi(command => command == "play" ? hold.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);

        var play = client.StartPlaybackAsync(0, Ct);
        await WaitFor(() => api.Count("play") == 1, "the play command");
        await client.StopPlaybackAsync(Ct);
        hold.SetException(new TaskCanceledException("HTTP timeout")); // the device may still have received it
        await play;

        Assert.Equal("stop", api.Commands.Last());
        Assert.Equal(2, api.Count("stop"));
    }

    [Fact]
    public async Task ResyncPlayThatTimesOut_AfterAStop_StopsAgain()
    {
        var hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plays = 0;
        var api = new FakeApi(command => command == "play" && Interlocked.Increment(ref plays) == 2 ? hold.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        await client.StartPlaybackAsync(0, Ct);

        var resync = client.ResyncAsync(60_000, Ct); // one attempt only, so nothing else notices the stop
        await WaitFor(() => api.Count("play") == 2, "the second play command");
        await client.StopPlaybackAsync(Ct);
        hold.SetException(new TaskCanceledException("HTTP timeout"));
        await resync;

        Assert.Equal("stop", api.Commands.Last());
        Assert.Equal(3, api.Count("stop")); // resync, the user's stop, and the extra one
    }

    [Fact]
    public async Task EmergencyStop_ModeSwitchThatTimesOut_IsSentAgain()
    {
        var modes = 0;
        var api = new FakeApi(command => command == "mode:1" && Interlocked.Increment(ref modes) == 1
            ? throw new TaskCanceledException("HTTP timeout")
            : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));

        await client.EmergencyStopAsync();

        Assert.Equal(2, api.Count("mode:1"));
    }

    [Fact]
    public async Task Stop_RefusedWithHttp200Error_IsSentAgain()
    {
        var stops = 0;
        var api = new FakeApi(command =>
            Task.FromResult(command == "stop" && Interlocked.Increment(ref stops) == 1 ? PlayFailed : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        await client.StartPlaybackAsync(0, Ct);

        await client.StopPlaybackAsync(Ct);

        Assert.Equal(2, api.Count("stop"));
    }

    [Fact]
    public async Task ProtocolChange_WhileConnected_WaitsForTheNextConnect_SoStopStillWorks()
    {
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);

        client.SetProtocol(HandyProtocol.HDSP);
        Assert.False(client.IsStreamingMode);
        await client.StopPlaybackAsync(Ct);
        Assert.Equal("stop", api.Commands.Last());

        Assert.True(await client.ConnectAsync(Ct));
        Assert.True(client.IsStreamingMode);
        Assert.Equal("mode:2", api.Commands.Last(c => c.StartsWith("mode:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Play_RefusedWithHttp200Error_IsSentAgain()
    {
        var plays = 0;
        var api = new FakeApi(command =>
            Task.FromResult(command == "play" && Interlocked.Increment(ref plays) == 1 ? PlayFailed : Ok));
        var client = Create(api, HandyProtocol.HSSP);

        await client.StartPlaybackAsync(0, Ct);

        Assert.Equal(2, api.Count("play"));
    }

    [Fact]
    public async Task Hdsp_DeviceOfflineErrorsWithHttp200_StartReconnect()
    {
        var api = new FakeApi(command => Task.FromResult(command == "xpt" ? NotConnected : Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));

        for (var i = 0; i < 3; i++) await client.SendPositionAsync(50, 100, Ct);

        await WaitFor(() => client.ConnectionState == DeviceConnectionState.Connecting, "the reconnect");
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task Hssp_StopThatNeverArrives_StartsReconnect_SoItCanBeSentAgain()
    {
        var offline = false;
        var api = new FakeApi(command => Task.FromResult(Volatile.Read(ref offline) && command == "stop" ? NotConnected : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);

        await client.StopPlaybackAsync(Ct);
        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);

        await client.DisconnectAsync();
        Assert.Equal(DeviceConnectionState.Disconnected, client.ConnectionState);
    }

    /// <summary>The device plays its script by itself, so a lost stop is sent before anything that can fail.</summary>
    [Fact]
    public async Task Hssp_ALostStop_IsSentAgain_AlsoWhenTheServerTimeIsNotKnown()
    {
        var offline = false;
        var api = new FakeApi(command => Task.FromResult(Volatile.Read(ref offline) && command == "stop" ? NotConnected : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);
        await client.StopPlaybackAsync(Ct);
        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);

        api.TimeFails = true;
        api.Commands.Clear();
        Volatile.Write(ref offline, false);

        await WaitFor(() => api.Count("stop") > 0, "the stop, sent again");
        Assert.NotEqual(DeviceConnectionState.Connected, client.ConnectionState);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task Hssp_DeviceOffline_StartsReconnect_AtTheFirstRefusedResync()
    {
        var offline = false;
        var api = new FakeApi(command => Task.FromResult(Volatile.Read(ref offline) && command == "play" ? NotConnected : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);

        await client.ResyncAsync(60_000, Ct); // large drift: stop and play again

        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);
        var before = api.Commands.Count;
        await client.ResyncAsync(90_000, Ct); // nothing until the script is on the device again
        Assert.Equal(before, api.Commands.Count);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task Hssp_DeviceOffline_IsNoticedByTheClockCorrectionEveryTenSeconds()
    {
        var api = new FakeApi(command => Task.FromResult(command == "synctime" ? NotConnected : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        typeof(HandyApiClient).GetField("_hsspLastResyncTicks", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(client, System.Diagnostics.Stopwatch.GetTimestamp() - 11 * System.Diagnostics.Stopwatch.Frequency);

        await client.ResyncAsync(0, Ct);

        Assert.Equal(1, api.Count("synctime"));
        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task Hssp_StopThatNeverArrives_ReconnectsAlsoAfterAFailedConnect()
    {
        var offline = false;
        var api = new FakeApi(command => Volatile.Read(ref offline) ? throw new HttpRequestException("no network") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);
        Assert.False(await client.ConnectAsync(Ct));
        Assert.Equal(DeviceConnectionState.Error, client.ConnectionState);

        await client.StopPlaybackAsync(Ct);

        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);
        await client.DisconnectAsync();
        Assert.Equal(DeviceConnectionState.Disconnected, client.ConnectionState);
    }

    [Fact]
    public async Task EmergencyStop_AfterADisconnectWhoseStopFailed_StillStopsTheDevice()
    {
        var offline = false;
        var api = new FakeApi(_ => Volatile.Read(ref offline) ? throw new HttpRequestException("no network") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);
        await client.DisconnectAsync();
        Assert.Equal(DeviceConnectionState.Disconnected, client.ConnectionState);
        Volatile.Write(ref offline, false);
        api.Commands.Clear();

        await client.EmergencyStopAsync();
        Assert.Contains("stop", api.Commands);

        api.Commands.Clear();
        await client.EmergencyStopAsync(); // the device stands still now and may be in use by another app
        Assert.Empty(api.Commands);
    }

    [Fact]
    public async Task Connect_ThatFailsDuringAReconnect_LetsTheReconnectGoOn()
    {
        var offline = false;
        var api = new FakeApi(_ => Volatile.Read(ref offline) ? throw new HttpRequestException("no network") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HDSP); // no script that runs by itself, so no lost stop to send
        Assert.True(await client.ConnectAsync(Ct));
        Volatile.Write(ref offline, true);
        for (var i = 0; i < 3; i++) await Record.ExceptionAsync(() => client.SendPositionAsync(50, 100, Ct));
        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);

        client.SetConnectionKey("test-key");
        Assert.False(await client.ConnectAsync(Ct));
        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);

        Volatile.Write(ref offline, false);
        await WaitFor(() => client.ConnectionState == DeviceConnectionState.Connected, "the reconnect");
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task AnotherConnectionKey_ForgetsTheOldDevice()
    {
        var offline = false;
        var api = new FakeApi(_ => Volatile.Read(ref offline) ? throw new HttpRequestException("no network") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);
        await client.DisconnectAsync();

        client.SetConnectionKey("another-key");
        Assert.False(await client.ConnectAsync(Ct));

        Assert.Equal(DeviceConnectionState.Error, client.ConnectionState); // no endless reconnect with a key that may be wrong
    }

    /// <summary>The old device went on for the five seconds before the first stop.</summary>
    [Fact]
    public async Task AnotherKey_WhileTheDeviceMoves_StopsTheOldOneAtOnce_AndAgainAfterAPlayThatWasOnItsWay()
    {
        var play = new TaskCompletionSource<string>();
        var api = new FakeApi(command => command == "play" ? play.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        client.LateStopDelay = TimeSpan.FromMilliseconds(400);
        Assert.True(await client.ConnectAsync(Ct));
        var starting = client.StartPlaybackAsync(0, Ct);
        await WaitFor(() => api.Count("play") == 1, "the play");
        api.Commands.Clear();

        client.SetConnectionKey("another-key");

        await WaitFor(() => api.Count("stop") > 0, "the stop of the old device");
        await Task.Delay(100, Ct); // only that one: the late one is not due yet
        Assert.Equal(1, api.Count("stop"));
        play.SetResult(Ok); // the server takes it after that stop
        await starting;
        api.Commands.Clear();
        await WaitFor(() => api.Count("stop") > 0, "a stop after that play");
    }

    /// <summary>Only hssp/stop was tried again, although leaving the script mode ends the script too.</summary>
    [Fact]
    public async Task AnotherKey_AndTheOldDeviceRefusesTheStop_LeavesItsScriptMode()
    {
        var api = new FakeApi(command => Task.FromResult(command == "stop" ? """{"error":{"code":3000,"message":"refused","connected":true}}""" : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        client.LateStopDelay = TimeSpan.FromMilliseconds(20);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        api.Commands.Clear();

        client.SetConnectionKey("another-key");

        await WaitFor(() => api.Count("mode:2") > 0 && api.Count("mode:1") > 0, "the mode switch");
        await Task.Delay(150, Ct); // whatever still follows the mode switch is counted below, not after it
        var sent = api.Commands.Count;
        await Task.Delay(100, Ct); // nothing more may be sent
        Assert.Equal(sent, api.Commands.Count); // and then no more
    }

    /// <summary>A stop that was still being tried for the other device said that this one is still too.</summary>
    [Fact]
    public async Task AnotherKey_EndsTheStopsThatCountForTheOneBefore()
    {
        var down = "";
        var api = new FakeApi { Unreachable = key => down.Contains(key) };
        var client = Create(api, HandyProtocol.HSSP);
        client.LateStopDelay = TimeSpan.FromMilliseconds(300);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        down = "test-key";
        client.SetConnectionKey("second-key"); // the first one never gets its stop
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        down = "test-key second-key";
        await client.DisconnectAsync();
        await Task.Delay(150, Ct); // the stops that go on for the second one are now ahead of those of the switch
        client.SetConnectionKey("test-key"); // back to the first one, which may still move

        down = "test-key";
        await Task.Delay(700, Ct); // no stop of the other device may count for this one

        Assert.True(client.IsDeviceMoving);
    }

    /// <summary>The stop went out before the play was answered, and then the connect failed: nothing tried again.</summary>
    [Fact]
    public async Task AFailedConnect_AfterAStopThatWentBeforeThePlay_SendsTheStopAgain()
    {
        var play = new TaskCompletionSource<string>();
        var api = new FakeApi(command => command == "play" ? play.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        _ = client.StartPlaybackAsync(0, Ct);
        await WaitFor(() => api.Count("play") == 1, "the play");
        await client.DisconnectAsync();
        api.TimeFails = true;
        Assert.False(await client.ConnectAsync(Ct));
        api.Commands.Clear();

        await WaitFor(() => api.Count("stop") > 0, "the stop");
        await client.DisconnectAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopThatFailedAtDisconnect_IsSentWhenTheNetworkIsBack(bool anotherKey)
    {
        var offline = false;
        var arrivedStops = 0;
        var api = new FakeApi(command =>
        {
            if (Volatile.Read(ref offline)) throw new HttpRequestException("no network");
            if (command == "stop") Interlocked.Increment(ref arrivedStops);
            return Task.FromResult(Ok);
        });
        var client = Create(api, HandyProtocol.HSSP);
        client.LateStopDelay = TimeSpan.FromMilliseconds(10);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);
        if (anotherKey) client.SetConnectionKey("another-key");
        else await client.DisconnectAsync();
        api.Commands.Clear();

        var before = Volatile.Read(ref arrivedStops);
        Volatile.Write(ref offline, false);
        await WaitFor(() => Volatile.Read(ref arrivedStops) > before, "a stop that arrives");

        // At least one that arrived, and then no more.
        Assert.Equal("stop", api.Commands.Last());
        var sent = api.Commands.Count;
        await Task.Delay(500, Ct); // and then no more
        Assert.Equal(sent, api.Commands.Count);
    }

    [Theory]
    [InlineData(HandyProtocol.HSSP, false)]
    [InlineData(HandyProtocol.HDSP, false)] // the user also changed the mode
    [InlineData(HandyProtocol.HSSP, true)]  // the other device missed its stop as well
    public async Task BackToAKeyWhoseDeviceNeverGotItsStop_KeepsTryingToStopIt(HandyProtocol other, bool otherMovesToo)
    {
        var offline = false;
        var api = new FakeApi(_ => Volatile.Read(ref offline) ? throw new HttpRequestException("no network") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);
        await client.DisconnectAsync();
        client.SetProtocol(other);
        client.SetConnectionKey("another-key");
        Volatile.Write(ref offline, false);
        Assert.True(await client.ConnectAsync(Ct));
        if (otherMovesToo)
        {
            await client.StartPlaybackAsync(0, Ct);
            Volatile.Write(ref offline, true);
        }
        client.SetConnectionKey("test-key");
        Volatile.Write(ref offline, true);
        api.Commands.Clear();

        await client.StopPlaybackAsync(Ct);

        Assert.Equal("stop stop stop", api.Order);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task StopThatTheDeviceRefuses_LeavesTheScriptMode_WithoutAReconnect()
    {
        var api = new FakeApi(command => Task.FromResult(command == "stop" ? """{"error":{"code":3000,"message":"refused","connected":true}}""" : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        api.Commands.Clear();

        await client.StopPlaybackAsync(Ct);

        Assert.Equal("stop stop stop mode:2 mode:1", api.Order);
        Assert.Equal(DeviceConnectionState.Connected, client.ConnectionState);
    }

    [Fact]
    public async Task Disconnect_DuringAConnect_Wins()
    {
        var mode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeApi(command => command == "mode:1" ? mode.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        var connecting = client.ConnectAsync(Ct);
        await WaitFor(() => api.Count("mode:1") == 1, "the mode switch");

        await client.DisconnectAsync();
        mode.SetResult(Ok);

        Assert.False(await connecting);
        Assert.Equal(DeviceConnectionState.Disconnected, client.ConnectionState);
    }

    [Fact]
    public async Task ProtocolChange_AfterADisconnectWhoseStopFailed_WaitsForTheStop()
    {
        var offline = false;
        var api = new FakeApi(_ => Volatile.Read(ref offline) ? throw new HttpRequestException("no network") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);
        await client.DisconnectAsync();
        Volatile.Write(ref offline, false);
        api.Commands.Clear();

        client.SetProtocol(HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));

        Assert.Equal("stop", api.Commands.First());
        Assert.Equal(HandyProtocol.HDSP, client.Protocol);
    }

    [Fact]
    public async Task PlayThatIsOvertakenByAStop_AndCannotBeStoppedAgain_StartsAReconnect()
    {
        var play = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stops = 0;
        var api = new FakeApi(command => command switch
        {
            "play" => play.Task,
            "stop" when Interlocked.Increment(ref stops) > 1 => throw new HttpRequestException("no network"),
            _ => Task.FromResult(Ok),
        });
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        var starting = client.StartPlaybackAsync(0, Ct);
        await WaitFor(() => api.Count("play") == 1, "the play on its way");
        await client.StopPlaybackAsync(Ct); // arrives before the play

        play.SetResult(Ok);
        await starting;

        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task ProtocolChange_WithAScriptThatStillRuns_NeedsTheStopToArrive()
    {
        var offline = false;
        var api = new FakeApi(_ => Volatile.Read(ref offline) ? throw new HttpRequestException("no network") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref offline, true);
        client.SetProtocol(HandyProtocol.HDSP);

        Assert.False(await client.ConnectAsync(Ct));
        Assert.Equal(HandyProtocol.HSSP, client.Protocol); // so a stop is still sent

        Volatile.Write(ref offline, false);
        Assert.True(await client.ConnectAsync(Ct));
        Assert.Equal(HandyProtocol.HDSP, client.Protocol);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task Disconnect_AfterTheConnectionWasLost_StillStopsAMovingDevice()
    {
        var modeFails = false;
        var api = new FakeApi(command => Volatile.Read(ref modeFails) && command == "mode:1"
            ? throw new HttpRequestException("down") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        Volatile.Write(ref modeFails, true);
        Assert.False(await client.ConnectAsync(Ct));
        var stops = api.Count("stop");

        await client.DisconnectAsync();

        Assert.Equal(stops + 1, api.Count("stop"));
    }

    [Fact]
    public async Task ProtocolChange_AfterTheConnectionFailed_StillStopsInHssp()
    {
        var api = new FakeApi(command => command == "mode:1" ? throw new HttpRequestException("down") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.False(await client.ConnectAsync(Ct));
        Assert.Equal(DeviceConnectionState.Error, client.ConnectionState);

        client.SetProtocol(HandyProtocol.HDSP);
        await client.StopPlaybackAsync(Ct);

        Assert.Equal(1, api.Count("stop"));
    }

    [Fact]
    public async Task EmergencyStop_Hdsp_EndsTheStrokeWithAModeSwitch_AndReturnsToStreaming()
    {
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        api.Commands.Clear();

        await client.EmergencyStopAsync();

        var modes = api.Commands.Where(c => c.StartsWith("mode:", StringComparison.Ordinal)).ToList();
        Assert.Equal(["mode:1", "mode:2"], modes);
        Assert.Contains("stop", api.Commands);
        Assert.Equal("mode:2", api.Commands.Last());
    }

    [Fact]
    public async Task EmergencyStop_WhileMovingToBottom_SendsNoMovementAndRestoresHssp()
    {
        var hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeApi(command => command == "mode:2" ? hold.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);

        var move = client.SendPositionAsync(0, 500, Ct);
        await WaitFor(() => api.Count("mode:2") == 1, "the switch to HDSP");
        await client.EmergencyStopAsync();
        hold.TrySetResult(Ok);
        await move;

        Assert.DoesNotContain("xpt", api.Commands);
        Assert.Equal("mode:1", api.Commands.Last(c => c.StartsWith("mode:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Disconnect_Hdsp_EndsARunningStroke()
    {
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));

        await client.DisconnectAsync();

        Assert.Equal("mode:1", api.Commands.Last());
    }

    [Fact]
    public async Task MoveToBottom_IsSkipped_WhenTheDeviceDidNotTakeTheStop()
    {
        var api = new FakeApi(command => Task.FromResult(command == "stop" ? NotConnected : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));

        await client.StopPlaybackAsync(Ct);
        await client.SendPositionAsync(0, 500, Ct);

        Assert.DoesNotContain("mode:2", api.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveToBottom_Hssp_RestoresTheModeAfterAFailure(bool networkDrop)
    {
        var api = new FakeApi(command => command != "xpt" ? Task.FromResult(Ok)
            : networkDrop ? throw new HttpRequestException("network drop")
            : Task.FromResult(PlayFailed));
        var client = Create(api, HandyProtocol.HSSP);

        await client.SendPositionAsync(0, 500, Ct);

        Assert.Equal("mode:1", api.Commands.Last(c => c.StartsWith("mode:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TimeSync_IgnoresErrorReplies()
    {
        var sync = new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance);
        using var http = new HttpClient(new ErrorHandler()) { BaseAddress = new Uri("http://localhost/") };

        await sync.SyncAsync(http, rounds: 6, ct: Ct);

        Assert.False(sync.IsSynced);
    }

    private sealed class ErrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(NotConnected) });
    }

    /// <summary>At a pause nothing follows the move to the bottom, so a lost one left the device where it was.</summary>
    [Fact]
    public async Task Hdsp_ALostLastMove_IsSentAgain_ButNotAfterANewerOne()
    {
        var failures = 1;
        var api = new FakeApi(c => Task.FromResult(c == "xpt" && Interlocked.Decrement(ref failures) >= 0 ? PlayFailed : Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));

        await client.SendPositionAsync(0, 500, Ct);
        await WaitFor(() => api.Count("xpt") == 2, "the second attempt");

        Interlocked.Exchange(ref failures, 1);
        await client.SendPositionAsync(60, 200, Ct);
        await client.SendPositionAsync(20, 200, Ct);
        await WaitFor(() => api.Count("xpt") >= 4, "both moves");
        await Task.Delay(600, Ct); // the lost one must not be sent again after the newer one
        Assert.Equal(4, api.Count("xpt"));
    }

    /// <summary>The first attempt gets no answer at all. It also counts as one failure, not as three.</summary>
    [Fact]
    public async Task Hdsp_ALastMoveWithoutAnAnswer_IsSentAgain()
    {
        var hang = 1;
        var api = new FakeApi(async c =>
        {
            if (c == "xpt" && Interlocked.Decrement(ref hang) >= 0) await Task.Delay(Timeout.Infinite, Ct); // no answer at all
            return Ok;
        });
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));

        await client.SendPositionAsync(0, 500, Ct);

        await WaitFor(() => api.Count("xpt") == 2, "the second attempt");
        Assert.Equal(DeviceConnectionState.Connected, client.ConnectionState);
    }

    /// <summary>The next move counts on where the device is, so a command that did not arrive must be known.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hdsp_ALostMove_IsKnown(bool isRefused)
    {
        var fails = false;
        var api = new FakeApi(async c =>
        {
            if (c != "xpt" || !Volatile.Read(ref fails)) return Ok;
            if (!isRefused) await Task.Delay(2000, Ct); // the answer comes, but late
            return isRefused ? PlayFailed : Ok;
        });
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.SendPositionAsync(100, 500, Ct);
        await WaitFor(() => api.Count("xpt") == 1, "the first move");
        await client.MovesAnsweredAsync();
        var before = client.LostMoves;

        Volatile.Write(ref fails, true);
        await client.SendPositionAsync(0, 500, Ct);

        await WaitFor(() => client.LostMoves != before, "the lost move");
    }

    /// <summary>One move is late, and the next one is refused: also that loss is counted, whatever the late one does.</summary>
    [Fact]
    public async Task Hdsp_ALostMove_IsNotHidden_ByALateOne()
    {
        var late = new TaskCompletionSource<string>();
        var count = 0;
        var api = new FakeApi(c => c != "xpt" ? Task.FromResult(Ok) : Interlocked.Increment(ref count) switch
        {
            1 => late.Task,
            2 => Task.FromResult(PlayFailed),
            _ => Task.FromResult(Ok), // the second attempt of the refused one
        });
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.SendPositionAsync(100, 500, Ct);
        await WaitFor(() => client.LostMoves == 1, "the late move");
        Assert.Equal(1, client.LostMoves); // once, not at every look

        await client.SendPositionAsync(0, 500, Ct);
        await WaitFor(() => client.LostMoves == 2, "the refused move");
        await client.DisconnectAsync();
    }

    /// <summary>The late one reaches the device after the newer one: then it goes to the wrong place.</summary>
    [Fact]
    public async Task Hdsp_ALateMove_ThatArrivesAfterANewerOne_CountsAgain()
    {
        var late = new TaskCompletionSource<string>();
        var count = 0;
        var api = new FakeApi(c => c == "xpt" && Interlocked.Increment(ref count) == 1 ? late.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.SendPositionAsync(100, 500, Ct);
        await client.SendPositionAsync(0, 500, Ct); // answered at once: that says nothing about the first
        await WaitFor(() => client.LostMoves == 1, "the late move");
        late.SetResult(Ok);
        await WaitFor(() => client.LostMoves == 2, "its answer");
    }

    [Fact]
    public async Task AnotherConnectionKey_IsAnotherDevice()
    {
        var client = Create(new FakeApi(_ => Task.FromResult(Ok)), HandyProtocol.HDSP);
        var before = client.LostMoves;
        client.SetConnectionKey("another-key");
        Assert.NotEqual(before, client.LostMoves);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task Hdsp_OneRefusedMove_StartsNoReconnect()
    {
        var api = new FakeApi(c => Task.FromResult(c == "xpt" ? PlayFailed : Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));

        await client.SendPositionAsync(0, 500, Ct);
        await WaitFor(() => api.Count("xpt") == 3, "three attempts");
        await Task.Delay(100, Ct); // no reconnect may start

        Assert.Equal(DeviceConnectionState.Connected, client.ConnectionState);
    }

    /// <summary>After a restart of the device it is in another mode: it refused everything while the app said "Connected".</summary>
    [Fact]
    public async Task Hdsp_ADeviceInAnotherMode_GetsItsModeAgain()
    {
        var wrongMode = false;
        var api = new FakeApi(c =>
        {
            if (c == "mode:2") Volatile.Write(ref wrongMode, false);
            return Task.FromResult(c == "xpt" && Volatile.Read(ref wrongMode) ? PlayFailed : Ok);
        });
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        Volatile.Write(ref wrongMode, true);

        for (var i = 0; i < 3; i++) await client.SendPositionAsync(50, 100, Ct);

        await WaitFor(() => api.Count("mode:2") == 2, "the mode to be set again");
        await WaitFor(() => client.ConnectionState == DeviceConnectionState.Connected, "the connection");
        await client.DisconnectAsync();
    }

    /// <summary>A stroke of some seconds goes on without a connection; only a change of the mode ends it.</summary>
    [Fact]
    public async Task Hdsp_ADisconnectDuringAReconnect_StillEndsTheStroke()
    {
        var api = new FakeApi(c => Task.FromResult(c == "xpt" ? NotConnected : Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        for (var i = 0; i < 3; i++) await client.SendPositionAsync(100, 5000, Ct);
        await WaitFor(() => client.ConnectionState == DeviceConnectionState.Connecting, "the reconnect");

        await client.DisconnectAsync();

        Assert.Equal(1, api.Count("mode:1"));
    }

    [Fact]
    public async Task TheServerTime_FollowsAJumpOfTheClock()
    {
        var clock = DateTimeOffset.UtcNow;
        var sync = new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance) { UtcNow = () => clock };
        using var http = new HttpClient(new FakeApi()) { BaseAddress = new Uri("https://localhost/") };
        await sync.SyncAsync(http, rounds: 5, ct: Ct);
        var before = sync.GetEstimatedServerTime();

        await sync.ProbeRttAsync(http, Ct);
        Assert.InRange(sync.GetEstimatedServerTime() - before, -50, 50);

        Assert.False(sync.ClockJumped);
        clock += TimeSpan.FromSeconds(90); // the fake server stays at its time
        Assert.True(sync.ClockJumped); // a play measures again first
        await sync.ProbeRttAsync(http, Ct);
        Assert.InRange(sync.GetEstimatedServerTime() - before, -250, 250);
        Assert.False(sync.ClockJumped);
    }

    /// <summary>Escape in a question only closed it in the seconds that the stop was tried again.</summary>
    [Fact]
    public async Task Hssp_AStopThatDidNotArriveYet_IsMissing()
    {
        var reply = new TaskCompletionSource<string>();
        var api = new FakeApi(command => command == "stop" ? reply.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        var connecting = client.ConnectAsync(Ct);
        reply.TrySetResult(Ok);
        Assert.True(await connecting);
        await client.StartPlaybackAsync(0, Ct);
        Assert.False(client.IsStopMissing);

        reply = new TaskCompletionSource<string>();
        var stop = client.StopPlaybackAsync(Ct);
        Assert.True(client.IsStopMissing);
        reply.SetResult(Ok);
        await stop;
        Assert.False(client.IsStopMissing);
        await client.DisconnectAsync();
    }

    /// <summary>The server can handle that play after the stop. The app closed in between, and the device played on alone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the UI thread waits for the device then, and runs nothing else
    public async Task Hssp_AStop_IsMissing_UntilThePlayBeforeItIsAnsweredAndStoppedToo(bool isAppClosing)
    {
        var reply = new TaskCompletionSource<string>();
        var asked = new TaskCompletionSource();
        var api = new FakeApi(command =>
        {
            if (command != "play") return Task.FromResult(Ok);
            asked.TrySetResult();
            return reply.Task;
        });
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        var context = SynchronizationContext.Current;
        if (isAppClosing) SynchronizationContext.SetSynchronizationContext(new BusyContext());
        Task play;
        try { play = client.StartPlaybackAsync(0, Ct); }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await client.StopPlaybackAsync(Ct);
        Assert.True(client.IsStopMissing);

        reply.SetResult(Ok);
        await play.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(client.IsStopMissing);
        await client.DisconnectAsync();
    }

    /// <summary>The play is answered, and its own stop is still on its way: an older stop that arrives now says nothing.</summary>
    [Fact]
    public async Task Hssp_AnOlderStop_DoesNotCount_ForThePlayThatWasAnsweredAfterIt()
    {
        var play = new TaskCompletionSource<string>();
        var stops = new[] { new TaskCompletionSource<string>(), new TaskCompletionSource<string>() };
        var count = -1;
        var api = new FakeApi(command => command switch
        {
            "play" => play.Task,
            "stop" => stops[Math.Min(1, Interlocked.Increment(ref count))].Task,
            _ => Task.FromResult(Ok),
        });
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        var started = client.StartPlaybackAsync(0, Ct);
        await WaitFor(() => api.Count("play") == 1, "the play");
        var stopped = client.StopPlaybackAsync(Ct);
        await WaitFor(() => api.Count("stop") == 1, "the first stop");

        play.SetResult(Ok);
        await WaitFor(() => api.Count("stop") == 2, "the stop of the play itself");
        stops[0].SetResult(Ok);
        await stopped;
        Assert.True(client.IsStopMissing);

        stops[1].SetResult(Ok);
        await started;
        Assert.False(client.IsStopMissing);
        await client.DisconnectAsync();
    }

    /// <summary>A thread that never gets to what is posted to it.</summary>
    private sealed class BusyContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    /// <summary>A pause sends the device down. A move that was still on its way arrived after that, and it stayed up.</summary>
    [Fact]
    public async Task Hdsp_ThePauseWaits_ForTheAnswerOfTheMoveBefore()
    {
        var answer = new TaskCompletionSource<string>();
        var count = 0;
        var api = new FakeApi(c => c == "xpt" && Interlocked.Increment(ref count) == 1 ? answer.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        var coordinator = new PlaybackCoordinator(Substitute.For<IFunscriptParser>(), NullLogger<PlaybackCoordinator>.Instance);
        coordinator.SetDeviceBackend(client);
        await client.SendPositionAsync(100, 150, Ct);
        var down = coordinator.MoveToBottomAsync();
        await WaitFor(() => api.Count("xpt") >= 1, "the move before");
        await Task.Delay(100, Ct); // the move to 0 must not be sent before that answer
        Assert.Equal(1, api.Count("xpt"));
        answer.SetResult(Ok);
        await down;
        await WaitFor(() => api.Count("xpt") == 2, "the move to 0");
    }

    /// <summary>Half of the rounds had the old time: the result was in the middle, and nothing noticed it later.</summary>
    [Fact]
    public async Task AJumpOfTheClock_DuringTheTimeSync_IsMeasuredAgain()
    {
        var clock = DateTimeOffset.UtcNow;
        var sync = new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance) { UtcNow = () => clock };
        var api = new FakeApi();
        using var http = new HttpClient(api) { BaseAddress = new Uri("https://localhost/") };
        await sync.SyncAsync(http, rounds: 6, ct: Ct);
        var before = sync.GetEstimatedServerTime();
        var rounds = 0;
        api.OnTime = () => { if (++rounds == 3) clock += TimeSpan.FromSeconds(90); return Task.CompletedTask; };

        await sync.SyncAsync(http, rounds: 6, ct: Ct);
        Assert.InRange(sync.GetEstimatedServerTime() - before, -500, 500);

        // It jumps again in the second measurement: then the time is not known
        rounds = 0;
        api.OnTime = () => { if (++rounds % 6 == 3) clock += TimeSpan.FromSeconds(90); return Task.CompletedTask; };
        await sync.SyncAsync(http, rounds: 6, ct: Ct);
        Assert.False(sync.IsSynced);
        api.OnTime = () => { if (++rounds == 3) clock += TimeSpan.FromSeconds(90); return Task.CompletedTask; };
        await sync.SyncAsync(http, rounds: 6, ct: Ct);

        // Also in the short measurement: that one waits for the next time
        rounds = 0;
        await sync.ProbeRttAsync(http, Ct);
        Assert.True(sync.ClockJumped);
        await sync.ProbeRttAsync(http, Ct);
        Assert.False(sync.ClockJumped);
        Assert.InRange(sync.GetEstimatedServerTime() - before, -500, 500);
    }

    /// <summary>Otherwise every play would measure again, and wait for it again.</summary>
    [Fact]
    public async Task AMeasurementThatIsCutShort_StillCorrectsTheClock()
    {
        var clock = DateTimeOffset.UtcNow;
        var sync = new ServerTimeSyncService(NullLogger<ServerTimeSyncService>.Instance) { UtcNow = () => clock };
        var api = new FakeApi();
        using var http = new HttpClient(api) { BaseAddress = new Uri("https://localhost/") };
        await sync.SyncAsync(http, rounds: 5, ct: Ct);
        var before = sync.GetEstimatedServerTime();
        clock += TimeSpan.FromSeconds(90);
        using var limit = new CancellationTokenSource();
        var rounds = 0;
        api.OnTime = () => { if (++rounds == 2) limit.Cancel(); return Task.CompletedTask; };

        await sync.ProbeRttAsync(http, limit.Token);

        Assert.False(sync.ClockJumped);
        Assert.InRange(sync.GetEstimatedServerTime() - before, -250, 250);
    }

    [Fact]
    public async Task Hssp_StartsWhereTheVideoIs_AfterTheClockWasMeasured()
    {
        var shift = TimeSpan.Zero;
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HSSP, () => DateTimeOffset.UtcNow + shift);
        Assert.True(await client.ConnectAsync(Ct));
        shift = TimeSpan.FromSeconds(90);
        api.OnTime = () => Task.Delay(100, Ct); // a slow server, five rounds: the time that passes is under test

        await client.StartPlaybackAsync(1000, Ct);

        Assert.InRange(JsonDocument.Parse(api.LastPlay).RootElement.GetProperty("startTime").GetInt64(), 1400, 4500);
        await client.DisconnectAsync();
    }

    /// <summary>The correction every ten seconds would move the script by the whole jump.</summary>
    [Fact]
    public async Task Hssp_AJumpOfTheClock_IsMeasuredBeforeTheNextCorrection()
    {
        var shift = TimeSpan.Zero;
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HSSP, () => DateTimeOffset.UtcNow + shift);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        typeof(HandyApiClient).GetField("_hsspLastResyncTicks", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(client, System.Diagnostics.Stopwatch.GetTimestamp() - 11 * System.Diagnostics.Stopwatch.Frequency);
        shift = TimeSpan.FromSeconds(90);
        var measured = api.Count("time");

        await client.ResyncAsync(0, Ct);
        Assert.True(api.Count("time") > measured);
        Assert.Equal(0, api.Count("synctime")); // the position is old after measuring

        await client.ResyncAsync(0, Ct);
        Assert.Equal(1, api.Count("synctime"));
        await client.DisconnectAsync();
    }

    /// <summary>It asked for the time at every position of the video, and never saw that the connection was gone.</summary>
    [Fact]
    public async Task Hssp_AJumpOfTheClock_WithoutNetwork_WaitsBetweenTries_AndReconnects()
    {
        var shift = TimeSpan.Zero;
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HSSP, () => DateTimeOffset.UtcNow + shift);
        Assert.True(await client.ConnectAsync(Ct));
        await client.StartPlaybackAsync(0, Ct);
        void Set(string field, long value) =>
            typeof(HandyApiClient).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, value);
        Set("_hsspLastResyncTicks", System.Diagnostics.Stopwatch.GetTimestamp() - 11 * System.Diagnostics.Stopwatch.Frequency);
        shift = TimeSpan.FromSeconds(90);
        api.OnTime = () => throw new HttpRequestException("no network");

        await client.ResyncAsync(0, Ct);
        var asked = api.Count("time");
        await client.ResyncAsync(0, Ct);
        Assert.Equal(asked, api.Count("time"));
        Assert.Equal(DeviceConnectionState.Connected, client.ConnectionState);

        for (var i = 0; i < 2; i++)
        {
            Set("_hsspRetryAtTicks", 0);
            await client.ResyncAsync(0, Ct);
        }
        Assert.Equal(DeviceConnectionState.Connecting, client.ConnectionState);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task Hdsp_ShortCommandsAfterALongOne_DoNotHideThatItStillRuns()
    {
        var api = new FakeApi(command => command == "xpt" ? throw new HttpRequestException("offline") : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.SendPositionAsync(100, 5000, Ct);
        for (var i = 0; i < 3; i++) await client.SendPositionAsync(50, 20, Ct);
        await WaitFor(() => client.ConnectionState == DeviceConnectionState.Connecting, "the reconnect");
        await Task.Delay(1100, Ct); // the short ones are over, the long one is not

        var modes = api.Count("mode:1");
        await client.DisconnectAsync();
        Assert.True(api.Count("mode:1") > modes);
    }

    private static async Task<string> After(int ms, string reply = Ok)
    {
        await Task.Delay(ms); // a slow connection, on purpose
        return reply;
    }

    private static long StartTime(FakeApi api) => JsonDocument.Parse(api.LastPlay).RootElement.GetProperty("startTime").GetInt64();

    /// <summary>The time of the answers looked like a device that was behind: it was stopped and started again and again.</summary>
    [Theory]
    [InlineData(1.0, 650)]
    [InlineData(2.0, 350)]
    public async Task Hssp_ASlowConnection_DoesNotRestartTheDeviceAgainAndAgain(double rate, int answerMs)
    {
        var api = new FakeApi(command => command is "play" or "stop" ? After(answerMs) : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.SetPlaybackRateAsync(rate);
        var video = System.Diagnostics.Stopwatch.StartNew();
        var play = client.StartPlaybackAsync(0, Ct);
        while (video.ElapsedMilliseconds < 3000)
        {
            await client.ResyncAsync((long)(video.ElapsedMilliseconds * rate), Ct);
            await Task.Delay(50, Ct); // the video runs on between two positions
        }
        await play;
        Assert.Equal(1, api.Count("play"));
        await client.DisconnectAsync();
    }

    /// <summary>Play just after a pause waits until the device is down. The video goes on in that time.</summary>
    [Fact]
    public async Task Hssp_APlayThatHadToWait_StartsWhereTheVideoIsNow()
    {
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        var down = client.SendPositionAsync(0, 500, Ct);
        await client.StartPlaybackAsync(10_000, Ct);
        await down;
        Assert.InRange(StartTime(api), 10_500, 14_000);
        await client.DisconnectAsync();
    }

    /// <summary>Every small delay of the video counted from zero, so the device could be a second ahead.</summary>
    [Fact]
    public async Task Hssp_SmallDelaysOfTheVideo_AddUp()
    {
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await client.StartPlaybackAsync(20_000, Ct);
        await client.ResyncAsync(20_000 + clock.ElapsedMilliseconds - 350, Ct);
        Assert.Equal(1, api.Count("play"));
        await client.ResyncAsync(20_000 + clock.ElapsedMilliseconds - 700, Ct);
        Assert.Equal(2, api.Count("play"));
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task Hssp_ACorrectionThatFails_IsSentAgainSoon()
    {
        var count = 0;
        var api = new FakeApi(command => Task.FromResult(command == "synctime" && Interlocked.Increment(ref count) == 1 ? PlayFailed : Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await client.StartPlaybackAsync(20_000, Ct);
        client.ResyncSoon();
        while (clock.ElapsedMilliseconds < 4000 && api.Count("synctime") < 2)
        {
            await Task.Delay(50, Ct); // positions of a playing video; "soon" is the limit of the loop
            await client.ResyncAsync(20_000 + clock.ElapsedMilliseconds, Ct);
        }
        Assert.Equal(2, api.Count("synctime"));
        await client.DisconnectAsync();
    }

    /// <summary>Escape only closed the help or a question while the device still went down, for up to ten seconds.</summary>
    [Fact]
    public async Task Hdsp_TheWayDownAfterAPause_IsAMovement()
    {
        var api = new FakeApi();
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        bool IsMoving() => typeof(HandyApiClient).GetProperty("IsDeviceMoving")?.GetValue(client) is true;
        Assert.False(IsMoving());
        await client.SendPositionAsync(0, 5000, Ct);
        await WaitFor(() => api.Count("xpt") == 1, "the move");
        Assert.True(typeof(HandyApiClient).GetProperty("IsDeviceMoving") != null && IsMoving());
        await client.DisconnectAsync();
    }

    /// <summary>With HSSP, the way down did not count: Escape on another page did nothing while the device moved.</summary>
    [Theory]
    [InlineData("mode:2")] // the switch before the move
    [InlineData("xpt")]
    public async Task Hssp_TheWayDown_IsAMovement_AlsoWhileItIsPending(string held)
    {
        var hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeApi(command => command == held ? hold.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        Assert.False(client.IsDeviceMoving);

        var move = client.SendPositionAsync(0, 500, Ct);
        await WaitFor(() => api.Count(held) == 1, "the held command");
        Assert.True(client.IsDeviceMoving);

        hold.SetResult(Ok);
        await move;
        Assert.False(client.IsDeviceMoving);
        await client.DisconnectAsync();
    }

    /// <summary>The stop waited for an older move, and the failed one was sent again in that time: the device went up after a pause.</summary>
    [Fact]
    public async Task Hdsp_AFailedMove_IsNotSentAgain_AfterAStop()
    {
        var api = new FakeApi(command => Task.FromResult(command == "xpt" ? NotConnected : Ok));
        var client = Create(api, HandyProtocol.HDSP);
        Assert.True(await client.ConnectAsync(Ct));
        await client.SendPositionAsync(100, 200, Ct);
        await WaitFor(() => api.Count("xpt") == 1, "the move");
        await client.StopPlaybackAsync(Ct);
        await Task.Delay(500, Ct); // the failed move must not be sent again
        Assert.Equal(1, api.Count("xpt"));
        await client.DisconnectAsync();
    }

    /// <summary>Part of the emergency stop was slow, and the user played another video meanwhile: it got the old script back.</summary>
    [Fact]
    public async Task EmergencyStop_ThatIsSlow_DoesNotGiveTheDeviceItsOldScript_AfterANewPlay()
    {
        var slow = new TaskCompletionSource<string>();
        var isStopping = false;
        var api = new FakeApi(command => command == "mode:1" && Volatile.Read(ref isStopping) ? slow.Task : Task.FromResult(Ok));
        var client = Create(api, HandyProtocol.HSSP);
        Assert.True(await client.ConnectAsync(Ct));
        foreach (var field in new[] { "_lastHsspUrl", "_lastHsspSha256" })
            typeof(HandyApiClient).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, "https://localhost/old");
        Volatile.Write(ref isStopping, true);
        var stop = client.EmergencyStopAsync();
        await WaitFor(() => api.Count("stop") >= 2, "the stops");
        await client.StartPlaybackAsync(0, Ct);
        slow.SetResult(Ok);
        await stop;
        Assert.Equal(0, api.Count("setup"));
        await client.DisconnectAsync();
    }
}
