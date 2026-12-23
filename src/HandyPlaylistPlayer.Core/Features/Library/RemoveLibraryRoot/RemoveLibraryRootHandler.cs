using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot;

public class RemoveLibraryRootHandler(ILibraryRootRepository repo, LibraryWatcher watcher,
    IMediaFileRepository media, LibraryScanLock scanLock) : ICommandHandler<RemoveLibraryRootCommand, Unit>
{
    public async Task<Unit> HandleAsync(RemoveLibraryRootCommand command, CancellationToken ct = default)
    {
        await scanLock.WaitAsync(ct); // a scan of this folder would still write to it
        try
        {
            await KeepDataOfMovedFilesAsync(command.RootId);
            await repo.RemoveAsync(command.RootId);
        }
        finally { scanLock.Release(); }
        await watcher.StartSoonAsync();
        return Unit.Value;
    }

    /// <summary>The drive got another letter: its videos are in the new library folder too, without their data.</summary>
    private async Task KeepDataOfMovedFilesAsync(int rootId)
    {
        var others = (await repo.GetAllAsync()).Where(r => r.Id != rootId).ToList();
        if (others.Count == 0) return;
        var all = await media.GetAllAsync();
        var elsewhere = all.Where(m => m.LibraryRootId != rootId && m.FileSize > 0)
            .ToLookup(m => (m.IsScript, m.FileSize, (m.Filename + m.Extension).ToLowerInvariant()));
        var moves = new List<(int Id, int TargetId)>();
        var renamed = new List<MediaItem>();
        foreach (var file in all.Where(m => m.LibraryRootId == rootId).OrderByDescending(m => m.IsScript)) // scripts first: videos find their script
        {
            if (others.Any(r => LibraryIndexer.IsBelow(file.FullPath, r.Path))) continue; // it stays, with that folder
            var same = elsewhere[(file.IsScript, file.FileSize, (file.Filename + file.Extension).ToLowerInvariant())]
                .Where(m => !file.IsScript || LibraryIndexer.IsSameTime(m, file)).OrderBy(m => !LibraryIndexer.IsSameTime(m, file)).Take(2).ToList();
            if (same.Count == 1 || (same.Count > 1 && LibraryIndexer.IsSameTime(same[0], file))) moves.Add((file.Id, same[0].Id));
            else if (same.Count == 0) renamed.Add(file);
        }
        // Moved and renamed: a move keeps kind, size and time. Only when one file fits one, and the old one is gone.
        var taken = moves.Select(m => m.TargetId).ToHashSet();
        foreach (var file in renamed.Where(f => f.FileSize > 0 && !File.Exists(f.FullPath)))
        {
            bool Fits(MediaItem m) => m.IsScript == file.IsScript && m.FileSize == file.FileSize
                && string.Equals(m.Extension, file.Extension, StringComparison.OrdinalIgnoreCase) && LibraryIndexer.IsSameTime(m, file);
            if (all.Where(m => m.LibraryRootId != rootId && !taken.Contains(m.Id) && Fits(m)).Take(2).ToList() is [var one]
                && renamed.Count(Fits) == 1)
                moves.Add((file.Id, one.Id));
        }
        if (moves.Count > 0) await media.MoveAsync([], moves);
    }
}
