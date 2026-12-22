using System.Diagnostics;
using System.Net.Http.Json;
using HandyPlaylistPlayer.Devices.HandyApi.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Devices.HandyApi;

public class ServerTimeSyncService(ILogger<ServerTimeSyncService> logger)
{
    private long _offsetMs;
    private long _avgRtdMs;
    private volatile bool _synced;

    public bool IsSynced => _synced;
    public long OffsetMs => Interlocked.Read(ref _offsetMs);

    /// <summary>Average round-trip delay to the Handy server in ms (measured during sync).</summary>
    public long AvgRoundTripMs => Interlocked.Read(ref _avgRtdMs);

    public long GetEstimatedServerTime() =>
        UtcNow().ToUnixTimeMilliseconds() + Interlocked.Read(ref _offsetMs);

    /// <summary>The clock of the computer, which can jump: after a sleep, or when it is set.</summary>
    internal Func<DateTimeOffset> UtcNow { get; init; } = () => DateTimeOffset.UtcNow;

    private const long ClockJumpMs = 250; // more than what a slow network makes of it

    // The clock of the computer against a timer that it cannot change, as they were at the last measurement
    private (DateTimeOffset Clock, long Timer)? _measured;
    private readonly Lock _measuredLock = new();

    private void Measured()
    {
        lock (_measuredLock) _measured = (UtcNow(), Stopwatch.GetTimestamp());
    }

    /// <summary>The computer slept or its clock was set since the last measurement: the server time can be wrong.</summary>
    public bool ClockJumped
    {
        get
        {
            lock (_measuredLock)
                return _measured is { } then && HasJumpedSince(then);
        }
    }

    private bool HasJumpedSince((DateTimeOffset Clock, long Timer) then) =>
        Math.Abs((UtcNow() - then.Clock - Stopwatch.GetElapsedTime(then.Timer)).TotalMilliseconds) > ClockJumpMs;

