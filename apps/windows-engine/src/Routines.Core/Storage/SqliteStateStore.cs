using System.Text.Json;
using Microsoft.Data.Sqlite;
using Routines.Core.Engine;
using Routines.Core.Models;

namespace Routines.Core.Storage;

public sealed class SqliteStateStore : IStateStore, IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _dbLock = new(1, 1);

    public SqliteStateStore(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS baselines (
                    resource_key TEXT PRIMARY KEY,
                    action_name TEXT NOT NULL,
                    baseline_json TEXT NOT NULL,
                    captured_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS active_layers (
                    owner_id TEXT NOT NULL,
                    resource_key TEXT NOT NULL,
                    action_name TEXT NOT NULL,
                    priority INTEGER NOT NULL,
                    entered_at TEXT NOT NULL,
                    desired_json TEXT NOT NULL,
                    user_overridden INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (owner_id, resource_key)
                );
                CREATE TABLE IF NOT EXISTS always_allowed (
                    routine_id TEXT PRIMARY KEY,
                    allowed INTEGER NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS audit_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    timestamp_utc TEXT NOT NULL,
                    owner_id TEXT NOT NULL,
                    owner_name TEXT NOT NULL,
                    event_type TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    success INTEGER NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<ResourceBaseline?> GetBaselineAsync(string resourceKey, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT resource_key, action_name, baseline_json, captured_at FROM baselines WHERE resource_key = $k";
            cmd.Parameters.AddWithValue("$k", resourceKey);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;

            return new ResourceBaseline(
                reader.GetString(0),
                reader.GetString(1),
                JsonDocument.Parse(reader.GetString(2)).RootElement.Clone(),
                DateTimeOffset.Parse(reader.GetString(3)));
        }
        finally { _dbLock.Release(); }
    }

    public async Task SaveBaselineIfMissingAsync(ResourceBaseline baseline, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO baselines (resource_key, action_name, baseline_json, captured_at)
                VALUES ($k, $a, $v, $t)
                """;
            cmd.Parameters.AddWithValue("$k", baseline.ResourceKey);
            cmd.Parameters.AddWithValue("$a", baseline.ActionName);
            cmd.Parameters.AddWithValue("$v", baseline.BaselineValue.GetRawText());
            cmd.Parameters.AddWithValue("$t", baseline.CapturedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    public async Task DeleteBaselineAsync(string resourceKey, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM baselines WHERE resource_key = $k";
            cmd.Parameters.AddWithValue("$k", resourceKey);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    public async Task<IReadOnlyList<StateLayer>> GetAllLayersAsync(CancellationToken ct = default)
        => await QueryLayersAsync(null, null, ct);

    public async Task<IReadOnlyList<StateLayer>> GetLayersForResourceAsync(string resourceKey, CancellationToken ct = default)
        => await QueryLayersAsync("resource_key", resourceKey, ct);

    public async Task<IReadOnlyList<StateLayer>> GetLayersForOwnerAsync(string ownerId, CancellationToken ct = default)
        => await QueryLayersAsync("owner_id", ownerId, ct);

    private async Task<IReadOnlyList<StateLayer>> QueryLayersAsync(string? filterCol, string? filterVal, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = filterCol is null
                ? "SELECT owner_id, resource_key, action_name, priority, entered_at, desired_json, user_overridden FROM active_layers"
                : $"SELECT owner_id, resource_key, action_name, priority, entered_at, desired_json, user_overridden FROM active_layers WHERE {filterCol} = $v";
            if (filterVal is not null)
                cmd.Parameters.AddWithValue("$v", filterVal);

            var list = new List<StateLayer>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new StateLayer(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    DateTimeOffset.Parse(reader.GetString(4)),
                    JsonDocument.Parse(reader.GetString(5)).RootElement.Clone(),
                    reader.GetInt32(6) != 0));
            }
            return list;
        }
        finally { _dbLock.Release(); }
    }

    public async Task UpsertLayerAsync(StateLayer layer, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO active_layers (owner_id, resource_key, action_name, priority, entered_at, desired_json, user_overridden)
                VALUES ($o, $k, $a, $p, $t, $v, $u)
                ON CONFLICT(owner_id, resource_key) DO UPDATE SET
                    action_name = excluded.action_name,
                    priority = excluded.priority,
                    entered_at = excluded.entered_at,
                    desired_json = excluded.desired_json,
                    user_overridden = excluded.user_overridden
                """;
            cmd.Parameters.AddWithValue("$o", layer.OwnerId);
            cmd.Parameters.AddWithValue("$k", layer.ResourceKey);
            cmd.Parameters.AddWithValue("$a", layer.ActionName);
            cmd.Parameters.AddWithValue("$p", layer.Priority);
            cmd.Parameters.AddWithValue("$t", layer.EnteredAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$v", layer.DesiredValue.GetRawText());
            cmd.Parameters.AddWithValue("$u", layer.UserOverridden ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    public async Task MarkResourceUserOverriddenAsync(string resourceKey, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE active_layers SET user_overridden = 1 WHERE resource_key = $k";
            cmd.Parameters.AddWithValue("$k", resourceKey);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    public async Task DeleteLayerAsync(string ownerId, string resourceKey, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM active_layers WHERE owner_id = $o AND resource_key = $k";
            cmd.Parameters.AddWithValue("$o", ownerId);
            cmd.Parameters.AddWithValue("$k", resourceKey);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    public async Task<bool> IsAlwaysAllowedAsync(string routineId, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT allowed FROM always_allowed WHERE routine_id = $id";
            cmd.Parameters.AddWithValue("$id", routineId);
            var scalar = await cmd.ExecuteScalarAsync(ct);
            return scalar is long l && l != 0;
        }
        finally { _dbLock.Release(); }
    }

    public async Task SetAlwaysAllowedAsync(string routineId, bool allowed, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO always_allowed (routine_id, allowed, updated_at)
                VALUES ($id, $a, $t)
                ON CONFLICT(routine_id) DO UPDATE SET allowed = excluded.allowed, updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("$id", routineId);
            cmd.Parameters.AddWithValue("$a", allowed ? 1 : 0);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    public async Task AppendAuditAsync(string ownerId, string ownerName, string eventType, string summary, bool success = true, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO audit_log (timestamp_utc, owner_id, owner_name, event_type, summary, success)
                VALUES ($t, $oi, $on, $et, $s, $ok)
                """;
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$oi", ownerId);
            cmd.Parameters.AddWithValue("$on", ownerName);
            cmd.Parameters.AddWithValue("$et", eventType);
            cmd.Parameters.AddWithValue("$s", summary);
            cmd.Parameters.AddWithValue("$ok", success ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _dbLock.Release(); }
    }

    public async Task<IReadOnlyList<AuditEntry>> GetRecentAuditAsync(int limit = 100, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, timestamp_utc, owner_id, owner_name, event_type, summary, success FROM audit_log ORDER BY id DESC LIMIT $lim";
            cmd.Parameters.AddWithValue("$lim", limit);
            var list = new List<AuditEntry>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new AuditEntry(
                    reader.GetInt64(0),
                    DateTimeOffset.Parse(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt32(6) != 0));
            }
            return list;
        }
        finally { _dbLock.Release(); }
    }

    public void Dispose() => _dbLock.Dispose();
}
