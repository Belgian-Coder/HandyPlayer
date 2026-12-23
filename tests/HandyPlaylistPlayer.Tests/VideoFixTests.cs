using Avalonia.Controls;
using Avalonia.Threading;
using HandyPlaylistPlayer.App.Themes;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryRoots;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Media.Mpv;
using HandyPlaylistPlayer.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static HandyPlaylistPlayer.Tests.ViewModelTestHelpers;
using Dispatcher = Avalonia.Threading.Dispatcher;
using IDispatcher = HandyPlaylistPlayer.Core.Dispatching.IDispatcher;

namespace HandyPlaylistPlayer.Tests;

/// <summary>Regression tests for the video layer: A-B loop, saved video settings, volume cap and the video views.</summary>
[Collection("Avalonia")]
public sealed class VideoFixTests : IClassFixture<AvaloniaTestFixture>
{
    private readonly AvaloniaTestFixture _avalonia;
    public VideoFixTests(AvaloniaTestFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public void AbLoop_WithStartEqualToEnd_IsNotSet()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(new Dictionary<string, string?>()), CreateHandy());
            player.SeekPosition = 0;
            player.SetLoopACommand.Execute(null);
            player.SetLoopBCommand.Execute(null);
            Assert.Null(player.LoopEndMs);
            Assert.False(player.IsLooping);
        });
    }

    [Theory]
    [InlineData(PlaybackState.Paused, 0)]
    [InlineData(PlaybackState.Playing, 1)]
    public async Task AbLoop_JumpsBackOnlyWhilePlaying(PlaybackState state, int seeks)
    {
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        coordinator.State.Returns(state);
        _avalonia.RunOnUiThread(() =>
        {
            var player = CreatePlayer(CreateDispatcher(new Dictionary<string, string?>()), CreateHandy(), coordinator: coordinator);
            player.LoopStartMs = 10_000;
            player.LoopEndMs = 20_000;
            coordinator.PositionChanged += Raise.Event<EventHandler<long>>(coordinator, 30_000L);
        });
        await Waits.Until(() => Waits.Calls(coordinator, "SeekAsync") >= seeks, "the loop seek"); // it runs on the thread pool
        await Task.Delay(200, TestContext.Current.CancellationToken); // and no seek, or no further one
        Assert.Equal(seeks, coordinator.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "SeekAsync"));
    }

    [Fact]
    public void SavedEngineSettings_AreLoadedAtStartup()
    {
        var path = Path.Combine(Path.GetTempPath(), $"handy-mpv-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO app_settings VALUES ('{SettingKeys.MpvVideoSync}', 'true'), ('{SettingKeys.MpvDither}', 'false'),
                        ('{SettingKeys.MpvSubAuto}', 'false'), ('{SettingKeys.MpvPitchCorrection}', 'false'),
                        ('{SettingKeys.MpvGlslShaderPreset}', 'MetalFxSpatial');
                    """;
                cmd.ExecuteNonQuery();
            }

            var loaded = HandyPlaylistPlayer.App.App.LoadMpvSettings(path);

            Assert.True(loaded.VideoSync);
            Assert.False(loaded.Dither);
            Assert.False(loaded.SubAuto);
            Assert.False(loaded.PitchCorrection);
            Assert.Equal(GlslShaderPreset.None, loaded.ShaderPreset); // mpv has no MetalFX, on any platform
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadingSavedSettings_DoesNotReloadTheVideoOrAskForARestart_AndAVolumeCapKeepsTheLoudness()
    {
        var dispatcher = CreateDispatcher(new Dictionary<string, string?>
        {
            [SettingKeys.MpvGpuApi] = "vulkan",
            [SettingKeys.MpvIccProfile] = "true",
            [SettingKeys.MpvVoBackend] = "gpu-next",
            [SettingKeys.MpvVolumeMax] = "200",
            [SettingKeys.MpvGlslShaderPreset] = "MetalFxSpatial",
        });
        var video = Substitute.For<IVideoPlayer>();
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, player) = LoadSettingsViewModel(dispatcher, video);

            Assert.Equal(2, vm.MpvGpuApiIndex);
            Assert.True(vm.MpvIccProfile);
            Assert.Equal(1, vm.MpvVoBackendIndex);
            Assert.Equal(200, vm.MpvVolumeMax);
            Assert.Equal(0, vm.MpvShaderPresetIndex);
            video.DidNotReceive().UpdateVolumeMax(Arg.Any<int>());
            Assert.DoesNotContain("restart", vm.StatusText ?? "");
            Assert.Equal(0.8, player.Volume, 6);

            // Doubling the cap halves the slider, so mpv's own volume stays the same; also for a muted volume.
            vm.MpvVolumeMax = 400;
            Assert.Equal(0.4, player.Volume, 6);
            player.HandleToggleMute();
            vm.MpvVolumeMax = 800;
            player.HandleToggleMute();
            Assert.Equal(0.2, player.Volume, 6);
        });
    }

    [Fact]
    public void GpuApiAndIccProfile_LeaveThePlayingVideoAlone_AndAskForARestart()
    {
        var dispatcher = CreateDispatcher(new Dictionary<string, string?>());
        var video = Substitute.For<IVideoPlayer>();
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _) = LoadSettingsViewModel(dispatcher, video);
            video.ClearReceivedCalls();

            vm.MpvGpuApiIndex = 2;
            Assert.Contains("restart", vm.StatusText);
            vm.StatusText = "";
            vm.MpvIccProfile = true;
            Assert.Contains("restart", vm.StatusText);

            Assert.Empty(video.ReceivedCalls());
            dispatcher.Received().SendAsync(new SaveSettingCommand(SettingKeys.MpvGpuApi, "vulkan"), Arg.Any<CancellationToken>());
            dispatcher.Received().SendAsync(new SaveSettingCommand(SettingKeys.MpvIccProfile, "true"), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public void Keybindings_ShowSecondKeys_AndRefuseAKeyThatIsInUse()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var (vm, _) = LoadSettingsViewModel(CreateDispatcher(new Dictionary<string, string?>()), Substitute.For<IVideoPlayer>());
            Assert.Contains(vm.Keybindings, k => k.Action == "NextTrackAlt" && k.Key == "PageDown");
            Assert.Contains(vm.Keybindings, k => k.Action == "PrevTrackAlt" && k.Key == "PageUp");

            var seek = vm.Keybindings.First(k => k.Action == "SeekForward");
            vm.StartKeyCaptureCommand.Execute(seek);
            vm.ApplyCapturedKey("Space");

            Assert.Equal("Right", seek.Key);
            Assert.False(vm.IsCapturingKey);
            Assert.Equal("Space is already used by Play / Pause.", vm.KeyCaptureMessage);

            // The + of the number pad belongs to Play now, and comes with the other + when that is for nudging
            Use("NudgePlus", "K");
            Use("PlayPause", "Add");
            Use("NudgePlus", "OemPlus");
            Assert.Equal("K", vm.Keybindings.First(k => k.Action == "NudgePlus").Key);

            void Use(string action, string key)
            {
                vm.StartKeyCaptureCommand.Execute(vm.Keybindings.First(k => k.Action == action));
                vm.ApplyCapturedKey(key);
            }
        });
    }

    [Fact]
    public void VideoView_StartsOnce_WhenTheHandleAppearsLater()
    {
        var started = new List<IntPtr>();
        _avalonia.RunOnUiThread(() =>
        {
            var view = new MpvVideoView();
            view.WhenHandleReady(started.Add);
            Assert.Empty(started);

            view.OnHandleCreated(42);
            Dispatcher.UIThread.RunJobs();
            view.OnHandleCreated(43); // the host recreated its window
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([(IntPtr)42], started);
        });
    }

    [Fact]
    public void SoftwareView_DisposesItsBitmap_WhenReplacedAndWhenRemoved()
    {
        _avalonia.RunOnUiThread(() =>
        {
            var view = new MpvSoftwareVideoView();
            var window = new Window { Content = view };
            window.Show();

            var first = view.EnsureBitmap(16, 16);
            Assert.Same(first, view.EnsureBitmap(16, 16));
            var second = view.EnsureBitmap(32, 16);
            Assert.ThrowsAny<Exception>(() => first.PixelSize);

            window.Content = null;
            Assert.ThrowsAny<Exception>(() => second.PixelSize);
            window.Close();
        });
    }

    private static (SettingsViewModel, PlayerViewModel) LoadSettingsViewModel(IDispatcher dispatcher, IVideoPlayer video)
    {
        dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        AccentColors.Initialize();
        AppThemes.Initialize();
        var handy = CreateHandy();
        var player = CreatePlayer(dispatcher, handy);
        var vm = new SettingsViewModel(
            dispatcher, handy, player, video, new DatabaseConfig(":memory:"), Substitute.For<IPlaylistRepository>(),
            Substitute.For<IPresetRepository>(), Substitute.For<IPlaybackCoordinator>(),
            NullLogger<SettingsViewModel>.Instance);
        Dispatcher.UIThread.RunJobs();
        Assert.NotEmpty(vm.Keybindings); // loading ran to the end
        return (vm, player);
    }

    [Fact]
    public void AShare_IsTheSameFolder_WithAndWithoutTheLastSlash()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths");
        Assert.Equal(@"\\server\share", LibraryIndexer.FolderPath(@"\\server\share\"));
        Assert.Equal(@"\\server\share", LibraryIndexer.FolderPath(@"\\server\share"));
        Assert.Equal(@"C:\", LibraryIndexer.FolderPath(@"C:\"));
    }

    [Fact]
    public void TheFileOfAPlaylist_HasANameThatEverySystemTakes() =>
        Assert.Equal("VR_ Best_Favorites_", PlaylistListViewModel.FileName("VR: Best/Favorites?"));
}
