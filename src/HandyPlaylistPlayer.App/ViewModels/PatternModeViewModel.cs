using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandyPlaylistPlayer.Core.Dispatching;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;
using HandyPlaylistPlayer.Core.Features.PatternMode.GeneratePattern;
using HandyPlaylistPlayer.Core.Features.Playback.Stop;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.App.ViewModels;

public partial class PatternModeViewModel : ObservableObject
{
    private readonly IDispatcher _dispatcher;
    private readonly IPlaybackCoordinator _coordinator;
    private readonly ILogger<PatternModeViewModel> _logger;
    private FunscriptDocument? _pattern;
    private string _playingText = string.Empty;

    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRandom))]
    private PatternType _selectedPattern = PatternType.Sine;
    [ObservableProperty] private double _frequency = 1.0;
    [ObservableProperty] private int _amplitudeMin;
    [ObservableProperty] private int _amplitudeMax = 100;
    [ObservableProperty] private int _durationSeconds = 60;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _seedText = string.Empty;

    /// <summary>Only a random pattern has a seed.</summary>
    public bool IsRandom => SelectedPattern == PatternType.Random;

    /// <summary>For the state of the device and the Connect button.</summary>
    public PlayerViewModel Player { get; }

    public PatternType[] AvailablePatterns { get; } = Enum.GetValues<PatternType>();

    public PatternModeViewModel(
        IDispatcher dispatcher,
        IPlaybackCoordinator coordinator,
        PlayerViewModel player,
        ILogger<PatternModeViewModel> logger)
    {
        _dispatcher = dispatcher;
        _coordinator = coordinator;
        Player = player;
        _logger = logger;

        // The pattern also stops when it ends, on an emergency stop, or when a video is started.
        _coordinator.PlaybackStateChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_pattern == null || (!IsPlaying && !IsPatternPlaying)) return;
            ShowState();
        });
    }

    [RelayCommand]
    private Task Connect() => Player.ConnectBehindPageAsync(_coordinator);

    private bool IsPatternPlaying =>
        _coordinator.State is PlaybackState.Playing or PlaybackState.Paused && ReferenceEquals(_coordinator.CurrentScript, _pattern);

    private void ShowState()
    {
        IsPlaying = IsPatternPlaying;
        IsPaused = IsPlaying && _coordinator.State == PlaybackState.Paused;
        StatusText = IsPlaying ? IsPaused ? "Pattern paused" : _playingText
            : _coordinator.DeviceState == DeviceConnectionState.Connected ? "Pattern stopped"
            : "Pattern stopped: the device is not connected.";
    }

    [RelayCommand]
    private async Task PlayPattern()
    {
        try
        {
            int? seed = null;
            if (IsRandom && !string.IsNullOrWhiteSpace(SeedText))
            {
                if (!int.TryParse(SeedText, out var s))
                {
                    StatusText = "The seed must be a whole number.";
                    return;
                }
                seed = s;
            }
            if (Player.IsOpeningVideoOrScript)
            {
                StatusText = "A video is still opening. Try again in a moment.";
                return;
            }
            _pattern = await _dispatcher.SendAsync(new GeneratePatternCommand(
                SelectedPattern, Frequency, AmplitudeMin, AmplitudeMax, DurationSeconds * 1000, seed));
            _playingText = $"Playing {SelectedPattern} at {Frequency:F1} Hz";
            ShowState();
        }
        catch (ValidationException ex)
        {
            StatusText = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start pattern");
            StatusText = "Error starting pattern";
        }
    }

    [RelayCommand]
    private async Task ResumePattern()
    {
        if (_pattern is not { } pattern || _coordinator.State != PlaybackState.Paused
            || !ReferenceEquals(_coordinator.CurrentScript, pattern)) return;

        try
        {
            await _coordinator.PlayAsync(pattern);
            ShowState();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resume pattern");
            StatusText = "Error starting pattern";
        }
    }

    [RelayCommand]
    private async Task StopPattern()
    {
        await _dispatcher.SendAsync(new StopPlaybackCommand());
        IsPlaying = false;
        IsPaused = false;
        StatusText = "Pattern stopped";
    }
}
