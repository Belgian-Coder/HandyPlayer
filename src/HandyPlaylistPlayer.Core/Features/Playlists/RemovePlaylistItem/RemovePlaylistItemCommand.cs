using HandyPlaylistPlayer.Core.Dispatching;

namespace HandyPlaylistPlayer.Core.Features.Playlists.RemovePlaylistItem;

public record RemovePlaylistItemCommand(int PlaylistId, params IReadOnlyList<int> MediaFileIds) : ICommand;
