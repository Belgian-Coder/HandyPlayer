using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Core.Services;

public class AutoPairingEngine(
    IFilenameNormalizer normalizer,
    IMediaFileRepository mediaRepo,
    IPairingRepository pairingRepo,
    ILogger<AutoPairingEngine> logger) : IAutoPairingEngine
{
    private readonly SemaphoreSlim _runLock = new(1, 1);

    public async Task RunPairingAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _runLock.WaitAsync(ct);
        try
        {
            logger.LogInformation("Running auto-pairing...");
            ct.ThrowIfCancellationRequested();

            // Batch fetch all existing pairings once (was N+1: one query per video).
            // Snapshot user-saved offsets on auto pairings so the same (video, script) pair keeps its offset.
            var existingPairings = await pairingRepo.GetAllPairingsAsync();
            var savedOffsets = new Dictionary<(int VideoFileId, int ScriptFileId), int>();
            foreach (var pairing in existingPairings.Values)
            {
                if (!pairing.IsManual && pairing.OffsetMs != 0)
                    savedOffsets[(pairing.VideoFileId, pairing.ScriptFileId)] = pairing.OffsetMs;
            }

            var videos = await mediaRepo.GetAllVideosAsync();
            var scripts = await mediaRepo.GetAllScriptsAsync();

            var newPairings = new List<Pairing>();
            var scriptIndex = new ScriptIndex(normalizer, scripts);

            foreach (var video in videos)
            {
                ct.ThrowIfCancellationRequested();

                if (existingPairings.TryGetValue(video.Id, out var existing) && existing.IsManual)
                    continue;

                var match = FindBestScriptMatch(video, scriptIndex);
                if (match.HasValue)
                {
                    savedOffsets.TryGetValue((video.Id, match.Value.Script.Id), out var savedOffset);
                    newPairings.Add(new Pairing
                    {
                        VideoFileId = video.Id,
                        ScriptFileId = match.Value.Script.Id,
                        IsManual = false,
                        Confidence = match.Value.Confidence,
                        OffsetMs = savedOffset
                    });
                }
            }

            ct.ThrowIfCancellationRequested();
            await pairingRepo.ReplaceAutoPairingsAsync(newPairings);

            logger.LogInformation("Auto-pairing complete: {Paired}/{Total} videos paired", newPairings.Count, videos.Count);
        }
        finally
        {
            _runLock.Release();
        }
    }

    public async Task<MediaItem?> FindScriptForVideoAsync(int videoFileId, CancellationToken ct = default)
    {
        var pairing = await pairingRepo.GetForVideoAsync(videoFileId);
        if (pairing == null) return null;

        return await mediaRepo.GetByIdAsync(pairing.ScriptFileId);
    }

    /// <summary>
    /// Matching indexes built once per pairing run. All lookups keep "first script in list order wins",
    /// which is what the previous per-video linear scans (FirstOrDefault) returned.
    /// </summary>
    private sealed class ScriptIndex
    {
        private readonly IFilenameNormalizer _normalizer;
        private readonly List<MediaItem> _scripts;

        // Rule 1: (directory, filename) – both case-insensitive
        private readonly Dictionary<(string Dir, string Name), MediaItem> _exact =
            new(DirectoryNameComparer.Instance);
        // On Linux one folder can have "Clip" and "clip": the same spelling goes first.
        private readonly Dictionary<(string Dir, string Name), MediaItem> _sameSpelling =
            new(DirectoryNameComparer.Normalized);

        // Rule 2/3 are built lazily (only needed when some video has no exact match)
        private Dictionary<(string Dir, string Name), MediaItem>? _normalizedSameFolder;
        private Dictionary<string, MediaItem>? _normalizedAny;
        // Scripts named "Scene 180", under "scene". Null when "Scene 360" is there too: nobody knows which one is meant.
        private readonly Dictionary<(string Dir, string Name), MediaItem?> _withNumberSameFolder = new(DirectoryNameComparer.Normalized);
        private readonly Dictionary<string, MediaItem?> _withNumberAny = new(StringComparer.Ordinal);

        public ScriptIndex(IFilenameNormalizer normalizer, List<MediaItem> scripts)
        {
            _normalizer = normalizer;
            _scripts = scripts;

            foreach (var s in scripts)
            {
                // A script whose path has no directory (null) never matched any video folder before; keep that.
                var dir = Path.GetDirectoryName(s.FullPath);
                if (dir == null) continue;
                _exact.TryAdd((dir, s.Filename), s);
                _sameSpelling.TryAdd((dir, s.Filename), s);
            }
        }

        public MediaItem? FindExact(string videoDir, string videoFilename)
            => _sameSpelling.GetValueOrDefault((videoDir, videoFilename)) ?? _exact.GetValueOrDefault((videoDir, videoFilename));

        public MediaItem? FindNormalizedSameFolder(string videoDir, string normalizedVideo)
        {
            if (_normalizedSameFolder == null)
                BuildNormalizedIndexes();
            return _normalizedSameFolder!.GetValueOrDefault((videoDir, normalizedVideo));
        }

        public MediaItem? FindNormalizedAnywhere(string normalizedVideo)
        {
            if (_normalizedAny == null)
                BuildNormalizedIndexes();
            return _normalizedAny!.GetValueOrDefault(normalizedVideo);
        }

        /// <summary>180 and 360 can be a VR format that only one of the two names has. Two different numbers are two videos.</summary>
        public MediaItem? FindWithOrWithoutNumber(string? videoDir, string normalizedVideo)
        {
            var name = WithoutNumber(normalizedVideo);
            if (name.Length == 0) return null;
            if (name != normalizedVideo)
                return videoDir != null ? FindNormalizedSameFolder(videoDir, name) : FindNormalizedAnywhere(name);
            return videoDir != null ? _withNumberSameFolder.GetValueOrDefault((videoDir, name)) : _withNumberAny.GetValueOrDefault(name);
        }

        private static string WithoutNumber(string name) =>
            name.Contains("180", StringComparison.Ordinal) || name.Contains("360", StringComparison.Ordinal)
                ? string.Join(' ', name.Split(' ').Where(word => word is not ("180" or "360"))) : name;

        private void BuildNormalizedIndexes()
        {
            var sameFolder = new Dictionary<(string Dir, string Name), MediaItem>(_scripts.Count, DirectoryNameComparer.Normalized);
            var any = new Dictionary<string, MediaItem>(_scripts.Count, StringComparer.Ordinal);

            foreach (var s in _scripts)
            {
                var normalized = _normalizer.Normalize(
                    // "Video.mp4.funscript" belongs to "Video.mp4"
                    LibraryIndexer.IsVideoFile(Path.GetExtension(s.Filename)) ? s.Filename : s.Filename + s.Extension);
                if (normalized.Length == 0) continue; // a name of only tags matches nothing
                any.TryAdd(normalized, s);

                var dir = Path.GetDirectoryName(s.FullPath);
                if (dir != null)
                    sameFolder.TryAdd((dir, normalized), s);

                var name = WithoutNumber(normalized);
                if (name == normalized || name.Length == 0) continue;
                // A second script with the same number is no other video.
                if (!_withNumberAny.TryAdd(name, s) && _withNumberAny[name] != any[normalized]) _withNumberAny[name] = null;
                if (dir != null && !_withNumberSameFolder.TryAdd((dir, name), s)
                    && _withNumberSameFolder[(dir, name)] != sameFolder[(dir, normalized)]) _withNumberSameFolder[(dir, name)] = null;
            }

            _normalizedSameFolder = sameFolder;
            _normalizedAny = any;
        }
    }

    /// <summary>Directory compared as the file system does; the name part case-insensitively (exact rule) or ordinally (normalized rules).</summary>
    private sealed class DirectoryNameComparer(StringComparer nameComparer) : IEqualityComparer<(string Dir, string Name)>
    {
        public static readonly DirectoryNameComparer Instance = new(StringComparer.OrdinalIgnoreCase);
        public static readonly DirectoryNameComparer Normalized = new(StringComparer.Ordinal);

        public bool Equals((string Dir, string Name) x, (string Dir, string Name) y) =>
            LibraryIndexer.PathComparer.Equals(x.Dir, y.Dir) && nameComparer.Equals(x.Name, y.Name);

        public int GetHashCode((string Dir, string Name) obj) =>
            HashCode.Combine(LibraryIndexer.PathComparer.GetHashCode(obj.Dir), nameComparer.GetHashCode(obj.Name));
    }

    private (MediaItem Script, double Confidence)? FindBestScriptMatch(MediaItem video, ScriptIndex scripts)
    {
        var videoDir = Path.GetDirectoryName(video.FullPath) ?? "";

        // Rule 1: Same folder, exact basename
        var exactMatch = scripts.FindExact(videoDir, video.Filename)
            ?? scripts.FindExact(videoDir, video.Filename + video.Extension); // "Video.mp4.funscript"
        if (exactMatch != null)
            return (exactMatch, 1.0);

        // Rule 2: Same folder, normalized basename
        var normalizedVideo = normalizer.Normalize(video.Filename + video.Extension);
        var sameFolderNorm = scripts.FindNormalizedSameFolder(videoDir, normalizedVideo);
        if (sameFolderNorm != null)
            return (sameFolderNorm, 0.9);

        if (scripts.FindWithOrWithoutNumber(videoDir, normalizedVideo) is { } sameFolderNumber)
            return (sameFolderNumber, 0.8);

        // Rule 3: Cross-folder, normalized
        var crossFolder = scripts.FindNormalizedAnywhere(normalizedVideo);
        if (crossFolder != null)
            return (crossFolder, 0.7);
        if (scripts.FindWithOrWithoutNumber(null, normalizedVideo) is { } crossFolderNumber)
            return (crossFolderNumber, 0.6);

        return null;
    }
}
