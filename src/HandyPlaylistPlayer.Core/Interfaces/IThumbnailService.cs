namespace HandyPlaylistPlayer.Core.Interfaces;

public interface IThumbnailService : IDisposable
{
    Task<string?> GetOrGenerateThumbnailAsync(int mediaFileId, string videoPath, CancellationToken ct = default);

    /// <summary>
    /// Makes the thumbnail when there is none. Returns the length of the video in ms when it had to be opened, and
    /// always opens it when <paramref name="lengthNeeded"/>. Null when the length is not known.
    /// </summary>
    Task<long?> PrepareAsync(int mediaFileId, string videoPath, bool lengthNeeded, CancellationToken ct = default);

    /// <summary>Deletes the cached thumbnail for a single media file, if it exists.</summary>
    void DeleteThumbnail(int mediaFileId);

    /// <summary>
    /// Deletes any thumbnail files whose IDs are not in <paramref name="activeIds"/>.
    /// Call after a library reload to clean up thumbnails for removed items.
    /// </summary>
    void DeleteOrphanedThumbnails(IReadOnlyCollection<int> activeIds);
}
