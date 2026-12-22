using System.Text.Json;
using System.Text.Json.Serialization;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Models;

namespace HandyPlaylistPlayer.Core.Services;

public class FunscriptParser : IFunscriptParser
{
    public async Task<FunscriptDocument> ParseAsync(Stream stream, CancellationToken ct = default)
    {
        var raw = await JsonSerializer.DeserializeAsync(stream, FunscriptJsonContext.Default.RawFunscript, ct)
            ?? throw new InvalidDataException("Failed to deserialize funscript");

        var rawActions = raw.Actions;
        var actions = new List<FunscriptAction>(rawActions?.Count ?? 0);
        if (rawActions != null)
        {
            bool sorted = true;
            long previousAt = long.MinValue;
            foreach (var a in rawActions)
            {
                // No place in a video, or a half action: 0 instead would send the device all the way down.
                if (a.At is not (>= 0 and <= int.MaxValue) || a.Pos is not { } rawPos) continue;

                var pos = (int)Math.Round(Math.Clamp(rawPos, 0, 100)); // clamped first: a huge number does not fit in an int
                var action = FunscriptAction.Clamped((long)Math.Round(a.At.Value), raw.Inverted ? 100 - pos : pos);
                if (action.At < previousAt) sorted = false;
                previousAt = action.At;
                actions.Add(action);
            }

            // Scripts are almost always already in time order; only pay for the sort when they are not.
            // Not List.Sort: that can turn two actions at the same time around.
            if (!sorted)
                actions = actions.OrderBy(static a => a.At).ToList();
        }

        return new FunscriptDocument
        {
            Version = raw.Version is { ValueKind: JsonValueKind.String or JsonValueKind.Number } version ? version.ToString() : "1.0",
            Inverted = raw.Inverted,
            Range = (int)Math.Round(Math.Clamp(raw.Range ?? 100, 0, 100)),
            Actions = actions
        };
    }

    public async Task<FunscriptDocument> ParseFileAsync(string filePath, CancellationToken ct = default)
    {
        // (Measured: async FileStream + unbuffered reads was ~1.5x slower than the default for the serializer's 16 KB reads.)
        await using var stream = File.OpenRead(filePath);
        var start = new byte[2];
        var read = await stream.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, ct);
        stream.Position = 0;
        if (read < 2 || start is not ([0xFF, 0xFE] or [0xFE, 0xFF])) return await ParseAsync(stream, ct);

        // UTF-16, as PowerShell and older Windows editors save it. JSON is read as UTF-8 only.
        using var reader = new StreamReader(stream, System.Text.Encoding.Unicode, detectEncodingFromByteOrderMarks: true);
        return await ParseAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(await reader.ReadToEndAsync(ct))), ct);
    }
}

internal sealed class RawFunscript
{
    [JsonPropertyName("version")]
    public JsonElement? Version { get; set; } // text or a number

    [JsonPropertyName("inverted")]
    public bool Inverted { get; set; }

    [JsonPropertyName("range")]
    public double? Range { get; set; }

    [JsonPropertyName("actions")]
    public List<RawAction>? Actions { get; set; }
}

// A struct: List<RawAction> is one contiguous array instead of one heap object per action.
internal struct RawAction
{
    [JsonPropertyName("at")]
    public double? At { get; set; }

    [JsonPropertyName("pos")]
    public double? Pos { get; set; }
}

/// <summary>Source-generated metadata (no reflection / startup cost, trimming and AOT friendly).</summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(RawFunscript))]
internal sealed partial class FunscriptJsonContext : JsonSerializerContext;