    /// <summary>
    /// Quick RTT probe (5 rounds) — updates AvgRoundTripMs without full time sync. When the clock of the computer
    /// jumped since that sync, the offset follows it; otherwise the device would play its script too early or too late.
    /// A cancel ends it with the rounds that were done.
    /// </summary>
    public async Task<long> ProbeRttAsync(HttpClient client, CancellationToken ct = default)
    {
        var begin = (UtcNow(), Stopwatch.GetTimestamp());
        var rtds = new List<long>(5);
        var clock = new List<(long Rtd, long Offset)>(5);
        for (int i = 0; i < 5 && !ct.IsCancellationRequested; i++)
        {
            try
            {
                var sent = UtcNow().ToUnixTimeMilliseconds();
                var start = Stopwatch.GetTimestamp();
                using var resp = await client.GetAsync("hstp/time", ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var rtd = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                // An error reply never reached the device, so its round trip is not a measurement.
                if (HandyApiException.FromResponse(resp, body) != null) continue;
                rtds.Add(rtd);
                var time = System.Text.Json.JsonSerializer.Deserialize(body, HandyApiJsonContext.Default.HandyServerTimeResponse);
                if (time is { ServerTime: > 0 }) clock.Add((rtd, time.ServerTime - (sent + rtd / 2)));
            }
            catch { /* skip failed round */ }
        }

        if (rtds.Count == 0) return Interlocked.Read(ref _avgRtdMs);

        // Use median to avoid outlier spikes
        rtds.Sort();
        var median = rtds[rtds.Count / 2];
        Interlocked.Exchange(ref _avgRtdMs, median);

        if (!_synced || clock.Count < (ct.IsCancellationRequested ? 1 : 3)) return median; // on a slow network one is better than none
        if (HasJumpedSince(begin)) return median; // some rounds have the old time: the next probe or play measures again
        Measured();
        var (fastest, offset) = clock.Min(); // the fastest round is the most precise one
        var jump = offset - Interlocked.Read(ref _offsetMs);
        if (Math.Abs(jump) > ClockJumpMs + fastest / 2)
        {
            logger.LogWarning("The clock of this computer jumped by {Jump}ms; the server time follows it", -jump);
            Interlocked.Exchange(ref _offsetMs, offset);
        }
        return median;
    }

    public async Task SyncAsync(HttpClient client, int rounds = 30, CancellationToken ct = default)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var start = (UtcNow(), Stopwatch.GetTimestamp());
            await SyncOnceAsync(client, rounds, ct);
            if (!_synced || !HasJumpedSince(start)) return;
            logger.LogWarning("The clock of this computer jumped during the time sync");
        }
        _synced = false; // it goes on jumping: better no time than a wrong one
    }

    private async Task SyncOnceAsync(HttpClient client, int rounds, CancellationToken ct)
    {
        var offsets = new List<long>(rounds);
        var rtds = new List<long>(rounds);

        for (int i = 0; i < rounds; i++)
        {
            ct.ThrowIfCancellationRequested();

            var sendTime = UtcNow().ToUnixTimeMilliseconds();
            var start = Stopwatch.GetTimestamp();

            try
            {
                // Read raw response first for diagnostics
                using var rawResponse = await client.GetAsync("hstp/time", ct);
                var rawBody = await rawResponse.Content.ReadAsStringAsync(ct);
                var response = System.Text.Json.JsonSerializer.Deserialize(rawBody, HandyApiJsonContext.Default.HandyServerTimeResponse);
                // Errors arrive as HTTP 200 without a time; counting them as 0 would shift the clock by 56 years.
                if (response is not { ServerTime: > 0 })
                {
                    logger.LogWarning("Time sync round {Round}: no usable time in HTTP {Status} reply", i, (int)rawResponse.StatusCode);
                    continue;
                }

                var rtd = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var offset = response.ServerTime - (sendTime + rtd / 2);

                // Log first 3 rounds for diagnostics
                if (i < 3)
                    logger.LogInformation("Time sync round {Round}: raw={Raw}, serverTime={ServerTime}, sendTime={SendTime}, rtd={Rtd}ms, offset={Offset}ms",
                        i, rawBody.Trim(), response.ServerTime, sendTime, rtd, offset);

                rtds.Add(rtd);
                offsets.Add(offset);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Time sync round {Round} failed", i);
            }
        }

        if (offsets.Count < 5)
        {
            logger.LogError("Time sync failed: only {Count} successful rounds", offsets.Count);
            _synced = false;
            return;
        }

        // Remove outliers (beyond 1.5x IQR)
        var sorted = offsets.ToArray();
        Array.Sort(sorted);
        int n = sorted.Length;
        var q1 = sorted[(n - 1) / 4];
        var q3 = sorted[(n - 1) * 3 / 4];
        var iqr = Math.Max(q3 - q1, 1); // Avoid zero IQR
        var lower = q1 - (long)(1.5 * iqr);
        var upper = q3 + (long)(1.5 * iqr);

        long sum = 0;
        int filteredCount = 0;
        foreach (var o in offsets)
        {
            if (o >= lower && o <= upper) { sum += o; filteredCount++; }
        }
        if (filteredCount == 0)
        {
            // Fallback: use all if filtering removed everything
            sum = 0;
            foreach (var o in offsets) sum += o;
            filteredCount = offsets.Count;
        }

        Interlocked.Exchange(ref _offsetMs, (long)((double)sum / filteredCount));
        _synced = true;
        Measured();

        long rtdSum = 0;
        foreach (var r in rtds) rtdSum += r;
        var avgRtd = rtds.Count > 0 ? (long)((double)rtdSum / rtds.Count) : 0;
        Interlocked.Exchange(ref _avgRtdMs, avgRtd);
        logger.LogInformation(
            "Time sync complete. Offset: {Offset}ms, Avg RTD: {Rtd}ms, Samples: {Count}/{Total}",
            Interlocked.Read(ref _offsetMs), avgRtd, filteredCount, rounds);
    }
}
