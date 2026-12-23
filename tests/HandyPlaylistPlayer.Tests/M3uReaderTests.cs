using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class M3uReaderTests
{
    private static readonly string Folder = Path.GetFullPath("/lists");

    private static MediaItem Video(int id, string path) => new()
    {
        Id = id, FullPath = Path.GetFullPath(path), Filename = Path.GetFileNameWithoutExtension(path), Extension = Path.GetExtension(path),
    };

    private static readonly MediaItem[] Library =
    [
        Video(1, "/v/a.mp4"), Video(2, "/v/b.mp4"), Video(3, "/v/one/intro.mp4"), Video(4, "/v/two/intro.mp4"),
        Video(5, "/lists/near.mkv"), Video(6, "/v/with space.mp4"), Video(7, "/v/part #1.mp4"),
    ];

    private static IEnumerable<int> Ids(params string[] lines) => M3uReader.Match(lines, Folder, Library).Select(m => m.Id);

    [Fact]
    public void KeepsTheOrderOfTheFile_AndTakesEveryVideoOnce() =>
        Assert.Equal([2, 1], Ids("#EXTM3U", "#EXTINF:10,B", Library[1].FullPath, "", Library[0].FullPath, Library[1].FullPath));

    [Theory]
    [InlineData("near.mkv", 5)]
    [InlineData("../v/a.mp4", 1)]
    [InlineData(@"E:\old\B.MP4", 2)] // moved, or from another computer
    [InlineData(@"E:\old\two\intro.mp4", 4)] // two videos have this name: the folder decides
    public void FindsAVideo(string line, int id) => Assert.Equal([id], Ids(line));

    /// <summary>Two that match as well as each other: the first one was taken by chance.</summary>
    [Fact]
    public void TwoThatMatchEqually_GiveNone()
    {
        MediaItem[] library = [Video(1, "/drive1/Clips/intro.mp4"), Video(2, "/drive2/Clips/intro.mp4")];
        Assert.Empty(M3uReader.Match([@"F:\USB\Clips\intro.mp4"], Folder, library));
    }

    [Theory]
    [InlineData(1252)]
    [InlineData(65001)]
    [InlineData(1200)] // UTF-16, with its mark
    public void ReadLines_KnowsTheLettersOfOlderPrograms(int codePage)
    {
        var file = Path.GetTempFileName();
        try
        {
            var encoding = codePage == 1252 ? System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1252)! : System.Text.Encoding.GetEncoding(codePage);
            File.WriteAllText(file, "#EXTM3U\r\nCafé – l’Übung.mp4\r\n", encoding);
            Assert.Equal(["#EXTM3U", "Café – l’Übung.mp4"], M3uReader.ReadLines(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void SameFileAndFolderName_UsesTheWholePath()
    {
        MediaItem[] library = [Video(1, "/new/Show A/S1/01.mp4"), Video(2, "/new/Show B/S1/01.mp4")];
        Assert.Equal([2, 1], M3uReader.Match([@"E:\old\Show B\S1\01.mp4", @"E:\old\Show A\S1\01.mp4"], Folder, library).Select(m => m.Id));
    }

    [Fact]
    public void RelativePath_WinsFromAnotherVideoWithTheSameName()
    {
        MediaItem[] library = [Video(1, "/other/near.mkv"), Video(2, "/lists/near.mkv")];
        Assert.Equal([2], M3uReader.Match(["near.mkv"], Folder, library).Select(m => m.Id));
    }

    [Fact]
    public void NamesThatDifferOnlyInCapitals_AreTwoVideos()
    {
        MediaItem[] library = [Video(1, "/v/Clip.mp4"), Video(2, "/v/clip.mp4")];
        Assert.Equal([2, 1], M3uReader.Match([library[1].FullPath, library[0].FullPath], Folder, library).Select(m => m.Id));
    }

    [Fact]
    public void FindsAFileAddress() => Assert.Equal([6], Ids(new Uri(Library[5].FullPath).AbsoluteUri));

    [Theory]
    [InlineData("a.mkv")] // another format is another file
    [InlineData("https://example.com/stream")]
    [InlineData("unknown.mp4")]
    public void SkipsTheRest(string line) => Assert.Empty(Ids(line));

    [Fact]
    public void AnAddressWithANumberSign_IsReadToItsEnd() =>
        Assert.Equal([7], Ids(new Uri(Library[0].FullPath).AbsoluteUri.Replace("a.mp4", "part #1.mp4", StringComparison.Ordinal)));

    [Theory]
    [InlineData("https://example.com/a.mp4")]
    [InlineData("http://example.com/b")]
    public void AStreamOnTheInternet_IsNotAVideoOfTheLibrary(string line) => Assert.Empty(Ids(line));

    /// <summary>macOS can save "é" as two characters; another program writes it as one.</summary>
    [Fact]
    public void AnAccent_InAnotherSpelling_IsTheSameName()
    {
        MediaItem[] library = [new() { Id = 1, FullPath = Path.Combine(Folder, "Cafe\u0301.mp4"), Filename = "Cafe\u0301", Extension = ".mp4" }];
        Assert.Equal([1], M3uReader.Match(["Caf\u00e9.mp4"], Folder, library).Select(m => m.Id));
        Assert.Equal([1], M3uReader.Match(["/elsewhere/Caf\u00e9.mp4"], Folder, library).Select(m => m.Id));

        library = [new() { Id = 1, FullPath = "/lib/Album/clip.mp4", Filename = "clip", Extension = ".mp4" },
            new() { Id = 2, FullPath = "/lib/Cafe\u0301/clip.mp4", Filename = "clip", Extension = ".mp4" }];
        Assert.Equal([2], M3uReader.Match(["/elsewhere/Caf\u00e9/clip.mp4"], Folder, library).Select(m => m.Id));
    }

    [Fact]
    public void SeveralWithTheName_AndNoFolderThatMatches_IsNotGuessed()
    {
        var notFound = new HashSet<string>();

        Assert.Empty(M3uReader.Match([@"E:\old\three\intro.mp4", "intro.mp4"], Folder, Library, notFound));

        Assert.Equal(2, notFound.Count);
    }
}
