using System.IO.Abstractions;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Services;

/// <summary>
/// Files on a drive that is not connected only seem to be gone. The drive can hold a whole library folder, or be connected
/// in a folder below it. Uses the rule of the scan. Asks each folder once; not for the UI thread.
/// </summary>
public sealed class GoneDrives(IEnumerable<LibraryRoot> roots)
{
    private static readonly FileSystem Files = new();
    private readonly Dictionary<int, LibraryRoot> _roots = roots.DistinctBy(r => r.Id).ToDictionary(r => r.Id);
    private readonly Dictionary<int, bool> _isRootGone = [];
    private readonly Dictionary<(int, string), bool> _isFolderGone = [];
    private readonly Dictionary<string, bool> _isInUse = [];

    /// <summary>Only for a file that is not there.</summary>
    public bool Hold(MediaItem file)
    {
        if (!_roots.TryGetValue(file.LibraryRootId, out var root)) return false;
        if (!_isRootGone.TryGetValue(root.Id, out var isRootGone))
            _isRootGone[root.Id] = isRootGone = root.Status == "empty" || !LibraryIndexer.HoldsFiles(root.Path); // empty: only a file of the system is left
        if (isRootGone) return true;
        var folder = Path.GetDirectoryName(file.FullPath) ?? "";
        if (!_isFolderGone.TryGetValue((root.Id, folder), out var isGone))
            _isFolderGone[(root.Id, folder)] = isGone = LibraryIndexer.IsOnAGoneDrive(Files, folder, root, IsInUse);
        return isGone;
    }

    private bool IsInUse(string folder)
    {
        if (!_isInUse.TryGetValue(folder, out var isInUse)) _isInUse[folder] = isInUse = LibraryIndexer.HoldsUserFiles(Files, folder);
        return isInUse;
    }
}
