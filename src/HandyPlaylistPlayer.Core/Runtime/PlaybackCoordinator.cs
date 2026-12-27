using System.Runtime.ExceptionServices;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Core.Runtime;

public class PlaybackCoordinator : IPlaybackCoordinator, IDisposable
{
    private readonly IFunscriptParser _parser;
    private readonly ILogger<PlaybackCoordinator> _logger;
    private readonly Lock _engineLock = new();
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private bool _isSeeking => Volatile.Read(ref _seeksDone) != Volatile.Read(ref _seekNumber);

    // Every play, pause, stop, load and emergency stop is a new intent. Work that awaited something checks that
    // its intent is still the latest before it moves the device, so a late play can never undo a stop.
    private int _intent;
    private volatile bool _playRequested;
    private int _stopCount;
    private int _connecting; // > 0 while ConnectDeviceAsync runs
    private CancellationTokenSource? _syncCts;
    private Task _syncTask = Task.CompletedTask;
    private volatile int _endingIntent = -1; // the play whose video is ending: a reconnect must not start the device for it
    private volatile bool _disconnecting;
    private readonly DevicePlace _place = new();
    private IMediaPlayer? _mediaPlayer;
    private IDeviceBackend? _deviceBackend;
    private volatile FunscriptDocument? _videoScript;

    /// <summary>
    /// A pattern lies over the video, which waits at its place with its own script. Every stop takes the pattern away, and
    /// then everything is as it was. Only a pause keeps it.
    /// </summary>
    private volatile ActivePattern? _pattern;
    private sealed record ActivePattern(FunscriptDocument Script, PatternClockMediaPlayer Clock);
    private readonly ScriptTransformPipeline _pipeline = new();
    private StreamingTickEngine? _tickEngine;

    // Gapless: pre-parsed next script (kept separate from active playback state)
    private string? _preparedScriptPath;
    private FunscriptDocument? _preparedScript;
    private (DateTime Changed, long Size) _preparedFile;

