using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Core.Runtime;

public class StreamingTickEngine : IDisposable
{
    private readonly IMediaPlayer _mediaPlayer;
    private readonly IDeviceBackend _device;
    private readonly FunscriptDocument _script;
    private readonly ScriptTransformPipeline _pipeline;
    private readonly ILogger _logger;
    private CancellationTokenSource? _cts;
    private Task? _tickTask;
    private volatile int _tickRateMs;
    private volatile int _offsetMs;
    private double _playbackRate = 1.0;
    private volatile bool _isRunning;
    private StreamWriter? _traceWriter;
    private readonly StringBuilder _traceSb = new(256);

    public bool IsRunning => _isRunning;

    /// <summary>Where the device is. The owner keeps it from one engine to the next.</summary>
    public DevicePlace Place { get; init; } = new();

    public StreamingTickEngine(
        IMediaPlayer mediaPlayer,
        IDeviceBackend device,
        FunscriptDocument script,
        ScriptTransformPipeline pipeline,
        ILogger logger,
        int tickRateMs = 10)
    {
        _mediaPlayer = mediaPlayer;
        _device = device;
        _script = script;
        _pipeline = pipeline;
        _logger = logger;
        _tickRateMs = tickRateMs;
    }

    public void UpdateOffset(int offsetMs) => _offsetMs = offsetMs;
    public void UpdatePlaybackRate(double rate) => Volatile.Write(ref _playbackRate, Math.Clamp(rate, 0.1, 10));
    public void UpdateTickRate(int tickRateMs) => _tickRateMs = Math.Max(10, tickRateMs);

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_isRunning) return Task.CompletedTask;
        _isRunning = true;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pipeline.Reset();

        // HDSP diagnostics, only on request: set HANDYPLAYER_HDSP_TRACE to a file path (overwrites previous run)
        var tracePath = Environment.GetEnvironmentVariable("HANDYPLAYER_HDSP_TRACE");
        if (!string.IsNullOrEmpty(tracePath)) try
        {
            _traceWriter = new StreamWriter(tracePath, append: false) { AutoFlush = true };
            _traceWriter.WriteLine("tick,wall_ms,vlc_state,vlc_time_ms,media_time_ms,action_idx,target_at,raw_pos,transformed_pos,duration_ms,sent");
            _logger.LogInformation("HDSP trace file: {Path}", tracePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open HDSP trace file");
        }

        _tickTask = Task.Run(() => TickLoopAsync(_cts.Token), _cts.Token);
        _logger.LogInformation("Streaming tick engine started at {Rate}ms, script has {Count} actions",
            _tickRateMs, _script.Actions.Count);
        return Task.CompletedTask;
    }

    /// <summary>A stop and a send do not cross: once a stop is called, every move of this stream is on its way or never sent.</summary>
    private readonly object _sendGate = new();

    /// <summary>
    /// Every move of this stream goes out here: the look and the send are one step for a stop. What is sent is not
    /// cancelled by a pause: nobody would know where the device is. The move to 0 replaces it.
    /// </summary>
    private Task SendUnlessStopped(int position, int durationMs, CancellationToken ct)
    {
        lock (_sendGate)
        {
            ct.ThrowIfCancellationRequested();
            return _device.SendPositionAsync(position, durationMs, CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        Task? ticking;
        lock (_sendGate)
        {
            Stop();
            ticking = _tickTask;
        }

        if (ticking != null)
        {
            try { await ticking.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogWarning(ex, "Tick task error during stop"); }
        }

        CloseTrace();
        _logger.LogInformation("Streaming tick engine stopped");
    }

    public void Stop()
    {
        lock (_sendGate)
        {
            if (!_isRunning) return;
            _cts?.Cancel();
            _isRunning = false;
        }
    }

    private async Task TickLoopAsync(CancellationToken ct)
    {
        var currentTickRate = _tickRateMs;
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(currentTickRate));
        int tickCount = 0;
        var motion = new StreamingMotion(_pipeline, Place);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var actions = _script.Actions;

        // Periodic summary counters (logged every 5 seconds)
        int sendCount = 0, skipStateCount = 0, skipBeforeCount = 0, skipEndCount = 0, skipWaitCount = 0;
        long lastSummaryMs = 0;
        const long SummaryIntervalMs = 5000;
        try
        {
            Place.LoseWhenChanged(_device.LostMoves);
            // With a speed limit a device that can be anywhere goes to 0 first: slow enough from any position.
            if (_pipeline.Settings.SpeedLimit is > 0 && !Place.IsKnown)
            {
                try
                {
                    var ms = Place.RestMs; // it can be on its way there
                    if (ms == 0)
                    {
                        ms = _pipeline.Settings.MoveToBottomMs;
                        await SendUnlessStopped(0, ms, ct);
                        if (ct.IsCancellationRequested) Place.Lose(); // as for every move that a stop broke off
                        else Place.MovesTo(0, ms);
                    }
                    await Task.Delay(ms, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to send the device to its lowest position");
                }
            }

            while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct))
            {
                var wallMs = sw.ElapsedMilliseconds;
                var vlcState = _mediaPlayer.State;
                var vlcTimeMs = _mediaPlayer.PositionMs;

                // Periodic summary log
                if (wallMs - lastSummaryMs >= SummaryIntervalMs)
                {
                    _logger.LogInformation(
                        "Tick engine summary: ticks={Ticks}, sends={Sends}, skipState={SkipState}, skipBefore={SkipBefore}, skipEnd={SkipEnd}, skipWait={SkipWait}, vlcState={State}, vlcTime={VlcTime}ms, currentIdx={Idx}/{Total}",
                        tickCount, sendCount, skipStateCount, skipBeforeCount, skipEndCount, skipWaitCount,
                        vlcState, vlcTimeMs, motion.LastSentIndex, actions.Count);
                    lastSummaryMs = wallMs;
                }

                if (vlcState != PlaybackState.Playing)
                {
                    skipStateCount++;
                    WriteTrace(tickCount, wallMs, vlcState, vlcTimeMs, -1, -1, -1, -1, -1, -1, "skip_state");
                    continue;
                }

                var mediaTimeMs = vlcTimeMs + _offsetMs;
                Place.LoseWhenChanged(_device.LostMoves);
                var move = motion.Plan(mediaTimeMs, CollectionsMarshal.AsSpan(actions), Volatile.Read(ref _playbackRate));
                var decision = motion.Decision;

                switch (decision.Outcome)
                {
                    case TickOutcome.SkipBefore:
                        skipBeforeCount++;
                        tickCount++;
                        continue;
                    case TickOutcome.SkipEnd:
                        skipEndCount++;
                        WriteTrace(tickCount, wallMs, vlcState, vlcTimeMs, mediaTimeMs, -1, -1, -1, -1, -1, "skip_end");
                        tickCount++;
                        continue;
                    case TickOutcome.SkipWait:
                        skipWaitCount++;
                        tickCount++;
                        continue;
                }

                if (decision.Resynced)
                    _logger.LogDebug("Tick engine: resync to keyframe {Index} at media time {Time}ms (last sent {Last})",
                        decision.Index, mediaTimeMs, motion.LastSentIndex);

                var targetAction = actions[decision.Index];
                var (transformedPos, durationMs) = move!.Value;

                string sendResult;
                try
                {
                    // A tick can wait long for the video engine: after a stop it must not move the device any more.
                    await SendUnlessStopped(transformedPos, durationMs, ct);
                    // After a stop the move down is the newer one: where the device is, is then not known.
                    if (ct.IsCancellationRequested) Place.Lose();
                    else motion.Sent(durationMs);
                    sendCount++;
                    sendResult = "ok";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Place.Lose();
                    sendResult = $"err:{ex.GetType().Name}";
                    _logger.LogWarning(ex, "Failed to send position command");
                }

                WriteTrace(tickCount, wallMs, vlcState, vlcTimeMs, mediaTimeMs,
                    decision.Index, targetAction.At, decision.Position,
                    transformedPos, durationMs, sendResult);

                tickCount++;

                // Recreate timer if tick rate changed
                var newTickRate = _tickRateMs;
                if (newTickRate != currentTickRate)
                {
                    currentTickRate = newTickRate;
                    var newTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(currentTickRate));
                    var oldTimer = timer;
                    timer = newTimer;
                    oldTimer.Dispose();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tick engine error");
        }
        finally
        {
            timer.Dispose();
            CloseTrace();
            _logger.LogInformation(
                "Tick engine completed: ticks={Ticks}, sends={Sends}, skipState={SkipState}, skipBefore={SkipBefore}, skipEnd={SkipEnd}, skipWait={SkipWait}",
                tickCount, sendCount, skipStateCount, skipBeforeCount, skipEndCount, skipWaitCount);
        }
    }

    private void WriteTrace(int tick, long wallMs, PlaybackState state, long vlcTime, long mediaTime,
        int actionIdx, long targetAt, int rawPos, int transformedPos, int durationMs, string sent)
    {
        try
        {
            if (_traceWriter == null) return;
            // Reuse StringBuilder to avoid per-tick string allocations
            _traceSb.Clear();
            _traceSb.Append(tick).Append(',')
                .Append(wallMs).Append(',')
                .Append(state).Append(',')
                .Append(vlcTime).Append(',')
                .Append(mediaTime).Append(',')
                .Append(actionIdx).Append(',')
                .Append(targetAt).Append(',')
                .Append(rawPos).Append(',')
                .Append(transformedPos).Append(',')
                .Append(durationMs).Append(',')
                .Append(sent);
            _traceWriter.WriteLine(_traceSb);
        }
        catch { /* trace is best-effort */ }
    }

    private void CloseTrace()
    {
        try { _traceWriter?.Dispose(); } catch { }
        _traceWriter = null;
    }

    public void Dispose()
    {
        _isRunning = false;
        _cts?.Cancel();

        try
        {
            _tickTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch { /* tick task cleanup is best-effort in sync dispose */ }

        CloseTrace();
        _cts?.Dispose();
    }
}
