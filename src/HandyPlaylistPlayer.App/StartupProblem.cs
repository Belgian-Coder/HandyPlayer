using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Microsoft.Data.Sqlite;

namespace HandyPlaylistPlayer.App;

/// <summary>Says why the app cannot start. Without this the app just ends, because it has no console.</summary>
internal static class StartupProblem
{
    public static string Describe(Exception error, string dataDir)
    {
        for (Exception? ex = error; ex != null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case AlreadyRunningException:
                    return "HandyPlayer is already open. Use the window that is open, or close it first.";
                case Storage.NewerDatabaseException:
                    return "A newer HandyPlayer used this library. Install the newest version of HandyPlayer to open it.\n\n"
                         + "Your library is unchanged.";
                case DllNotFoundException or BadImageFormatException when !ex.Message.Contains("sqlite", StringComparison.OrdinalIgnoreCase):
                    return "HandyPlayer cannot load its video player (libmpv).\n\n"
                         + (OperatingSystem.IsWindows() ? "Install HandyPlayer again, or unpack the whole ZIP file to a new folder."
                             : OperatingSystem.IsMacOS() ? "Install it with: brew install mpv"
                             : "Install the libmpv package of your Linux distribution.");
                case SqliteException { SqliteErrorCode: 8 }: // read-only
                    return $"HandyPlayer may only read its database:\n{Path.Combine(dataDir, "handy.db")}\n\n"
                         + "Check that this file and its folder are not read-only and that you may write in them.";
                case SqliteException:
                    return $"HandyPlayer cannot open its database:\n{Path.Combine(dataDir, "handy.db")}\n\n"
                         + "Check that no other program uses the file and that the disk is not full. "
                         + "If the file is damaged, move it to another folder. HandyPlayer then starts with an empty library.";
                case UnauthorizedAccessException or IOException:
                    return $"HandyPlayer cannot use its data folder:\n{dataDir}\n\nCheck that you may write in this folder and that the disk is not full.";
            }
        }
        return "HandyPlayer cannot start.";
    }

    public static Window CreateWindow(Exception error, string dataDir)
    {
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true, MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Right };
        var window = new Window
        {
            Title = "HandyPlayer cannot start",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(24),
                Spacing = 16,
                Children =
                {
                    new SelectableTextBlock { Text = Describe(error, dataDir), TextWrapping = TextWrapping.Wrap, FontSize = 14 },
                    new SelectableTextBlock { Text = $"Details: {error.GetBaseException().Message}", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 },
                    close,
                },
            },
        };
        close.Click += (_, _) => window.Close();
        return window;
    }
}

internal sealed class AlreadyRunningException() : Exception("Another HandyPlayer uses the same data folder.");

/// <summary>Keeps two copies of the app from writing to the same database. Released when the process ends.</summary>
internal static class SingleInstance
{
    // Windows: sharing or lock violation. Linux and macOS: EWOULDBLOCK.
    private static bool IsLocked(IOException ex) =>
        OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 32 or 33
        : ex.HResult == (OperatingSystem.IsMacOS() ? 35 : 11);

    /// <summary>Waits a moment first: the previous window can still be busy closing.</summary>
    public static FileStream Acquire(string dataDir, TimeSpan patience)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, "app.lock");
        var deadline = Environment.TickCount64 + patience.TotalMilliseconds;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsLocked(ex))
            {
                if (Environment.TickCount64 >= deadline) throw new AlreadyRunningException();
                Thread.Sleep(200);
            }
        }
    }
}