    /// <summary>To see that a script was changed after it was prepared.</summary>
    private static (DateTime, long) FileState(string path)
    {
        try { return new FileInfo(path) is { Exists: true } file ? (file.LastWriteTimeUtc, file.Length) : default; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
    }

    public PlaybackState State { get; private set; } = PlaybackState.Stopped;
    public long CurrentPositionMs => _pattern?.Clock.PositionMs ?? _mediaPlayer?.PositionMs ?? 0;
    public long DurationMs => _pattern?.Clock.DurationMs ?? _mediaPlayer?.DurationMs ?? 0;
    public DeviceConnectionState DeviceState => _deviceBackend?.ConnectionState ?? DeviceConnectionState.Disconnected;
    public bool IsStreamingMode => _deviceBackend?.IsStreamingMode ?? false;
    public FunscriptDocument? CurrentScript => _pattern is { } pattern ? pattern.Script : VideoScript;
    /// <summary>Not the script of a video that was removed: a later connect must not upload it.</summary>
    private FunscriptDocument? VideoScript => _isVideoForgotten ? null : _videoScript;
    /// <summary>Also while the pattern still loads: the video before it can go away without ending the pattern.</summary>
    public bool IsPatternMode => _pattern != null || Volatile.Read(ref _patternLoads) > 0;
    private int _patternLoads;
    public int StopCount => Volatile.Read(ref _stopCount);

    private double _playbackRate = 1.0;
    public double PlaybackRate
    {
        get => Volatile.Read(ref _playbackRate);
        set
        {
            Volatile.Write(ref _playbackRate, value);
            if (_pattern != null) return; // a pattern has its own clock
            _tickEngine?.UpdatePlaybackRate(value);
            _ = _deviceBackend?.SetPlaybackRateAsync(value);
        }
    }

    public TransformSettings TransformSettings
    {
        get => _pipeline.Settings;
        set
        {
            var newOffset = _pipeline.Settings.OffsetMs != value.OffsetMs;
            _pipeline.Settings = value;
            if (newOffset) _deviceBackend?.ResyncSoon();
            var engine = _tickEngine;
            if (engine != null)
            {
                engine.UpdateOffset(value.OffsetMs);
            }
        }
    }

    public event EventHandler<PlaybackState>? PlaybackStateChanged;
    public event EventHandler<long>? PositionChanged;
    public event EventHandler<DeviceConnectionState>? DeviceStateChanged;
    public event EventHandler? MediaEnded;
    public event EventHandler<string>? MediaFailed;
    public event EventHandler? ScriptSetupFailedChanged;

    private int _scriptSetupFailed;
    private volatile bool _startRefused; // the device took the script, but does not play it
    public bool ScriptSetupFailed
    {
        get => Volatile.Read(ref _scriptSetupFailed) != 0;
        private set
        {
            var now = value ? 1 : 0;
            if (Interlocked.Exchange(ref _scriptSetupFailed, now) != now) ScriptSetupFailedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public PlaybackCoordinator(IFunscriptParser parser, ILogger<PlaybackCoordinator> logger)
    {
        _parser = parser;
        _logger = logger;
    }

    public void SetMediaPlayer(IMediaPlayer mediaPlayer)
    {
        ArgumentNullException.ThrowIfNull(mediaPlayer);

        if (_mediaPlayer != null)
        {
            _mediaPlayer.StateChanged -= OnMediaStateChanged;
            _mediaPlayer.PositionChanged -= OnMediaPositionChanged;
            _mediaPlayer.MediaEnded -= OnMediaEnded;
            _mediaPlayer.MediaFailed -= OnMediaFailed;
        }

        _mediaPlayer = mediaPlayer;
        _mediaPlayer.StateChanged += OnMediaStateChanged;
        _mediaPlayer.PositionChanged += OnMediaPositionChanged;
        _mediaPlayer.MediaEnded += OnMediaEnded;
        _mediaPlayer.MediaFailed += OnMediaFailed;
    }

    public void SetDeviceBackend(IDeviceBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);

        if (_deviceBackend != null)
            _deviceBackend.ConnectionStateChanged -= OnDeviceStateChanged;

        if (!ReferenceEquals(_deviceBackend, backend)) _place.Lose();
        _deviceBackend = backend;
        _deviceBackend.ConnectionStateChanged += OnDeviceStateChanged;
    }

    private volatile bool _isVideoForgotten;

    public void ForgetVideo() => _isVideoForgotten = true;

    public async Task LoadAsync(string videoPath, string? scriptPath, CancellationToken ct = default)
    {
        if (_isVideoForgotten) _videoScript = null; // before the mark goes: it must not come back while this one opens
        _isVideoForgotten = false;
        if (_mediaPlayer == null) throw new InvalidOperationException("Media player not set");

        _logger.LogInformation("LoadAsync: video={Video}, script={Script}", videoPath, scriptPath ?? "(none)");

        CancelDeviceSync();
        var load = await OvertakeLoadAsync();
        await _loadLock.WaitAsync(ct);
        try
        {
            await StopCoreAsync();
            ScriptSetupFailed = _startRefused = false;
            _deviceHasPatternRate = false;
            _ = _deviceBackend?.SetPlaybackRateAsync(PlaybackRate);
            _videoScript = null; // if loading fails, the previous script must not drive the device
            _pipeline.Reset();

            Interlocked.Exchange(ref _opening, 1); // before the check, so that a newer load sees it or is seen here
            try
            {
                if (load == Volatile.Read(ref _loads)) await _mediaPlayer.LoadAsync(videoPath);
            }
            finally { Interlocked.Exchange(ref _opening, 0); }
            if (load != Volatile.Read(ref _loads)) return; // the user chose something else meanwhile

            if (scriptPath != null)
            {
                try
                {
                    var script = await ReadScriptInLoadAsync(scriptPath, () => load != Volatile.Read(ref _loads), ct);
                    if (load != Volatile.Read(ref _loads)) return; // the newer load has its own
                    _videoScript = script;
                    _logger.LogInformation("Loaded script with {Count} actions, deviceConnected={Conn}",
                        _videoScript?.Actions.Count, _deviceBackend?.ConnectionState);
                }
                catch (OperationCanceledException) when (load != Volatile.Read(ref _loads) && !ct.IsCancellationRequested)
                {
                    return; // a newer load did not wait for this file
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to parse funscript — video will still play without device control");
                    _videoScript = null;
                }

                // Clear prepared state regardless (used or not)
                _preparedScriptPath = null;
                _preparedScript = null;

                if (VideoScript is { } loaded && _deviceBackend?.ConnectionState == DeviceConnectionState.Connected)
                    await SetUpScriptInLoadAsync(loaded, () => load != Volatile.Read(ref _loads), ct);
            }
            else
            {
                _videoScript = null;
            }
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>
    /// The script, or the one prepared for it (gapless). The file is looked at and read beside the caller: a slow disk
    /// must hold up no playback event and no emergency stop. A newer load cancels the wait, not the read.
    /// </summary>
    private async Task<FunscriptDocument?> ReadScriptInLoadAsync(string path, Func<bool> isOvertaken, CancellationToken ct)
    {
        var (prepared, preparedFile) = (_preparedScriptPath == path ? _preparedScript : null, _preparedFile);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Volatile.Write(ref _waitInLoad, wait);
        try
        {
            if (isOvertaken()) return null;
            var read = Task.Run(async () => prepared != null && preparedFile == FileState(path)
                ? prepared : await _parser.ParseFileAsync(path, ct), ct);
            return await read.WaitAsync(wait.Token);
        }
        finally { Volatile.Write(ref _waitInLoad, null); }
    }

    /// <summary>
    /// A slow upload of the script must hold up neither this video nor the next one: after a moment the video goes on, and
    /// the device follows when it has its script.
    /// </summary>
    private async Task SetUpScriptInLoadAsync(FunscriptDocument script, Func<bool> isOvertaken, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Volatile.Write(ref _waitInLoad, limit);
        try
        {
            limit.CancelAfter(SetUpInLoadLimit);
            if (isOvertaken()) return;
            await SetUpScriptAsync(script, limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (isOvertaken()) return;
            _logger.LogWarning("The device does not have its script yet; the video goes on without it");
            _ = StartDeviceSync(CancellationToken.None); // begins when this load is done
        }
        finally { Volatile.Write(ref _waitInLoad, null); }
    }

    private CancellationTokenSource? _waitInLoad; // for the script file or its upload
    internal TimeSpan SetUpInLoadLimit { get; set; } = TimeSpan.FromSeconds(5);

    private int _loads;   // number of the newest load
    private int _opening; // 1 while the player opens a video

    /// <summary>A video that hangs while it opens, for example on a network folder, must not hold up the next one.</summary>
    private async Task<int> OvertakeLoadAsync()
    {
        var load = Interlocked.Increment(ref _loads);
        Cancel(Volatile.Read(ref _waitInLoad));
        if (Volatile.Read(ref _opening) == 1 && _mediaPlayer is { } player)
        {
            if (await CatchAsync(player.StopAsync) is { } error)
                _logger.LogWarning(error.SourceException, "Failed to end the load of the previous video");
        }
        return load;
    }

    public async Task PrepareNextAsync(string? scriptPath, CancellationToken ct = default)
    {
        if (scriptPath == null) return;

        try
        {
            // Parse outside the lock (IO-bound work)
            _logger.LogInformation("Pre-parsing next script: {Path}", scriptPath);
            // Beside the caller, as in LoadAsync: a slow disk must hold up no playback event.
            var (file, script) = await Task.Run(async () => (FileState(scriptPath), await _parser.ParseFileAsync(scriptPath, ct)), ct);
            _logger.LogInformation("Pre-parsed next script: {Count} actions ready", script.Actions.Count);

            // Atomically set both fields under the load lock to prevent races with LoadAsync
            await _loadLock.WaitAsync(ct);
            try
            {
                _preparedScriptPath = scriptPath;
                _preparedScript = script;
                _preparedFile = file;
            }
            finally
            {
                _loadLock.Release();
            }

            // For HSSP: pre-upload to hosting service (doesn't touch device, just caches the URL)
            if (!IsStreamingMode && _deviceBackend?.ConnectionState == DeviceConnectionState.Connected)
            {
                try
                {
                    await _deviceBackend.PreUploadScriptAsync(script, ct);
                    _logger.LogInformation("Pre-uploaded next script to hosting service");
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Pre-upload failed — will upload on load instead");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Pre-parse failed — will parse on load instead");
            _preparedScriptPath = null;
            _preparedScript = null;
        }
    }

    public async Task LoadPatternAsync(FunscriptDocument pattern, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _patternLoads);
        try { await LoadPatternCoreAsync(pattern, ct); }
        finally { Interlocked.Decrement(ref _patternLoads); }
    }

    private async Task LoadPatternCoreAsync(FunscriptDocument pattern, CancellationToken ct)
    {
        var (stops, load) = (StopCount, Volatile.Read(ref _loads));
        CancelDeviceSync();
        await _loadLock.WaitAsync(ct);
        try
        {
            if (IsOvertaken()) return;
            await StopCoreAsync(rewind: false);
            if (IsOvertaken()) return;
            ScriptSetupFailed = _startRefused = false;
            _pipeline.Reset();
            _pattern = new ActivePattern(pattern, new PatternClockMediaPlayer(pattern.DurationMs));
            if (IsOvertaken()) // a stop in this moment did not see it yet
            {
                LeavePattern();
                return;
            }
            _deviceHasPatternRate = true;
            _ = _deviceBackend?.SetPlaybackRateAsync(1.0);
            _logger.LogInformation("Loaded pattern with {Count} actions (duration={Duration}ms)", pattern.Actions.Count, pattern.DurationMs);

            if (_deviceBackend?.ConnectionState == DeviceConnectionState.Connected)
                await SetUpScriptInLoadAsync(pattern, IsOvertaken, ct);
        }
        finally
        {
            _loadLock.Release();
        }

        // What came after the click on the pattern wins: a stop, or another video.
        bool IsOvertaken() => stops != StopCount || load != Volatile.Read(ref _loads);
    }

    private volatile bool _deviceHasPatternRate;

    private ActivePattern? LeavePattern()
    {
        var pattern = Interlocked.Exchange(ref _pattern, null);
        if (pattern != null) ScriptSetupFailed = false; // that was about its script
        return pattern;
    }

    private volatile FunscriptDocument? _deviceScript; // the script that the device has; it plays that one, whatever the video

    /// <summary>Returns false when the device did not take the script. Playing tries it again.</summary>
    private async Task<bool> SetUpScriptAsync(FunscriptDocument script, CancellationToken ct)
    {
        _deviceScript = null;
        try
        {
            await _deviceBackend!.SetupScriptAsync(script, ct);
            _deviceScript = script;
            ScriptSetupFailed = _startRefused && DeviceShouldPlay && !IsStreamingMode;
            _logger.LogInformation("Script setup on device completed");
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to set up the script on the device");
            ScriptSetupFailed = ReferenceEquals(script, CurrentScript) && IsDeviceReady; // a lost connection has its own message
            return false;
        }
    }

    public async Task PlayAsync(FunscriptDocument? onlyThis = null)
    {
        _logger.LogInformation("PlayAsync called: hasMediaPlayer={HasMP}, hasScript={HasScript}, deviceConnected={DevConn}, isStreaming={IsStream}",
            _mediaPlayer != null, CurrentScript != null,
            _deviceBackend?.ConnectionState == DeviceConnectionState.Connected,
            IsStreamingMode);

        if (_mediaPlayer == null && !IsPatternOnlyMode()) return;

        int intent;
        if (onlyThis == null) intent = NewIntent(play: true);
        else
        {
            // Asked under the lock: a video that is being opened has it, and must not start because of this.
            var stops = StopCount;
            await _loadLock.WaitAsync();
            try
            {
                if (StopCount != stops || !ReferenceEquals(_pattern?.Script, onlyThis)) return;
                intent = NewIntent(play: true);
            }
            finally { _loadLock.Release(); }
        }

        // Play pressed while a video is still loading takes effect once it is loaded.
        await _loadLock.WaitAsync();
        _loadLock.Release();
        var pattern = _pattern;
        if (onlyThis != null && !ReferenceEquals(pattern?.Script, onlyThis)) return;
        if (!IsLatest(intent)) return;
        if (pattern == null && _isVideoForgotten) return; // also a Play that waited for a pattern that was stopped

        if (pattern != null)
        {
            await pattern.Clock.PlayAsync();
            _ = StopWhenPatternEndsAsync(pattern.Clock, intent);
        }
        else if (_mediaPlayer != null)
        {
            try { await _mediaPlayer.PlayAsync(); }
            catch
            {
                // Nothing plays. What played before the call keeps its request: its device must still be stopped.
                if (IsLatest(intent) && State is not (PlaybackState.Playing or PlaybackState.Buffering)) _playRequested = false;
                throw;
            }
            // A pause or stop that ran just before this call must win.
            if (!_playRequested || _pattern != null) await _mediaPlayer.PauseAsync();
        }
        if (!IsLatest(intent)) return; // stopped
        _isEmergencyStopped = false; // only now: after a play that failed, a pause must not move the device
        if (!DeviceShouldPlay) return; // already at the end

        // Before the device: a reconnect that finishes right now starts the device only when the state is "playing".
        SetState(PlaybackState.Playing);

        await DeviceStopped(); // the stop of a seek that runs now would end this start
        var sync = Volatile.Read(ref _syncTask);
        if (!IsDeviceReady)
            _logger.LogWarning("Device playback NOT started: connected={Conn}, hasScript={Script}",
                _deviceBackend?.ConnectionState, CurrentScript != null);
        else if (!sync.IsCompleted && !_syncWaits)
            _ = StartDeviceAfterSyncAsync(sync, intent); // the script is not on the device yet
        else if (_syncWaits || (!await StartDeviceAsync(intent) && IsLatest(intent)))
            _ = StartDeviceSync(); // refused: the device gets its script again in the background, and then a new start
    }

    public async Task PauseAsync()
    {
        _logger.LogInformation("PauseAsync called: isStreaming={IsStream}", IsStreamingMode);
        Interlocked.Increment(ref _stopCount);
        var intent = NewIntent(play: false);
        var (engineStop, deviceStop) = StopDeviceAtOnce();
        var down = MoveStreamDownAtOnce(deviceStop, intent);
        if (down != null) _moveDown = down;

        var mediaError = await CatchAsync(async () =>
        {
            if (_pattern is { } pattern)
                await pattern.Clock.PauseAsync();
            else if (_mediaPlayer != null)
            {
                await _mediaPlayer.PauseAsync();
            }
        });

        await engineStop;
        // Before the device answers: until then the button would still say "playing", and Play would pause once more.
        if (IsLatest(intent)) SetState(PlaybackState.Paused);

        if (deviceStop != null)
        {
            try
            {
                await deviceStop;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stop device playback");
            }
        }

        // Not awaited: with HSSP it takes a moment, and the pause is done.
        if (down == null && IsLatest(intent) && _deviceBackend?.ConnectionState == DeviceConnectionState.Connected)
            _moveDown = LogAsync(MoveToBottomAsync(intent));
        mediaError?.Throw();
    }

    private Task _moveDown = Task.CompletedTask;

    public Task PauseAndMoveDownAsync()
    {
        _isEmergencyStopped = false; // the user asks for this move
        return PauseAsync();
    }

    public async Task PauseForSleepAsync(bool isBusy)
    {
        // A play that still waits for its video or script counts too: else it starts when the computer is awake again.
        if (!isBusy && !_playRequested && State is not (PlaybackState.Playing or PlaybackState.Buffering)
            && DeviceStopped().IsCompleted)
        {
            Interlocked.Increment(ref _stopCount); // whatever still opens stays paused; the device does not move for it
            return;
        }
        _logger.LogInformation("Pause: the computer goes to sleep, or a page hides the video");
        await PauseAsync();
        await _moveDown; // half sent, the rest would come after the sleep
    }

    /// <summary>
    /// True when the device is connected, so the caller can stop it and wait for that. In HSSP the device plays the
    /// script by itself and can go on moving while the connection is lost, or after a
    /// disconnect whose stop did not arrive: then the stop is sent here, not awaited,
    /// because without a network it takes seconds and the video must stop at once.
    /// </summary>
    private bool IsConnectedForStop()
    {
        if (_deviceBackend is not { } device) return false;
        var state = device.ConnectionState; // read once: it can change at any moment
        if (state == DeviceConnectionState.Connected) return true;
        if (!IsStreamingMode)
            _ = CatchAsync(() => device.StopPlaybackAsync());
        return false;
    }

    /// <summary>
    /// The device has its stop before the player is asked: a video on a network folder that hangs answers late or never.
    /// The engine sends nothing from here on; its last tick can still wait for the player, so it is awaited later.
    /// With HDSP too the device is told: a move that failed must not be sent again now.
    /// </summary>
    private (Task EngineStop, Task? DeviceStop) StopDeviceAtOnce() =>
        (StopStreamingEngineAsync(), IsConnectedForStop() ? StopDeviceBeforeTheNextStartAsync() : null);

    /// <summary>With HDSP the running stroke only ends with a new move, so that move does not wait for the player.</summary>
    private Task? MoveStreamDownAtOnce(Task? deviceStop, int intent) =>
        IsStreamingMode && deviceStop != null ? LogAsync(MoveToBottomAsync(intent)) : null;

    public Task StopAsync()
    {
        Interlocked.Increment(ref _stopCount);
        return StopCoreAsync();
    }

    private async Task StopCoreAsync(bool rewind = true)
    {
        _logger.LogInformation("StopAsync called: isStreaming={IsStream}", IsStreamingMode);
        var intent = NewIntent(play: false);
        var pattern = LeavePattern(); // at once: a play that comes now is for the video
        var (engineStop, deviceStop) = StopDeviceAtOnce();
        var down = MoveStreamDownAtOnce(deviceStop, intent);

        // Pause + seek to 0 instead of stop — keeps the first frame visible instead of going to black
        var mediaError = await CatchAsync(async () =>
        {
            if (pattern != null)
                await pattern.Clock.PauseAsync(); // the video waits at its place already
            else if (_mediaPlayer != null)
            {
                await _mediaPlayer.PauseAsync();
                if (!rewind) return;
                // Not awaited: on a slow video the device would go on moving until the seek is done.
                var seek = _mediaPlayer.SeekAsync(0);
                if (seek.IsCompleted) await seek;
            }
        });

        await engineStop;
        if (IsLatest(intent)) SetState(PlaybackState.Stopped); // before the device answers, as at a pause

        if (deviceStop != null)
        {
            var isConnected = _deviceBackend?.ConnectionState == DeviceConnectionState.Connected;
            try
            {
                await deviceStop;
                // Send device to bottom position on stop (not when an emergency stop or a new play came in between)
                if (isConnected && down == null) await MoveToBottomAsync(intent);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stop device playback");
            }
        }

        if (down != null) await down;
        if (IsLatest(intent)) _pipeline.Reset();
        mediaError?.Throw();
    }

    public async Task EmergencyStopAsync()
    {
        _logger.LogWarning("Emergency stop triggered on coordinator");
        Interlocked.Increment(ref _stopCount);
        _isEmergencyStopped = true;
        NewIntent(play: false);
        var pattern = LeavePattern();

        // Device first: stopping physical motion is the point of an emergency stop, so neither the tick engine
        // nor the media player may prevent it. Every step is isolated; one failure never skips the next.
        // The engine sends nothing from here on. Its last tick can still wait for the video engine: that is awaited later.
        var engineStop = CatchAsync(StopStreamingEngineAsync);
        _place.Lose();

        // Use device-level emergency stop (more aggressive than normal stop). Attempted in every connection
        // state: the device may be moving either way. The backend skips it after a clean disconnect.
        // Not awaited yet: on a dead network it can take seconds, and the video must stop at once.
        var device = _deviceBackend;
        var deviceStop = device != null ? CatchAsync(device.EmergencyStopAsync) : null;

        if (pattern != null) await pattern.Clock.StopAsync();

        if (_mediaPlayer != null)
        {
            try
            {
                await _mediaPlayer.StopAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stop media player during emergency stop");
            }
        }

        if (await engineStop is { } engineError)
            _logger.LogError(engineError.SourceException, "Failed to stop streaming engine during emergency stop");
        _place.Lose();
        _pipeline.Reset();
        SetState(PlaybackState.Stopped);

        if (deviceStop != null && await deviceStop is { } deviceError)
            _logger.LogError(deviceError.SourceException, "Failed to emergency stop device");
    }

    /// <summary>The pattern clock has no end event, so playback would stay "playing" with a silent device.</summary>
    private async Task StopWhenPatternEndsAsync(PatternClockMediaPlayer clock, int intent)
    {
        if (clock.DurationMs <= 0) return;
        try
        {
            while (IsLatest(intent) && clock.PositionMs < clock.DurationMs)
                await Task.Delay((int)Math.Clamp(clock.DurationMs - clock.PositionMs, 10, 1000));
            if (IsLatest(intent))
                await StopCoreAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop at the end of the pattern");
        }
    }

    private int NewIntent(bool play)
    {
        if (!play && _startRefused) ScriptSetupFailed = _startRefused = false; // nothing is asked of the device any more
        _playRequested = play;
        return Interlocked.Increment(ref _intent);
    }

    private bool IsLatest(int intent) => Volatile.Read(ref _intent) == intent;

    /// <summary>Runs a step that may fail without skipping the steps after it; the caller handles the error.</summary>
    private static async Task<ExceptionDispatchInfo?> CatchAsync(Func<Task> step)
    {
        try { await step(); return null; }
        catch (Exception ex) { return ExceptionDispatchInfo.Capture(ex); }
    }

    public async Task SeekAsync(long positionMs)
    {
        _logger.LogInformation("SeekAsync: position={Position}ms, isStreaming={IsStream}", positionMs, IsStreamingMode);

        var intent = Volatile.Read(ref _intent);
        Interlocked.Exchange(ref _seekIntent, intent);
        var seek = Interlocked.Increment(ref _seekNumber); // from here on: no resync, and no start by anything else
        try
        {
            // The device plays the script by itself: it must not go on at the old place while a slow video seeks.
            // Only when playing: seeking while paused or stopped just shows another frame.
            if (DevicePlaysTheScript) StopDeviceUntilTheVideoGoesOn();
            // HDSP: a move that failed is sent again until a newer one follows, and at the new place maybe none does.
            // Not while paused: there it would end the sends of the way down, and the running stroke would be finished.
            else if (IsStreamingMode && DeviceShouldPlay && _deviceBackend is { } streamed) _ = CatchAsync(() => streamed.StopPlaybackAsync());

            if (_pattern is { } pattern)
                await pattern.Clock.SeekAsync(positionMs);
            else if (_mediaPlayer != null)
            {
                await _mediaPlayer.SeekAsync(positionMs);
            }

            // Only before a start: while paused, the time on screen must not wait for the device.
            if (DeviceShouldPlay && seek == Volatile.Read(ref _seekNumber)) await DeviceStopped(); // a late stop would end the new start
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to seek"); // the device goes on where the video is
        }
        finally
        {
            int done;
            while ((done = Volatile.Read(ref _seeksDone)) < seek && Interlocked.CompareExchange(ref _seeksDone, seek, done) != done) { }
        }

        if (seek != Volatile.Read(ref _seekNumber)) return; // that one starts the device, at the right place
        ShowWhetherTheVideoWaits();
        // The streaming engine follows the video by itself.
        var left = Interlocked.CompareExchange(ref _startAfterSeek, -1, intent) == intent;
        if ((left || DevicePlaysTheScript) && !await StartDeviceAsync(intent) && IsLatest(intent)) _ = StartDeviceSync();
    }

    private int _seekNumber; // the newest seek
    private int _seeksDone;  // the newest seek that is done
    private readonly Lock _deviceStopLock = new();
    private Task _deviceStop = Task.CompletedTask; // the stops for a seek or a video that waits; never fails

    private bool DevicePlaysTheScript => DeviceShouldPlay && State is (PlaybackState.Playing or PlaybackState.Buffering)
        && !IsStreamingMode && IsDeviceReady && DeviceHasScript;

    /// <summary>
    /// Every start waits for this stop, so it is made known before it is sent. The video can go on at any moment on another
    /// thread: a start that did not know of the stop would come first, and the device would stand still beside the video.
    /// </summary>
    /// <param name="playThatWaits">The play that starts the device again when the video goes on after waiting for data.</param>
    private void StopDeviceUntilTheVideoGoesOn(int? playThatWaits = null)
    {
        if (playThatWaits != null) Interlocked.Exchange(ref _startAfterWait, -1);
        var done = AnnounceDeviceStop();
        if (playThatWaits is { } play) Interlocked.Exchange(ref _startAfterWait, play);
        _ = SendAsync();

        async Task SendAsync()
        {
            await CatchAsync(() => _deviceBackend!.StopPlaybackAsync());
            done.SetResult();
        }
    }

    private TaskCompletionSource AnnounceDeviceStop()
    {
        var done = new TaskCompletionSource();
        lock (_deviceStopLock) _deviceStop = _deviceStop.IsCompleted ? done.Task : Task.WhenAll(_deviceStop, done.Task);
        return done;
    }

    /// <summary>The stop of a pause or stop: a Play that follows it must not reach the server first.</summary>
    private async Task StopDeviceBeforeTheNextStartAsync()
    {
        var done = AnnounceDeviceStop();
        try { await _deviceBackend!.StopPlaybackAsync(); }
        finally { done.SetResult(); }
    }

    private Task DeviceStopped()
    {
        lock (_deviceStopLock) return _deviceStop;
    }

    public async Task ConnectDeviceAsync(CancellationToken ct = default)
    {
        if (_deviceBackend == null) throw new InvalidOperationException("Device backend not set");

        _logger.LogInformation("ConnectDeviceAsync called: isStreaming={IsStream}, hasScript={HasScript}",
            IsStreamingMode, CurrentScript != null);

        Interlocked.Increment(ref _connecting);
        try
        {
            await StopStreamingEngineAsync(); // the protocol can change with this connect
            await _deviceBackend.ConnectAsync(ct);
            _logger.LogInformation("ConnectDeviceAsync: device state after connect = {State}", _deviceBackend.ConnectionState);
            _ = StartDeviceSync(ct); // can take as long as the video when the script does not arrive
        }
        finally
        {
            Interlocked.Decrement(ref _connecting);
        }
    }

    /// <summary>
    /// Brings a device that just (re)connected in line with the player: stops a device that went on with its
    /// script, loads the current script, and starts it when the video plays. Runs beside the
    /// player, so a slow network blocks neither Play nor opening another video.
    /// </summary>
    private async Task StartDeviceSync(CancellationToken ct = default)
    {
        using var sync = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Cancel(Interlocked.Exchange(ref _syncCts, sync));
        // Visible to PlayAsync before the first step runs.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _syncTask, done.Task);
        try { await SyncDeviceAsync(sync); }
        finally
        {
            Interlocked.CompareExchange(ref _syncCts, null, sync);
            done.SetResult();
        }
    }

    private const int SyncAttempts = 5;
    private volatile bool _syncWaits;

    private async Task SyncDeviceAsync(CancellationTokenSource sync)
    {
        var intent = Volatile.Read(ref _intent);
        try
        {
            // Always: the device can still play the script of another video.
            if (!IsStreamingMode && _deviceBackend is { } device)
                await device.StopPlaybackAsync(CancellationToken.None);

            // Not between the steps of loading another video.
            await _loadLock.WaitAsync(sync.Token);
            _loadLock.Release();

            for (var attempt = 1; IsDeviceReady; attempt++)
            {
                if (await SetUpAndStartAsync(intent, sync.Token)) return;
                // Once is no reason for a message: the next attempt comes soon.
                if (attempt > 1 && DeviceHasScript && IsDeviceReady && DeviceShouldPlay && IsLatest(intent)) ScriptSetupFailed = _startRefused = true;
                // While the video plays, go on: the internet can be away for longer. Otherwise the next play tries again.
                if (attempt >= SyncAttempts && !(DeviceShouldPlay && IsLatest(intent))) return;
                _syncWaits = true; // a play in this time begins a new sync
                try { await Task.Delay(SyncRetryDelay * (1 << Math.Min(attempt - 1, SyncAttempts - 1)), sync.Token); }
                finally { _syncWaits = false; }
            }
        }
        catch (OperationCanceledException) when (sync.IsCancellationRequested)
        {
            _logger.LogDebug("Device sync cancelled: another video, another connect or a disconnect came first");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to stop the device after it connected");
        }
    }

    /// <summary>First wait before a failed script setup or start is tried again; it doubles every time.</summary>
    internal TimeSpan SyncRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    private async Task<bool> SetUpAndStartAsync(int intent, CancellationToken ct)
    {
        if (CurrentScript is not { } script || !await SetUpScriptAsync(script, ct)) return false;

        // A play that came after this sync began starts the device itself, see PlayAsync.
        if (!IsLatest(intent) || !DeviceShouldPlay || State is not (PlaybackState.Playing or PlaybackState.Buffering)
            || (_mediaPlayer == null && !IsPatternOnlyMode())) return true;
        return await StartDeviceAsync(intent);
    }

    private void CancelDeviceSync() => Cancel(Volatile.Read(ref _syncCts));

    private static void Cancel(CancellationTokenSource? sync)
    {
        try { sync?.Cancel(); }
        catch (ObjectDisposedException) { /* just finished */ }
    }

    private bool DeviceShouldPlay => _playRequested && _endingIntent != Volatile.Read(ref _intent);
    private bool IsDeviceReady => !_disconnecting && _deviceBackend?.ConnectionState == DeviceConnectionState.Connected && CurrentScript != null;

    /// <summary>In HDSP the app streams the positions itself.</summary>
    private bool DeviceHasScript => IsStreamingMode || (_deviceScript != null && ReferenceEquals(_deviceScript, CurrentScript));

    /// <summary>A stop, a disconnect or the end of the video that came during a start must win.</summary>
    private async Task StopIfNotWantedAsync(IDeviceBackend device, int intent)
    {
        if (!DeviceShouldPlay || _disconnecting || device.ConnectionState == DeviceConnectionState.Disconnected)
            await device.StopPlaybackAsync();
        else if (IsVideoWaiting)
        {
            intent = Volatile.Read(ref _intent); // a newer play can wait for the video too: leave the start to that one
            StopDeviceUntilTheVideoGoesOn(intent); // the next start waits for it
            await DeviceStopped();
            // The video can have gone on just before this stop. Then nothing else starts the device again.
            if (!_videoWaits && Interlocked.CompareExchange(ref _startAfterWait, -1, intent) == intent)
                await StartAfterWaitAsync(intent);
        }
    }

    /// <summary>
    /// Starts the device at the current position. A stop or disconnect that came just before still wins.
    /// Returns false only when the device refused, so that trying again makes sense.
    /// </summary>
    private async Task<bool> StartDeviceAsync(int intent)
    {
        if (!IsLatest(intent) || !DeviceShouldPlay || !IsDeviceReady || _deviceBackend is not { } device) return true;
        if (!DeviceHasScript) return false; // it would play the script of another video
        if (_deviceHasPatternRate && _pattern == null)
        {
            _deviceHasPatternRate = false;
            _ = device.SetPlaybackRateAsync(PlaybackRate);
        }
        try
        {
            if (IsStreamingMode)
            {
                _logger.LogInformation("Starting streaming tick engine (HDSP mode)");
                StartStreamingEngine(intent);
                ScriptSetupFailed = _startRefused = false;
                return true;
            }

            if (IsLeftForLater(intent)) return true;
            // With a negative offset the script starts later than the video. The device cannot start before 0.
            while (CurrentPositionMs + TransformSettings.OffsetMs is < 0 and var early
                   && IsLatest(intent) && DeviceShouldPlay && IsDeviceReady && !IsLeftForLater(intent))
                await Task.Delay((int)Math.Clamp(-early, 5, 50));
            var pos = Math.Max(0, CurrentPositionMs + TransformSettings.OffsetMs); // can wait for the video engine, so before the check
            if (!IsLatest(intent) || !DeviceShouldPlay || !IsDeviceReady || IsLeftForLater(intent)) return true;
            _logger.LogInformation("Starting device playback (HSSP) at {Position}ms (offset={Offset}ms)", pos, TransformSettings.OffsetMs);
            _place.Lose(); // the device plays the script itself
            await device.StartPlaybackAsync(pos);
            ScriptSetupFailed = _startRefused = false;
            await StopIfNotWantedAsync(device, intent);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start device playback");
            return false;
        }
    }

    private int _seekIntent = -1;    // the play in which the running seek began
    private int _startAfterSeek = -1; // the play whose start was left to that seek

    /// <summary>During a seek the video is not there yet: the end of the seek starts the device.</summary>
    private bool IsLeftToSeek(int intent)
    {
        if (!_isSeeking || Volatile.Read(ref _seekIntent) != intent) return false;
        Interlocked.Exchange(ref _startAfterSeek, intent);
        // When it just ended, it may not have seen this. Then take the start back, so that it happens exactly once.
        return _isSeeking || Interlocked.CompareExchange(ref _startAfterSeek, -1, intent) != intent;
    }

    private volatile bool _videoWaits; // for data, for example from a slow network folder
    private int _startAfterWait = -1;  // the play whose start was left to the moment that the video goes on

    private bool IsVideoWaiting => _videoWaits && _pattern == null;

    private bool IsLeftForLater(int intent)
    {
        if (IsLeftToSeek(intent)) return true;
        if (!IsVideoWaiting) return false;
        Interlocked.Exchange(ref _startAfterWait, intent);
        return _videoWaits || Interlocked.CompareExchange(ref _startAfterWait, -1, intent) != intent; // the same
    }

    private async Task StartAfterWaitAsync(int intent)
    {
        await DeviceStopped(); // a late stop would end the new start
        if (!await StartDeviceAsync(intent) && IsLatest(intent)) _ = StartDeviceSync();
    }

    private void ShowWhetherTheVideoWaits()
    {
        if (State == PlaybackState.Playing && IsVideoWaiting) SetState(PlaybackState.Buffering);
        else if (State == PlaybackState.Buffering && !IsVideoWaiting) SetState(PlaybackState.Playing);
    }

    private async Task StartDeviceAfterSyncAsync(Task sync, int intent)
    {
        await sync; // never throws
        if (!ReferenceEquals(Volatile.Read(ref _syncTask), sync)) return; // a newer sync sets up the script and starts the device
        if (DeviceShouldPlay && !await StartDeviceAsync(intent) && IsLatest(intent)) await StartDeviceSync();
    }

    public async Task DisconnectDeviceAsync()
    {
        _disconnecting = true; // a play that waits for the sync must not start the device now
        try
        {
            CancelDeviceSync();
            await StopStreamingEngineAsync();
            if (_deviceBackend != null)
                await _deviceBackend.DisconnectAsync();
        }
        finally
        {
            ScriptSetupFailed = _startRefused = false;
            _disconnecting = false;
        }
    }

    private void StartStreamingEngine(int intent)
    {
        lock (_engineLock)
        {
            // Checked under the lock that StopStreamingEngineAsync takes: a stop, a disconnect or the end of the video
            // either sees this engine or prevents it.
            if (!IsLatest(intent) || !DeviceShouldPlay || !IsDeviceReady) return;

            if (_tickEngine != null)
            {
                _tickEngine.Stop();
                _tickEngine.Dispose();
                _tickEngine = null;
            }

            var pattern = _pattern;
            var clockSource = pattern?.Clock ?? _mediaPlayer;
            var script = pattern?.Script ?? VideoScript;
            if (clockSource == null || _deviceBackend == null || script == null) return;

            _tickEngine = new StreamingTickEngine(
                clockSource, _deviceBackend, script, _pipeline, _logger, tickRateMs: 10)
            {
                Place = _place
            };
            _tickEngine.UpdateOffset(TransformSettings.OffsetMs);
            _tickEngine.UpdatePlaybackRate(pattern != null ? 1.0 : PlaybackRate);
            _ = _tickEngine.StartAsync();
            _logger.LogInformation("Started streaming tick engine");
        }
    }

    private async Task StopStreamingEngineAsync()
    {
        StreamingTickEngine? engine;
        lock (_engineLock) engine = _tickEngine;
        if (engine == null) return;

        // StopAsync crosses the send gate before returning its task.
        // Another stop must be able to find the engine until then.
        var stopping = engine.StopAsync();
        bool ownsDisposal;
        lock (_engineLock)
        {
            ownsDisposal = ReferenceEquals(_tickEngine, engine);
            if (ownsDisposal) _tickEngine = null;
        }
        await stopping;
        if (ownsDisposal) engine.Dispose();
    }

    /// <summary>Something else moves the device, such as the calibration.</summary>
    public void DeviceMovesElsewhere() => _place.Lose();

    /// <summary>The user asks for it, or the calibration ends.</summary>
    public Task MoveToBottomAsync()
    {
        _isEmergencyStopped = false;
        return MoveToBottomAsync(Volatile.Read(ref _intent));
    }

    private volatile bool _isEmergencyStopped; // until the next play: opening or closing a video must not move the device

    /// <param name="intent">Of the stop that asks for it: after an emergency stop or a play it is not sent any more.</param>
    private async Task MoveToBottomAsync(int intent)
    {
        if (_deviceBackend is not { } device || _isEmergencyStopped) return;
        // One that is on its way could arrive after this one, and the device would stay up.
        var earlier = device.MovesAnsweredAsync();
        if (!earlier.IsCompleted) await Task.WhenAny(earlier, Task.Delay(EarlierMovesMs));
        if (!IsLatest(intent) || _disconnecting || device.ConnectionState == DeviceConnectionState.Disconnected) return;
        var ms = IsStreamingMode ? TransformSettings.MoveToBottomMs : 500; // HSSP has no speed limit
        _place.MovesTo(0, ms);
        try { await device.SendPositionAsync(0, ms); }
        catch { _place.Lose(); throw; }
        // An emergency stop or a play came in between, or the script plays: then nobody knows which move was the last one.
        if (!IsLatest(intent) || DeviceShouldPlay) _place.Lose();
        if (!earlier.IsCompleted) _ = LogAsync(MoveToBottomAgainAsync(device, intent, ms, earlier));
    }

    private const int EarlierMovesMs = 1000;

    /// <summary>Once, when the last of the earlier moves is answered or lost, and only when nothing newer came.</summary>
    private async Task MoveToBottomAgainAsync(IDeviceBackend device, int intent, int ms, Task earlier)
    {
        await Task.WhenAny(earlier); // does not throw when one is lost
        if (IsLatest(intent) && !DeviceShouldPlay && ReferenceEquals(device, _deviceBackend)
            && !_disconnecting && device.ConnectionState != DeviceConnectionState.Disconnected) await device.SendPositionAsync(0, ms);
    }

    private async Task LogAsync(Task move)
    {
        try { await move; }
        catch (Exception ex) { _logger.LogWarning(ex, "The device could not be sent down"); }
    }

    private bool IsPatternOnlyMode() => _pattern != null;

    private void SetState(PlaybackState state)
    {
        State = state;
        PlaybackStateChanged?.Invoke(this, state);
    }

    private void OnMediaStateChanged(object? sender, PlaybackStateChangedEventArgs e)
    {
        _videoWaits = e.State == PlaybackState.Buffering;
        // Pattern playback owns the state, and the end of a seek looks at it itself.
        if (_pattern != null) return;
        if (!_isSeeking && e.State is (PlaybackState.Buffering or PlaybackState.Playing)) ShowWhetherTheVideoWaits();

        var intent = Volatile.Read(ref _intent);
        if (_videoWaits)
        {
            // In HSSP the device plays by itself: it would go on without the video.
            if (_isSeeking || !DevicePlaysTheScript) return;
            StopDeviceUntilTheVideoGoesOn(intent);
        }
        else if (e.State == PlaybackState.Playing && Interlocked.CompareExchange(ref _startAfterWait, -1, intent) == intent)
            _ = StartAfterWaitAsync(intent);
    }

    private void OnMediaPositionChanged(object? sender, PositionChangedEventArgs e)
    {
        if (_pattern != null) return;

        PositionChanged?.Invoke(this, e.PositionMs);

        // HSSP: forward position for periodic resync / drift detection
        // Not during a seek: the device is stopped until the video is there.
        if (!_isSeeking && !IsStreamingMode && State == PlaybackState.Playing
            && _deviceBackend?.ConnectionState == DeviceConnectionState.Connected)
        {
            _ = _deviceBackend.ResyncAsync(Math.Max(0, e.PositionMs + TransformSettings.OffsetMs));
        }
    }

    private void OnMediaEnded(object? sender, EventArgs e) => _ = EndMediaAsync(() => MediaEnded?.Invoke(this, EventArgs.Empty), isFailure: false);

    /// <summary>The video broke off, for example because its network folder is gone. The device must not play on alone.</summary>
    private void OnMediaFailed(object? sender, string error) => _ = EndMediaAsync(() => MediaFailed?.Invoke(this, error), isFailure: true);

    private async Task EndMediaAsync(Action tell, bool isFailure)
    {
        if (_pattern != null) return;
        // The end came just after a pause or a stop: the device has its stop already, and the next video must not start.
        if (!_playRequested)
        {
            if (!isFailure) return;
            if (State != PlaybackState.Stopped) SetState(PlaybackState.Stopped);
            tell();
            return;
        }

        var intent = Volatile.Read(ref _intent);
        _endingIntent = intent;
        await StopStreamingEngineAsync();

        if (IsConnectedForStop())
        {
            try
            {
                // HSSP: the device plays by itself. HDSP: a move that failed must not be sent again.
                await _deviceBackend!.StopPlaybackAsync();
                // Send device to bottom position
                await MoveToBottomAsync(intent);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stop device on media end");
            }
        }

        // The user already started, stopped or loaded something else: don't stop that or skip a queue item.
        if (!IsLatest(intent)) return;

        _playRequested = false;
        SetState(PlaybackState.Stopped);
        tell();
    }

    private async Task StopPatternOfAGoneDeviceAsync()
    {
        Interlocked.Increment(ref _stopCount); // whoever waits to play the pattern does not
        try { await StopCoreAsync(rewind: false); } // a video that the pattern is about to replace keeps its place
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to stop the pattern after the device was gone"); }
    }

    private void OnDeviceStateChanged(object? sender, DeviceConnectionState state)
    {
        if (_deviceBackend is { } device && device.ConnectionState != state) return; // overtaken by a newer state
        if (state != DeviceConnectionState.Connected)
        {
            _deviceScript = null; // it can be restarted by now
            _place.Lose();
            _ = StopStreamingEngineAsync(); // the next connection starts a new one
            // Nothing on screen shows a pattern move: after the next connection the device must not start by itself.
            // Also when the connection is only lost: the device can have been switched off to stop it.
            // Also one that is loaded and not yet played, or paused.
            if (Volatile.Read(ref _patternLoads) > 0 || _pattern != null)
                _ = StopPatternOfAGoneDeviceAsync();
        }
        DeviceStateChanged?.Invoke(this, state);
        // The backend reconnected by itself. ConnectDeviceAsync does this step on its own.
        if (state == DeviceConnectionState.Connected && Volatile.Read(ref _connecting) == 0)
            _ = StartDeviceSync();
    }

    public void Dispose()
    {
        if (_mediaPlayer != null)
        {
            _mediaPlayer.StateChanged -= OnMediaStateChanged;
            _mediaPlayer.PositionChanged -= OnMediaPositionChanged;
            _mediaPlayer.MediaEnded -= OnMediaEnded;
            _mediaPlayer.MediaFailed -= OnMediaFailed;
        }

        if (_deviceBackend != null)
            _deviceBackend.ConnectionStateChanged -= OnDeviceStateChanged;

        lock (_engineLock)
        {
            if (_tickEngine != null)
            {
                _tickEngine.Stop();
                _tickEngine.Dispose();
                _tickEngine = null;
            }
        }

        _loadLock.Dispose();
    }

    /// <summary>
    /// Standalone stopwatch-backed <see cref="IMediaPlayer"/> clock used during Pattern Mode
    /// so HDSP/HSSP streaming advances independently without touching or resuming the loaded video.
    /// </summary>
    private sealed class PatternClockMediaPlayer(long durationMs) : IMediaPlayer
    {
        public event EventHandler<string>? MediaFailed { add { } remove { } }
        private readonly Lock _clockLock = new();
        private readonly System.Diagnostics.Stopwatch _stopwatch = new();
        private long _basePositionMs;
        private PlaybackState _state = PlaybackState.Stopped;

        public long DurationMs => durationMs;
        public double Volume { get; set; }

        public long PositionMs
        {
            get
            {
                lock (_clockLock)
                    return _basePositionMs + _stopwatch.ElapsedMilliseconds;
            }
        }

        public PlaybackState State
        {
            get
            {
                lock (_clockLock)
                    return _state;
            }
        }

        public event EventHandler<PlaybackStateChangedEventArgs>? StateChanged { add { } remove { } }
        public event EventHandler<PositionChangedEventArgs>? PositionChanged { add { } remove { } }
        public event EventHandler? MediaEnded { add { } remove { } }

        public Task LoadAsync(string filePath) => Task.CompletedTask;

        public Task PlayAsync()
        {
            lock (_clockLock)
            {
                _state = PlaybackState.Playing;
                _stopwatch.Start();
            }
            return Task.CompletedTask;
        }

        public Task PauseAsync()
        {
            lock (_clockLock)
            {
                _basePositionMs += _stopwatch.ElapsedMilliseconds;
                _stopwatch.Reset();
                _state = PlaybackState.Paused;
            }
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            lock (_clockLock)
            {
                _basePositionMs = 0;
                _stopwatch.Reset();
                _state = PlaybackState.Stopped;
            }
            return Task.CompletedTask;
        }

        public Task SeekAsync(long positionMs)
        {
            lock (_clockLock)
            {
                _basePositionMs = Math.Max(0, positionMs);
                if (_state == PlaybackState.Playing)
                    _stopwatch.Restart();
                else
                    _stopwatch.Reset();
            }
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            lock (_clockLock)
                _stopwatch.Stop();
        }
    }
}
