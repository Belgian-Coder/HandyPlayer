using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Features.Library;

public static class MovedFile
{
    /// <summary>
    /// A scan makes a new row for a file that was moved to another folder. Finds it: the only other file with the same name,
    /// type and size that exists. Null when it is not certain.
    /// </summary>
    public static async Task<MediaItem?> FindMovedAsync(this IMediaFileRepository media, MediaItem item)
    {
        if (item.FileSize is not > 0) return null;
        var same = (await media.FindByFilenameAsync(item.Filename, item.IsScript) ?? [])
            .Where(m => m.Id != item.Id && m.FileSize == item.FileSize
                && string.Equals(m.Extension, item.Extension, StringComparison.OrdinalIgnoreCase)).ToList();
        // Not on the UI thread: a network folder that is gone can take long to answer.
        return same.Count == 1 && await Task.Run(() => !File.Exists(item.FullPath) && File.Exists(same[0].FullPath)) ? same[0] : null;
    }
}
