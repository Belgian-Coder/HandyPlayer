using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;

namespace HandyPlaylistPlayer.Core.Features.Playlists.AddPlaylistItems;

public class AddPlaylistItemsHandler(IPlaylistRepository repo) : ICommandHandler<AddPlaylistItemsCommand, Unit>
{
    public async Task<Unit> HandleAsync(AddPlaylistItemsCommand command, CancellationToken ct = default)
    {
        await repo.AddItemsBatchAsync(command.PlaylistId, command.MediaFileIds);
        return Unit.Value;
    }
}
