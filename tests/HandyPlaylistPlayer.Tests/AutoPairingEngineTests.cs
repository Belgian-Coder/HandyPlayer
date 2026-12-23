using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class AutoPairingEngineTests
{
    private readonly IFilenameNormalizer _normalizer = new FilenameNormalizer();
    private readonly IMediaFileRepository _mediaRepo = Substitute.For<IMediaFileRepository>();
    private readonly IPairingRepository _pairingRepo = Substitute.For<IPairingRepository>();
    private readonly ILogger<AutoPairingEngine> _logger = Substitute.For<ILogger<AutoPairingEngine>>();
    private readonly AutoPairingEngine _engine;

    public AutoPairingEngineTests()
    {
        // Default: return empty dictionary for batch pairing lookup
        _pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>());
        _engine = new AutoPairingEngine(_normalizer, _mediaRepo, _pairingRepo, _logger);
    }

    private static MediaItem MakeVideo(int id, string folder, string name) => new()
    {
        Id = id, FullPath = Path.Combine(folder, name + ".mp4"),
        Filename = name, Extension = ".mp4", IsScript = false
    };

    private static MediaItem MakeScript(int id, string folder, string name) => new()
    {
        Id = id, FullPath = Path.Combine(folder, name + ".funscript"),
        Filename = name, Extension = ".funscript", IsScript = true
    };

    [Fact]
    public async Task NamesThatDifferOnlyInCapitals_GetTheirOwnScript()
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/videos", "Clip"), MakeVideo(2, "/videos", "clip")]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, "/videos", "Clip"), MakeScript(4, "/videos", "clip")]);

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(Arg.Is<IReadOnlyList<Pairing>>(p =>
            p.Any(x => x.VideoFileId == 1 && x.ScriptFileId == 3) && p.Any(x => x.VideoFileId == 2 && x.ScriptFileId == 4)));
    }

    /// <summary>What stands between brackets does not count for a name, so all of these are "scene" or "movie".</summary>
    [Theory]
    [InlineData("Scene (1)", "Scene (2)", "/scripts", true)]
    [InlineData("Movie", "Movie.1080p", "/scripts", true)]
    [InlineData("Scene (1)", "Scene (2)", "/videos", false)] // only the script of the first one is there
    [InlineData("Scene [Part 1]", "Scene [Part 2]", "/scripts", false)]
    public async Task VideosWithAlmostTheSameName_DoNotGetEachOthersScript(string one, string two, string scripts, bool hasSecond)
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/videos", one), MakeVideo(2, "/videos", two)]);
        _mediaRepo.GetAllScriptsAsync().Returns(hasSecond ? [MakeScript(3, scripts, one), MakeScript(4, scripts, two)] : [MakeScript(3, scripts, one)]);
        List<(int, int)> pairs = [];
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => pairs = [.. p.Select(x => (x.VideoFileId, x.ScriptFileId))]));
        await _engine.RunPairingAsync();
        Assert.Equal(hasSecond ? [(1, 3), (2, 4)] : [(1, 3)], pairs.Order());
    }

    /// <summary>The script without a number came first in the list and went to "Scene (2)": the device made its moves.</summary>
    [Fact]
    public async Task TheScriptWithTheNumberOfTheVideo_GoesBeforeOneWithout()
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/videos", "Scene (2) 1080p")]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, "/videos", "Scene"), MakeScript(4, "/videos", "Scene (2)")]);
        List<(int, int)> pairs = [];
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => pairs = [.. p.Select(x => (x.VideoFileId, x.ScriptFileId))]));
        await _engine.RunPairingAsync();
        Assert.Equal([(1, 4)], pairs);
    }

    /// <summary>"01" says too little: in another folder it is paired only when one video and one script have that name.</summary>
    [Theory]
    [InlineData("01", "01", 1, 1)]
    [InlineData("01", "01", 2, 0)] // two scripts, also two copies
    [InlineData("01 1080p", "01 1080p", 1, 0, "/d")] // two videos, one script
    [InlineData("01 1080p", "01", 1, 0, "/d")]
    public async Task ANameOfOnlyANumber_CrossesFoldersOnlyWhenBothAreTheOnlyOne(string video, string other, int scripts, int pairs, string? otherFolder = null)
    {
        _mediaRepo.GetAllVideosAsync().Returns(otherFolder == null ? [MakeVideo(1, "/a", video)] : [MakeVideo(1, "/a", video), MakeVideo(2, otherFolder, other)]);
        _mediaRepo.GetAllScriptsAsync().Returns(Enumerable.Range(0, scripts).Select(i => MakeScript(3 + i, "/b" + i, "01")).ToList());
        var count = -1;
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => count = p.Count));
        await _engine.RunPairingAsync();
        Assert.Equal(pairs, count);
    }

    /// <summary>A newer rule finds no pair any more: the offset that the user saved for it was deleted with it.</summary>
    [Fact]
    public async Task APairWithASavedOffset_Stays_WhenNoRuleFindsIt()
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/hd", "123456"), MakeVideo(2, "/4k", "123456")]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, "/scripts", "123456")]);
        _pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>
        {
            [1] = new() { VideoFileId = 1, ScriptFileId = 3, OffsetMs = 120, Confidence = 0.7 },
            [2] = new() { VideoFileId = 2, ScriptFileId = 3, Confidence = 0.7 },
        });
        List<(int, int, int)> pairs = [];
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => pairs = [.. p.Select(x => (x.VideoFileId, x.ScriptFileId, x.OffsetMs))]));
        await _engine.RunPairingAsync();
        Assert.Equal([(1, 3, 120)], pairs);
    }

    [Theory]
    [InlineData("Scene (2)")]
    [InlineData("Scene (2) 720p")]
    public async Task ANumberedVideo_TakesItsOwnScriptElsewhere_BeforeTheOneWithoutANumberBesideIt(string second)
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/videos", "Scene 1080p"), MakeVideo(2, "/videos", second)]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, "/videos", "Scene"), MakeScript(4, "/scripts", "Scene (2)")]);
        List<(int, int)> pairs = [];
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => pairs = [.. p.Select(x => (x.VideoFileId, x.ScriptFileId))]));
        await _engine.RunPairingAsync();
        Assert.Equal([(1, 3), (2, 4)], pairs.Order());
    }

    /// <summary>"180" is left out of a name as a tag, so nothing remains of it: it says as little as "01".</summary>
    [Fact]
    public async Task ANameOfWhichNothingRemains_IsNotPairedAcrossFolders()
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/a", "180"), MakeVideo(2, "/d", "180")]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, "/b", "180")]);
        var count = -1;
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => count = p.Count));
        await _engine.RunPairingAsync();
        Assert.Equal(0, count);
    }

    /// <summary>"Scene (2)" got the script of the other video "Scene" beside it. A second download has the same size.</summary>
    [Theory]
    [InlineData(20, false, "Scene")]
    [InlineData(10, true, "Scene")]
    [InlineData(20, false, "Scene.mp4")] // "Scene.mp4.funscript"
    [InlineData(20, false, "Scene", "/scripts")]
    [InlineData(20, true, "Scene", "/videos", "Scene [180]")] // a format, not a second file of that name
    public async Task ANumberedVideo_SharesTheScriptOfTheOtherOne_OnlyWhenTheyAreOfOneSize(long size, bool shares, string script,
        string scripts = "/videos", string other = "Scene (2)")
    {
        var videos = new[] { MakeVideo(1, "/videos", "Scene"), MakeVideo(2, "/videos", other) };
        (videos[0].FileSize, videos[1].FileSize) = (10, size);
        _mediaRepo.GetAllVideosAsync().Returns([.. videos]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, scripts, script)]);
        List<(int, int)> pairs = [];
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => pairs = [.. p.Select(x => (x.VideoFileId, x.ScriptFileId))]));
        await _engine.RunPairingAsync();
        Assert.Equal(shares ? [(1, 3), (2, 3)] : [(1, 3)], pairs.Order());
    }

    /// <summary>A script of its own folder goes before one with exactly the same name in another folder.</summary>
    [Fact]
    public async Task TheScriptBesideTheVideo_GoesFirst()
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/a", "Scene"), MakeVideo(2, "/b", "Scene")]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, "/a", "Scene.720p"), MakeScript(4, "/b", "Scene")]);
        List<(int, int)> pairs = [];
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => pairs = [.. p.Select(x => (x.VideoFileId, x.ScriptFileId))]));
        await _engine.RunPairingAsync();
        Assert.Equal([(1, 3), (2, 4)], pairs.Order());
    }

    /// <summary>The script of another video in the folder does not go before the one with exactly the right name.</summary>
    [Fact]
    public async Task TheScriptOfAnotherVersion_GoesLast()
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/a", "Movie"), MakeVideo(2, "/a", "Movie.1080p")]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, "/a", "Movie"), MakeScript(4, "/scripts", "Movie.1080p")]);
        List<(int, int)> pairs = [];
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => pairs = [.. p.Select(x => (x.VideoFileId, x.ScriptFileId))]));
        await _engine.RunPairingAsync();
        Assert.Equal([(1, 3), (2, 4)], pairs.Order());
    }

    /// <summary>A browser calls the second download "Clip (1)": its script can still be "Clip".</summary>
    [Fact]
    public async Task ANumberOfTheBrowser_StillFindsTheScript()
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/videos", "Clip (1)"), MakeVideo(2, "/other", "Film")]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(3, "/videos", "Clip"), MakeScript(4, "/scripts", "Film (1)")]);
        List<(int, int)> pairs = [];
        await _pairingRepo.ReplaceAutoPairingsAsync(Arg.Do<IReadOnlyList<Pairing>>(p => pairs = [.. p.Select(x => (x.VideoFileId, x.ScriptFileId))]));
        await _engine.RunPairingAsync();
        Assert.Equal([(1, 3), (2, 4)], pairs.Order());
    }

    [Fact]
    public async Task RunPairing_ExactMatch_SameFolder_Confidence1()
    {
        var video = MakeVideo(1, "/videos", "TestVideo");
        var script = MakeScript(2, "/videos", "TestVideo");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 1 && l[0].VideoFileId == 1 && l[0].ScriptFileId == 2 && !l[0].IsManual && l[0].Confidence == 1.0));
    }

    [Fact]
    public async Task RunPairing_NormalizedMatch_SameFolder_Confidence09()
    {
        var video = MakeVideo(1, "/videos", "My Video [1080p]");
        var script = MakeScript(2, "/videos", "My_Video");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 1 && l[0].VideoFileId == 1 && l[0].ScriptFileId == 2 && !l[0].IsManual && l[0].Confidence == 0.9));
    }

    [Fact]
    public async Task RunPairing_CrossFolderMatch_Confidence07()
    {
        var video = MakeVideo(1, "/videos", "SomeVideo");
        var script = MakeScript(2, "/scripts", "SomeVideo");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 1 && l[0].VideoFileId == 1 && l[0].ScriptFileId == 2 && !l[0].IsManual && l[0].Confidence == 0.7));
    }

    [Fact]
    public async Task RunPairing_NoMatch_NoPairing()
    {
        var video = MakeVideo(1, "/videos", "VideoA");
        var script = MakeScript(2, "/scripts", "CompletelyDifferent");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 0));
    }

    [Fact]
    public async Task RunPairing_ManualPairing_NotOverridden()
    {
        var video = MakeVideo(1, "/videos", "TestVideo");
        var script = MakeScript(2, "/videos", "TestVideo");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);
        _pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>
        {
            [1] = new() { IsManual = true, VideoFileId = 1, ScriptFileId = 99 }
        });

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 0));
    }

    [Fact]
    public async Task RunPairing_ExactMatchWinsOverNormalized()
    {
        var video = MakeVideo(1, "/videos", "TestVideo");
        var exactScript = MakeScript(2, "/videos", "TestVideo");
        var normScript = MakeScript(3, "/videos", "Test_Video");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([normScript, exactScript]);

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 1 && l[0].VideoFileId == 1 && l[0].ScriptFileId == 2 && !l[0].IsManual && l[0].Confidence == 1.0));
    }

    [Fact]
    public async Task FindScriptForVideo_ReturnsMatchedScript()
    {
        var script = MakeScript(5, "/scripts", "MyScript");
        _pairingRepo.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 5 });
        _mediaRepo.GetByIdAsync(5).Returns(script);

        var result = await _engine.FindScriptForVideoAsync(1);

        Assert.NotNull(result);
        Assert.Equal(5, result.Id);
    }

    [Fact]
    public async Task FindScriptForVideo_NoPairing_ReturnsNull()
    {
        _pairingRepo.GetForVideoAsync(1).Returns((Pairing?)null);

        var result = await _engine.FindScriptForVideoAsync(1);

        Assert.Null(result);
    }

    [Fact]
    public async Task RunPairing_AlreadyCancelled_KeepsExistingPairings()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _engine.RunPairingAsync(new CancellationToken(canceled: true)));

        await _pairingRepo.DidNotReceive().ClearAutoPairingsAsync();
        await _pairingRepo.DidNotReceive().ReplaceAutoPairingsAsync(Arg.Any<IReadOnlyList<Pairing>>());
    }

    [Fact]
    public async Task RunPairing_Rescan_RestoresSavedOffset_ForSameVideoScriptPair()
    {
        var video = MakeVideo(1, "/videos", "TestVideo");
        var script = MakeScript(2, "/videos", "TestVideo");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);
        _pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>
        {
            [1] = new() { IsManual = false, VideoFileId = 1, ScriptFileId = 2, OffsetMs = -120 }
        });

        await _engine.RunPairingAsync();

        await _pairingRepo.DidNotReceive().ClearAutoPairingsAsync();
        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 1 && l[0].VideoFileId == 1 && l[0].ScriptFileId == 2 && !l[0].IsManual && l[0].Confidence == 1.0 && l[0].OffsetMs == -120));
    }

    [Fact]
    public async Task RunPairing_Rescan_ZeroOffset_DoesNotWriteOffset()
    {
        var video = MakeVideo(1, "/videos", "TestVideo");
        var script = MakeScript(2, "/videos", "TestVideo");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);
        _pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>
        {
            [1] = new() { IsManual = false, VideoFileId = 1, ScriptFileId = 2, OffsetMs = 0 }
        });

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 1 && l[0].VideoFileId == 1 && l[0].ScriptFileId == 2 && l[0].OffsetMs == 0));
        await _pairingRepo.DidNotReceive().UpdateOffsetAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>());
    }

    [Fact]
    public async Task RunPairing_Rescan_DifferentScriptMatch_DoesNotRestoreOldOffset()
    {
        var video = MakeVideo(1, "/videos", "TestVideo");
        var script = MakeScript(2, "/videos", "TestVideo");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);
        // Saved offset belongs to a different script (99) — it must not bleed into the new pair.
        _pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>
        {
            [1] = new() { IsManual = false, VideoFileId = 1, ScriptFileId = 99, OffsetMs = -120 }
        });

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 1 && l[0].VideoFileId == 1 && l[0].ScriptFileId == 2 && l[0].OffsetMs == 0));
    }

    [Fact]
    public async Task RunPairing_Rescan_ManualPairingWithOffset_LeftUntouched()
    {
        var video = MakeVideo(1, "/videos", "TestVideo");
        var script = MakeScript(2, "/videos", "TestVideo");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns([script]);
        _pairingRepo.GetAllPairingsAsync().Returns(new Dictionary<int, Pairing>
        {
            [1] = new() { IsManual = true, VideoFileId = 1, ScriptFileId = 2, OffsetMs = -120 }
        });

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(
            Arg.Is<IReadOnlyList<Pairing>>(l => l.Count == 0));
        await _pairingRepo.DidNotReceive().UpdateOffsetAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>());
    }

    [Fact]
    public async Task RunPairing_SerializesConcurrentRuns()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int concurrent = 0, maxConcurrent = 0;

        _mediaRepo.GetAllVideosAsync().Returns(async _ =>
        {
            var c = Interlocked.Increment(ref concurrent);
            maxConcurrent = Math.Max(maxConcurrent, c);
            if (c == 1 && !firstEntered.Task.IsCompleted)
            {
                firstEntered.SetResult();
                await releaseFirst.Task;
            }
            Interlocked.Decrement(ref concurrent);
            return new List<MediaItem>();
        });
        _mediaRepo.GetAllScriptsAsync().Returns([]);

        var run1 = _engine.RunPairingAsync();
        await firstEntered.Task;
        var run2 = _engine.RunPairingAsync();
        await Task.Yield();
        releaseFirst.SetResult();

        await Task.WhenAll(run1, run2);
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public async Task RunPairing_CancelledMidRun_DoesNotReplacePairings()
    {
        using var cts = new CancellationTokenSource();
        var video = MakeVideo(1, "/videos", "TestVideo");
        var script = MakeScript(2, "/videos", "TestVideo");
        _mediaRepo.GetAllVideosAsync().Returns([video]);
        _mediaRepo.GetAllScriptsAsync().Returns(_ =>
        {
            cts.Cancel();
            return Task.FromResult(new List<MediaItem> { script });
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.RunPairingAsync(cts.Token));

        await _pairingRepo.DidNotReceive().ReplaceAutoPairingsAsync(Arg.Any<IReadOnlyList<Pairing>>());
        await _pairingRepo.DidNotReceive().ClearAutoPairingsAsync();
    }

    /// <summary>Without their extension and tags, both names are "movie": the first script then went to both videos.</summary>
    [Fact]
    public async Task ScriptsWithTheExtensionOfTheVideo_GoToTheirOwnVideo()
    {
        _mediaRepo.GetAllVideosAsync().Returns([MakeVideo(1, "/videos", "Movie"), MakeVideo(2, "/videos", "Movie.1080p")]);
        _mediaRepo.GetAllScriptsAsync().Returns([MakeScript(12, "/videos", "Movie.1080p.mp4"), MakeScript(11, "/videos", "Movie.mp4")]);

        await _engine.RunPairingAsync();

        await _pairingRepo.Received(1).ReplaceAutoPairingsAsync(Arg.Is<IReadOnlyList<Pairing>>(l =>
            l.Count == 2 && l.All(p => p.ScriptFileId == p.VideoFileId + 10)));
    }
}
