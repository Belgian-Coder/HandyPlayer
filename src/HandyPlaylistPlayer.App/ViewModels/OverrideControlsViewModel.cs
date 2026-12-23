using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;
using HandyPlaylistPlayer.Core.Features.Playlists.GetAllPlaylists;
using HandyPlaylistPlayer.Core.Features.Presets.CreatePreset;
using HandyPlaylistPlayer.Core.Features.Presets.DeletePreset;
using HandyPlaylistPlayer.Core.Features.Presets.GetAllPresets;
using HandyPlaylistPlayer.Core.Features.Library.UpdatePairingOffset;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.App.ViewModels;

public partial class OverrideControlsViewModel : ObservableObject
{
    private readonly IPlaybackCoordinator _coordinator;
    private readonly IDispatcher _dispatcher;
    private readonly ILogger<OverrideControlsViewModel> _logger;
    private bool _suppressApply;

    [ObservableProperty] private int _rangeMin;
    [ObservableProperty] private int _rangeMax = 100;
    [ObservableProperty] private int _offsetMs;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpeedLimitText))] private double _speedLimit; // 0 = off
    [ObservableProperty] private double _intensity = 100; // percentage: 100 = normal, 50 = half, 150 = amplified
    [ObservableProperty] private bool _invert;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EdgeThresholdText)), NotifyPropertyChangedFor(nameof(IsEdgingOn))] private double _edgeThreshold; // 0 = off, value = positions/sec threshold
    [ObservableProperty] private double _edgeReduction = 50; // percentage: 50 = half speed above threshold
    [ObservableProperty] private bool _isExpertMode;
    [ObservableProperty] private bool _isPanelVisible;
    /// <summary>In HSSP the device plays the script file itself: only the offset has an effect.</summary>
    [ObservableProperty] private bool _onlyOffsetWorks;
    [ObservableProperty] private Preset? _selectedPreset;
    [ObservableProperty] private Playlist? _selectedPlaylistForPreset;
    [ObservableProperty] private string _videoOffsetStatus = "";
    [ObservableProperty] private string _presetStatus = "";
    [ObservableProperty] private string _newPresetName = "";
    public Func<string, Task<bool>>? ConfirmAction { get; set; }

    public string SpeedLimitText => SpeedText(SpeedLimit);
    public string EdgeThresholdText => SpeedText(EdgeThreshold);
    public bool IsEdgingOn => !IsOff(EdgeThreshold);
    private static bool IsOff(double speed) => speed < 0.5; // the sliders have no whole steps
    private static string SpeedText(double value) => IsOff(value) ? "Off" : $"{value:F0} u/s";

    // Set by PlayerViewModel on each file load
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPairing))] private int _currentVideoId;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPairing))] private int _currentScriptId;
    public bool HasPairing => CurrentVideoId > 0 && CurrentScriptId > 0;

    public ObservableCollection<Preset> Presets { get; } = [];
    public ObservableCollection<Playlist> AvailablePlaylists { get; } = [];

    public OverrideControlsViewModel(
        IPlaybackCoordinator coordinator,
        IDispatcher dispatcher,
        ILogger<OverrideControlsViewModel> logger)
    {
        _coordinator = coordinator;
        _dispatcher = dispatcher;
        _logger = logger;
        SettingsRestored = RestoreSettingsAsync();
        _ = LoadPlaylistsAsync();
    }

    /// <summary>The settings, and those that the preset of a playlist replaced.</summary>
    private sealed record SavedSettings(Preset Now, Preset? BeforePlaylist, Preset? OfPlaylist);

    /// <summary>Done when the settings of the last time are in use again. Never fails.</summary>
    internal Task SettingsRestored { get; }
    private bool _isRestored;
    private string _savedJson = "";
    private bool _isSaving;
    private Task _writing = Task.CompletedTask;
    /// <summary>The range and speed limit of the last time could not be read.</summary>
    internal bool RestoreFailed { get; private set; }
    /// <summary>The last write of the range and speed limit failed.</summary>
    internal bool NotSaved { get; private set; }
    internal event Action? NotSavedChanged;

    /// <summary>
    /// A range and a speed limit were gone after a restart, and the device moved further and faster than the user had chosen.
    /// The offset is not kept: it belongs to the video.
    /// </summary>
    private async Task RestoreSettingsAsync()
    {
        try
        {
            _savedJson = SettingsJson();
            await LoadPresetsAsync();
            var json = await _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.ScriptSettings));
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                // The user can be faster than this
                if (!string.IsNullOrEmpty(json) && SettingsJson() == _savedJson
                    && JsonSerializer.Deserialize<SavedSettings>(json) is { Now: { } now } saved) Restore(now, saved);
                _savedJson = json ?? "";
                _isRestored = true;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The script settings of the last time could not be read");
            // Not restored: then nothing is saved over them. Unreadable text is replaced at the next change.
            _isRestored = ex is JsonException;
            RestoreFailed = true;
        }
    }

    private void Restore(Preset now, SavedSettings saved)
    {
        _reloading = true; // only show the name: the values follow
        try { SelectedPreset = Presets.FirstOrDefault(p => p.Id == now.Id); }
        finally { _reloading = false; }
        _suppressApply = true;
        RangeMin = Math.Clamp(Math.Min(now.RangeMin, now.RangeMax), 0, 100);
        RangeMax = Math.Clamp(Math.Max(now.RangeMin, now.RangeMax), 0, 100);
        SpeedLimit = now.SpeedLimit ?? 0;
        Intensity = (now.Intensity ?? 1) * 100;
        Invert = now.Invert;
        EdgeThreshold = now.EdgeThreshold ?? 0;
        EdgeReduction = (now.EdgeReduction ?? 0.5) * 100;
        _suppressApply = false;
        (_beforePlaylist, _ofPlaylist) = (saved.BeforePlaylist, saved.OfPlaylist);
        ApplyToCoordinator();
    }

    private string SettingsJson() => JsonSerializer.Serialize(new SavedSettings(Now(SelectedPreset?.Id ?? 0), _beforePlaylist, _ofPlaylist));

    /// <summary>Saves what is different since the last time. Also called when the app closes.</summary>
    internal Task SaveSettingsAsync()
    {
        // The same as the last one: wait for that write, if it still runs.
        // After a failed write also the old value is written again: only a write that works takes the warning away.
        if (!_isRestored || SettingsJson() is var json && json == _savedJson && !NotSaved) return _writing;
        _savedJson = json;
        return _writing = WriteAsync(json, _writing);
    }

    private async Task WriteAsync(string json, Task earlier)
    {
        // One after another: of two writes beside each other the older one can be the last.
        await earlier.ConfigureAwait(false);
        // Closing the app waits for this on the UI thread, so the rest must not need that thread.
        var failed = false;
        try { await Task.Run(() => _dispatcher.SendAsync(new SaveSettingCommand(SettingKeys.ScriptSettings, json))).ConfigureAwait(false); }
        catch (Exception ex)
        {
            failed = true; // NotSaved: written again at the next save, also when nothing changed
            _logger.LogWarning(ex, "The script settings could not be saved");
        }
        if (failed == NotSaved) return;
        NotSaved = failed;
        NotSavedChanged?.Invoke();
    }

    private async Task SaveSettingsSoonAsync()
    {
        if (!_isRestored || _isSaving) return;
        _isSaving = true; // a slider gives many values
        await Task.Delay(1000);
        _isSaving = false;
        await SaveSettingsAsync();
    }

    internal async Task LoadPresetsAsync()
    {
        try
        {
            var presets = await _dispatcher.QueryAsync(new GetAllPresetsQuery());
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Clearing the list also clears the choice, and with it the offset that the next video gets.
                var chosen = SelectedPreset?.Id;
                _reloading = true;
                try
                {
                    Presets.Clear();
                    foreach (var p in presets) Presets.Add(p);
                    SelectedPreset = Presets.FirstOrDefault(p => p.Id == chosen);
                }
                finally { _reloading = false; }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load presets");
        }
    }

    private bool _reloading;

    /// <summary>The user chose this preset in the list. When it was shown already, its values come back.</summary>
    internal void ApplyAgain(Preset chosen)
    {
        if (chosen == SelectedPreset) OnSelectedPresetChanged(chosen);
    }

    partial void OnSelectedPresetChanged(Preset? value)
    {
        if (value == null || _reloading) return;
        _suppressApply = true;
        // An earlier version could save a crossed range. That turned the movement around, so show it as Invert.
        RangeMin = Math.Min(value.RangeMin, value.RangeMax);
        RangeMax = Math.Max(value.RangeMin, value.RangeMax);
        if (value.OffsetMs != 0) OffsetMs = value.OffsetMs; // 0 = the usual offset
        SpeedLimit = value.SpeedLimit ?? 0;
        Intensity = (value.Intensity ?? 1.0) * 100;
        Invert = value.Invert != value.RangeMin > value.RangeMax;
        EdgeThreshold = value.EdgeThreshold ?? 0;
        EdgeReduction = (value.EdgeReduction ?? 0.5) * 100;
        _suppressApply = false;
        ApplyToCoordinator();
        if (value.OffsetMs == 0) UsualOffsetWanted?.Invoke();
    }

    /// <summary>The offset must be the one of the video, the default one or the automatic one again.</summary>
    internal event Action? UsualOffsetWanted;

    // Crossed sliders turned the movement around, although Invert was off.
    partial void OnRangeMinChanged(int value)
    {
        if (!_suppressApply && value > RangeMax) RangeMax = value;
        ApplyToCoordinator();
    }

    partial void OnRangeMaxChanged(int value)
    {
        if (!_suppressApply && value < RangeMin) RangeMin = value;
        ApplyToCoordinator();
    }

    partial void OnOffsetMsChanged(int value) => ApplyToCoordinator();
    partial void OnSpeedLimitChanged(double value) => ApplyToCoordinator();
    partial void OnIntensityChanged(double value) => ApplyToCoordinator();
    partial void OnInvertChanged(bool value) => ApplyToCoordinator();
    partial void OnEdgeThresholdChanged(double value) => ApplyToCoordinator();
    partial void OnEdgeReductionChanged(double value) => ApplyToCoordinator();

    // Hot path — bypasses dispatcher for instant slider response
    private void ApplyToCoordinator()
    {
        if (_suppressApply) return;
        _coordinator.TransformSettings = new TransformSettings
        {
            RangeMin = RangeMin,
            RangeMax = RangeMax,
            OffsetMs = OffsetMs,
            SpeedLimit = IsOff(SpeedLimit) ? null : SpeedLimit,
            Intensity = Intensity != 100 ? Intensity / 100.0 : null,
            Invert = Invert,
            EdgeThreshold = IsEdgingOn ? EdgeThreshold : null,
            EdgeReduction = EdgeReduction / 100.0
        };
        _ = SaveSettingsSoonAsync();
    }

    [RelayCommand]
    private void NudgeOffset(string amount)
    {
        if (int.TryParse(amount, out var delta))
            OffsetMs = Math.Clamp(OffsetMs + delta, -500, 500);
    }

    private Preset? _beforePlaylist; // the settings of the user, while the preset of a playlist replaces them
    private Preset? _ofPlaylist;     // what that preset made of them

    /// <summary>
    /// A playlist can have its own preset. What plays next without one gets the settings back that were there before,
    /// except those that the user changed meanwhile.
    /// </summary>
    /// <param name="playlistId">Null when something else than a playlist starts.</param>
    public void ApplyPlaylistPreset(int? playlistId)
    {
        if (SelectedPreset?.Id != _ofPlaylist?.Id) _beforePlaylist = null; // the user chose something else since
        var preset = playlistId == null ? null : Presets.FirstOrDefault(p => p.PlaylistId == playlistId);
        if (preset != null)
        {
            if (preset == SelectedPreset) return; // it plays again, with the changes of the user
            _beforePlaylist = _beforePlaylist != null ? Restored(_beforePlaylist) : Now(SelectedPreset?.Id ?? 0);
            SelectedPreset = preset;
            _ofPlaylist = Now(preset.Id);
        }
        else if (_beforePlaylist != null)
        {
            var before = Restored(_beforePlaylist);
            _beforePlaylist = null;
            _reloading = true; // only show the name: the values follow
            try { SelectedPreset = Presets.FirstOrDefault(p => p.Id == before.Id); }
            finally { _reloading = false; }
            before.OffsetMs = SelectedPreset?.OffsetMs ?? 0;
            OnSelectedPresetChanged(before);
        }
    }

    private Preset Now(int presetId) => new()
    {
        Id = presetId,
        RangeMin = RangeMin,
        RangeMax = RangeMax,
        SpeedLimit = SpeedLimit,
        Intensity = Intensity / 100,
        Invert = Invert,
        EdgeThreshold = EdgeThreshold,
        EdgeReduction = EdgeReduction / 100,
    };

    private Preset Restored(Preset before)
    {
        if (_ofPlaylist is not { } applied) return before;
        var now = Now(before.Id);
        var range = (Min: now.RangeMin == applied.RangeMin ? before.RangeMin : now.RangeMin,
            Max: now.RangeMax == applied.RangeMax ? before.RangeMax : now.RangeMax);
        // An old end and a new one can leave nothing to move in: then the range stays as it is now.
        if (range.Min < range.Max || range == (before.RangeMin, before.RangeMax)) (now.RangeMin, now.RangeMax) = range;
        if (now.SpeedLimit == applied.SpeedLimit) now.SpeedLimit = before.SpeedLimit;
        if (now.Intensity == applied.Intensity) now.Intensity = before.Intensity;
        if (now.Invert == applied.Invert) now.Invert = before.Invert;
        if (now.EdgeThreshold == applied.EdgeThreshold) now.EdgeThreshold = before.EdgeThreshold;
        if (now.EdgeReduction == applied.EdgeReduction) now.EdgeReduction = before.EdgeReduction;
        return now;
    }

    [RelayCommand]
    private void TogglePanel() => IsPanelVisible = !IsPanelVisible;

    [RelayCommand]
    private void ResetToDefaults()
    {
        _suppressApply = true;
        RangeMin = 0;
        RangeMax = 100;
        if (UsualOffsetWanted == null) OffsetMs = 0; // otherwise the usual offset follows at once, without a jump to 0
        SpeedLimit = 0;
        Intensity = 100;
        Invert = false;
        EdgeThreshold = 0;
        EdgeReduction = 50;
        SelectedPreset = null;
        _suppressApply = false;
        ApplyToCoordinator();
        UsualOffsetWanted?.Invoke();
    }

    // Playlists can be added, renamed or removed while the panel is closed.
    partial void OnIsPanelVisibleChanged(bool value)
    {
        if (value) _ = LoadPlaylistsAsync();
    }

    private async Task LoadPlaylistsAsync()
    {
        try
        {
            var playlists = await _dispatcher.QueryAsync(new GetAllPlaylistsQuery());
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                var chosen = SelectedPlaylistForPreset?.Id;
                AvailablePlaylists.Clear();
                foreach (var p in playlists) AvailablePlaylists.Add(p);
                SelectedPlaylistForPreset = playlists.FirstOrDefault(p => p.Id == chosen);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load playlists for preset association");
        }
    }

    /// <summary>The app chose the offset, not the user.</summary>
    internal bool IsOffsetAutomatic { get; set; }

    [RelayCommand]
    private async Task SavePreset(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            PresetStatus = "Enter a name for the preset first.";
            return;
        }
        try
        {
            var preset = new Preset
            {
                Name = name,
                RangeMin = RangeMin,
                RangeMax = RangeMax,
                OffsetMs = IsOffsetAutomatic ? 0 : OffsetMs, // it depends on the network and the protocol
                SpeedLimit = IsOff(SpeedLimit) ? null : SpeedLimit,
                Intensity = Intensity != 100 ? Intensity / 100.0 : null,
                Invert = Invert,
                EdgeThreshold = IsEdgingOn ? EdgeThreshold : null,
                EdgeReduction = IsEdgingOn ? EdgeReduction / 100.0 : null,
                IsExpert = IsExpertMode,
                PlaylistId = SelectedPlaylistForPreset?.Id
            };
            await _dispatcher.SendAsync(new CreatePresetCommand(preset));
            SelectedPlaylistForPreset = null;
            NewPresetName = "";
            await LoadPresetsAsync();
            PresetStatus = $"Saved as '{name}'.";
        }
        catch (ValidationException ex)
        {
            _logger.LogWarning("Preset validation failed: {Message}", ex.Message);
            PresetStatus = $"Not saved: {ex.Message}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save preset");
            PresetStatus = $"Not saved: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveOffsetToVideo()
    {
        if (!HasPairing) return;
        try
        {
            // The automatic offset follows the network: as a number of the video it would stay as it is now.
            var offset = IsOffsetAutomatic ? 0 : OffsetMs;
            await _dispatcher.SendAsync(new UpdatePairingOffsetCommand(CurrentVideoId, CurrentScriptId, offset));
            VideoOffsetStatus = offset != 0 ? $"Saved {offset} ms to video" : "This video uses the usual offset again";
            _ = ClearVideoOffsetStatusAsync(VideoOffsetStatus);
            if (offset == 0) UsualOffsetWanted?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save offset to video pairing");
            VideoOffsetStatus = ex is InvalidOperationException ? $"Not saved: {ex.Message}" : "Save failed";
        }
    }

    private async Task ClearVideoOffsetStatusAsync(string shown)
    {
        await Task.Delay(5000);
        if (VideoOffsetStatus == shown) VideoOffsetStatus = "";
    }

    [RelayCommand]
    private async Task DeletePreset()
    {
        if (SelectedPreset == null) return;
        var (id, name) = (SelectedPreset.Id, SelectedPreset.Name);
        if (ConfirmAction != null && !await ConfirmAction($"Remove the preset '{name}'?")) return;
        try
        {
            await _dispatcher.SendAsync(new DeletePresetCommand(id));
            ApplyPlaylistPreset(null); // of a playlist: the settings from before it
            if (SelectedPreset?.Id == id) SelectedPreset = null;
            await LoadPresetsAsync();
            PresetStatus = $"Deleted '{name}'.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete preset");
            PresetStatus = $"Not deleted: {ex.Message}";
        }
    }
}
