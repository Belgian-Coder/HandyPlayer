using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Storage;
using HandyPlaylistPlayer.Storage.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>An offset that the user saved belongs to a video and a script, also while they are not paired.</summary>
public sealed class SavedOffsetTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hp-offsets-").FullName;
    private PairingRepository _pairings = null!;
    private MediaFileRepository _media = null!;
    private int _root;
    private int _video, _first, _second;

    public async ValueTask InitializeAsync()
    {
        var config = new DatabaseConfig(Path.Combine(_dir, "library.db"));
        await new DatabaseMigrator(config, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        var roots = new LibraryRootRepository(config);
        var media = _media = new MediaFileRepository(config);
        _pairings = new PairingRepository(config);
        var root = _root = await roots.AddAsync(_dir);
        Task<int> Add(string name, bool isScript) => media.UpsertAsync(new MediaItem
        {
            LibraryRootId = root, FullPath = Path.Combine(_dir, name), Filename = name, Extension = Path.GetExtension(name), IsScript = isScript
        });
        _video = await Add("a.mp4", false);
        _first = await Add("a.funscript", true);
        _second = await Add("b.funscript", true);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private Task Auto(int script) => _pairings.ReplaceAutoPairingsAsync(
        [new Pairing { VideoFileId = _video, ScriptFileId = script, Confidence = 1 }]);

    [Fact]
    public async Task TheAutomaticPairChangesAndComesBack_TheOffsetIsThereAgain()
    {
        await Auto(_first);
        await _pairings.UpdateOffsetAsync(_video, _first, 120);

        await Auto(_second);
        Assert.Equal(0, (await _pairings.GetForVideoAsync(_video))!.OffsetMs);
        await Auto(_first);

        Assert.Equal(120, (await _pairings.GetForVideoAsync(_video))!.OffsetMs);
    }

    [Fact]
    public async Task AChosenScript_IsTheOnlyPairAtOnce_AndTheOffsetOfTheOtherStays()
    {
        await Auto(_first);
        await _pairings.UpdateOffsetAsync(_video, _first, 120);

        await _pairings.UpsertAsync(_video, _second, isManual: true);
        Assert.Empty(await _pairings.GetVideoIdsForScriptAsync(_first));
        await _pairings.UpsertAsync(_video, _first, isManual: true);

        Assert.Equal(120, (await _pairings.GetForVideoAsync(_video))!.OffsetMs);
    }

    [Fact]
    public async Task AGoneScriptWithOnlyASavedOffset_StaysInTheLibraryAsMissing()
    {
        await Auto(_first);
        await _pairings.UpdateOffsetAsync(_video, _first, 120);
        await _pairings.UpsertAsync(_video, _second, isManual: true);

        await _media.DeleteByRootAsync(_root, [Path.Combine(_dir, "a.mp4"), Path.Combine(_dir, "b.funscript")]);

        Assert.NotNull((await _media.GetByIdAsync(_first))?.MissingSince);
    }

    [Fact]
    public async Task AnOffsetSetBackToNone_StaysNone()
    {
        await Auto(_first);
        await _pairings.UpdateOffsetAsync(_video, _first, 120);
        await _pairings.UpdateOffsetAsync(_video, _first, 0);

        await Auto(_second);
        await Auto(_first);

        Assert.Equal(0, (await _pairings.GetForVideoAsync(_video))!.OffsetMs);
    }
}
