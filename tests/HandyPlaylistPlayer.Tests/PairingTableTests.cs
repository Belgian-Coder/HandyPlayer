using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Storage;
using HandyPlaylistPlayer.Storage.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// The pairing table of TECHNICAL.md for numbered videos, and what becomes of a pair when another one takes its place.
/// The rows about names, folders and tags are in AutoPairingEngineTests.
/// </summary>
public sealed class PairingTableTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hp-pairs-").FullName;
    private MediaFileRepository _media = null!;
    private PairingRepository _pairings = null!;
    private PlaylistRepository _playlists = null!;
    private int _root;

    public async ValueTask InitializeAsync()
    {
        var config = new DatabaseConfig(Path.Combine(_dir, "library.db"));
        await new DatabaseMigrator(config, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        _media = new MediaFileRepository(config);
        _pairings = new PairingRepository(config);
        _playlists = new PlaylistRepository(config);
        _root = await new LibraryRootRepository(config).AddAsync(_dir);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private async Task<int> Add(string name, long size = 100, long? durationMs = null)
    {
        var path = Path.Combine(_dir, name);
        var extension = Path.GetExtension(name);
        await _media.UpsertBatchAsync([new MediaItem
        {
            LibraryRootId = _root, FullPath = path, Filename = Path.GetFileNameWithoutExtension(name), Extension = extension,
            FileSize = size, ModifiedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), IsScript = extension == ".funscript"
        }]);
        var id = (await _media.GetByPathAsync(path))!.Id;
        if (durationMs != null) await _media.SaveDurationAsync(id, size, durationMs.Value);
        return id;
    }

    private Task Pair() => new AutoPairingEngine(new FilenameNormalizer(), _media, _pairings,
        NullLogger<AutoPairingEngine>.Instance).RunPairingAsync();

    private async Task<int?> ScriptOf(int video) => (await _pairings.GetForVideoAsync(video))?.ScriptFileId;

    private async Task<int> Multiple() => (await _playlists.GetSmartItemsAsync("""{"paired":"multiple"}""")).Count;

    /// <summary>"Clip (2)" beside "Clip": a copy or a download of it, or another video with a name that says little.</summary>
    [Theory]
    [InlineData(100, 60_000L, 60_000L, true)]  // the same size: a copy
    [InlineData(200, 60_000L, 61_500L, true)]  // another size and the same length: a copy in another quality
    [InlineData(200, 60_000L, 90_000L, false)] // another length: another video
    [InlineData(200, 60_000L, null, true)]     // not played yet, so nobody knows
    [InlineData(200, null, 90_000L, true)]
    public async Task ANumberedVideo_TakesTheScriptOfItsTwin_UnlessItIsOfAnotherLength(long size, long? length, long? ownLength, bool takes)
    {
        await Add("Clip.mp4", 100, length);
        var numbered = await Add("Clip (2).mp4", size, ownLength);
        var script = await Add("Clip.funscript");

        await Pair();

        Assert.Equal(takes ? script : null, await ScriptOf(numbered));
    }

    [Fact]
    public async Task ANumberedVideoOfAnotherLength_TakesNoScriptNamedAfterTheVideoFileEither()
    {
        await Add("Clip.mp4", 100, 60_000);
        var numbered = await Add("Clip (2).mp4", 200, 90_000);
        await Add("Clip.mp4.funscript");

        await Pair();

        Assert.Null(await ScriptOf(numbered));
    }

    [Fact]
    public async Task TheOffsetOfAChosenScript_IsThere_WhenItIsChosenAgain()
    {
        var video = await Add("Clip.mp4");
        var first = await Add("first.funscript");
        var second = await Add("second.funscript");
        await _pairings.UpsertAsync(video, first, isManual: true);
        await _pairings.UpdateOffsetAsync(video, first, 70);

        await _pairings.UpsertAsync(video, second, isManual: true);
        await _pairings.UpsertAsync(video, first, isManual: true);

        Assert.Equal(70, (await _pairings.GetForVideoAsync(video))!.OffsetMs);
        Assert.Equal(0, await Multiple());
    }

    [Fact]
    public async Task ANumberedVideoAlone_TakesTheScriptWithoutANumber()
    {
        var video = await Add("Clip (1).mp4", durationMs: 60_000);
        var script = await Add("Clip.funscript");

        await Pair();

        Assert.Equal(script, await ScriptOf(video));
    }

    [Fact]
    public async Task APairWithASavedOffset_Stays_WhenTheLengthSaysItIsAnotherVideo()
    {
        await Add("Clip.mp4", 100, 60_000);
        var numbered = await Add("Clip (2).mp4", 200);
        var script = await Add("Clip.funscript");
        await Pair();
        await _pairings.UpdateOffsetAsync(numbered, script, 70);
        await _media.SaveDurationAsync(numbered, 200, 90_000);

        await Pair();

        Assert.Equal(70, (await _pairings.GetForVideoAsync(numbered))!.OffsetMs);
    }

    [Fact]
    public async Task AnOffset_IsStillThere_AfterAnotherScriptTookItsPlaceForAWhile()
    {
        var video = await Add("Clip.mp4");
        var far = await Add(Path.Combine("scripts", "Clip.funscript"));
        await Pair();
        await _pairings.UpdateOffsetAsync(video, far, 70);
        var near = await Add("Clip.funscript");

        await Pair();

        Assert.Equal(near, await ScriptOf(video));
        Assert.Equal(0, await Multiple());

        await _media.DeleteByIdAsync(near);
        await Pair();

        var pair = (await _pairings.GetForVideoAsync(video))!;
        Assert.Equal(far, pair.ScriptFileId);
        Assert.Equal(70, pair.OffsetMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70)]
    public async Task AChosenScript_IsTheOnlyOne_AtOnce(int offset)
    {
        var video = await Add("Clip.mp4");
        var found = await Add("Clip.funscript");
        var chosen = await Add("other.funscript");
        await Pair();
        await _pairings.UpdateOffsetAsync(video, found, offset);

        await _pairings.UpsertAsync(video, chosen, isManual: true);

        Assert.Equal(chosen, await ScriptOf(video));
        Assert.Equal(0, await Multiple());
    }
}
