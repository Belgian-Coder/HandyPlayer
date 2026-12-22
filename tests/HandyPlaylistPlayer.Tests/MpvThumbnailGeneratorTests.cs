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
}
