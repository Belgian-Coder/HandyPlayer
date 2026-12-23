using System.Net;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Devices.HandyApi.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Devices.HandyApi;

public enum HandyProtocol { HSSP, HDSP }

public class HandyApiClient : IDeviceBackend
{
    private string? _uploadedAgainSha256;
    private readonly IScriptHostingService _hostingService;
    private readonly ServerTimeSyncService _timeSync;
    private readonly ILogger<HandyApiClient> _logger;
    private HttpClient? _httpClient;
    private string? _connectionKey;
    private HandyProtocol _protocol = HandyProtocol.HDSP;
    private HandyProtocol _nextProtocol = HandyProtocol.HDSP;
    private double _playbackRate = 1.0;
    private volatile int _consecutiveFailures;
    private CancellationTokenSource? _reconnectCts; // set while the reconnect loop runs
    private readonly SemaphoreSlim _hsspModeLock = new(1, 1);
    private string? _lastHsspUrl;
    private string? _lastHsspSha256;
    private const int ReconnectThreshold = 3;
    private const int MaxReconnectAttempts = 5; // then the state is Error; the loop goes on slowly
    private const int SlowReconnectDelayMs = 30_000;

    public string Name => "Handy Wi-Fi API";
    public bool IsStreamingMode => _protocol == HandyProtocol.HDSP;
    public HandyProtocol Protocol => _protocol;
    public DeviceConnectionState ConnectionState { get; private set; } = DeviceConnectionState.Disconnected;
    public event EventHandler<DeviceConnectionState>? ConnectionStateChanged;

    // Device info populated on connect
    public HandyInfoResponse? DeviceInfo { get; private set; }
    public HandyStatusResponse? DeviceStatus { get; private set; }
    public HandySlideResponse? DeviceSlide { get; private set; }

    /// <summary>Average round-trip delay to the Handy server (measured during time sync).</summary>
    public long AvgRoundTripMs => _timeSync.AvgRoundTripMs;

    /// <summary>Quick RTT probe — updates AvgRoundTripMs with fresh measurement.</summary>
    public async Task<long> ProbeRttAsync(CancellationToken ct = default)
    {
        if (_httpClient == null) return 0;
        return await _timeSync.ProbeRttAsync(_httpClient, ct);
    }

    private readonly Func<HttpMessageHandler>? _handlerFactory;

    /// <param name="handlerFactory">
    /// Test seam: supplies the HTTP handler instead of the default <see cref="SocketsHttpHandler"/>, so the wire
    /// protocol can be exercised offline. Leave null in production.
    /// </param>
    public HandyApiClient(
        IScriptHostingService hostingService,
        ServerTimeSyncService timeSync,
        ILogger<HandyApiClient> logger,
        Func<HttpMessageHandler>? handlerFactory = null)
    {
        _hostingService = hostingService;
        _timeSync = timeSync;
        _logger = logger;
        _handlerFactory = handlerFactory;
    }

    /// <summary>
    /// Selects the protocol. While connected it takes effect at the next connect: the device runs in the mode it was
    /// connected with, and stop commands must keep matching that mode.
    /// </summary>
    public void SetProtocol(HandyProtocol protocol)
    {
        _nextProtocol = protocol;
        if (ConnectionState != DeviceConnectionState.Disconnected || _deviceMayMove) // also after a disconnect whose stop got lost
        {
            if (protocol != _protocol)
                _logger.LogInformation("Handy protocol {Protocol} will be used from the next connect", protocol);
            return;
        }
        _protocol = protocol;
        _logger.LogInformation("Handy protocol set to {Protocol}", protocol);
    }

    /// <summary>
    /// Sets the playback rate for HSSP synced playback.
    /// If currently playing in HSSP, re-sends the play command at the new rate.
    /// </summary>
    public async Task SetPlaybackRateAsync(double rate)
    {
        long positionMs;
        lock (_hsspStateLock)
        {
            // The estimate goes on from here at the new speed: the time until now passed at the old one.
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            positionMs = EstimateHsspPositionMs();
            Interlocked.Exchange(ref _hsspLastKnownTimeMs, positionMs);
            Interlocked.Exchange(ref _hsspLastUpdateTicks, now);
            _playbackRate = rate;
        }
        if (_protocol != HandyProtocol.HSSP || !_hsspPlaying || _httpClient == null) return;

        _logger.LogInformation("HSSP: updating playback rate to {Rate}x at position {Pos}ms", rate, positionMs);
        try
        {
            await StartPlaybackAsync(positionMs, onlyWhilePlaying: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update HSSP playback rate");
        }
    }

    public void SetConnectionKey(string key)
    {
        if (_connectionKey is { } old && old != key)
        {
            // Another device: nothing of the old one counts for it.
            CancelReconnect();
            CancelLateStop(); // a stop that arrives for the old one says nothing about the next one
            BeginStop(); // before the stop below: a play is now either counted as on its way, or never sent
            if (_deviceMayMove && _httpClient is { } oldDevice)
            {
                _movingKeys[old] = true;
                _connectionKey = key; // first: the stop below starts at once and ends when the old key is back
                _ = KeepStoppingAsync(oldDevice, () => _connectionKey != old, oldKey: old, CancellationToken.None, _playsInFlight);
                _httpClient = null;
            }
            CountLostMove(); // nobody knows where the other device is
            _playsInFlight = new int[1];
            _deviceMayMove = false;
            _lastStopFailed = false;
            _reconnectsForStop = 0;
            // Back to a device that never got its stop: a connect sends it, and a failed connect keeps trying.
            if (_movingKeys.ContainsKey(key))
            {
                _deviceMayMove = _lastStopFailed = true;
                _protocol = HandyProtocol.HSSP; // the only mode that goes on without the app; in HDSP no stop would be sent
            }
        }
        _connectionKey = key;
        PauseReconnect(); // it would keep retrying on the client disposed below
        _httpClient?.Dispose();
        var handler = _handlerFactory?.Invoke() ?? new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(5)
        };
        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri("https://www.handyfeeling.com/api/handy/v2/"),
            Timeout = TimeSpan.FromSeconds(10),
            DefaultRequestVersion = new Version(2, 0),
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        _httpClient.DefaultRequestHeaders.Add("X-Connection-Key", key);
    }

    /// <summary>Why the last connect failed.</summary>
    public HandyConnectProblem ConnectProblem { get; private set; }

    private static HandyConnectProblem ProblemOf(Exception ex) => ex switch
    {
        HandyApiException { IsDeviceOffline: true } => HandyConnectProblem.DeviceOffline,
        HandyApiException { Status: null } => HandyConnectProblem.ServerProblem,
        HandyApiException { Status: { } status } => ProblemOf(status),
        HttpRequestException { StatusCode: { } status } => ProblemOf(status),
        _ => HandyConnectProblem.NoInternet, // no answer at all, or not in time
    };

    private static HandyConnectProblem ProblemOf(HttpStatusCode status) => status switch
    {
        HttpStatusCode.TooManyRequests => HandyConnectProblem.TooManyRequests,
        >= HttpStatusCode.InternalServerError => HandyConnectProblem.ServerProblem,
        _ => HandyConnectProblem.DeviceOffline, // such as a key that the server does not know
    };

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        ConnectProblem = HandyConnectProblem.None;
        if (_httpClient == null || string.IsNullOrEmpty(_connectionKey))
            throw new InvalidOperationException("Connection key not set");

