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

        await ScanSingleRootAsync(root, roots, progress, ct);
    }

    public async Task ScanAllAsync(IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        var roots = await rootRepo.GetAllAsync();
        var enabledRoots = roots.Where(r => r.IsEnabled).ToList();

        if (enabledRoots.Count <= 1)
        {
            foreach (var root in enabledRoots)
            {
                ct.ThrowIfCancellationRequested();
                await ScanSingleRootAsync(root, roots, progress, ct);
            }
            return;
        }

        // Parallel scan: up to 4 roots concurrently. File I/O runs in parallel but
        // DB writes are serialized via SQLite's built-in locking.
        logger.LogInformation("Parallel scanning {Count} library roots", enabledRoots.Count);
        await Parallel.ForEachAsync(enabledRoots,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (root, token) => await ScanSingleRootAsync(root, roots, progress, token));
    }

    private async Task ScanSingleRootAsync(
        LibraryRoot root, List<LibraryRoot> roots, IProgress<ScanProgress>? progress, CancellationToken ct)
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
                return;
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
                return;
            }

            int totalFiles = mediaFiles.Count;

            // A drive or share that is not mounted leaves an empty folder. Without this check the scan would remove
            // every video of it, with its pairings, playlist entries, history and saved positions.
            if (inUse.Count == 0 && unreadableDirs.Count == 0
                && await mediaRepo.GetByLibraryRootAsync(root.Id) is { Count: > 0 })
            {
                await rootRepo.UpdateStatusAsync(root.Id, "empty");
                logger.LogWarning("Library root is empty, its videos stay in the library: {Path}", root.Path);
                return;
            }

            await RenameCaseChangesAsync(root.Id, mediaFiles.Select(f => f.Path).ToList());

            var errorFiles = new List<string>();
            const int batchSize = 50;
            var batch = new List<MediaItem>(batchSize);

            foreach (var (filePath, ext) in mediaFiles)
            {
                ct.ThrowIfCancellationRequested();

                // Always keep the path so files that error aren't deleted from DB
                discoveredPaths.Add(filePath);

                try
                {
                    var fileInfo = fileSystem.FileInfo.New(filePath);
                    batch.Add(new MediaItem
                    {
                        LibraryRootId = root.Id,
                        FullPath = filePath,
                        Filename = fileSystem.Path.GetFileNameWithoutExtension(filePath),
                        Extension = ext,
                        FileSize = fileInfo.Length,
                        ModifiedAt = fileInfo.LastWriteTimeUtc,
                        IsScript = IsScriptFile(ext)
                    });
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
            progress?.Report(new ScanProgress(totalFiles, processedCount + errorCount, errorCount, null, errorFiles));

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

            var isPartGone = await KeepDataOfOtherRowsAsync(root, discoveredPaths, repeatedDirs, inUse, ct);

            await mediaRepo.DeleteByRootAsync(root.Id, discoveredPaths);

            await rootRepo.UpdateStatusAsync(root.Id, isPartGone || unreadableDirs.Any(IsForUsers) ? "partial" : "online", started);
            logger.LogInformation("Scan complete for {Path}: {Count} files, {Errors} errors, {SkippedDirs} unreadable folders",
                root.Path, processedCount, errorCount, unreadableDirs.Count);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Scan cancelled for {Path}", root.Path);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Scan failed for {Path}", root.Path);
            await rootRepo.UpdateStatusAsync(root.Id, "error");
        }
    }

    /// <summary>
    /// A file whose name only changed in upper or lower case keeps its row, and with it its pairing and history.
    /// </summary>
    private async Task RenameCaseChangesAsync(int rootId, List<string> foundPaths)
    {
        var rows = await mediaRepo.GetAllAsync();
        var known = rows.Select(r => r.FullPath).ToHashSet(StringComparer.Ordinal);
        var found = foundPaths.ToHashSet(StringComparer.Ordinal);
        var foundAnyCase = foundPaths.ToLookup(p => p, StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            // On Linux two library folders can differ only in case, so only this folder's own rows count there.
            if (row.LibraryRootId != rootId && OperatingSystem.IsLinux()) continue;
            if (found.Contains(row.FullPath)) continue;

            var newPath = foundAnyCase[row.FullPath].FirstOrDefault(p => !known.Contains(p));
            if (newPath == null) continue;
            // On Linux "clip.mp4" and "Clip.mp4" are two files: only the same size makes it a renamed one.
            if (OperatingSystem.IsLinux() && (SizeOf(newPath) is not { } size || row.FileSize != size)) continue;

            await mediaRepo.RenamePathAsync(row.Id, newPath, rootId);
            known.Add(newPath);
        }
    }

    /// <summary>
    /// Rows of files that this scan did not find under their path, but that are still there: the same file with other
    /// capitals or through a link. Their data goes to the row of the file; without such a row they stay.
    /// Rows of a drive that is gone stay too: then it returns true.
    /// </summary>
    private async Task<bool> KeepDataOfOtherRowsAsync(LibraryRoot root, HashSet<string> found,
        List<(string Dir, string ReadAs)> repeatedDirs, HashSet<string> inUse, CancellationToken ct)
    {
        var others = (await mediaRepo.GetByLibraryRootAsync(root.Id)).Where(r => !found.Contains(r.FullPath))
            .OrderByDescending(r => r.IsScript).ToList(); // scripts first, so a video finds the script it was paired with
        if (others.Count == 0) return false;

        var foundAnyCase = found.ToLookup(p => p, PathComparer);
        Dictionary<string, int>? ids = null;
        var gone = new Dictionary<string, bool>();
        ILookup<string, DateTime>? added = null; // when the videos of each folder came into the library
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
                ids ??= (await mediaRepo.GetAllAsync()).ToDictionary(m => m.FullPath, m => m.Id);
                if (ids.TryGetValue(samePath, out var id)) await mediaRepo.MergeIntoAsync(row.Id, id);
                else found.Add(row.FullPath); // the file could not be read this time, so this row is all there is
            }
            else if (FolderExists(row.FullPath) && fileSystem.File.Exists(row.FullPath))
                found.Add(row.FullPath); // in another library folder: the scan of that folder takes it over
            else
            {
                var folder = fileSystem.Path.GetDirectoryName(row.FullPath) ?? "";
                if (!gone.TryGetValue(folder, out var isGone))
                {
                    added ??= others.ToLookup(o => fileSystem.Path.GetDirectoryName(o.FullPath) ?? "", o => o.CreatedAt);
                    gone[folder] = isGone = IsOnAGoneDrive(folder, root, inUse, added[folder].Max());
                }
                if (isGone) found.Add(row.FullPath);
            }
        }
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
    /// A drive can be connected in a folder below the library folder, itself or through a link. When it is gone, an empty
    /// folder or a link to nothing is left. When somebody deleted the files, the folder that held them changed after
    /// the last scan.
    /// </summary>
    private bool IsOnAGoneDrive(string? folder, LibraryRoot root, HashSet<string> inUse, DateTime lastAdded)
    {
        try
        {
            while (folder != null && IsUnderAnyDirectory(folder, [root.Path]))
            {
                if (fileSystem.Directory.Exists(folder))
                {
                    if (inUse.Contains(FolderKey(folder))) return false;
                    if (root.LastScan is not { } scan) return true;
                    // A link has a time of its own, that does not change with the files behind it.
                    var changed = (fileSystem.Directory.ResolveLinkTarget(folder, true) ?? fileSystem.DirectoryInfo.New(folder)).LastWriteTimeUtc;
                    // The clock of a share can be some minutes behind. A folder that was made for a drive just before the
                    // last scan is older than its videos.
                    return changed <= scan.ToUniversalTime() - ClockDifference || changed <= lastAdded;
                }
                if (fileSystem.DirectoryInfo.New(folder).LinkTarget != null) return true;
                folder = fileSystem.Path.GetDirectoryName(folder);
            }
            return false; // the library folder is there
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static readonly TimeSpan ClockDifference = TimeSpan.FromMinutes(5);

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
    private bool IsSystemFile(string path)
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
                    var ext = fileSystem.Path.GetExtension(f).ToLowerInvariant();
                    if (IsVideoFile(ext) || IsScriptFile(ext))
                        files.Add((f, ext));
                    else if (hasFile || IsSystemFile(f))
                        continue;
                    hasFile = true;
                }
                if (hasFile) IsInUse(dir);

                foreach (var info in fileSystem.DirectoryInfo.New(dir).EnumerateDirectories("*", options))
                {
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
                        IsInUse(sub);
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
