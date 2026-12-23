using System.IO.Abstractions;
using HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;
using HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;
using HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot;
using HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Storage;
using HandyPlaylistPlayer.Storage.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>A scan never deletes a row that carries the user's data: it marks it missing.</summary>
public sealed class MissingRowTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hp-missing-").FullName;
    private DatabaseConfig _config = null!;
    private LibraryRootRepository _roots = null!;
    private MediaFileRepository _media = null!;
    private PairingRepository _pairings = null!;
    private PlaylistRepository _playlists = null!;
    private int _root;

    public async ValueTask InitializeAsync()
    {
        _config = new DatabaseConfig(Path.Combine(_dir, "library.db"));
        await Migrate();
        _roots = new LibraryRootRepository(_config);
        _media = new MediaFileRepository(_config);
        _pairings = new PairingRepository(_config);
        _playlists = new PlaylistRepository(_config);
        Write("lib", "stays.mp4", "a video that stays"); // an empty folder counts as a drive that is away
        _root = await _roots.AddAsync(Path.Combine(_dir, "lib"));
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private Task Migrate() => new DatabaseMigrator(_config, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();

    private string Write(string folder, string name, string content = "data")
    {
        var path = Path.Combine(_dir, folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private Task Scan() =>
        new LibraryIndexer(new FileSystem(), _roots, _media, NullLogger<LibraryIndexer>.Instance).ScanAllAsync();

    private Task Pair() => new AutoPairingEngine(new FilenameNormalizer(), _media, _pairings,
        NullLogger<AutoPairingEngine>.Instance).RunPairingAsync();

    private async Task<MediaItem> Row(string path) => (await _media.GetByPathAsync(path))!;

    private async Task<object?> Sql(string sql)
    {
        await using var conn = new SqliteConnection(_config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private Task<object?> Marked(int id) => Sql($"SELECT missing_since IS NOT NULL FROM media_files WHERE id = {id}");

    /// <summary>1.1.23 refuses a database with a higher schema version.</summary>
    [Fact]
    public async Task TheColumnIsAdded_AndTheSchemaVersionStaysWhatItWas()
    {
        await Migrate();
        Assert.Equal(9L, await Sql("SELECT MAX(version) FROM schema_version"));
        Assert.Equal(1L, await Sql("SELECT COUNT(*) FROM pragma_table_info('media_files') WHERE name = 'missing_since'"));
    }

    [Fact]
    public async Task AScanMarksRowsWithData_AndDeletesTheOthers()
    {
        string[] names = ["place", "watched", "history", "listed", "manual", "offset", "plain"];
        var paths = names.ToDictionary(n => n, n => Write("lib", n + ".mp4", n));
        var manualScript = Write("lib", "chosen.funscript", "chosen");
        var offsetScript = Write("lib", "offset.funscript", "offset script");
        await Scan();
        var ids = new Dictionary<string, int>();
        foreach (var (name, path) in paths) ids[name] = (await Row(path)).Id;
        await _media.SaveLastPositionAsync(ids["place"], 1000);
        await _media.MarkWatchedAsync(ids["watched"], DateTime.UtcNow);
        await Sql($"INSERT INTO playback_history (media_file_id, started_at) VALUES ({ids["history"]}, '2026-01-01')");
        await _playlists.AddItemsBatchAsync(await _playlists.CreateAsync("p"), [ids["listed"]]);
        await _pairings.UpsertAsync(ids["manual"], (await Row(manualScript)).Id, isManual: true);
        await _pairings.UpsertAsync(ids["offset"], (await Row(offsetScript)).Id, isManual: false);
        await _pairings.UpdateOffsetAsync(ids["offset"], (await Row(offsetScript)).Id, 50);
        ids["chosen"] = (await Row(manualScript)).Id;
        ids["offset script"] = (await Row(offsetScript)).Id;
        foreach (var path in paths.Values.Append(manualScript).Append(offsetScript)) File.Delete(path);

        await Scan();

        Assert.Null(await _media.GetByIdAsync(ids["plain"]));
        foreach (var (name, id) in ids.Where(p => p.Key != "plain"))
            Assert.True(Equals(1L, await Marked(id)), name);
    }

    [Fact]
    public async Task AMissingVideo_IsNotListedAsPresent_ButCanBeFixed()
    {
        var video = Write("lib", "clip.mp4", "clip");
        var other = Write("lib", "other.mp4", "other video");
        var script = Write("lib", "chosen.funscript", "chosen");
        await Scan();
        var id = (await Row(video)).Id;
        var otherId = (await Row(other)).Id;
        var list = await _playlists.CreateAsync("p");
        await _playlists.AddItemsBatchAsync(list, [id]);
        await _pairings.UpsertAsync(otherId, (await Row(script)).Id, isManual: true);
        File.Delete(video);
        File.Delete(script);

        await Scan();

        Assert.DoesNotContain(await _media.GetAllVideosAsync(), m => m.Id == id);
        Assert.Empty(await _media.GetAllScriptsAsync());
        Assert.Empty(await _media.GetByIdsAsync([id])); // the saved queue
        Assert.Empty(await _playlists.GetItemsAsync(list));
        Assert.False((await _playlists.GetItemCountsAsync()).ContainsKey(list));
        Assert.DoesNotContain(await _playlists.GetFolderItemsAsync(Path.Combine(_dir, "lib")), m => m.Id == id);
        Assert.DoesNotContain(await _playlists.GetSmartItemsAsync("{}"), m => m.Id == id);
        Assert.Contains(await _playlists.GetSmartItemsAsync("""{"paired":"no"}"""), m => m.Id == otherId);
        Assert.Null(await _pairings.GetForVideoAsync(otherId));
        Assert.DoesNotContain(otherId, await _pairings.GetPairedVideoIdsAsync());
        Assert.Empty(await new FindScriptsForVideosHandler(_pairings, _media)
            .HandleAsync(new FindScriptsForVideosQuery([otherId]), TestContext.Current.CancellationToken));
        var missing = await new GetMissingFilesHandler(_media, _roots).HandleAsync(new GetMissingFilesQuery(), TestContext.Current.CancellationToken);
        Assert.Contains(missing, m => m.Id == id);
    }

    [Fact]
    public async Task AFileThatIsBack_HasItsDataAgain_AlsoWithAMarkThatAnOlderVersionLeft()
    {
        var video = Write("lib", "clip.mp4", "clip");
        await Scan();
        var id = (await Row(video)).Id;
        await _media.SaveLastPositionAsync(id, 1000);
        var list = await _playlists.CreateAsync("p");
        await _playlists.AddItemsBatchAsync(list, [id]);
        var away = Path.Combine(_dir, "away.mp4");
        File.Move(video, away);
        await Scan();
        Assert.Equal(1L, await Marked(id));

        File.Move(away, video);
        await Scan();

        Assert.Equal(0L, await Marked(id));
        Assert.Equal(1000, (await Row(video)).LastPositionMs);
        Assert.Single(await _playlists.GetItemsAsync(list));

        await Sql($"UPDATE media_files SET missing_since = '2026-01-01' WHERE id = {id}");
        await Scan();
        Assert.Equal(0L, await Marked(id));
    }

    [Theory]
    [InlineData("moved", "clip.mp4")]
    [InlineData("lib", "another name.mp4")]
    public async Task AMissingVideo_ThatTurnsUpLater_LeavesNoSecondRow(string folder, string name)
    {
        var video = Write("lib", "clip.mp4", "clip");
        await Scan();
        await _media.SaveLastPositionAsync((await Row(video)).Id, 1000);
        var time = File.GetLastWriteTimeUtc(video);
        File.Delete(video);
        await Scan();

        var there = Write(folder, name, "clip");
        File.SetLastWriteTimeUtc(there, time);
        if (folder != "lib") await _roots.AddAsync(Path.Combine(_dir, folder));
        await Scan();

        var row = Assert.Single(await _media.GetAllAsync(), m => m.Filename != "stays");
        Assert.Equal(there, row.FullPath);
        Assert.Equal(1000, row.LastPositionMs);
        Assert.Equal(0L, await Marked(row.Id));
    }

    [Fact]
    public async Task PairingKeepsTheOffsetOfAMissingVideo()
    {
        var video = Write("lib", "clip.mp4", "clip");
        var script = Write("lib", "clip.funscript", "script");
        await Scan();
        await Pair();
        var id = (await Row(video)).Id;
        await _pairings.UpdateOffsetAsync(id, (await Row(script)).Id, 50);
        File.Delete(video);
        await Scan();

        await Pair();

        Assert.Equal(50, (await _pairings.GetForVideoAsync(id))?.OffsetMs);
    }

    [Fact]
    public async Task RemovingItOrItsFolder_StillDeletesAMissingRow()
    {
        var one = Write("lib", "one.mp4", "one");
        var two = Write("lib", "two.mp4", "second");
        await Scan();
        var first = await Row(one);
        var second = await Row(two);
        await _media.SaveLastPositionAsync(first.Id, 1000);
        await _media.SaveLastPositionAsync(second.Id, 1000);
        File.Delete(one);
        File.Delete(two);
        await Scan();
        Assert.Equal(1L, await Marked(first.Id));

        await new RemoveMediaFromLibraryHandler(_media, _pairings, NullLogger<RemoveMediaFromLibraryHandler>.Instance)
            .HandleAsync(new RemoveMediaFromLibraryCommand(first), TestContext.Current.CancellationToken);
        Assert.Null(await _media.GetByIdAsync(first.Id));
        using var watcher = new LibraryWatcher(_roots, NSubstitute.Substitute.For<HandyPlaylistPlayer.Core.Dispatching.IDispatcher>(), NullLogger<LibraryWatcher>.Instance);
        await new RemoveLibraryRootHandler(_roots, watcher, _media, new LibraryScanLock())
            .HandleAsync(new RemoveLibraryRootCommand(_root), TestContext.Current.CancellationToken);
        Assert.Null(await _media.GetByIdAsync(second.Id));
    }

    [Theory]
    [InlineData("new", "ep.mp4", "another video, longer")]
    [InlineData("lib", "ep_v2.mp4", "another video, longer")]
    [InlineData("new", "other.mp4", "the twin!")] // the same size, another time
    public async Task AnotherFileAtTheMissingPath_IsNew_AndBothKeepTheirData(string folder, string name, string content)
    {
        var path = Write("lib", "ep.mp4", "the first");
        await Scan();
        var first = (await Row(path)).Id;
        await _media.SaveLastPositionAsync(first, 1000);
        File.Delete(path);
        await Scan();
        var source = Write(folder, name, content);
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-3));
        if (folder != "lib")
        {
            Write(folder, "keeps.mp4", "one that stays in this folder");
            await _roots.AddAsync(Path.Combine(_dir, folder));
        }
        await Scan();
        await _media.SaveLastPositionAsync((await Row(source)).Id, 2000);
        File.Move(source, path);

        await Scan();
        await Scan();

        Assert.Equal(2000, (await Row(path)).LastPositionMs);
        var old = (await _media.GetByIdAsync(first))!;
        Assert.Equal(1000, old.LastPositionMs);
        Assert.StartsWith(path, old.FullPath, StringComparison.Ordinal);
        var missing = await new GetMissingFilesHandler(_media, _roots).HandleAsync(new GetMissingFilesQuery(), TestContext.Current.CancellationToken);
        Assert.Equal(first, Assert.Single(missing).Id);
    }

    [Fact]
    public async Task AManualPairWithAMissingScript_DoesNotBlockAnotherScript_AndWinsAgainLater()
    {
        var video = Write("lib", "clip.mp4", "clip");
        var chosen = Write("lib", "chosen.funscript", "chosen");
        await Scan();
        var id = (await Row(video)).Id;
        var chosenId = (await Row(chosen)).Id;
        await _pairings.UpsertAsync(id, chosenId, isManual: true);
        var away = Path.Combine(_dir, "away.funscript");
        File.Move(chosen, away);
        var beside = Write("lib", "clip.funscript", "the other script");

        await Scan();
        await Pair();
        await Pair();

        var other = (await Row(beside)).Id;
        Assert.Equal(other, (await _pairings.GetForVideoAsync(id))?.ScriptFileId);
        Assert.Equal(other, (await _pairings.GetAllPairingsAsync())[id].ScriptFileId);

        File.Move(away, chosen);
        await Scan();
        await Pair();
        Assert.Equal(chosenId, (await _pairings.GetForVideoAsync(id))?.ScriptFileId);
    }

    [Fact]
    public async Task TheOffsetOfAMissingScript_OutlivesLaterPairingWithAnotherScript()
    {
        var video = Write("lib", "clip.mp4", "clip");
        var script = Write("lib", "clip.funscript", "script");
        Write(Path.Combine("lib", "scripts"), "clip.funscript", "the other script");
        await Scan();
        await Pair();
        var id = (await Row(video)).Id;
        var scriptId = (await Row(script)).Id;
        await _pairings.UpdateOffsetAsync(id, scriptId, 50);
        var away = Path.Combine(_dir, "away.funscript");
        File.Move(script, away);
        for (var i = 0; i < 2; i++)
        {
            await Scan();
            await Pair();
        }

        File.Move(away, script);
        await Scan();
        await Pair();

        var pair = await _pairings.GetForVideoAsync(id);
        Assert.Equal((scriptId, 50), (pair!.ScriptFileId, pair.OffsetMs));
    }

    [Fact]
    public async Task AnEmptiedSubfolder_IsNoDriveThatIsAway_AndTheDataFollowsTheVideoLater()
    {
        var video = Write(Path.Combine("lib", "Series"), "clip.mp4", "clip");
        await Scan();
        await _media.SaveLastPositionAsync((await Row(video)).Id, 1000);
        var away = Path.Combine(_dir, "away.mp4");
        File.Move(video, away);
        await Scan();
        await Scan();
        Assert.Equal("online", (await _roots.GetAllAsync()).Single().Status);

        var done = Path.Combine(_dir, "lib", "Done", "clip.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(done)!);
        File.Move(away, done);
        await Scan();

        Assert.Equal(1000, (await Row(done)).LastPositionMs);
        Assert.Null(await _media.GetByPathAsync(video));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the folder is removed instead of scanned
    public async Task AnOlderMissingCopy_DoesNotKeepARenamedCopyFromItsData(bool removeFolder)
    {
        var a = Write("lib", "a.mp4", "the same");
        var b = Write("lib", "b.mp4", "the same");
        var time = File.GetLastWriteTimeUtc(a);
        File.SetLastWriteTimeUtc(b, time);
        await Scan();
        await _media.SaveLastPositionAsync((await Row(a)).Id, 1000);
        var second = (await Row(b)).Id;
        await _media.SaveLastPositionAsync(second, 2000);
        File.Delete(a);
        await Scan();
        var c = Path.Combine(_dir, removeFolder ? "two" : "lib", "c.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(c)!);
        File.Move(b, c);

        if (removeFolder)
        {
            await _media.UpsertAsync(new MediaItem
            {
                LibraryRootId = await _roots.AddAsync(Path.Combine(_dir, "two")),
                FullPath = c, Filename = "c", Extension = ".mp4", FileSize = 8, ModifiedAt = time
            });
            using var watcher = new LibraryWatcher(_roots, NSubstitute.Substitute.For<HandyPlaylistPlayer.Core.Dispatching.IDispatcher>(), NullLogger<LibraryWatcher>.Instance);
            await new RemoveLibraryRootHandler(_roots, watcher, _media, new LibraryScanLock())
                .HandleAsync(new RemoveLibraryRootCommand(_root), TestContext.Current.CancellationToken);
        }
        else await Scan();

        Assert.Equal(2000, (await Row(c)).LastPositionMs);
        Assert.Null(await _media.GetByPathAsync(b));
    }

    /// <summary>"Relocate" or removing a folder dropped every other missing video from the queue.</summary>
    [Fact]
    public async Task UpdatingTheQueue_KeepsMissingVideos_AndDropsRemovedOnes()
    {
        var missing = Write("lib", "missing.mp4", "missing");
        var removed = Write("lib", "removed.mp4", "removed video");
        await Scan();
        var queue = new HandyPlaylistPlayer.Core.Runtime.QueueService();
        foreach (var path in new[] { missing, removed })
        {
            var row = await Row(path);
            await _media.SaveLastPositionAsync(row.Id, 1000);
            queue.Enqueue([new QueueItem { Video = row }]);
        }
        var kept = queue.Items[0].Video.Id;
        File.Delete(missing);
        await Scan();
        await _media.DeleteByIdAsync(queue.Items[1].Video.Id);

        await HandyPlaylistPlayer.Core.Runtime.QueueExtensions.RemoveGoneAsync(queue, _media);

        Assert.Equal(kept, Assert.Single(queue.Items).Video.Id);
    }

    [Fact]
    public async Task AMissingVideo_IsNotCountedAsPaired()
    {
        var video = Write("lib", "clip.mp4", "clip");
        var script = Write("lib", "chosen.funscript", "chosen");
        await Scan();
        var id = (await Row(video)).Id;
        await _pairings.UpsertAsync(id, (await Row(script)).Id, isManual: true);
        File.Delete(video);

        await Scan();

        Assert.DoesNotContain(id, await _pairings.GetPairedVideoIdsAsync());
    }

    /// <summary>Windows and macOS take "clip" and "Clip" for one name, but it can be another video.</summary>
    [Theory]
    [InlineData("another video, much longer")]
    [InlineData("the twin!")] // the same size, another time
    public async Task AnotherFile_WhoseNameDiffersOnlyInCase_DoesNotGetTheDataOfTheMissingOne(string content)
    {
        var path = Write("lib", "Clip.mp4", "the first");
        await Scan();
        var first = (await Row(path)).Id;
        await _media.SaveLastPositionAsync(first, 1000);
        File.Delete(path);
        await Scan();
        var other = Write("lib", "clip.mp4", content);
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-3));

        await Scan();
        await Scan();

        var old = await _media.GetByIdAsync(first);
        Assert.Equal(1000, old?.LastPositionMs);
        Assert.Equal(1L, await Marked(first));
        var now = Assert.Single(await _media.GetAllVideosAsync(), m => m.Filename != "stays");
        Assert.Equal((other, (long?)null), (now.FullPath, now.LastPositionMs));
        var missing = await new GetMissingFilesHandler(_media, _roots).HandleAsync(new GetMissingFilesQuery(), TestContext.Current.CancellationToken);
        Assert.Equal(first, Assert.Single(missing).Id);
    }

    /// <summary>A library of 1.1.23: the version is the newest one already, and the column is not there.</summary>
    [Fact]
    public async Task TheColumnIsAddedToALibraryOfTheSameSchemaVersion()
    {
        await Sql("ALTER TABLE media_files DROP COLUMN missing_since");
        await TheColumnIsAdded_AndTheSchemaVersionStaysWhatItWas();
    }

    [Theory]
    [InlineData(true)] // some copy programs set the time of the source at once
    [InlineData(false)]
    public async Task AMissingVideo_CopiedBackWhileAScanRuns_HasItsDataWhenTheCopyIsDone(bool hasItsTime)
    {
        var video = Write("lib", "clip.mp4", "the whole video");
        var time = File.GetLastWriteTimeUtc(video).AddDays(-3);
        File.SetLastWriteTimeUtc(video, time);
        await Scan();
        await _media.SaveLastPositionAsync((await Row(video)).Id, 1000);
        File.Delete(video);
        await Scan();
        Write("lib", "clip.mp4", "the who");
        if (hasItsTime) File.SetLastWriteTimeUtc(video, time);
        await Scan();
        Write("lib", "clip.mp4", "the whole video");
        File.SetLastWriteTimeUtc(video, time);

        await Scan();

        var row = Assert.Single(await _media.GetAllAsync(), m => m.Filename != "stays");
        Assert.Equal((video, 1000L), (row.FullPath, row.LastPositionMs));
    }

    [Fact]
    public async Task Reordering_APlaylist_LeavesItsMissingVideosInTheirPlaces()
    {
        var paths = new[] { "a", "b", "c", "d" }.Select(n => Write("lib", n + ".mp4", n)).ToArray();
        await Scan();
        var ids = new List<int>();
        foreach (var path in paths) ids.Add((await Row(path)).Id);
        var list = await _playlists.CreateAsync("p");
        await _playlists.AddItemsBatchAsync(list, ids);
        var away = Path.Combine(_dir, "away.mp4");
        File.Move(paths[1], away);
        await Scan();

        await _playlists.ReorderItemsAsync(list, [ids[3], ids[2], ids[0]]);
        File.Move(away, paths[1]);
        await Scan();

        Assert.Equal([ids[3], ids[1], ids[2], ids[0]], (await _playlists.GetItemsAsync(list)).Select(m => m.Id));
    }

    [Fact]
    public async Task MergingARow_KeepsItsManualScript_WhenThatOfTheTargetIsMissing()
    {
        var target = Write("lib", "new.mp4", "new");
        var source = Write("lib", "old.mp4", "older one");
        var lost = Write("lib", "lost.funscript", "lost");
        var works = Write("lib", "works.funscript", "the one that works");
        await Scan();
        var (to, from, script) = ((await Row(target)).Id, (await Row(source)).Id, (await Row(works)).Id);
        await _pairings.UpsertAsync(to, (await Row(lost)).Id, isManual: true);
        await _pairings.UpsertAsync(from, script, isManual: true);
        File.Delete(lost);
        await Scan();

        await _media.MergeIntoAsync(from, to);

        var pair = await _pairings.GetForVideoAsync(to);
        Assert.Equal((script, true), (pair?.ScriptFileId, pair?.IsManual));
        Assert.Equal(1L, await Sql($"SELECT COUNT(*) FROM pairings WHERE video_file_id = {to} AND is_manual = 1"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)] // the new file has the time of the second one
    [InlineData(false, true)] // their folder is removed instead of scanned
    [InlineData(true, true)]
    public async Task TwoGoneVideos_DoNotBothGiveTheirDataToOneNewFile(bool isTheSecond, bool removeFolder)
    {
        var made = DateTime.UtcNow.AddDays(-9);
        var one = Write(Path.Combine("lib", "one"), "ep.mp4", "episode 1");
        var two = Write(Path.Combine("lib", "two"), "ep.mp4", "episode 2");
        File.SetLastWriteTimeUtc(one, made);
        File.SetLastWriteTimeUtc(two, made.AddDays(1));
        await Scan();
        var first = (await Row(one)).Id;
        await _media.SaveLastPositionAsync(first, 1000);
        await _media.SaveLastPositionAsync((await Row(two)).Id, 2000);
        File.Delete(one);
        File.Delete(two);
        var folder = removeFolder ? "other" : "lib";
        var there = Write(folder, "ep.mp4", "episode ?");
        File.SetLastWriteTimeUtc(there, made.AddDays(isTheSecond ? 1 : 2));

        if (removeFolder)
        {
            Write(folder, "keeps.mp4", "one that stays in this folder");
            await _media.UpsertAsync(new MediaItem
            {
                LibraryRootId = await _roots.AddAsync(Path.Combine(_dir, folder)),
                FullPath = there, Filename = "ep", Extension = ".mp4", FileSize = 9, ModifiedAt = File.GetLastWriteTimeUtc(there)
            });
            using var watcher = new LibraryWatcher(_roots, NSubstitute.Substitute.For<HandyPlaylistPlayer.Core.Dispatching.IDispatcher>(), NullLogger<LibraryWatcher>.Instance);
            await new RemoveLibraryRootHandler(_roots, watcher, _media, new LibraryScanLock())
                .HandleAsync(new RemoveLibraryRootCommand(_root), TestContext.Current.CancellationToken);
        }
        else await Scan();

        Assert.Equal(isTheSecond ? 2000L : null, (await Row(there)).LastPositionMs);
        if (!removeFolder) Assert.Equal(1000, (await _media.GetByIdAsync(first))?.LastPositionMs);
    }

    [Fact]
    public async Task DeletingAnOldQueueItem_WhoseRowIsGone_LeavesTheNewFileAtItsPath()
    {
        var video = Write("lib", "clip.mp4", "clip");
        await Scan();
        var queued = await Row(video);
        await _media.DeleteByIdAsync(queued.Id);
        Write("lib", "clip.mp4", "another video");

        var gone = await new HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles.DeleteMediaFilesHandler(_media, _pairings, _roots,
                NullLogger<HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles.DeleteMediaFilesHandler>.Instance)
            .HandleAsync(new HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles.DeleteMediaFilesCommand([queued]), TestContext.Current.CancellationToken);

        Assert.Empty(gone);
        Assert.True(File.Exists(video));
    }
}
