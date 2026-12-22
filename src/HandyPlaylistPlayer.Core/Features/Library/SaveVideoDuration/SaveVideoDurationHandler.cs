using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;

namespace HandyPlaylistPlayer.Core.Features.Library.SaveVideoDuration;

public class SaveVideoDurationHandler(IMediaFileRepository mediaRepo) : ICommandHandler<SaveVideoDurationCommand, Unit>
{
    public async Task<Unit> HandleAsync(SaveVideoDurationCommand command, CancellationToken ct = default)
    {
        await mediaRepo.SaveDurationAsync(command.VideoId, command.FileSize, command.DurationMs);
        return Unit.Value;
    }
}
