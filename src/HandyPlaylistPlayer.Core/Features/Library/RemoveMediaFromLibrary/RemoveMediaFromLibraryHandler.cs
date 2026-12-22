using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;

public class RemoveMediaFromLibraryHandler(
    IMediaFileRepository mediaRepo,
    IPairingRepository pairingRepo,
    ILogger<RemoveMediaFromLibraryHandler> logger) : ICommandHandler<RemoveMediaFromLibraryCommand, Unit>
{
    public async Task<Unit> HandleAsync(RemoveMediaFromLibraryCommand command, CancellationToken ct = default)
    {
        var item = command.Item;
        if (!item.IsScript)
            await pairingRepo.DeleteForVideoAsync(item.Id);

        await mediaRepo.DeleteByIdAsync(item.Id);
        logger.LogInformation("Removed media entry from library without deleting file: {Path}", item.FullPath);
        return Unit.Value;
    }
}
