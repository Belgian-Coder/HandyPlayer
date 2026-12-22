using HandyPlaylistPlayer.Core.Dispatching;

namespace HandyPlaylistPlayer.Core.Features.Library.SaveVideoDuration;

public record SaveVideoDurationCommand(int VideoId, long? FileSize, long DurationMs) : ICommand;
