using HandyPlaylistPlayer.App.ViewModels;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class DroppedScriptTests
{
    [Theory]
    [InlineData("a.mp4", "other.funscript", "other.funscript")]
    [InlineData("b.mp4|a.mp4", "a.funscript|b.funscript", "b.funscript")]
    [InlineData("v.mp4", "v.roll.funscript|V.funscript", "V.funscript")]
    [InlineData("v.mp4", "x.funscript|v.mp4.funscript", "v.mp4.funscript")]
    [InlineData("v.mp4", "x.roll.funscript|x.funscript", null)]
    [InlineData("b.mp4|a.mp4", "a.funscript", null)]
    [InlineData("", "v.roll.funscript|v.funscript", "v.funscript")]
    [InlineData("v.mp4", "", null)]
    public void TheScriptNeverComesFromAGuess(string videos, string scripts, string? expected) => Assert.Equal(expected,
        MainViewModel.DroppedScript(videos.Split('|', StringSplitOptions.RemoveEmptyEntries), scripts.Split('|', StringSplitOptions.RemoveEmptyEntries)));
}
