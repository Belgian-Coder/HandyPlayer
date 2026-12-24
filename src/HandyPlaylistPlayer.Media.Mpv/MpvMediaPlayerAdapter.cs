using System.Runtime.InteropServices;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Media.Mpv;

public record MpvTrack(string Type, int Id, string Title, string Lang, string Codec, bool IsSelected)
{
    public string DisplayName
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrEmpty(Title)) parts.Add(Title);
            if (!string.IsNullOrEmpty(Lang))  parts.Add(Lang);
            if (!string.IsNullOrEmpty(Codec)) parts.Add(Codec);
            if (parts.Count == 0) return $"Track {Id}";
            return $"Track {Id}: {string.Join(" · ", parts)}";
        }
    }
}

/// <summary>
/// IMediaPlayer implementation backed by libmpv.
///
/// Key behaviors that libmpv provides natively (no workarounds needed):
///   - Start paused at first frame: set "pause=yes" before loadfile
///   - Seek while paused with frame update: set "time-pos" directly
///   - Resume from paused: set "pause=no"
///
/// Initialization is two-phase:
///   1. Constructor — mpv_create() + set options
///   2. SetWindowHandle() — mpv_initialize() + start event loop
/// </summary>
public class MpvMediaPlayerAdapter : IVideoPlayer
{
    private readonly ILogger<MpvMediaPlayerAdapter> _logger;
    private readonly MpvHandle _mpv;
    private readonly MpvSettings _settings;
    private GlslShaderPreset _shaderPreset;
    private int _volumeMax;
    private volatile PlaybackState _state = PlaybackState.Stopped;
    private volatile bool _disposed;
    private int _disposing;
    private readonly MpvWaits _waits = new();
    private long _stoppedAtMs;          // where StopAsync unloaded the file, so Play can continue there
    private int _stops;
    private int _loads;
    private Task<bool> _reload = Task.FromResult(true); // by Play, after StopAsync
    private long _lastPositionMs;       // mpv has none any more when a file broke off
    private bool _waitsForData;         // event thread only
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _eventThread;
    private string? _currentFilePath;

    // ── Software render API (macOS) ──────────────────────────────────────
    private readonly Lock _renderLock = new(); // rendering and freeing the context
    private IntPtr _renderCtx;
    private MpvInterop.MpvRenderUpdateFn? _renderUpdateCallback; // prevent GC
    private IntPtr _videoHost; // Windows: the window that mpv draws in

    // Observable property IDs for the event loop
    private const ulong ObsTimePos   = 1;
    private const ulong ObsPause     = 2;
    private const ulong ObsDuration  = 3;
    private const ulong ObsEofReached = 4;
    private const ulong ObsWaitsForData = 5;

    public long PositionMs => (long)(MpvInterop.GetPropertyDouble(_mpv, "time-pos") * 1000);
    public long DurationMs => (long)(MpvInterop.GetPropertyDouble(_mpv, "duration") * 1000);
    public PlaybackState State => _state;

    /// <summary>
    /// Volume in [0, 1] range. Mapped linearly to [0, VolumeMax] in mpv so
    /// the full slider range is usable regardless of the boost setting.
    /// </summary>
    public double Volume
    {
        get => MpvInterop.GetPropertyDouble(_mpv, "volume") / _volumeMax;
        set => MpvInterop.SetPropertyString(_mpv, "volume",
            Math.Clamp(value * _volumeMax, 0, _volumeMax).ToString("F0"));
    }

    public string DetectedHwDecoder { get; private set; } = "Unknown";

    internal string? Option(string name) => MpvInterop.GetPropertyString(_mpv, "options/" + name);

    /// <summary>True on macOS where we use mpv's render API (vo=libmpv) instead of --wid.</summary>
    public bool UseSoftwareRendering { get; }

    /// <summary>Fired from mpv's render thread when a new video frame is ready to be rendered.</summary>
    public event Action? FrameAvailable;

    public event EventHandler<PlaybackStateChangedEventArgs>? StateChanged;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;
    public event EventHandler? MediaEnded;
    public event EventHandler<string>? MediaFailed;

