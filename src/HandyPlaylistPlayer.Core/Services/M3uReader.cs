using System.Text;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Services;

/// <summary>Finds the videos of an M3U playlist in the library.</summary>
public static class M3uReader
{
    /// <summary>Older programs write the letters of Windows (1252) and not UTF-8: "é" became a question mark.</summary>
    public static string[] ReadLines(string path)
    {
        try { return File.ReadAllLines(path, new UTF8Encoding(false, throwOnInvalidBytes: true)); }
        catch (DecoderFallbackException) { return File.ReadAllLines(path, CodePagesEncodingProvider.Instance.GetEncoding(1252)!); }
    }

    /// <summary>
    /// Returns the videos in the order of the file. A line matches by path (absolute, relative to
    /// <paramref name="folder"/>, or a file:// address), or else by file name, for a file that moved or came from
    /// another computer. <paramref name="notFound"/> gets the lines that give no video.
    /// </summary>
    public static List<MediaItem> Match(IEnumerable<string> lines, string folder, IEnumerable<MediaItem> library,
        ISet<string>? notFound = null)
    {
        var videos = library.Where(m => !m.IsScript).ToList();
        var byPath = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        var bySpelling = new Dictionary<string, MediaItem>(); // Linux and macOS can hold both Clip.mp4 and clip.mp4
        foreach (var video in videos)
        {
            byPath.TryAdd(TextMatch.OneSpelling(Slashes(video.FullPath)), video);
            bySpelling.TryAdd(Slashes(video.FullPath), video);
        }
        var byName = videos.ToLookup(v => TextMatch.OneSpelling(v.Filename), StringComparer.OrdinalIgnoreCase);

        var result = new List<MediaItem>();
        var added = new HashSet<int>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                // Some programs write "#" and "?" as they are, and an address ends there.
                if (Uri.TryCreate(line.Replace("#", "%23").Replace("?", "%3F"), UriKind.Absolute, out var uri)) line = uri.LocalPath;
            }
            else if (line.Contains("://", StringComparison.Ordinal)) // on the internet, not a video of the library
            {
                notFound?.Add(line);
                continue;
            }
            if (Find(line) is not { } video) notFound?.Add(line);
            else if (added.Add(video.Id)) result.Add(video);
        }
        return result;

        MediaItem? AtPath(string path) => bySpelling.GetValueOrDefault(Slashes(path)) ?? byPath.GetValueOrDefault(TextMatch.OneSpelling(Slashes(path)));

        MediaItem? Find(string path)
        {
            if (AtPath(path) is { } exact) return exact;
            try
            {
                if (AtPath(Path.GetFullPath(Slashes(path), folder)) is { } relative) return relative;
            }
            catch (ArgumentException) { /* not a path on this computer */ }

            IReadOnlyList<string> parts = TextMatch.OneSpelling(Slashes(path)).Split('/');
            var extension = Path.GetExtension(parts[^1]);
            var sameName = byName[Path.GetFileNameWithoutExtension(parts[^1])]
                .Where(v => extension.Length == 0
                    || string.Equals(extension.TrimStart('.'), v.Extension.TrimStart('.'), StringComparison.OrdinalIgnoreCase))
                .ToList();
            // Several folders can hold the same name: take the one with the most folders in common, from the end.
            // When several have as many, any choice would be a guess.
            var best = sameName.GroupBy(FoldersInCommon).MaxBy(g => g.Key)?.Take(2).ToList();
            return best is [var only] ? only : null;

            int FoldersInCommon(MediaItem v) => parts.Reverse().Skip(1).Zip(TextMatch.OneSpelling(Slashes(v.FullPath)).Split('/').Reverse().Skip(1))
                .TakeWhile(p => string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase)).Count();
        }
    }

    private static string Slashes(string path) => path.Replace('\\', '/');
}
