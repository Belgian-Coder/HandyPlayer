using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Interfaces;

public interface IPairingRepository
{
    Task<Pairing?> GetForVideoAsync(int videoFileId);
    Task<List<int>> GetVideoIdsForScriptAsync(int scriptFileId);
    Task<HashSet<int>> GetPairedVideoIdsAsync();
    Task<Dictionary<int, Pairing>> GetAllPairingsAsync();
    Task UpsertAsync(int videoFileId, int scriptFileId, bool isManual, double confidence = 1.0);
    Task ReplaceAutoPairingsAsync(IReadOnlyList<Pairing> pairings);
    Task ClearAutoPairingsAsync();
    Task DeleteForVideoAsync(int videoFileId);
    Task UpdateOffsetAsync(int videoFileId, int scriptFileId, int offsetMs);
}
