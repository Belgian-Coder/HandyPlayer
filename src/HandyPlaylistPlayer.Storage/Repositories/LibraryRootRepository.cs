using System.Globalization;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Data.Sqlite;

namespace HandyPlaylistPlayer.Storage.Repositories;

public class LibraryRootRepository(DatabaseConfig config) : HandyPlaylistPlayer.Core.Interfaces.ILibraryRootRepository
{
    public async Task<List<LibraryRoot>> GetAllAsync()
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, path, label, is_enabled, last_scan, status FROM library_roots ORDER BY label, path";
        await using var reader = await cmd.ExecuteReaderAsync();
        var roots = new List<LibraryRoot>();
        while (await reader.ReadAsync())
        {
            var status = reader.GetString(5);
            var isUnfinished = status.StartsWith(LibraryRoot.Unfinished, StringComparison.Ordinal);
            roots.Add(new LibraryRoot
            {
                Id = reader.GetInt32(0),
                Path = reader.GetString(1),
                Label = reader.IsDBNull(2) ? null : reader.GetString(2),
                IsEnabled = reader.GetInt32(3) != 0,
                LastScan = reader.IsDBNull(4) ? null : DateTime.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                Status = isUnfinished ? status[LibraryRoot.Unfinished.Length..] : status,
                IsUnfinished = isUnfinished
            });
        }
        return roots;
    }

    public async Task<int> AddAsync(string path, string? label = null)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO library_roots (path, label) VALUES (@path, @label) RETURNING id";
        cmd.Parameters.AddWithValue("@path", path);
        cmd.Parameters.AddWithValue("@label", (object?)label ?? DBNull.Value);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    public async Task RemoveAsync(int id)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var transaction = conn.BeginTransaction(deferred: false);

        // Files that also lie under another library folder move to that one, so their data survives.
        var others = (await ReadPathsAsync(conn, transaction)).Where(r => r.Id != id).ToList();
        var moves = new List<(int FileId, int RootId)>();
        await using (var fileCmd = conn.CreateCommand())
        {
            fileCmd.Transaction = transaction;
            fileCmd.CommandText = "SELECT id, full_path FROM media_files WHERE library_root_id = @id";
            fileCmd.Parameters.AddWithValue("@id", id);
            await using var reader = await fileCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (FindOwner(others, reader.GetString(1)) is { } owner)
                    moves.Add((reader.GetInt32(0), owner));
            }
        }

        foreach (var (fileId, rootId) in moves)
        {
            await using var moveCmd = conn.CreateCommand();
            moveCmd.Transaction = transaction;
            moveCmd.CommandText = "UPDATE media_files SET library_root_id = @rootId WHERE id = @fileId";
            moveCmd.Parameters.AddWithValue("@rootId", rootId);
            moveCmd.Parameters.AddWithValue("@fileId", fileId);
            await moveCmd.ExecuteNonQueryAsync();
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM library_roots WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    internal static async Task<List<(int Id, string Path)>> ReadPathsAsync(
        SqliteConnection conn, SqliteTransaction? transaction = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT id, path FROM library_roots";
        await using var reader = await cmd.ExecuteReaderAsync();
        var roots = new List<(int Id, string Path)>();
        while (await reader.ReadAsync())
            roots.Add((reader.GetInt32(0), reader.GetString(1)));
        return roots;
    }

    /// <summary>The library folder that holds the file (longest matching directory prefix), or null.</summary>
    internal static int? FindOwner(IEnumerable<(int Id, string Path)> roots, string fullPath)
    {
        var target = System.IO.Path.GetFullPath(fullPath);
        int? owner = null;
        var bestLen = -1;
        foreach (var (rootId, rootPath) in roots)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) continue;

            var normalizedRoot = System.IO.Path.GetFullPath(rootPath)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (target.StartsWith(normalizedRoot + System.IO.Path.DirectorySeparatorChar,
                    OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                && normalizedRoot.Length > bestLen)
            {
                bestLen = normalizedRoot.Length;
                owner = rootId;
            }
        }
        return owner;
    }

    public async Task UpdateStatusAsync(int id, string status, DateTime? lastScan = null)
    {
        await using var conn = new SqliteConnection(config.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE library_roots SET status = @status, last_scan = COALESCE(@scan, last_scan) WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@scan", lastScan.HasValue ? lastScan.Value.ToString("o") : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }
}
