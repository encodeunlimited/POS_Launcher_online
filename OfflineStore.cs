using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace POS_launcher;

public sealed class LearnedPathEntry
{
    public string Host { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Path { get; init; } = "";
    public string Source { get; init; } = "";
    public int Hits { get; init; }
    public string UpdatedAt { get; init; } = "";
}

public sealed class QueuedTransaction
{
    public long Id { get; init; }
    public string ClientTxId { get; init; } = "";
    public string Method { get; init; } = "POST";
    public string PathAndQuery { get; init; } = "/";
    public string ContentType { get; init; } = "application/x-www-form-urlencoded";
    public string? AcceptHeader { get; init; }
    public bool IsHtmx { get; init; }
    public byte[] Body { get; init; } = Array.Empty<byte>();
    public string Summary { get; init; } = "";
    public string Status { get; init; } = "pending";
    public int RetryCount { get; init; }
    public string? LastError { get; init; }
    public string CreatedAt { get; init; } = "";
    public string? SyncedAt { get; init; }
}

/// <summary>
/// Thread-safe SQLite persistence for cached HTTP responses and the durable
/// FIFO offline transaction queue.
/// </summary>
public sealed class OfflineStore : IDisposable
{
    private readonly string _connectionString;
    private readonly object _lock = new();
    private bool _disposed;

    public string DbPath { get; }

    public OfflineStore(string? dbPath = null)
    {
        DbPath = string.IsNullOrWhiteSpace(dbPath)
            ? Path.Combine(AppContext.BaseDirectory, "offline_sync.db")
            : dbPath;

        string? dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS http_cache (
    cache_key TEXT PRIMARY KEY,
    status_code INTEGER NOT NULL,
    content_type TEXT NOT NULL,
    body BLOB NOT NULL,
    updated_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS tx_queue (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    client_tx_id TEXT UNIQUE NOT NULL,
    method TEXT NOT NULL,
    path_and_query TEXT NOT NULL,
    content_type TEXT NOT NULL,
    accept_header TEXT,
    is_htmx INTEGER NOT NULL DEFAULT 0,
    body BLOB NOT NULL,
    summary TEXT,
    status TEXT NOT NULL DEFAULT 'pending',
    retry_count INTEGER NOT NULL DEFAULT 0,
    last_error TEXT,
    created_at TEXT NOT NULL,
    synced_at TEXT
);

CREATE INDEX IF NOT EXISTS idx_tx_queue_status_id ON tx_queue(status, id);

CREATE TABLE IF NOT EXISTS kv_meta (
    key TEXT PRIMARY KEY,
    value TEXT
);

CREATE TABLE IF NOT EXISTS learned_paths (
    host TEXT NOT NULL,
    kind TEXT NOT NULL,
    path TEXT NOT NULL,
    source TEXT NOT NULL,
    hits INTEGER NOT NULL DEFAULT 1,
    updated_at TEXT NOT NULL,
    PRIMARY KEY (host, kind, path)
);";
            cmd.ExecuteNonQuery();
        }
    }

    public void SaveCache(string key, int statusCode, string contentType, byte[] body)
    {
        if (_disposed) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO http_cache (cache_key, status_code, content_type, body, updated_at)
VALUES ($key, $status, $ct, $body, $updated)
ON CONFLICT(cache_key) DO UPDATE SET
    status_code = excluded.status_code,
    content_type = excluded.content_type,
    body = excluded.body,
    updated_at = excluded.updated_at;";
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$status", statusCode);
            cmd.Parameters.AddWithValue("$ct", contentType);
            cmd.Parameters.AddWithValue("$body", body);
            cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public bool TryGetCache(string key, out int statusCode, out string contentType, out byte[] body)
    {
        statusCode = 0;
        contentType = "application/octet-stream";
        body = Array.Empty<byte>();
        if (_disposed) return false;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT status_code, content_type, body FROM http_cache WHERE cache_key = $key LIMIT 1;";
            cmd.Parameters.AddWithValue("$key", key);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return false;

            statusCode = reader.GetInt32(0);
            contentType = reader.IsDBNull(1) ? "application/octet-stream" : reader.GetString(1);
            body = reader.IsDBNull(2) ? Array.Empty<byte>() : (byte[])reader.GetValue(2);
            return true;
        }
    }

    public void ClearHttpCache()
    {
        if (_disposed) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM http_cache;";
            cmd.ExecuteNonQuery();
        }
    }