    public MpvMediaPlayerAdapter(MpvSettings settings, ILogger<MpvMediaPlayerAdapter> logger)
    {
        _logger = logger;
        _settings = settings;
        UseSoftwareRendering = OperatingSystem.IsMacOS();

        var mpv = MpvInterop.mpv_create();
        if (mpv == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create() failed");
        _mpv = new MpvHandle(mpv, MpvInterop.mpv_terminate_destroy);

        // Core options — set before mpv_initialize()
        MpvInterop.SetOptionString(_mpv, "pause",                 "yes");   // always start paused
        MpvInterop.SetOptionString(_mpv, "keep-open",             "yes");   // stay on last frame at EOF
        MpvInterop.SetOptionString(_mpv, "hr-seek",               "yes");   // accurate seeks
        MpvInterop.SetOptionString(_mpv, "input-default-bindings","no");
        MpvInterop.SetOptionString(_mpv, "input-vo-keyboard",     "no");
        // mpv's own window must not load a dropped file: the app would not know, and the old script would go on.
        MpvInterop.SetOptionString(_mpv, "drag-and-drop",         "no");
        MpvInterop.SetOptionString(_mpv, "osc",                   "no");    // no on-screen controls
        MpvInterop.SetOptionString(_mpv, "osd-level",             "0");     // no OSD
        MpvInterop.SetOptionString(_mpv, "terminal",              "no");
        // Keep audio device open with silence so it doesn't pop on first play
        MpvInterop.SetOptionString(_mpv, "audio-stream-silence",  "yes");

        // User-configurable engine settings
        MpvInterop.SetOptionString(_mpv, "hwdec",    settings.HardwareDecode);

        // macOS: use render API (vo=libmpv) — the Metal 'mac' backend doesn't
        // support --wid embedding. gpu-api is irrelevant for vo=libmpv.
        if (UseSoftwareRendering)
        {
            MpvInterop.SetOptionString(_mpv, "vo", "libmpv");
        }
        else
        {
            MpvInterop.SetOptionString(_mpv, "gpu-api", settings.GpuApi);
            MpvInterop.SetOptionString(_mpv, "vo", settings.VoBackend);
        }

        MpvInterop.SetOptionString(_mpv, "deband",   settings.Deband ? "yes" : "no");
        // demuxer-max-bytes in bytes (MpvSettings stores MB)
        MpvInterop.SetOptionString(_mpv, "demuxer-max-bytes",
            (settings.DemuxerCacheMb * 1024L * 1024L).ToString());
        MpvInterop.SetOptionString(_mpv, "scale", settings.Scale);
        MpvInterop.SetOptionString(_mpv, "tone-mapping", settings.ToneMapping);
        MpvInterop.SetOptionString(_mpv, "volume-max", settings.VolumeMax.ToString());
        if (settings.LoudnormAf)
            MpvInterop.SetOptionString(_mpv, "af", "loudnorm");
        if (settings.IccProfileAuto)
            MpvInterop.SetOptionString(_mpv, "icc-profile-auto", "yes");

        // Video sync
        if (settings.VideoSync)
            MpvInterop.SetOptionString(_mpv, "video-sync", "display-resample");

        // Dithering (reduces banding on 10-bit displays)
        if (settings.Dither)
        {
            MpvInterop.SetOptionString(_mpv, "dither-depth", "auto");
            MpvInterop.SetOptionString(_mpv, "dither", "fruit");
        }

        // Subtitle auto-load
        MpvInterop.SetOptionString(_mpv, "sub-auto", settings.SubAuto ? "fuzzy" : "no"); // without it mpv loads the exact name

        _volumeMax = settings.VolumeMax;
        _shaderPreset = settings.ShaderPreset;
        DetectedHwDecoder = DetectHardwareDecoder(settings.HardwareDecode);
        _logger.LogInformation("mpv created. HW decode: {Hw}, Scale: {Scale}, VolumeMax: {VMax}, VO: {Vo}, Shaders: {Shaders}",
            settings.HardwareDecode, settings.Scale, settings.VolumeMax, settings.VoBackend, settings.ShaderPreset);
    }

    /// <summary>
    /// Called by MpvVideoView once its native window handle is available.
    /// This triggers mpv_initialize() and starts the event loop.
    /// The handle type: HWND on Windows, NSView* on macOS, X11 Window on Linux.
    /// </summary>
    /// <summary>
    /// Initializes mpv. On Windows/Linux, sets --wid for native embedding.
    /// On macOS, uses the render API (vo=libmpv) — hwnd is ignored.
    /// </summary>
    public void SetWindowHandle(IntPtr hwnd) => _mpv.Use(mpv => Initialize(mpv, hwnd));

    private void Initialize(IntPtr mpv, IntPtr hwnd)
    {
        if (OperatingSystem.IsWindows()) _videoHost = hwnd;

        if (UseSoftwareRendering)
        {
            // macOS: no wid — we use the render API (vo=libmpv)
            _logger.LogInformation("Initializing mpv with software render API (macOS)");
        }
        else if (OperatingSystem.IsWindows())
        {
            _logger.LogInformation("SetWindowHandle: 0x{Handle:X}", hwnd.ToInt64());
            long wid = hwnd.ToInt64();
            var n = Marshal.StringToCoTaskMemUTF8("wid");
            try { MpvInterop.mpv_set_property(mpv, n, MpvFormat.Int64, ref wid); }
            finally { Marshal.FreeCoTaskMem(n); }
        }
        else
        {
            // Linux
            _logger.LogInformation("SetWindowHandle: 0x{Handle:X}", hwnd.ToInt64());
            MpvInterop.SetOptionString(_mpv, "wid", hwnd.ToInt64().ToString());
        }

        int err = MpvInterop.mpv_initialize(mpv);
        if (err < 0)
            _logger.LogError("mpv_initialize failed: {Error}", MpvInterop.GetErrorString(err));

        // Create software render context for macOS (must be after mpv_initialize)
        if (UseSoftwareRendering)
            CreateSoftwareRenderContext(mpv);

        // Apply pitch correction after initialization
        SetPitchCorrection(_settings.PitchCorrection);

        // Apply GLSL shader preset after initialization
        if (!UseSoftwareRendering)
        {
            var shaderPaths = GetShaderPaths(_shaderPreset);
            if (shaderPaths.Length > 0)
                SetGlslShaders(shaderPaths);
        }

        // Observe properties for state updates
        MpvInterop.ObserveProperty(mpv, ObsTimePos,   "time-pos",    MpvFormat.Double);
        MpvInterop.ObserveProperty(mpv, ObsPause,     "pause",       MpvFormat.Flag);
        MpvInterop.ObserveProperty(mpv, ObsDuration,  "duration",    MpvFormat.Double);
        MpvInterop.ObserveProperty(mpv, ObsEofReached, "eof-reached", MpvFormat.Flag);
        MpvInterop.ObserveProperty(mpv, ObsWaitsForData, "paused-for-cache", MpvFormat.Flag);

        _eventThread = new Thread(() => _mpv.Use(EventLoop)) { IsBackground = true, Name = "mpv-events" };
        _eventThread.Start();
        _ready.TrySetResult();
    }

    // ── IMediaPlayer ──────────────────────────────────────────────────────

    /// <summary>
    /// Loads media. Ensures the player is paused before loading so the first
    /// frame is shown immediately when the file is ready. Waits for the
    /// PlaybackRestart event (not FileLoaded) before returning — PlaybackRestart fires
    /// after mpv has applied the --pause=yes option, so any subsequent pause=no command
    /// from PlayAsync is guaranteed to win and not be overridden by mpv's initialization.
    /// </summary>
    public Task LoadAsync(string filePath) => LoadCoreAsync(filePath);

    /// <summary>Returns false when it was stopped or another load replaced this one.</summary>
    private async Task<bool> LoadCoreAsync(string filePath)
    {
        _logger.LogInformation("LoadAsync: {Path}", filePath);
        Interlocked.Increment(ref _loads);
        // On a slow start the video of the last session can come before the window that mpv draws in.
        if (!_ready.Task.IsCompleted) await Task.WhenAny(_ready.Task, Task.Delay(10_000));
        _currentFilePath = filePath;

        // Ensure we start paused regardless of previous playback state.
        MpvInterop.SetPropertyString(_mpv, "pause", "yes");

        _stoppedAtMs = 0;
        _lastPositionMs = 0; // of the video before this one

        // Waits for MPV_EVENT_PLAYBACK_RESTART (fires after FILE_LOADED and after --pause=yes is applied).
        // Throws when mpv could not open the file: the device must not move without a video.
        return await _waits.LoadAsync(() =>
        {
            var err = MpvInterop.Command(_mpv, "loadfile", filePath, "replace");
            if (err < 0) throw new IOException($"This video cannot be played ({MpvInterop.GetErrorString(err)}).");
            return long.TryParse(MpvInterop.GetPropertyString(_mpv, "playlist/0/id"), out var id) ? id : 0;
        }, giveUp: () => MpvInterop.Command(_mpv, "stop"), limit: TimeSpan.FromSeconds(10), openLimit: TimeSpan.FromSeconds(20));
    }

    private static async Task FailLoadAsync(TaskCompletionSource<bool> load, string? path, string error)
    {
        // For a network folder that is gone the answer can take a long time.
        var exists = Task.Run(() => File.Exists(path));
        var missing = await Task.WhenAny(exists, Task.Delay(2000)) == exists && !await exists;
        load.TrySetException(missing
            ? new FileNotFoundException("Video file not found.")
            : new IOException($"This video cannot be played ({error})."));
    }

    public async Task PlayAsync()
    {
        _logger.LogDebug("PlayAsync");
        var (stops, loads) = (Volatile.Read(ref _stops), Volatile.Read(ref _loads));
        // Play was pressed twice, and then came a stop or another video.
        if (!_reload.IsCompleted && !await _reload && (stops != Volatile.Read(ref _stops) || loads != Volatile.Read(ref _loads))) return;
        if (_currentFilePath is { } path && IsIdle)
        {
            // StopAsync (emergency stop) unloaded the file. Unpausing alone would "play" nothing.
            _reload = ReloadAsync(path);
            if (!await _reload) return;
        }
        else if (IsFlagSet("eof-reached"))
        {
            // keep-open pauses again at once when unpaused on the last frame: start over instead.
            if (!await SeekCoreAsync(0)) return;
        }
        while (_waits.RunningSeek is { IsCompleted: false } running) // a newer seek can take over
        {
            if (!await running) return; // stopped, or another video
        }
        MpvInterop.SetPropertyString(_mpv, "pause", "no");
    }

    private async Task<bool> ReloadAsync(string path)
    {
        var positionMs = _stoppedAtMs;
        var ready = false;
        var load = LoadCoreAsync(path);
        var loads = Volatile.Read(ref _loads); // another load, also of the same video, begins at its own place
        try
        {
            ready = await load && (positionMs <= 1000 || await SeekCoreAsync(positionMs));
        }
        catch
        {
            if (loads == Volatile.Read(ref _loads)) _stoppedAtMs = positionMs; // the next Play tries again, at the same place
            throw;
        }
        if (!ready && loads == Volatile.Read(ref _loads) && _stoppedAtMs == 0) _stoppedAtMs = positionMs; // stopped before it was there again
        return ready;
    }

    /// <summary>True when mpv has no file loaded.</summary>
    private bool IsIdle => IsFlagSet("idle-active");
    private bool IsFlagSet(string property) => MpvInterop.GetPropertyString(_mpv, property) == "yes";

    public Task PauseAsync()
    {
        _logger.LogDebug("PauseAsync");
        MpvInterop.SetPropertyString(_mpv, "pause", "yes");
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        _logger.LogDebug("StopAsync");
        Interlocked.Increment(ref _stops);
        // While Play still brings a stopped video back, it is not at its place yet: ReloadAsync keeps the place.
        if (!IsIdle && _reload.IsCompleted) _stoppedAtMs = IsFlagSet("eof-reached") ? 0 : PositionMs;
        MpvInterop.Command(_mpv, "stop");
        // mpv sends no event for a file it had not started yet, so a waiting load would sit out its timeout.
        _waits.End();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Seeks to positionMs. Because mpv natively decodes and displays the
    /// frame at the target position even while paused, no resume-seek-pause
    /// dance is needed. This is the core advantage over LibVLC.
    /// Returns when the seek is done, so a caller that starts the device from PositionMs does not read the old
    /// position. On a 4K or network video that takes a while.
    /// </summary>
    public Task SeekAsync(long positionMs) => SeekCoreAsync(positionMs);

    private static readonly TimeSpan SeekLimit = TimeSpan.FromSeconds(2);

    /// <summary>Returns false when there is no video any more, or another one.</summary>
    private async Task<bool> SeekCoreAsync(long positionMs)
    {
        // Not "_state == Stopped": that is also the state after the last frame, where seeking must keep working.
        if (IsIdle)
        {
            _stoppedAtMs = positionMs; // Play loads the file again and continues here
            return false;
        }

        var secs = (positionMs / 1000.0).ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
        _logger.LogDebug("SeekAsync: {Pos}ms ({Secs}s)", positionMs, secs);
        // "absolute" seek mode, "exact" for precise positioning
        return await _waits.SeekAsync(positionMs,
            () => MpvInterop.Command(_mpv, "seek", secs, "absolute", "exact") >= 0,
            stillSeeking: () => IsFlagSet("seeking"), SeekLimit);
    }

    // ── Event loop ────────────────────────────────────────────────────────

    private void EventLoop(IntPtr mpv)
    {
        while (!_disposed)
        {
            var eventPtr = MpvInterop.mpv_wait_event(mpv, -1); // block until event
            if (eventPtr == IntPtr.Zero) continue;

            var ev = Marshal.PtrToStructure<MpvEvent>(eventPtr);

            switch (ev.EventId)
            {
                case MpvEventId.Shutdown:
                    return;

                case MpvEventId.StartFile:
                    _waits.OnStartFile(ev.Data == IntPtr.Zero ? 0 : Marshal.ReadInt64(ev.Data)); // its only field
                    break;

                case MpvEventId.FileLoaded:
                    _logger.LogDebug("mpv: FileLoaded");
                    _waits.OnFileLoaded();
                    SetState(PlaybackState.Paused);
                    // The load is not done here — wait for PlaybackRestart which fires
                    // after --pause=yes is applied. Resolving here causes a race where our
                    // subsequent pause=no is overridden by mpv's own --pause option handling.
                    break;

                case MpvEventId.PlaybackRestart:
                    _logger.LogDebug("mpv: PlaybackRestart");
                    MpvDropTarget.RemoveIn(_videoHost); // mpv's window exists by now, maybe a new one
                    _waits.OnPlaybackRestart(PositionMs, IsFlagSet("seeking"), IsFlagSet("eof-reached"));
                    break;

                case MpvEventId.EndFile when ev.Data != IntPtr.Zero:
                    var endFile = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data);
                    _logger.LogDebug("mpv: EndFile reason={Reason}", endFile.Reason);
                    // EOF is handled by eof-reached property observer (keep-open=yes suppresses EndFile(Eof))
                    var loading = _waits.OnEndFile(endFile.PlaylistEntryId, endFile.Reason, endFile.PlaylistInsertId);
                    if (endFile.Reason is MpvEndFileReason.Eof or MpvEndFileReason.Stop or MpvEndFileReason.Quit)
                    {
                        SetState(PlaybackState.Stopped);
                    }
                    else if (endFile.Reason is MpvEndFileReason.Error)
                    {
                        var error = MpvInterop.GetErrorString(endFile.Error);
                        _logger.LogWarning("mpv could not play {Path}: {Error}", _currentFilePath, error);
                        SetState(PlaybackState.Stopped);
                        if (loading is { Task.IsCompleted: false }) _ = FailLoadAsync(loading, _currentFilePath, error);
                        else if (loading != null) // it was playing already
                        {
                            _stoppedAtMs = _lastPositionMs;
                            MediaFailed?.Invoke(this, error);
                        }
                    }
                    break;

                case MpvEventId.PropertyChange when ev.Data != IntPtr.Zero:
                    HandlePropertyChange(ev.ReplyUserdata, ev.Data);
                    break;
            }
        }
    }

    private void HandlePropertyChange(ulong obsId, IntPtr dataPtr)
    {
        var prop = Marshal.PtrToStructure<MpvEventProperty>(dataPtr);

        switch (obsId)
        {
            case ObsTimePos when prop.Format == MpvFormat.Double && prop.Data != IntPtr.Zero:
            {
                var secs = Marshal.PtrToStructure<double>(prop.Data);
                _lastPositionMs = (long)(secs * 1000);
                PositionChanged?.Invoke(this, new PositionChangedEventArgs(_lastPositionMs));
                break;
            }

            case ObsPause when prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero:
            {
                var isPaused = Marshal.PtrToStructure<int>(prop.Data) != 0;
                var newState = isPaused ? PlaybackState.Paused : _waitsForData ? PlaybackState.Buffering : PlaybackState.Playing;
                if (_state != newState)
                {
                    _logger.LogDebug("mpv: pause property={IsPaused} → {State}", isPaused, newState);
                    SetState(newState);
                }
                break;
            }

            case ObsWaitsForData when prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero:
            {
                _waitsForData = Marshal.PtrToStructure<int>(prop.Data) != 0;
                _logger.LogDebug("mpv: paused-for-cache={Waits}", _waitsForData);
                if (!_endsEarly && _state is (PlaybackState.Playing or PlaybackState.Buffering))
                    SetState(_waitsForData ? PlaybackState.Buffering : PlaybackState.Playing);
                break;
            }

            case ObsEofReached when prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero:
            {
                var isEof = Marshal.PtrToStructure<int>(prop.Data) != 0;
                if (isEof)
                {
                    _logger.LogDebug("mpv: eof-reached → MediaEnded");
                    if (DurationMs - _lastPositionMs > EndMarginMs)
                    {
                        _endsEarly = true;
                        SetState(PlaybackState.Buffering); // the device must not go on while this looks for the file
                        _ = EndEarlyAsync(_currentFilePath, _lastPositionMs);
                    }
                    else
                    {
                        SetState(PlaybackState.Stopped);
                        MediaEnded?.Invoke(this, EventArgs.Empty);
                    }
                }
                else if (_state == PlaybackState.Stopped && !IsIdle)
                {
                    SetState(PlaybackState.Paused); // seeked back from the last frame
                }
                break;
            }
        }
    }

    private volatile bool _endsEarly;
    private const int EndMarginMs = 10_000; // some files say a wrong length

    /// <summary>
    /// For mpv a drive or network folder that is gone is the end of the video. Then its place must stay, and the next one must not start.
    /// </summary>
    private async Task EndEarlyAsync(string? path, long positionMs)
    {
        var (stops, loads) = (Volatile.Read(ref _stops), Volatile.Read(ref _loads));
        var isGone = await IsGoneAsync(path, TimeSpan.FromSeconds(2));
        _endsEarly = false;
        if (stops != Volatile.Read(ref _stops) || loads != Volatile.Read(ref _loads)) return;
        SetState(PlaybackState.Stopped);
        if (!isGone)
        {
            MediaEnded?.Invoke(this, EventArgs.Empty);
            return;
        }
        _logger.LogWarning("The video broke off at {Position} ms: its file cannot be read", positionMs);
        MpvInterop.Command(_mpv, "stop"); // the next Play opens it again, at this place
        _stoppedAtMs = positionMs;
        MediaFailed?.Invoke(this, "its file cannot be read any more");
    }

    /// <summary>Also true when the answer takes too long, as with a network folder that is gone.</summary>
    internal static async Task<bool> IsGoneAsync(string? path, TimeSpan limit)
    {
        var canRead = Task.Run(() =>
        {
            try
            {
                using var file = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
                return file.ReadByte() >= 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        });
        return await Task.WhenAny(canRead, Task.Delay(limit)) != canRead || !await canRead;
    }

    private void SetState(PlaybackState state)
    {
        _state = state;
        StateChanged?.Invoke(this, new PlaybackStateChangedEventArgs(state));
    }

    // ── Live property updates (no restart needed) ─────────────────────────

    /// <summary>Sets an mpv property at runtime (for options that don't require VO/AO reinit).</summary>
    public void SetLiveProperty(string name, string value) =>
        MpvInterop.SetPropertyString(_mpv, name, value);

    /// <summary>Updates the standard scale filter.</summary>
    public void UpdateScale(string scale) =>
        MpvInterop.SetPropertyString(_mpv, "scale", scale);

    // ── GLSL shaders ──────────────────────────────────────────────────────

    /// <summary>
    /// Replaces the active GLSL shader list. Uses change-list append (one path at a time)
    /// to avoid the colon-separator conflict on Windows paths.
    /// </summary>
    public void SetGlslShaders(string[] shaderPaths)
    {
        // Clear existing shader list
        MpvInterop.Command(_mpv, "change-list", "glsl-shaders", "clr", "");
        foreach (var path in shaderPaths)
        {
            _logger.LogDebug("SetGlslShaders: append {Path}", path);
            MpvInterop.Command(_mpv, "change-list", "glsl-shaders", "append", path);
        }
    }

    /// <summary>
    /// Switches the active shader preset at runtime — no restart needed.
    /// Presets work via the glsl-shaders change-list command.
    /// </summary>
    public void UpdateShadersLive(GlslShaderPreset newPreset)
    {
        SetGlslShaders(GetShaderPaths(newPreset));
        _shaderPreset = newPreset;

        // Force a redraw so paused video reflects the new shader immediately.
        // Playing video picks up the new shader on the next frame automatically.
        if (_state == PlaybackState.Paused && _currentFilePath != null)
            MpvInterop.Command(_mpv, "seek", "0", "relative", "exact");

        _logger.LogInformation("Shaders updated live: {Preset}", newPreset);
    }

    /// <summary>
    /// Returns the absolute paths for the GLSL shader files in a given preset.
    /// Returns an empty array for presets that use no external GLSL files
    /// (None and MetalFxSpatial, which mpv does not know: no upscaling).
    /// </summary>
    public static string[] GetShaderPaths(GlslShaderPreset preset)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "Shaders", "Anime4K");
        string[] fileNames = preset switch
        {
            GlslShaderPreset.Sharpen =>
            [
                "CAS.glsl",
            ],
            GlslShaderPreset.FsrSpatial =>
            [
                "FSR.glsl",
            ],
            GlslShaderPreset.NIS =>
            [
                "NIS.glsl",
            ],
            GlslShaderPreset.RavuLite =>
            [
                "RAVU_Lite.glsl",
            ],
            GlslShaderPreset.FSRCNNX =>
            [
                "FSRCNNX.glsl",
            ],
            GlslShaderPreset.NLMeans =>
            [
                "nlmeans.glsl",
            ],
            GlslShaderPreset.Anime4KFast =>
            [
                "Anime4K_Clamp_Highlights.glsl",
                "Anime4K_Upscale_Denoise_CNN_x2_M.glsl",
                "Anime4K_AutoDownscalePre_x2.glsl",
                "Anime4K_AutoDownscalePre_x4.glsl",
                "Anime4K_Upscale_CNN_x2_S.glsl",
            ],
            GlslShaderPreset.Anime4KQuality =>
            [
                "Anime4K_Clamp_Highlights.glsl",
                "Anime4K_Restore_CNN_M.glsl",
                "Anime4K_Upscale_CNN_x2_M.glsl",
                "Anime4K_AutoDownscalePre_x2.glsl",
                "Anime4K_AutoDownscalePre_x4.glsl",
                "Anime4K_Upscale_CNN_x2_S.glsl",
            ],
            // Auto Fast: denoise + spatial upscale + sharpen. Any GPU.
            GlslShaderPreset.AutoFast =>
            [
                "nlmeans.glsl",
                "FSR.glsl",
                "CAS.glsl",
            ],
            // Auto Quality: denoise + CNN upscale + sharpen. Mid-range GPU.
            GlslShaderPreset.AutoQuality =>
            [
                "nlmeans.glsl",
                "FSRCNNX.glsl",
                "CAS.glsl",
            ],
            _ => [],  // None, MetalFxSpatial use no external GLSL files
        };
        return fileNames.Select(f => Path.Combine(dir, f)).ToArray();
    }

