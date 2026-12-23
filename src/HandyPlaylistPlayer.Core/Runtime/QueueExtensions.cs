using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Core.Features.Library;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Runtime;

public static class QueueExtensions
{
    /// <summary>After videos left the library. A video that was opened as a file of its own has no number and stays.</summary>
    /// <param name="keepGone">After a scan: only follow the videos that were moved, so that nothing that plays is stopped.</param>
    public static async Task RemoveGoneAsync(this IQueueService queue, IMediaFileRepository library, bool keepGone = false)
    {
        var ids = queue.Items.Select(q => q.Video.Id).Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return;
        var wanted = ids.Concat(queue.Items.Select(q => q.Script?.Id ?? 0).Where(id => id > 0)).Distinct().ToList();
        var rows = (await Task.Run(() => library.GetByIdsAsync(wanted))).ToDictionary(m => m.Id);
        var there = ids.Where(rows.ContainsKey).ToHashSet();
        // A renamed file keeps its number: only its path changed.
        foreach (var item in queue.Items)
        {
            if (Renamed(item.Video) is { } video) item.Video = video;
            if (item.Script is { } old && Renamed(old) is { } script) item.Script = script;
        }
        var current = queue.CurrentItem;
        foreach (var item in queue.Items.Where(q => ids.Contains(q.Video.Id) && !there.Contains(q.Video.Id)).ToList())
            // Moved, or copied and the old folder removed. A copy that is queued already is not queued a second time,
            // except for the video that is open.
            if (await library.FindMovedAsync(item.Video, rowIsGone: true) is { } moved
                && (ReferenceEquals(item, current) || !ids.Contains(moved.Id)))
            {
                item.Video = moved;
                there.Add(moved.Id);
                // Its script moved with it: else Delete from Disk in the queue would leave that file behind.
                // Only with the same time too: two small scripts of one name and size can be of different videos.
                if (item.Script is { Id: > 0 } script
                    && await library.FindMovedAsync(script, rowIsGone: await library.GetByIdAsync(script.Id) == null) is { } movedScript
                    && LibraryIndexer.IsSameTime(movedScript, script)) item.Script = movedScript;
            }
        var gone = queue.Items.Where(q => ids.Contains(q.Video.Id) && !there.Contains(q.Video.Id)).ToHashSet();
        if (keepGone) return;
        // A video that is only marked missing can still be relocated: it goes only with its row.
        foreach (var item in gone.ToList())
            if (await library.GetByIdAsync(item.Video.Id) is { MissingSince: not null }) gone.Remove(item);
        if (gone.Count > 0) queue.Remove(gone);

        // The size and the name or time too: SQLite can give the number of a removed row to another file.
        MediaItem? Renamed(MediaItem file) =>
            file.Id > 0 && rows.TryGetValue(file.Id, out var row) && row.FullPath != file.FullPath && row.FileSize == file.FileSize
            && (LibraryIndexer.IsSameTime(row, file)
                || !file.IsScript && string.Equals(row.Filename, file.Filename, StringComparison.OrdinalIgnoreCase))
                ? row : null;
    }
}
