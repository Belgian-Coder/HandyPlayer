using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;

/// <summary>The scripts of many videos at once, by video id. Videos without a script are left out.</summary>
public record FindScriptsForVideosQuery(IReadOnlyCollection<int> VideoFileIds) : IQuery<IReadOnlyDictionary<int, MediaItem>>;
