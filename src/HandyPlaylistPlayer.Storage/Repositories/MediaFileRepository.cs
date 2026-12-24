using System.Globalization;
using HandyPlaylistPlayer.Core.Models;
using HandyPlaylistPlayer.Core.Services;
using Microsoft.Data.Sqlite;

namespace HandyPlaylistPlayer.Storage.Repositories;

public class MediaFileRepository(DatabaseConfig config) : HandyPlaylistPlayer.Core.Interfaces.IMediaFileRepository
{
    public async Task<MediaItem?> GetByIdAsync(int id)
    {
        var results = await QueryAsync(
            "SELECT * FROM media_files WHERE id = @id",
            ("@id", id));
        return results.FirstOrDefault();
    }

    public async Task<List<MediaItem>> GetByIdsAsync(IEnumerable<int> ids)
    {
        var idList = ids.ToList();
        if (idList.Count == 0) return [];

        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();

        // One list: with a parameter for each id 20,000 of them took seconds, and above 32,766 it failed.
        cmd.CommandText = "SELECT * FROM media_files WHERE missing_since IS NULL AND id IN (SELECT value FROM json_each(@ids))";
        cmd.Parameters.AddWithValue("@ids", $"[{string.Join(',', idList)}]");

        await using var reader = await cmd.ExecuteReaderAsync();
        var items = new List<MediaItem>();
        if (!await reader.ReadAsync()) return items;
        var ord = new MediaItemOrdinals(reader);
        do { items.Add(ReadMediaItem(reader, ord)); } while (await reader.ReadAsync());
        return items;
    }

    public async Task<List<MediaItem>> GetAllAsync()
    {
        return await QueryAsync("SELECT * FROM media_files ORDER BY filename");
    }

    public async Task<List<MediaItem>> GetAllVideosAsync()
    {
        return await QueryAsync("SELECT * FROM media_files WHERE is_script = 0 AND missing_since IS NULL ORDER BY filename");
    }

    public async Task<List<MediaItem>> GetAllScriptsAsync()
    {
        return await QueryAsync("SELECT * FROM media_files WHERE is_script = 1 AND missing_since IS NULL ORDER BY filename");
    }

    public async Task<List<MediaItem>> GetByLibraryRootAsync(int rootId)
    {
        return await QueryAsync(
            "SELECT * FROM media_files WHERE library_root_id = @rootId ORDER BY filename",
            ("@rootId", rootId));
    }

    public async Task<MediaItem?> GetByPathAsync(string fullPath)
    {
        var results = await QueryAsync(
            "SELECT * FROM media_files WHERE full_path = @path",
            ("@path", fullPath));
        if (results.Count > 0 || OperatingSystem.IsLinux()) return results.FirstOrDefault();
        // The library folder can be stored in another spelling than the one that a file window gives.
        results = await QueryAsync(
            $"SELECT * FROM media_files WHERE {(OperatingSystem.IsWindows() ? "REPLACE(full_path, '/', '\\')" : "full_path")} = @path COLLATE NOCASE",
            ("@path", Path.GetFullPath(fullPath)));
        return results.FirstOrDefault();
    }

    public async Task<List<MediaItem>> FindByFilenameAsync(string filename, bool isScript)
    {
        return await QueryAsync(
            "SELECT * FROM media_files WHERE filename = @name AND is_script = @is",
            ("@name", filename), ("@is", isScript ? 1 : 0));
    }

