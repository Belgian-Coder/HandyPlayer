using HandyPlaylistPlayer.Core.Dispatching;

namespace HandyPlaylistPlayer.Core.Features.Playlists.AddPlaylistItems;

/// <summary>Returns how many of the videos were left out because they are not in the library.</summary>
public record AddPlaylistItemsCommand(int PlaylistId, IReadOnlyList<int> MediaFileIds) : ICommand<int>;