    /// <summary>Updates the volume-max cap. mpv's own volume stays, unless it is above the new cap.</summary>
    public void UpdateVolumeMax(int newMax)
    {
        if (newMax < 100) return;
        var level = MpvInterop.GetPropertyDouble(_mpv, "volume");
        _volumeMax = newMax;
        MpvInterop.SetPropertyString(_mpv, "volume-max", newMax.ToString());
        MpvInterop.SetPropertyString(_mpv, "volume", Math.Min(level, newMax).ToString("F0"));
    }

    // ── Track selection ───────────────────────────────────────────────────

    public List<MpvTrack> GetTracks()
    {
        var tracks = new List<MpvTrack>();
        var countStr = MpvInterop.GetPropertyString(_mpv, "track-list/count");
        if (!int.TryParse(countStr, out var n)) return tracks;
        for (int i = 0; i < n; i++)
        {
            var type  = MpvInterop.GetPropertyString(_mpv, $"track-list/{i}/type")     ?? "";
            var id    = MpvInterop.GetPropertyString(_mpv, $"track-list/{i}/id")       ?? "0";
            var title = MpvInterop.GetPropertyString(_mpv, $"track-list/{i}/title")    ?? "";
            var lang  = MpvInterop.GetPropertyString(_mpv, $"track-list/{i}/lang")     ?? "";
            var codec = MpvInterop.GetPropertyString(_mpv, $"track-list/{i}/codec")    ?? "";
            var sel   = MpvInterop.GetPropertyString(_mpv, $"track-list/{i}/selected") == "yes";
            if (int.TryParse(id, out var idInt))
                tracks.Add(new MpvTrack(type, idInt, title, lang, codec, sel));
        }
        return tracks;
    }

