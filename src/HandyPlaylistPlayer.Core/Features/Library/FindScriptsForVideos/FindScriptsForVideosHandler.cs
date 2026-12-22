using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;

public class FindScriptsForVideosHandler(IPairingRepository pairings, IMediaFileRepository media)
    : IQueryHandler<FindScriptsForVideosQuery, IReadOnlyDictionary<int, MediaItem>>
{
    public async Task<IReadOnlyDictionary<int, MediaItem>> HandleAsync(FindScriptsForVideosQuery query, CancellationToken ct = default)
    {
        var all = await pairings.GetAllPairingsAsync();
        var scriptIds = new Dictionary<int, int>();
        foreach (var id in query.VideoFileIds)
            if (all.TryGetValue(id, out var pairing)) scriptIds[id] = pairing.ScriptFileId;

        var scripts = (await media.GetByIdsAsync(scriptIds.Values.Distinct())).ToDictionary(s => s.Id);
        return scriptIds.Where(p => scripts.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => scripts[p.Value]);
    }
}
