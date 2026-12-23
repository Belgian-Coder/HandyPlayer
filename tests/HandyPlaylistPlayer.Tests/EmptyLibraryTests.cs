using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Library.RemoveLibraryRoot;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Interfaces;
using HandyPlaylistPlayer.Core.Runtime;
using HandyPlaylistPlayer.Media.Mpv;
using HandyPlaylistPlayer.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static HandyPlaylistPlayer.Tests.ViewModelTestHelpers;

namespace HandyPlaylistPlayer.Tests;

/// <summary>Settings > Empty the Library, against a real database.</summary>
[Collection("Avalonia")]
public sealed class EmptyLibraryTests(AvaloniaTestFixture avalonia) : IClassFixture<AvaloniaTestFixture>
{
    /// <summary>A failure halfway had already removed the offsets and chosen scripts, and said it did not empty.</summary>
    [Fact]
    public async Task AFailureHalfway_KeepsEverything()
    {
        var dir = Directory.CreateTempSubdirectory("hp-empty-").FullName;
        try
        {
            var config = new DatabaseConfig(Path.Combine(dir, "library.db"));
            await new DatabaseMigrator(config, NullLogger<DatabaseMigrator>.Instance).MigrateAsync();
            Run(config, """
                INSERT INTO library_roots (path) VALUES ('/r');
                INSERT INTO media_files (library_root_id, full_path, filename, extension, is_script) VALUES (1, '/r/a.mp4', 'a.mp4', '.mp4', 0);
                INSERT INTO media_files (library_root_id, full_path, filename, extension, is_script) VALUES (1, '/r/a.funscript', 'a.funscript', '.funscript', 1);
                INSERT INTO pairings (video_file_id, script_file_id, offset_ms) VALUES (1, 2, 250);
                CREATE TRIGGER fail_delete BEFORE DELETE ON media_files BEGIN SELECT RAISE(ABORT, 'disk full'); END;
                """);

            SettingsViewModel vm = null!;
            var dispatcher = CreateDispatcher(new Dictionary<string, string?>());
            avalonia.RunOnUiThread(() =>
            {
                var handy = CreateHandy();
                vm = new SettingsViewModel(dispatcher, handy, CreatePlayer(dispatcher, handy), Substitute.For<IVideoPlayer>(),
                    config, Substitute.For<IPlaylistRepository>(), Substitute.For<IPresetRepository>(),
                    Substitute.For<IPlaybackCoordinator>(), NullLogger<SettingsViewModel>.Instance);
            });

            Task emptying = null!;
            avalonia.RunOnUiThread(() => emptying = vm.ClearDatabaseCacheCommand.ExecuteAsync(null));
            await Waits.Until(() => emptying.IsCompleted, "emptying the library",
                () => avalonia.RunOnUiThread(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs()));

            Assert.Contains("could not be emptied", vm.StatusText);
            Assert.Equal(1L, Run(config, "SELECT COUNT(*) FROM pairings"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>Settings removes a folder as the library does: not on the thread of the window.</summary>
    [Fact]
    public async Task RemovingAFolderInSettings_DoesNotRunOnTheWindowsThread()
    {
        var dispatcher = CreateDispatcher(new Dictionary<string, string?>());
        int caller = 0, worker = 0;
        dispatcher.SendAsync(Arg.Any<RemoveLibraryRootCommand>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            worker = Environment.CurrentManagedThreadId;
            return Task.FromResult(default(Unit));
        });
        Task removing = null!;
        avalonia.RunOnUiThread(() =>
        {
            var handy = CreateHandy();
            var vm = new SettingsViewModel(dispatcher, handy, CreatePlayer(dispatcher, handy), Substitute.For<IVideoPlayer>(),
                new DatabaseConfig(":memory:"), Substitute.For<IPlaylistRepository>(), Substitute.For<IPresetRepository>(),
                Substitute.For<IPlaybackCoordinator>(), NullLogger<SettingsViewModel>.Instance);
            caller = Environment.CurrentManagedThreadId;
            removing = vm.RemoveLibraryRootCommand.ExecuteAsync(new LibraryRoot { Id = 1, Path = "/r" });
        });
        await Waits.Until(() => removing.IsCompleted, "the removal",
            () => avalonia.RunOnUiThread(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs()));

        Assert.NotEqual(0, worker);
        Assert.NotEqual(caller, worker);
    }

    private static object? Run(DatabaseConfig config, string sql)
    {
        using var conn = new SqliteConnection(config.ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