    public void SelectAudioTrack(int id)    => SetLiveProperty("aid", id.ToString());
    public void SelectSubtitleTrack(int id) => SetLiveProperty("sid", id.ToString());
    public void DisableSubtitles()          => SetLiveProperty("sid", "no");

    public void SetPitchCorrection(bool enabled)
    {
        SetLiveProperty("audio-pitch-correction", enabled ? "yes" : "no");
    }

    // ── Software render API (macOS) ──────────────────────────────────────

    private void CreateSoftwareRenderContext(IntPtr mpv)
    {
        var apiTypeStr = Marshal.StringToCoTaskMemUTF8("sw");
        try
        {
            var createParams = new MpvRenderParam[]
            {
                new() { Type = MpvRenderParamType.ApiType, Data = apiTypeStr },
                new() { Type = MpvRenderParamType.Invalid, Data = IntPtr.Zero }
            };

            int err = MpvInterop.mpv_render_context_create(out _renderCtx, mpv, createParams);
            if (err < 0)
            {
                _logger.LogError("mpv_render_context_create failed: {Error}", MpvInterop.GetErrorString(err));
                return;
            }

            _renderUpdateCallback = OnRenderUpdate;
            MpvInterop.mpv_render_context_set_update_callback(_renderCtx, _renderUpdateCallback, IntPtr.Zero);
            _logger.LogInformation("Software render context created successfully");
        }
        finally
        {
            Marshal.FreeCoTaskMem(apiTypeStr);
        }
    }

