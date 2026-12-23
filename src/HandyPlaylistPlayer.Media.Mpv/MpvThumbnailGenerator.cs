using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using HandyPlaylistPlayer.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Media.Mpv;

/// <summary>
/// Generates video thumbnails using a pool of headless mpv instances.
/// Handles are created when they are first needed and reused across thumbnails, eliminating
/// the ~100-150 ms create/init/destroy overhead on every generation, and at startup.
/// Up to <see cref="Concurrency"/> thumbnails are produced in parallel.
/// Thumbnails are stored as JPEG (quality 80) for compact file size.
/// </summary>
public class MpvThumbnailGenerator : IThumbnailService
{
    private const int Concurrency  = 4;
    private const int JpegQuality  = 80;

    private readonly int _thumbWidth;
    private readonly int _thumbHeight;
    private readonly string _thumbnailDir;
    private readonly Channel<IntPtr> _pool;
    private readonly ILogger<MpvThumbnailGenerator> _logger;
    private readonly ConcurrentDictionary<int, Failure> _failures = new(); // until the app closes
    private volatile bool _disposed;

    public MpvThumbnailGenerator(string thumbnailDir, ILogger<MpvThumbnailGenerator> logger,
        int thumbWidth = 320, int thumbHeight = 180)
    {
        _thumbnailDir = thumbnailDir;
        _logger = logger;
        _thumbWidth = thumbWidth > 0 ? thumbWidth : 320;
        _thumbHeight = thumbHeight > 0 ? thumbHeight : 180;
        Directory.CreateDirectory(thumbnailDir);
        // Left when the app was closed or crashed while mpv was writing
        foreach (var file in Directory.EnumerateFiles(thumbnailDir, TempPrefix + "*"))
            try { File.Delete(file); } catch { }

        RemoveThoseOfAnotherSize();

        _pool = Channel.CreateBounded<IntPtr>(Concurrency);
        for (int i = 0; i < Concurrency; i++) _pool.Writer.TryWrite(IntPtr.Zero); // a place without a handle yet
    }

    /// <summary>The user chose another size: only new videos got it.</summary>
    private void RemoveThoseOfAnotherSize()
    {
        var file = Path.Combine(_thumbnailDir, "size.txt");
        var size = $"{_thumbWidth}x{_thumbHeight}";
        try
        {
            // Versions before this file had no other size than the first one, or a mix.
            if ((File.Exists(file) ? File.ReadAllText(file).Trim() : "320x180") != size)
                foreach (var thumbnail in Directory.EnumerateFiles(_thumbnailDir, "*.jpg")) File.Delete(thumbnail);
            File.WriteAllText(file, size); // last: what could not be deleted is tried again
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogWarning(ex, "Thumbnails of another size stay"); }
    }

    // ── Handle lifecycle ──────────────────────────────────────────────────────

    private IntPtr CreateHandle()
    {
        var mpv = MpvInterop.mpv_create();
        if (mpv == IntPtr.Zero) return IntPtr.Zero;

        MpvInterop.SetOptionString(mpv, "vo",    "null");
        MpvInterop.SetOptionString(mpv, "ao",    "null");
        MpvInterop.SetOptionString(mpv, "pause", "yes");
        MpvInterop.SetOptionString(mpv, "hwdec", "no");
        MpvInterop.SetOptionString(mpv, "input-default-bindings", "no");
        MpvInterop.SetOptionString(mpv, "terminal", "no");
        MpvInterop.SetOptionString(mpv, "cache", "no");
        MpvInterop.SetOptionString(mpv, "screenshot-sw",           "yes");
        MpvInterop.SetOptionString(mpv, "screenshot-format",       "jpeg");
        MpvInterop.SetOptionString(mpv, "screenshot-jpeg-quality", JpegQuality.ToString());
        MpvInterop.SetOptionString(mpv, "vf",
            $"scale={_thumbWidth}:{_thumbHeight}:force_original_aspect_ratio=decrease," +
            $"pad={_thumbWidth}:{_thumbHeight}:-1:-1");
        MpvInterop.SetOptionString(mpv, "vd-lavc-threads", "1");
        // Open at ~10%: a seek after opening could still get the first frame, often a black one
        MpvInterop.SetOptionString(mpv, "start", "10%");

        var err = MpvInterop.mpv_initialize(mpv);
        if (err < 0)
        {
            _logger.LogDebug("mpv_initialize failed: {Err}", MpvInterop.GetErrorString(err));
            MpvInterop.mpv_terminate_destroy(mpv);
            return IntPtr.Zero;
        }

        return mpv;
    }

