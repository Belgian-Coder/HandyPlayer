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

    private SettingsViewModel Create()
    {
        _playlists.GetAllAsync().Returns(new List<Playlist> { new() { Name = "Have", Type = "static" } });
        _presets.GetAllAsync().Returns(new List<Preset> { new() { Name = "Have" } });
        SettingsViewModel vm = null!;
        avalonia.RunOnUiThread(() =>
        {
            var handy = CreateHandy();
            vm = new SettingsViewModel(_dispatcher, handy, CreatePlayer(_dispatcher, handy), Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), _playlists, _presets, Substitute.For<IPlaybackCoordinator>(),
                NullLogger<SettingsViewModel>.Instance);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        });
        _dispatcher.ClearReceivedCalls();
        return vm;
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
}
