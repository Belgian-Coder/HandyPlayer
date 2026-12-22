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
        // A scan or "Relocate" can have found the file elsewhere since the user saw it: its data must stay.
        if (await mediaRepo.GetByIdAsync(item.Id) is { } now && now.FullPath != item.FullPath)
            throw new InvalidOperationException($"the library found it at {now.FullPath}");
        if (await mediaRepo.FindMovedAsync(item) is { } moved)
        {
            await mediaRepo.MergeIntoAsync(item.Id, moved.Id);
            logger.LogInformation("Removed the old place {Path} from the library; its data is with {NewPath}", item.FullPath, moved.FullPath);
            return Unit.Value;
        }
        if (!item.IsScript)
            await pairingRepo.DeleteForVideoAsync(item.Id);

        await mediaRepo.DeleteByIdAsync(item.Id);
        logger.LogInformation("Removed media entry from library without deleting file: {Path}", item.FullPath);
        return Unit.Value;
    }
}