    /// <summary>
    /// Resets a handle after use so it is ready for the next file.
    /// Stops playback and drains the event queue. Events that come later are left out by <see cref="WaitForEventAsync"/>.
    /// </summary>
    private static void ResetHandle(IntPtr mpv)
    {
        try { MpvInterop.Command(mpv, "stop"); } catch { }

        // Drain all pending events
        while (true)
        {
            var ptr = MpvInterop.mpv_wait_event(mpv, 0);
            if (ptr == IntPtr.Zero) break;
            var ev = Marshal.PtrToStructure<MpvEvent>(ptr);
            if (ev.EventId == MpvEventId.None) break;
        }
    }

    // ── Public API ────────────────────────────────────────────────────────────

    public async Task<string?> GetOrGenerateThumbnailAsync(int mediaFileId, string videoPath,
        CancellationToken ct = default)
    {
        var outputPath = ThumbnailPath(mediaFileId);
        if (!File.Exists(outputPath)) await OpenVideoAsync(mediaFileId, videoPath, outputPath, lengthNeeded: false, ct);
        return File.Exists(outputPath) ? outputPath : null;
    }

    public async Task<long?> PrepareAsync(int mediaFileId, string videoPath, bool lengthNeeded, CancellationToken ct = default)
    {
        var outputPath = ThumbnailPath(mediaFileId);
        return lengthNeeded || !File.Exists(outputPath) ? await OpenVideoAsync(mediaFileId, videoPath, outputPath, lengthNeeded, ct) : null;
    }

    private const string TempPrefix = "hpthumb_";

    /// <summary>A video that gave no thumbnail, as it was then. It is opened again only when it has changed.</summary>
    private sealed record Failure(string Path, long Size, DateTime ModifiedUtc, long? LengthMs);

    internal void RememberFailure(int mediaFileId, string videoPath, long? lengthMs)
    {
        var file = new FileInfo(videoPath);
        if (file.Exists) // else its folder is away for now
            _failures[mediaFileId] = new Failure(videoPath, file.Length, file.LastWriteTimeUtc, lengthMs);
    }

    internal bool FailedBefore(int mediaFileId, string videoPath, out long? lengthMs)
    {
        lengthMs = null;
        if (!_failures.TryGetValue(mediaFileId, out var failure)) return false;
        var file = new FileInfo(videoPath);
        if (failure.Path != videoPath || !file.Exists || failure.Size != file.Length || failure.ModifiedUtc != file.LastWriteTimeUtc) return false;
        lengthMs = failure.LengthMs;
        return true;
    }

    private string ThumbnailPath(int mediaFileId) => Path.Combine(_thumbnailDir, $"{mediaFileId}.jpg");

    /// <summary>Opens the video in a free handle, makes the thumbnail when it is missing, and returns the length.</summary>
    private async Task<long?> OpenVideoAsync(int mediaFileId, string videoPath, string outputPath, bool lengthNeeded, CancellationToken ct)
    {
        if (FailedBefore(mediaFileId, videoPath, out var knownLengthMs)) return knownLengthMs;

        // Borrow a place in the pool; waits until one is free
        IntPtr handle;
        try { handle = await _pool.Reader.ReadAsync(ct); }
        catch (OperationCanceledException) { return null; }
        catch (System.Threading.Channels.ChannelClosedException) { return null; }
        try
        {
            if (!lengthNeeded && File.Exists(outputPath)) return null; // made while this one waited

            return await Task.Run(async () =>
            {
                if (_disposed) return null;
                if (handle == IntPtr.Zero) handle = CreateHandle();
                if (handle != IntPtr.Zero)
                {
                    // An unknown length is also what a replaced file has: its old picture must go.
                    var (lengthMs, failed) = await GenerateAsync(handle, videoPath, outputPath, replace: lengthNeeded, ct);
                    if (failed) RememberFailure(mediaFileId, videoPath, lengthMs);
                    return lengthMs;
                }
                _logger.LogWarning("Failed to create an mpv thumbnail handle");
                return null;
            }, ct);
        }
        finally
        {
            try
            {
                if (handle != IntPtr.Zero && !_disposed) await Task.Run(() => ResetHandle(handle), CancellationToken.None);
            }
            catch
            {
                // Unknown state: destroy it, the next thumbnail makes a fresh one
                var broken = handle;
                handle = IntPtr.Zero;
                _ = Task.Run(() => Destroy(broken), CancellationToken.None); // can wait for a slow network folder
            }
            // Closed meanwhile: Dispose has already emptied the pool
            if (!_pool.Writer.TryWrite(handle)) Destroy(handle);
        }
    }

    private static void Destroy(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        try { MpvInterop.mpv_terminate_destroy(handle); } catch { }
    }

    // ── Thumbnail generation ──────────────────────────────────────────────────

