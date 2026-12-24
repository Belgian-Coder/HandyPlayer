using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;
using System.IO.Abstractions;

namespace HandyPlaylistPlayer.Core.Services;

public class LibraryIndexer(
    IFileSystem fileSystem,
    ILibraryRootRepository rootRepo,
    IMediaFileRepository mediaRepo,
    ILogger<LibraryIndexer> logger) : ILibraryIndexer
{
    private static readonly HashSet<string> VideoExtensions =
        [".mp4", ".mkv", ".webm", ".avi", ".wmv", ".mov", ".m4v", ".flv"];

    public static IReadOnlyCollection<string> VideoTypes => VideoExtensions;

    private static readonly HashSet<string> ScriptExtensions = [".funscript"];

    public async Task ScanRootAsync(int rootId, IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        var roots = await rootRepo.GetAllAsync();
        var root = roots.FirstOrDefault(r => r.Id == rootId);
        if (root == null)
        {
            logger.LogWarning("Library root {Id} not found", rootId);
            return;
        }

        var before = await ReadLibraryAsync();
        if (await ReadRootAsync(root, roots, before, progress, ct) is not { } scanned) return;
        // Content of another video is here now: only the scan of everything can tell where each one went.
        // So does a video with another time beside other folders: its old content can be in one of them.
        if (root.IsEnabled && (scanned.Deferred.Concat(scanned.Held).Any(f => RowsWithContentOf(before, f).Any(r => r.FullPath != f.FullPath))
            || roots.Count(r => r.IsEnabled) > 1 && scanned.Deferred.Any(f => before.RowAt.TryGetValue(f.FullPath, out var old) && !IsSameTime(old, f))))
        {
            await ScanAllAsync(progress, ct);
            return;
        }
        await UpsertAsync(scanned.Deferred);
        // A file of another folder that is now here: only the scan of everything can give its data to it. Without that
        // it would be a known file from now on, and that scan would remove its old row.
        if (root.IsEnabled && await IsFromAnotherFolderAsync(root, scanned.Held))
        {
            await ScanAllAsync(progress, ct);
            return;
        }
        // A file that is gone here can have been moved to another library folder: that one must have it first.
        var elsewhere = new List<MediaItem>();
        var others = roots.Where(r => r.IsEnabled && r.Id != root.Id).ToList();
        if (others.Count > 0 && (await mediaRepo.GetByLibraryRootAsync(root.Id)).Any(r => r.MissingSince == null && !scanned.Found.Contains(r.FullPath) && !fileSystem.File.Exists(r.FullPath)))
            foreach (var other in others)
                if (await ReadRootAsync(other, roots, before, null, ct) is { } read) elsewhere.AddRange(read.Held);
        // What stays held in the other folders can be a new name of a file there. Their own scan finds out.
        List<MediaItem> held = [.. scanned.Held, .. elsewhere];
        var isCleanedUp = await CleanUpRootAsync(scanned, before, held, ct);
        await AddRestAsync(held.Intersect(scanned.Held), isCleanedUp ? [] : [scanned]);
    }

    /// <summary>The same kind, size and time as a row of another folder whose file is gone.</summary>
    private async Task<bool> IsFromAnotherFolderAsync(LibraryRoot root, List<MediaItem> held)
    {
        if (held.Count == 0) return false;
        var others = (await mediaRepo.GetAllAsync()).Where(r => r.LibraryRootId != root.Id && r.FileSize > 0).ToLookup(KeyOf);
        return held.Any(h => others[KeyOf(h)].Any(r => IsSameTime(r, h) && !fileSystem.File.Exists(r.FullPath)));
    }

    public async Task ScanAllAsync(IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        var roots = await rootRepo.GetAllAsync();
        var before = await ReadLibraryAsync();
        var scanned = new ConcurrentBag<ScannedRoot>();

        // Up to 4 library folders beside each other. SQLite puts the writes in a row.
        await Parallel.ForEachAsync(roots.Where(r => r.IsEnabled),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (root, token) => { if (await ReadRootAsync(root, roots, before, progress, token) is { } read) scanned.Add(read); });
        ct.ThrowIfCancellationRequested();

        // Only when every folder is read: a video can have moved from one library folder to another.
        var held = scanned.SelectMany(r => r.Held).ToList();
        var deferred = scanned.SelectMany(r => r.Deferred).ToList();
        await FollowContentAsync([.. scanned], before, deferred, held);
        await UpsertAsync(deferred);
        var failed = new List<ScannedRoot>();
        foreach (var read in scanned.OrderBy(r => r.Root.Id))
            if (!await CleanUpRootAsync(read, before, held, ct)) failed.Add(read);
        await AddRestAsync(held, failed);
    }

    /// <summary>The new files that are no moved ones.</summary>
    /// <param name="failed">Rows of these did not give their data away yet, so the next scan must still see the files that
    /// can be theirs as new ones.</param>
    private async Task AddRestAsync(IEnumerable<MediaItem> held, List<ScannedRoot> failed)
    {
        var waiting = new HashSet<(bool, long, string)>();
        foreach (var read in failed)
            waiting.UnionWith((await mediaRepo.GetByLibraryRootAsync(read.Root.Id)).Where(r => !read.Found.Contains(r.FullPath)).Select(KeyOf));
        await UpsertAsync(held.Where(h => !waiting.Contains(KeyOf(h))));
    }

    private async Task UpsertAsync(IEnumerable<MediaItem> files)
    {
        foreach (var batch in files.Chunk(50)) await mediaRepo.UpsertBatchAsync(batch);
    }

    private static IEnumerable<MediaItem> RowsWithContentOf(LibraryBefore before, MediaItem file) =>
        file.FileSize is not > 0 ? [] : before.BySize[file.FileSize.Value].Where(r => r.IsScript == file.IsScript && IsSameTime(r, file));

    private static bool SameContent(MediaItem a, MediaItem b) => a.IsScript == b.IsScript && a.FileSize == b.FileSize && IsSameTime(a, b);

    /// <summary>
    /// Videos that swapped names, were renamed over another one or made room for a new file: the row, with all its data,
    /// goes to the path that has its size and time now. Only when exactly one row and one file have them. A script row
    /// moves only with a video that is paired with it: a script that was only replaced keeps applying at its path.
    /// The case table is docs/plans/B24-file-identity.md.
    /// </summary>
    /// <param name="deferred">Files at the path of a row with other content, and copies. What moved leaves it.</param>
    private async Task FollowContentAsync(List<ScannedRoot> scanned, LibraryBefore before, List<MediaItem> deferred, List<MediaItem> held)
    {
        var files = deferred.Concat(held).ToList();
        var changed = deferred.Where(f => before.RowAt.ContainsKey(f.FullPath)).Select(f => f.FullPath).ToHashSet(StringComparer.Ordinal);

        // A folder that was not read says nothing about its files.
        (int Id, MediaItem To)? MoveOf(MediaItem file)
        {
            if (OnlyRowOf(before, files, file) is not { } row) return null;
            if (scanned.Find(s => s.Root.Id == row.LibraryRootId) is not { } read) return null;
            return changed.Contains(row.FullPath) || IsSeenToBeGone(read, row.FullPath) ? (row.Id, file) : null;
        }

        var found = files.Select(f => (Move: MoveOf(f), f.IsScript)).Where(m => m.Move != null).Select(m => (m.Move!.Value.Id, m.Move.Value.To, m.IsScript)).ToList();
        var videos = found.Where(m => !m.IsScript).Select(m => (m.Id, m.To)).ToList();
        if (videos.Count == 0) return;

        var pairs = await mediaRepo.GetPairedScriptsAsync([.. videos.Select(m => m.Id)]);
        var scriptRows = before.RowAt.Values.Where(r => r.IsScript).ToDictionary(r => r.Id);
        IEnumerable<MediaItem> ScriptsOf(int videoId) =>
            pairs.Where(p => p.VideoId == videoId && scriptRows.ContainsKey(p.ScriptId)).Select(p => scriptRows[p.ScriptId]);
        var pathsOf = before.RowAt.Values.ToDictionary(r => r.Id, r => r.FullPath);
        // A plain rename is left to the passes below, unless another file took the name of the video's script.
        videos.RemoveAll(v => !changed.Contains(v.To.FullPath) && !(pathsOf.TryGetValue(v.Id, out var old) && changed.Contains(old))
            && !ScriptsOf(v.Id).Any(s => changed.Contains(s.FullPath)));

        List<(int Id, MediaItem To)> scripts;
        do
        {
            KeepWhatCannotBeLeft(videos, before, files);
            var moving = videos.Select(v => v.Id).ToHashSet();
            // A script goes along only to the new name of its video (a backup of a replaced script has another one), and
            // only when no video that stays uses it too.
            scripts = found.Where(s => s.IsScript && pairs.Any(p => p.ScriptId == s.Id)
                    && pairs.Where(p => p.ScriptId == s.Id).All(p => moving.Contains(p.VideoId))
                    && videos.Any(v => Stem(v.To) == Stem(s.To) && pairs.Any(p => p.ScriptId == s.Id && p.VideoId == v.Id)))
                .Select(s => (s.Id, s.To)).ToList();
            KeepWhatCannotBeLeft(scripts, before, files);
        }
        // A video stays when its script cannot go with it and would be another one: its content is at another path,
        // or its folder cannot be read now.
        while (videos.RemoveAll(v => ScriptsOf(v.Id).Any(script => scripts.All(s => s.Id != script.Id)
            && (changed.Contains(script.FullPath) ? files.Any(f => SameContent(f, script)) : !IsReachable(script)))) > 0);
        if (videos.Count == 0) return;
        List<(int Id, MediaItem To)> moves = [.. videos, .. scripts];

        await mediaRepo.MoveAsync(moves, []);
        var moved = moves.Select(m => m.To).ToHashSet();
        deferred.RemoveAll(moved.Contains);
        held.RemoveAll(moved.Contains);
        logger.LogInformation("{Count} files are at another path; their data went with them", moves.Count);
    }

    private bool IsReachable(MediaItem script) => fileSystem.File.Exists(script.FullPath)
        || fileSystem.Directory.Exists(fileSystem.Path.GetDirectoryName(script.FullPath));

    private string Stem(MediaItem file) => fileSystem.Path.GetFileNameWithoutExtension(file.FullPath).ToUpperInvariant();

    /// <summary>The one row whose content this file is, at another path. An old missing row does not count while a
    /// present one has the content. Null when rows or files are not unique.</summary>
    private static MediaItem? OnlyRowOf(LibraryBefore before, List<MediaItem> files, MediaItem file)
    {
        var rows = RowsWithContentOf(before, file).ToList();
        if (rows.Exists(r => r.MissingSince == null)) rows.RemoveAll(r => r.MissingSince != null);
        if (rows is not [var row] || row.FullPath == file.FullPath) return null;
        return files.Count(f => SameContent(f, row)) > 1 ? null : row;
    }

    /// <summary>A row does not lose its path to another one while its own content is in a file and it cannot go there,
    /// as with a twin of it: then both stay. One move that is dropped can hold up the next.</summary>
    private static void KeepWhatCannotBeLeft(List<(int Id, MediaItem To)> moves, LibraryBefore before, List<MediaItem> files)
    {
        while (moves.RemoveAll(m => before.RowAt.TryGetValue(m.To.FullPath, out var there) && moves.All(o => o.Id != there.Id)
            && files.Any(f => SameContent(f, there))) > 0) { }
    }

    /// <summary>Not when it can be in a folder that was not read, or on a drive that is away.</summary>
    private bool IsSeenToBeGone(ScannedRoot read, string path) => !fileSystem.File.Exists(path) && !IsUnderAnyDirectory(path, read.UnreadableDirs)
        && !IsOnAGoneDrive(fileSystem, fileSystem.Path.GetDirectoryName(path), read.Root, f => read.InUse.Contains(FolderKey(f)));

    /// <summary>The library as it was before the scan.</summary>
    /// <param name="Paths">A path that is not in it is a new file, or an old one with a new name.</param>
    /// <param name="ByKey">The paths of the files of the same kind and size.</param>
    /// <param name="Missing">Rows marked missing, by their path; on Windows and macOS in any case of letters.</param>
    private sealed record LibraryBefore(HashSet<string> Paths, ILookup<(bool, long, string), string> ByKey, ILookup<string, MediaItem> Missing)
    {
        /// <summary>The videos and scripts that were there, by their path.</summary>
        public required Dictionary<string, MediaItem> RowAt { get; init; }
        public required ILookup<long, MediaItem> BySize { get; init; }
    }

    private async Task<LibraryBefore> ReadLibraryAsync()
    {
        var rows = await mediaRepo.GetAllAsync() ?? [];
        return new(rows.Select(m => m.FullPath).ToHashSet(StringComparer.Ordinal), rows.Where(m => m.FileSize > 0).ToLookup(KeyOf, m => m.FullPath),
            rows.Where(m => m.MissingSince != null && m.FileSize != null && m.ModifiedAt != null).ToLookup(m => m.FullPath, PathComparer))
        {
            RowAt = rows.Where(m => m.MissingSince == null && m.FileSize > 0 && m.ModifiedAt != null).ToDictionary(m => m.FullPath, StringComparer.Ordinal),
            BySize = rows.Where(m => m.FileSize > 0).ToLookup(m => m.FileSize!.Value)
        };
    }

    private static (bool, long, string) KeyOf(MediaItem file) => (file.IsScript, file.FileSize ?? 0, file.Extension.ToLowerInvariant());

    /// <summary>What a scan read of one library folder. The rows of files that it did not find still have to go.</summary>
    /// <param name="Held">New files that can be a file of the library with another name or folder. Such a row
    /// gets the new path. Until then they stay out of the library: a scan that breaks off must not leave them there as known files.</param>
    private sealed record ScannedRoot(LibraryRoot Root, DateTime Started, HashSet<string> Found, List<string> UnreadableDirs,
        List<(string Dir, string ReadAs)> RepeatedDirs, HashSet<string> InUse, List<MediaItem> Held, List<MediaItem> Deferred);

    /// <summary>Null when the folder could not be read; then nothing of it may be removed.</summary>
    private async Task<ScannedRoot?> ReadRootAsync(
        LibraryRoot root, List<LibraryRoot> roots, LibraryBefore before, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        logger.LogInformation("Scanning library root: {Path}", root.Path);
        var started = DateTime.UtcNow; // what changes during the scan is newer than the scan
        var discoveredPaths = new HashSet<string>();
        int processedCount = 0;
        int errorCount = 0;

        try
        {
            if (!fileSystem.Directory.Exists(root.Path))
            {
                await rootRepo.UpdateStatusAsync(root.Id, "offline");
                logger.LogWarning("Library root offline: {Path}", root.Path);
                return null;
            }

            List<(string Path, string Extension)> mediaFiles;
            List<string> unreadableDirs;
            List<(string Dir, string ReadAs)> repeatedDirs;
            HashSet<string> inUse;
            // Subfolders that are library folders of their own are left to their own scan.
            var otherRoots = roots.Where(r => r.IsEnabled && r.Id != root.Id)
                .Select(r => FolderKey(r.Path))
                .ToHashSet(PathComparer);
            try
            {
                (mediaFiles, unreadableDirs, repeatedDirs, inUse) = EnumerateMediaFiles(root.Path, otherRoots, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) // a newer scan took over
            {
                logger.LogError(ex, "Failed to enumerate files in {Path}", root.Path);
                await rootRepo.UpdateStatusAsync(root.Id, "error");
                return null;
            }

            int totalFiles = mediaFiles.Count;

            // A drive or share that is not mounted leaves an empty folder. Without this check the scan would remove
            // every video of it, with its pairings, playlist entries, history and saved positions.
            // Folders of the system, which nobody can read, are also on an empty drive.
            if ((inUse.Count == 0 && !unreadableDirs.Any(IsForUsers)
                    && await mediaRepo.GetByLibraryRootAsync(root.Id) is { Count: > 0 })
                || await IsAnotherDriveAsync(root, mediaFiles))
            {
                await rootRepo.UpdateStatusAsync(root.Id, "empty");
                logger.LogWarning("Library root is empty or another drive, its videos stay in the library: {Path}", root.Path);
                return null;
            }

            var recased = await RenameCaseChangesAsync(root.Id, mediaFiles.Select(f => f.Path).ToList());

            var errorFiles = new List<string>();
            const int batchSize = 50;
            var batch = new List<MediaItem>(batchSize);
            var held = new List<MediaItem>();
            var deferred = new List<MediaItem>();
            var here = mediaFiles.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);

            foreach (var (filePath, ext) in mediaFiles)
            {
                ct.ThrowIfCancellationRequested();

                // Always keep the path so files that error aren't deleted from DB
                discoveredPaths.Add(filePath);

                try
                {
                    var fileInfo = fileSystem.FileInfo.New(filePath);
                    var item = new MediaItem
                    {
                        LibraryRootId = root.Id,
                        FullPath = filePath,
                        Filename = fileSystem.Path.GetFileNameWithoutExtension(filePath),
                        Extension = ext,
                        FileSize = fileInfo.Length,
                        ModifiedAt = fileInfo.LastWriteTimeUtc,
                        IsScript = IsScriptFile(ext)
                    };
                    // Another time at the path of a missing row: a new file, and the row keeps its data. With its time it is
                    // the same file, also with another size: it is still being copied.
                    // With other capitals only, it must have the size too: it can be another video.
                    foreach (var gone in before.Missing[filePath])
                    {
                        var samePath = gone.FullPath == filePath;
                        if (IsSameTime(gone, item) && (samePath || gone.FileSize == item.FileSize)) continue;
                        await mediaRepo.ParkAsync(gone.Id);
                        if (samePath) lock (before.Paths) before.Paths.Remove(filePath);
                    }
                    bool isKnown;
                    lock (before.Paths) isKnown = before.Paths.Contains(filePath); // folders are read beside each other
                    var isHeld = !isKnown && !recased.Contains(filePath) && before.ByKey[KeyOf(item)].Any(p => !here.Contains(p));
                    // Other content at the path of a video or script, or a second file with the content of a video: it waits
                    // until all folders are read, so that no row is overwritten before it is known where its file went.
                    var isDeferred = !isHeld && (before.RowAt.TryGetValue(filePath, out var old)
                        ? old.FileSize != item.FileSize || !IsSameTime(old, item)
                        : !isKnown && !recased.Contains(filePath) && RowsWithContentOf(before, item).Any());
                    (isHeld ? held : isDeferred ? deferred : batch).Add(item);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errorCount++;
                    errorFiles.Add(filePath);
                    logger.LogWarning(ex, "Error reading file info: {Path}", filePath);
                }

                // Flush batch to DB periodically and report progress after commit
                if (batch.Count >= batchSize)
                {
                    await mediaRepo.UpsertBatchAsync(batch);
                    processedCount += batch.Count;
                    batch.Clear();
                    progress?.Report(new ScanProgress(totalFiles, processedCount + errorCount, errorCount, filePath, [.. errorFiles])); // a copy: the scan goes on
                }
            }

            // Flush remaining
            if (batch.Count > 0)
            {
                await mediaRepo.UpsertBatchAsync(batch);
                processedCount += batch.Count;
            }
            processedCount += held.Count + deferred.Count;
            progress?.Report(new ScanProgress(totalFiles, processedCount + errorCount, errorCount, null, errorFiles));

            return new ScannedRoot(root, started, discoveredPaths, unreadableDirs, repeatedDirs, inUse, held, deferred);
        }
        catch (Exception ex) { await ScanFailedAsync(root, ex); return null; }
    }

    private async Task ScanFailedAsync(LibraryRoot root, Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            logger.LogInformation("Scan cancelled for {Path}", root.Path);
            ExceptionDispatchInfo.Throw(ex);
        }
        logger.LogError(ex, "Scan failed for {Path}", root.Path);
        await rootRepo.UpdateStatusAsync(root.Id, "error");
    }

    /// <param name="held">Of all folders that were read. What turns out to be a moved file is no longer in it afterwards.</param>
    /// <returns>False when it failed.</returns>
    private async Task<bool> CleanUpRootAsync(ScannedRoot scanned, LibraryBefore before, List<MediaItem> held, CancellationToken ct)
    {
        var (root, started, discoveredPaths, unreadableDirs, repeatedDirs, inUse, _, _) = scanned;
        try
        {
            // Preserve existing entries inside folders that could not be read.
            if (unreadableDirs.Count > 0)
            {
                var existingItems = await mediaRepo.GetByLibraryRootAsync(root.Id);
                foreach (var existing in existingItems)
                {
                    if (IsUnderAnyDirectory(existing.FullPath, unreadableDirs))
                        discoveredPaths.Add(existing.FullPath);
                }
            }

            var isPartGone = await KeepDataOfOtherRowsAsync(root, discoveredPaths, repeatedDirs, inUse, before.Paths, held, ct);

            await mediaRepo.DeleteByRootAsync(root.Id, discoveredPaths);

            await rootRepo.UpdateStatusAsync(root.Id, isPartGone || unreadableDirs.Any(IsForUsers) ? "partial" : "online", started);
            logger.LogInformation("Scan complete for {Path}: {Count} files, {SkippedDirs} unreadable folders",
                root.Path, discoveredPaths.Count, unreadableDirs.Count);
            return true;
        }
        catch (Exception ex) { await ScanFailedAsync(root, ex); return false; }
    }

    /// <summary>
    /// A file whose name only changed in upper or lower case keeps its row, and with it its pairing and history.
    /// </summary>
    /// <returns>The new paths, which have their row.</returns>
    private async Task<HashSet<string>> RenameCaseChangesAsync(int rootId, List<string> foundPaths)
    {
        var rows = await mediaRepo.GetAllAsync();
        var known = rows.Select(r => r.FullPath).ToHashSet(StringComparer.Ordinal);
        var found = foundPaths.ToHashSet(StringComparer.Ordinal);
        var foundAnyCase = foundPaths.ToLookup(p => p, StringComparer.OrdinalIgnoreCase);

        var renamed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            // On Linux two library folders can differ only in case, so only this folder's own rows count there.
            if (row.LibraryRootId != rootId && OperatingSystem.IsLinux()) continue;
            if (found.Contains(row.FullPath)) continue;

            var newPath = foundAnyCase[row.FullPath].FirstOrDefault(p => !known.Contains(p));
            if (newPath == null) continue;
            if (row.MissingSince != null && (SizeOf(newPath) != row.FileSize || !HasTimeOf(newPath, row))) continue; // another file
            // On Linux "clip.mp4" and "Clip.mp4" are two files: only the same size makes it a renamed one.
            if (OperatingSystem.IsLinux() && (SizeOf(newPath) is not { } size || row.FileSize != size)) continue;

            await mediaRepo.RenamePathAsync(row.Id, newPath, rootId);
            known.Add(newPath);
            renamed.Add(newPath);
        }
        return renamed;
    }

    /// <summary>
    /// Rows of files that this scan did not find under their path, but that are still there: the same file with other
    /// capitals or through a link. Their data goes to the row of the file; without such a row they stay.
    /// Rows of a drive that is gone stay too: then it returns true.
    /// </summary>
    private async Task<bool> KeepDataOfOtherRowsAsync(LibraryRoot root, HashSet<string> found,
        List<(string Dir, string ReadAs)> repeatedDirs, HashSet<string> inUse, HashSet<string> known, List<MediaItem> held, CancellationToken ct)
    {
        var others = (await mediaRepo.GetByLibraryRootAsync(root.Id)).Where(r => !found.Contains(r.FullPath))
            .OrderByDescending(r => r.IsScript).ToList(); // scripts first, so a video finds the script it was paired with
        if (others.Count == 0) return false;

        var foundAnyCase = found.ToLookup(p => p, PathComparer);
        Dictionary<string, int>? ids = null;
        var gone = new Dictionary<string, bool>();
        var missing = new List<MediaItem>();
        var folders = new Dictionary<string, bool>(); // a moved folder of thousands of videos is one question to a network share
        foreach (var row in others)
        {
            ct.ThrowIfCancellationRequested(); // every row can be a question to a network share
            var path = row.FullPath;
            for (var i = 0; i < 20 && !foundAnyCase.Contains(path); i++) // a link can lie below another one
            {
                var link = repeatedDirs.FirstOrDefault(d => IsUnderAnyDirectory(path, [d.Dir]));
                if (link.Dir == null) break;
                path = link.ReadAs.TrimEnd(fileSystem.Path.DirectorySeparatorChar) + path[link.Dir.Length..];
            }

            if (foundAnyCase[path].FirstOrDefault() is { } samePath)
            {
                if (held.Find(h => h.FullPath == samePath) is { } there)
                {
                    await mediaRepo.MoveAsync([(row.Id, there)], []);
                    held.Remove(there);
                    ids = null;
                    continue;
                }
                ids ??= (await mediaRepo.GetAllAsync()).ToDictionary(m => m.FullPath, m => m.Id);
                if (ids.TryGetValue(samePath, out var id)) await mediaRepo.MergeIntoAsync(row.Id, id);
                else found.Add(row.FullPath); // the file could not be read this time, so this row is all there is
            }
            else if (IsOfTheSystem(row.FullPath))
                continue; // an earlier version put files of the recycle bin in the library
            else if (FolderExists(row.FullPath) && fileSystem.File.Exists(row.FullPath))
                found.Add(row.FullPath); // in another library folder: the scan of that folder takes it over
            else if (row.MissingSince != null)
                missing.Add(row); // seen to be gone already: its emptied folder is no drive that is away
            else
            {
                var folder = fileSystem.Path.GetDirectoryName(row.FullPath) ?? "";
                if (!gone.TryGetValue(folder, out var isGone)) gone[folder] = isGone = IsOnAGoneDrive(fileSystem, folder, root, f => inUse.Contains(FolderKey(f)));
                if (isGone) found.Add(row.FullPath);
                else missing.Add(row);
            }
        }
        await KeepDataOfMovedFilesAsync(missing, known, held);
        foreach (var folder in gone.Where(g => g.Value))
            logger.LogWarning("Its drive seems to be gone, its videos stay in the library: {Dir}", folder.Key);
        return gone.ContainsValue(true);

        bool FolderExists(string file)
        {
            var folder = fileSystem.Path.GetDirectoryName(file) ?? "";
            if (!folders.TryGetValue(folder, out var exists)) folders[folder] = exists = fileSystem.Directory.Exists(folder);
            return exists;
        }
    }

    /// <summary>
    /// A file that got another name or folder is a new file for the scan. Its row gets the new path, or its data (pairing,
    /// offset, history, saved place and playlists) goes to the row that is there. The same size with the same name, or with the same time, is the same file.
    /// </summary>
    private async Task KeepDataOfMovedFilesAsync(List<MediaItem> missing, HashSet<string> known, List<MediaItem> held)
    {
        if (missing.Count == 0) return;
        var ids = missing.Select(m => m.Id).ToHashSet();
        for (var i = 0; i < held.Count; i++) held[i].Id = -1 - i; // not in the library yet
        var bySize = (await mediaRepo.GetAllAsync()).Concat(held).Where(m => m.FileSize > 0 && !ids.Contains(m.Id))
            .ToLookup(m => (m.IsScript, m.FileSize, m.Extension.ToLowerInvariant()));
        var moves = new List<(int Id, int TargetId)>();
        // The rows that are gone now go first: an older missing one only gets a file that fits none of them.
        var claimed = new HashSet<int>();
        foreach (var rows in missing.GroupBy(r => r.MissingSince != null).OrderBy(g => g.Key))
        {
            var renamed = new List<MediaItem>();
            var fits = new HashSet<int>();
            foreach (var row in rows)
            {
                // Scripts are small: two of them with the same name and size can be different ones, so the time counts too.
                var there = bySize[(row.IsScript, row.FileSize, row.Extension.ToLowerInvariant())]
                    .Where(m => !claimed.Contains(m.Id)
                        && string.Equals(m.Filename, row.Filename, StringComparison.OrdinalIgnoreCase) && (!row.IsScript || IsSameTime(m, row)))
                    .OrderBy(m => known.Contains(m.FullPath)).ThenBy(m => !IsSameTime(m, row))
                    .Where(m => (!row.IsReplacedBy(m) || IsSameTime(m, row)) // the copy can have got its time only at its end
                        && fileSystem.File.Exists(m.FullPath)).Take(2).ToList();
                fits.UnionWith(there.Select(m => m.Id));
                if (there.Count == 1 || (there.Count > 1 && IsSameTime(there[0], row))) moves.Add((row.Id, there[0].Id));
                else if (there.Count == 0) renamed.Add(row);
            }
            var contested = DropContested(moves, missing.Concat(bySize.SelectMany(g => g)).ToDictionary(m => m.Id));
            var taken = moves.Select(m => m.TargetId).Concat(claimed).Concat(contested).ToHashSet();
            foreach (var group in renamed.Where(r => r.FileSize > 0 && r.ModifiedAt != null)
                .GroupBy(r => (r.IsScript, r.FileSize, Extension: r.Extension.ToLowerInvariant())))
            {
                var added = bySize[(group.Key.IsScript, group.Key.FileSize, group.Key.Extension)]
                    .Where(m => !known.Contains(m.FullPath) && !taken.Contains(m.Id)).ToList();
                foreach (var row in group)
                {
                    var same = added.Where(m => IsSameTime(m, row)).Take(2).ToList();
                    fits.UnionWith(same.Select(m => m.Id));
                    if (same is [var one] && group.Count(r => IsSameTime(r, one)) == 1) moves.Add((row.Id, one.Id));
                }
            }
            claimed.UnionWith(fits);
        }
        if (moves.Count == 0) return;
        var renames = moves.Where(m => m.TargetId < 0).DistinctBy(m => m.TargetId).ToDictionary(m => m.TargetId, m => m.Id);
        await mediaRepo.MoveAsync([.. renames.Select(m => (m.Value, held[-1 - m.Key]))],
            [.. moves.Where(m => !renames.ContainsValue(m.Id)).Select(m => (m.Id, renames.GetValueOrDefault(m.TargetId, m.TargetId)))]);
        held.RemoveAll(h => renames.ContainsKey(h.Id));
        logger.LogInformation("{Count} files have another name or folder; their data went with them", moves.Count);
    }

    /// <summary>
    /// Two gone videos can fit one new file. Then the one with its time gives its data to it, or copies of one file,
    /// which have one time among them; otherwise none does.
    /// </summary>
    /// <returns>The files that more than one row claimed.</returns>
    internal static HashSet<int> DropContested(List<(int Id, int TargetId)> moves, IReadOnlyDictionary<int, MediaItem> files)
    {
        var contested = moves.Where(m => !files[m.Id].IsScript).GroupBy(m => m.TargetId).Where(g => g.Count() > 1).ToList();
        foreach (var claim in contested)
        {
            var rows = claim.Select(m => files[m.Id]).ToList();
            var fits = rows.Where(r => IsSameTime(r, files[claim.Key])).ToList();
            if (fits.Count == 0 && rows.All(r => IsSameTime(r, rows[0]))) fits = rows;
            moves.RemoveAll(m => m.TargetId == claim.Key && !fits.Contains(files[m.Id]));
        }
        return contested.Select(g => g.Key).ToHashSet();
    }

    /// <summary>The file of this row is at its path: the same size and time, so no other file with its name.</summary>
    public static bool IsStillThere(MediaItem row)
    {
        var file = new FileInfo(row.FullPath);
        return file.Exists && file.Length == row.FileSize
            && IsSameTime(row, new MediaItem { FullPath = row.FullPath, Filename = row.Filename, Extension = row.Extension, ModifiedAt = file.LastWriteTimeUtc });
    }

    /// <summary>Some drives keep the time of a file in steps of two seconds.</summary>
    public static bool IsSameTime(MediaItem a, MediaItem b) => a.ModifiedAt is { } x && b.ModifiedAt is { } y
        && (x.ToUniversalTime() - y.ToUniversalTime()).Duration() <= TimeSpan.FromSeconds(2);

    /// <summary>
    /// The letter of a drive goes to another one, for example the card of a camera. Nothing of the library is on that one:
    /// no video, no folder and no file of the same size.
    /// </summary>
    private async Task<bool> IsAnotherDriveAsync(LibraryRoot root, List<(string Path, string Extension)> files)
    {
        var folder = FolderKey(root.Path);
        var isDrive = FolderKey(fileSystem.Path.GetPathRoot(root.Path) ?? "") == folder && !folder.StartsWith(@"\\", StringComparison.Ordinal) && folder != ""
            || (OperatingSystem.IsMacOS() && fileSystem.Path.GetDirectoryName(folder) == "/Volumes");
        if (!isDrive || await mediaRepo.GetByLibraryRootAsync(root.Id) is not { Count: > 0 } rows) return false;
        var found = files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (rows.Any(r => found.Contains(r.FullPath))
            || rows.Select(r => fileSystem.Path.GetDirectoryName(r.FullPath) ?? "").Distinct()
                .Any(d => d != "" && FolderKey(d) != folder && fileSystem.Directory.Exists(d))) return false;
        var sizes = rows.Select(r => (r.Extension.ToLowerInvariant(), r.FileSize)).ToHashSet();
        return !files.Any(f => SizeOf(f.Path) is { } size && sizes.Contains((f.Extension, size)));
    }

    /// <summary>
    /// A drive can be connected in a folder below the library folder, itself or through a link. When it is gone, an empty
    /// folder or a link to nothing is left. When somebody deleted the files, the folder that held them changed after
    /// the last scan.
    /// </summary>
    internal static bool IsOnAGoneDrive(IFileSystem fileSystem, string? folder, LibraryRoot root, Func<string, bool> isInUse)
    {
        try
        {
            while (folder != null && IsBelow(folder, root.Path))
            {
                if (fileSystem.Directory.Exists(folder))
                {
                    if (isInUse(folder)) return false;
                    if (root.LastScan is not { } scan) return true;
                    // A link has a time of its own, that does not change with the files behind it.
                    var changed = (fileSystem.Directory.ResolveLinkTarget(folder, true) ?? fileSystem.DirectoryInfo.New(folder)).LastWriteTimeUtc;
                    // A share whose clock is behind can so leave a deleted video in the list, for Fix Missing. With a margin
                    // the videos of a drive that was connected just before the last scan would lose their data.
                    return changed <= scan.ToUniversalTime();
                }
                if (fileSystem.DirectoryInfo.New(folder).LinkTarget != null) return true;
                folder = fileSystem.Path.GetDirectoryName(folder);
            }
            return false; // the library folder is there
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>The full path without a separator at the end, except for a whole drive.</summary>
    public static string FolderPath(string path)
    {
        // An export of another system can name a folder that is no full path here: it stays as it is.
        if (!Path.IsPathFullyQualified(path)) return path;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // Windows keeps the one after \\server\share, and then the same share could be added twice.
        return path.StartsWith(@"\\", StringComparison.Ordinal) && path.Length > 2 && path[2] is not ('?' or '.') ? path.TrimEnd('\\') : path;
    }

    /// <summary>False when it is gone or empty: the folder of a drive that is not mounted can stay behind, empty.</summary>
    public static bool HoldsFiles(string folder)
    {
        try { return Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>What the system leaves in an empty folder, such as .DS_Store. On a share they can have lost their attributes.</summary>
    internal static bool IsSystemFile(IFileSystem fileSystem, string path)
    {
        var name = fileSystem.Path.GetFileName(path);
        if (name.StartsWith('.') || name.ToLowerInvariant() is "desktop.ini" or "thumbs.db") return true;
        try
        {
            var attributes = fileSystem.File.GetAttributes(path);
            return (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; } // also a link to nothing
    }

    /// <summary>
    /// The recycle bin holds deleted videos, a NAS its own previews, and macOS puts a "._Clip.mp4" beside every "Clip.mp4"
    /// on a drive that is not its own: none of them can be played.
    /// </summary>
    private static bool IsOfTheSystem(string path) => path.Split('/', '\\') is var parts
        && (parts[^1].StartsWith("._", StringComparison.Ordinal) || parts.Any(SystemFolders.Contains));

    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
        { "$RECYCLE.BIN", "System Volume Information", ".Trashes", ".Trash", "#recycle", "@Recycle", "@eaDir", ".Spotlight-V100", ".fseventsd" };

    /// <summary>True when a file of the user is in the folder or below it, and when it cannot be read.</summary>
    internal static bool HoldsUserFiles(IFileSystem fileSystem, string folder)
    {
        try
        {
            return fileSystem.Directory.EnumerateFiles(folder, "*", AllFiles).Any(f => !IsSystemFile(fileSystem, f))
                || fileSystem.Directory.EnumerateDirectories(folder, "*", AllFiles)
                    .Any(d => !IsOfTheSystem(fileSystem.Path.GetFileName(d))
                        && (fileSystem.DirectoryInfo.New(d).LinkTarget != null ? fileSystem.Directory.Exists(d) : HoldsUserFiles(fileSystem, d)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static readonly EnumerationOptions AllFiles = new() { IgnoreInaccessible = false, RecurseSubdirectories = false, AttributesToSkip = 0 };

    internal static bool IsBelow(string path, string folder)
    {
        folder = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return path.Length > folder.Length && path.StartsWith(folder, PathComparison)
            && (path[folder.Length] == Path.DirectorySeparatorChar || path[folder.Length] == Path.AltDirectorySeparatorChar);
    }

    private string FolderKey(string path) => fileSystem.Path.GetFullPath(path)
        .TrimEnd(fileSystem.Path.DirectorySeparatorChar, fileSystem.Path.AltDirectorySeparatorChar);

    private (List<(string Path, string Extension)> Files, List<string> UnreadableDirs, List<(string Dir, string ReadAs)> RepeatedDirs,
        HashSet<string> InUse) EnumerateMediaFiles(string rootPath, HashSet<string> otherRoots, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            AttributesToSkip = 0
        };
        var files = new List<(string Path, string Extension)>();
        var unreadableDirs = new List<string>();
        var repeatedDirs = new List<(string Dir, string ReadAs)>();
        // Real = where the folder is once links are followed. Each real folder is read once, so link cycles end.
        var visited = new Dictionary<string, string>(PathComparer);
        var folders = new Stack<(string Dir, string Real)>();
        var links = new Queue<(string Dir, string Real)>(); // read last, so files keep their real path
        // Folders with a file of the user in them or below them. The others can belong to a drive that is gone.
        var inUse = new HashSet<string>(PathComparer);
        void IsInUse(string? folder)
        {
            while (folder != null && inUse.Add(FolderKey(folder)) && FolderKey(folder) != FolderKey(rootPath))
                folder = fileSystem.Path.GetDirectoryName(folder);
        }

        folders.Push((rootPath, LinkTarget(rootPath, out var rootTarget) ? rootTarget ?? rootPath : rootPath));

        while (folders.Count > 0 || links.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, real) = folders.Count > 0 ? folders.Pop() : links.Dequeue();
            if (!visited.TryAdd(FolderKey(real), dir))
            {
                repeatedDirs.Add((dir, visited[FolderKey(real)]));
                IsInUse(dir);
                continue;
            }
            try
            {
                var hasFile = false;
                foreach (var f in fileSystem.Directory.EnumerateFiles(dir, "*", options))
                {
                    if (IsOfTheSystem(fileSystem.Path.GetFileName(f))) continue;
                    var ext = fileSystem.Path.GetExtension(f).ToLowerInvariant();
                    if (IsVideoFile(ext) || IsScriptFile(ext))
                        files.Add((f, ext));
                    else if (hasFile || IsSystemFile(fileSystem, f))
                        continue;
                    hasFile = true;
                }
                if (hasFile) IsInUse(dir);

                foreach (var info in fileSystem.DirectoryInfo.New(dir).EnumerateDirectories("*", options))
                {
                    if (IsOfTheSystem(info.Name)) continue;
                    var sub = fileSystem.Path.Combine(dir, info.Name);
                    var subReal = fileSystem.Path.Combine(real, fileSystem.Path.GetFileName(sub));
                    // Null for normal folders, also for cloud folders and other reparse points that are no link.
                    string? target = null;
                    // Listing the folder already told which ones can be a link: no extra question to a network share.
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && !LinkTarget(subReal, out target))
                    {
                        unreadableDirs.Add(sub); // only this folder: the ones beside it are read as usual
                        continue;
                    }

                    if (otherRoots.Contains(FolderKey(sub)))
                    {
                        visited.TryAdd(FolderKey(target ?? subReal), sub);
                        // Empty: the drive of that library folder can be gone, and rows of this one can still be in it.
                        if (HoldsUserFiles(fileSystem, sub)) IsInUse(sub);
                    }
                    else if (target == null)
                        folders.Push((sub, subReal));
                    else
                        links.Enqueue((sub, target));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (dir == rootPath)
                    throw;
                logger.LogWarning(ex, "Skipping unreadable folder: {Dir}", dir);
                unreadableDirs.Add(dir);
            }
        }

        return (files, unreadableDirs, repeatedDirs, inUse);
    }

    private bool HasTimeOf(string path, MediaItem row)
    {
        try { return IsSameTime(row, new MediaItem { FullPath = path, Filename = "", Extension = "", ModifiedAt = fileSystem.FileInfo.New(path).LastWriteTimeUtc }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Null when the file is gone or cannot be read: that must not end the scan.</summary>
    private long? SizeOf(string path)
    {
        try { return fileSystem.FileInfo.New(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>False for a folder of the system, such as "System Volume Information", which nobody can read.</summary>
    private bool IsForUsers(string dir)
    {
        try
        {
            var attributes = fileSystem.DirectoryInfo.New(dir).Attributes;
            return (int)attributes == -1 // gone meanwhile, for example with its network share
                || (attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>False when it is a link that cannot be followed, for example one that the network share does not allow.</summary>
    private bool LinkTarget(string dir, out string? target)
    {
        target = null;
        // Windows gives an error for a whole drive or share, and those are no links.
        if (FolderKey(dir) == FolderKey(fileSystem.Path.GetPathRoot(dir) ?? "/")) return true;
        try
        {
            target = fileSystem.Directory.ResolveLinkTarget(dir, true)?.FullName;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            logger.LogWarning(ex, "Cannot follow the link {Dir}", dir);
            return false;
        }
    }

    private bool IsUnderAnyDirectory(string filePath, List<string> dirs)
    {
        var sep = fileSystem.Path.DirectorySeparatorChar;
        var altSep = fileSystem.Path.AltDirectorySeparatorChar;
        foreach (var dir in dirs)
        {
            var normalizedDir = dir.TrimEnd(sep, altSep);
            if (filePath.StartsWith(normalizedDir + sep, PathComparison)
                || filePath.StartsWith(normalizedDir + altSep, PathComparison))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsVideoFile(string extension) =>
        VideoExtensions.Contains(extension.ToLowerInvariant());

    public static bool IsScriptFile(string extension) =>
        ScriptExtensions.Contains(extension.ToLowerInvariant());
}