    private void OnRenderUpdate(IntPtr ctx)
    {
        FrameAvailable?.Invoke();
    }

    /// <summary>
    /// Renders the current video frame into the provided RGBA buffer.
    /// Called from MpvSoftwareVideoView.Render() on the UI thread.
    /// </summary>
    public bool RenderSoftwareFrame(IntPtr buffer, int width, int height, int stride)
    {
        if (!_renderLock.TryEnter()) return false; // being freed; the UI thread must not wait for that
        try { return RenderFrame(buffer, width, height, stride); }
        finally { _renderLock.Exit(); }
    }

    private bool RenderFrame(IntPtr buffer, int width, int height, int stride)
    {
        if (_renderCtx == IntPtr.Zero) return false;

        var sizeData = Marshal.AllocCoTaskMem(8);
        var fmtStr = Marshal.StringToCoTaskMemUTF8("rgba");
        var strideData = Marshal.AllocCoTaskMem(IntPtr.Size);

        try
        {
            Marshal.WriteInt32(sizeData, 0, width);
            Marshal.WriteInt32(sizeData, 4, height);
            Marshal.WriteIntPtr(strideData, (IntPtr)stride);

            var renderParams = new MpvRenderParam[]
            {
                new() { Type = MpvRenderParamType.SwSize,    Data = sizeData },
                new() { Type = MpvRenderParamType.SwFormat,  Data = fmtStr },
                new() { Type = MpvRenderParamType.SwStride,  Data = strideData },
                new() { Type = MpvRenderParamType.SwPointer, Data = buffer },
                new() { Type = MpvRenderParamType.Invalid,   Data = IntPtr.Zero }
            };

            int err = MpvInterop.mpv_render_context_render(_renderCtx, renderParams);
            if (err >= 0)
                MpvInterop.mpv_render_context_report_swap(_renderCtx);
            return err >= 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem(sizeData);
            Marshal.FreeCoTaskMem(fmtStr);
            Marshal.FreeCoTaskMem(strideData);
        }
    }

    // ── Dispose ───────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0) return;
        _disposed = true;
        _waits.End();

        // Free render context before destroying mpv
        lock (_renderLock)
        {
            if (_renderCtx != IntPtr.Zero)
            {
                MpvInterop.mpv_render_context_set_update_callback(_renderCtx, null, IntPtr.Zero);
                MpvInterop.mpv_render_context_free(_renderCtx);
                _renderCtx = IntPtr.Zero;
            }
        }

        _mpv.Use(MpvInterop.mpv_wakeup);   // wake up event loop so it sees _disposed
        _eventThread?.Join(TimeSpan.FromSeconds(2));
        _mpv.Dispose(); // destroys mpv now, or when the last call or a slow event loop is done with it
    }

    private static string DetectHardwareDecoder(string setting)
    {
        if (setting == "no") return "Software";
        if (OperatingSystem.IsWindows()) return "D3D11VA";
        if (OperatingSystem.IsMacOS())  return "VideoToolbox";
        return "VA-API";
    }
}
