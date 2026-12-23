using System.IO.Abstractions;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;
using HandyPlaylistPlayer.Core.Features.Library.FindDuplicates;
using HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;
using HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Features.Library.UpdatePairingOffset;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Storage;
using HandyPlaylistPlayer.Storage.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>What the user knows of a video (place, history, script, offset, playlists) stays, whatever happens to the file.</summary>
public sealed class LibraryMovesTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hp-moves-").FullName;
    private readonly DateTime _made = new(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
    private DatabaseConfig _config = null!;
    private LibraryRootRepository _roots = null!;
    private MediaFileRepository _media = null!;
    private PairingRepository _pairings = null!;
    private PlaylistRepository _playlists = null!;

    public async ValueTask InitializeAsync()
    {
        _config = new DatabaseConfig(Path.Combine(_dir, "library.db"));
        await new DatabaseMigrator(_config, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
        (_roots, _media, _pairings, _playlists) = (new(_config), new(_config), new(_config), new(_config));
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return ValueTask.CompletedTask;
    }

    private string At(string path) => Path.Combine([_dir, .. path.Split('/')]);

    private string Write(string path, string content = "a video", int minute = 0)
    {
        path = At(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, _made.AddMinutes(minute));
        return path;
    }

    private Task<int> Root(string path) => _roots.AddAsync(Directory.CreateDirectory(At(path)).FullName);
    private LibraryIndexer Indexer => new(new FileSystem(), _roots, _media, NullLogger<LibraryIndexer>.Instance);
    private Task Pair() => new AutoPairingEngine(new FilenameNormalizer(), _media, _pairings, NullLogger<AutoPairingEngine>.Instance).RunPairingAsync();
    private async Task<MediaItem?> Row(string path) => (await _media.GetAllAsync()).FirstOrDefault(m => m.FullPath == At(path));

    /// <summary>A place, a playlist, and a script with another name that the user chose, with an offset.</summary>
    private async Task GiveData(string video, string script)
    {
        var (v, s) = ((await Row(video))!.Id, (await Row(script))!.Id);
        await _media.SaveLastPositionAsync(v, 1234);
        await _media.MarkWatchedAsync(v, _made);
        await _pairings.UpsertAsync(v, s, isManual: true);
        await _pairings.UpdateOffsetAsync(v, s, -120);
        var list = await _playlists.CreateAsync("Mine");
        await _playlists.AddItemAsync(list, v, 0);
    }

    private async Task AssertData(string video, string script)
    {
        var row = await Row(video);
        Assert.NotNull(row);
        Assert.Equal(1234, row.LastPositionMs);
        Assert.NotNull(row.WatchedAt);
        var pair = await _pairings.GetForVideoAsync(row.Id);
        Assert.NotNull(pair);
        Assert.Equal(((await Row(script))!.Id, -120, true), (pair.ScriptFileId, pair.OffsetMs, pair.IsManual));
        var list = Assert.Single(await _playlists.GetAllAsync());
        Assert.Equal(row.Id, Assert.Single(await _playlists.GetItemsAsync(list.Id)).Id);
    }

    [Theory]
    [InlineData("one/a.mp4", "one/b.mp4")]                 // another name
    [InlineData("one/a.mp4", "one/sub/a.mp4")]             // another folder
    [InlineData("one/a.mp4", "one/sub/b.mp4")]             // both
    [InlineData("one/a.mp4", "two/a.mp4")]                 // another library folder
    [InlineData("two/a.mp4", "one/a.mp4")]                 // that is read first
    [InlineData("two/a.mp4", "one/x/b.mp4")]
    [InlineData("one/a.mp4", "two/a.mp4", "one folder")]   // the user scans only the old folder
    [InlineData("one/a.mp4", "two/a.mp4", "slow")]         // to another drive: for a while the file is in both places
    [InlineData("one/a.mp4", "one/b.mp4", "broken off")]       // the app closed during the first scan after it
    [InlineData("one/a.mp4", "two/b.mp4", "broken off")]
    [InlineData("one/a.mp4", "one/b.mp4", "broken off, away")] // and then the drive was not connected for a while
    [InlineData("one/a.mp4", "one/b.mp4", "broken off, copy")] // and there is another copy of the same file
    [InlineData("two/a.mp4", "two/b.mp4", "one folder")]       // the user scans another folder, that lost a file too
    [InlineData("one/a.mp4", "one/b.mp4", "failed at the move")]
    [InlineData("two/a.mp4", "two/b.mp4", "failed")]           // that of the other folder, which lost a file of the same size
    [InlineData("one/a.mp4", "one/b.mp4", "failed")]           // the database failed during the clean-up
    [InlineData("one/a.mp4", "one/sub/a.mp4", "time")]     // by a program that gives it a new time
    public async Task AMovedVideo_KeepsItsData(string from, string to, string how = "")
    {
        var rootId = await Root("one");
        await Root("two");
        Write(from);
        Write("one/other.mp4", "another video", 5);
        Write("two/more.mp4", "one more video", 6);
        Write("one/chosen.funscript", "{}");
        if (how == "failed") Write("one/lost.mp4", "a video", 9);
        if (how.EndsWith("copy", StringComparison.Ordinal)) Write("one/copy.mp4"); // the same size and time
        await Indexer.ScanAllAsync();
        await GiveData(from, "one/chosen.funscript");

        Directory.CreateDirectory(Path.GetDirectoryName(At(to))!);
        if (how == "slow")
        {
            File.Copy(At(from), At(to));
            File.SetLastWriteTimeUtc(At(to), _made);
            await Indexer.ScanAllAsync();
            File.Delete(At(from));
        }
        else File.Move(At(from), At(to));
        if (how == "one folder" && from.StartsWith("two", StringComparison.Ordinal))
        {
            File.Delete(At("one/other.mp4"));
            await Indexer.ScanRootAsync(rootId);
            await Indexer.ScanAllAsync();
            await AssertData(to, "one/chosen.funscript");
            return;
        }
        if (how.StartsWith("broken off", StringComparison.Ordinal))
        {
            using var closing = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Indexer.ScanAllAsync(new AtOnce(closing.Cancel), closing.Token));
        }
        if (how.StartsWith("failed", StringComparison.Ordinal))
        {
            File.Delete(At("one/lost.mp4"));
            Write("one/new.mp4", "a new video of another size", 10);
            var media = System.Reflection.DispatchProxy.Create<IMediaFileRepository, FailsOnce>();
            ((FailsOnce)media).Inner = _media;
            ((FailsOnce)media).Method = how == "failed" ? nameof(IMediaFileRepository.GetByLibraryRootAsync) : nameof(IMediaFileRepository.MoveAsync);
            await new LibraryIndexer(new FileSystem(), _roots, media, NullLogger<LibraryIndexer>.Instance).ScanAllAsync();
            Assert.Equal("error", (await _roots.GetAllAsync()).Single(r => r.Id == rootId).Status);
            Assert.NotNull(await Row("one/new.mp4")); // it can be no other file
        }
        if (how.EndsWith("away", StringComparison.Ordinal))
        {
            Directory.Move(At("one"), At("away"));
            await Indexer.ScanAllAsync();
            Directory.Move(At("away"), At("one"));
        }
        if (how == "time") File.SetLastWriteTimeUtc(At(to), _made.AddDays(3));
        await (how == "one folder" ? Indexer.ScanRootAsync(rootId) : Indexer.ScanAllAsync());
        await Pair();

        await AssertData(to, "one/chosen.funscript");
        Assert.Null(await Row(from));
        Assert.Null((await Row("one/other.mp4"))!.LastPositionMs);
    }

    /// <summary>The clean-up of the first folder fails.</summary>
    public class FailsOnce : System.Reflection.DispatchProxy
    {
        public IMediaFileRepository Inner { get; set; } = null!;
        public string Method { get; set; } = "";
        private bool _failed;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name != Method || _failed) return method.Invoke(Inner, args);
            _failed = true;
            throw new IOException("The database is busy");
        }
    }

    private sealed class AtOnce(Action action) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => action();
    }

    /// <summary>The path was there twice: as the row that got other capitals, and as a new file.</summary>
    [Fact]
    public async Task AMovedVideo_InThePlaceOfOneWithOtherCapitals_KeepsItsData()
    {
        if (OperatingSystem.IsLinux()) return; // there these are two files
        await Root("one");
        Write("one/x/Clip.mp4", "a longer video");
        Write("one/y/clip.mp4");
        Write("one/chosen.funscript", "{}");
        await Indexer.ScanAllAsync();
        await GiveData("one/y/clip.mp4", "one/chosen.funscript");

        File.Delete(At("one/x/Clip.mp4"));
        File.Move(At("one/y/clip.mp4"), At("one/x/clip.mp4"));
        await Indexer.ScanAllAsync();

        Assert.Equal("online", Assert.Single(await _roots.GetAllAsync()).Status);
        await AssertData("one/x/clip.mp4", "one/chosen.funscript");
    }

    /// <summary>Two copies in one first scan: neither of them is a new name of the other one.</summary>
    [Fact]
    public async Task ACopy_IsNotTakenForTheMovedVideo()
    {
        await Root("one");
        Write("one/a.mp4");
        Write("one/copy.mp4"); // the same size and time
        Write("one/chosen.funscript", "{}");
        await Indexer.ScanAllAsync();
        await GiveData("one/a.mp4", "one/chosen.funscript");

        File.Move(At("one/a.mp4"), At("one/c.mp4"));
        await Indexer.ScanAllAsync();
        await AssertData("one/c.mp4", "one/chosen.funscript");

        File.Delete(At("one/c.mp4"));
        await Indexer.ScanAllAsync();
        Assert.Null((await Row("one/copy.mp4"))!.LastPositionMs);
        Assert.Null(await _pairings.GetForVideoAsync((await Row("one/copy.mp4"))!.Id));
    }

    [Fact]
    public async Task ARenamedFolder_KeepsTheDataOfItsVideos_AndTheirScripts()
    {
        await Root("one");
        for (var i = 0; i < 60; i++) Write($"one/season/{i}.mp4", "a video of " + new string('x', i % 3), i / 2);
        Write("one/season/chosen.funscript", "{}");
        Write("one/season/other.funscript", "{}");
        await Indexer.ScanAllAsync();
        await GiveData("one/season/7.mp4", "one/season/chosen.funscript");
        Directory.Move(At("one/season"), At("one/Season 1"));
        await Indexer.ScanAllAsync();
        await Pair();
        await AssertData("one/Season 1/7.mp4", "one/Season 1/chosen.funscript");
        Assert.Equal(1, (await _media.GetAllAsync()).Count(m => m.LastPositionMs != null));
        Assert.Equal(62, (await _media.GetAllAsync()).Count);
    }

    [Theory]
    [InlineData("b.mp4", "another video", 0)]
    [InlineData("b.mp4", "a video", 5)]            // the same size, for example a camera with parts of one size
    [InlineData("sub/a.mp4", "another video", 0)]
    [InlineData("b.funscript", "a video", 0)]
    public async Task ADeletedVideo_DoesNotGiveItsData_ToAnotherFile(string added, string content, int minute)
    {
        await Root("one");
        Write("one/a.mp4");
        Write("one/chosen.funscript", "{}");
        await Indexer.ScanAllAsync();
        await GiveData("one/a.mp4", "one/chosen.funscript");
        File.Delete(At("one/a.mp4"));
        Write("one/" + added, content, minute);
        await Indexer.ScanAllAsync();
        Assert.Null(await Row("one/a.mp4"));
        Assert.Null((await Row("one/" + added))!.LastPositionMs);
    }

    /// <summary>Two videos with the same size and time: nobody can say which one got the new name.</summary>
    /// <summary>A video renamed in one library folder took over the data of one deleted in another: same size, same time.</summary>
    [Fact]
    public async Task ARenamedVideo_DoesNotTakeTheData_OfADeletedOneInAnotherFolder()
    {
        Write("one/a.mp4");
        Write("two/b.mp4", "b video");
        Write("two/keep.mp4", "another one", 5); // an empty folder counts as a drive that is gone
        await Root("one");
        await Root("two");
        await Indexer.ScanAllAsync(ct: TestContext.Current.CancellationToken);
        await _media.SaveLastPositionAsync((await Row("two/b.mp4"))!.Id, 1234);

        File.Move(At("one/a.mp4"), At("one/c.mp4"));
        File.Delete(At("two/b.mp4"));
        await Indexer.ScanAllAsync(ct: TestContext.Current.CancellationToken);

        Assert.Null((await Row("one/c.mp4"))!.LastPositionMs);
    }

    [Fact]
    public async Task WhenItIsNotClearWhichVideoItWas_NoneGivesItsData()
    {
        await Root("one");
        Write("one/a.mp4");
        Write("one/b.mp4");
        Write("one/chosen.funscript", "{}");
        await Indexer.ScanAllAsync();
        await GiveData("one/a.mp4", "one/chosen.funscript");
        File.Move(At("one/a.mp4"), At("one/c.mp4"));
        File.Delete(At("one/b.mp4"));
        await Indexer.ScanAllAsync();
        Assert.Null((await Row("one/c.mp4"))!.LastPositionMs);
    }

    /// <summary>The drive got another letter: the user adds the new folder, and removes the old one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovingALibraryFolder_KeepsTheData_OfVideosThatAreInAnotherOne(bool isGone)
    {
        var old = await Root("E");
        Write("E/a.mp4");
        Write("E/deep/chosen.funscript", "{}");
        await Indexer.ScanAllAsync();
        await GiveData("E/a.mp4", "E/deep/chosen.funscript");
        await Root("F");
        Write("F/a.mp4");
        Write("F/deep/chosen.funscript", "{}");
        if (isGone) Directory.Delete(At("E"), true);
        await Indexer.ScanAllAsync();

        using var services = new ServiceCollection().AddSingleton<ILibraryRootRepository>(_roots).AddSingleton<IMediaFileRepository>(_media)
            .AddSingleton<LibraryScanLock>().AddSingleton(Watcher(Substitute.For<IDispatcher>())).BuildServiceProvider();
        await ActivatorUtilities.CreateInstance<RemoveLibraryRootHandler>(services).HandleAsync(new RemoveLibraryRootCommand(old));

        await AssertData("F/a.mp4", "F/deep/chosen.funscript");
        Assert.Equal(2, (await _media.GetAllAsync()).Count);
    }

    /// <summary>The card of a camera gets the letter of the drive with the videos.</summary>
    [Fact]
    public async Task AnotherDriveWithTheSameLetter_DoesNotEmptyTheLibrary()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("drive/films/a.mp4");
        Write("drive/films/chosen.funscript", "{}");
        Write("card/DCIM/1.mp4", "a film of the camera", 9);
        var letter = "ZYXWVUTSRQ".First(l => !Directory.Exists($"{l}:\\"));
        Subst($"{letter}: \"{At("drive")}\"");
        try
        {
            var rootId = await _roots.AddAsync($"{letter}:\\");
            await Indexer.ScanAllAsync();
            Assert.Equal(2, (await _media.GetAllAsync()).Count);
            Subst($"{letter}: /d");
            Subst($"{letter}: \"{At("card")}\"");
            await Indexer.ScanAllAsync();
            await Indexer.ScanAllAsync();
            Assert.Equal(2, (await _media.GetAllAsync()).Count);
            Assert.Equal("empty", Assert.Single(await _roots.GetAllAsync()).Status);

            Subst($"{letter}: /d");
            Subst($"{letter}: \"{At("drive")}\"");
            Directory.Move(At("drive/films"), At("drive/movies")); // the same drive, with everything in another folder
            await Indexer.ScanAllAsync();
            Assert.Equal([$"{letter}:\\movies\\a.mp4", $"{letter}:\\movies\\chosen.funscript"], (await _media.GetAllAsync()).Select(m => m.FullPath).Order());
        }
        finally { Subst($"{letter}: /d"); }
    }

    private static void Subst(string arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst.exe", arguments) { CreateNoWindow = true })!;
        process.WaitForExit();
    }

    /// <summary>Every drive of Windows has a folder that nobody can read: "System Volume Information".</summary>
    [Fact]
    public async Task AnEmptyDrive_WithAFolderOfTheSystem_KeepsItsVideos()
    {
        if (OperatingSystem.IsWindows()) return;
        await Root("one");
        Write("one/a.mp4");
        await Indexer.ScanAllAsync();
        File.Delete(At("one/a.mp4"));
        var locked = Directory.CreateDirectory(At("one/.system")).FullName;
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            await Indexer.ScanAllAsync();
            Assert.NotNull(await Row("one/a.mp4"));
        }
        finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    /// <summary>The folder where a drive was connected is added as a library folder of its own, while the drive is away.</summary>
    [Fact]
    public async Task AnEmptyFolderInTheLibrary_ThatBecomesALibraryFolder_KeepsTheVideosOfItsDrive()
    {
        await Root("one");
        Write("one/b.mp4", "another", 3);
        Write("one/drive/a.mp4");
        await Indexer.ScanAllAsync();
        await DriveIsGone();
        await Root("one/drive");
        await Indexer.ScanAllAsync();
        Assert.NotNull(await Row("one/drive/a.mp4"));
    }

    private Task DriveIsGone()
    {
        File.Delete(At("one/drive/a.mp4"));
        Directory.SetLastWriteTimeUtc(At("one/drive"), DateTime.UtcNow.AddDays(-1));
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AVideoOnADriveBelowTheLibraryFolder_IsNotMissing_AndNotDeleted()
    {
        await Root("one");
        Write("one/b.mp4", "another", 3);
        Write("one/drive/a.mp4");
        await Indexer.ScanAllAsync();
        await DriveIsGone();
        await Indexer.ScanAllAsync();
        var row = (await Row("one/drive/a.mp4"))!;

        Assert.Empty(await new GetMissingFilesHandler(_media, _roots).HandleAsync(new GetMissingFilesQuery()));
        Assert.Empty(await Delete(row));
        Assert.NotNull(await Row("one/drive/a.mp4"));

        File.Delete(At("one/b.mp4")); // this one is really gone
        Assert.Equal(At("one/b.mp4"), Assert.Single(await new GetMissingFilesHandler(_media, _roots).HandleAsync(new GetMissingFilesQuery())).FullPath);
    }

    private Task<IReadOnlySet<int>> Delete(params MediaItem[] items) =>
        new DeleteMediaFilesHandler(_media, _pairings, _roots, NullLogger<DeleteMediaFilesHandler>.Instance).HandleAsync(new DeleteMediaFilesCommand(items));

    /// <summary>The queue still had the video at its old place, where another one is now.</summary>
    [Fact]
    public async Task DeletingAVideoOfTheQueue_DoesNotDeleteAnotherOne_ThatHasItsPathNow()
    {
        await Root("one");
        Write("one/a.mp4");
        await Indexer.ScanAllAsync();
        var queued = (await Row("one/a.mp4"))!;
        File.Move(At("one/a.mp4"), At("one/b.mp4"));
        await Indexer.ScanAllAsync();
        Write("one/a.mp4", "a new video", 7);
        await Indexer.ScanAllAsync();

        Assert.Empty(await Delete(queued));
        Assert.True(File.Exists(At("one/a.mp4")));
        Assert.True(File.Exists(At("one/b.mp4")));
    }

    /// <summary>The queue still had the script that the app found; the user chose another one since.</summary>
    [Fact]
    public async Task DeletingAVideo_KeepsAScript_ThatIsNotItsScriptAnyMore()
    {
        await Root("one");
        Write("one/a.mp4");
        Write("one/a.funscript", "{}");
        Write("one/chosen.funscript", "{ }");
        await Indexer.ScanAllAsync();
        await Pair();
        var (video, found, chosen) = ((await Row("one/a.mp4"))!, (await Row("one/a.funscript"))!, (await Row("one/chosen.funscript"))!);
        await _pairings.UpsertAsync(video.Id, chosen.Id, isManual: true);

        Assert.Equal([video.Id], await Delete(video, found));
        Assert.True(File.Exists(At("one/a.funscript")));
    }

    [Fact]
    public async Task Duplicates_AreFilesThatAreThere_AndNotOneFileTwice()
    {
        var rootId = await Root("one");
        Write("one/a.mp4");
        if (OperatingSystem.IsWindows())
        {
            // A junction needs no special rights, unlike a symbolic link.
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "cmd.exe", $"/c mklink /J \"{At("nas")}\" \"{At("one")}\"") { CreateNoWindow = true })!;
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        else Directory.CreateSymbolicLink(At("nas"), At("one"));
        await Indexer.ScanAllAsync();
        await _media.UpsertAsync(new MediaItem { LibraryRootId = rootId, FullPath = At("nas/a.mp4"), Filename = "a", Extension = ".mp4", FileSize = 7 });
        async Task<int> Duplicates() => (await new FindDuplicatesHandler(_media, NullLogger<FindDuplicatesHandler>.Instance)
            .HandleAsync(new FindDuplicatesQuery())).Sum(g => g.Items.Count);
        Assert.Equal(0, await Duplicates());

        await Task.Delay(20);
        var copy = Write("one/copy.mp4");
        await _media.UpsertAsync(new MediaItem { LibraryRootId = rootId, FullPath = copy, Filename = "copy", Extension = ".mp4", FileSize = 7 });
        Assert.Equal(2, await Duplicates());
        File.Delete(copy);
        Assert.Equal(0, await Duplicates());
        Directory.Delete(At("nas"));
    }

    [Theory]
    [InlineData("poster.jpg", false)]
    [InlineData("b.mkv", true)]
    public async Task Relocate_TakesOnlyAVideoForAVideo(string file, bool isTaken)
    {
        await Root("one");
        Write("one/a.mp4");
        await Indexer.ScanAllAsync();
        var id = (await Row("one/a.mp4"))!.Id;
        var relocate = _media.RelocateAsync(id, Write("one/" + file, "x", 4));
        if (isTaken) await relocate;
        else await Assert.ThrowsAsync<InvalidOperationException>(() => relocate);
        Assert.Equal(isTaken ? At("one/" + file) : At("one/a.mp4"), (await _media.GetByIdAsync(id))!.FullPath);
    }

    [Fact]
    public async Task Scan_LeavesFilesOfTheSystem()
    {
        await Root("one");
        Write("one/Clip.mp4");
        Write("one/._Clip.mp4", "macOS", 1);
        Write("one/._Clip.funscript", "macOS", 1);
        Write("one/$RECYCLE.BIN/S-1/$R1.mp4", "deleted", 2);
        Write("one/#recycle/b.mp4", "deleted!", 2);
        Write("one/.hidden/c.mp4", "of the user", 3);
        await _media.UpsertAsync(new MediaItem { LibraryRootId = (await _roots.GetAllAsync())[0].Id, FullPath = At("one/#recycle/b.mp4"), Filename = "b", Extension = ".mp4" });
        await Indexer.ScanAllAsync();
        Assert.Equal([At("one/.hidden/c.mp4"), At("one/Clip.mp4")], (await _media.GetAllAsync()).Select(m => m.FullPath).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ThirtyThousandVideos_AreReadAtOnce()
    {
        await Root("one");
        Write("one/a.mp4");
        await Indexer.ScanAllAsync();
        var id = (await Row("one/a.mp4"))!.Id;
        Assert.Equal(id, Assert.Single(await _media.GetByIdsAsync(Enumerable.Range(id, 40_000))).Id);
    }

    [Fact]
    public async Task PairsThatStay_AreNotWrittenAgain()
    {
        await Root("one");
        Write("one/a.mp4");
        Write("one/a.funscript", "{}");
        await Indexer.ScanAllAsync();
        await Pair();
        var (video, script) = ((await Row("one/a.mp4"))!.Id, (await Row("one/a.funscript"))!.Id);
        var pair = (await _pairings.GetForVideoAsync(video))!.Id;
        await Pair();
        Assert.Equal(pair, (await _pairings.GetForVideoAsync(video))!.Id);
        await new UpdatePairingOffsetHandler(_pairings).HandleAsync(new UpdatePairingOffsetCommand(video, script, 40));
        // the video got another script while the question was open: nothing is saved, and the user must know
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UpdatePairingOffsetHandler(_pairings).HandleAsync(new UpdatePairingOffsetCommand(video, script + 1, 40)));
    }

    private LibraryWatcher Watcher(IDispatcher dispatcher) =>
        new(_roots, dispatcher, NullLogger<LibraryWatcher>.Instance, debounceDelay: TimeSpan.FromMilliseconds(25), retryDelay: TimeSpan.FromMilliseconds(25));

    /// <summary>Every new file cancelled the scan, so during a long copy no scan ended and no video appeared.</summary>
    [Fact]
    public async Task AChangeDuringAScan_LetsItEnd_AndScansOnceMore()
    {
        await Root("one");
        var dispatcher = Substitute.For<IDispatcher>();
        var (scans, cancelled) = (0, 0);
        var first = new TaskCompletionSource();
        dispatcher.SendAsync(Arg.Any<ScanLibraryCommand>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (Interlocked.Increment(ref scans) > 1) return Unit.Value;
            using var _ = call.Arg<CancellationToken>().Register(() => { Interlocked.Increment(ref cancelled); first.TrySetCanceled(); });
            await first.Task;
            return Unit.Value;
        });
        using var watcher = Watcher(dispatcher);
        await watcher.StartAsync();
        Write("one/a.mp4");
        for (var i = 0; i < 200 && Volatile.Read(ref scans) == 0; i++) await Task.Delay(10);
        for (var i = 0; i < 5; i++)
        {
            Write($"one/{i}.mp4");
            await Task.Delay(60);
        }
        Assert.Equal((1, 0), (Volatile.Read(ref scans), Volatile.Read(ref cancelled)));
        first.TrySetResult();
        await Task.Delay(300);
        Assert.Equal(2, Volatile.Read(ref scans));
    }

    [Fact]
    public async Task ADownloadThatGoesOnAndOn_DoesNotHoldUpTheScan()
    {
        await Root("one");
        var dispatcher = Substitute.For<IDispatcher>();
        using var watcher = Watcher(dispatcher);
        await watcher.StartAsync();
        var changed = typeof(LibraryWatcher).GetMethod("DebouncedRescan", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        for (var i = 0; i < 300; i++)
        {
            changed.Invoke(watcher, null);
            await Task.Delay(1);
            if (dispatcher.ReceivedCalls().Any()) return;
            var until = System.Diagnostics.Stopwatch.GetTimestamp();
            while (System.Diagnostics.Stopwatch.GetElapsedTime(until).TotalMilliseconds < 2) { }
        }
        Assert.Fail("No scan");
    }
}
