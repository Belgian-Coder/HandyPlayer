namespace HandyPlaylistPlayer.Core.Services;

/// <summary>Finds text in names. macOS can save "é" as "e" plus an accent, while the keyboard gives one letter.</summary>
public static class TextMatch
{
    public static bool Contains(string text, string part) =>
        OneSpelling(text).Contains(OneSpelling(part), StringComparison.OrdinalIgnoreCase);

    public static string OneSpelling(string text)
    {
        if (System.Text.Ascii.IsValid(text)) return text;
        try { return text.Normalize(); }
        catch (ArgumentException) { return text; } // half a character: compare it as it is
    }
}
