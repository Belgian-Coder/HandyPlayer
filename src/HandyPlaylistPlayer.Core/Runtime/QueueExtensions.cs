using HandyPlaylistPlayer.Core.Interfaces;

namespace HandyPlaylistPlayer.Core.Runtime;

public static class QueueExtensions
{
    /// <summary>After videos left the library. A video that was opened as a file of its own has no number and stays.</summary>
    public static async Task RemoveGoneAsync(this IQueueService queue, IMediaFileRepository library)
    {
        var ids = queue.Items.Select(q => q.Video.Id).Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return;
        var there = (await Task.Run(() => library.GetByIdsAsync(ids))).Select(m => m.Id).ToHashSet();
        var gone = queue.Items.Where(q => q.Video.Id > 0 && ids.Contains(q.Video.Id) && !there.Contains(q.Video.Id)).ToHashSet();
        if (gone.Count > 0) queue.Remove(gone);
    }
}
