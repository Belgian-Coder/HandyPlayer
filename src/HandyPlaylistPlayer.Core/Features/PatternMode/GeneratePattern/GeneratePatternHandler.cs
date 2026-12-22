using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Core.Services;

namespace HandyPlaylistPlayer.Core.Features.PatternMode.GeneratePattern;

public class GeneratePatternHandler(IPlaybackCoordinator coordinator)
    : ICommandHandler<GeneratePatternCommand, FunscriptDocument>
{
    public async Task<FunscriptDocument> HandleAsync(GeneratePatternCommand cmd, CancellationToken ct = default)
    {
        var doc = PatternGenerator.Generate(
            cmd.Pattern, cmd.FrequencyHz, cmd.AmplitudeMin,
            cmd.AmplitudeMax, cmd.DurationMs, cmd.Seed);
        var stops = coordinator.StopCount;
        await coordinator.LoadPatternAsync(doc, ct);
        // Stopped, or a video was opened, while the device took the pattern
        if (coordinator.StopCount == stops && ReferenceEquals(coordinator.CurrentScript, doc))
            await coordinator.PlayAsync();
        return doc;
    }
}
