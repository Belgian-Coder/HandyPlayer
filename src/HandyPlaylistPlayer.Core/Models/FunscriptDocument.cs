namespace HandyPlaylistPlayer.Core.Models;

public class FunscriptDocument
{
    public string Version { get; set; } = "1.0";
    /// <summary>What the file says. The parser has already turned the positions in <see cref="Actions"/> around.</summary>
    public bool Inverted { get; set; }
    public int Range { get; set; } = 100;
    public List<FunscriptAction> Actions { get; set; } = [];
    public long DurationMs => Actions.Count > 0 ? Actions[^1].At : 0;
}
