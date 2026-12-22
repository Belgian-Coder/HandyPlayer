using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;

public class GetMissingFilesHandler(IMediaFileRepository mediaRepo, ILibraryRootRepository rootRepo) : IQueryHandler<GetMissingFilesQuery, List<MediaItem>>
{
    public async Task<List<MediaItem>> HandleAsync(GetMissingFilesQuery query, CancellationToken ct = default)
    {
        var all = await mediaRepo.GetAllAsync();
        // Files of an unreachable folder (unplugged drive, offline share) are not missing. Check each folder once.
        var unreachable = (await rootRepo.GetAllAsync())
            .Where(r => !HasFiles(r.Path))
            .Select(r => r.Id)
            .ToHashSet();

        var missing = new List<MediaItem>();
        foreach (var file in all)
        {
            ct.ThrowIfCancellationRequested();
            if (!unreachable.Contains(file.LibraryRootId) && !File.Exists(file.FullPath))
                missing.Add(file);
        }
        return missing;
    }

    /// <summary>The folder where a drive was mounted stays behind, empty.</summary>
    private static bool HasFiles(string folder)
    {
        try { return Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
