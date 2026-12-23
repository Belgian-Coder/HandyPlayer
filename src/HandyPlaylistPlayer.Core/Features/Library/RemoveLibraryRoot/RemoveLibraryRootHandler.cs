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
        var roots = await repo.GetAllAsync();
        var others = roots.Where(r => r.Id != rootId).ToList();
        if (others.Count == 0 || others.Count == roots.Count) return;
        var all = await media.GetAllAsync();
        var elsewhere = all.Where(m => m.LibraryRootId != rootId && m.FileSize > 0 && m.MissingSince == null)
            .ToLookup(m => (m.IsScript, m.FileSize, (m.Filename + m.Extension).ToLowerInvariant()));
        var moves = new List<(int Id, int TargetId)>();
        var renamed = new List<MediaItem>();
        foreach (var file in all.Where(m => m.LibraryRootId == rootId).OrderByDescending(m => m.IsScript)) // scripts first: videos find their script
        {
            if (others.Any(r => LibraryIndexer.IsBelow(file.FullPath, r.Path))) continue; // it stays, with that folder
            var same = elsewhere[(file.IsScript, file.FileSize, (file.Filename + file.Extension).ToLowerInvariant())]
                .Where(m => !file.IsScript || LibraryIndexer.IsSameTime(m, file)).OrderBy(m => !LibraryIndexer.IsSameTime(m, file)).Take(2).ToList();
            if (same.Count == 1 || (same.Count > 1 && LibraryIndexer.IsSameTime(same[0], file))) moves.Add((file.Id, same[0].Id));
            else if (same.Count == 0 && !file.IsScript && file.FileSize > 0) renamed.Add(file);
        }
        var contested = LibraryIndexer.DropContested(moves, all.ToDictionary(m => m.Id));
        if (renamed.Count > 0)
        {
            var taken = moves.Select(m => m.TargetId).Concat(contested).ToHashSet();
            var videos = all.Where(m => m.LibraryRootId != rootId && !m.IsScript && m.MissingSince == null && !taken.Contains(m.Id)).ToList();
            var folder = roots.First(r => r.Id == rootId).Path;
            // Not on the UI thread: a network drive that is away takes long to answer.
            moves.AddRange(await Task.Run(() => Renamed(folder, renamed, videos)));
        }
        if (moves.Count > 0) await media.MoveAsync([], moves);
    }

    /// <summary>
    /// Videos that were moved and renamed: a move keeps the size and the time. Not scripts, of which two with one size
    /// and time can differ. Only when the old file is gone and one file fits one; the old folder may be deleted or its
    /// drive away, since removing it deletes the data otherwise.
    /// </summary>
    private static List<(int Id, int TargetId)> Renamed(string folder, List<MediaItem> renamed, List<MediaItem> videos)
    {
        var moves = new List<(int Id, int TargetId)>();
        var gone = !Directory.Exists(folder); // then not one slow question for each file of a network drive
        static (long?, string) Kind(MediaItem m) => (m.FileSize, m.Extension.ToLowerInvariant());
        var targets = videos.ToLookup(Kind);
        var olds = renamed.ToLookup(Kind);
        foreach (var file in renamed)
        {
            var fits = targets[Kind(file)].Where(m => LibraryIndexer.IsSameTime(m, file)).ToList();
            if (fits.Count > 1) fits = fits.Where(m => File.Exists(m.FullPath)).ToList(); // a stale entry is no copy
            if (fits is not [var one]) continue;
            // The rows that are gone now go first: an older missing one only gets a file that fits none of them.
            var rivals = olds[Kind(file)].Where(f => LibraryIndexer.IsSameTime(one, f)).ToList();
            if (rivals.Exists(f => f.MissingSince == null)) rivals.RemoveAll(f => f.MissingSince != null);
            if (rivals is [var only] && only == file && (gone || !File.Exists(file.FullPath)))
                moves.Add((file.Id, one.Id));
        }
        return moves;
    }
}
