using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Features.Library.GetMissingFiles;

public class GetMissingFilesHandler(IMediaFileRepository mediaRepo, ILibraryRootRepository rootRepo) : IQueryHandler<GetMissingFilesQuery, List<MediaItem>>
{
    public async Task<List<MediaItem>> HandleAsync(GetMissingFilesQuery query, CancellationToken ct = default)
    {
        var all = await mediaRepo.GetAllAsync();
        // Files of a drive that is not connected are not missing.
        var drives = new GoneDrives(await rootRepo.GetAllAsync());

        var missing = new List<MediaItem>();
        foreach (var file in all)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(file.FullPath) && !drives.Hold(file))
                missing.Add(file);
        }
        return missing;
    }
}