    public QueuedTransaction EnqueueTransaction(
        string method,
        string pathAndQuery,
        string contentType,
        string? acceptHeader,
        bool isHtmx,
        byte[] body,
        string summary)
    {
        string clientTxId = Guid.NewGuid().ToString("N");
        string createdAt = DateTime.UtcNow.ToString("O");

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO tx_queue (client_tx_id, method, path_and_query, content_type, accept_header, is_htmx, body, summary, status, retry_count, created_at)
VALUES ($cid, $method, $path, $ct, $accept, $htmx, $body, $summary, 'pending', 0, $created);
SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$cid", clientTxId);
            cmd.Parameters.AddWithValue("$method", method);
            cmd.Parameters.AddWithValue("$path", pathAndQuery);
            cmd.Parameters.AddWithValue("$ct", string.IsNullOrWhiteSpace(contentType) ? "application/x-www-form-urlencoded" : contentType);
            cmd.Parameters.AddWithValue("$accept", (object?)acceptHeader ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$htmx", isHtmx ? 1 : 0);
            cmd.Parameters.AddWithValue("$body", body);
            cmd.Parameters.AddWithValue("$summary", summary);
            cmd.Parameters.AddWithValue("$created", createdAt);

            long id = Convert.ToInt64(cmd.ExecuteScalar());
            return new QueuedTransaction
            {
                Id = id,
                ClientTxId = clientTxId,
                Method = method,
                PathAndQuery = pathAndQuery,
                ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/x-www-form-urlencoded" : contentType,
                AcceptHeader = acceptHeader,
                IsHtmx = isHtmx,
                Body = body,
                Summary = summary,
                Status = "pending",
                RetryCount = 0,
                CreatedAt = createdAt
            };
        }
    }

