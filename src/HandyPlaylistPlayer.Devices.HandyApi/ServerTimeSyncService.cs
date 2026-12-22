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

    /// <summary>
    /// Quick RTT probe (5 rounds) — updates AvgRoundTripMs without full time sync. When the clock of the computer
    /// jumped since that sync, the offset follows it; otherwise the device would play its script too early or too late.
    /// </summary>
    public async Task<long> ProbeRttAsync(HttpClient client, CancellationToken ct = default)
    {
        var rounds = new List<(long Rtd, long Offset)>(5);
        for (int i = 0; i < 5; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var sent = UtcNow().ToUnixTimeMilliseconds();
                var start = Stopwatch.GetTimestamp();
                using var resp = await client.GetAsync("hstp/time", ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                var rtd = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                // An error reply never reached the device, so its round trip is not a measurement.
                if (HandyApiException.FromResponse(resp, body) != null) continue;
                var time = System.Text.Json.JsonSerializer.Deserialize(body, HandyApiJsonContext.Default.HandyServerTimeResponse);
                if (time is { ServerTime: > 0 }) rounds.Add((rtd, time.ServerTime - (sent + rtd / 2)));
            }
            catch { /* skip failed round */ }
        }

        if (rounds.Count == 0) return Interlocked.Read(ref _avgRtdMs);

        // Use the median to avoid outlier spikes, and the fastest round for the clock: it is the most precise one.
        rounds.Sort();
        var median = rounds[rounds.Count / 2].Rtd;
        Interlocked.Exchange(ref _avgRtdMs, median);

        var (fastest, offset) = rounds[0];
        var jump = offset - Interlocked.Read(ref _offsetMs);
        if (_synced && rounds.Count >= 3 && Math.Abs(jump) > ClockJumpMs + fastest / 2)
        {
            logger.LogWarning("The clock of this computer jumped by {Jump}ms; the server time follows it", -jump);
            Interlocked.Exchange(ref _offsetMs, offset);
        }
        return median;
    }

    public async Task SyncAsync(HttpClient client, int rounds = 30, CancellationToken ct = default)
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
            catch (Exception ex)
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

        long rtdSum = 0;
        foreach (var r in rtds) rtdSum += r;
        var avgRtd = rtds.Count > 0 ? (long)((double)rtdSum / rtds.Count) : 0;
        Interlocked.Exchange(ref _avgRtdMs, avgRtd);
        logger.LogInformation(
            "Time sync complete. Offset: {Offset}ms, Avg RTD: {Rtd}ms, Samples: {Count}/{Total}",
            Interlocked.Read(ref _offsetMs), avgRtd, filteredCount, rounds);
    }
}
