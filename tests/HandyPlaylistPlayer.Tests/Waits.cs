using System.Diagnostics;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// For what takes a moment to happen: a loaded build machine takes longer than a quiet one, so a test waits for the
/// state, not for a time. A pause that stays in a test says why in a comment (see <see cref="FixedPauseTests"/>).
/// </summary>
internal static class Waits
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    /// <param name="pump">For the headless UI thread, which runs what is posted to it only when pumped.</param>
    public static async Task Until(Func<bool> condition, string what, Action? pump = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            pump?.Invoke();
            if (condition()) return;
            if (clock.Elapsed > Deadline) Assert.Fail($"Timed out waiting for {what}");
            await Task.Delay(10); // the poll of this helper
        }
    }

    /// <summary>For a test that must stay on its thread.</summary>
    public static void Block(Func<bool> condition, string what, Action? pump = null, TimeSpan? deadline = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            pump?.Invoke();
            if (condition()) return;
            if (clock.Elapsed > (deadline ?? Deadline)) Assert.Fail($"Timed out waiting for {what}");
            Thread.Sleep(1); // the poll of this helper
        }
    }

    /// <summary>How often a substitute was asked for this member so far.</summary>
    public static int Calls(object substitute, string member) =>
        NSubstitute.SubstituteExtensions.ReceivedCalls(substitute).Count(call => call.GetMethodInfo().Name == member);
}
