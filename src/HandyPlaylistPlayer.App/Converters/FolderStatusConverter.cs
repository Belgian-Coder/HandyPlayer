using Avalonia.Data.Converters;

namespace HandyPlaylistPlayer.App.Converters;

/// <summary>What the state of a library folder means for the user.</summary>
public static class FolderStatusConverter
{
    public static FuncValueConverter<string?, string> Instance { get; } = new(status => status switch
    {
        "online" => "",
        "unknown" => "not scanned yet",
        "offline" => "not connected",
        "empty" => "empty, its videos stay in the library",
        "scanning" => "not completely scanned yet",
        "partial" => "a part could not be read",
        "error" => "could not be read",
        _ => status ?? "",
    });
}
