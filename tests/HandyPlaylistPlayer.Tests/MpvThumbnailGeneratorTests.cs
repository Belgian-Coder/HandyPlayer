using HandyPlaylistPlayer.Media.Mpv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>What the thumbnail service does without opening a video, so without mpv.</summary>
public sealed class MpvThumbnailGeneratorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("handy-thumbs-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private MpvThumbnailGenerator Create() => new(_dir, NullLogger<MpvThumbnailGenerator>.Instance);

    [Fact]
    public void Start_RemovesHalfWrittenThumbnails()
    {
        var left = Path.Combine(_dir, "hpthumb_0123.jpg");
        var thumbnail = Path.Combine(_dir, "7.jpg");
        File.WriteAllText(left, "");
        File.WriteAllText(thumbnail, "");

        using var generator = Create();

        Assert.False(File.Exists(left));
        Assert.True(File.Exists(thumbnail));
    }

    /// <summary>Another size in Settings only counted for new videos.</summary>
    [Fact]
    public void AnotherSize_MakesAllThumbnailsAgain()
    {
        var thumbnail = Path.Combine(_dir, "7.jpg");
        foreach (var (width, stays) in new[] { (320, true), (320, true), (640, false), (640, true), (320, false) })
        {
            File.WriteAllText(thumbnail, "");
            new MpvThumbnailGenerator(_dir, NullLogger<MpvThumbnailGenerator>.Instance, width, width * 9 / 16).Dispose();
            Assert.Equal(stays, File.Exists(thumbnail));
        }
    }

    [Fact]
    public async Task VideoWithoutAThumbnail_IsNotOpenedAgain_UntilItChanges()
    {
        var video = Path.Combine(_dir, "audio only.mp4");
        File.WriteAllText(video, "a");
        using var generator = Create();
        generator.RememberFailure(1, video, 20_000);

        // Opening it here would give no length: it is not a video.
        Assert.Equal(20_000, await generator.PrepareAsync(1, video, lengthNeeded: true, TestContext.Current.CancellationToken));
        Assert.Null(await generator.GetOrGenerateThumbnailAsync(1, video, TestContext.Current.CancellationToken));
        Assert.False(generator.FailedBefore(2, video, out _));

        File.WriteAllText(video, "changed");
        Assert.False(generator.FailedBefore(1, video, out _));
    }

    [Fact]
    public void MissingVideo_IsTriedAgain()
    {
        var video = Path.Combine(_dir, "away.mp4");
        using var generator = Create();
        generator.RememberFailure(1, video, null);
        File.WriteAllText(video, "a");
        Assert.False(generator.FailedBefore(1, video, out _));
    }

    /// <summary>A video that was replaced by another file kept its old picture.</summary>
    [Fact]
    public async Task ReplacedVideo_GetsANewPicture()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll")), "needs libmpv");
        // mpv opens a picture as a video of one frame: a 2 x 2 bitmap, no video file needed.
        var video = Path.Combine(_dir, "replaced.bmp");
        File.WriteAllBytes(video, Convert.FromBase64String(
            "Qk1GAAAAAAAAADYAAAAoAAAAAgAAAAIAAAABABgAAAAAABAAAAATCwAAEwsAAAAAAAAAAAAA/wAA/wAAAAD/AAD/AAAAAA=="));
        var picture = Path.Combine(_dir, "1.jpg");
        File.WriteAllText(picture, "old");
        using var generator = Create();

        await generator.PrepareAsync(1, video, lengthNeeded: true, TestContext.Current.CancellationToken);

        Assert.NotEqual("old", File.ReadAllText(picture));
    }
}
