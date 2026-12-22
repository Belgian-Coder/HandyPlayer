using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Features.Library.DeleteMediaFiles;

/// <summary>Returns the ids of the items that are gone now, from the disk and from the library.</summary>
public record DeleteMediaFilesCommand(IReadOnlyList<MediaItem> Items) : ICommand<IReadOnlySet<int>>;