    public List<QueuedTransaction> GetPendingTransactions()
    {
        var list = new List<QueuedTransaction>();
        if (_disposed) return list;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT id, client_tx_id, method, path_and_query, content_type, accept_header, is_htmx, body, summary, status, retry_count, last_error, created_at, synced_at
FROM tx_queue
WHERE status = 'pending'
ORDER BY id ASC;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadTransaction(reader));
            }
        }
        return list;
    }

    public List<QueuedTransaction> GetRecentTransactions(int limit = 200)
    {
        var list = new List<QueuedTransaction>();
        if (_disposed) return list;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT id, client_tx_id, method, path_and_query, content_type, accept_header, is_htmx, body, summary, status, retry_count, last_error, created_at, synced_at
FROM tx_queue
ORDER BY id DESC
LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadTransaction(reader));
            }
        }
        return list;
    }

    public (int Pending, int Failed, int Synced) GetCounts()
    {
        if (_disposed) return (0, 0, 0);

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT
    COALESCE(SUM(CASE WHEN status = 'pending' THEN 1 ELSE 0 END), 0),
    COALESCE(SUM(CASE WHEN status = 'failed' THEN 1 ELSE 0 END), 0),
    COALESCE(SUM(CASE WHEN status = 'synced' THEN 1 ELSE 0 END), 0)
FROM tx_queue;";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
            }
            return (0, 0, 0);
        }
    }

    public void MarkSynced(long id)
    {
        if (_disposed) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
UPDATE tx_queue
SET status = 'synced', last_error = NULL, synced_at = $syncedAt
WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$syncedAt", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public void MarkError(long id, string error, bool markFailed)
    {
        if (_disposed) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
UPDATE tx_queue
SET retry_count = retry_count + 1,
    last_error = $err,
    status = CASE WHEN $failed = 1 THEN 'failed' ELSE 'pending' END
WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$err", error.Length > 500 ? error[..500] : error);
            cmd.Parameters.AddWithValue("$failed", markFailed ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public void RetryFailed(long? id = null)
    {
        if (_disposed) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (id.HasValue)
            {
                cmd.CommandText = "UPDATE tx_queue SET status = 'pending', retry_count = 0, last_error = NULL WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", id.Value);
            }
            else
            {
                cmd.CommandText = "UPDATE tx_queue SET status = 'pending', retry_count = 0, last_error = NULL WHERE status = 'failed';";
            }
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteTransaction(long id)
    {
        if (_disposed) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM tx_queue WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetMeta(string key, string value)
    {
        if (_disposed) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO kv_meta (key, value) VALUES ($k, $v)
ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    public string? GetMeta(string key)
    {
        if (_disposed) return null;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM kv_meta WHERE key = $k LIMIT 1;";
            cmd.Parameters.AddWithValue("$k", key);
            var val = cmd.ExecuteScalar();
            return val == null || val == DBNull.Value ? null : Convert.ToString(val);
        }
    }

    public void RecordLearnedPath(string host, string kind, string path, string source)
    {
        if (_disposed || string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(path)) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO learned_paths (host, kind, path, source, hits, updated_at)
VALUES ($host, $kind, $path, $source, 1, $updated)
ON CONFLICT(host, kind, path) DO UPDATE SET
    source = excluded.source,
    hits = learned_paths.hits + 1,
    updated_at = excluded.updated_at;";
            cmd.Parameters.AddWithValue("$host", host.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$path", path);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public void ReplaceMetaPaths(string host, string kind, IEnumerable<string> paths, string source)
    {
        if (_disposed || string.IsNullOrWhiteSpace(host)) return;
        string normalizedHost = host.ToLowerInvariant();
        string now = DateTime.UtcNow.ToString("O");

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM learned_paths WHERE host = $host AND kind = $kind;";
                del.Parameters.AddWithValue("$host", normalizedHost);
                del.Parameters.AddWithValue("$kind", kind);
                del.ExecuteNonQuery();
            }

            foreach (var p in paths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = @"
INSERT INTO learned_paths (host, kind, path, source, hits, updated_at)
VALUES ($host, $kind, $path, $source, 1, $updated);";
                ins.Parameters.AddWithValue("$host", normalizedHost);
                ins.Parameters.AddWithValue("$kind", kind);
                ins.Parameters.AddWithValue("$path", p);
                ins.Parameters.AddWithValue("$source", source);
                ins.Parameters.AddWithValue("$updated", now);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<string> GetLearnedPaths(string host, string kind)
    {
        var list = new List<string>();
        if (_disposed || string.IsNullOrWhiteSpace(host)) return list;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT path FROM learned_paths WHERE host = $host AND kind = $kind ORDER BY path ASC;";
            cmd.Parameters.AddWithValue("$host", host.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$kind", kind);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(reader.GetString(0));
            }
        }
        return list;
    }

    public List<LearnedPathEntry> GetAllLearnedPaths(string? host = null)
    {
        var list = new List<LearnedPathEntry>();
        if (_disposed) return list;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(host))
            {
                cmd.CommandText = "SELECT host, kind, path, source, hits, updated_at FROM learned_paths ORDER BY host, kind, path;";
            }
            else
            {
                cmd.CommandText = "SELECT host, kind, path, source, hits, updated_at FROM learned_paths WHERE host = $host ORDER BY kind, path;";
                cmd.Parameters.AddWithValue("$host", host.ToLowerInvariant());
            }

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new LearnedPathEntry
                {
                    Host = reader.GetString(0),
                    Kind = reader.GetString(1),
                    Path = reader.GetString(2),
                    Source = reader.GetString(3),
                    Hits = reader.GetInt32(4),
                    UpdatedAt = reader.GetString(5)
                });
            }
        }
        return list;
    }

    public void ClearLearnedPaths(string? host = null)
    {
        if (_disposed) return;
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(host))
            {
                cmd.CommandText = "DELETE FROM learned_paths;";
            }
            else
            {
                cmd.CommandText = "DELETE FROM learned_paths WHERE host = $host;";
                cmd.Parameters.AddWithValue("$host", host.ToLowerInvariant());
            }
            cmd.ExecuteNonQuery();
        }
    }

    private static QueuedTransaction ReadTransaction(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ClientTxId = r.GetString(1),
        Method = r.GetString(2),
        PathAndQuery = r.GetString(3),
        ContentType = r.GetString(4),
        AcceptHeader = r.IsDBNull(5) ? null : r.GetString(5),
        IsHtmx = r.GetInt32(6) != 0,
        Body = r.IsDBNull(7) ? Array.Empty<byte>() : (byte[])r.GetValue(7),
        Summary = r.IsDBNull(8) ? "" : r.GetString(8),
        Status = r.GetString(9),
        RetryCount = r.GetInt32(10),
        LastError = r.IsDBNull(11) ? null : r.GetString(11),
        CreatedAt = r.GetString(12),
        SyncedAt = r.IsDBNull(13) ? null : r.GetString(13)
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { SqliteConnection.ClearAllPools(); } catch { }
    }
}
