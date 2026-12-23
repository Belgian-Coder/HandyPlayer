using System.IO.Abstractions;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.AddLibraryRoot;
using HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;
using HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot;
using HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Storage;
using HandyPlaylistPlayer.Storage.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>Library scan, pairing and watcher behaviour against a real database and real folders.</summary>
public sealed class LibraryDataSafetyTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hp-lib-").FullName;
    private readonly List<string> _links = [];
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
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var link in _links) Directory.Delete(link); // removes the link, not its target
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private string FilePath(params string[] parts)
    {
        var path = Path.Combine([_dir, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "data");
        return path;
    }

    private Task Scan(int rootId) =>
        new LibraryIndexer(new FileSystem(), _roots, _media, NullLogger<LibraryIndexer>.Instance).ScanRootAsync(rootId);

    private Task<int> Add(int rootId, string path) => _media.UpsertAsync(new MediaItem
    {
        LibraryRootId = rootId,
        FullPath = path,
        Filename = Path.GetFileNameWithoutExtension(path),
        Extension = Path.GetExtension(path),
        IsScript = path.EndsWith(".funscript", StringComparison.Ordinal)
    });

    private Task Pair() => new AutoPairingEngine(new FilenameNormalizer(), _media, _pairings,
        NullLogger<AutoPairingEngine>.Instance).RunPairingAsync();

    /// <summary>The file was moved and scanned again, so the library had it twice. Removing the old one lost its position and pair.</summary>
    [Fact]
    public async Task RemovingTheOldPlaceOfAMovedVideo_KeepsItsData()
    {
        var oldPath = FilePath("a", "clip.mp4");
        var a = await _roots.AddAsync(Path.Combine(_dir, "a"));
        await Scan(a);
        var old = (await _media.GetByPathAsync(oldPath))!;
        await _media.SaveLastPositionAsync(old.Id, 90_000);
        File.Delete(oldPath);
        var between = FilePath("c", "clip.mp4"); // it was moved twice
        await Scan(await _roots.AddAsync(Path.Combine(_dir, "c")));
        File.Delete(between);
        var newPath = FilePath("b", "clip.mp4");
        await Scan(await _roots.AddAsync(Path.Combine(_dir, "b")));

        await new RemoveMediaFromLibraryHandler(_media, _pairings, NullLogger<RemoveMediaFromLibraryHandler>.Instance)
            .HandleAsync(new RemoveMediaFromLibraryCommand(old), TestContext.Current.CancellationToken);

        Assert.Null(await _media.GetByIdAsync(old.Id));
        Assert.Equal(90_000, (await _media.GetByPathAsync(newPath))!.LastPositionMs);
    }

    /// <summary>The new folder alone made it a known file, and the next scan of everything removed the old row with its data.</summary>
    [Fact]
    public async Task AddingTheFolder_ThatAVideoWasMovedAndRenamedTo_KeepsItsData()
    {
        var oldPath = FilePath("a", "clip.mp4");
        File.WriteAllText(FilePath("a", "stays.mp4"), "something longer"); // an empty folder counts as a drive that is away
        var a = await _roots.AddAsync(Path.Combine(_dir, "a"));
        await Scan(a);
        await _media.SaveLastPositionAsync((await _media.GetByPathAsync(oldPath))!.Id, 90_000);
        var newPath = Path.Combine(_dir, "b", "other name.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
        File.Move(oldPath, newPath);

        await Scan(await _roots.AddAsync(Path.Combine(_dir, "b")));

        var row = Assert.Single(await _media.GetAllAsync(), m => m.LastPositionMs == 90_000);
        Assert.Equal(newPath, row.FullPath);
        Assert.Equal(2, (await _media.GetAllAsync()).Count);
    }

    /// <summary>The emptied folder looks like a drive that is away, and removing it matched the renamed file by no name.</summary>
    [Fact]
    public async Task RemovingTheEmptiedFolder_AfterAMoveAndARename_KeepsTheData()
    {
        var oldPath = FilePath("a", "clip.mp4");
        var a = await _roots.AddAsync(Path.Combine(_dir, "a"));
        await Scan(a);
        await _media.SaveLastPositionAsync((await _media.GetByPathAsync(oldPath))!.Id, 90_000);
        var newPath = Path.Combine(_dir, "b", "other name.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
        File.Move(oldPath, newPath);
        await Scan(await _roots.AddAsync(Path.Combine(_dir, "b")));
        using var watcher = Watcher(Substitute.For<IDispatcher>());

        await new RemoveLibraryRootHandler(_roots, watcher, _media, new LibraryScanLock()).HandleAsync(new RemoveLibraryRootCommand(a));

        var row = Assert.Single(await _media.GetAllAsync());
        Assert.Equal((newPath, 90_000), (row.FullPath, row.LastPositionMs));
    }

    /// <summary>The emptied folder was deleted on the disk first, and removing it lost the data of the video.</summary>
    [Fact]
    public async Task RemovingADeletedFolder_AfterAMoveAndARename_KeepsTheData()
    {
        var oldPath = FilePath("a", "clip.mp4");
        var (a, copy) = await TwoFolders(oldPath, "copy.mp4");
        Directory.Delete(Path.Combine(_dir, "a"), true);

        await Remove(a);

        var row = Assert.Single(await _media.GetAllAsync());
        Assert.Equal((copy, 90_000), (row.FullPath, row.LastPositionMs));
    }

    /// <summary>A stale entry of a second copy made it "two fit", and the data of the moved file was lost.</summary>
    [Fact]
    public async Task RemovingTheEmptiedFolder_WithAStaleCopyElsewhere_KeepsTheData()
    {
        var oldPath = FilePath("a", "clip.mp4");
        var (a, newPath) = await TwoFolders(oldPath, "other name.mp4");
        var stale = Path.Combine(_dir, "c", "third name.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.Copy(newPath, stale);
        await Scan(await _roots.AddAsync(Path.Combine(_dir, "c")));
        File.Delete(stale);
        File.Delete(oldPath);

        await Remove(a);

        Assert.Equal(90_000, (await _media.GetByPathAsync(newPath))!.LastPositionMs);
    }

    /// <summary>Both got the one file that was left, so two different videos became one.</summary>
    [Fact]
    public async Task RemovingAFolder_WithTwoFilesThatFitOne_MovesNeither()
    {
        var first = FilePath("a", "first.mp4");
        var second = FilePath("a", "second.mp4");
        var time = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(first, time);
        File.SetLastWriteTimeUtc(second, time.AddSeconds(4));
        var a = await _roots.AddAsync(Path.Combine(_dir, "a"));
        await Scan(a);
        await _media.SaveLastPositionAsync((await _media.GetByPathAsync(first))!.Id, 90_000);
        var third = FilePath("b", "third.mp4");
        File.SetLastWriteTimeUtc(third, time.AddSeconds(2));
        await Scan(await _roots.AddAsync(Path.Combine(_dir, "b")));
        File.Delete(first);
        File.Delete(second);

        await Remove(a);

        Assert.NotEqual(90_000, Assert.Single(await _media.GetAllAsync()).LastPositionMs);
    }

    /// <summary>Two scripts of one size and time are not one script: the video would get other moves.</summary>
    [Fact]
    public async Task RemovingAFolder_GivesNoPairToAScriptOfAnotherName()
    {
        var oldScript = FilePath("a", "moves.funscript");
        var (a, other) = await TwoFolders(oldScript, "other.funscript");
        var videoPath = FilePath("b", "v.mp4");
        await Scan((await _roots.GetAllAsync()).Single(r => r.Id != a).Id);
        var video = (await _media.GetByPathAsync(videoPath))!.Id;
        await _pairings.UpsertAsync(video, (await _media.GetByPathAsync(oldScript))!.Id, isManual: true);
        File.Delete(oldScript);

        await Remove(a);

        Assert.NotEqual((await _media.GetByPathAsync(other))!.Id, (await _pairings.GetForVideoAsync(video))?.ScriptFileId);
    }

    /// <summary>Folder "a" with the file, folder "b" with a copy of it under another name; both scanned.</summary>
    private async Task<(int A, string Copy)> TwoFolders(string oldPath, string name)
    {
        var a = await _roots.AddAsync(Path.Combine(_dir, "a"));
        await Scan(a);
        if (oldPath.EndsWith(".mp4", StringComparison.Ordinal))
            await _media.SaveLastPositionAsync((await _media.GetByPathAsync(oldPath))!.Id, 90_000);
        var copy = Path.Combine(_dir, "b", name);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(oldPath, copy); // a copy keeps the size and the time
        await Scan(await _roots.AddAsync(Path.Combine(_dir, "b")));
        return (a, copy);
    }

    private async Task Remove(int rootId)
    {
        using var watcher = Watcher(Substitute.For<IDispatcher>());
        await new RemoveLibraryRootHandler(_roots, watcher, _media, new LibraryScanLock()).HandleAsync(new RemoveLibraryRootCommand(rootId));
    }

    [Theory]
    [InlineData("Show.01.funscript", "Show.02.mp4")]
    [InlineData("[Other].funscript", "[Studio].mp4")]
    [InlineData("sample.funscript", "trailer.mp4")]
    public async Task AutoPairing_DoesNotPairUnrelatedNames(string script, string video)
    {
        var rootId = await _roots.AddAsync(_dir);
        await Add(rootId, Path.Combine(_dir, script));
        var videoId = await Add(rootId, Path.Combine(_dir, video));

        await Pair();

        Assert.Null(await _pairings.GetForVideoAsync(videoId));
    }

    [Fact]
    public async Task AutoPairing_FindsAScriptThatIsNamedAfterTheWholeVideoFile()
    {
        var rootId = await _roots.AddAsync(_dir);
        var script = await Add(rootId, Path.Combine(_dir, "Video.mp4.funscript"));
        var video = await Add(rootId, Path.Combine(_dir, "Video.mp4"));

        await Pair();

        Assert.Equal(script, (await _pairings.GetForVideoAsync(video))!.ScriptFileId);
    }

    /// <summary>Only the script was stored twice. The pairing with the second row was the one the user set.</summary>
    [Theory]
    [InlineData(0, 40, 40)]
    [InlineData(20, 40, 40)] // the offset of the pair that the user chose
    [InlineData(20, 0, 20)]
    public async Task MergingAPair_KeepsTheOffsetAndTheChoiceOfTheUser(int automatic, int chosen, int expected)
    {
        var rootId = await _roots.AddAsync(_dir);
        var video = await Add(rootId, Path.Combine(_dir, "a.mp4"));
        var secondVideo = await Add(rootId, Path.Combine(_dir, "again", "a.mp4"));
        var script = await Add(rootId, Path.Combine(_dir, "a.funscript"));
        var secondScript = await Add(rootId, Path.Combine(_dir, "again", "a.funscript"));
        await _pairings.UpsertAsync(video, script, isManual: false, confidence: 0.9);
        await _pairings.UpdateOffsetAsync(video, script, automatic);

        await _pairings.UpsertAsync(video, secondScript, isManual: true);
        await _pairings.UpdateOffsetAsync(video, secondScript, chosen);
        await _media.MergeIntoAsync(secondScript, script);
        await AssertPairing();

        await _pairings.DeleteForVideoAsync(video);
        await _pairings.UpsertAsync(video, script, isManual: false, confidence: 0.9);
        await _pairings.UpdateOffsetAsync(video, script, automatic);
        await _pairings.UpsertAsync(secondVideo, script, isManual: true);
        await _pairings.UpdateOffsetAsync(secondVideo, script, chosen);
        await _media.MergeIntoAsync(secondVideo, video);
        await AssertPairing();

        async Task AssertPairing()
        {
            var pairing = await _pairings.GetForVideoAsync(video);
            Assert.Equal((script, expected, true), (pairing!.ScriptFileId, pairing.OffsetMs, pairing.IsManual));
        }
    }

    [Fact]
    public async Task MarkingManyVideos_ChangesOnlyThose()
    {
        var rootId = await _roots.AddAsync(_dir);
        int[] ids = [await Add(rootId, Path.Combine(_dir, "a.mp4")), await Add(rootId, Path.Combine(_dir, "b.mp4")), await Add(rootId, Path.Combine(_dir, "c.mp4"))];

        await _media.MarkWatchedAsync(ids[..2], DateTime.UtcNow);
        Assert.Equal(ids[..2], (await _media.GetAllAsync()).Where(f => f.WatchedAt != null).Select(f => f.Id).Order());

        await _media.MarkWatchedAsync(ids[..1], null);
        Assert.Equal(ids[1], Assert.Single(await _media.GetAllAsync(), f => f.WatchedAt != null).Id);
    }

    /// <summary>Two library folders are scanned at the same time. The first one cleans up while the second one renames.</summary>
    [Fact]
    public async Task ARenamedFile_BelongsToTheFolderThatFoundIt()
    {
        var outer = await _roots.AddAsync(_dir);
        var inner = await _roots.AddAsync(Path.Combine(_dir, "sub"));
        var video = await Add(outer, Path.Combine(_dir, "sub", "clip.mp4"));

        await _media.RenamePathAsync(video, Path.Combine(_dir, "sub", "Clip.mp4"), inner);
        await _media.DeleteByRootAsync(outer, [Path.Combine(_dir, "sub", "clip.mp4")]);

        Assert.Equal((video, inner), (Assert.Single(await _media.GetAllAsync()).Id, (await _media.GetAllAsync())[0].LibraryRootId));
    }

    [Fact]
    public async Task ManualPairing_ReplacesTheEarlierOne()
    {
        var rootId = await _roots.AddAsync(_dir);
        var video = await Add(rootId, Path.Combine(_dir, "a.mp4"));
        var first = await Add(rootId, Path.Combine(_dir, "old.funscript"));
        var second = await Add(rootId, Path.Combine(_dir, "new.funscript"));

        await _pairings.UpsertAsync(video, first, isManual: true);
        await _pairings.UpsertAsync(video, second, isManual: true);

        Assert.Equal(second, (await _pairings.GetForVideoAsync(video))!.ScriptFileId);
        Assert.Empty(await _pairings.GetVideoIdsForScriptAsync(first));
    }

    [Fact]
    public async Task Scan_FollowsLinks_ButReadsEachFolderOnce()
    {
        var inside = FilePath("lib", "a", "one.mp4");
        FilePath("outside", "two.mp4");
        var lib = Path.Combine(_dir, "lib");
        Link(Path.Combine(lib, "a", "loop"), lib);
        Link(Path.Combine(lib, "again"), Path.Combine(lib, "a"));
        Link(Path.Combine(lib, "other"), Path.Combine(_dir, "outside"));
        var rootId = await _roots.AddAsync(lib);

        await Scan(rootId);

        Assert.Equal(
            new[] { inside, Path.Combine(lib, "other", "two.mp4") }.Order(),
            (await _media.GetAllAsync()).Select(f => f.FullPath).Order());
    }

    /// <summary>Earlier versions stored a file once for every link to it. The scan keeps one row, with all data.</summary>
    [Fact]
    public async Task Scan_MovesTheDataOfASecondRow_ToTheRowOfTheFile()
    {
        var file = FilePath("lib", "a", "one.mp4");
        var script = FilePath("lib", "a", "other.funscript");
        var lib = Path.Combine(_dir, "lib");
        Link(Path.Combine(lib, "again"), Path.Combine(lib, "a"));
        var rootId = await _roots.AddAsync(lib);
        var scriptId = await Add(rootId, script);
        var second = await Add(rootId, Path.Combine(lib, "again", "one.mp4"));
        await _media.MarkWatchedAsync(second, DateTime.UtcNow);
        await _media.SaveLastPositionAsync(second, 90_000);
        await _pairings.UpsertAsync(second, scriptId, isManual: true);
        await _pairings.UpdateOffsetAsync(second, scriptId, 40);

        await Scan(rootId);

        var row = Assert.Single(await _media.GetAllAsync(), f => !f.IsScript);
        Assert.Equal(file, row.FullPath);
        Assert.NotNull(row.WatchedAt);
        Assert.Equal(90_000, row.LastPositionMs);
        var pairing = await _pairings.GetForVideoAsync(row.Id);
        Assert.Equal((scriptId, 40), (pairing!.ScriptFileId, pairing.OffsetMs));
    }

    /// <summary>Windows gives an error when it is asked where the link "X:\" goes to.</summary>
    [Fact]
    public async Task Scan_ReadsAWholeDrive()
    {
        if (!OperatingSystem.IsWindows()) return;
        FilePath("drive", "sub", "one.mp4");
        var letter = "ZYXWVUTSRQ".First(l => !Directory.Exists($"{l}:\\"));
        Subst($"{letter}: \"{Path.Combine(_dir, "drive")}\"");
        try
        {
            var rootId = await _roots.AddAsync($"{letter}:\\");
            await Scan(rootId);
            Assert.Equal($"{letter}:\\sub\\one.mp4", Assert.Single(await _media.GetAllAsync()).FullPath);
        }
        finally
        {
            Subst($"{letter}: /d");
        }
    }

    private static void Subst(string arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst.exe", arguments) { CreateNoWindow = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Both the video and its script were stored twice, and the user set the pairing of the second pair.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scan_KeepsThePairingOfASecondPair(bool videoFirst)
    {
        var video = FilePath("lib", "a", "one.mp4");
        var script = FilePath("lib", "a", "one.funscript");
        var lib = Path.Combine(_dir, "lib");
        Link(Path.Combine(lib, "again"), Path.Combine(lib, "a"));
        var rootId = await _roots.AddAsync(lib);
        var (videoId, scriptId) = (await Add(rootId, video), await Add(rootId, script));
        string[] again = [Path.Combine(lib, "again", "one.mp4"), Path.Combine(lib, "again", "one.funscript")];
        var ids = new Dictionary<string, int>();
        foreach (var path in videoFirst ? again : [.. again.Reverse()]) ids[path] = await Add(rootId, path);
        await _pairings.UpsertAsync(videoId, scriptId, isManual: false, confidence: 0.9);
        await _pairings.UpsertAsync(ids[again[0]], ids[again[1]], isManual: true);
        await _pairings.UpdateOffsetAsync(ids[again[0]], ids[again[1]], 40);

        await Scan(rootId);

        var pairing = await _pairings.GetForVideoAsync(videoId);
        Assert.Equal((scriptId, 40, true), (pairing!.ScriptFileId, pairing.OffsetMs, pairing.IsManual));
    }

    private void Link(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            // A junction needs no special rights, unlike a symbolic link.
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        else
            Directory.CreateSymbolicLink(link, target);
        _links.Add(link);
    }

    [Fact]
    public async Task Relocate_OutsideEveryLibraryFolder_IsRefused()
    {
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        var path = Path.Combine(_dir, "lib", "a.mp4");
        var id = await Add(rootId, path);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _media.RelocateAsync(id, FilePath("away", "a.mp4")));

        Assert.Equal(path, (await _media.GetByIdAsync(id))!.FullPath);
    }

    [Fact]
    public async Task Relocate_ToAFileThatAScanFound_KeepsTheDataInOneRow()
    {
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        var old = await Add(rootId, Path.Combine(_dir, "lib", "a.mp4"));
        var script = await Add(rootId, FilePath("lib", "a.funscript"));
        await _pairings.UpsertAsync(old, script, isManual: true);
        var moved = FilePath("lib", "sub", "a.mp4");
        var found = await Add(rootId, moved);

        await _media.RelocateAsync(old, moved);

        Assert.Null(await _media.GetByIdAsync(old));
        Assert.Equal(script, (await _pairings.GetForVideoAsync(found))!.ScriptFileId);
    }

    /// <summary>A renamed file that a scan had found was "already in the library", so its data could not go to it.</summary>
    [Fact]
    public async Task Relocate_ToARenamedFileThatAScanFound_KeepsTheDataInOneRow()
    {
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        var time = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Task<int> Row(string path) => _media.UpsertAsync(new MediaItem
        {
            LibraryRootId = rootId, FullPath = path, Filename = Path.GetFileNameWithoutExtension(path), Extension = ".mp4",
            FileSize = 4, ModifiedAt = time
        });
        var old = await Row(Path.Combine(_dir, "lib", "a.mp4"));
        await _media.SaveLastPositionAsync(old, 90_000);
        var renamed = FilePath("lib", "b.mp4");
        var found = await Row(renamed);

        await _media.RelocateAsync(old, renamed);

        Assert.Null(await _media.GetByIdAsync(old));
        Assert.Equal(90_000, (await _media.GetByIdAsync(found))!.LastPositionMs);
    }

    [Fact]
    public async Task Relocate_AVideoToAScript_IsRefused()
    {
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        var id = await Add(rootId, Path.Combine(_dir, "lib", "a.mp4"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _media.RelocateAsync(id, FilePath("lib", "b.funscript")));
    }

    [Fact]
    public async Task APathInAnotherSpelling_FindsItsFile()
    {
        if (OperatingSystem.IsLinux()) return; // there it is another file
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        var path = FilePath("lib", "Clip.funscript");
        var id = await Add(rootId, path);

        Assert.Equal(id, (await _media.GetByPathAsync(path.ToUpperInvariant()))?.Id);
    }

    [Fact]
    public async Task AddingTheSameFolderTwice_KeepsOneLibraryFolder()
    {
        var lib = Directory.CreateDirectory(Path.Combine(_dir, "lib")).FullName;
        using var watcher = Watcher(Substitute.For<IDispatcher>());
        var handler = new AddLibraryRootHandler(_roots, watcher);

        var first = await handler.HandleAsync(new AddLibraryRootCommand(lib));
        var second = await handler.HandleAsync(new AddLibraryRootCommand(lib + Path.DirectorySeparatorChar));

        Assert.Equal(first, second);
        Assert.Single(await _roots.GetAllAsync());
    }

    [Fact]
    public async Task NestedLibraryFolder_IsLeftToItsOwnScan_AndRemovingItKeepsTheFiles()
    {
        var path = FilePath("lib", "fav", "a.mp4");
        var outer = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        await Scan(outer);
        var id = (await _media.GetByPathAsync(path))!.Id;
        await _media.SaveLastPositionAsync(id, 1234);

        var inner = await _roots.AddAsync(Path.Combine(_dir, "lib", "fav"));
        await Scan(outer); // the inner folder has not been scanned yet: nothing may be lost
        Assert.Equal(outer, (await _media.GetByIdAsync(id))!.LibraryRootId);
        await Scan(inner);
        await Scan(outer);
        Assert.Equal(inner, (await _media.GetByIdAsync(id))!.LibraryRootId);

        await _roots.RemoveAsync(inner);

        var kept = await _media.GetByIdAsync(id);
        Assert.Equal(outer, kept!.LibraryRootId);
        Assert.Equal(1234, kept.LastPositionMs);
    }

    [Fact]
    public async Task Scan_CaseOnlyRename_KeepsTheRow()
    {
        var path = FilePath("lib", "MyVideo.mp4");
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        var id = await Add(rootId, Path.Combine(_dir, "lib", "myvideo.mp4"));

        await Scan(rootId);

        var row = Assert.Single(await _media.GetAllAsync());
        Assert.Equal(id, row.Id);
        Assert.Equal(path, row.FullPath);
        Assert.Equal("MyVideo", row.Filename);
    }

    [Fact]
    public async Task MissingFiles_SkipUnreachableFolders_AndCanBeCancelled()
    {
        var offline = await _roots.AddAsync(Path.Combine(_dir, "offline"));
        var online = await _roots.AddAsync(_dir);
        await Add(offline, Path.Combine(_dir, "offline", "a.mp4"));
        var gone = await Add(online, Path.Combine(_dir, "gone.mp4"));
        var handler = new GetMissingFilesHandler(_media, _roots);

        var missing = await handler.HandleAsync(new GetMissingFilesQuery());

        Assert.Equal(gone, Assert.Single(missing).Id);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => handler.HandleAsync(new GetMissingFilesQuery(), new CancellationToken(canceled: true)));
    }

    private LibraryWatcher Watcher(IDispatcher dispatcher) =>
        new(_roots, dispatcher, NullLogger<LibraryWatcher>.Instance, debounceDelay: TimeSpan.FromMilliseconds(25), retryDelay: TimeSpan.FromMilliseconds(25));

    /// <summary>A drive that is not mounted leaves its empty folder behind.</summary>
    [Fact]
    public async Task Scan_OfAnEmptyFolder_KeepsTheVideosOfTheDriveThatIsGone()
    {
        var path = FilePath("lib", "a.mp4");
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        await Scan(rootId);
        var id = (await _media.GetByPathAsync(path))!.Id;
        await _media.SaveLastPositionAsync(id, 1234);
        File.Delete(path);

        await Scan(rootId);
        Assert.Equal(1234, (await _media.GetByIdAsync(id))!.LastPositionMs);
        Assert.Equal("empty", Assert.Single(await _roots.GetAllAsync()).Status);

        FilePath("lib", "b.mp4"); // the folder is there: now a.mp4 is really gone
        await Scan(rootId);
        Assert.Null(await _media.GetByPathAsync(path));
    }

    /// <summary>
    /// What a scan does with a video that it does not find. "Old" is a folder that did not change since the last scan:
    /// then nobody deleted a file in it, and its drive is gone.
    /// </summary>
    [Theory]
    // the library folder itself
    [InlineData("a.mp4", ".DS_Store", true, "empty")]
    [InlineData("a.mp4", "desktop.ini", true, "empty")]
    [InlineData("a.mp4", "Thumbs.db", true, "empty")]
    [InlineData("a.mp4", "readme.txt", false, "online")]
    [InlineData("drive/a.mp4", "", true, "empty")]              // the drive is one folder lower
    [InlineData("drive/a.mp4", "drive/.DS_Store", true, "empty")]
    // a drive below it, beside other videos
    [InlineData("drive/a.mp4", "b.mp4 old", true, "partial")]
    [InlineData("drive/x/a.mp4", "b.mp4 old", true, "partial")]
    [InlineData("drive/a.mp4", "b.mp4 drive/.DS_Store old", true, "partial")]
    [InlineData("drive/a.mp4", "b.mp4 drive/readme.txt old", false, "online")]
    [InlineData("drive/a.mp4", "b.mp4 drive/x/c.mp4 old", false, "online")]
    // deleted by the user
    [InlineData("a.mp4", "b.mp4", false, "online")]
    [InlineData("drive/a.mp4", "b.mp4", false, "online")]
    [InlineData("drive/a.mp4", "b.mp4 folder", false, "online")]
    [InlineData("drive/x/a.mp4", "b.mp4 folder", false, "online")]
    public async Task Scan_KeepsTheVideosOfADriveThatIsGone_AndOnlyThose(string video, string left, bool stays, string status)
    {
        var path = FilePath(["lib", .. video.Split('/')]);
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        await Scan(rootId);
        var id = (await _media.GetByPathAsync(path))!.Id;
        var folder = Path.GetDirectoryName(path)!;

        await Task.Delay(20); // so that the folder time after the delete is a later one
        File.Delete(path);
        foreach (var file in left.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(f => f is not ("old" or "folder")))
            FilePath(["lib", .. file.Split('/')]);
        if (left.EndsWith("folder")) Directory.Delete(folder);
        if (left.EndsWith("old")) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-1));

        for (var scan = 0; scan < 2; scan++) // the second one knows no more than the first
        {
            await Scan(rootId);
            Assert.Equal(stays, await _media.GetByPathAsync(path) != null); // its row can be that of the other file now
            Assert.Equal(status, Assert.Single(await _roots.GetAllAsync()).Status);
        }
        if (!stays) return;

        FilePath(["lib", .. video.Split('/')]); // connected again
        await Scan(rootId);
        Assert.NotNull(await _media.GetByIdAsync(id));
        Assert.Equal("online", Assert.Single(await _roots.GetAllAsync()).Status);
    }

    /// <summary>While one drive stays away, another one can come and go.</summary>
    [Fact]
    public async Task Scan_KeepsTheVideosOfASecondDriveThatIsGone()
    {
        var first = FilePath("lib", "drive1", "a.mp4");
        FilePath("lib", "b.mp4");
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        await Scan(rootId);
        await _roots.UpdateStatusAsync(rootId, "online", DateTime.UtcNow.AddDays(-1));
        Away(first, DateTime.UtcNow.AddDays(-2));
        await Scan(rootId);
        Assert.NotNull(await _media.GetByPathAsync(first));

        var second = FilePath("lib", "drive2", "c.mp4");
        await Scan(rootId);
        await Scan(rootId); // it was in the library already when its folder was made again, just before this scan
        Away(second, DateTime.UtcNow.AddSeconds(-30));
        await _roots.UpdateStatusAsync(rootId, "partial", DateTime.UtcNow.AddSeconds(-10));
        await Scan(rootId);
        Assert.NotNull(await _media.GetByPathAsync(second));
        Assert.NotNull(await _media.GetByPathAsync(first));
    }

    private static void Away(string file, DateTime folderTime)
    {
        File.Delete(file);
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(file)!, folderTime);
    }

    /// <summary>A link has its own time, that does not change with the files behind it.</summary>
    [Fact]
    public async Task Scan_RemovesADeletedVideoBehindALink()
    {
        var file = FilePath("outside", "a.mp4");
        FilePath("lib", "b.mp4");
        var link = Path.Combine(_dir, "lib", "link");
        Link(link, Path.Combine(_dir, "outside"));
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        await Scan(rootId);
        Assert.NotNull(await _media.GetByPathAsync(Path.Combine(link, "a.mp4")));
        await Task.Delay(20); // so that the folder time after the delete is a later one
        File.Delete(file);
        await Scan(rootId);
        Assert.Null(await _media.GetByPathAsync(Path.Combine(link, "a.mp4")));
    }

    /// <summary>Finder and Explorer leave a file in the folder of a drive that is gone.</summary>
    [Fact]
    public async Task VideosOfADriveThatIsGone_AreNotMissing()
    {
        var path = FilePath("lib", "a.mp4");
        FilePath("lib", ".DS_Store");
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        await Scan(rootId);
        File.Delete(path);
        await Scan(rootId);
        Assert.Empty(await new GetMissingFilesHandler(_media, _roots).HandleAsync(new GetMissingFilesQuery(), TestContext.Current.CancellationToken));
    }

    /// <summary>On macOS a link to a drive that is gone looks like a file.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)] // its folder stays behind
    [InlineData(false, false)]
    public async Task Scan_KeepsTheVideosBehindALink_WhenTheirDriveIsGone(bool isFolderGone, bool hasOtherVideo)
    {
        FilePath("drive", "videos", "a.mp4");
        if (hasOtherVideo) FilePath("lib", "b.mp4");
        else Directory.CreateDirectory(Path.Combine(_dir, "lib"));
        var link = Path.Combine(_dir, "lib", "link");
        Link(link, Path.Combine(_dir, "drive"));
        var rootId = await _roots.AddAsync(Path.Combine(_dir, "lib"));
        await Scan(rootId);
        var path = Path.Combine(link, "videos", "a.mp4");
        Assert.NotNull(await _media.GetByPathAsync(path));

        Directory.Delete(Path.Combine(_dir, "drive"), true);
        if (!isFolderGone)
        {
            Directory.CreateDirectory(Path.Combine(_dir, "drive"));
            Directory.SetLastWriteTimeUtc(Path.Combine(_dir, "drive"), DateTime.UtcNow.AddDays(-1));
        }
        await Scan(rootId);
        Assert.NotNull(await _media.GetByPathAsync(path));
    }

    /// <summary>Windows drops the messages of a large copy: without a new scan those files stayed away.</summary>
    [Fact]
    public async Task Watcher_ThatMissedChanges_ScansAgain()
    {
        await _roots.AddAsync(_dir);
        using var watcher = Watcher(Substitute.For<IDispatcher>());
        await watcher.StartAsync();
        var change = NextChange(watcher);

        typeof(LibraryWatcher).GetMethod("OnWatcherError", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(watcher, [watcher, new ErrorEventArgs(new InternalBufferOverflowException())]);

        await change;
    }

    /// <summary>A network folder that was offline once was not watched any more until the app started again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Watcher_OfAFolderThatWasGone_WatchesItAgain(bool goneAtTheStart)
    {
        var folder = Path.Combine(_dir, "drive");
        await _roots.AddAsync(folder);
        if (!goneAtTheStart) Directory.CreateDirectory(folder);
        using var watcher = Watcher(Substitute.For<IDispatcher>());
        await watcher.StartAsync();
        var isBack = NextChange(watcher);
        if (goneAtTheStart)
        {
            await Task.Delay(100); // the folder stays gone for a moment
            Directory.CreateDirectory(folder);
        }
        else
        {
            var watchers = (List<FileSystemWatcher>)typeof(LibraryWatcher)
                .GetField("_watchers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(watcher)!;
            typeof(LibraryWatcher).GetMethod("OnWatcherError", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(watcher, [watchers[0], new ErrorEventArgs(new IOException("the network name is gone"))]);
        }
        await isBack; // the scan for what changed meanwhile

        await Task.Delay(200); // until the messages about the folder itself are over
        var change = NextChange(watcher);
        FilePath("drive", "new.mp4");
        await change;
    }

    /// <summary>Some shares give an error every time. The app must not scan them again and again.</summary>
    [Fact]
    public async Task Watcher_ThatAlwaysFails_StopsTrying()
    {
        await _roots.AddAsync(_dir);
        using var watcher = Watcher(Substitute.For<IDispatcher>());
        await watcher.StartAsync();
        var scans = 0;
        watcher.LibraryChanged += (_, _) => Interlocked.Increment(ref scans);
        var watchers = (List<FileSystemWatcher>)typeof(LibraryWatcher)
            .GetField("_watchers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(watcher)!;
        var fail = typeof(LibraryWatcher).GetMethod("OnWatcherError", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        for (var i = 0; i < 12; i++)
        {
            if (watchers.ToArray() is [var first, ..]) fail.Invoke(watcher, [first, new ErrorEventArgs(new IOException("not supported"))]);
            await Task.Delay(120); // the errors come one after another, each after the retry
        }
        await Waits.Until(() => Volatile.Read(ref scans) >= 1, "a scan");
        Assert.InRange(Volatile.Read(ref scans), 1, 5);
    }

    private static Task NextChange(LibraryWatcher watcher)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.LibraryChanged += (_, _) => changed.TrySetResult();
        return changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Watcher_RescansWhenAFolderIsRenamedOrDeleted(bool delete)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "lib", "season.1")).FullName;
        await _roots.AddAsync(Path.Combine(_dir, "lib"));
        using var watcher = Watcher(Substitute.For<IDispatcher>());
        await watcher.StartAsync();
        var changed = NextChange(watcher);

        if (delete) Directory.Delete(folder);
        else Directory.Move(folder, folder + "-renamed");

        await changed;
    }

    [Fact]
    public async Task AddingAndRemovingALibraryFolder_RestartsTheWatcher()
    {
        var lib = Directory.CreateDirectory(Path.Combine(_dir, "lib")).FullName;
        var dispatcher = Substitute.For<IDispatcher>();
        using var watcher = Watcher(dispatcher);

        var id = await new AddLibraryRootHandler(_roots, watcher).HandleAsync(new AddLibraryRootCommand(lib));
        var changed = NextChange(watcher);
        FilePath("lib", "new.mp4");
        await changed;

        await new RemoveLibraryRootHandler(_roots, watcher, _media, new LibraryScanLock()).HandleAsync(new RemoveLibraryRootCommand(id));
        await Task.Delay(200); // messages of before the remove are over
        dispatcher.ClearReceivedCalls();
        FilePath("lib", "later.mp4");
        await Task.Delay(200); // no scan may come
        await dispatcher.DidNotReceive().SendAsync(Arg.Any<ScanLibraryCommand>(), Arg.Any<CancellationToken>());
    }

    /// <summary>An older app does not know the new columns and rules, and wrote its own over them.</summary>
    [Fact]
    public async Task ALibraryOfANewerVersion_IsNotOpened()
    {
        await using (var conn = new SqliteConnection(_config.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO schema_version (version) VALUES (999)";
            await cmd.ExecuteNonQueryAsync();
        }

        var error = await Assert.ThrowsAsync<NewerDatabaseException>(() => new DatabaseMigrator(_config, NullLogger<DatabaseMigrator>.Instance).MigrateAsync());

        Assert.Contains("newest version", HandyPlaylistPlayer.App.StartupProblem.Describe(error, "/data"), StringComparison.Ordinal);
    }
}
