using HandyPlaylistPlayer.Core.Services;
using HandyPlaylistPlayer.Core.Features.Library;
using HandyPlaylistPlayer.Core.Interfaces;

namespace HandyPlaylistPlayer.Core.Runtime;

public static class QueueExtensions
{
    /// <summary>After videos left the library. A video that was opened as a file of its own has no number and stays.</summary>
    /// <param name="keepGone">After a scan: only follow the videos that were moved, so that nothing that plays is stopped.</param>
    public static async Task RemoveGoneAsync(this IQueueService queue, IMediaFileRepository library, bool keepGone = false)
    {
        var ids = queue.Items.Select(q => q.Video.Id).Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return;
        var there = (await Task.Run(() => library.GetByIdsAsync(ids))).Select(m => m.Id).ToHashSet();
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
        if (gone.Count > 0 && !keepGone) queue.Remove(gone);
    }
}
