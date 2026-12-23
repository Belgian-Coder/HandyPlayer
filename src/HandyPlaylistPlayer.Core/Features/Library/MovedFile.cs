using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Features.Library;

public static class MovedFile
{
    /// <summary>
    /// A scan makes a new row for a file that was moved to another folder. Finds it: the only other file with the same name,
    /// type and size that exists. Null when it is not certain.
    /// </summary>
    /// <param name="rowIsGone">The library dropped the item: its old file can still be there, after a copy.</param>
    public static async Task<MediaItem?> FindMovedAsync(this IMediaFileRepository media, MediaItem item, bool rowIsGone = false)
    {
        if (item.FileSize is not > 0) return null;
        var same = (await media.FindByFilenameAsync(item.Filename, item.IsScript) ?? [])
            .Where(m => m.Id != item.Id && m.FileSize == item.FileSize && (!item.IsReplacedBy(m) || LibraryIndexer.IsSameTime(m, item))
                && string.Equals(m.Extension, item.Extension, StringComparison.OrdinalIgnoreCase)).ToList();
        // Not on the UI thread: a network folder that is gone can take long to answer.
        // A file that was moved twice also has a row for the place in between, where it is not any more.
        var there = same.Count == 0 ? same : await Task.Run(() => !rowIsGone && File.Exists(item.FullPath) ? [] : same.Where(m => File.Exists(m.FullPath)).ToList());
        return there.Count == 1 ? there[0] : null;
    }
}
