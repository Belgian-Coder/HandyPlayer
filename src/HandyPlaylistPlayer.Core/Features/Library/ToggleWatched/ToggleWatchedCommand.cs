using HandyPlaylistPlayer.Core.Dispatching;

namespace HandyPlaylistPlayer.Core.Features.Library.ToggleWatched;

public record ToggleWatchedCommand(IReadOnlyCollection<int> MediaItemIds, bool IsWatched) : ICommand
{
    public ToggleWatchedCommand(int mediaItemId, bool isWatched) : this([mediaItemId], isWatched) { }
}
