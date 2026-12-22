using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Features.Library.RemoveMediaFromLibrary;

public record RemoveMediaFromLibraryCommand(MediaItem Item) : ICommand;
