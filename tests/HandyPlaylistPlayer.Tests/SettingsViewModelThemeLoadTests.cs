using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.App.Themes;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryRoots;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Media.Mpv;
using HandyPlaylistPlayer.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static HandyPlaylistPlayer.Tests.ViewModelTestHelpers;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// Regression: loading settings must restore the saved theme and custom colors without running
/// the theme-change handler, which would wipe the saved custom colors/accent to disk.
/// </summary>
[Collection("Avalonia")]
public sealed class SettingsViewModelThemeLoadTests : IClassFixture<AvaloniaTestFixture>
{
    private readonly AvaloniaTestFixture _avalonia;
    public SettingsViewModelThemeLoadTests(AvaloniaTestFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public async Task RemovingAFolder_KeepsAKeyThatIsTypedButNotSaved()
    {
        var dispatcher = CreateDispatcher(new Dictionary<string, string?> { [SettingKeys.ConnectionKey] = "old" });
        dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        SettingsViewModel vm = null!;
        _avalonia.RunOnUiThread(() =>
        {
            AccentColors.Initialize();
            AppThemes.Initialize();
            var handy = CreateHandy();
            vm = new SettingsViewModel(
                dispatcher, handy, CreatePlayer(dispatcher, handy), Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), Substitute.For<IPlaylistRepository>(), Substitute.For<IPresetRepository>(),
                Substitute.For<IPlaybackCoordinator>(), NullLogger<SettingsViewModel>.Instance);
        });
        await Pump(() => vm.ConnectionKey == "old");

        vm.ConnectionKey = "typed";
        Task removal = null!;
        _avalonia.RunOnUiThread(() => removal = vm.RemoveLibraryRootCommand.ExecuteAsync(new LibraryRoot { Id = 1, Path = "x" }));
        await Pump(() => removal.IsCompleted);

        Assert.Equal("typed", vm.ConnectionKey);
    }

    private async Task Pump(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++)
        {
            _avalonia.RunOnUiThread(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs());
            await Task.Delay(10);
        }
        Assert.True(done());
    }

    [Fact]
    public async Task LoadSettings_RestoresThemeAndCustomColors_WithoutPersistingAnything()
    {
        var settings = new Dictionary<string, string?>
        {
            [SettingKeys.AppTheme] = "Dracula",
            [SettingKeys.DefaultOffsetMs] = "-80",
            [SettingKeys.AccentColor] = "#FF0000",
            [SettingKeys.CustomBgColor] = "#123456",
            [SettingKeys.CustomTextColor] = "#ABCDEF",
            [SettingKeys.CustomHighlightTextColor] = "#112233",
            [SettingKeys.CustomButtonColor] = "#445566",
        };
        var dispatcher = CreateDispatcher(settings);
        // Hold the load at its first query so PropertyChanged can be subscribed before the theme block runs.
        var roots = new TaskCompletionSource<List<LibraryRoot>>();
        dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(roots.Task);
        // Model the real settings store: any save during load would overwrite the saved value.
        dispatcher.SendAsync(Arg.Any<SaveSettingCommand>()).Returns(ci =>
        {
            var cmd = (SaveSettingCommand)ci[0];
            settings[cmd.Key] = cmd.Value;
            return Unit.Value;
        });

        var handy = CreateHandy();
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<SettingsViewModel>>();
        SettingsViewModel vm = null!;
        PlayerViewModel player = null!;
        var changed = new List<string?>();
        _avalonia.RunOnUiThread(() =>
        {
            AccentColors.Initialize();
            AppThemes.Initialize();
            player = CreatePlayer(dispatcher, handy);
            vm = new SettingsViewModel(
                dispatcher, handy, player, Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), Substitute.For<IPlaylistRepository>(),
                Substitute.For<IPresetRepository>(), Substitute.For<IPlaybackCoordinator>(), logger);
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        });
        // LoadSettingsAsync is fire-and-forget from the constructor; release the held query and pump
        // on the UI thread until the theme lands.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var first = true;
        while (true)
        {
            var loaded = false;
            _avalonia.RunOnUiThread(() =>
            {
                if (first) { roots.SetResult([]); first = false; }
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                loaded = vm.SelectedThemeIndex == (int)AppThemeOption.Dracula;
            });
            if (loaded) break;
            if (DateTime.UtcNow >= deadline)
            {
                var logs = string.Join("\n", logger.ReceivedCalls()
                    .Where(c => c.GetMethodInfo().Name == "Log")
                    .Select(c => string.Join(" | ", c.GetArguments().Select(a => a?.ToString()))));
                Assert.Fail($"settings load did not complete; theme={vm.SelectedThemeIndex}, changed=[{string.Join(",", changed)}], rootsDone={roots.Task.IsCompleted}\nLOGS:\n{logs}");
            }
            await Task.Delay(10);
        }

        _avalonia.RunOnUiThread(() =>
        {
            // The ComboBox binding is notified even though the backing field was assigned directly.
            Assert.Contains(nameof(SettingsViewModel.SelectedThemeIndex), changed);

            // Saved custom colors and accent survive the load and are applied over the theme preset.
            Assert.Equal("#123456", vm.CustomBgHex);
            Assert.Equal("#ABCDEF", vm.CustomTextHex);
            Assert.Equal("#112233", vm.CustomHighlightTextHex);
            Assert.Equal("#445566", vm.CustomButtonHex);
            Assert.Equal("#FF0000", vm.CustomAccentHex);
            var (bg, fg, ht) = AppThemes.GetCurrentColors();
            Assert.Equal("#123456", bg);
            Assert.Equal("#ABCDEF", fg);
            Assert.Equal("#112233", ht);
            Assert.Equal("#445566", AppThemes.GetCurrentButtonHex());

            // Showing the saved offset is not a user change: it must not touch the current video's offset.
            Assert.Equal(-80, vm.DefaultOffsetMs);
            Assert.Equal(0, player.OverrideControls.OffsetMs);

            // Nothing was persisted during load — the old setter wiped these keys to "".
            dispatcher.DidNotReceive().SendAsync(Arg.Any<SaveSettingCommand>());
            Assert.Equal("Dracula", settings[SettingKeys.AppTheme]);
            Assert.Equal("#FF0000", settings[SettingKeys.AccentColor]);
            Assert.Equal("#123456", settings[SettingKeys.CustomBgColor]);
            Assert.Equal("#ABCDEF", settings[SettingKeys.CustomTextColor]);
            Assert.Equal("#112233", settings[SettingKeys.CustomHighlightTextColor]);
            Assert.Equal("#445566", settings[SettingKeys.CustomButtonColor]);
        });
    }
}