    public async Task<int> UpsertAsync(MediaItem item)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO media_files (library_root_id, full_path, filename, extension, file_size, modified_at, is_script)
            VALUES (@rootId, @path, @name, @ext, @size, @mtime, @is)
            ON CONFLICT(full_path) DO UPDATE SET
                library_root_id = excluded.library_root_id,
                filename = excluded.filename,
                extension = excluded.extension,
                file_hash = CASE
                    WHEN media_files.file_size IS NOT excluded.file_size
                      OR media_files.modified_at IS NOT excluded.modified_at
                    THEN NULL
                    ELSE media_files.file_hash
                END,
                duration_ms = CASE
                    WHEN media_files.file_size IS NOT excluded.file_size
                      OR media_files.modified_at IS NOT excluded.modified_at
                    THEN NULL
                    ELSE media_files.duration_ms
                END,
                file_size = excluded.file_size,
                modified_at = excluded.modified_at,
                missing_since = NULL
            RETURNING id
            """;
        cmd.Parameters.AddWithValue("@rootId", item.LibraryRootId);
        cmd.Parameters.AddWithValue("@path", item.FullPath);
        cmd.Parameters.AddWithValue("@name", item.Filename);
        cmd.Parameters.AddWithValue("@ext", item.Extension);
        cmd.Parameters.AddWithValue("@size", item.FileSize.HasValue ? item.FileSize.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@mtime", item.ModifiedAt.HasValue ? item.ModifiedAt.Value.ToString("o") : DBNull.Value);
        cmd.Parameters.AddWithValue("@is", item.IsScript ? 1 : 0);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    public async Task UpsertBatchAsync(IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0) return;
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = conn.BeginTransaction(deferred: false);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO media_files (library_root_id, full_path, filename, extension, file_size, modified_at, is_script)
                VALUES (@rootId, @path, @name, @ext, @size, @mtime, @is)
                ON CONFLICT(full_path) DO UPDATE SET
                    library_root_id = excluded.library_root_id,
                    filename = excluded.filename,
                    extension = excluded.extension,
                    file_hash = CASE
                        WHEN media_files.file_size IS NOT excluded.file_size
                          OR media_files.modified_at IS NOT excluded.modified_at
                        THEN NULL
                        ELSE media_files.file_hash
                    END,
                    duration_ms = CASE
                        WHEN media_files.file_size IS NOT excluded.file_size
                          OR media_files.modified_at IS NOT excluded.modified_at
                        THEN NULL
                        ELSE media_files.duration_ms
                    END,
                    file_size = excluded.file_size,
                    modified_at = excluded.modified_at,
                    missing_since = NULL
                """;
            var pRootId = cmd.Parameters.Add("@rootId", SqliteType.Integer);
            var pPath = cmd.Parameters.Add("@path", SqliteType.Text);
            var pName = cmd.Parameters.Add("@name", SqliteType.Text);
            var pExt = cmd.Parameters.Add("@ext", SqliteType.Text);
            var pSize = cmd.Parameters.Add("@size", SqliteType.Integer);
            var pMtime = cmd.Parameters.Add("@mtime", SqliteType.Text);
            var pIs = cmd.Parameters.Add("@is", SqliteType.Integer);
            await cmd.PrepareAsync();

