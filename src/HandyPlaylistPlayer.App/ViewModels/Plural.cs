namespace HandyPlaylistPlayer.App.ViewModels;

internal static class Plural
{
    /// <summary>"1 item", "2 items".</summary>
    public static string Of(int count, string word) => count == 1 ? $"1 {word}" : $"{count} {word}s";
}
