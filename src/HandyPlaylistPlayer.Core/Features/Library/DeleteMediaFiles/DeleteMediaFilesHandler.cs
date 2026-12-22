using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Services;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;

public class DeleteMediaFilesHandler(
    IMediaFileRepository mediaRepo,
    IPairingRepository pairingRepo,
    ILibraryRootRepository rootRepo,
    ILogger<DeleteMediaFilesHandler> logger) : ICommandHandler<DeleteMediaFilesCommand, IReadOnlySet<int>>
{
    public async Task<IReadOnlySet<int>> HandleAsync(DeleteMediaFilesCommand command, CancellationToken ct = default)
    {
        // A video opened with "Open Video" has no id, but it and its script can be in the library, with other pairs.
        var items = new List<Models.MediaItem>();
        var opened = new HashSet<Models.MediaItem>(); // these have another id for the caller
        foreach (var item in command.Items)
        {
            var row = item.Id > 0 ? item : await mediaRepo.GetByPathAsync(item.FullPath);
            // Always the file that was chosen, never the path of the row: on some drives "Clip.mp4" is not "clip.mp4".
            if (row == null) row = item;
            else if (row != item)
                row = await Task.Run(() => IsSameFile(row.FullPath, item.FullPath), ct)
                    ? new Models.MediaItem { Id = row.Id, LibraryRootId = row.LibraryRootId, FullPath = item.FullPath, IsScript = item.IsScript } : item;
            if (row != item) opened.Add(row);
            items.Add(row);
        }
        var videos = items.Where(i => !i.IsScript).DistinctBy(i => (i.Id, i.Id > 0 ? "" : i.FullPath)).ToList();
        var scripts = items.Where(i => i.IsScript).DistinctBy(i => (i.Id, i.Id > 0 ? "" : i.FullPath)).ToList();

        // On a drive that is not connected a file only seems to be gone: it and its data stay.
        var offline = await Task.Run(async () => (await rootRepo.GetAllAsync() ?? [])
            .Where(root => root.Status == "empty" || !LibraryIndexer.HoldsFiles(root.Path)).Select(root => root.Id).ToHashSet(), ct);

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
                    // Not in the library under this path, but it can be the same file through a link to its folder.
                    if (script.Id <= 0 && await mediaRepo.FindByFilenameAsync(Path.GetFileNameWithoutExtension(script.FullPath), isScript: true) is { Count: > 0 } rows
                        && await Task.Run(() => rows.Any(row => IsSameFile(row.FullPath, script.FullPath)), ct))
                    {
                        logger.LogInformation("Keeping script: the library has it under another path: {Path}", script.FullPath);
                        failedScriptLookups.Add(script.Id);
                        continue;
                    }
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
            if (await TryDeleteItemAsync(video, offline, deleteVideoPairings: true))
                deletedVideoIds.Add(video.Id);
        }

        var deletedScriptIds = new HashSet<int>();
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

            if (await TryDeleteItemAsync(script, offline, deleteVideoPairings: false))
                deletedScriptIds.Add(script.Id);
        }

        var deleted = deletedVideoIds.Concat(deletedScriptIds).ToHashSet();
        if (videos.Any(v => opened.Contains(v) && deletedVideoIds.Contains(v.Id))) deleted.Add(0); // the id that the caller knows
        return deleted;
    }

    /// <summary>Two spellings of one file have the same times and size. True when both are gone.</summary>
    private static bool IsSameFile(string path, string other)
    {
        if (path == other) return true;
        FileInfo a = new(path), b = new(other);
        return a.Exists == b.Exists && (!a.Exists
            || (a.Length, a.CreationTimeUtc, a.LastWriteTimeUtc) == (b.Length, b.CreationTimeUtc, b.LastWriteTimeUtc));
    }

    private async Task<bool> TryDeleteItemAsync(Models.MediaItem item, HashSet<int> offline, bool deleteVideoPairings)
    {
        try
        {
            if (offline.Contains(item.LibraryRootId) && !File.Exists(item.FullPath))
            {
                logger.LogWarning("Not deleted, its library folder cannot be reached: {Path}", item.FullPath);
                return false;
            }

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
