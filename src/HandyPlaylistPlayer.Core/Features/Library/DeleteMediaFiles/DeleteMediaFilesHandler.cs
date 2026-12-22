using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;

public class DeleteMediaFilesHandler(
    IMediaFileRepository mediaRepo,
    IPairingRepository pairingRepo,
    ILogger<DeleteMediaFilesHandler> logger) : ICommandHandler<DeleteMediaFilesCommand, Unit>
{
    public async Task<Unit> HandleAsync(DeleteMediaFilesCommand command, CancellationToken ct = default)
    {
        var videos = command.Items.Where(i => !i.IsScript).DistinctBy(i => i.Id).ToList();
        var scripts = command.Items.Where(i => i.IsScript).DistinctBy(i => i.Id).ToList();

        // Snapshot pairings for scripts before deleting videos (DB cascade would hide still-linked rows).
        // When scripts are requested without any video, delete them directly as before.
        var scriptVideoIds = new Dictionary<int, List<int>>();
        var failedScriptLookups = new HashSet<int>();
        var replacedScripts = new HashSet<int>();
        if (videos.Count > 0)
        {
            foreach (var script in scripts)
            {
                try
                {
                    var linked = scriptVideoIds[script.Id] = await pairingRepo.GetVideoIdsForScriptAsync(script.Id) ?? [];
                    if (linked.Count > 0) continue;
                    // A scan can have paired the video with another script since the user was asked: keep this one.
                    foreach (var video in videos)
                        if (await pairingRepo.GetForVideoAsync(video.Id) != null) replacedScripts.Add(script.Id);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to check pairings for script; keeping file: {Path}", script.FullPath);
                    failedScriptLookups.Add(script.Id);
                }
            }
        }

        var deletedVideoIds = new HashSet<int>();
        foreach (var video in videos)
        {
            if (await TryDeleteItemAsync(video, deleteVideoPairings: true))
                deletedVideoIds.Add(video.Id);
        }

        foreach (var script in scripts)
        {
            if (videos.Count > 0)
            {
                if (failedScriptLookups.Contains(script.Id) || replacedScripts.Contains(script.Id))
                    continue;

                // No stored pair (a video opened directly): the script belongs to the videos in this request.
                var linkedIds = scriptVideoIds[script.Id];
                if (linkedIds.Count == 0 ? deletedVideoIds.Count < videos.Count : linkedIds.Any(vid => !deletedVideoIds.Contains(vid)))
                {
                    logger.LogInformation("Keeping script still linked to another or undeleted video: {Path}", script.FullPath);
                    continue;
                }
            }

            await TryDeleteItemAsync(script, deleteVideoPairings: false);
        }

        return Unit.Value;
    }

    private async Task<bool> TryDeleteItemAsync(Models.MediaItem item, bool deleteVideoPairings)
    {
        try
        {
            // Delete the physical file first — if this fails (locked, permissions),
            // skip the DB cleanup so the entry stays consistent
            if (File.Exists(item.FullPath))
            {
                try
                {
                    File.Delete(item.FullPath);
                }
                catch (IOException ex)
                {
                    logger.LogWarning(ex, "Cannot delete file (may be in use): {Path}", item.FullPath);
                    return false;
                }
                catch (UnauthorizedAccessException ex)
                {
                    logger.LogWarning(ex, "No permission to delete file: {Path}", item.FullPath);
                    return false;
                }
            }

            // File is gone — safe to clean up DB records
            if (deleteVideoPairings)
                await pairingRepo.DeleteForVideoAsync(item.Id);

            await mediaRepo.DeleteByIdAsync(item.Id);

            logger.LogInformation("Deleted media file: {Path}", item.FullPath);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete media file: {Path}", item.FullPath);
            return false;
        }
    }
}
