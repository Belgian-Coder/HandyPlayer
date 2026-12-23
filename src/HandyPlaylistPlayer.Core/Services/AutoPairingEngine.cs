using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Core.Services;

public partial class AutoPairingEngine(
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

            // Pairs with these stay stored, but count for nothing until the file is back.
            var missing = (await mediaRepo.GetAllAsync() ?? []).Where(m => m.MissingSince != null).Select(m => m.Id).ToHashSet();
            var videos = await mediaRepo.GetAllVideosAsync();
            var scripts = await mediaRepo.GetAllScriptsAsync();

            var newPairings = new List<Pairing>();
            var scriptIndex = new ScriptIndex(normalizer, scripts);
            var videoNames = videos.SelectMany(v => new[] { v.Filename, v.Filename + v.Extension }
                .Select(name => (Path.GetDirectoryName(v.FullPath) ?? "", name))).ToHashSet(DirectoryNameComparer.Instance);

            var videosNamed = new Lazy<Dictionary<string, int>>(() => videos
                .CountBy(v => normalizer.Normalize(v.Filename + v.Extension)).ToDictionary(StringComparer.Ordinal));

            var videoByName = new Lazy<Dictionary<(string, string), MediaItem>>(() => videos
                .DistinctBy(v => (Path.GetDirectoryName(v.FullPath) ?? "", v.Filename), DirectoryNameComparer.Instance)
                .ToDictionary(v => (Path.GetDirectoryName(v.FullPath) ?? "", v.Filename), DirectoryNameComparer.Instance));

            foreach (var video in videos)
            {
                ct.ThrowIfCancellationRequested();

                if (existingPairings.TryGetValue(video.Id, out var existing) && existing.IsManual && !missing.Contains(existing.ScriptFileId))
                    continue;

                var match = FindBestScriptMatch(video, scriptIndex, videoNames, videosNamed);
                if (match is { } found && IsScriptOfALongerOrShorterTwin(video, found.Script, videoByName)) match = null;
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
                // A pair with an offset that the user saved stays when no rule finds it (any more): else the offset is lost.
                else if (existing is { IsManual: false, OffsetMs: not 0 })
                {
                    newPairings.Add(existing);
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

    /// <summary>
    /// "Clip (2)" and the script of "Clip" beside it, of another size and another length: two videos whose name says
    /// little, and the script would move the device to the wrong one. The length is known once a video was played.
    /// </summary>
    private static bool IsScriptOfALongerOrShorterTwin(MediaItem video, MediaItem script, Lazy<Dictionary<(string, string), MediaItem>> videoByName) =>
        NumberOf(video.Filename) != null && NumberOf(script.Filename) == null && video.DurationMs is { } own
        && videoByName.Value.TryGetValue((Path.GetDirectoryName(video.FullPath) ?? "",
            // "Clip.mp4.funscript" is the script of "Clip"
            LibraryIndexer.IsVideoFile(Path.GetExtension(script.Filename)) ? Path.GetFileNameWithoutExtension(script.Filename) : script.Filename),
            out var twin)
        && twin.FileSize != video.FileSize && twin.DurationMs is { } length && Math.Abs(length - own) > 2000;

    public async Task<MediaItem?> FindScriptForVideoAsync(int videoFileId, CancellationToken ct = default)
    {
        var pairing = await pairingRepo.GetForVideoAsync(videoFileId);
        if (pairing == null) return null;

        return await mediaRepo.GetByIdAsync(pairing.ScriptFileId);
    }

    [GeneratedRegex(@"[(\[](?:part\s*)?(\d{1,3})[)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberInBrackets();

    private static string? NumberOf(string name) =>
        NumberInBrackets().Match(name) is { Success: true } match ? match.Groups[1].Value.TrimStart('0') : null;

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

        // Scripts by file name, wherever they are
        private readonly ILookup<string, MediaItem> _anyFolder;

        // The other rules are built lazily (only needed when some video has no exact match)
        private Dictionary<(string Dir, string Name), List<MediaItem>>? _normalizedSameFolder;
        private Dictionary<string, List<MediaItem>>? _normalizedAny;

        public ScriptIndex(IFilenameNormalizer normalizer, List<MediaItem> scripts)
        {
            _normalizer = normalizer;
            _scripts = scripts;
            _anyFolder = scripts.ToLookup(s => TextMatch.OneSpelling(s.Filename), StringComparer.OrdinalIgnoreCase);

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

        /// <summary>The script with the name of the video in another folder, unless there are more of them, such as "01".</summary>
        public MediaItem? FindSameNameAnywhere(MediaItem video)
        {
            var found = _anyFolder[TextMatch.OneSpelling(video.Filename)].Concat(_anyFolder[TextMatch.OneSpelling(video.Filename + video.Extension)]).Take(2).ToList();
            return found.Count == 1 ? found[0] : null;
        }

        public bool HasOnlyOne(string normalized)
        {
            if (_normalizedAny == null)
                BuildNormalizedIndexes();
            return _normalizedAny!.GetValueOrDefault(normalized)?.Count == 1;
        }

        public MediaItem? FindNormalizedSameFolder(string videoDir, string normalizedVideo, string videoFilename)
        {
            if (_normalizedSameFolder == null)
                BuildNormalizedIndexes();
            return First(_normalizedSameFolder!.GetValueOrDefault((videoDir, normalizedVideo)), videoFilename);
        }

        public MediaItem? FindNormalizedAnywhere(string normalizedVideo, string videoFilename)
        {
            if (_normalizedAny == null)
                BuildNormalizedIndexes();
            return First(_normalizedAny!.GetValueOrDefault(normalizedVideo), videoFilename);
        }

        /// <summary>"Scene (1)" and "Scene (2)" are both "scene" without what is between brackets, but not the same video.</summary>
        private static MediaItem? First(List<MediaItem>? scripts, string videoFilename)
        {
            if (scripts == null) return null;
            if (NumberOf(videoFilename) is not { } number) return scripts[0];
            // The one with the number of the video goes before one without a number.
            return scripts.FirstOrDefault(s => NumberOf(s.Filename) == number) ?? scripts.FirstOrDefault(s => NumberOf(s.Filename) == null);
        }

        private void BuildNormalizedIndexes()
        {
            var sameFolder = new Dictionary<(string Dir, string Name), List<MediaItem>>(_scripts.Count, DirectoryNameComparer.Normalized);
            var any = new Dictionary<string, List<MediaItem>>(_scripts.Count, StringComparer.Ordinal);

            foreach (var s in _scripts)
            {
                var normalized = _normalizer.Normalize(
                    // "Video.mp4.funscript" belongs to "Video.mp4"
                    LibraryIndexer.IsVideoFile(Path.GetExtension(s.Filename)) ? s.Filename : s.Filename + s.Extension);
                if (normalized.Length == 0) continue; // a name of only tags matches nothing
                (CollectionsMarshal.GetValueRefOrAddDefault(any, normalized, out _) ??= []).Add(s);

                var dir = Path.GetDirectoryName(s.FullPath);
                if (dir != null)
                    (CollectionsMarshal.GetValueRefOrAddDefault(sameFolder, (dir, normalized), out _) ??= []).Add(s);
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

    private (MediaItem Script, double Confidence)? FindBestScriptMatch(MediaItem video, ScriptIndex scripts, HashSet<(string Dir, string Name)> videoNames,
        Lazy<Dictionary<string, int>> videosNamed)
    {
        var videoDir = Path.GetDirectoryName(video.FullPath) ?? "";

        // Rule 1: Same folder, exact basename
        var exactMatch = scripts.FindExact(videoDir, video.Filename)
            ?? scripts.FindExact(videoDir, video.Filename + video.Extension); // "Video.mp4.funscript"
        if (exactMatch != null)
            return (exactMatch, 1.0);

        // Rule 2: Same folder, normalized basename
        var normalizedVideo = normalizer.Normalize(video.Filename + video.Extension);
        var sameFolderNorm = scripts.FindNormalizedSameFolder(videoDir, normalizedVideo, video.Filename);
        // "Movie.funscript" is for "Movie.mp4" when that is there too, and only then for "Movie.extended.mp4".
        // Nor is "Scene.funscript" for "Scene (2)" when a "Scene (2).funscript" is somewhere else.
        var isOfAnother = sameFolderNorm != null && (videoNames.Contains((videoDir, sameFolderNorm.Filename))
            || NumberOf(video.Filename) != null && NumberOf(sameFolderNorm.Filename) == null);
        if (sameFolderNorm != null && !isOfAnother)
            return (sameFolderNorm, 0.9);

        // A name without a letter, such as "01", says too little for another folder, unless one video and one script in
        // the whole library have it.
        var elsewhere = normalizedVideo.Any(char.IsLetter) || (normalizedVideo.Length == 0
            ? video.Filename.Any(char.IsLetter) // nothing remains of "180" or "360"
            : scripts.HasOnlyOne(normalizedVideo) && videosNamed.Value.GetValueOrDefault(normalizedVideo) == 1);

        // The same name in another folder, for example a folder with all scripts
        if (elsewhere && scripts.FindSameNameAnywhere(video) is { } sameName)
            return (sameName, 0.7);
        // "Scene (2) 720p" has its own "Scene (2)" elsewhere, also when "Scene" lies beside it.
        if (elsewhere && sameFolderNorm != null && NumberOf(sameFolderNorm.Filename) == null && NumberOf(video.Filename) is { } number
            && scripts.FindNormalizedAnywhere(normalizedVideo, video.Filename) is { } numbered && NumberOf(numbered.Filename) == number)
            return (numbered, 0.7);
        if (sameFolderNorm != null)
            return (sameFolderNorm, 0.9);

        // Rule 3: Cross-folder, normalized
        var crossFolder = elsewhere ? scripts.FindNormalizedAnywhere(normalizedVideo, video.Filename) : null;
        if (crossFolder != null)
            return (crossFolder, 0.7);

        return null;
    }
}
