using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot;

public class RemoveLibraryRootHandler(ILibraryRootRepository repo, LibraryWatcher watcher) : ICommandHandler<RemoveLibraryRootCommand, Unit>
{
    public async Task<Unit> HandleAsync(RemoveLibraryRootCommand command, CancellationToken ct = default)
    {
        await repo.RemoveAsync(command.RootId);
        await Task.Run(watcher.StartAsync, CancellationToken.None);
        return Unit.Value;
    }
}
