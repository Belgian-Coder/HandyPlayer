using HandyPlaylistPlayer.App;
using HandyPlaylistPlayer.Core.Runtime;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>Starting and closing the app.</summary>
public class AppLifecycleTests
{
    [Fact]
    public void Shutdown_StopsTheDevice_EvenWhenSavingHangsAndTheCalibrationFails()
    {
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        var disposed = false;

        AppShutdown.Run(coordinator,
            () => throw new InvalidOperationException("calibration"),
            [() => throw new InvalidOperationException("queue"), () => Task.Delay(Timeout.Infinite, TestContext.Current.CancellationToken)],
            () => { disposed = true; return Task.CompletedTask; });

        coordinator.Received(1).EmergencyStopAsync();
        Assert.True(disposed);
    }

    [Fact]
    public void Shutdown_WaitsForTheDevice_BeforeItDisposesTheConnection()
    {
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        var stopped = false;
        var stoppedAtDispose = false;
        coordinator.EmergencyStopAsync().Returns(async _ =>
        {
            await Task.Delay(2500, CancellationToken.None); // longer than the time to save
            Volatile.Write(ref stopped, true);
        });

        AppShutdown.Run(coordinator, () => { }, [], () => { stoppedAtDispose = Volatile.Read(ref stopped); return Task.CompletedTask; });

        Assert.True(stoppedAtDispose);
    }

    [Fact]
    public void SecondCopy_OnTheSameData_IsRefused_AndTheFirstCanBeReplacedAfterItCloses()
    {
        var dir = Directory.CreateTempSubdirectory("hp-lock-").FullName;
        try
        {
            using (SingleInstance.Acquire(dir, TimeSpan.Zero))
                Assert.Throws<AlreadyRunningException>(() => SingleInstance.Acquire(dir, TimeSpan.FromMilliseconds(300)));
            SingleInstance.Acquire(dir, TimeSpan.Zero).Dispose();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    public static TheoryData<Exception, string> Problems => new()
    {
        { new DllNotFoundException("libmpv-2"), "libmpv" },
        { new TypeInitializationException("x", new DllNotFoundException("libmpv-2")), "libmpv" },
        { new SqliteException("file is not a database", 26), "handy.db" },
        { new SqliteException("attempt to write a readonly database", 8), "read-only" },
        { new UnauthorizedAccessException("denied"), "data folder" },
        { new AlreadyRunningException(), "already open" },
        { new InvalidOperationException("other"), "cannot start" },
    };

    [Theory]
    [MemberData(nameof(Problems), DisableDiscoveryEnumeration = true)]
    public void StartupProblem_SaysWhatIsWrong(Exception error, string expected) =>
        Assert.Contains(expected, StartupProblem.Describe(error, "/data"), StringComparison.Ordinal);

    /// <summary>In HSSP the device plays by itself: without this it goes on when the app is gone.</summary>
    [Fact]
    public void ACrash_StopsTheDevice()
    {
        var coordinator = Substitute.For<IPlaybackCoordinator>();
        AppShutdown.OnCrash(() => coordinator, new InvalidOperationException("crash"));
        coordinator.Received(1).EmergencyStopAsync();

        AppShutdown.OnCrash(() => throw new ObjectDisposedException("services"), "no exception"); // while closing
    }
}
