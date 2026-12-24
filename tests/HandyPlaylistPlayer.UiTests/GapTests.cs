using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Runtime;
using Xunit;

namespace HandyPlaylistPlayer.UiTests;

[Collection(UiCollection.Name)]
public sealed class GapTests(UiFixture ui)
{
    private const string Script = """{"actions":[{"at":0,"pos":0},{"at":1000,"pos":100},{"at":2000,"pos":0}]}""";

    [Fact]
    public Task DroppedFolder_GoesToTheLibrary_AndItsVideoCanBeShownInItsFolder() => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder("dropfolder", Script);
        var main = (MainViewModel)d.Window.DataContext!;
        var library = d.Service<LibraryViewModel>();

        await d.ClickAsync("Nav.NowPlaying");
        d.Window.SetFullscreen(main, true); // the window too, as F11 does
        UiDriver.Pump();

        await DropAsync(d, await d.Window.StorageProvider.TryGetFolderFromPathAsync(folder));
        await d.WaitUntilAsync(() => library.Items.Any(i => i.MediaItem.Filename == "dropfolder" && i.IsPaired),
            "the dropped folder is in the library");
        Assert.False(main.IsFullscreen);
        Assert.NotEqual(WindowState.FullScreen, d.Window.WindowState);
        Assert.Equal(1, main.SelectedNavIndex);

        var started = new List<ProcessStartInfo>();
        var usual = library.StartProcess;
        library.StartProcess = started.Add;
        try
        {
            var item = library.Items.First(i => i.MediaItem.Filename == "dropfolder");
            await library.ShowInFolderCommand.ExecuteAsync(item);
            var start = Assert.Single(started);
            var asked = start.Arguments + string.Join(' ', start.ArgumentList);
            Assert.Contains(OperatingSystem.IsLinux() ? folder : item.MediaItem.FullPath, asked);

            File.Delete(item.MediaItem.FullPath);
            await library.ShowInFolderCommand.ExecuteAsync(item);
            Assert.Single(started);
            Assert.StartsWith("The file is not there", library.StatusText);
        }
        finally { library.StartProcess = usual; }
        await d.ClickAsync("Nav.NowPlaying");
    });

    [Fact]
    public Task DroppedVideo_Opens_AndSaysThatConnectMovesTheHandy() => ui.RunAsync(async d =>
    {
        var folder = UiDriver.SeedFolder("dropvideo", Script);
        var video = Path.Combine(folder, "dropvideo.mp4");
        var player = d.Service<PlayerViewModel>();
        await d.ClickAsync("Nav.Library");
        var coordinator = d.Service<IPlaybackCoordinator>();

        await DropAsync(d, await d.Window.StorageProvider.TryGetFileFromPathAsync(video));
        await d.WaitUntilAsync(() => ui.Player.LoadedPath == video && player.CurrentScript != null, "the dropped video is open with its script");
        Assert.Equal(0, ((MainViewModel)d.Window.DataContext!).SelectedNavIndex);
        Assert.False(player.IsDeviceConnected);
        Assert.EndsWith("Press Connect to move the Handy with this script.", player.DeviceLine);
        d.Screenshot("not-connected");

        await player.ConnectDeviceCommand.ExecuteAsync(null);
        if (player.IsDeviceConnected) Assert.Equal(player.DeviceStatus, player.DeviceLine);
        await coordinator.EmergencyStopAsync();

        // A script that is dropped with its video goes before the one beside it.
        var other = Path.Combine(folder, "other.funscript");
        File.Copy(Path.Combine(folder, "dropvideo.funscript"), other);
        await DropAsync(d, await d.Window.StorageProvider.TryGetFileFromPathAsync(video),
            await d.Window.StorageProvider.TryGetFileFromPathAsync(other));
        await d.WaitUntilAsync(() => player.CurrentScriptPath == other, "the dropped script is in use");
        await coordinator.EmergencyStopAsync();
    });

    private static async Task DropAsync(UiDriver d, params IStorageItem?[] items)
    {
        var data = new DataTransfer();
        foreach (var item in items)
        {
            Assert.NotNull(item);
            data.Add(DataTransferItem.CreateFile(item));
        }
        var middle = new Point(d.Window.Bounds.Width / 2, d.Window.Bounds.Height / 2);
        foreach (var step in new[] { Avalonia.Input.Raw.RawDragEventType.DragEnter, Avalonia.Input.Raw.RawDragEventType.DragOver, Avalonia.Input.Raw.RawDragEventType.Drop })
        {
            d.Window.DragDrop(middle, step, data, DragDropEffects.Copy);
            UiDriver.Pump();
        }
        await Task.CompletedTask;
    }
}