    /// <summary>Failed: this video gives no thumbnail. False when it was only too slow or cancelled.</summary>
    private async Task<(long? LengthMs, bool Failed)> GenerateAsync(IntPtr mpv, string videoPath, string outputPath,
        bool replace, CancellationToken ct)
    {
        long? lengthMs = null;
        try
        {
            // Ensure paused for this load (property survives stop/loadfile cycles)
            MpvInterop.SetPropertyString(mpv, "pause", "yes");
            MpvInterop.Command(mpv, "loadfile", videoPath, "replace");

            var opened = await WaitForEventAsync(mpv, MpvEventId.FileLoaded, 8000, ct, afterStart: true);
            if (opened != true) return (null, opened == false);

            var duration = MpvInterop.GetPropertyDouble(mpv, "duration");
            if (duration > 0) lengthMs = (long)(duration * 1000); // some files do not say it, and still have a picture
            if (!replace && File.Exists(outputPath)) return (lengthMs, false);

            // PlaybackRestart signals that the frame at the start position is decoded/ready
            var ready = await WaitForEventAsync(mpv, MpvEventId.PlaybackRestart, 5000, ct);
            if (ct.IsCancellationRequested) return (lengthMs, false);

            // In the thumbnail folder, so the move below never copies
            var tempPath = Path.Combine(_thumbnailDir, $"{TempPrefix}{Guid.NewGuid():N}.jpg");
            try
            {
                // Returns when the file is written; fails at once for a file without video
                if (MpvInterop.Command(mpv, "screenshot-to-file", tempPath, "video") < 0) return (lengthMs, ready != null);

                // Retry move — antivirus or mpv may briefly hold a lock
                for (int retry = 0; retry < 3; retry++)
                {
                    try
                    {
                        File.Move(tempPath, outputPath, overwrite: true);
                        return (lengthMs, false);
                    }
                    catch (UnauthorizedAccessException) when (retry < 2)
                    {
                        await Task.Delay(100, CancellationToken.None);
                    }
                    catch (IOException) when (retry < 2)
                    {
                        await Task.Delay(100, CancellationToken.None);
                    }
                }
                return (lengthMs, false);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to generate thumbnail for {Path}", videoPath);
            return (lengthMs, false);
        }
    }

    /// <summary>
    /// False when mpv cannot read the video, null when it took too long or was cancelled. After start: events before
    /// StartFile belong to the previous video of this handle, which can still be closing.
    /// </summary>
    private static async Task<bool?> WaitForEventAsync(IntPtr mpv, MpvEventId targetEvent,
        int timeoutMs, CancellationToken ct, bool afterStart = false)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (ct.IsCancellationRequested) return null;
            var eventPtr = MpvInterop.mpv_wait_event(mpv, 0.05);
            if (eventPtr == IntPtr.Zero) continue;
            var ev = Marshal.PtrToStructure<MpvEvent>(eventPtr);
            if (ev.EventId == MpvEventId.Shutdown) return null;
            if (ev.EventId == MpvEventId.StartFile) afterStart = false;
            if (afterStart) continue;
            if (ev.EventId == targetEvent) return true;
            // An unreadable video never loads, and a very short one can be over: go on instead of waiting for the timeout.
            if (ev.EventId == MpvEventId.EndFile && ev.Data != IntPtr.Zero
                && Marshal.PtrToStructure<MpvEventEndFile>(ev.Data).Reason is MpvEndFileReason.Error or MpvEndFileReason.Eof) return false;
        }
        return null;
    }

    // ── Cleanup ───────────────────────────────────────────────────────────────

    public void DeleteThumbnail(int mediaFileId)
    {
        try
        {
            var path = Path.Combine(_thumbnailDir, $"{mediaFileId}.jpg");
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to delete thumbnail for {Id}", mediaFileId);
        }
    }

    public void DeleteOrphanedThumbnails(IReadOnlyCollection<int> activeIds)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_thumbnailDir, "*.*"))
            {
                var ext  = Path.GetExtension(file).ToLowerInvariant();
                var name = Path.GetFileNameWithoutExtension(file);

                // Delete legacy .bmp files unconditionally (format migration)
                if (ext == ".bmp")
                {
                    try { File.Delete(file); } catch { }
                    continue;
                }

                // Delete .jpg files whose ID is no longer in the active library
                if (ext == ".jpg" && int.TryParse(name, out var id) && !activeIds.Contains(id))
                {
                    try { File.Delete(file); }
                    catch (Exception ex) { _logger.LogDebug(ex, "Failed to delete orphaned thumbnail {File}", file); }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enumerate thumbnail directory");
        }
    }

    // ── Disposal ──────────────────────────────────────────────────────────────

    public void Dispose()
    {
        _disposed = true;
        _pool.Writer.TryComplete();

        // Destroy all idle handles still in the pool.
        // In-use handles self-destruct via the finally block in GetOrGenerateThumbnailAsync.
        while (_pool.Reader.TryRead(out var handle)) Destroy(handle);
    }
}
