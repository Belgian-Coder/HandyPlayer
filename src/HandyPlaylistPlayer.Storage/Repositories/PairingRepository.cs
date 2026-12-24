using HandyPlaylistPlayer.Core.Models;
using Microsoft.Data.Sqlite;

namespace HandyPlaylistPlayer.Storage.Repositories;

public class PairingRepository(DatabaseConfig config) : HandyPlaylistPlayer.Core.Interfaces.IPairingRepository
{
    public async Task<Pairing?> GetForVideoAsync(int videoFileId)
    {
        await config.Writes.Pending.ConfigureAwait(false); // a choice made just before is part of the answer
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, video_file_id, script_file_id, is_manual, confidence, offset_ms
            FROM pairings WHERE video_file_id = @vid
              AND script_file_id NOT IN (SELECT id FROM media_files WHERE missing_since IS NOT NULL)
            ORDER BY is_manual DESC, confidence DESC
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@vid", videoFileId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new Pairing
        {
            Id = reader.GetInt32(0),
            VideoFileId = reader.GetInt32(1),
            ScriptFileId = reader.GetInt32(2),
            IsManual = reader.GetInt32(3) != 0,
            Confidence = reader.GetDouble(4),
            OffsetMs = reader.IsDBNull(5) ? 0 : reader.GetInt32(5)
        };
    }

