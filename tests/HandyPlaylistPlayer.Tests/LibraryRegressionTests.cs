using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Security.Cryptography;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.FindDuplicates;
using HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;
using HandyPlaylistPlayer.Core.Features.Library.ScanLibrary;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public sealed class LibraryRegressionTests
{
    private sealed class ShortReadStream(byte[] data, int maxChunk) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadChunk(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ReadChunk(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int ReadChunk(Span<byte> dest)
        {
            var remaining = data.Length - _position;
            if (remaining <= 0) return 0;
            var toCopy = Math.Min(Math.Min(remaining, dest.Length), maxChunk);
            data.AsSpan(_position, toCopy).CopyTo(dest);
            _position += toCopy;
            return toCopy;
        }
    }

    private static IFileSystem CreateLockedFolderFileSystem(MockFileSystem inner, string lockedDir)
    {
        var dir = Substitute.For<IDirectory>();
        dir.Exists(Arg.Any<string>()).Returns(ci => inner.Directory.Exists(ci.ArgAt<string>(0)));
        dir.EnumerateFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<EnumerationOptions>())
            .Returns(ci =>
            {
                var path = ci.ArgAt<string>(0);
                if (string.Equals(path.TrimEnd('\\', '/'), lockedDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException($"Access denied: {path}");
                return inner.Directory.EnumerateFiles(path, ci.ArgAt<string>(1), ci.ArgAt<EnumerationOptions>(2));
            });
        dir.ResolveLinkTarget(Arg.Any<string>(), Arg.Any<bool>()).Returns((IFileSystemInfo?)null);

        // The mock file system refuses these options, so its own answer without options is given.
        var infos = Substitute.For<IDirectoryInfoFactory>();
        infos.New(Arg.Any<string>()).Returns(ci =>
        {
            var folder = inner.DirectoryInfo.New(ci.ArgAt<string>(0));
            var info = Substitute.For<IDirectoryInfo>();
            info.EnumerateDirectories(Arg.Any<string>(), Arg.Any<EnumerationOptions>()).Returns(_ => folder.GetDirectories());
            return info;
        });

        var fs = Substitute.For<IFileSystem>();
        fs.Directory.Returns(dir);
        fs.File.Returns(inner.File);
        fs.FileInfo.Returns(inner.FileInfo);
        fs.DirectoryInfo.Returns(infos);
        fs.Path.Returns(inner.Path);
        return fs;
    }

    [Fact]
    public async Task RemoveMediaFromLibrary_RemovesDbRecords_WithoutDeletingFileOnDisk()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"hp-libonly-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(tempFile, "keep me");
        try
        {
            var mediaRepo = Substitute.For<IMediaFileRepository>();
            var pairingRepo = Substitute.For<IPairingRepository>();
            var handler = new RemoveMediaFromLibraryHandler(
                mediaRepo, pairingRepo, NullLogger<RemoveMediaFromLibraryHandler>.Instance);

            var video = new MediaItem { Id = 10, FullPath = tempFile, IsScript = false };
            var script = new MediaItem { Id = 11, FullPath = tempFile, IsScript = true };

            await handler.HandleAsync(new RemoveMediaFromLibraryCommand(video));
            await handler.HandleAsync(new RemoveMediaFromLibraryCommand(script));

            Assert.True(File.Exists(tempFile));
            await pairingRepo.Received(1).DeleteForVideoAsync(10);
            await pairingRepo.DidNotReceive().DeleteForVideoAsync(11);
            await mediaRepo.Received(1).DeleteByIdAsync(10);
            await mediaRepo.Received(1).DeleteByIdAsync(11);

            // A scan found it elsewhere meanwhile: its data stays.
            mediaRepo.GetByIdAsync(12).Returns(new MediaItem { Id = 12, FullPath = "/new/clip.mp4" });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                handler.HandleAsync(new RemoveMediaFromLibraryCommand(new MediaItem { Id = 12, FullPath = "/old/clip.mp4" })));
            await pairingRepo.DidNotReceive().DeleteForVideoAsync(12);
            await mediaRepo.DidNotReceive().DeleteByIdAsync(12);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task ComputePartialHashAsync_ReadsUntilWantedCountOrEof_AcrossShortReads()
    {
        var data = new byte[1024];
        Random.Shared.NextBytes(data);
        var expected = Convert.ToHexStringLower(SHA256.HashData(data));

        using var stream = new ShortReadStream(data, maxChunk: 7);
        var actual = await FindDuplicatesHandler.ComputePartialHashAsync(stream);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task LibraryWatcher_FileCreated_RunsIndexPairingAndOrphanCleanup()
    {
        var dir = Directory.CreateTempSubdirectory("hp-watch-").FullName;
        try
        {
            var rootRepo = Substitute.For<ILibraryRootRepository>();
            rootRepo.GetAllAsync().Returns([new LibraryRoot { Id = 1, Path = dir, IsEnabled = true }]);

            var indexer = Substitute.For<ILibraryIndexer>();
            var pairing = Substitute.For<IAutoPairingEngine>();
            var playlistRepo = Substitute.For<IPlaylistRepository>();
            var pairedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pairing.RunPairingAsync(Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    pairedTcs.TrySetResult();
                    return Task.CompletedTask;
                });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(indexer);
            services.AddSingleton(pairing);
            services.AddSingleton(playlistRepo);
            services.AddSingleton<LibraryScanLock>();
            services.AddDispatcher();
            services.AddCommandHandler<ScanLibraryCommand, Unit, ScanLibraryHandler>();
            var provider = services.BuildServiceProvider();

            using var watcher = new LibraryWatcher(
                rootRepo,
                provider.GetRequiredService<IDispatcher>(),
                NullLogger<LibraryWatcher>.Instance,
                debounceDelay: TimeSpan.FromMilliseconds(25));

            var changedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.LibraryChanged += (_, _) => changedTcs.TrySetResult();

            await watcher.StartAsync();
            await File.WriteAllTextAsync(Path.Combine(dir, "new_video.mp4"), "data");

            await changedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await pairedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await indexer.Received().ScanAllAsync(null, Arg.Any<CancellationToken>());
            await pairing.Received().RunPairingAsync(Arg.Any<CancellationToken>());
            await playlistRepo.Received().RemoveOrphanedItemsAsync();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LibraryWatcher_AfterDispose_DoesNotTriggerScan()
    {
        var dir = Directory.CreateTempSubdirectory("hp-watch-disp-").FullName;
        try
        {
            var rootRepo = Substitute.For<ILibraryRootRepository>();
            rootRepo.GetAllAsync().Returns([new LibraryRoot { Id = 1, Path = dir, IsEnabled = true }]);
            var dispatcher = Substitute.For<IDispatcher>();

            var watcher = new LibraryWatcher(
                rootRepo, dispatcher, NullLogger<LibraryWatcher>.Instance,
                debounceDelay: TimeSpan.FromMilliseconds(25));
            await watcher.StartAsync();
            watcher.Dispose();

            await File.WriteAllTextAsync(Path.Combine(dir, "after_dispose.mp4"), "data");
            await Task.Delay(120); // past the debounce time: no scan may come

            await dispatcher.DidNotReceive().SendAsync(Arg.Any<ScanLibraryCommand>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ScanLibraryHandlers_DoNotOverlap_WhenSharingScanLock()
    {
        var scanLock = new LibraryScanLock();
        var indexer = Substitute.For<ILibraryIndexer>();
        var pairing = Substitute.For<IAutoPairingEngine>();
        var playlistRepo = Substitute.For<IPlaylistRepository>();

        int concurrent = 0, maxConcurrent = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        indexer.ScanAllAsync(Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var c = Interlocked.Increment(ref concurrent);
                maxConcurrent = Math.Max(maxConcurrent, c);
                firstEntered.TrySetResult();
                await releaseFirst.Task;
                Interlocked.Decrement(ref concurrent);
            });
        indexer.ScanRootAsync(Arg.Any<int>(), Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var c = Interlocked.Increment(ref concurrent);
                maxConcurrent = Math.Max(maxConcurrent, c);
                Interlocked.Decrement(ref concurrent);
                return Task.CompletedTask;
            });

        var scanAll = new ScanLibraryHandler(indexer, pairing, playlistRepo, scanLock, NullLogger<ScanLibraryHandler>.Instance);
        var scanRoot = new ScanLibraryRootHandler(indexer, pairing, playlistRepo, scanLock, NullLogger<ScanLibraryRootHandler>.Instance);

        var t1 = scanAll.HandleAsync(new ScanLibraryCommand());
        await firstEntered.Task;
        var t2 = scanRoot.HandleAsync(new ScanLibraryRootCommand(1));
        await Task.Yield();
        releaseFirst.SetResult();

        await Task.WhenAll(t1, t2);
        Assert.Equal(1, maxConcurrent);
    }

    /// <summary>
    /// The page reads the list while the scan goes on, so every report has its own. A file that fails after the last full
    /// batch was in no report.
    /// </summary>
    [Fact]
    public async Task LibraryIndexer_ReportsEverySkippedFile_InAListOfItsOwn()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\lib" : "/lib";
        var files = Enumerable.Range(0, 51).Select(i => Path.Combine(root, $"v{i:00}.mp4")).ToList();
        var mock = new MockFileSystem(files.ToDictionary(f => f, _ => new MockFileData("video")));
        var infos = Substitute.For<IFileInfoFactory>();
        infos.New(Arg.Any<string>()).Returns(ci => ci.ArgAt<string>(0) == files[^1] ? throw new IOException("in use") : mock.FileInfo.New(ci.ArgAt<string>(0)));
        var fs = CreateLockedFolderFileSystem(mock, Path.Combine(root, "none"));
        fs.FileInfo.Returns(infos);
        var roots = Substitute.For<ILibraryRootRepository>();
        roots.GetAllAsync().Returns([new LibraryRoot { Id = 1, Path = root, IsEnabled = true }]);
        var media = Substitute.For<IMediaFileRepository>();
        media.GetAllAsync().Returns([]);
        media.GetByLibraryRootAsync(1).Returns([]);
        var reports = new Reports();

        await new LibraryIndexer(fs, roots, media, NullLogger<LibraryIndexer>.Instance).ScanRootAsync(1, reports);

        Assert.Equal(2, reports.All.Count);
        Assert.Empty(reports.All[0].ErrorFiles!);
        Assert.Equal([files[^1]], reports.All[1].ErrorFiles!);
    }

    private sealed class Reports : IProgress<ScanProgress>
    {
        public List<ScanProgress> All { get; } = [];
        public void Report(ScanProgress value) => All.Add(value);
    }

    [Fact]
    public async Task LibraryIndexer_UnreadableSubfolder_SkipsItAndPreservesExistingEntries()
    {
        var rootPath = OperatingSystem.IsWindows() ? @"C:\lib" : "/lib";
        var sep = Path.DirectorySeparatorChar;
        var goodFile = $"{rootPath}{sep}good{sep}ok.mp4";
        var deletedFile = $"{rootPath}{sep}good{sep}gone.mp4";
        var lockedDir = $"{rootPath}{sep}locked";
        var lockedFile = $"{lockedDir}{sep}sub{sep}keep.mp4";

        var mockFs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [goodFile] = new("video"),
            [lockedFile] = new("secret")
        });
        var fs = CreateLockedFolderFileSystem(mockFs, lockedDir);

        var rootRepo = Substitute.For<ILibraryRootRepository>();
        rootRepo.GetAllAsync().Returns([new LibraryRoot { Id = 1, Path = rootPath, IsEnabled = true }]);

        var mediaRepo = Substitute.For<IMediaFileRepository>();
        mediaRepo.GetByLibraryRootAsync(1).Returns([
            new MediaItem { Id = 1, LibraryRootId = 1, FullPath = goodFile },
            new MediaItem { Id = 2, LibraryRootId = 1, FullPath = deletedFile },
            new MediaItem { Id = 3, LibraryRootId = 1, FullPath = lockedFile }
        ]);

        mediaRepo.GetAllAsync().Returns([]);

        IEnumerable<string>? keptPaths = null;
        mediaRepo.When(r => r.DeleteByRootAsync(1, Arg.Any<IEnumerable<string>>()))
            .Do(ci => keptPaths = ci.ArgAt<IEnumerable<string>>(1).ToList());

        var indexer = new LibraryIndexer(fs, rootRepo, mediaRepo, NullLogger<LibraryIndexer>.Instance);
        await indexer.ScanRootAsync(1);

        await mediaRepo.Received(1).UpsertBatchAsync(
            Arg.Is<IReadOnlyList<MediaItem>>(b => b.Count == 1 && b[0].FullPath == goodFile));
        await rootRepo.Received(1).UpdateStatusAsync(1, "partial", Arg.Any<DateTime?>());
        Assert.NotNull(keptPaths);
        Assert.Contains(goodFile, keptPaths!);
        Assert.Contains(lockedFile, keptPaths!);
        Assert.DoesNotContain(deletedFile, keptPaths!);
    }
}
