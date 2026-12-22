using HandyPlaylistPlayer.Core.Services;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class FilenameNormalizerTests
{
    private readonly FilenameNormalizer _normalizer = new();

    [Fact]
    public void Normalize_RemovesExtension()
    {
        Assert.Equal("myvideo", _normalizer.Normalize("MyVideo.mp4"));
    }

    [Fact]
    public void Normalize_RemovesBracketGroups()
    {
        Assert.Equal("myvideo", _normalizer.Normalize("MyVideo [1080p] (HQ).mp4"));
    }

    [Fact]
    public void Normalize_RemovesKnownTags()
    {
        Assert.Equal("myvideo", _normalizer.Normalize("MyVideo.1080p.x264.mp4"));
    }

    [Fact]
    public void Normalize_ReplacesUnderscoresAndDashes()
    {
        Assert.Equal("my video title", _normalizer.Normalize("My_Video-Title.mp4"));
    }

    [Fact]
    public void Normalize_CollapsesWhitespace()
    {
        Assert.Equal("my video title", _normalizer.Normalize("My   Video    Title.mp4"));
    }

    [Fact]
    public void Normalize_MatchesVideoAndScript()
    {
        var videoNorm = _normalizer.Normalize("Scene_Name.1080p.x264.mp4");
        var scriptNorm = _normalizer.Normalize("Scene_Name.funscript");
        Assert.Equal(videoNorm, scriptNorm);
    }

    [Fact]
    public void Normalize_HandlesMixedTags()
    {
        Assert.Equal("cool scene", _normalizer.Normalize("Cool.Scene.4k.60fps.hevc.webm"));
    }

    [Fact]
    public void Normalize_EmptyString_ReturnsEmpty()
    {
        Assert.Equal("", _normalizer.Normalize(""));
    }

    [Theory]
    [InlineData("Cool_Scene_1080p_60fps_hevc.mp4", "Cool_Scene.funscript", true)]
    [InlineData("Cafe\u0301.mp4", "Caf\u00e9.funscript", true)] // macOS and Windows store this name differently
    [InlineData("Scene_VR_180.mp4", "Scene.funscript", true)]
    [InlineData("Scene 180 (VR).mp4", "Scene.funscript", true)]
    [InlineData("Session_180.mp4", "Session_360.funscript", false)]
    [InlineData("Session 180.mp4", "Session 360.funscript", false)]
    [InlineData("Session-180.mp4", "Session.funscript", false)]
    [InlineData("Movie.trailer.mp4", "Movie.funscript", false)]
    [InlineData("Movie (Trailer).mp4", "Movie.funscript", false)]
    [InlineData("Movie [HD Preview].mp4", "Movie.funscript", false)]
    [InlineData("Movie (Trailer).mp4", "Movie [trailer].funscript", true)]
    [InlineData("Movie (2023) [Studio].mp4", "Movie.funscript", true)]
    [InlineData("Movie.mp4", "Movie_preview.funscript", false)]
    public void Normalize_VideoAndScript(string video, string script, bool same) =>
        Assert.Equal(same, _normalizer.Normalize(video) == _normalizer.Normalize(script));
}
