using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Data.Converters;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.App.ViewModels;

public partial class StatsViewModel : ObservableObject
{
    private readonly IMediaFileRepository _mediaFileRepo;
    private readonly IPairingRepository _pairingRepo;
    private readonly IPlaybackHistoryRepository _historyRepo;
    private readonly IPlaylistRepository _playlistRepo;
    private readonly ILogger<StatsViewModel> _logger;

    [ObservableProperty] private int _totalVideos;
    [ObservableProperty] private int _totalScripts;
    [ObservableProperty] private int _pairedCount;
    [ObservableProperty] private int _watchedCount;
    [ObservableProperty] private int _playlistCount;
    [ObservableProperty] private int _totalPlays;
    [ObservableProperty] private string _totalWatchTime = FormatDuration(0);
    [ObservableProperty] private string _totalLibrarySize = FormatSize(0);
    [ObservableProperty] private string _totalLibraryDuration = "Not known yet";
    /// <summary>Says how many videos the duration counts when not every length is known.</summary>
    [ObservableProperty] private string _libraryDurationLabel = "Library Duration";
    [ObservableProperty] private string? _errorText;
    /// <summary>Only after a load: before it, nobody knows.</summary>
    [ObservableProperty] private bool _hasNoHistory;
    [ObservableProperty] private bool _hasHistory;

    public ObservableCollection<PlaybackHistoryEntry> RecentHistory { get; } = [];

    /// <summary>Set by the main window: plays the video and shows it.</summary>
    public Func<MediaItem, Task>? PlayRequested { get; set; }

    /// <summary>Set with it: how often something was stopped.</summary>
    public Func<int>? StopCount { get; set; }

    [RelayCommand]
    private async Task PlayAgain(PlaybackHistoryEntry? entry)
    {
        if (entry == null || PlayRequested == null) return;
        try
        {
            var stops = StopCount?.Invoke();
            var video = await Task.Run(() => _mediaFileRepo.GetByIdAsync(entry.MediaFileId));
            if (StopCount?.Invoke() != stops) return; // stopped meanwhile
            if (video is null or { MissingSince: not null })
            {
                ErrorText = $"'{entry.Filename}' is not in the library anymore.";
                return;
            }
            ErrorText = null;
            await PlayRequested(video);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to play a video from the history");
            ErrorText = $"'{entry.Filename}' could not be played: {ex.Message}";
        }
    }

    public StatsViewModel(
        IMediaFileRepository mediaFileRepo,
        IPairingRepository pairingRepo,
        IPlaybackHistoryRepository historyRepo,
        IPlaylistRepository playlistRepo,
        ILogger<StatsViewModel> logger)
    {
        _mediaFileRepo = mediaFileRepo;
        _pairingRepo = pairingRepo;
        _historyRepo = historyRepo;
        _playlistRepo = playlistRepo;
        _logger = logger;
    }

    // SQLite works on the calling thread, and this reads the whole library: not on the thread of the window.
    [RelayCommand]
    public Task Refresh() => Task.Run(LoadAsync);

    private int _loads;

    private async Task LoadAsync()
    {
        var load = Interlocked.Increment(ref _loads);
        try
        {
            var videos = await _mediaFileRepo.GetAllVideosAsync();
            var scripts = await _mediaFileRepo.GetAllScriptsAsync();
            var pairedIds = await _pairingRepo.GetPairedVideoIdsAsync();
            var playlists = await _playlistRepo.GetAllAsync();
            var totalPlays = await _historyRepo.GetTotalPlayCountAsync();
            var totalWatchMs = await _historyRepo.GetTotalWatchTimeAsync();
            var recent = await _historyRepo.GetRecentAsync(50);

            var watched = videos.Count(v => v.WatchedAt != null);
            var totalSize = videos.Sum(v => v.FileSize ?? 0) + scripts.Sum(s => s.FileSize ?? 0);
            // A length is only known once a video was opened: an unknown one is not zero.
            var known = videos.Count(v => v.DurationMs > 0);
            var totalDurMs = videos.Sum(v => v.DurationMs ?? 0);

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (load != Volatile.Read(ref _loads)) return; // a newer one is on its way
                TotalVideos = videos.Count;
                TotalScripts = scripts.Count;
                PairedCount = pairedIds.Count;
                WatchedCount = watched;
                PlaylistCount = playlists.Count;
                TotalPlays = totalPlays;
                TotalWatchTime = FormatDuration(totalWatchMs);
                TotalLibrarySize = FormatSize(totalSize);
                TotalLibraryDuration = known == 0 && videos.Count > 0 ? "Not known yet" : FormatDuration(totalDurMs);
                LibraryDurationLabel = known > 0 && known < videos.Count
                    ? $"Library Duration ({known} of {videos.Count} videos)"
                    : "Library Duration";

                RecentHistory.Clear();
                foreach (var entry in recent) RecentHistory.Add(entry);
                HasHistory = recent.Count > 0;
                HasNoHistory = !HasHistory;
                ErrorText = null;
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load statistics");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (load == Volatile.Read(ref _loads)) ErrorText = $"The statistics could not be read, so these numbers can be old: {ex.Message}";
            });
        }
    }

    private static string FormatDuration(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m";
        return $"{ts.Minutes}m {ts.Seconds:D2}s";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30)
            return $"{bytes / (double)(1L << 30):F1} GB";
        if (bytes >= 1L << 20)
            return $"{bytes / (double)(1L << 20):F1} MB";
        return $"{bytes / 1024.0:F0} KB";
    }

    public static FuncValueConverter<long, string> MsDurationConverter { get; } = new(ms =>
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    });
}
