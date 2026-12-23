using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Interfaces;

public interface IMediaFileRepository
{
    Task<MediaItem?> GetByIdAsync(int id);
    Task<List<MediaItem>> GetByIdsAsync(IEnumerable<int> ids);
    Task<List<MediaItem>> GetAllAsync();
    Task<List<MediaItem>> GetAllVideosAsync();
    Task<List<MediaItem>> GetAllScriptsAsync();
    Task<List<MediaItem>> GetByLibraryRootAsync(int rootId);
    Task<MediaItem?> GetByPathAsync(string fullPath);
    Task<List<MediaItem>> FindByFilenameAsync(string filename, bool isScript);
    Task<int> UpsertAsync(MediaItem item);
    /// <summary>Another file has the path of this missing row: it makes room, and its path stays readable.</summary>
    Task ParkAsync(int id);
    /// <summary>Gives rows the path of their file, also when two swap, in one transaction. A parked row loses its path
    /// and is marked missing.</summary>
    Task RepathAsync(IReadOnlyCollection<(int Id, string Path)> moves, IReadOnlyCollection<int> parked);
    Task UpsertBatchAsync(IReadOnlyList<MediaItem> items);
    /// <summary>For the rows whose file a scan did not find: one with data of the user is marked missing, the others are deleted.</summary>
    Task DeleteByRootAsync(int rootId, IEnumerable<string> exceptPaths);
    Task DeleteByIdAsync(int id);
    Task MarkWatchedAsync(int id, DateTime? watchedAt);
    /// <summary>All of them or none.</summary>
    Task MarkWatchedAsync(IReadOnlyCollection<int> ids, DateTime? watchedAt);
    Task SaveLastPositionAsync(int id, long? positionMs);
    /// <summary>Saves the length of a video, unless a scan found another file (size) at its path meanwhile.</summary>
    Task SaveDurationAsync(int id, long? fileSize, long durationMs);
    Task UpdateFileHashAsync(int id, string hash);
    Task RelocateAsync(int id, string newFullPath);
    /// <summary>Changes the path of a row, unless another row already has the new path.</summary>
    /// <summary>The row also goes to the library folder that found the file, so the scan of another folder cannot delete it.</summary>
    Task RenamePathAsync(int id, string newFullPath, int rootId);
    /// <summary>Removes a second row of the same file; its marks, pairing, history and playlists go to the other row.</summary>
    Task MergeIntoAsync(int id, int targetId);
    /// <summary>
    /// For files with another name or folder, all of them or none: a row gets the new path, or its data goes to the row
    /// that is there already.
    /// </summary>
    Task MoveAsync(IReadOnlyCollection<(int Id, MediaItem To)> renamed, IReadOnlyCollection<(int Id, int TargetId)> merged);
}
