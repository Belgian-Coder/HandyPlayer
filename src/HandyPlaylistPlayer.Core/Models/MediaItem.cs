namespace HandyPlaylistPlayer.Core.Models;

public class MediaItem
{
    public int Id { get; set; }
    public int LibraryRootId { get; set; }
    public string FullPath { get; set; } = string.Empty;
    public string Filename { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public long? FileSize { get; set; }
    public DateTime? ModifiedAt { get; set; }
    public long? DurationMs { get; set; }
    public bool IsScript { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? WatchedAt { get; set; }
    public long? LastPositionMs { get; set; }
    public string? FileHash { get; set; }
    /// <summary>A scan did not find the file, and the row carries data of the user, so it stays.</summary>
    public DateTime? MissingSince { get; set; }

    /// <summary>Stands behind the path of a missing row whose path another file has now: a path is in the library once.</summary>
    public const char ParkedMark = '\u001F';
    /// <summary>Where the file is, or was.</summary>
    public string ShownPath => FullPath.Split(ParkedMark)[0];
    /// <summary>The file at the old path of this row is another one.</summary>
    public bool IsReplacedBy(MediaItem file) => FullPath != ShownPath && string.Equals(file.FullPath, ShownPath,
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
