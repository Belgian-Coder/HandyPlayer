using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Features.Library.AddLibraryRoot;

public class AddLibraryRootHandler(ILibraryRootRepository repo, LibraryWatcher watcher) : ICommandHandler<AddLibraryRootCommand, int>
{
    public async Task<int> HandleAsync(AddLibraryRootCommand command, CancellationToken ct = default)
    {
        var path = LibraryIndexer.FolderPath(command.Path);
        // The same folder in another spelling would give every video twice.
        if ((await repo.GetAllAsync()).Find(r => LibraryIndexer.PathComparer.Equals(LibraryIndexer.FolderPath(r.Path), path)) is { } same)
            return same.Id;
        var id = await repo.AddAsync(path);
        await Task.Run(watcher.StartAsync, CancellationToken.None);
        return id;
    }
}
