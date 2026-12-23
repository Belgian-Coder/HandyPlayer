using HandyPlaylistPlayer.App.ViewModels;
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

    private static object? Run(DatabaseConfig config, string sql)
    {
        using var conn = new SqliteConnection(config.ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