    public async Task<List<int>> GetVideoIdsForScriptAsync(int scriptFileId)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT video_file_id FROM pairings WHERE script_file_id = @sid";
        cmd.Parameters.AddWithValue("@sid", scriptFileId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var ids = new List<int>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetInt32(0));
        return ids;
    }

    public async Task<HashSet<int>> GetPairedVideoIdsAsync()
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT video_file_id FROM pairings
            WHERE script_file_id NOT IN (SELECT id FROM media_files WHERE missing_since IS NOT NULL)
              AND video_file_id NOT IN (SELECT id FROM media_files WHERE missing_since IS NOT NULL)
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        var ids = new HashSet<int>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetInt32(0));
        return ids;
    }

    public async Task<Dictionary<int, Pairing>> GetAllPairingsAsync()
    {
        await config.Writes.Pending.ConfigureAwait(false); // a choice made just before is part of the answer
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, video_file_id, script_file_id, is_manual, confidence, offset_ms
            FROM pairings ORDER BY script_file_id IN (SELECT id FROM media_files WHERE missing_since IS NOT NULL),
                is_manual DESC, confidence DESC
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        var result = new Dictionary<int, Pairing>();
        while (await reader.ReadAsync())
        {
            var videoId = reader.GetInt32(1);
            // Keep only the best pairing per video (manual > highest confidence)
            if (!result.ContainsKey(videoId))
            {
                result[videoId] = new Pairing
                {
                    Id = reader.GetInt32(0),
                    VideoFileId = videoId,
                    ScriptFileId = reader.GetInt32(2),
                    IsManual = reader.GetInt32(3) != 0,
                    Confidence = reader.GetDouble(4),
                    OffsetMs = reader.IsDBNull(5) ? 0 : reader.GetInt32(5)
                };
            }
        }
        return result;
    }

    // The window asks for these two: in the write queue they do not hold it up while a scan has the database.
    public Task UpsertAsync(int videoFileId, int scriptFileId, bool isManual, double confidence = 1.0) =>
        config.Writes.Run(() => UpsertNowAsync(videoFileId, scriptFileId, isManual, confidence));

    private async Task UpsertNowAsync(int videoFileId, int scriptFileId, bool isManual, double confidence)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = conn.BeginTransaction(deferred: false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        // A chosen script is the only one of its video. The offsets of the others are kept in saved_offsets.
        cmd.CommandText = """
            DELETE FROM pairings
            WHERE @manual = 1 AND video_file_id = @vid AND script_file_id <> @sid;
            INSERT INTO pairings (video_file_id, script_file_id, is_manual, confidence)
            VALUES (@vid, @sid, @manual, @conf)
            ON CONFLICT(video_file_id, script_file_id) DO UPDATE SET
                is_manual = excluded.is_manual,
                confidence = excluded.confidence
            """;
        cmd.Parameters.AddWithValue("@vid", videoFileId);
        cmd.Parameters.AddWithValue("@sid", scriptFileId);
        cmd.Parameters.AddWithValue("@manual", isManual ? 1 : 0);
        cmd.Parameters.AddWithValue("@conf", confidence);
        await cmd.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<bool> UpdateOffsetAsync(int videoFileId, int scriptFileId, int offsetMs)
    {
        var found = false;
        await config.Writes.Run(async () => found = await UpdateOffsetNowAsync(videoFileId, scriptFileId, offsetMs)).ConfigureAwait(false);
        return found;
    }

    private async Task<bool> UpdateOffsetNowAsync(int videoFileId, int scriptFileId, int offsetMs)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE pairings SET offset_ms = @offset
            WHERE video_file_id = @vid AND script_file_id = @sid
            """;
        cmd.Parameters.AddWithValue("@offset", offsetMs);
        cmd.Parameters.AddWithValue("@vid", videoFileId);
        cmd.Parameters.AddWithValue("@sid", scriptFileId);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task ReplaceAutoPairingsAsync(IReadOnlyList<Pairing> pairings)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = conn.BeginTransaction(deferred: false);
        try
        {
            // An offset that was saved since the scan read the pairs is newer than the one in the list.
            var offsets = new Dictionary<(int, int), int>();
            var confidences = new Dictionary<(int, int), double>();
            await using (var offsetCmd = conn.CreateCommand())
            {
                offsetCmd.Transaction = transaction;
                offsetCmd.CommandText = "SELECT video_file_id, script_file_id, offset_ms, confidence FROM pairings WHERE is_manual = 0";
                await using var reader = await offsetCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    offsets[(reader.GetInt32(0), reader.GetInt32(1))] = reader.GetInt32(2);
                    confidences[(reader.GetInt32(0), reader.GetInt32(1))] = reader.GetDouble(3);
                }
            }

            // Only what is different: every scan wrote all pairs again, and the player had to wait for that.
            var wanted = pairings.Select(p => (p.VideoFileId, p.ScriptFileId)).ToHashSet();
            var old = offsets.Keys.Where(pair => !wanted.Contains(pair)).ToList();
            if (old.Count > 0)
            {
                await using var deleteCmd = conn.CreateCommand();
                deleteCmd.Transaction = transaction;
                // The offset of a pair with a missing video or script must still be there when the file is back.
                deleteCmd.CommandText = """
                    DELETE FROM pairings WHERE is_manual = 0 AND video_file_id = @vid AND script_file_id = @sid
                      AND (offset_ms = 0 OR NOT EXISTS (SELECT 1 FROM media_files WHERE id IN (@vid, @sid) AND missing_since IS NOT NULL))
                    """;
                var pOldVid = deleteCmd.Parameters.Add("@vid", SqliteType.Integer);
                var pOldSid = deleteCmd.Parameters.Add("@sid", SqliteType.Integer);
                foreach (var (vid, sid) in old)
                {
                    (pOldVid.Value, pOldSid.Value) = (vid, sid);
                    await deleteCmd.ExecuteNonQueryAsync();
                }
            }

            pairings = pairings.Where(p => !confidences.TryGetValue((p.VideoFileId, p.ScriptFileId), out var confidence) || confidence != p.Confidence).ToList();
            if (pairings.Count > 0)
            {
                await using var insertCmd = conn.CreateCommand();
                insertCmd.Transaction = transaction;
                insertCmd.CommandText = """
                    INSERT INTO pairings (video_file_id, script_file_id, is_manual, confidence, offset_ms)
                    SELECT @vid, @sid, 0, @conf, @offset
                    WHERE EXISTS (SELECT 1 FROM media_files WHERE id = @vid)
                      AND EXISTS (SELECT 1 FROM media_files WHERE id = @sid)
                      AND NOT EXISTS (SELECT 1 FROM pairings p JOIN media_files s ON s.id = p.script_file_id
                          WHERE p.video_file_id = @vid AND p.is_manual = 1 AND s.missing_since IS NULL)
                    ON CONFLICT(video_file_id, script_file_id) DO UPDATE SET
                        confidence = excluded.confidence,
                        offset_ms = excluded.offset_ms
                    WHERE is_manual = 0
                    """;
                var pVid = insertCmd.Parameters.Add("@vid", SqliteType.Integer);
                var pSid = insertCmd.Parameters.Add("@sid", SqliteType.Integer);
                var pConf = insertCmd.Parameters.Add("@conf", SqliteType.Real);
                var pOffset = insertCmd.Parameters.Add("@offset", SqliteType.Integer);
                await insertCmd.PrepareAsync();

                foreach (var pairing in pairings)
                {
                    pVid.Value = pairing.VideoFileId;
                    pSid.Value = pairing.ScriptFileId;
                    pConf.Value = pairing.Confidence;
                    pOffset.Value = offsets.GetValueOrDefault((pairing.VideoFileId, pairing.ScriptFileId), pairing.OffsetMs);
                    await insertCmd.ExecuteNonQueryAsync();
                }
            }

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task ClearAutoPairingsAsync()
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM pairings WHERE is_manual = 0";
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeleteForVideoAsync(int videoFileId)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM pairings WHERE video_file_id = @vid";
        cmd.Parameters.AddWithValue("@vid", videoFileId);
        await cmd.ExecuteNonQueryAsync();
    }
}
