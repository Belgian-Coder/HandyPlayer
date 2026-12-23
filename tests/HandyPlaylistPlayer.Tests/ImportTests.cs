using HandyPlaylistPlayer.Core.Features.Device.ConnectDevice;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Features.Library.GetLibraryRoots;
using HandyPlaylistPlayer.Core.Features.Library.AddLibraryRoot;
using System.Text.Json;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Settings.SaveSetting;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Media.Mpv;
using HandyPlaylistPlayer.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static HandyPlaylistPlayer.Tests.ViewModelTestHelpers;

namespace HandyPlaylistPlayer.Tests;

/// <summary>Settings > Import Data.</summary>
[Collection("Avalonia")]
public sealed class ImportTests(AvaloniaTestFixture avalonia) : IClassFixture<AvaloniaTestFixture>
{
    private readonly IDispatcher _dispatcher = CreateDispatcher(new Dictionary<string, string?>());
    private readonly IPlaylistRepository _playlists = Substitute.For<IPlaylistRepository>();
    private readonly IPresetRepository _presets = Substitute.For<IPresetRepository>();
    private readonly IPlaybackCoordinator _coordinator = Substitute.For<IPlaybackCoordinator>();

    private SettingsViewModel Create()
    {
        _playlists.GetAllAsync().Returns(new List<Playlist> { new() { Name = "Have", Type = "static" } });
        _presets.GetAllAsync().Returns(new List<Preset> { new() { Name = "Have" } });
        SettingsViewModel vm = null!;
        avalonia.RunOnUiThread(() =>
        {
            var handy = CreateHandy();
            vm = new SettingsViewModel(_dispatcher, handy, CreatePlayer(_dispatcher, handy), Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), _playlists, _presets, _coordinator,
                NullLogger<SettingsViewModel>.Instance);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        });
        _dispatcher.ClearReceivedCalls();
        return vm;
    }

    [Fact]
    public async Task ASettingThatCannotBeSaved_IsSaidOnThePage()
    {
        var vm = Create();
        _dispatcher.SendAsync(Arg.Any<SaveSettingCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Unit>(new IOException("read-only")));

        avalonia.RunOnUiThread(() =>
        {
            vm.SeekStepSeconds = 25;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        });
        Assert.Equal(SettingsViewModel.NotSavedText, vm.StatusText);

        vm.StatusText = "";
        await vm.ResetKeybindingsCommand.ExecuteAsync(null);
        await vm.SaveIntifaceUrlCommand.ExecuteAsync(null);
        await vm.SaveKeyAndConnectCommand.ExecuteAsync(null);
        Assert.DoesNotContain("standard ones again", vm.StatusText);
    }

    [Theory]
    [InlineData("""{"Version":3,"MpvSettings":{"Scale":"bilinear"},"Playlists":[{"Name":"P"}],"Presets":[{"Name":"X","RangeMin":"ten"}]}""")]
    [InlineData("""{"Version":3,"MpvSettings":{"Scale":"bilinear"},"Playlists":[{"Title":"P"}]}""")]
    [InlineData("""{"Version":3,"MpvSettings":{"Scale":"bilinear"}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""{"something":"else"}""")]
    public async Task DamagedFile_ChangesNothing(string json)
    {
        var vm = Create();

        var error = await Record.ExceptionAsync(() => vm.ImportJsonAsync(json));

        Assert.True(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException, error?.ToString());
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<SaveSettingCommand>(), Arg.Any<CancellationToken>());
        await _playlists.DidNotReceive().CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
        await _presets.DidNotReceive().CreateAsync(Arg.Any<Preset>());
    }

    /// <summary>One click put every shortcut back, also one chosen for Emergency Stop.</summary>
    [Fact]
    public void ResetOfTheShortcuts_AsksFirst()
    {
        var vm = Create();
        var asked = "";
        avalonia.RunOnUiThread(() =>
        {
            vm.ConfirmAction = question => { asked = question; return Task.FromResult(false); };
            vm.ResetKeybindingsCommand.Execute(null);
        });

        Assert.StartsWith("Reset ", asked);
        _dispatcher.DidNotReceive().SendAsync(Arg.Any<SaveSettingCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The Calibration tab said "Connect the device first" while it was connected.</summary>
    [Fact]
    public void Calibration_AsksToConnect_OnlyWithoutADevice()
    {
        var vm = Create();
        avalonia.RunOnUiThread(() =>
        {
            Assert.StartsWith("Connect the device first", vm.CalibrationStatusText);
            vm.IsDeviceConnected = true;
            Assert.DoesNotContain("Connect", vm.CalibrationStatusText);
            vm.IsDeviceConnected = false;
            Assert.StartsWith("Connect the device first", vm.CalibrationStatusText);
        });
    }

    /// <summary>The video goes on behind the settings: the device joined it at once.</summary>
    [Fact]
    public void Calibration_Connect_PausesTheVideoFirst()
    {
        var vm = Create();
        avalonia.RunOnUiThread(() => vm.ConnectForCalibrationCommand.Execute(null));

        _coordinator.Received(1).PauseForSleepAsync(false); // pauses what plays or is asked for
    }

    /// <summary>A video that is still opening would play behind the settings, with the device.</summary>
    [Fact]
    public void Calibration_Connect_PausesAlsoWhatIsStillOpening()
    {
        var vm = Create();
        avalonia.RunOnUiThread(() =>
        {
            typeof(HandyPlaylistPlayer.App.ViewModels.PlayerViewModel)
                .GetField("_loading", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(vm.Player, 1);
            vm.ConnectForCalibrationCommand.Execute(null);
        });

        _coordinator.Received(1).PauseForSleepAsync(true);
    }

    /// <summary>The second connect took the connection away under the first one.</summary>
    [Fact]
    public void Calibration_Connect_WaitsForARunningConnect()
    {
        var vm = Create();
        _dispatcher.QueryAsync(Arg.Is<GetSettingQuery>(q => q.Key == SettingKeys.ConnectionKey), Arg.Any<CancellationToken>()).Returns("key");
        var connecting = new TaskCompletionSource<Unit>();
        _dispatcher.SendAsync(Arg.Any<ConnectDeviceCommand>(), Arg.Any<CancellationToken>()).Returns(connecting.Task);
        avalonia.RunOnUiThread(() =>
        {
            vm.Player.ConnectDeviceCommand.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            vm.ConnectForCalibrationCommand.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        });

        _dispatcher.Received(1).SendAsync(Arg.Any<ConnectDeviceCommand>(), Arg.Any<CancellationToken>());
        connecting.SetResult(default);
    }

    /// <summary>The video that asked for a key goes on behind the settings: the device joined it unseen.</summary>
    [Fact]
    public void SaveAndConnect_PausesTheVideoFirst()
    {
        var vm = Create();
        avalonia.RunOnUiThread(() =>
        {
            vm.ConnectionKey = "key";
            vm.SaveKeyAndConnectCommand.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        });

        _coordinator.Received(1).PauseForSleepAsync(false);
    }

    /// <summary>The next key then changed a shortcut that the list showed as the standard one.</summary>
    [Fact]
    public void ResetOfTheShortcuts_EndsTheWaitForAKey()
    {
        var vm = Create();
        avalonia.RunOnUiThread(() =>
        {
            vm.ConfirmAction = _ => Task.FromResult(true);
            vm.ResetKeybindingsCommand.Execute(null); // fills the list
            vm.StartKeyCaptureCommand.Execute(vm.Keybindings[0]);
            vm.ResetKeybindingsCommand.Execute(null);
            Assert.False(vm.IsCapturingKey);
        });
    }

    [Fact]
    public async Task SameName_WithOtherContent_IsKept()
    {
        var vm = Create();

        await vm.ImportJsonAsync("""
            {"Version":3,
             "Playlists":[{"Name":"Clips","Type":"folder","FolderPath":"/a"},{"Name":"Clips","Type":"folder","FolderPath":"/b"}],
             "Presets":[{"Name":"Soft","RangeMax":50},{"Name":"Soft","RangeMax":60},{"Name":"Soft","RangeMax":60}]}
            """);

        await _playlists.Received(1).CreateAsync("Clips", "folder", "/a");
        await _playlists.Received(1).CreateAsync("Clips", "folder", "/b");
        await _presets.Received(2).CreateAsync(Arg.Any<Preset>());
    }

    [Fact]
    public async Task SamePreset_OfTwoPlaylists_IsKeptForBoth()
    {
        var vm = Create();
        var next = 8;
        _playlists.CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>()).Returns(_ => next++);
        const string Json = """
            {"Version":3,"Playlists":[{"Name":"P"},{"Name":"Q"}],
             "Presets":[{"Name":"Soft","Playlist":0},{"Name":"Soft","Playlist":1},{"Name":"Soft","Playlist":1}]}
            """;

        await vm.ImportJsonAsync(Json);

        await _presets.Received(1).CreateAsync(Arg.Is<Preset>(p => p.PlaylistId == 8));
        await _presets.Received(1).CreateAsync(Arg.Is<Preset>(p => p.PlaylistId == 9));

        // Again, and from an older version that does not name the playlist: nothing is doubled.
        _playlists.GetAllAsync().Returns(new List<Playlist> { new() { Id = 8, Name = "P", Type = "static" }, new() { Id = 9, Name = "Q", Type = "static" } });
        _presets.GetAllAsync().Returns(new List<Preset> { new() { Name = "Soft", PlaylistId = 8 }, new() { Name = "Soft", PlaylistId = 9 } });
        _presets.ClearReceivedCalls();
        await vm.ImportJsonAsync(Json);
        await vm.ImportJsonAsync("""{"Version":3,"Presets":[{"Name":"Soft"}]}""");
        await _presets.DidNotReceive().CreateAsync(Arg.Any<Preset>());
    }

    /// <summary>Two playlists can have one name; the import made one of them, with the presets of both.</summary>
    [Fact]
    public async Task TwoPlaylistsOfOneName_StayTwo()
    {
        var vm = Create();
        var next = 8;
        _playlists.CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>()).Returns(_ => next++);
        const string Json = """
            {"Version":3,"Playlists":[{"Name":"P"},{"Name":"P"}],
             "Presets":[{"Name":"Soft","Playlist":0},{"Name":"Soft","Playlist":1}]}
            """;

        await vm.ImportJsonAsync(Json);

        await _playlists.Received(2).CreateAsync("P", "static", null);
        await _presets.Received(1).CreateAsync(Arg.Is<Preset>(p => p.PlaylistId == 8));
        await _presets.Received(1).CreateAsync(Arg.Is<Preset>(p => p.PlaylistId == 9));

        // Again: nothing is doubled.
        _playlists.GetAllAsync().Returns(new List<Playlist> { new() { Id = 9, Name = "P", Type = "static" }, new() { Id = 8, Name = "P", Type = "static" } });
        _presets.GetAllAsync().Returns(new List<Preset> { new() { Name = "Soft", PlaylistId = 8 }, new() { Name = "Soft", PlaylistId = 9 } });
        _playlists.ClearReceivedCalls();
        _presets.ClearReceivedCalls();
        await vm.ImportJsonAsync(Json);

        await _playlists.DidNotReceive().CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
        await _presets.DidNotReceive().CreateAsync(Arg.Any<Preset>());
    }

    [Fact]
    public async Task PresetOfAPlaylist_StaysWithIt()
    {
        var vm = Create();
        _playlists.GetAllAsync().Returns(new List<Playlist> { new() { Id = 7, Name = "Have", Type = "static" } });
        _playlists.CreateAsync("New", "static", null).Returns(8);

        await vm.ImportJsonAsync("""
            {"Version":3,"Playlists":[{"Name":"Have"},{"Name":"New"}],
             "Presets":[{"Name":"A","Playlist":0},{"Name":"B","Playlist":1,"EdgeThreshold":200,"EdgeReduction":0.3},{"Name":"C","Playlist":-1},{"Name":"D"}]}
            """);

        await _presets.Received(1).CreateAsync(Arg.Is<Preset>(p => p.Name == "A" && p.PlaylistId == 7));
        await _presets.Received(1).CreateAsync(Arg.Is<Preset>(p => p.Name == "B" && p.PlaylistId == 8 && p.EdgeThreshold == 200 && p.EdgeReduction == 0.3));
        await _presets.Received(2).CreateAsync(Arg.Is<Preset>(p => p.PlaylistId == null));
    }

    [Fact]
    public async Task GoodFile_AddsOnlyWhatIsNew()
    {
        var vm = Create();

        await vm.ImportJsonAsync("""
            {"Version":3,"PlaybackSettings":{"SeekStepSeconds":"20"},
             "Playlists":[{"Name":"Have","Type":"static"},{"Name":"New","Type":"smart","FilterJson":"{}"}],
             "Presets":[{"Name":"Have"},{"Name":"New","RangeMax":80}]}
            """);

        await _dispatcher.Received(1).SendAsync(new SaveSettingCommand(SettingKeys.SeekStepSeconds, "20"), Arg.Any<CancellationToken>());
        await _playlists.Received(1).CreateAsync("New", "smart", null);
        await _playlists.Received(1).UpdateFilterAsync(Arg.Any<int>(), "{}");
        await _playlists.Received(1).CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
        await _presets.Received(1).CreateAsync(Arg.Is<Preset>(p => p.Name == "New" && p.RangeMax == 80));
        await _presets.Received(1).CreateAsync(Arg.Any<Preset>());
    }

    /// <summary>An import added library folders, and nothing ever looked in them.</summary>
    [Fact]
    public void ImportThatAddsFolders_ScansThem_AndSaysSo()
    {
        var vm = Create();
        _dispatcher.SendAsync(Arg.Any<AddLibraryRootCommand>(), Arg.Any<CancellationToken>()).Returns(5);
        _dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        vm.ReadImportFileAsync = _ => Task.FromResult<string?>("""{"Version":3,"LibraryRoots":["/videos"]}""");
        var said = new List<string>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.StatusText)) said.Add(vm.StatusText); };

        Task import = null!;
        avalonia.RunOnUiThread(() => import = vm.ImportDataCommand.ExecuteAsync(null));
        Waits.Block(() => import.IsCompleted, "the import",
            () => avalonia.RunOnUiThread(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs()));

        Assert.True(import.IsCompletedSuccessfully);
        _dispatcher.Received(1).SendAsync(Arg.Any<ScanLibraryCommand>(), Arg.Any<CancellationToken>());
        Assert.Contains(said, text => text.Contains("Looking for videos", StringComparison.Ordinal));
        Assert.EndsWith("Scan complete", vm.StatusText);
    }

    /// <summary>A setting that was never changed was exported as empty, and an import leaves those out.</summary>
    [Fact]
    public async Task Export_WritesTheStandardValues()
    {
        var vm = Create();
        _dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());

        using var doc = JsonDocument.Parse(await vm.BuildExportJsonAsync());

        var root = doc.RootElement;
        foreach (var section in (string[])["MpvSettings", "PlaybackSettings", "PlayerControls", "DeviceSettings"])
            Assert.All(root.GetProperty(section).EnumerateObject(), setting => Assert.NotEqual("", setting.Value.GetString()));
        Assert.Equal("true", root.GetProperty("MpvSettings").GetProperty("Dither").GetString());
        Assert.Equal("Escape", KeybindingMap.FromJson(root.GetProperty("Keybindings").GetString()!).Escape);
        Assert.NotEqual("", root.GetProperty("Keybindings").GetString());
    }

    /// <summary>The export left out the range and the speed limit: a new PC played the full range without a limit.</summary>
    [Fact]
    public async Task ScriptSettings_GoAlongWithTheExport()
    {
        const string stored = """{"Now":{"RangeMin":20,"RangeMax":70,"SpeedLimit":150,"Intensity":0.8,"Invert":true,"EdgeThreshold":100,"EdgeReduction":0.4}}""";
        _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.ScriptSettings)).Returns(stored);
        _dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());
        var json = await Create().BuildExportJsonAsync();

        var saved = await ImportScriptSettings(json);

        Assert.Equal((20, 70, 150d, 0.8, true, 100d, 0.4), saved);
    }

    /// <summary>A preset of a playlist was in use: the settings of the user go into the file, not those of the preset.</summary>
    [Fact]
    public async Task Export_WhileAPlaylistPresetPlays_WritesTheSettingsOfTheUser()
    {
        const string stored = """
        {"Now":{"RangeMin":0,"RangeMax":100,"SpeedLimit":0,"Intensity":1,"EdgeReduction":0.5},
         "BeforePlaylist":{"RangeMin":20,"RangeMax":70,"SpeedLimit":150,"Intensity":1,"EdgeReduction":0.5},
         "OfPlaylist":{"RangeMin":0,"RangeMax":100,"SpeedLimit":0,"Intensity":1,"EdgeReduction":0.5}}
        """;
        _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.ScriptSettings)).Returns(stored);
        _dispatcher.QueryAsync(Arg.Any<GetLibraryRootsQuery>()).Returns(new List<LibraryRoot>());

        using var doc = JsonDocument.Parse(await Create().BuildExportJsonAsync());

        var settings = doc.RootElement.GetProperty("ScriptSettings");
        Assert.Equal((20, 70, 150d), (settings.GetProperty("RangeMin").GetInt32(), settings.GetProperty("RangeMax").GetInt32(),
            settings.GetProperty("SpeedLimit").GetDouble()));
    }

    [Fact]
    public async Task ImportedScriptSettings_StayInTheirLimits()
    {
        var saved = await ImportScriptSettings("""
            {"Version":3,"ScriptSettings":{"RangeMin":400,"RangeMax":-5,"SpeedLimit":-1,"Intensity":9,"EdgeThreshold":900,"EdgeReduction":0}}
            """);

        Assert.Equal((0, 100, 0d, 2d, false, 500d, 0.1), saved);
    }

    private async Task<(int, int, double, double, bool, double, double)> ImportScriptSettings(string json)
    {
        var vm = Create();
        string? written = null;
        _dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.ScriptSettings)).Returns((string?)null);
        _dispatcher.SendAsync(Arg.Is<SaveSettingCommand>(c => c.Key == SettingKeys.ScriptSettings), Arg.Any<CancellationToken>())
            .Returns(call => { written = ((SaveSettingCommand)call[0]).Value; return Task.CompletedTask; });

        var import = vm.ImportJsonAsync(json);
        Waits.Block(() => import.IsCompleted, "the import",
            () => avalonia.RunOnUiThread(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs()));
        await import;

        Assert.NotNull(written);
        var now = JsonDocument.Parse(written).RootElement.GetProperty("Now");
        double Number(string name) => now.GetProperty(name).GetDouble();
        return ((int)Number("RangeMin"), (int)Number("RangeMax"), Number("SpeedLimit"), Number("Intensity"),
            now.GetProperty("Invert").GetBoolean(), Number("EdgeThreshold"), Number("EdgeReduction"));
    }
}