        PauseReconnect();
        CancelLateStop();
        var disconnects = Volatile.Read(ref _disconnects);
        SetConnectionState(DeviceConnectionState.Connecting);
        if (_nextProtocol != _protocol)
        {
            if (_hsspPlaying || _deviceMayMove)
            {
                // Still in the old mode: after the change no stop would be sent for a script that goes on.
                await StopPlaybackAsync(ct);
                if (_deviceMayMove)
                {
                    ConnectProblem = HandyConnectProblem.NoInternet;
                    FailConnect(disconnects);
                    return false;
                }
            }
            _protocol = _nextProtocol;
        }

        try
        {
            var result = await RetryAsync(async () =>
                await _httpClient.GetFromJsonAsync<HandyConnectedResponse>("connected", HandyApiJson.Options, ct), ct);

            if (result?.Connected != true)
            {
                ConnectProblem = HandyConnectProblem.DeviceOffline;
                FailConnect(disconnects);
                return false;
            }

            // Fetch device info and sync server time in parallel — these are independent
            var infoTask = FetchDeviceInfoAsync(ct);
            var syncTask = _timeSync.SyncAsync(_httpClient, rounds: 15, ct: ct);
            await Task.WhenAll(infoTask, syncTask);

            if (!_timeSync.IsSynced)
            {
                _logger.LogWarning("Initial server time sync failed — retrying once");
                await _timeSync.SyncAsync(_httpClient, rounds: 15, ct: ct);
            }

            if (!_timeSync.IsSynced)
            {
                if (_protocol == HandyProtocol.HSSP)
                {
                    _logger.LogError("Connect aborted: server time sync failed in HSSP mode");
                    ConnectProblem = HandyConnectProblem.ServerProblem;
                    FailConnect(disconnects);
                    return false;
                }
                _logger.LogWarning("Connected in HDSP mode without server time sync");
            }

            // Set device mode and slide range in parallel
            var mode = _protocol == HandyProtocol.HDSP ? HandyDeviceModes.HDSP : HandyDeviceModes.HSSP;
            var modeTask = SetModeAsync(_httpClient, mode, ct);
            var slideTask = ResetSlideRangeAsync(ct);
            await Task.WhenAll(modeTask, slideTask);
            _logger.LogInformation("Device mode set to {Mode} ({Protocol})", mode, _protocol);

            if (_protocol == HandyProtocol.HDSP)
                ResetHdspTrace();

            _consecutiveFailures = 0;
            _reconnectPaused = false;
            ForgetHsspScript();
            if (!EndConnect(DeviceConnectionState.Connected, disconnects)) return false;
            _logger.LogInformation("Connected to Handy device ({Protocol} mode)", _protocol);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to Handy");
            ConnectProblem = ProblemOf(ex);
            FailConnect(disconnects);
            return false;
        }
    }

    /// <summary>
    /// The connect failed. A reconnect that it interrupted goes on, and so does one for a stop that did not arrive.
    /// </summary>
    private void FailConnect(int disconnects)
    {
        if (!EndConnect(DeviceConnectionState.Error, disconnects)) return;
        // IsStopMissing: also a stop that went out before its play, and that nothing else sends again.
        if (_reconnectPaused || (_deviceMayMove && _lastStopFailed) || IsStopMissing) TryAutoReconnect(alsoAfterError: true);
    }

    private int _disconnects;

    /// <summary>A disconnect that finished during the connect wins.</summary>
    private bool EndConnect(DeviceConnectionState state, int disconnects)
    {
        lock (_connectionLock)
        {
            if (_disconnects != disconnects) return false;
            ConnectionState = state;
        }
        ConnectionStateChanged?.Invoke(this, state);
        return true;
    }

    public async Task DisconnectAsync()
    {
        CancelReconnect();
        CancelMotion();
        _consecutiveFailures = 0;

        try
        {
            if (ConnectionState == DeviceConnectionState.Connected || _deviceMayMove || IsStrokeRunning)
            {
                await StopPlaybackAsync();
                // A running HDSP stroke only ends with a mode switch. The next connect sets the right mode again.
                if (_protocol == HandyProtocol.HDSP && _httpClient is { } client)
                    await SetModeAsync(client, HandyDeviceModes.HSSP, CancellationToken.None, attempts: 1);
            }
            else
                BeginStop();
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Error stopping playback during disconnect"); }
        DeviceInfo = null;
        DeviceStatus = null;
        DeviceSlide = null;
        lock (_connectionLock)
        {
            CancelReconnect(); // a stop that failed just now may have started one
            _disconnects++;
            ConnectionState = DeviceConnectionState.Disconnected;
        }
        ConnectionStateChanged?.Invoke(this, DeviceConnectionState.Disconnected);
        StartLateStop();
    }

    public async Task SetupScriptAsync(FunscriptDocument script, CancellationToken ct = default)
    {
        if (_httpClient == null) throw new InvalidOperationException("Not connected");

        _logger.LogInformation("SetupScriptAsync called: protocol={Protocol}, actions={Count}",
            _protocol, script.Actions.Count);

        if (_protocol == HandyProtocol.HDSP)
        {
            // HDSP doesn't need script upload — streaming tick engine handles it
            _logger.LogInformation("HDSP mode: script setup skipped (tick engine will stream positions)");
            return;
        }

        // HSSP: upload script to hosting service
        var tempPath = Path.Combine(Path.GetTempPath(), $"handy_script_{Guid.NewGuid()}.csv");
        try
        {
            // CSV format matching official Handy SDK: header comment + at,pos per line
            var csv = "#Created by HandyPlaylistPlayer\n"
                + string.Join('\n', script.Actions.Select(a => $"{a.At},{a.Pos}"));
            await File.WriteAllTextAsync(tempPath, csv, ct);
            _logger.LogInformation("HSSP: wrote temp script ({Bytes} bytes, {Lines} actions) to {Path}",
                csv.Length, script.Actions.Count, tempPath);

            for (var fresh = false; ; fresh = true)
            {
                var (url, sha256) = await _hostingService.UploadScriptAsync(tempPath, fresh, ct);
                _lastHsspUrl = url;
                _lastHsspSha256 = sha256;
                _logger.LogInformation("HSSP: script uploaded to hosting: sha256={Sha256}", sha256);

                // Set mode to HSSP and run setup under the mode lock so it cannot interleave with SendPositionAsync
                await _hsspModeLock.WaitAsync(ct);
                try
                {
                    await SetModeAsync(_httpClient, HandyDeviceModes.HSSP, ct);
                    _logger.LogInformation("HSSP: device mode set to {Mode}", HandyDeviceModes.HSSP);

                    // Setup HSSP
                    await RetryAsync(async () =>
                        await _httpClient.PutAsJsonAsync("hssp/setup",
                            new HandyHsspSetupRequest { Url = url, Sha256 = sha256 }, HandyApiJson.Options, ct), ct);
                }
                catch (HandyApiException ex) when (ex.IsRefused && !fresh && sha256 != _uploadedAgainSha256)
                {
                    // The saved address can be gone from the server: upload the script again.
                    _logger.LogWarning(ex, "HSSP: the device refused the script; uploading it again");
                    continue;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // That did not help: the next attempts would only send the same file again and again.
                    if (fresh && ex is HandyApiException { IsRefused: true }) _uploadedAgainSha256 = sha256;
                    OnHsspSendFailed(ex); // the device is out of reach; a failed upload says nothing about the device
                    throw;
                }
                finally
                {
                    _hsspModeLock.Release();
                }

                _uploadedAgainSha256 = null;
                ClearRefusals(); // the device took a script: earlier refusals say nothing anymore
                _logger.LogInformation("HSSP script setup complete");
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HSSP script setup FAILED");
            throw;
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    public async Task PreUploadScriptAsync(FunscriptDocument script, CancellationToken ct = default)
    {
        if (_protocol == HandyProtocol.HDSP) return; // HDSP doesn't need script upload

        // Pre-upload to hosting service only — doesn't configure device mode or HSSP setup.
        // This warms the hosting cache so SetupScriptAsync is faster on the next LoadAsync.
        var tempPath = Path.Combine(Path.GetTempPath(), $"handy_preload_{Guid.NewGuid()}.csv");
        try
        {
            var csv = "#Created by HandyPlaylistPlayer\n"
                + string.Join('\n', script.Actions.Select(a => $"{a.At},{a.Pos}"));
            await File.WriteAllTextAsync(tempPath, csv, ct);
            await _hostingService.UploadScriptAsync(tempPath, ct: ct);
            _logger.LogInformation("Pre-uploaded script ({Count} actions) to hosting service", script.Actions.Count);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    // HSSP resync state (ScriptPlayer approach)
    // All 64-bit fields use Interlocked for atomic read/write across threads.
    private long _hsspLastKnownTimeMs;
    private long _hsspLastUpdateTicks;
    private long _hsspLastResyncTicks;
    private long _hsspRetryAtTicks;
    private long _hsspNewOffsetAtTicks; // when a new offset must be sent; 0 = nothing to send
    private double _hsspSentRate = 1.0;
    private int _hsspResyncFailures;
    private volatile bool _hsspPlaying;
    private const long HsspMaxDriftMs = 500;
    private const long HsspResyncIntervalMs = 10_000;
    private volatile bool _lastStopFailed;
    private volatile bool _deviceMayMove; // a play was sent and no stop has arrived since

    private int[] _playsInFlight = new int[1]; // of this connection key: a play for another device says nothing here

    /// <summary>The last stop did not arrive, or a play is still on its way, so the device can still move.</summary>
    public bool IsStopMissing
    {
        get { lock (_hsspStateLock) return _deviceMayMove && !_hsspWanted; }
    }

    /// <summary>As far as the app knows, also on the way down after a pause.</summary>
    public bool IsDeviceMoving => IsStopMissing || Volatile.Read(ref _hsspMovesPending) > 0
        || (_protocol == HandyProtocol.HDSP && IsStrokeRunning);
    private int _hsspMovesPending; // direct moves with HSSP, from the first switch of the mode until they are done
    private volatile int _reconnectsForStop; // slows down when the server keeps refusing only the stop
    private const int StopAttempts = 3;
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(4); // per attempt; a stalled stop or mode switch is sent again

    // Every start and stop takes a new epoch. A play command still in flight when a stop arrives sees the
    // newer epoch and cancels itself out, so the device can never keep running after pause or stop.
    private readonly Lock _hsspStateLock = new();
    private int _hsspEpoch;
    private bool _hsspWanted;

    private const int RefusalsForMessage = 2; // one can be a glitch
    private int _hsspRefusals;

    /// <summary>
    /// The device refuses to go on with its script, for example after a restart or its mode button. No reconnect: that
    /// can move a device which the user stopped with that button.
    /// </summary>
    public bool IsScriptRefused => Volatile.Read(ref _hsspRefusals) >= RefusalsForMessage;

    /// <summary><see cref="IsScriptRefused"/> changed.</summary>
    public event Action? ScriptRefusedChanged;

    private void CountRefusal()
    {
        if (Interlocked.Increment(ref _hsspRefusals) == RefusalsForMessage) ScriptRefusedChanged?.Invoke();
    }

    private void ClearRefusals()
    {
        if (Interlocked.Exchange(ref _hsspRefusals, 0) >= RefusalsForMessage) ScriptRefusedChanged?.Invoke();
    }

    private int BeginStart()
    {
        ClearRefusals();
        Interlocked.Exchange(ref _hsspRetryAtTicks, 0);
        _hsspResyncFailures = 0;
        lock (_hsspStateLock) { _hsspWanted = true; return ++_hsspEpoch; }
    }

    private int BeginStop()
    {
        ClearRefusals();
        lock (_hsspStateLock) { _hsspWanted = false; _hsspPlaying = false; return ++_hsspEpoch; }
    }

    private bool IsCurrent(int epoch)
    {
        lock (_hsspStateLock) return epoch == _hsspEpoch;
    }

    /// <summary>At most 3 seconds: on a bad network the start of the device must not wait for five timeouts.</summary>
    private async Task MeasureClockAsync(HttpClient client, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(3000);
        await _timeSync.ProbeRttAsync(client, limit.Token);
        if (_timeSync.ClockJumped) _logger.LogWarning("The server time could not be measured in time; the device goes on without it");
    }

    /// <summary>
    /// Sends hssp/play for <paramref name="epoch"/>. When a stop arrived meanwhile, sends hssp/stop again:
    /// the first one may have reached the device before this play did. Call with the mode lock held.
    /// </summary>
    /// <param name="measuredAt">When the video was at <paramref name="positionMs"/>. It goes on during every wait since.</param>
    private async Task SendHsspPlayAsync(HttpClient client, long positionMs, long measuredAt, int epoch, int attempts, CancellationToken ct)
    {
        var (sentPosition, sentAt) = (positionMs, measuredAt);
        ExceptionDispatchInfo? failure = null;
        var key = _connectionKey;
        var sent = false;
        var inFlight = _playsInFlight;
        var rate = _playbackRate;
        try
        {
            if (_timeSync.ClockJumped) await MeasureClockAsync(client, ct); // else the script plays at the wrong time
            await RetryAsync(async () =>
            {
                rate = _playbackRate;
                lock (_hsspStateLock) // a stop comes before this, or it knows about this play
                {
                    if (epoch != _hsspEpoch) throw new SupersededException();
                    if (!sent) inFlight[0]++;
                    _deviceMayMove = sent = true;
                }
                sentAt = System.Diagnostics.Stopwatch.GetTimestamp();
                sentPosition = positionMs + (long)(System.Diagnostics.Stopwatch.GetElapsedTime(measuredAt, sentAt).TotalMilliseconds * rate);
                return await client.PutAsJsonAsync("hssp/play",
                    new HandyHsspPlayRequest
                    {
                        EstimatedServerTime = _timeSync.GetEstimatedServerTime(),
                        StartTime = sentPosition,
                        Loop = false,
                        PlaybackRate = rate
                    }, HandyApiJson.Options, ct);
            }, ct, attempts);
        }
        catch (SupersededException) { }
        catch (Exception ex)
        {
            // The device may still handle a play that timed out here, so the check below runs in this case too.
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        // It stays "on its way" until its own stop has arrived too: an older stop must not say that all is still.
        using var done = new PlayDone(() => { if (sent) lock (_hsspStateLock) inFlight[0]--; });
        bool stopAgain;
        lock (_hsspStateLock)
        {
            if (epoch == _hsspEpoch)
            {
                failure?.Throw();
                _hsspPlaying = true;
                Volatile.Write(ref _hsspSentRate, rate);
                // From the moment of sending: with that of the answer, a slow connection looked like a device that is behind.
                Interlocked.Exchange(ref _hsspLastKnownTimeMs, sentPosition);
                Interlocked.Exchange(ref _hsspLastUpdateTicks, sentAt);
                Interlocked.Exchange(ref _hsspLastResyncTicks, sentAt);
                ClearRefusals();
                return;
            }
            stopAgain = !_hsspWanted;
        }

        if (stopAgain && sent && _connectionKey == key)
        {
            _logger.LogInformation("HSSP play was overtaken by a stop — stopping again");
            _deviceMayMove = true; // whatever that stop said: this play can have arrived after it
            await SendHsspStopAsync(client, () => { lock (_hsspStateLock) return !_hsspWanted; }, CancellationToken.None, ofPlay: true);
        }
        failure?.Throw();
    }

    private readonly struct PlayDone(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    /// <summary>
    /// Sends hssp/stop. A lost stop leaves the device moving, so network failures are retried
    /// for as long as <paramref name="stillWanted"/> holds.
    /// </summary>
    private async Task SendHsspStopAsync(HttpClient client, Func<bool> stillWanted, CancellationToken ct,
        int attempts = StopAttempts, bool ofPlay = false)
    {
        for (var attempt = 1; attempt <= attempts && stillWanted(); attempt++)
        {
            var refused = false;
            // The server can handle that play after this stop, so only the stop of the play itself says that all is still.
            var early = !ofPlay && Volatile.Read(ref _playsInFlight[0]) > 0;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(StopTimeout);
                using var response = await client.PutAsync("hssp/stop", null, timeout.Token);
                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                var error = HandyApiException.FromResponse(response, body);
                if (error == null)
                {
                    StopArrived(stillWanted, ofPlay, early);
                    return;
                }
                refused = !error.IsDeviceOffline; // the server answers, so the mode switch can still get through
                _logger.LogWarning("HSSP stop attempt {Attempt}/{Max} failed: {Body}", attempt, attempts, body);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "HSSP stop attempt {Attempt}/{Max} failed", attempt, attempts);
            }
            if (attempt < attempts) await Task.Delay(200 * attempt, ct);
            else
            {
                if (refused && stillWanted() && await StopByModeSwitchAsync(client, ct))
                {
                    StopArrived(stillWanted, ofPlay, early);
                    return;
                }
                _lastStopFailed = true;
                // The device plays the script by itself: reconnect, so that the stop is sent again when it is back.
                if (_deviceMayMove)
                {
                    _reconnectsForStop++;
                    TryAutoReconnect(alsoAfterError: true);
                    StartLateStop();
                }
            }
        }
    }

    /// <param name="ofPlay">The stop that a play sends itself, after its answer.</param>
    /// <param name="early">Sent while a play was still on its way.</param>
    private void StopArrived(Func<bool> stillWanted, bool ofPlay = false, bool early = false)
    {
        _lastStopFailed = false;
        // Not when a newer play is on its way, or an older one that the server can still handle after this stop:
        // that one is stopped again when its answer comes.
        lock (_hsspStateLock)
            if (!early && stillWanted() && _playsInFlight[0] == (ofPlay ? 1 : 0)) _deviceMayMove = false;
        if (_connectionKey != null) _movingKeys.TryRemove(_connectionKey, out _);
        _reconnectsForStop = 0;
    }

    /// <summary>The device answers but refuses hssp/stop: leaving the script mode ends the script too.</summary>
    private async Task<bool> StopByModeSwitchAsync(HttpClient client, CancellationToken ct)
    {
        try { await SetModeAsync(client, HandyDeviceModes.HDSP, ct, attempts: 1); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The device refused hssp/stop and the mode switch");
            return false;
        }
        try { await SetModeAsync(client, HandyDeviceModes.HSSP, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { _logger.LogWarning(ex, "Mode not restored; the next script setup does it"); }
        return true;
    }

    // ── A stop that did not arrive before a disconnect or another key ──
    internal TimeSpan LateStopDelay { get; set; } = TimeSpan.FromSeconds(5);
    private const int LateStopTries = 120; // 10 minutes
    private CancellationTokenSource? _lateStopCts;
    private readonly ConcurrentDictionary<string, bool> _movingKeys = new(); // the devices of these keys did not get their last stop

    private void CancelLateStop() => Interlocked.Exchange(ref _lateStopCts, null)?.Cancel();

    /// <summary>After a disconnect no reconnect runs, so the stop itself is tried again until the device takes it.</summary>
    private void StartLateStop()
    {
        if (ConnectionState != DeviceConnectionState.Disconnected || !_deviceMayMove || _httpClient is not { } client) return;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _lateStopCts, cts)?.Cancel();
        _ = KeepStoppingAsync(client, () => _deviceMayMove, oldKey: null, cts.Token);
    }

    /// <param name="oldPlays">The plays of the old device that have no answer yet: the server can take one after a stop.</param>
    private async Task KeepStoppingAsync(HttpClient client, Func<bool> needed, string? oldKey, CancellationToken ct,
        int[]? oldPlays = null)
    {
        try
        {
            for (var i = 0; i < LateStopTries; i++)
            {
                if (i > 0 || oldKey == null) await Task.Delay(LateStopDelay, ct); // another key: nothing was tried yet
                if (!needed()) return;
                try
                {
                    var early = oldPlays != null && Volatile.Read(ref oldPlays[0]) > 0;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(StopTimeout);
                    using var response = await client.PutAsync("hssp/stop", null, timeout.Token);
                    var error = HandyApiException.FromResponse(response, await response.Content.ReadAsStringAsync(timeout.Token));
                    // A device that answers and refuses: leaving the script mode ends the script too.
                    if (error != null && (error.IsDeviceOffline || !needed() || !await StopByModeSwitchAsync(client, ct))) continue;
                    _logger.LogInformation("The late HSSP stop arrived");
                    if (early) continue; // and once more after the answer of that play
                    if (oldKey != null) _movingKeys.TryRemove(oldKey, out _);
                    else if (!ct.IsCancellationRequested) StopArrived(() => true);
                    return;
                }
                catch (Exception ex) when (ex is not ObjectDisposedException && !ct.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Late HSSP stop failed");
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException) { }
        finally
        {
            if (oldKey != null) client.Dispose();
        }
    }

    /// <summary>Where the device should be now: it advances at the playback rate, not at wall-clock speed.</summary>
    private long EstimateHsspPositionMs()
    {
        var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - Interlocked.Read(ref _hsspLastUpdateTicks))
            * 1000 / System.Diagnostics.Stopwatch.Frequency;
        return Interlocked.Read(ref _hsspLastKnownTimeMs) + (long)(elapsedMs * _playbackRate);
    }

    public Task StartPlaybackAsync(long startTimeMs, CancellationToken ct = default) =>
        StartPlaybackAsync(startTimeMs, onlyWhilePlaying: false, ct);

    /// <param name="onlyWhilePlaying">For a new speed: a stop that came just before wins.</param>
    private async Task StartPlaybackAsync(long startTimeMs, bool onlyWhilePlaying, CancellationToken ct)
    {
        var measuredAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var client = _httpClient ?? throw new InvalidOperationException("Not connected");

        _logger.LogInformation("StartPlaybackAsync called: protocol={Protocol}, startTime={StartTime}ms",
            _protocol, startTimeMs);

        if (_protocol == HandyProtocol.HDSP)
        {
            _logger.LogDebug("HDSP mode: StartPlaybackAsync is no-op (tick engine handles streaming)");
            return;
        }

        int epoch;
        lock (_hsspStateLock)
        {
            if (onlyWhilePlaying && !_hsspPlaying) return;
            epoch = BeginStart();
        }

        // The rest does not need the UI thread, which waits for the device while the app closes: this play must still
        // get its answer then, and the stop that belongs to it.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        // HSSP: wait for any in-flight mode-switch restore, then send play with fresh server time.
        await _hsspModeLock.WaitAsync(ct);
        try
        {
            await SendHsspPlayAsync(client, startTimeMs, measuredAt, epoch, attempts: 3, ct);
        }
        catch (HandyApiException ex) when (ex.IsDeviceOffline)
        {
            TryAutoReconnect();
            throw;
        }
        finally
        {
            _hsspModeLock.Release();
        }

        _logger.LogInformation("HSSP playback {Result} at {Position}ms", _hsspPlaying ? "started" : "cancelled", startTimeMs);
    }

    public async Task StopPlaybackAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("StopPlaybackAsync called: protocol={Protocol}, wasPlaying={WasPlaying}",
            _protocol, _hsspPlaying);

        var epoch = BeginStop();
        var client = _httpClient;
        if (_protocol == HandyProtocol.HDSP) Interlocked.Increment(ref _hdspSendCount); // a move that failed is not sent again now
        if (client == null || _protocol == HandyProtocol.HDSP)
            return; // HDSP: tick engine simply stops sending positions
        if (ConnectionState == DeviceConnectionState.Disconnected && !_deviceMayMove) return;

        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); // as in StartPlaybackAsync
        await SendHsspStopAsync(client, () => IsCurrent(epoch), ct);
        _logger.LogInformation("HSSP playback stopped");
    }

    /// <summary>
    /// HSSP periodic resync — called on every media position update.
    /// Detects drift between estimated device time and actual media time.
    /// Hard resync (stop+play) if drift > 500ms, soft resync every 10s.
    /// Based on ScriptPlayer's Resync/ResyncNow approach.
    /// </summary>
    public async Task ResyncAsync(long mediaTimeMs, CancellationToken ct = default)
    {
        var client = _httpClient;
        if (_protocol != HandyProtocol.HSSP || !_hsspPlaying || client == null)
            return;
        if (System.Diagnostics.Stopwatch.GetTimestamp() < Interlocked.Read(ref _hsspRetryAtTicks))
            return;
        // One resync at a time, and never while a start or mode switch is in progress.
        if (!await _hsspModeLock.WaitAsync(0, ct))
            return;

        try
        {
            int epoch;
            lock (_hsspStateLock)
            {
                if (!_hsspPlaying) return;
                epoch = _hsspEpoch;
            }

            var drift = Math.Abs(EstimateHsspPositionMs() - mediaTimeMs);
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            // The slider can still move. The estimate stays as it is, so the whole change is seen as drift afterwards.
            var newOffsetAt = Interlocked.Read(ref _hsspNewOffsetAtTicks);
            if (now < newOffsetAt) return;
            // A speed chosen while the play command was on its way did not reach the device.
            var otherRate = Volatile.Read(ref _hsspSentRate) != _playbackRate;
            var sinceLastResyncMs = (now - Interlocked.Read(ref _hsspLastResyncTicks)) * 1000
                / System.Diagnostics.Stopwatch.Frequency;
            var soft = drift <= HsspMaxDriftMs && !otherRate && (sinceLastResyncMs > HsspResyncIntervalMs || newOffsetAt != 0);
            if (soft && _timeSync.ClockJumped)
            {
                await MeasureClockAsync(client, ct); // else the script goes to the wrong time
                if (_timeSync.ClockJumped)
                {
                    // Nothing came back: do not ask again at every position, and notice a connection that is gone.
                    Interlocked.Exchange(ref _hsspRetryAtTicks,
                        System.Diagnostics.Stopwatch.GetTimestamp() + 2 * System.Diagnostics.Stopwatch.Frequency);
                    OnSendFailed();
                }
                return; // the position is too old now; the next one comes soon
            }
            // Only what the device was told counts as known: small delays of the video add up until they are corrected.
            if (drift > HsspMaxDriftMs || otherRate)
                await HardResyncAsync(client, mediaTimeMs, now, drift, epoch, ct);
            else if (!soft || !await SoftResyncAsync(client, mediaTimeMs, now, drift, ct)) return;
            if (newOffsetAt != 0) Interlocked.CompareExchange(ref _hsspNewOffsetAtTicks, 0, newOffsetAt); // a newer one stays
        }
        finally
        {
            _hsspModeLock.Release();
        }
    }

    /// <summary>Stop + play at the current media position.</summary>
    private async Task HardResyncAsync(HttpClient client, long mediaTimeMs, long measuredAt, long drift, int epoch, CancellationToken ct)
    {
        _logger.LogWarning("HSSP hard resync: drift={Drift}ms (max {Max}ms), rate {Rate}, restarting at {Time}ms",
            drift, HsspMaxDriftMs, _playbackRate, mediaTimeMs);
        try
        {
            using (var stop = await client.PutAsync("hssp/stop", null, ct))
            {
                var error = HandyApiException.FromResponse(stop, await stop.Content.ReadAsStringAsync(ct));
                if (error is { IsDeviceOffline: true }) throw error;
            }
            await SendHsspPlayAsync(client, mediaTimeMs, measuredAt, epoch, attempts: 1, ct);
            _hsspResyncFailures = 0;
            _consecutiveFailures = 0;
            _logger.LogInformation("HSSP hard resync completed at {Time}ms", mediaTimeMs);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "HSSP hard resync FAILED at {Time}ms", mediaTimeMs);
            OnHsspSendFailed(ex);
            // Backdate the last update so the next position update still sees the drift and retries.
            var frequency = System.Diagnostics.Stopwatch.Frequency;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _hsspLastUpdateTicks, now - frequency * 5);
            Interlocked.Exchange(ref _hsspLastKnownTimeMs, mediaTimeMs); // from the old position the drift can seem small by chance
            // Retry the first failure at once, then back off (1s, 2s, 4s) to stay clear of the rate limit.
            var failures = ++_hsspResyncFailures;
            if (failures > 1)
                Interlocked.Exchange(ref _hsspRetryAtTicks, now + (frequency << Math.Min(failures - 2, 2)));
        }
    }

    public void ResyncSoon()
    {
        // Half a second after the last change, so that dragging the offset slider does not flood the server.
        Interlocked.Exchange(ref _hsspNewOffsetAtTicks,
            System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 2);
    }

    /// <summary>Adjusts the device clock without stopping.</summary>
    private async Task<bool> SoftResyncAsync(HttpClient client, long mediaTimeMs, long measuredAt, long drift, CancellationToken ct)
    {
        var serverTime = _timeSync.GetEstimatedServerTime();
        _logger.LogInformation("HSSP soft resync at {Time}ms (drift={Drift}ms, serverTime={ServerTime})",
            mediaTimeMs, drift, serverTime);
        try
        {
            using var response = await client.PutAsJsonAsync("hssp/synctime",
                new HandyHsspSyncTimeRequest
                {
                    CurrentTime = mediaTimeMs,
                    ServerTime = serverTime,
                    Filter = 1.0
                }, HandyApiJson.Options, ct);
            var error = HandyApiException.FromResponse(response, await response.Content.ReadAsStringAsync(ct));
            if (error != null) throw error;
            _consecutiveFailures = 0;
            ClearRefusals();
            Interlocked.Exchange(ref _hsspLastKnownTimeMs, mediaTimeMs);
            Interlocked.Exchange(ref _hsspLastUpdateTicks, measuredAt);
            Interlocked.Exchange(ref _hsspLastResyncTicks, measuredAt);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "HSSP soft resync FAILED at {Time}ms", mediaTimeMs);
            OnHsspSendFailed(ex);
            // Again soon, but not at every position.
            Interlocked.Exchange(ref _hsspRetryAtTicks, System.Diagnostics.Stopwatch.GetTimestamp() + 2 * System.Diagnostics.Stopwatch.Frequency);
            return false;
        }
    }

    /// <summary>
    /// HSSP sends only a command every 10 seconds, so waiting for three failures would take half a minute. When the
    /// server says the device is gone, reconnect at once; a network failure can be a single lost request.
    /// </summary>
    private void OnHsspSendFailed(Exception ex)
    {
        if (ex is HandyApiException { IsRefused: true }) CountRefusal();
        if (ex is HandyApiException { IsDeviceOffline: true }) TryAutoReconnect();
        else if (ex is not HandyApiException { IsDeviceUnreachable: false }) OnSendFailed();
    }

    /// <summary>A newer start or stop replaced this command. Not retried by RetryAsync.</summary>
    private sealed class SupersededException : OperationCanceledException;

    private volatile int _hdspSendCount;
    private StreamWriter? _hdspTraceWriter;

    public void ResetHdspTrace()
    {
        Interlocked.Exchange(ref _hdspSendCount, 0);
        try { _hdspTraceWriter?.Dispose(); } catch { }
        _hdspTraceWriter = null;
    }

    public Task SendPositionAsync(int position, int durationMs, CancellationToken ct = default)
    {
        if (_httpClient == null)
        {
            CountLostMove();
            return Task.CompletedTask;
        }

        if (_protocol == HandyProtocol.HDSP)
        {
            // No dedup here — tick engine deduplicates by action index.
            // Same-position actions are intentional (vibration patterns).
            FireAndForgetSend(position, durationMs, ct);
            return Task.CompletedTask;
        }

        // The device just failed to take a stop; a movement would only add seconds of waiting before the next video.
        if (_lastStopFailed) return Task.CompletedTask;

        // HSSP mode: switch to HDSP temporarily to send position, then switch back (serialized)
        return SendWithModeSwitchAsync(position, durationMs, ct);
    }

    private long _strokeEndsAt; // of the longest position sent in HDSP: it goes on without a connection, or when the next is refused

    private bool IsStrokeRunning => Environment.TickCount64 < Interlocked.Read(ref _strokeEndsAt);

    // Cancelled by emergency stop and disconnect: aborts position commands that are still under way.
    private CancellationTokenSource _motionCts = new();

    private void CancelMotion() => Interlocked.Exchange(ref _motionCts, new CancellationTokenSource()).Cancel();

    /// <summary>
    /// Sends a direct position in HSSP mode by temporarily switching to HDSP mode 2,
    /// then switches back to HSSP so subsequent play commands work.
    /// Serialized with <see cref="_hsspModeLock"/> so overlapping sends and StartPlaybackAsync cannot race.
    /// </summary>
    private async Task SendWithModeSwitchAsync(int position, int durationMs, CancellationToken ct)
    {
        using var motion = CancellationTokenSource.CreateLinkedTokenSource(ct, Volatile.Read(ref _motionCts).Token);
        var switched = false;
        var restoreAttempts = 1;
        Interlocked.Increment(ref _hsspMovesPending);
        try { await _hsspModeLock.WaitAsync(motion.Token); }
        catch (OperationCanceledException)
        {
            Interlocked.Decrement(ref _hsspMovesPending);
            return;
        }
        try
        {
            var client = _httpClient;
            if (client == null || _protocol != HandyProtocol.HSSP) return;

            try
            {
                _logger.LogInformation("HSSP SendPosition: switching to HDSP mode for pos={Position}% dur={Duration}ms",
                    position, durationMs);
                switched = true;
                await SetModeAsync(client, HandyDeviceModes.HDSP, motion.Token, attempts: 1);
                restoreAttempts = 3;

                using var content = CreatePositionContent(position, durationMs);
                using var response = await client.PutAsync("hdsp/xpt", content, motion.Token);
                var body = await response.Content.ReadAsStringAsync(motion.Token);
                if (HandyApiException.FromResponse(response, body) != null)
                    _logger.LogWarning("HSSP SendPosition xpt failed: HTTP {Status} {Body}", (int)response.StatusCode, body);
                else
                    // Wait for the movement to finish before switching back: a mode switch cancels it.
                    await Task.Delay(durationMs + 200, motion.Token);
            }
            catch (OperationCanceledException) when (motion.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "HSSP SendPosition failed");
            }

            // Always switch back, also after a failure or cancellation: play commands fail in HDSP mode.
            client = _httpClient;
            if (!switched || client == null || _protocol != HandyProtocol.HSSP) return;
            await SetModeAsync(client, HandyDeviceModes.HSSP, CancellationToken.None, restoreAttempts);
            _logger.LogInformation("HSSP SendPosition: restored HSSP mode");

            await ResendHsspSetupAsync(client);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HSSP SendPosition: could not restore HSSP mode");
        }
        finally
        {
            _hsspModeLock.Release();
            Interlocked.Decrement(ref _hsspMovesPending);
        }
    }

    /// <summary>hdsp/xpt body. Handy 2 uses 0.0 (bottom) to 1.0 (top), so funscript 0-100 is divided by 100.</summary>
    private static StringContent CreatePositionContent(int position, int durationMs)
    {
        var pos = Math.Clamp(position / 100.0, 0.0, 1.0);
        var duration = (int)Math.Floor(durationMs + 0.75);
        return new StringContent(string.Create(CultureInfo.InvariantCulture,
            $"{{ \"immediateResponse\": true, \"stopOnTarget\": true, \"duration\": {duration}, \"position\": {pos:F4} }}"),
            Encoding.UTF8, "application/json");
    }

    /// <summary>
    /// Fire-and-forget: sends position via hdsp/xpt and processes the response
    /// in the background so the tick loop is never blocked by network I/O.
    /// A command that fails is sent again as long as no newer one followed: the last one, such as the move
    /// to the bottom at a pause, would never be corrected.
    /// </summary>
    private async void FireAndForgetSend(int position, int durationMs, CancellationToken ct)
    {
        using var motion = CancellationTokenSource.CreateLinkedTokenSource(ct, Volatile.Read(ref _motionCts).Token);
        try
        {
            var count = Interlocked.Increment(ref _hdspSendCount);
            var started = Environment.TickCount64;
            for (var attempt = 1; !await SendHdspPositionAsync(position, durationMs, count, first: attempt == 1, motion.Token); attempt++)
            {
                if (attempt == HdspAttempts || Environment.TickCount64 - started > HdspRetryLimitMs) return;
                await Task.Delay(300 * attempt, motion.Token);
                if (_hdspSendCount != count || ConnectionState != DeviceConnectionState.Connected) return;
            }
        }
        catch (OperationCanceledException) when (motion.IsCancellationRequested) { /* normal cancellation */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HDSP send ended: pos={Position} dur={Duration}", position, durationMs);
        }
    }

    private const int HdspAttempts = 6; // about 5 seconds, the length of the longest stroke: a pause must still end it
    private const int HdspRetryLimitMs = 7000; // later the video is somewhere else
    private static readonly TimeSpan HdspTimeout = TimeSpan.FromSeconds(3); // a lost command must leave time for another

    private const int LateAnswerMs = 1000;
    private int _lostMoves;

    public int LostMoves => Volatile.Read(ref _lostMoves);

    /// <summary>
    /// A move that is refused, late or without an answer. A late one counts twice: when it is late, and when it is answered
    /// at last, because it can have reached the device after a newer one.
    /// </summary>
    private void CountLostMove() => Interlocked.Increment(ref _lostMoves);

    private readonly ConcurrentDictionary<long, Task> _unanswered = new();
    private long _moveNumber; // goes on after a reconnect, unlike the count of the log

    public Task MovesAnsweredAsync() => _unanswered.IsEmpty ? Task.CompletedTask : Task.WhenAll(_unanswered.Values);

    /// <summary>Returns false when the command did not work and may be sent again.</summary>
    private async Task<bool> SendHdspPositionAsync(int position, int durationMs, int count, bool first, CancellationToken ct)
    {
        if (_httpClient is not { } client)
        {
            CountLostMove();
            return true;
        }
        var number = Interlocked.Increment(ref _moveNumber);
        try
        {
            var shouldLog = count <= 10 || count % 100 == 0;
            // Only measure timing when we'll actually log it
            var sw = shouldLog ? System.Diagnostics.Stopwatch.StartNew() : null;

            var endsAt = Environment.TickCount64 + durationMs + 1000; // and the way to the device
            long before;
            while ((before = Interlocked.Read(ref _strokeEndsAt)) < endsAt
                   && Interlocked.CompareExchange(ref _strokeEndsAt, endsAt, before) != before) { }
            using var content = CreatePositionContent(position, durationMs);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HdspTimeout);
            var answer = client.PutAsync("hdsp/xpt", content, timeout.Token);
            _unanswered[number] = answer;
            var isLate = await Task.WhenAny(answer, Task.Delay(LateAnswerMs, CancellationToken.None)) != answer;
            if (isLate) CountLostMove();
            using var response = await answer;
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            var error = HandyApiException.FromResponse(response, body);

            if (isLate || error != null) CountLostMove();
            if (error == null)
            {
                _consecutiveFailures = 0;
                if (shouldLog)
                    _logger.LogInformation("HDSP xpt #{Count}: pos={Position}% dur={Duration}ms ({HttpMs}ms)",
                        count, position, durationMs, sw!.ElapsedMilliseconds);
                return true;
            }

            _logger.LogWarning("HDSP xpt #{Count} HTTP {Status}: {Body}", count, (int)response.StatusCode, body);
            if (!first) return false; // one command counts once
            if (error.IsDeviceUnreachable) OnSendFailed();
            else if (error.IsRefused) OnPositionRefused();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            CountLostMove(); // nobody knows whether it arrived
            return true;
        }
        catch (Exception ex) // includes HTTP timeouts, which surface as OperationCanceledException
        {
            CountLostMove();
            _logger.LogWarning(ex, "HDSP send failed: pos={Position} dur={Duration}", position, durationMs);
            if (first) OnSendFailed();
        }
        finally { _unanswered.TryRemove(number, out _); }
        return false;
    }

    private long _refusedReconnectAllowedAt;

    /// <summary>
    /// The device is in another mode, for example after it was restarted or used by another app. A reconnect sets the
    /// mode again. Not more than once a minute: it does not help when the device refuses for another reason.
    /// </summary>
    private void OnPositionRefused()
    {
        if (Interlocked.Increment(ref _consecutiveFailures) < ReconnectThreshold) return;
        var now = Environment.TickCount64;
        if (now < Interlocked.Read(ref _refusedReconnectAllowedAt)) return;
        Interlocked.Exchange(ref _refusedReconnectAllowedAt, now + 60_000);
        TryAutoReconnect();
    }

    private void OnSendFailed()
    {
        if (Interlocked.Increment(ref _consecutiveFailures) >= ReconnectThreshold
            && ConnectionState == DeviceConnectionState.Connected)
        {
            TryAutoReconnect();
        }
    }

    /// <summary>
    /// Stops all motion. hssp/stop and hamp/stop do not end a running HDSP stroke (up to 5 seconds), but a mode
    /// switch does. All three go out at once and none can block another.
    /// </summary>
    public async Task EmergencyStopAsync()
    {
        var epoch = BeginStop();
        CancelMotion();

        var client = _httpClient;
        if (client == null || (ConnectionState == DeviceConnectionState.Disconnected && !_deviceMayMove && !IsStrokeRunning)) return;

        async Task Attempt(string name, Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) { _logger.LogError(ex, "Emergency stop: {Command} failed", name); }
        }

        await Task.WhenAll(
            // Streaming mode does not use HSSP, so there one attempt is enough: the mode switch stops the stroke.
            Attempt("hssp/stop", () => SendHsspStopAsync(client, () => IsCurrent(epoch), CancellationToken.None,
                attempts: _protocol == HandyProtocol.HSSP ? StopAttempts : 1)),
            Attempt("mode", () => SetModeAsync(client, HandyDeviceModes.HSSP, CancellationToken.None)),
            Attempt("hamp/stop", async () =>
            {
                using var timeout = new CancellationTokenSource(StopTimeout);
                using (await client.PutAsync("hamp/stop", null, timeout.Token)) { }
            }));
        _logger.LogWarning("Emergency stop sent to device");

        if (ConnectionState == DeviceConnectionState.Disconnected && _httpClient != client) return; // the user disconnected meanwhile
        if (_protocol == HandyProtocol.HSSP && !IsCurrent(epoch)) return; // a newer play has loaded its own script
        // Back to streaming mode, still at rest, so the next play works.
        if (_protocol == HandyProtocol.HDSP)
            await Attempt("restore mode", () => SetModeAsync(client, HandyDeviceModes.HDSP, CancellationToken.None));
        else
            await Attempt("restore script", async () =>
            {
                await _hsspModeLock.WaitAsync();
                try { await ResendHsspSetupAsync(client); }
                finally { _hsspModeLock.Release(); }
            });
    }

    /// <summary>
    /// On a new connection the player sets up the script that is current, if any. The one before must not come back
    /// beside a move or an emergency stop: its video can be removed by now.
    /// </summary>
    private void ForgetHsspScript() => _lastHsspUrl = _lastHsspSha256 = null;

    /// <summary>Loads the last script on the device again: a mode switch may clear it. Does not start motion.</summary>
    private async Task ResendHsspSetupAsync(HttpClient client)
    {
        if (_lastHsspUrl == null || _lastHsspSha256 == null) return;
        await RetryAsync(async () => await client.PutAsJsonAsync("hssp/setup",
            new HandyHsspSetupRequest { Url = _lastHsspUrl, Sha256 = _lastHsspSha256 },
            HandyApiJson.Options, CancellationToken.None), CancellationToken.None);
        _logger.LogInformation("HSSP: re-sent hssp/setup after a mode switch");
    }

    // --- Device info endpoints ---

    public async Task FetchDeviceInfoAsync(CancellationToken ct = default)
    {
        if (_httpClient == null) return;

        try
        {
            DeviceInfo = await _httpClient.GetFromJsonAsync<HandyInfoResponse>("info", HandyApiJson.Options, ct);
            _logger.LogInformation("Device: {Model} FW {FwVersion} HW {HwVersion}",
                DeviceInfo?.Model, DeviceInfo?.FwVersion, DeviceInfo?.HwVersion);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to fetch device info"); }

        try
        {
            DeviceStatus = await _httpClient.GetFromJsonAsync<HandyStatusResponse>("status", HandyApiJson.Options, ct);
            _logger.LogInformation("Device status: mode={Mode} state={State}",
                DeviceStatus?.Mode, DeviceStatus?.State);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to fetch device status"); }

        try
        {
            DeviceSlide = await _httpClient.GetFromJsonAsync<HandySlideResponse>("slide", HandyApiJson.Options, ct);
            _logger.LogInformation("Device slide range: {Min}-{Max}",
                DeviceSlide?.Min, DeviceSlide?.Max);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to fetch device slide"); }
    }

    public async Task SetSlideRangeAsync(double min, double max, CancellationToken ct = default)
    {
        if (_httpClient == null) return;

        await RetryAsync(async () =>
            await _httpClient.PutAsJsonAsync("slide",
                new HandySlideRequest { Min = min, Max = max }, HandyApiJson.Options, ct), ct);

        DeviceSlide = new HandySlideResponse { Min = min, Max = max };
        _logger.LogInformation("Slide range set to {Min}-{Max}", min, max);
    }

    /// <summary>
    /// Only for HDSP: a range that another app narrowed would squeeze the positions that the app sends into a small band.
    /// In HSSP the device plays the script itself, and its range is the only one the user has: the app's does not apply.
    /// A refused reset only narrows the stroke, so it must not fail the whole connection.
    /// </summary>
    private async Task ResetSlideRangeAsync(CancellationToken ct)
    {
        if (_protocol != HandyProtocol.HDSP) return;
        try { await SetSlideRangeAsync(0, 100, ct); }
        catch (HandyApiException ex) { _logger.LogWarning(ex, "Device refused the full slide range"); }
    }

    private Task SetModeAsync(HttpClient client, int mode, CancellationToken ct, int attempts = 3) => RetryAsync(async () =>
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StopTimeout);
        return await client.PutAsJsonAsync("mode", new HandyModeRequest { Mode = mode }, HandyApiJson.Options, timeout.Token);
    }, ct, attempts);

    /// <summary>
    /// Auto-reconnect with exponential backoff when consecutive send failures exceed threshold.
    /// Video continues playing — device just stops moving until reconnection succeeds.
    /// </summary>
    private void TryAutoReconnect(bool alsoAfterError = false)
    {
        var cts = new CancellationTokenSource();
        lock (_connectionLock) // a disconnect either comes first, and nothing starts, or ends this reconnect
        {
            if (ConnectionState != DeviceConnectionState.Connected
                && !(alsoAfterError && ConnectionState == DeviceConnectionState.Error)) return;
            if (Interlocked.CompareExchange(ref _reconnectCts, cts, null) != null) return; // already busy
        }
        _ = AutoReconnectLoopAsync(cts);
    }

    private async Task AutoReconnectLoopAsync(CancellationTokenSource cts)
    {
        var ct = cts.Token;
        // A disconnect or a new connect takes the loop out of service: from then on it changes nothing.
        bool Stopped() => ct.IsCancellationRequested || !ReferenceEquals(Volatile.Read(ref _reconnectCts), cts)
            || ConnectionState == DeviceConnectionState.Disconnected;
        bool Show(DeviceConnectionState state)
        {
            lock (_connectionLock)
            {
                if (Stopped()) return false;
                ConnectionState = state;
            }
            ConnectionStateChanged?.Invoke(this, state);
            return true;
        }
        try
        {
            // The coordinator starts the device again after it has set up the script; no resync before that.
            lock (_hsspStateLock) _hsspPlaying = false;
            if (!Show(DeviceConnectionState.Connecting)) return;
            _logger.LogWarning("Auto-reconnect triggered after {Failures} consecutive failures", _consecutiveFailures);

            for (var attempt = 1; ; attempt++)
            {
                var step = Math.Min(attempt - 1 + _reconnectsForStop, 5);
                await Task.Delay(attempt > MaxReconnectAttempts ? SlowReconnectDelayMs : Math.Min(1000 << step, 8000), ct);
                if (Stopped()) return;

                try
                {
                    var client = _httpClient;
                    if (client == null || string.IsNullOrEmpty(_connectionKey)) return;

                    var result = await client.GetFromJsonAsync<HandyConnectedResponse>("connected", HandyApiJson.Options, ct);
                    if (result?.Connected == true)
                    {
                        // First the stop that got lost: it must not wait for anything below that can fail.
                        bool StopWanted() { lock (_hsspStateLock) return !_hsspWanted; }
                        if (_protocol == HandyProtocol.HSSP && _deviceMayMove && StopWanted())
                            await SendHsspStopAsync(client, StopWanted, ct, attempts: 1);
                        // Re-sync time (fewer rounds for reconnect) and restore mode + slide in parallel
                        await _timeSync.SyncAsync(client, rounds: 10, ct: ct);
                        // Without the server time the device would play its script at the wrong moment.
                        if (_protocol == HandyProtocol.HSSP && !_timeSync.IsSynced)
                            throw new InvalidOperationException("The server time is not known");
                        var mode = _protocol == HandyProtocol.HDSP ? HandyDeviceModes.HDSP : HandyDeviceModes.HSSP;
                        await Task.WhenAll(SetModeAsync(client, mode, ct), ResetSlideRangeAsync(ct));
                        if (_protocol == HandyProtocol.HDSP) ResetHdspTrace();
                        ForgetHsspScript();
                        lock (_connectionLock) // a disconnect either stops this loop or comes after it
                        {
                            if (Stopped()) return;
                            // Out of service before the event: its handlers may need a new reconnect.
                            Interlocked.CompareExchange(ref _reconnectCts, null, cts);
                            _consecutiveFailures = 0;
                            ConnectionState = DeviceConnectionState.Connected;
                        }
                        _logger.LogInformation("Auto-reconnect successful on attempt {Attempt}", attempt);
                        ConnectionStateChanged?.Invoke(this, DeviceConnectionState.Connected);
                        return;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) // includes HTTP timeouts
                {
                    _logger.LogDebug(ex, "Auto-reconnect attempt {Attempt} failed", attempt);
                }

                if (attempt == MaxReconnectAttempts && Show(DeviceConnectionState.Error))
                {
                    _logger.LogError("Auto-reconnect failed after {Max} attempts; trying every {Delay} s from now on",
                        MaxReconnectAttempts, SlowReconnectDelayMs / 1000);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Auto-reconnect stopped");
        }
        finally
        {
            Interlocked.CompareExchange(ref _reconnectCts, null, cts);
            // Not disposed: CancelReconnect can still hold it, and it has no timer or handle to free.
        }
    }

    private void CancelReconnect()
    {
        _reconnectPaused = false;
        Interlocked.Exchange(ref _reconnectCts, null)?.Cancel();
    }

    /// <summary>For a new connect: when that fails, the reconnect goes on.</summary>
    private void PauseReconnect()
    {
        if (Interlocked.Exchange(ref _reconnectCts, null) is not { } running) return;
        running.Cancel();
        _reconnectPaused = true;
    }

    private readonly Lock _connectionLock = new();
    private volatile bool _reconnectPaused;

    public void Dispose()
    {
        CancelReconnect();
        CancelLateStop();
        try { _hdspTraceWriter?.Dispose(); } catch { }
        _hdspTraceWriter = null;
        _httpClient?.Dispose();
        _httpClient = null;
    }

    private void SetConnectionState(DeviceConnectionState state)
    {
        ConnectionState = state;
        ConnectionStateChanged?.Invoke(this, state);
    }

    private static async Task<T?> RetryAsync<T>(Func<Task<T?>> action, CancellationToken ct, int maxAttempts = 3)
    {
        Exception? lastException = null;
        for (int i = 0; i < maxAttempts; i++)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return await action();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // not a timeout
            catch (Exception ex) when (i < maxAttempts - 1)
            {
                lastException = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, i)), ct);
            }
        }
        throw lastException ?? new InvalidOperationException("Retry exhausted");
    }

    private async Task RetryAsync(Func<Task<HttpResponseMessage>> action, CancellationToken ct, int maxAttempts = 3)
    {
        Exception? lastException = null;
        for (int i = 0; i < maxAttempts; i++)
        {
            HttpResponseMessage? response = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                response = await action();
                var body = await response.Content.ReadAsStringAsync(ct);
                var error = HandyApiException.FromResponse(response, body);
                if (error != null)
                {
                    _logger.LogWarning("Handy API HTTP {StatusCode} (attempt {Attempt}/{Max}): {Body}",
                        (int)response.StatusCode, i + 1, maxAttempts, body);
                    throw error;
                }
                _logger.LogDebug("Handy API HTTP {StatusCode}: {Body}", (int)response.StatusCode, body);
                return;
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested || ex is SupersededException) { throw; }
            catch (Exception ex) when (i < maxAttempts - 1) // includes HTTP timeouts
            {
                lastException = ex;
                var delayMs = (int)(500 * Math.Pow(2, i));
                _logger.LogWarning(ex, "Handy API attempt {Attempt}/{Max} failed, retrying in {Delay}ms",
                    i + 1, maxAttempts, delayMs);
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct);
            }
            finally
            {
                response?.Dispose();
            }
        }
        throw lastException ?? new InvalidOperationException("Retry exhausted");
    }
}
