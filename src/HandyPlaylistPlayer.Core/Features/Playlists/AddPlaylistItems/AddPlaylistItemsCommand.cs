using HandyPlaylistPlayer.Core.Dispatching;

namespace HandyPlaylistPlayer.Core.Features.Playlists.AddPlaylistItems;

public record AddPlaylistItemsCommand(int PlaylistId, IReadOnlyList<int> MediaFileIds) : ICommand;
