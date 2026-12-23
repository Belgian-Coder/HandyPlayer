using System.IO.Abstractions;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Storage;
using HandyPlaylistPlayer.Storage.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// A file is its kind, size and time; the path only says where it was last seen. Each video here gets a saved place
/// that stands for all its data. The other rows of the case table are in MissingRowTests and LibraryMovesTests.
/// </summary>
public sealed class FileIdentityTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hp-identity-").FullName;
    private DatabaseConfig _config = null!;
    private LibraryRootRepository _roots = null!;
    private MediaFileRepository _media = null!;
    private PairingRepository _pairings = null!;

    public async ValueTask InitializeAsync()
    {
        _config = new DatabaseConfig(Path.Combine(_dir, "library.db"));
        await new DatabaseMigrator(_config, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        _roots = new LibraryRootRepository(_config);
        _media = new MediaFileRepository(_config);
        _pairings = new PairingRepository(_config);
        Directory.CreateDirectory(At(""));
        await _roots.AddAsync(At(""));
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private string At(string name) => Path.Combine(_dir, "lib", name);

    /// <summary>Its content gives its size, the minute its time.</summary>
    private void Write(string name, string content, int minute)
    {
        File.WriteAllText(At(name), content);
        File.SetLastWriteTimeUtc(At(name), new DateTime(2026, 1, 1, 12, minute, 0, DateTimeKind.Utc));
    }

    private void Move(string from, string to) => File.Move(At(from), At(to), overwrite: true);

    private Task Scan() =>
        new LibraryIndexer(new FileSystem(), _roots, _media, NullLogger<LibraryIndexer>.Instance).ScanAllAsync();

    private Task Pair() => new AutoPairingEngine(new FilenameNormalizer(), _media, _pairings,
        NullLogger<AutoPairingEngine>.Instance).RunPairingAsync();

    private async Task<MediaItem> Row(string name) => (await _media.GetByPathAsync(At(name)))!;

    private async Task<long?> Place(string name) => (await Row(name)).LastPositionMs;

    private async Task Save(string name, long place) => await _media.SaveLastPositionAsync((await Row(name)).Id, place);

    /// <summary>a.mp4 with place 1 and b.mp4 with place 2.</summary>
    private async Task Two()
    {
        Write("a.mp4", "first", 1);
        Write("b.mp4", "second video", 2);
        await Scan();
        await Save("a.mp4", 1);
        await Save("b.mp4", 2);
    }

    [Fact]
    public async Task SwappedNames_TakeTheirDataAlong()
    {
        await Two();
        Move("a.mp4", "x");
        Move("b.mp4", "a.mp4");
        Move("x", "b.mp4");

        await Scan();

        Assert.Equal(2, await Place("a.mp4"));
        Assert.Equal(1, await Place("b.mp4"));
        Assert.Equal(2, (await _media.GetAllAsync()).Count);
    }

    [Fact]
    public async Task RenamedOverADeletedVideo_KeepsItsData_AndTheDeletedOneIsMissing()
    {
        await Two();
        var gone = (await Row("b.mp4")).Id;
        Move("a.mp4", "b.mp4");
        Write("stays.mp4", "s", 3);

        await Scan();

        Assert.Equal(1, await Place("b.mp4"));
        var old = (await _media.GetByIdAsync(gone))!;
        Assert.NotNull(old.MissingSince);
        Assert.Equal(2, old.LastPositionMs);
    }

    [Fact]
    public async Task ANewVideoUnderTheNameOfARenamedOne_GetsNoneOfItsData()
    {
        await Two();
        Move("a.mp4", "c.mp4");
        Write("a.mp4", "a new video that is longer", 4);

        await Scan();

        Assert.Equal(1, await Place("c.mp4"));
        Assert.Null(await Place("a.mp4"));
        Assert.Equal(2, await Place("b.mp4"));
    }

    [Fact]
    public async Task ScriptsThatWereRenamedWithTheirVideos_AreStillTheirs()
    {
        Write("a.mp4", "first", 1);
        Write("a.funscript", "1", 1);
        await Scan();
        await Pair();
        await Save("a.mp4", 1);
        await _pairings.UpdateOffsetAsync((await Row("a.mp4")).Id, (await Row("a.funscript")).Id, 50);
        Move("a.mp4", "c.mp4");
        Move("a.funscript", "c.funscript");
        Write("a.mp4", "a new video that is longer", 4);
        Write("a.funscript", "its script", 4);

        await Scan();
        await Pair();

        var pair = (await _pairings.GetForVideoAsync((await Row("c.mp4")).Id))!;
        Assert.Equal((await Row("c.funscript")).Id, pair.ScriptFileId);
        Assert.Equal(50, pair.OffsetMs);
        Assert.Equal((await Row("a.funscript")).Id, (await _pairings.GetForVideoAsync((await Row("a.mp4")).Id))!.ScriptFileId);
    }

    /// <summary>An edit is far more usual for a script than a rename, so a copy of the old one takes nothing.</summary>
    [Fact]
    public async Task AnEditedScript_KeepsItsData_AlsoWithACopyOfTheOldOne()
    {
        Write("a.mp4", "first", 1);
        Write("a.funscript", "1", 1);
        await Scan();
        await Pair();
        var script = (await Row("a.funscript")).Id;
        await _pairings.UpdateOffsetAsync((await Row("a.mp4")).Id, script, 50);
        Write("a backup.funscript", "1", 1);
        Write("a.funscript", "edited script", 5);

        await Scan();

        Assert.Equal(script, (await Row("a.funscript")).Id);
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("two copies of the old one")]
    public async Task WhenTheOldContentIsNowhereOrTwice_TheDataStaysAtItsPath(string how)
    {
        await Two();
        if (how != "edited")
        {
            File.Copy(At("a.mp4"), At("copy 1.mp4"));
            File.Copy(At("a.mp4"), At("copy 2.mp4"));
        }
        Write("a.mp4", "edited and longer", 6);

        await Scan();

        Assert.Equal(1, await Place("a.mp4"));
    }

    [Theory]
    [InlineData(".funscript")]
    [InlineData(".mp4.funscript")]
    [InlineData(".soft.funscript")]
    public async Task SwappedVideosAndScripts_StayTogether(string ending)
    {
        await Two();
        Write("a" + ending, "1", 1);
        Write("b" + ending, "script two", 2);
        await Scan();
        await _pairings.UpsertAsync((await Row("a.mp4")).Id, (await Row("a" + ending)).Id, isManual: true);
        foreach (var type in new[] { ".mp4", ending })
        {
            Move("a" + type, "x");
            Move("b" + type, "a" + type);
            Move("x", "b" + type);
        }

        await Scan();

        // Whether the data moved or not: the chosen script is still that of the video in the file.
        var video = (await _media.GetAllVideosAsync()).Single(v => v.LastPositionMs == 1);
        var script = (await _media.GetByIdAsync((await _pairings.GetForVideoAsync(video.Id))!.ScriptFileId))!;
        Assert.Equal(File.ReadAllText(video.FullPath) == "first" ? "1" : "script two", File.ReadAllText(script.FullPath));
        // A script with a name of its own cannot be seen to belong to a video, so then nothing moves.
        Assert.Equal(ending == ".soft.funscript" ? "a" : "b", video.Filename);
    }

    /// <summary>Its script is in a folder of its own: a video that moved without it would get the script of the other one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwappedVideos_WithScriptsElsewhere_StayPairedByTheirNames(bool ownLibraryFolder)
    {
        await Two();
        var scripts = ownLibraryFolder ? Path.Combine(_dir, "scripts") : At("scripts");
        Directory.CreateDirectory(scripts);
        if (ownLibraryFolder) await _roots.AddAsync(scripts);
        string Script(string name) => Path.Combine(scripts, name + ".funscript");
        File.WriteAllText(Script("a"), "1");
        File.WriteAllText(Script("b"), "script two");
        await Scan();
        await _pairings.UpsertAsync((await Row("a.mp4")).Id, (await _media.GetByPathAsync(Script("a")))!.Id, isManual: true);
        Move("a.mp4", "x");
        Move("b.mp4", "a.mp4");
        Move("x", "b.mp4");
        File.Move(Script("a"), Script("x"));
        File.Move(Script("b"), Script("a"));
        File.Move(Script("x"), Script("b"));

        await Scan();

        var video = (await _media.GetAllVideosAsync()).Single(v => v.LastPositionMs == 1);
        var script = (await _media.GetByIdAsync((await _pairings.GetForVideoAsync(video.Id))!.ScriptFileId))!;
        Assert.Equal(video.Filename, script.Filename);
    }

    [Fact]
    public async Task SwappedNames_WithOtherCapitals_EndRight()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "Linux keeps both spellings apart.");
        await Two();
        Move("a.mp4", "x");
        Move("b.mp4", "A.mp4");
        Move("x", "b.mp4");

        await Scan();

        Assert.Equal("online", (await _roots.GetAllAsync()).Single().Status);
        Assert.Equal(1, await Place("b.mp4"));
        Assert.Equal(2, await Place("A.mp4"));
    }

    [Fact]
    public async Task AVideoMovedToAPathThatARenamedOneLeft_KeepsItsData()
    {
        await Two();
        Move("a.mp4", "c.mp4");
        Move("b.mp4", "a.mp4");

        await Scan();

        Assert.Equal(1, await Place("c.mp4"));
        Assert.Equal(2, await Place("a.mp4"));
    }

    [Fact]
    public async Task ADeletedVideo_WithAnotherOneRenamedToItsNameInCapitals_GivesItNoData()
    {
        await Two();
        File.Delete(At("a.mp4"));
        Move("b.mp4", "A.mp4");

        await Scan();

        Assert.Equal(2, await Place("A.mp4"));
    }

    [Fact]
    public async Task AVideoAndItsScript_RenamedOverAnotherPair_KeepTheirData()
    {
        await Two();
        Write("a.funscript", "1", 1);
        Write("b.funscript", "script two", 2);
        await Scan();
        Move("a.mp4", "b.mp4");
        Move("a.funscript", "b.funscript");
        Write("stays.mp4", "s", 3);

        await Scan();

        Assert.Equal(1, await Place("b.mp4"));
    }

    [Fact]
    public async Task AnEditedScriptOfAnotherVideo_HoldsNothingUp()
    {
        await Two();
        Write("z.funscript", "z", 1);
        await Scan();
        Move("a.mp4", "x");
        Move("b.mp4", "a.mp4");
        Move("x", "b.mp4");
        Write("z.funscript", "edited", 8);

        await Scan();

        Assert.Equal(1, await Place("b.mp4"));
    }

    [Fact]
    public async Task ACopy_LeavesTheDataWithTheOriginal()
    {
        await Two();
        File.Copy(At("a.mp4"), At("copy.mp4"));

        await Scan();

        Assert.Equal(1, await Place("a.mp4"));
        Assert.Null(await Place("copy.mp4"));
    }

    [Fact]
    public async Task ARenamedVideo_WithAnotherExtension_KeepsItsData()
    {
        await Two();
        Move("a.mp4", "other name.mkv");

        await Scan();

        Assert.Equal(1, await Place("other name.mkv"));
        Assert.Equal(2, (await _media.GetAllAsync()).Count);
    }

    [Fact]
    public async Task ANameWithOtherCapitals_WithAccents_KeepsItsData()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux(), "Linux keeps both spellings apart.");
        Write("café.mp4", "first", 1);
        await Scan();
        await Save("café.mp4", 1);
        Move("café.mp4", "CAFÉ.mp4");

        await Scan();

        Assert.Equal(1, Assert.Single(await _media.GetAllAsync()).LastPositionMs);
        Assert.Equal(1, await Place("CAFÉ.mp4"));
    }
}