            foreach (var item in items)
            {
                pRootId.Value = item.LibraryRootId;
                pPath.Value = item.FullPath;
                pName.Value = item.Filename;
                pExt.Value = item.Extension;
                pSize.Value = item.FileSize.HasValue ? item.FileSize.Value : DBNull.Value;
                pMtime.Value = item.ModifiedAt.HasValue ? item.ModifiedAt.Value.ToString("o") : DBNull.Value;
                pIs.Value = item.IsScript ? 1 : 0;
                await cmd.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    /// <summary>What the user would lose with the row. A script that a manual pairing or an offset uses counts too.</summary>
    private const string HasUserData = """
        (last_position_ms IS NOT NULL OR watched_at IS NOT NULL
        OR EXISTS (SELECT 1 FROM playback_history h WHERE h.media_file_id = media_files.id)
        OR EXISTS (SELECT 1 FROM playlist_items i WHERE i.media_file_id = media_files.id)
        OR EXISTS (SELECT 1 FROM pairings p WHERE (p.video_file_id = media_files.id OR p.script_file_id = media_files.id)
            AND (p.is_manual = 1 OR p.offset_ms <> 0))
        OR EXISTS (SELECT 1 FROM saved_offsets o WHERE (o.video_file_id = media_files.id OR o.script_file_id = media_files.id) AND o.offset_ms <> 0))
        """;

    public async Task DeleteByRootAsync(int rootId, IEnumerable<string> exceptPaths)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = conn.BeginTransaction(deferred: false);

        try
        {
            // Use temp table to hold paths to keep
            await using var createCmd = conn.CreateCommand();
            createCmd.CommandText = "CREATE TEMP TABLE _keep_paths (path TEXT)";
            await createCmd.ExecuteNonQueryAsync();

            // Batch insert paths in groups to stay within SQLite limits
            var pathList = exceptPaths.ToList();
            const int batchSize = 500;
            for (int i = 0; i < pathList.Count; i += batchSize)
            {
                var count = Math.Min(batchSize, pathList.Count - i);
                await using var insertCmd = conn.CreateCommand();
                var values = string.Join(",", Enumerable.Range(0, count).Select(idx => $"(@p{idx})"));
                insertCmd.CommandText = $"INSERT INTO _keep_paths (path) VALUES {values}";
                for (int j = 0; j < count; j++)
                    insertCmd.Parameters.AddWithValue($"@p{j}", pathList[i + j]);
                await insertCmd.ExecuteNonQueryAsync();
            }

            await using var deleteCmd = conn.CreateCommand();
            deleteCmd.CommandText = $"""
                DELETE FROM media_files
                WHERE library_root_id = @rootId
                AND full_path NOT IN (SELECT path FROM _keep_paths)
                AND NOT {HasUserData};
                UPDATE media_files SET missing_since = @now
                WHERE library_root_id = @rootId AND missing_since IS NULL
                AND full_path NOT IN (SELECT path FROM _keep_paths);
                DROP TABLE _keep_paths
                """;
            deleteCmd.Parameters.AddWithValue("@rootId", rootId);
            deleteCmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
            await deleteCmd.ExecuteNonQueryAsync();

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task DeleteByIdAsync(int id)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM media_files WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public Task MarkWatchedAsync(int id, DateTime? watchedAt) => MarkWatchedAsync([id], watchedAt);

    public Task MarkWatchedAsync(IReadOnlyCollection<int> ids, DateTime? watchedAt) => config.Writes.Run(async () =>
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_files SET watched_at = @watchedAt WHERE id IN (SELECT value FROM json_each(@ids))";
        cmd.Parameters.AddWithValue("@ids", $"[{string.Join(',', ids)}]");
        cmd.Parameters.AddWithValue("@watchedAt", watchedAt.HasValue ? watchedAt.Value.ToString("o") : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    });

    public Task SaveLastPositionAsync(int id, long? positionMs) => config.Writes.Run(async () =>
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_files SET last_position_ms = @pos WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@pos", positionMs.HasValue ? positionMs.Value : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    });

    public Task SaveDurationAsync(int id, long? fileSize, long durationMs) => config.Writes.Run(async () =>
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_files SET duration_ms = @duration WHERE id = @id AND file_size IS @size AND duration_ms IS NOT @duration";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@size", fileSize.HasValue ? fileSize.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@duration", durationMs);
        await cmd.ExecuteNonQueryAsync();
    });

    public async Task UpdateFileHashAsync(int id, string hash)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_files SET file_hash = @hash WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@hash", hash);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RelocateAsync(int id, string newFullPath)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();

        var newRootId = LibraryRootRepository.FindOwner(await LibraryRootRepository.ReadPathsAsync(conn), newFullPath)
            // Outside every library folder the next scan would delete the row and all its data.
            ?? throw new InvalidOperationException("Add its folder to the library first.");

        if (await GetByIdAsync(id) is { } row)
        {
            var ext = Path.GetExtension(newFullPath).ToLowerInvariant();
            if (!(row.IsScript ? LibraryIndexer.IsScriptFile(ext) : LibraryIndexer.IsVideoFile(ext))) // the next scan would remove it
                throw new InvalidOperationException(row.IsScript ? "Choose a script." : "Choose a video.");
            // A scan already found the moved file and made a new row of it: that one gets the data of this one.
            if (await GetByPathAsync(newFullPath) is { } scanned && scanned.Id != id && scanned.IsScript == row.IsScript
                // Renamed too: a move keeps the size and the time, so it is the same file and not another video.
                && (LibraryIndexer.PathComparer.Equals(scanned.Filename + scanned.Extension, row.Filename + row.Extension)
                    || row.FileSize > 0 && scanned.FileSize == row.FileSize && LibraryIndexer.IsSameTime(scanned, row)))
            {
                await MergeIntoAsync(id, scanned.Id);
                if (File.Exists(newFullPath))
                {
                    await using var found = conn.CreateCommand();
                    found.CommandText = "UPDATE media_files SET missing_since = NULL WHERE id = @id";
                    found.Parameters.AddWithValue("@id", scanned.Id);
                    await found.ExecuteNonQueryAsync();
                }
                return;
            }
        }

        long? fileSize = null;
        DateTime? modifiedAt = null;
        try
        {
            var info = new FileInfo(newFullPath);
            if (info.Exists)
            {
                fileSize = info.Length;
                modifiedAt = info.LastWriteTimeUtc;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE media_files
            SET full_path = @path,
                filename = @name,
                extension = @ext,
                library_root_id = @rootId,
                file_hash = NULL,
                duration_ms = NULL,
                file_size = @fileSize,
                modified_at = @modifiedAt,
                missing_since = CASE WHEN @fileSize IS NULL THEN missing_since END
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@path", newFullPath);
        cmd.Parameters.AddWithValue("@name", Path.GetFileNameWithoutExtension(newFullPath));
        cmd.Parameters.AddWithValue("@ext",  Path.GetExtension(newFullPath).ToLowerInvariant());
        cmd.Parameters.AddWithValue("@rootId", newRootId);
        cmd.Parameters.AddWithValue("@fileSize", fileSize.HasValue ? fileSize.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@modifiedAt", modifiedAt.HasValue ? modifiedAt.Value.ToString("o") : DBNull.Value);
        cmd.Parameters.AddWithValue("@id",   id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RenamePathAsync(int id, string newFullPath, int rootId)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE OR IGNORE media_files SET full_path = @path, library_root_id = @rootId WHERE id = @id";
        cmd.Parameters.AddWithValue("@rootId", rootId);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@path", newFullPath);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task ParkAsync(int id)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_files SET full_path = full_path || char(31) || id WHERE id = @id AND missing_since IS NOT NULL";
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public Task MergeIntoAsync(int id, int targetId) => MoveAsync([], [(id, targetId)]);

    public async Task<List<(int VideoId, int ScriptId)>> GetPairedScriptsAsync(IReadOnlyCollection<int> videoIds)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT video_file_id, script_file_id FROM pairings WHERE script_file_id IN " +
            $"(SELECT script_file_id FROM pairings WHERE video_file_id IN ({string.Join(',', videoIds)}))";
        await using var reader = await cmd.ExecuteReaderAsync();
        var pairs = new List<(int, int)>();
        while (await reader.ReadAsync()) pairs.Add((reader.GetInt32(0), reader.GetInt32(1)));
        return pairs;
    }

    public async Task MoveAsync(IReadOnlyCollection<(int Id, MediaItem To)> renamed, IReadOnlyCollection<(int Id, int TargetId)> merged)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = conn.BeginTransaction(deferred: false);
        // First every row that is at a new path now, also one that moves itself: two videos can swap. It stays as a
        // missing one, unless it gets a path below.
        foreach (var (id, to) in renamed)
        {
            await using var park = conn.CreateCommand();
            park.Transaction = transaction;
            park.CommandText = "UPDATE media_files SET full_path = full_path || char(31) || id, missing_since = COALESCE(missing_since, @now) WHERE full_path = @path AND id <> @id";
            park.Parameters.AddWithValue("@path", to.FullPath);
            park.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
            park.Parameters.AddWithValue("@id", id);
            await park.ExecuteNonQueryAsync();
        }
        foreach (var (id, to) in renamed)
        {
            await using var rename = conn.CreateCommand();
            rename.Transaction = transaction;
            rename.CommandText = """
                UPDATE media_files SET library_root_id = @root, full_path = @path, filename = @name, extension = @ext,
                    file_hash = CASE WHEN modified_at IS @time AND file_size IS @size THEN file_hash END,
                    file_size = @size, modified_at = @time, missing_since = NULL WHERE id = @id
                """;
            rename.Parameters.AddWithValue("@root", to.LibraryRootId);
            rename.Parameters.AddWithValue("@path", to.FullPath);
            rename.Parameters.AddWithValue("@name", to.Filename);
            rename.Parameters.AddWithValue("@ext", to.Extension);
            rename.Parameters.AddWithValue("@size", (object?)to.FileSize ?? DBNull.Value);
            rename.Parameters.AddWithValue("@time", (object?)to.ModifiedAt?.ToString("o") ?? DBNull.Value);
            rename.Parameters.AddWithValue("@id", id);
            await rename.ExecuteNonQueryAsync();
        }
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE media_files SET
                watched_at = COALESCE(watched_at, (SELECT watched_at FROM media_files WHERE id = @id)),
                last_position_ms = COALESCE(last_position_ms, (SELECT last_position_ms FROM media_files WHERE id = @id)),
                duration_ms = COALESCE(duration_ms, (SELECT duration_ms FROM media_files m WHERE m.id = @id AND m.file_size = media_files.file_size)),
                created_at = MIN(created_at, COALESCE((SELECT created_at FROM media_files WHERE id = @id), created_at))
            WHERE id = @target;
            UPDATE OR IGNORE playlist_items SET media_file_id = @target WHERE media_file_id = @id;
            UPDATE playback_history SET media_file_id = @target WHERE media_file_id = @id;
            UPDATE pairings SET offset_ms = (SELECT p.offset_ms FROM pairings p WHERE p.video_file_id = @id AND p.script_file_id = pairings.script_file_id)
            WHERE video_file_id = @target
              AND EXISTS (SELECT 1 FROM pairings p WHERE p.video_file_id = @id AND p.script_file_id = pairings.script_file_id
                AND (pairings.offset_ms = 0 OR (pairings.is_manual = 0 AND p.is_manual = 1 AND p.offset_ms <> 0)));
            UPDATE pairings SET is_manual = 0
            WHERE video_file_id = @target AND is_manual = 1
              AND script_file_id IN (SELECT id FROM media_files WHERE missing_since IS NOT NULL)
              AND EXISTS (SELECT 1 FROM pairings p JOIN media_files s ON s.id = p.script_file_id
                WHERE p.video_file_id = @id AND p.is_manual = 1 AND s.missing_since IS NULL);
            UPDATE pairings SET is_manual = 1, confidence = 1
            WHERE video_file_id = @target AND NOT EXISTS (SELECT 1 FROM pairings p WHERE p.video_file_id = @target AND p.is_manual = 1)
              AND EXISTS (SELECT 1 FROM pairings p WHERE p.video_file_id = @id AND p.script_file_id = pairings.script_file_id AND p.is_manual = 1);
            UPDATE OR IGNORE pairings SET video_file_id = @target
            WHERE video_file_id = @id AND NOT EXISTS (SELECT 1 FROM pairings p WHERE p.video_file_id = @target AND p.is_manual = 1);
            UPDATE pairings SET offset_ms = (SELECT p.offset_ms FROM pairings p WHERE p.script_file_id = @id AND p.video_file_id = pairings.video_file_id)
            WHERE script_file_id = @target
              AND EXISTS (SELECT 1 FROM pairings p WHERE p.script_file_id = @id AND p.video_file_id = pairings.video_file_id
                AND (pairings.offset_ms = 0 OR (pairings.is_manual = 0 AND p.is_manual = 1 AND p.offset_ms <> 0)));
            UPDATE pairings SET is_manual = 1, confidence = 1
            WHERE script_file_id = @target
              AND EXISTS (SELECT 1 FROM pairings p WHERE p.script_file_id = @id AND p.video_file_id = pairings.video_file_id AND p.is_manual = 1);
            UPDATE OR IGNORE pairings SET script_file_id = @target WHERE script_file_id = @id;
            DELETE FROM saved_offsets WHERE offset_ms = 0 AND video_file_id = @target
              AND script_file_id IN (SELECT script_file_id FROM saved_offsets WHERE video_file_id = @id AND offset_ms <> 0);
            DELETE FROM saved_offsets WHERE offset_ms = 0 AND script_file_id = @target
              AND video_file_id IN (SELECT video_file_id FROM saved_offsets WHERE script_file_id = @id AND offset_ms <> 0);
            UPDATE OR IGNORE saved_offsets SET video_file_id = @target WHERE video_file_id = @id;
            UPDATE OR IGNORE saved_offsets SET script_file_id = @target WHERE script_file_id = @id;
            DELETE FROM media_files WHERE id = @id;
            """;
        var pId = cmd.Parameters.Add("@id", SqliteType.Integer);
        var pTarget = cmd.Parameters.Add("@target", SqliteType.Integer);
        foreach (var (id, targetId) in merged)
        {
            if (id == targetId) continue;
            (pId.Value, pTarget.Value) = (id, targetId);
            await cmd.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    private async Task<List<MediaItem>> QueryAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);

        await using var reader = await cmd.ExecuteReaderAsync();
        var items = new List<MediaItem>();
        if (!await reader.ReadAsync()) return items;

        // Cache ordinals once for the result set
        var ord = new MediaItemOrdinals(reader);
        do
        {
            items.Add(ReadMediaItem(reader, ord));
        } while (await reader.ReadAsync());

        return items;
    }

    internal readonly record struct MediaItemOrdinals
    {
        public readonly int Id, LibraryRootId, FullPath, Filename, Extension,
            FileSize, ModifiedAt, DurationMs, IsScript, CreatedAt, WatchedAt, LastPositionMs, FileHash, MissingSince;

        public MediaItemOrdinals(SqliteDataReader reader)
        {
            Id = reader.GetOrdinal("id");
            LibraryRootId = reader.GetOrdinal("library_root_id");
            FullPath = reader.GetOrdinal("full_path");
            Filename = reader.GetOrdinal("filename");
            Extension = reader.GetOrdinal("extension");
            FileSize = reader.GetOrdinal("file_size");
            ModifiedAt = reader.GetOrdinal("modified_at");
            DurationMs = reader.GetOrdinal("duration_ms");
            IsScript = reader.GetOrdinal("is_script");
            CreatedAt = reader.GetOrdinal("created_at");
            WatchedAt = reader.GetOrdinal("watched_at");
            LastPositionMs = reader.GetOrdinal("last_position_ms");
            FileHash = reader.GetOrdinal("file_hash");
            MissingSince = reader.GetOrdinal("missing_since");
        }
    }

    internal static MediaItem ReadMediaItem(SqliteDataReader reader, MediaItemOrdinals ord) => new()
    {
        Id = reader.GetInt32(ord.Id),
        LibraryRootId = reader.GetInt32(ord.LibraryRootId),
        FullPath = reader.GetString(ord.FullPath),
        Filename = reader.GetString(ord.Filename),
        Extension = reader.GetString(ord.Extension),
        FileSize = reader.IsDBNull(ord.FileSize) ? null : reader.GetInt64(ord.FileSize),
        ModifiedAt = reader.IsDBNull(ord.ModifiedAt) ? null : SqliteDateParser.Parse(reader.GetString(ord.ModifiedAt)),
        DurationMs = reader.IsDBNull(ord.DurationMs) ? null : reader.GetInt64(ord.DurationMs),
        IsScript = reader.GetInt32(ord.IsScript) != 0,
        CreatedAt = SqliteDateParser.Parse(reader.GetString(ord.CreatedAt)),
        WatchedAt = reader.IsDBNull(ord.WatchedAt) ? null : SqliteDateParser.Parse(reader.GetString(ord.WatchedAt)),
        LastPositionMs = reader.IsDBNull(ord.LastPositionMs) ? null : reader.GetInt64(ord.LastPositionMs),
        FileHash = reader.IsDBNull(ord.FileHash) ? null : reader.GetString(ord.FileHash),
        MissingSince = reader.IsDBNull(ord.MissingSince) ? null : SqliteDateParser.Parse(reader.GetString(ord.MissingSince))
    };
}
