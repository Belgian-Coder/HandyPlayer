namespace HandyPlaylistPlayer.Core.Models;

public class LibraryRoot
{
    public int Id { get; set; }
    public string Path { get; set; } = string.Empty;
    public string? Label { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTime? LastScan { get; set; }
    public string Status { get; set; } = "unknown";
    /// <summary>A scan added the new files of this folder, but did not end: the rows of the files that are gone are still there.</summary>
    public bool IsUnfinished { get; set; }

    /// <summary>Stands before the status in the database, and stays there until a scan ends.</summary>
    public const string Unfinished = "unfinished ";
}
