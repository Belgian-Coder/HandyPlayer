using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Features.Library.AddLibraryRoot;

public class AddLibraryRootHandler(ILibraryRootRepository repo, LibraryWatcher watcher) : ICommandHandler<AddLibraryRootCommand, int>
{
    public async Task<int> HandleAsync(AddLibraryRootCommand command, CancellationToken ct = default)
    {
        var id = await repo.AddAsync(command.Path);
        await Task.Run(watcher.StartAsync, CancellationToken.None);
        return id;
    }
}
