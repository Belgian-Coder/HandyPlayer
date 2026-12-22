using HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

public class GetMissingFilesHandlerTests
{
    private readonly IMediaFileRepository _mediaRepo = Substitute.For<IMediaFileRepository>();
    private readonly GetMissingFilesHandler _handler;

    public GetMissingFilesHandlerTests()
    {
        var rootRepo = Substitute.For<ILibraryRootRepository>();
        rootRepo.GetAllAsync().Returns([]);
        _handler = new GetMissingFilesHandler(_mediaRepo, rootRepo);
    }

    [Fact]
    public async Task HandleAsync_IncludesMissingScriptFiles()
    {
        var script = new MediaItem { Id = 1, FullPath = "/nonexistent/script.funscript", IsScript = true };
        _mediaRepo.GetAllAsync().Returns([script]);

        var result = await _handler.HandleAsync(new GetMissingFilesQuery());

        Assert.Single(result);
        Assert.Equal(1, result[0].Id);
    }

    /// <summary>On Linux and macOS the folder of a drive that is not mounted can stay behind, empty.</summary>
    [Fact]
    public async Task HandleAsync_LeavesOutTheVideosOfAnEmptyFolder()
    {
        var folder = Directory.CreateTempSubdirectory("handy-empty-");
        try
        {
            var roots = Substitute.For<ILibraryRootRepository>();
            roots.GetAllAsync().Returns([new LibraryRoot { Id = 1, Path = folder.FullName }]);
            _mediaRepo.GetAllAsync().Returns([new MediaItem { Id = 1, LibraryRootId = 1, FullPath = Path.Combine(folder.FullName, "a.mp4") }]);
            var handler = new GetMissingFilesHandler(_mediaRepo, roots);

            Assert.Empty(await handler.HandleAsync(new GetMissingFilesQuery()));

            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "b.mp4"), "", TestContext.Current.CancellationToken);
            Assert.Single(await handler.HandleAsync(new GetMissingFilesQuery()));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task HandleAsync_IncludesMissingVideoFiles()
    {
        var missing = new MediaItem { Id = 2, FullPath = "/nonexistent/guid-" + Guid.NewGuid() + "/video.mp4", IsScript = false };
        _mediaRepo.GetAllAsync().Returns([missing]);

        var result = await _handler.HandleAsync(new GetMissingFilesQuery());

        Assert.Single(result);
        Assert.Equal(missing.Id, result[0].Id);
    }

    [Fact]
    public async Task HandleAsync_ExcludesExistingFiles()
    {
        // Use a path that actually exists (the test assembly's location)
        var existing = new MediaItem { Id = 3, FullPath = typeof(GetMissingFilesHandlerTests).Assembly.Location, IsScript = false };
        _mediaRepo.GetAllAsync().Returns([existing]);

        var result = await _handler.HandleAsync(new GetMissingFilesQuery());

        Assert.Empty(result);
    }

    [Fact]
    public async Task HandleAsync_MixedFiles_ReturnsAllMissing()
    {
        var existingVideo   = new MediaItem { Id = 1, FullPath = typeof(GetMissingFilesHandlerTests).Assembly.Location, IsScript = false };
        var missingVideo    = new MediaItem { Id = 2, FullPath = "/nonexistent/guid-" + Guid.NewGuid() + "/video.mp4", IsScript = false };
        var missingScript   = new MediaItem { Id = 3, FullPath = "/nonexistent/script.funscript", IsScript = true };

        _mediaRepo.GetAllAsync().Returns([existingVideo, missingVideo, missingScript]);

        var result = await _handler.HandleAsync(new GetMissingFilesQuery());

        Assert.Equal(2, result.Count);
        Assert.Contains(result, r => r.Id == 2);
        Assert.Contains(result, r => r.Id == 3);
    }

    [Fact]
    public async Task HandleAsync_EmptyLibrary_ReturnsEmptyList()
    {
        _mediaRepo.GetAllAsync().Returns([]);

        var result = await _handler.HandleAsync(new GetMissingFilesQuery());

        Assert.Empty(result);
    }
}
