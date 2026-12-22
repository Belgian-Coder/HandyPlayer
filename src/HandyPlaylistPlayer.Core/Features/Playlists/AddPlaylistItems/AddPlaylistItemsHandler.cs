using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;

namespace HandyPlaylistPlayer.Core.Features.Playlists.AddPlaylistItems;

public class AddPlaylistItemsHandler(IPlaylistRepository repo, IMediaFileRepository media) : ICommandHandler<AddPlaylistItemsCommand, int>
{
    public async Task<int> HandleAsync(AddPlaylistItemsCommand command, CancellationToken ct = default)
    {
        // A video can have left the library while it was still in the queue; one unknown id would undo the whole batch.
        var known = (await media.GetByIdsAsync(command.MediaFileIds.Distinct())).Select(m => m.Id).ToHashSet();
        await repo.AddItemsBatchAsync(command.PlaylistId, command.MediaFileIds.Where(known.Contains).ToList());
        return command.MediaFileIds.Count(id => !known.Contains(id));
    }
}
