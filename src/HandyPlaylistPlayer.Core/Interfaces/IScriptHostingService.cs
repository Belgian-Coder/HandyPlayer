namespace HandyPlaylistPlayer.Core.Interfaces;

public interface IScriptHostingService
{
    /// <param name="fresh">Upload again, also when an address for this script was saved before.</param>
    Task<(string Url, string Sha256)> UploadScriptAsync(string filePath, bool fresh = false, CancellationToken ct = default);
    Task<string?> GetCachedUrlAsync(string sha256, CancellationToken ct = default);
}
