using HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class DeleteMediaFilesHandlerTests
{
    private readonly IMediaFileRepository _mediaRepo = Substitute.For<IMediaFileRepository>();
    private readonly IPairingRepository _pairingRepo = Substitute.For<IPairingRepository>();
    private readonly ILogger<DeleteMediaFilesHandler> _logger = Substitute.For<ILogger<DeleteMediaFilesHandler>>();
    private readonly ILibraryRootRepository _rootRepo = Substitute.For<ILibraryRootRepository>();
    private readonly DeleteMediaFilesHandler _handler;

    public DeleteMediaFilesHandlerTests()
    {
        _handler = new DeleteMediaFilesHandler(_mediaRepo, _pairingRepo, _rootRepo, _logger);
    }

    [Fact]
    public async Task DeletesVideoAndRemovesPairing()
    {
        var video = new MediaItem { Id = 1, FullPath = "/nonexistent/video.mp4", IsScript = false };
        var command = new DeleteMediaFilesCommand([video]);

        await _handler.HandleAsync(command);

        await _pairingRepo.Received(1).DeleteForVideoAsync(1);
        await _mediaRepo.Received(1).DeleteByIdAsync(1);
    }

    [Fact]
    public async Task DeletesScript_DoesNotDeletePairing()
    {
        var script = new MediaItem { Id = 2, FullPath = "/nonexistent/script.funscript", IsScript = true };
        var command = new DeleteMediaFilesCommand([script]);

        await _handler.HandleAsync(command);

        await _pairingRepo.DidNotReceive().DeleteForVideoAsync(Arg.Any<int>());
        await _mediaRepo.Received(1).DeleteByIdAsync(2);
    }

    [Fact]
    public async Task DeletesMultipleItems()
    {
        var video = new MediaItem { Id = 1, FullPath = "/nonexistent/video.mp4", IsScript = false };
        var script = new MediaItem { Id = 2, FullPath = "/nonexistent/script.funscript", IsScript = true };
        var command = new DeleteMediaFilesCommand([video, script]);

        await _handler.HandleAsync(command);

        await _pairingRepo.Received(1).DeleteForVideoAsync(1);
        await _mediaRepo.Received(1).DeleteByIdAsync(1);
        await _mediaRepo.Received(1).DeleteByIdAsync(2);
    }

    [Fact]
    public async Task ScriptThatAScanReplacedMeanwhile_IsKept()
    {
        var video = new MediaItem { Id = 1, FullPath = "/nonexistent/video.mp4", IsScript = false };
        var old = new MediaItem { Id = 2, FullPath = "/nonexistent/old.funscript", IsScript = true };
        _pairingRepo.GetVideoIdsForScriptAsync(2).Returns([]);
        _pairingRepo.GetForVideoAsync(1).Returns(new Pairing { VideoFileId = 1, ScriptFileId = 3 });

        await _handler.HandleAsync(new DeleteMediaFilesCommand([video, old]));

        await _mediaRepo.Received(1).DeleteByIdAsync(1);
        await _mediaRepo.DidNotReceive().DeleteByIdAsync(2);
    }

    [Fact]
    public async Task ContinuesOnPartialFailure()
    {
        var item1 = new MediaItem { Id = 1, FullPath = "/nonexistent/a.mp4", IsScript = false };
        var item2 = new MediaItem { Id = 2, FullPath = "/nonexistent/b.mp4", IsScript = false };
        _mediaRepo.DeleteByIdAsync(1).Returns(Task.FromException(new IOException("disk error")));

        var command = new DeleteMediaFilesCommand([item1, item2]);
        await _handler.HandleAsync(command);

        // Second item should still be processed despite first failing
        await _pairingRepo.Received(1).DeleteForVideoAsync(2);
        await _mediaRepo.Received(1).DeleteByIdAsync(2);
    }

    /// <summary>
    /// Makes a file impossible to delete until disposed. Windows refuses to delete an open file; macOS and Linux
    /// allow that, so there its folder becomes read-only. Put the file in a folder of its own.
    /// </summary>
    private sealed class Undeletable : IDisposable
    {
        private readonly FileStream? _lock;
        private readonly string? _dir;

        public Undeletable(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                _lock = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return;
            }
            _dir = Path.GetDirectoryName(path)!;
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        public void Dispose()
        {
            _lock?.Dispose();
            if (_dir != null && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // opened with "Open Video": the pair is not in the database
    public async Task LockedVideo_KeepsPairedScriptOnDiskAndInDb(bool pairStored)
    {
        var dir = Directory.CreateTempSubdirectory("hp-del-locked-").FullName;
        var videoPath = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "locked")).FullName, "locked.mp4");
        var scriptPath = Path.Combine(dir, "locked.funscript");
        await File.WriteAllTextAsync(videoPath, "video");
        await File.WriteAllTextAsync(scriptPath, "{}");

        try
        {
            var video = new MediaItem { Id = 1, FullPath = videoPath, IsScript = false };
            var script = new MediaItem { Id = 2, FullPath = scriptPath, IsScript = true };
            _mediaRepo.GetByIdAsync(1).Returns(video); // so that the lock is what keeps it
            _pairingRepo.GetVideoIdsForScriptAsync(2).Returns(pairStored ? [1] : []);

            using (new Undeletable(videoPath))
            {
                await _handler.HandleAsync(new DeleteMediaFilesCommand([video, script]));
            }

            Assert.True(File.Exists(videoPath));
            Assert.True(File.Exists(scriptPath));
            await _pairingRepo.DidNotReceive().DeleteForVideoAsync(1);
            await _mediaRepo.DidNotReceive().DeleteByIdAsync(1);
            await _mediaRepo.DidNotReceive().DeleteByIdAsync(2);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ScriptUsedByAnotherVideoOutsideRequest_IsKept()
    {
        var dir = Directory.CreateTempSubdirectory("hp-del-shared-").FullName;
        var videoPath = Path.Combine(dir, "v1.mp4");
        var scriptPath = Path.Combine(dir, "shared.funscript");
        await File.WriteAllTextAsync(videoPath, "video");
        await File.WriteAllTextAsync(scriptPath, "{}");

        try
        {
            var video = new MediaItem { Id = 1, FullPath = videoPath, IsScript = false };
            var script = new MediaItem { Id = 2, FullPath = scriptPath, IsScript = true };
            _mediaRepo.GetByIdAsync(1).Returns(video); // it is in the library
            _pairingRepo.GetVideoIdsForScriptAsync(2).Returns([1, 99]);

            await _handler.HandleAsync(new DeleteMediaFilesCommand([video, script]));

            Assert.False(File.Exists(videoPath));
            Assert.True(File.Exists(scriptPath));
            await _pairingRepo.Received(1).DeleteForVideoAsync(1);
            await _mediaRepo.Received(1).DeleteByIdAsync(1);
            await _mediaRepo.DidNotReceive().DeleteByIdAsync(2);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task TwoVideosSharingScript_OneLocked_KeepsScript()
    {
        var dir = Directory.CreateTempSubdirectory("hp-del-two-").FullName;
        var video1Path = Path.Combine(dir, "v1.mp4");
        var video2Path = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "locked")).FullName, "v2.mp4");
        var scriptPath = Path.Combine(dir, "shared.funscript");
        await File.WriteAllTextAsync(video1Path, "v1");
        await File.WriteAllTextAsync(video2Path, "v2");
        await File.WriteAllTextAsync(scriptPath, "{}");

        try
        {
            var video1 = new MediaItem { Id = 1, FullPath = video1Path, IsScript = false };
            var video2 = new MediaItem { Id = 2, FullPath = video2Path, IsScript = false };
            var script = new MediaItem { Id = 3, FullPath = scriptPath, IsScript = true };
            _mediaRepo.GetByIdAsync(1).Returns(video1);
            _mediaRepo.GetByIdAsync(2).Returns(video2);
            _pairingRepo.GetVideoIdsForScriptAsync(3).Returns([1, 2]);

            using (new Undeletable(video2Path))
            {
                await _handler.HandleAsync(new DeleteMediaFilesCommand([video1, video2, script]));
            }

            Assert.False(File.Exists(video1Path));
            Assert.True(File.Exists(video2Path));
            Assert.True(File.Exists(scriptPath));
            await _mediaRepo.Received(1).DeleteByIdAsync(1);
            await _mediaRepo.DidNotReceive().DeleteByIdAsync(2);
            await _mediaRepo.DidNotReceive().DeleteByIdAsync(3);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task VideoAndUnsharedScript_DeletesBoth()
    {
        var dir = Directory.CreateTempSubdirectory("hp-del-both-").FullName;
        var videoPath = Path.Combine(dir, "v1.mp4");
        var scriptPath = Path.Combine(dir, "v1.funscript");
        await File.WriteAllTextAsync(videoPath, "v1");
        await File.WriteAllTextAsync(scriptPath, "{}");

        try
        {
            var video = new MediaItem { Id = 1, FullPath = videoPath, IsScript = false };
            var script = new MediaItem { Id = 2, FullPath = scriptPath, IsScript = true };
            _mediaRepo.GetByIdAsync(1).Returns(video); // both are in the library
            _mediaRepo.GetByIdAsync(2).Returns(script);
            _pairingRepo.GetVideoIdsForScriptAsync(2).Returns([1]);

            await _handler.HandleAsync(new DeleteMediaFilesCommand([video, script]));

            Assert.False(File.Exists(videoPath));
            Assert.False(File.Exists(scriptPath));
            await _pairingRepo.Received(1).DeleteForVideoAsync(1);
            await _mediaRepo.Received(1).DeleteByIdAsync(1);
            await _mediaRepo.Received(1).DeleteByIdAsync(2);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ScriptWithoutVideoInRequest_StillDeletesEvenIfPaired()
    {
        var script = new MediaItem { Id = 2, FullPath = "/nonexistent/script.funscript", IsScript = true };
        _pairingRepo.GetVideoIdsForScriptAsync(2).Returns([99]);

        await _handler.HandleAsync(new DeleteMediaFilesCommand([script]));

        await _pairingRepo.DidNotReceive().GetVideoIdsForScriptAsync(Arg.Any<int>());
        await _mediaRepo.Received(1).DeleteByIdAsync(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the empty folder where a drive was mounted
    public async Task AFileOnADriveThatIsNotConnected_KeepsItsData(bool emptyFolder)
    {
        var root = Path.Combine(Path.GetTempPath(), "not-connected-" + Guid.NewGuid());
        if (emptyFolder) Directory.CreateDirectory(root);
        _rootRepo.GetAllAsync().Returns([new LibraryRoot { Id = 7, Path = root }]);
        var video = new MediaItem { Id = 1, LibraryRootId = 7, FullPath = Path.Combine(Path.GetTempPath(), "gone.mp4"), Filename = "gone", Extension = ".mp4" };

        var gone = await _handler.HandleAsync(new DeleteMediaFilesCommand([video]), TestContext.Current.CancellationToken);
        if (emptyFolder) Directory.Delete(root);

        Assert.Empty(gone);
        await _mediaRepo.DidNotReceiveWithAnyArgs().DeleteByIdAsync(default);
        await _pairingRepo.DidNotReceiveWithAnyArgs().DeleteForVideoAsync(default);
    }

    /// <summary>The queue keeps the path of a video that was moved since; its script can belong to other videos too.</summary>
    [Fact]
    public async Task AVideoThatWasMovedSince_IsRefusedAndItsScriptStays()
    {
        var script = Path.Combine(Path.GetTempPath(), $"moved-{Guid.NewGuid():N}.funscript");
        await File.WriteAllTextAsync(script, "{}", TestContext.Current.CancellationToken);
        try
        {
            var video = new MediaItem { Id = 1, FullPath = "/nonexistent/old/video.mp4" };
            _mediaRepo.GetByIdAsync(1).Returns(new MediaItem { Id = 1, FullPath = "/nonexistent/new/video.mp4" });

            var gone = await _handler.HandleAsync(new DeleteMediaFilesCommand(
                [video, new MediaItem { Id = 2, FullPath = script, IsScript = true }]), TestContext.Current.CancellationToken);

            Assert.True(File.Exists(script));
            Assert.Empty(gone);
            await _mediaRepo.DidNotReceiveWithAnyArgs().DeleteByIdAsync(default);
        }
        finally { File.Delete(script); }
    }

    /// <summary>"Open Video" gives no ids, so the script seemed to belong to nothing else and was deleted.</summary>
    [Fact]
    public async Task AVideoThatWasOpenedDirectly_KeepsAScriptThatAnotherVideoUses()
    {
        var video = new MediaItem { FullPath = "/nonexistent/video.mp4" };
        var script = new MediaItem { FullPath = "/nonexistent/both.funscript", IsScript = true };
        _mediaRepo.GetByPathAsync(video.FullPath).Returns(new MediaItem { Id = 1, FullPath = video.FullPath });
        _mediaRepo.GetByPathAsync(script.FullPath).Returns(new MediaItem { Id = 2, FullPath = script.FullPath, IsScript = true });
        _pairingRepo.GetVideoIdsForScriptAsync(2).Returns([1, 9]);

        var gone = await _handler.HandleAsync(new DeleteMediaFilesCommand([video, script]));

        await _mediaRepo.Received(1).DeleteByIdAsync(1);
        await _mediaRepo.DidNotReceive().DeleteByIdAsync(2);
        Assert.Contains(video.Id, gone); // else the page says that it could not delete it
    }

    /// <summary>The library can know the file by another path, when it was opened through a link to the folder.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVideoThatWasOpenedThroughALink_KeepsAScriptThatTheLibraryKnows(bool isKnown)
    {
        var path = Path.Combine(Path.GetTempPath(), $"link-{Guid.NewGuid():N}.funscript");
        await File.WriteAllTextAsync(path, "{}", TestContext.Current.CancellationToken);
        try
        {
            _mediaRepo.FindByFilenameAsync(Path.GetFileNameWithoutExtension(path), true)
                .Returns([new MediaItem { Id = 2, IsScript = true,
                    FullPath = isKnown ? Path.Combine(Path.GetTempPath(), ".", Path.GetFileName(path)) : "/library/a.funscript" }]);

            await _handler.HandleAsync(new DeleteMediaFilesCommand(
                [new MediaItem { FullPath = "/nonexistent/video.mp4" }, new MediaItem { FullPath = path, IsScript = true }]), TestContext.Current.CancellationToken);

            Assert.Equal(isKnown, File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    /// <summary>On some drives "Clip.mp4" is another file than "clip.mp4", and the library finds that one too.</summary>
    [Fact]
    public async Task AVideoThatWasOpenedDirectly_IsTheOnlyOneThatIsDeleted()
    {
        string Create(string text)
        {
            var path = Path.Combine(Path.GetTempPath(), $"clip-{Guid.NewGuid():N}.mp4");
            File.WriteAllText(path, text);
            return path;
        }
        string chosen = Create("chosen"), other = Create("another one");
        try
        {
            _mediaRepo.GetByPathAsync(chosen).Returns(new MediaItem { Id = 1, FullPath = other });

            await _handler.HandleAsync(new DeleteMediaFilesCommand([new MediaItem { FullPath = chosen }]), TestContext.Current.CancellationToken);

            Assert.Equal((false, true), (File.Exists(chosen), File.Exists(other)));
            await _mediaRepo.DidNotReceive().DeleteByIdAsync(1);
        }
        finally { File.Delete(chosen); File.Delete(other); }
    }

    /// <summary>The app made up the name of the script from the video, with other capitals than the library has.</summary>
    [Fact]
    public async Task AScriptInAnotherSpelling_IsStillTheOneThatAnotherVideoUses()
    {
        var script = Path.Combine(Path.GetTempPath(), $"clip-{Guid.NewGuid():N}.funscript");
        await File.WriteAllTextAsync(script, "{}", TestContext.Current.CancellationToken);
        try
        {
            var stored = script.Replace("clip-", "Clip-", StringComparison.Ordinal);
            if (!File.Exists(stored)) return; // this drive keeps them apart
            _mediaRepo.GetByPathAsync(script).Returns(new MediaItem { Id = 2, FullPath = stored, IsScript = true });
            _pairingRepo.GetVideoIdsForScriptAsync(2).Returns([9]);

            await _handler.HandleAsync(new DeleteMediaFilesCommand(
                [new MediaItem { FullPath = "/nonexistent/video.mp4" }, new MediaItem { FullPath = script, IsScript = true }]), TestContext.Current.CancellationToken);

            Assert.True(File.Exists(script));
        }
        finally { File.Delete(script); }
    }
}
