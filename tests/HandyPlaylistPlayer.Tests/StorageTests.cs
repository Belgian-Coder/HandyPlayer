using HandyPlaylistPlayer.Core.Features.Library.FindScriptsForVideos;
using HandyPlaylistPlayer.Core.Features.Playlists.AddPlaylistItems;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Storage;
using HandyPlaylistPlayer.Storage.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HandyPlaylistPlayer.Tests;

/// <summary>
/// Integration tests against a real, migrated SQLite database in a unique temp file per test (mocks cannot catch
/// broken SQL, foreign keys or migrations).
/// </summary>
public sealed class StorageTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"handyplayer-test-{Guid.NewGuid():N}.db");
    private DatabaseConfig _config = null!;

    public async ValueTask InitializeAsync()
    {
        _config = new DatabaseConfig(_dbPath);
        await Migrator().MigrateAsync();
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch (IOException) { }
        }
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ASettingSavedWhileAScanHoldsTheDatabase_DoesNotHoldTheCaller()
    {
        var settings = new AppSettingsRepository(_config);
        await using var scan = new SqliteConnection(_config.ConnectionString);
        await scan.OpenAsync();
        await using var hold = scan.BeginTransaction(deferred: false);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var first = settings.SetAsync("k", "old");
        var second = settings.SetAsync("k", "new");
        var read = settings.GetAsync("k");

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "the caller waited for the database");
        Assert.False(first.IsCompleted);
        hold.Rollback();
        await Task.WhenAll(first, second);
        Assert.Equal("new", await read);
    }

    private DatabaseMigrator Migrator() => new(_config, NullLogger<DatabaseMigrator>.Instance);

    private async Task<long> ScalarAsync(string sql)
    {
        await using var conn = new SqliteConnection(_config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<(int RootId, MediaFileRepository Media)> SeedRootAsync(string rootPath = "/lib")
    {
        var rootId = await new LibraryRootRepository(_config).AddAsync(rootPath);
        return (rootId, new MediaFileRepository(_config));
    }

    // Not Path.GetFileName: these tests use Windows-style paths on every OS (backslash is not a separator on Linux).
    private static string FileName(string path) => path.Split('/', '\\')[^1];

    private static MediaItem Video(int rootId, string path) => new()
    {
        LibraryRootId = rootId,
        FullPath = path,
        Filename = FileName(path),
        Extension = Path.GetExtension(path),
    };

    private static MediaItem Script(int rootId, string path) => new()
    {
        LibraryRootId = rootId,
        FullPath = path,
        Filename = FileName(path),
        Extension = ".funscript",
        IsScript = true,
    };

    [Fact]
    public async Task Migrate_FreshDatabase_AppliesEveryMigrationOnce()
    {
        var migrationCount = typeof(DatabaseMigrator).Assembly.GetManifestResourceNames()
            .Count(n => n.Contains("Migrations") && n.EndsWith(".sql", StringComparison.Ordinal));

        Assert.Equal(migrationCount, await ScalarAsync("SELECT MAX(version) FROM schema_version"));
        Assert.Equal(migrationCount, await ScalarAsync("SELECT COUNT(*) FROM schema_version"));
    }

    [Fact]
    public async Task Migrate_IsIdempotent()
    {
        var before = await ScalarAsync("SELECT COUNT(*) FROM schema_version");

        await Migrator().MigrateAsync();

        Assert.Equal(before, await ScalarAsync("SELECT COUNT(*) FROM schema_version"));
    }

    [Fact]
    public async Task Settings_SetTwice_Upserts()
    {
        var settings = new AppSettingsRepository(_config);

        await settings.SetAsync("theme", "dark");
        await settings.SetAsync("theme", "light");

        Assert.Equal("light", await settings.GetAsync("theme"));
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM app_settings WHERE key = 'theme'"));
        Assert.Null(await settings.GetAsync("missing"));
    }

    [Fact]
    public async Task MediaUpsert_SamePath_KeepsId_UpdatesMetadata()
    {
        var (rootId, media) = await SeedRootAsync();
        var first = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));

        var item = Video(rootId, "/lib/a.mp4");
        item.FileSize = 42;
        var second = await media.UpsertAsync(item);

        Assert.Equal(first, second);
        Assert.Equal(42, (await media.GetByIdAsync(first))!.FileSize);
    }

    [Fact]
    public async Task Pairing_DefaultsToZeroOffset_AndPersistsOffsetUpdates()
    {
        var (rootId, media) = await SeedRootAsync();
        var video = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));
        var script = await media.UpsertAsync(Script(rootId, "/lib/a.funscript"));
        var pairings = new PairingRepository(_config);

        await pairings.UpsertAsync(video, script, isManual: true);
        Assert.Equal(0, (await pairings.GetForVideoAsync(video))!.OffsetMs);

        await pairings.UpdateOffsetAsync(video, script, -150);
        var pairing = (await pairings.GetForVideoAsync(video))!;
        Assert.Equal(-150, pairing.OffsetMs);
        Assert.True(pairing.IsManual);
    }

    [Fact]
    public async Task AutoPairingRescan_KeepsSavedOffset_OnSameVideoScriptPair()
    {
        var (rootId, media) = await SeedRootAsync();
        // Stored names have no extension, as the scan writes them.
        var videoItem = Video(rootId, "/lib/a.mp4");
        videoItem.Filename = "a";
        var scriptItem = Script(rootId, "/lib/a.funscript");
        scriptItem.Filename = "a";
        var video = await media.UpsertAsync(videoItem);
        var script = await media.UpsertAsync(scriptItem);
        var pairings = new PairingRepository(_config);
        await pairings.UpsertAsync(video, script, isManual: false);
        await pairings.UpdateOffsetAsync(video, script, -150);

        var engine = new Core.Services.AutoPairingEngine(
            new Core.Services.FilenameNormalizer(), media, pairings,
            NullLogger<Core.Services.AutoPairingEngine>.Instance);

        // Two rescans: the destructive clear + re-insert must never wipe the user-saved offset.
        await engine.RunPairingAsync();
        await engine.RunPairingAsync();

        var pairing = (await pairings.GetForVideoAsync(video))!;
        Assert.False(pairing.IsManual);
        Assert.Equal(script, pairing.ScriptFileId);
        Assert.Equal(-150, pairing.OffsetMs);
    }

    [Fact]
    public async Task DeletingMediaFile_CascadesToPairingsAndPlaylistItems()
    {
        var (rootId, media) = await SeedRootAsync();
        var video = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));
        var script = await media.UpsertAsync(Script(rootId, "/lib/a.funscript"));
        await new PairingRepository(_config).UpsertAsync(video, script, isManual: false);
        var playlists = new PlaylistRepository(_config);
        var playlist = await playlists.CreateAsync("p");
        await playlists.AddItemAsync(playlist, video, 0);

        await media.DeleteByIdAsync(video);

        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM pairings"));
        Assert.Equal(0, await playlists.GetItemCountAsync(playlist));
    }

    [Fact]
    public async Task SaveQueueAsPlaylist_SkipsAVideoThatLeftTheLibrary()
    {
        var (rootId, media) = await SeedRootAsync();
        var a = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));
        var gone = await media.UpsertAsync(Video(rootId, "/lib/gone.mp4"));
        var b = await media.UpsertAsync(Video(rootId, "/lib/b.mp4"));
        await media.DeleteByIdAsync(gone);
        var playlists = new PlaylistRepository(_config);
        var playlist = await playlists.CreateAsync("p");

        Assert.Equal(1, await new AddPlaylistItemsHandler(playlists, media).HandleAsync(new(playlist, [b, gone, a]), TestContext.Current.CancellationToken));

        Assert.Equal([b, a], (await playlists.GetItemsAsync(playlist)).Select(i => i.Id));
    }

    [Fact]
    public async Task VideoLength_IsKeptByAScan_UntilTheFileChanges()
    {
        var (rootId, media) = await SeedRootAsync();
        var video = Video(rootId, "/lib/a.mp4");
        video.FileSize = 100;
        var id = await media.UpsertAsync(video);
        await media.SaveDurationAsync(id, 100, 61_000);
        await media.UpsertAsync(video);
        Assert.Equal(61_000, (await media.GetByIdAsync(id))!.DurationMs);

        video.FileSize = 200;
        await media.UpsertAsync(video);
        await media.SaveDurationAsync(id, 100, 61_000); // measured on the file that was here before
        Assert.Null((await media.GetByIdAsync(id))!.DurationMs);
    }

    [Fact]
    public async Task Preset_KeepsItsEdging()
    {
        var presets = new PresetRepository(_config);
        await presets.CreateAsync(new Preset { Name = "edge", EdgeThreshold = 200, EdgeReduction = 0.3 });
        await presets.CreateAsync(new Preset { Name = "none" });

        Assert.Equal([(200, 0.3), (null, null)], (await presets.GetAllAsync()).Select(p => (p.EdgeThreshold, p.EdgeReduction)));
    }

    [Fact]
    public async Task FindScriptsForVideos_ReturnsTheBestScriptOfEveryVideo()
    {
        var (rootId, media) = await SeedRootAsync();
        var a = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));
        var b = await media.UpsertAsync(Video(rootId, "/lib/b.mp4"));
        var none = await media.UpsertAsync(Video(rootId, "/lib/none.mp4"));
        var shared = await media.UpsertAsync(Script(rootId, "/lib/shared.funscript"));
        var chosen = await media.UpsertAsync(Script(rootId, "/lib/chosen.funscript"));
        var pairings = new PairingRepository(_config);
        await pairings.UpsertAsync(a, shared, isManual: false);
        await pairings.UpsertAsync(b, shared, isManual: false);
        await pairings.UpsertAsync(b, chosen, isManual: true);

        var scripts = await new FindScriptsForVideosHandler(pairings, media).HandleAsync(new([a, b, none]), TestContext.Current.CancellationToken);

        Assert.Equal([(a, shared), (b, chosen)], scripts.Select(s => (s.Key, s.Value.Id)).OrderBy(s => s.Key));
    }

    /// <summary>The foreign key of one video undid the whole batch.</summary>
    [Fact]
    public async Task Playlist_AddItems_LeavesOutAVideoThatIsGone()
    {
        var (rootId, media) = await SeedRootAsync();
        var a = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));
        var b = await media.UpsertAsync(Video(rootId, "/lib/b.mp4"));
        var playlists = new PlaylistRepository(_config);
        var playlist = await playlists.CreateAsync("p");

        Assert.Equal(2, await playlists.AddItemsBatchAsync(playlist, [a, 9999, b]));

        Assert.Equal([a, b], (await playlists.GetItemsAsync(playlist)).Select(i => i.Id));
    }

    [Fact]
    public async Task Playlist_ReorderItems_PersistsNewOrder()
    {
        var (rootId, media) = await SeedRootAsync();
        var a = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));
        var b = await media.UpsertAsync(Video(rootId, "/lib/b.mp4"));
        var c = await media.UpsertAsync(Video(rootId, "/lib/c.mp4"));
        var playlists = new PlaylistRepository(_config);
        var playlist = await playlists.CreateAsync("p");
        await playlists.AddItemsBatchAsync(playlist, [a, b, c]);

        await playlists.ReorderItemsAsync(playlist, [c, a, b]);

        Assert.Equal([c, a, b], (await playlists.GetItemsAsync(playlist)).Select(i => i.Id));
    }

    [Fact]
    public async Task FolderItems_MatchFolderAndSubfolders_VideosOnly_AnySeparator()
    {
        var (rootId, media) = await SeedRootAsync(@"C:\lib");
        await media.UpsertAsync(Video(rootId, @"C:\lib\show\ep1.mp4"));
        await media.UpsertAsync(Video(rootId, @"C:\lib\show\season2\ep2.mp4"));
        await media.UpsertAsync(Script(rootId, @"C:\lib\show\ep1.funscript"));
        await media.UpsertAsync(Video(rootId, @"C:\lib\showcase\other.mp4"));

        var items = await new PlaylistRepository(_config).GetFolderItemsAsync("C:/lib/show");

        Assert.Equal(["ep1.mp4", "ep2.mp4"], items.Select(i => i.Filename).Order());
    }

    [Theory]
    [InlineData("/lib/a_b", "/lib/axb/clip.mp4")]
    [InlineData("/lib/100%", "/lib/100x/clip.mp4")]
    public async Task FolderItems_WildcardCharactersInFolderName_AreLiteral(string folder, string lookalikePath)
    {
        var (rootId, media) = await SeedRootAsync();
        await media.UpsertAsync(Video(rootId, folder + "/real.mp4"));
        await media.UpsertAsync(Video(rootId, lookalikePath));

        var items = await new PlaylistRepository(_config).GetFolderItemsAsync(folder);

        Assert.Equal("real.mp4", Assert.Single(items).Filename);
    }

    [Theory]
    [InlineData("a_b", "axb.mp4")]
    [InlineData("100%", "100x.mp4")]
    [InlineData("a^b", "ab.mp4")]
    public async Task SmartItems_WildcardCharactersInTheNameFilter_AreLiteral(string filter, string lookalike)
    {
        var (rootId, media) = await SeedRootAsync();
        await media.UpsertAsync(Video(rootId, $"/lib/{filter}.mp4"));
        await media.UpsertAsync(Video(rootId, "/lib/" + lookalike));

        var items = await new PlaylistRepository(_config).GetSmartItemsAsync($$"""{"nameContains":"{{filter}}"}""");

        Assert.Equal($"{filter}.mp4", Assert.Single(items).Filename);
    }

    [Theory]
    [InlineData("caf\u00e9", "CAF\u00c9 1")]
    [InlineData("caf\u00e9", "Cafe\u0301 1")] // as macOS can save it
    public async Task SmartItems_FindAccents_InEverySpelling(string filter, string name)
    {
        var (rootId, media) = await SeedRootAsync();
        await media.UpsertAsync(Video(rootId, $"/lib/{name}.mp4"));
        await media.UpsertAsync(Video(rootId, "/lib/cafe.mp4"));

        var items = await new PlaylistRepository(_config).GetSmartItemsAsync($$"""{"nameContains":"{{filter}}"}""");

        Assert.Equal($"{name}.mp4", Assert.Single(items).Filename);
    }

    [Fact]
    public async Task RelocateAsync_StoresBaseFilenameDotExtension_AndUpdatesLibraryRoot()
    {
        var roots = new LibraryRootRepository(_config);
        var root1Path = Path.Combine(Path.GetTempPath(), $"hp-root1-{Guid.NewGuid():N}");
        var root2Path = Path.Combine(Path.GetTempPath(), $"hp-root2-{Guid.NewGuid():N}");
        var root1 = await roots.AddAsync(root1Path);
        var root2 = await roots.AddAsync(root2Path);
        var media = new MediaFileRepository(_config);
        var id = await media.UpsertAsync(Video(root1, Path.Combine(root1Path, "clip.mp4")));

        var movedPath = Path.Combine(root2Path, "sub", "renamed.MKV");
        await media.RelocateAsync(id, movedPath);

        var updated = await media.GetByIdAsync(id);
        Assert.NotNull(updated);
        Assert.Equal("renamed", updated!.Filename);
        Assert.Equal(".mkv", updated.Extension);
        Assert.Equal(root2, updated.LibraryRootId);
        Assert.Equal(movedPath, updated.FullPath);
    }

    [Fact]
    public async Task UpdateStatusAsync_WithNullScan_PreservesLastScanTimestamp()
    {
        var roots = new LibraryRootRepository(_config);
        var rootId = await roots.AddAsync("/lib");
        var scanTime = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        await roots.UpdateStatusAsync(rootId, "online", scanTime);

        await roots.UpdateStatusAsync(rootId, "offline");

        var root = Assert.Single(await roots.GetAllAsync());
        Assert.Equal("offline", root.Status);
        Assert.NotNull(root.LastScan);
        Assert.Equal(scanTime, root.LastScan!.Value.ToUniversalTime());
    }

    [Fact]
    public async Task PlaybackHistory_GetRecentAsync_ReturnsLocalKindTimestamp()
    {
        var (rootId, media) = await SeedRootAsync();
        var videoId = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));
        var history = new PlaybackHistoryRepository(_config);
        await history.RecordAsync(videoId, 60_000);

        var entry = Assert.Single(await history.GetRecentAsync());
        Assert.Equal(DateTimeKind.Local, entry.StartedAt.Kind);
    }

    [Fact]
    public async Task Pairing_GetVideoIdsForScriptAsync_ReturnsDistinctLinkedVideos()
    {
        var (rootId, media) = await SeedRootAsync();
        var v1 = await media.UpsertAsync(Video(rootId, "/lib/v1.mp4"));
        var v2 = await media.UpsertAsync(Video(rootId, "/lib/v2.mp4"));
        var script = await media.UpsertAsync(Script(rootId, "/lib/shared.funscript"));
        var pairings = new PairingRepository(_config);
        await pairings.UpsertAsync(v1, script, isManual: false);
        await pairings.UpsertAsync(v2, script, isManual: true);

        var ids = await pairings.GetVideoIdsForScriptAsync(script);

        Assert.Equal([v1, v2], ids.Order());
    }

    [Fact]
    public async Task Pairing_ReplaceAutoPairingsAsync_ReplacesAutoAndPreservesManualAndOffsets()
    {
        var (rootId, media) = await SeedRootAsync();
        var v1 = await media.UpsertAsync(Video(rootId, "/lib/v1.mp4"));
        var v2 = await media.UpsertAsync(Video(rootId, "/lib/v2.mp4"));
        var s1 = await media.UpsertAsync(Script(rootId, "/lib/s1.funscript"));
        var s2 = await media.UpsertAsync(Script(rootId, "/lib/s2.funscript"));
        var pairings = new PairingRepository(_config);

        await pairings.UpsertAsync(v1, s1, isManual: false, confidence: 0.7);
        await pairings.UpsertAsync(v2, s2, isManual: true, confidence: 1.0);
        await pairings.UpdateOffsetAsync(v2, s2, 333);

        // Replace auto pairings: v1 gets new confidence + offset, and an attempted auto entry for manual (v2,s2) must not touch it.
        await pairings.ReplaceAutoPairingsAsync([
            new Pairing { VideoFileId = v1, ScriptFileId = s2, IsManual = false, Confidence = 0.9, OffsetMs = -250 },
            new Pairing { VideoFileId = v2, ScriptFileId = s2, IsManual = false, Confidence = 0.5, OffsetMs = 10 }
        ]);

        var p1 = (await pairings.GetForVideoAsync(v1))!;
        Assert.Equal(s2, p1.ScriptFileId);
        Assert.False(p1.IsManual);
        Assert.Equal(0.9, p1.Confidence);
        Assert.Equal(-250, p1.OffsetMs);

        var p2 = (await pairings.GetForVideoAsync(v2))!;
        Assert.Equal(s2, p2.ScriptFileId);
        Assert.True(p2.IsManual);
        Assert.Equal(1.0, p2.Confidence);
        Assert.Equal(333, p2.OffsetMs);
    }

    [Fact]
    public async Task PlaylistItems_AreRemovedTogether()
    {
        var (rootId, media) = await SeedRootAsync();
        var ids = new List<int>();
        for (var i = 0; i < 4; i++) ids.Add(await media.UpsertAsync(Video(rootId, $"/lib/v{i}.mp4")));
        var playlists = new PlaylistRepository(_config);
        var playlist = await playlists.CreateAsync("A", "static", null);
        await playlists.AddItemsBatchAsync(playlist, ids);

        await playlists.RemoveItemsAsync(playlist, [ids[0], ids[2]]);

        Assert.Equal([ids[1], ids[3]], (await playlists.GetItemsAsync(playlist)).Select(i => i.Id));
    }

    [Fact]
    public async Task Pairing_WhatChangedDuringTheScan_Wins()
    {
        var (rootId, media) = await SeedRootAsync();
        var v1 = await media.UpsertAsync(Video(rootId, "/lib/v1.mp4"));
        var v2 = await media.UpsertAsync(Video(rootId, "/lib/v2.mp4"));
        var v3 = await media.UpsertAsync(Video(rootId, "/lib/v3.mp4"));
        var s1 = await media.UpsertAsync(Script(rootId, "/lib/s1.funscript"));
        var s2 = await media.UpsertAsync(Script(rootId, "/lib/s2.funscript"));
        var pairings = new PairingRepository(_config);
        await pairings.UpsertAsync(v1, s1, isManual: false);

        // The scan has read the library. Then the user saves an offset, pairs a video by hand and deletes one.
        await pairings.UpdateOffsetAsync(v1, s1, 120);
        await pairings.UpsertAsync(v2, s2, isManual: true);
        await media.DeleteByIdAsync(v3);
        await pairings.ReplaceAutoPairingsAsync([
            new Pairing { VideoFileId = v1, ScriptFileId = s1, Confidence = 0.9 },
            new Pairing { VideoFileId = v2, ScriptFileId = s1, Confidence = 0.9 },
            new Pairing { VideoFileId = v3, ScriptFileId = s1, Confidence = 0.9 }
        ]);

        Assert.Equal(120, (await pairings.GetForVideoAsync(v1))!.OffsetMs);
        Assert.Equal(s2, (await pairings.GetForVideoAsync(v2))!.ScriptFileId);
        Assert.Equal([v1], await pairings.GetVideoIdsForScriptAsync(s1));
    }

    [Fact]
    public async Task Pairing_ReplaceAutoPairingsAsync_RollsBackOnError_KeepingExistingPairings()
    {
        var (rootId, media) = await SeedRootAsync();
        var v1 = await media.UpsertAsync(Video(rootId, "/lib/v1.mp4"));
        var s1 = await media.UpsertAsync(Script(rootId, "/lib/s1.funscript"));
        var pairings = new PairingRepository(_config);
        await pairings.UpsertAsync(v1, s1, isManual: false, confidence: 1.0);
        await pairings.UpdateOffsetAsync(v1, s1, -180);

        await using (var conn = new SqliteConnection(_config.ConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER disk_full BEFORE INSERT ON pairings BEGIN SELECT RAISE(ABORT, 'disk full'); END";
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<SqliteException>(() => pairings.ReplaceAutoPairingsAsync([
            new Pairing { VideoFileId = v1, ScriptFileId = s1, IsManual = false, Confidence = 0.9, OffsetMs = 0 }
        ]));

        var existing = (await pairings.GetForVideoAsync(v1))!;
        Assert.Equal(s1, existing.ScriptFileId);
        Assert.Equal(-180, existing.OffsetMs);
    }

    [Fact]
    public async Task RelocateAsync_ClearsHashAndDuration_AndUpdatesSizeAndModifiedAtFromDisk()
    {
        var (rootId, media) = await SeedRootAsync();
        var id = await media.UpsertAsync(new MediaItem
        {
            LibraryRootId = rootId,
            FullPath = "/lib/missing.mp4",
            Filename = "missing",
            Extension = ".mp4",
            FileSize = 10,
            ModifiedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        await new LibraryRootRepository(_config).AddAsync(Path.GetTempPath()); // the file moves here
        await media.UpdateFileHashAsync(id, "oldhash");
        await using (var conn = new SqliteConnection(_config.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE media_files SET duration_ms = 12345 WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        var tempFile = Path.Combine(Path.GetTempPath(), $"hp-reloc-{Guid.NewGuid():N}.mp4");
        await File.WriteAllBytesAsync(tempFile, new byte[256]);
        try
        {
            var expectedMtime = new FileInfo(tempFile).LastWriteTimeUtc;

            await media.RelocateAsync(id, tempFile);

            var updated = (await media.GetByIdAsync(id))!;
            Assert.Null(updated.FileHash);
            Assert.Null(updated.DurationMs);
            Assert.Equal(256, updated.FileSize);
            Assert.NotNull(updated.ModifiedAt);
            Assert.Equal(expectedMtime, updated.ModifiedAt!.Value.ToUniversalTime());
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task RelocateAsync_TargetAlreadyInLibrary_ThrowsConstraintException()
    {
        var (rootId, media) = await SeedRootAsync();
        var id1 = await media.UpsertAsync(Video(rootId, "/lib/a.mp4"));
        await media.UpsertAsync(Video(rootId, "/lib/b.mp4"));

        var ex = await Assert.ThrowsAsync<SqliteException>(() => media.RelocateAsync(id1, "/lib/b.mp4"));
        Assert.Equal(19, ex.SqliteErrorCode);
    }

    [Fact]
    public async Task MediaUpsert_And_UpsertBatch_ClearsHashAndDurationOnlyWhenSizeOrMtimeChanges()
    {
        var (rootId, media) = await SeedRootAsync();
        var mtime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var path1 = "/lib/one.mp4";
        var path2 = "/lib/two.mp4";

        var id1 = await media.UpsertAsync(new MediaItem
        {
            LibraryRootId = rootId, FullPath = path1, Filename = "one", Extension = ".mp4",
            FileSize = 100, ModifiedAt = mtime
        });
        var id2 = await media.UpsertAsync(new MediaItem
        {
            LibraryRootId = rootId, FullPath = path2, Filename = "two", Extension = ".mp4",
            FileSize = 200, ModifiedAt = mtime
        });
        await media.UpdateFileHashAsync(id1, "h1");
        await media.UpdateFileHashAsync(id2, "h2");
        await using (var conn = new SqliteConnection(_config.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE media_files SET duration_ms = 9999";
            await cmd.ExecuteNonQueryAsync();
        }

        // Unchanged metadata preserves hash and duration.
        await media.UpsertAsync(new MediaItem
        {
            LibraryRootId = rootId, FullPath = path1, Filename = "one", Extension = ".mp4",
            FileSize = 100, ModifiedAt = mtime
        });
        await media.UpsertBatchAsync([new MediaItem
        {
            LibraryRootId = rootId, FullPath = path2, Filename = "two", Extension = ".mp4",
            FileSize = 200, ModifiedAt = mtime
        }]);
        Assert.Equal("h1", (await media.GetByIdAsync(id1))!.FileHash);
        Assert.Equal(9999, (await media.GetByIdAsync(id1))!.DurationMs);
        Assert.Equal("h2", (await media.GetByIdAsync(id2))!.FileHash);
        Assert.Equal(9999, (await media.GetByIdAsync(id2))!.DurationMs);

        // Changed size (UpsertAsync) and changed modified_at (UpsertBatchAsync) clear hash and duration.
        await media.UpsertAsync(new MediaItem
        {
            LibraryRootId = rootId, FullPath = path1, Filename = "one", Extension = ".mp4",
            FileSize = 101, ModifiedAt = mtime
        });
        await media.UpsertBatchAsync([new MediaItem
        {
            LibraryRootId = rootId, FullPath = path2, Filename = "two", Extension = ".mp4",
            FileSize = 200, ModifiedAt = mtime.AddSeconds(1)
        }]);
        Assert.Null((await media.GetByIdAsync(id1))!.FileHash);
        Assert.Null((await media.GetByIdAsync(id1))!.DurationMs);
        Assert.Null((await media.GetByIdAsync(id2))!.FileHash);
        Assert.Null((await media.GetByIdAsync(id2))!.DurationMs);
    }
}
