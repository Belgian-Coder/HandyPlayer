using System.Text;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Media.Mpv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>The real player plays a real video: everywhere else a fake one stands in for it.</summary>
public sealed class MpvPlaybackTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("handy-play-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task AfterAStop_PlayGoesOnAtTheSamePlace()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll")), "needs libmpv");
        using var player = new MpvMediaPlayerAdapter(new MpvSettings(HardwareDecode: "no", VoBackend: "null"),
            NullLogger<MpvMediaPlayerAdapter>.Instance);
        player.SetWindowHandle(IntPtr.Zero); // no video output, so no window

        await player.LoadAsync(TinyVideo(seconds: 20));
        Assert.InRange(player.DurationMs, 19_000, 21_000);
        await player.PlayAsync();
        await Waits.Until(() => player.State == PlaybackState.Playing && player.PositionMs >= 2000, "playing");

        await player.StopAsync();
        await Waits.Until(() => player.State == PlaybackState.Stopped, "stopped");
        await player.PlayAsync();

        Assert.InRange(player.PositionMs, 1800, 8000); // not from the start
        var back = player.PositionMs;
        await Waits.Until(() => player.State == PlaybackState.Playing && player.PositionMs >= back + 500, "playing on");
    }

    /// <summary>Uncompressed 16 x 16 grey frames, 10 a second: every ffmpeg reads them, and no file has to be stored.</summary>
    private string TinyVideo(int seconds)
    {
        var path = Path.Combine(_dir, "tiny.y4m");
        using var file = File.Create(path);
        file.Write(Encoding.ASCII.GetBytes("YUV4MPEG2 W16 H16 F10:1 Ip A1:1 C420\n"));
        var frame = new byte[16 * 16 * 3 / 2];
        Array.Fill(frame, (byte)128);
        for (var i = 0; i < seconds * 10; i++)
        {
            file.Write("FRAME\n"u8);
            file.Write(frame);
        }
        return path;
    }
}
