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
/// The case table of a video whose path now holds another file, or whose content took the path of another video.
/// A video is its size and time. Its saved place stands for all its data. Scripts never move: when a script file of
/// the library no longer holds its own content, no video moves either.
/// </summary>
public sealed class FileIdentityTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hp-identity-").FullName;
    private LibraryRootRepository _roots = null!;
    private MediaFileRepository _media = null!;

    public async ValueTask InitializeAsync()
    {
        var config = new DatabaseConfig(Path.Combine(_dir, "library.db"));
        await new DatabaseMigrator(config, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        _roots = new LibraryRootRepository(config);
        _media = new MediaFileRepository(config);
        Directory.CreateDirectory(At("lib", ""));
        Directory.CreateDirectory(At("other", ""));
        await _roots.AddAsync(At("lib", ""));
        await _roots.AddAsync(At("other", ""));
        Write("other", "keep.mp4", "a file, so the folder is no empty drive", 9);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private string At(string folder, string name) => Path.Combine(_dir, folder, name);
    private string At(string name) => At("lib", name);

    /// <summary>Its content gives its size, the minute its time.</summary>
    private void Write(string folder, string name, string content, int minute)
    {
        File.WriteAllText(At(folder, name), content);
        File.SetLastWriteTimeUtc(At(folder, name), new DateTime(2026, 1, 1, 12, minute, 0, DateTimeKind.Utc));
    }

    private void Write(string name, string content, int minute) => Write("lib", name, content, minute);
    private void Move(string from, string to) => File.Move(At(from), At(to), overwrite: true);

    private void Swap(string a, string b)
    {
        Move(a, "swap.tmp");
        Move(b, a);
        Move("swap.tmp", b);
    }

    private LibraryIndexer Indexer() => new(new FileSystem(), _roots, _media, NullLogger<LibraryIndexer>.Instance);
    private Task Scan() => Indexer().ScanAllAsync();
    private async Task<long?> Place(string path) => (await _media.GetByPathAsync(path))!.LastPositionMs;
    private async Task Save(string path, long place) => await _media.SaveLastPositionAsync((await _media.GetByPathAsync(path))!.Id, place);

    /// <summary>a.mp4 with place 1 and b.mp4 with place 2.</summary>
    private async Task Two()
    {
        Write("a.mp4", "first", 1);
        Write("b.mp4", "second video", 2);
        await Scan();
        await Save(At("a.mp4"), 1);
        await Save(At("b.mp4"), 2);
    }

    [Fact]
    public async Task SwappedNames_TakeTheirDataAlong()
    {
        await Two();
        Swap("a.mp4", "b.mp4");

        await Scan();

        Assert.Equal(2, await Place(At("a.mp4")));
        Assert.Equal(1, await Place(At("b.mp4")));
        Assert.Equal(3, (await _media.GetAllAsync()).Count);
    }

    [Fact]
    public async Task SwappedNames_AreFoundByTheScanOfOneFolder()
    {
        await Two();
        Swap("a.mp4", "b.mp4");

        await Indexer().ScanRootAsync((await _roots.GetAllAsync()).First(r => r.Path == At("lib", "").TrimEnd(Path.DirectorySeparatorChar) || r.Path == At("lib", "")).Id);

        Assert.Equal(1, await Place(At("b.mp4")));
    }

    [Fact]
    public async Task RenamedOverAnotherVideo_KeepsItsData_AndTheOtherIsMissing()
    {
        await Two();
        var gone = (await _media.GetByPathAsync(At("b.mp4")))!.Id;
        Move("a.mp4", "b.mp4");
        Write("stays.mp4", "s", 3);

        await Scan();

        Assert.Equal(1, await Place(At("b.mp4")));
        var old = (await _media.GetByIdAsync(gone))!;
        Assert.NotNull(old.MissingSince);
        Assert.Equal(2, old.LastPositionMs);
    }

    [Theory]
    [InlineData("lib")]
    [InlineData("other")]
    public async Task ANewFileTakesTheOldName_TheDataFollowsTheContent(string folder)
    {
        await Two();
        File.Move(At("a.mp4"), At(folder, "c.mp4"));
        Write("a.mp4", "something else entirely", 4);

        await Scan();

        Assert.Equal(1, await Place(At(folder, "c.mp4")));
        Assert.Null(await Place(At("a.mp4")));
    }

    [Fact]
    public async Task ANewFileTakesTheOldName_AndOnlyThatFolderIsScanned()
    {
        await Two();
        File.Move(At("a.mp4"), At("other", "c.mp4"));
        Write("a.mp4", "something else entirely", 4);

        await Indexer().ScanRootAsync((await _media.GetByPathAsync(At("a.mp4")))!.LibraryRootId);

        Assert.Equal(1, await Place(At("other", "c.mp4")));
        Assert.Null(await Place(At("a.mp4")));
    }

    [Fact]
    public async Task SwappedVideosAndScripts_ScannedAsOneFolder_StayWhereTheyAre()
    {
        Write("a.funscript", "{}", 6);
        Write("b.funscript", "{ \"b\": 1 }", 7);
        await Two();
        Swap("a.mp4", "b.mp4");
        Swap("a.funscript", "b.funscript");

        await Indexer().ScanRootAsync((await _media.GetByPathAsync(At("a.mp4")))!.LibraryRootId);

        Assert.Equal(1, await Place(At("a.mp4")));
        Assert.Equal(2, await Place(At("b.mp4")));
    }

    [Fact]
    public async Task ASwapWithAVideoThatHasATwin_MovesNeither()
    {
        Write("twin.mp4", "second video", 2);
        await Two();
        Swap("a.mp4", "b.mp4");

        await Scan();

        Assert.Equal(1, await Place(At("a.mp4")));
        Assert.Equal(2, await Place(At("b.mp4")));
    }

    [Fact]
    public async Task APairingWrite_DoesNotHoldUpItsCaller_WhileTheDatabaseIsBusy()
    {
        Write("a.funscript", "{}", 6);
        await Two();
        var video = (await _media.GetByPathAsync(At("a.mp4")))!.Id;
        var script = (await _media.GetByPathAsync(At("a.funscript")))!.Id;
        var config = new DatabaseConfig(Path.Combine(_dir, "library.db"));
        var pairings = new PairingRepository(config);
        await using var scan = new SqliteConnection(config.ConnectionString);
        await scan.OpenAsync(TestContext.Current.CancellationToken);
        var busy = scan.BeginTransaction(deferred: false);

        var chosen = pairings.UpsertAsync(video, script, isManual: true);
        var saved = pairings.UpdateOffsetAsync(video, script, 40);

        Assert.False(chosen.IsCompleted); // the caller is back while the database is still taken
        await busy.RollbackAsync(TestContext.Current.CancellationToken);
        await chosen;
        Assert.True(await saved);
    }

    [Fact]
    public async Task ACopy_LeavesTheDataWithTheOriginal()
    {
        await Two();
        File.Copy(At("a.mp4"), At("copy.mp4"));

        await Scan();

        Assert.Equal(1, await Place(At("a.mp4")));
        Assert.Null(await Place(At("copy.mp4")));
    }

    [Fact]
    public async Task ChangedInPlace_KeepsItsData()
    {
        await Two();
        Write("a.mp4", "first, encoded again", 5);

        await Scan();

        Assert.Equal(1, await Place(At("a.mp4")));
    }

    [Theory]
    [InlineData("lib")]
    [InlineData("other")]
    public async Task AScriptFileThatChangedItsContent_HoldsEveryVideoWhereItIs(string folder)
    {
        Write(folder, "hand chosen.funscript", "{}", 6);
        await Two();
        Swap("a.mp4", "b.mp4");
        Write(folder, "hand chosen.funscript", "{ \"other\": 1 }", 7);

        await Scan();

        Assert.Equal(1, await Place(At("a.mp4")));
        Assert.Equal(2, await Place(At("b.mp4")));
    }

    [Fact]
    public async Task TwoVideosWithTheSameContent_StayWhereTheyAre()
    {
        Write("twin.mp4", "first", 1);
        await Two();
        Move("a.mp4", "b.mp4");

        await Scan();

        Assert.Equal(2, await Place(At("b.mp4")));
    }
}
