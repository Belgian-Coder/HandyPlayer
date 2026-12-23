using System.Runtime.CompilerServices;
using HandyPlaylistPlayer.App.ViewModels;

namespace HandyPlaylistPlayer.Tests;

internal static class TestDelays
{
    /// <summary>The queue is saved 2 s after a change, and a restore waits for that: tests need not.</summary>
    [ModuleInitializer]
    internal static void Shorten() => MainViewModel.QueueSaveDelay = TimeSpan.FromMilliseconds(50);
}
