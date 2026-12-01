using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Security;

namespace OpenClaw.Core.Memory;

public sealed class SqliteMemoryStore : IMemoryStore, ISessionSnapshotSource, IMemoryNoteSearch, IMemoryNoteCatalog, IMemoryRetentionStore, ISessionAdminStore, ISessionSearchStore, IBackgroundSessionStore, IDisposable
{
    private readonly string _dbPath;
    private readonly bool _enableFtsRequested;
    private bool _ftsEnabled;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator;
    private readonly bool _enableVectors;
    private readonly ILogger? _logger;
    private readonly IRedactionPipeline? _redaction;

    public SqliteMemoryStore(string dbPath, bool enableFts)
        : this(dbPath, enableFts, embeddingGenerator: null, enableVectors: false, logger: null)
    {
    }

    public SqliteMemoryStore(string dbPath, bool enableFts,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator = null,
        bool enableVectors = false,
        ILogger? logger = null,
        IRedactionPipeline? redaction = null)
    {
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        _enableFtsRequested = enableFts;
        _embeddingGenerator = embeddingGenerator;
        _enableVectors = enableVectors && embeddingGenerator is not null;
        _logger = logger;
        _redaction = redaction;

        var dir = Path.GetDirectoryName(Path.GetFullPath(_dbPath));
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        Initialize();
    }

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = _dbPath,
        Cache = SqliteCacheMode.Shared,
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    private void Initialize()
    {
        using var conn = new SqliteConnection(ConnectionString);
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA foreign_keys=ON;

                CREATE TABLE IF NOT EXISTS sessions (
                  id TEXT PRIMARY KEY,
                  json TEXT NOT NULL,
                  updated_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS session_search_state (
                  session_id TEXT PRIMARY KEY, channel_id TEXT NOT NULL, sender_id TEXT NOT NULL,
                  turns INTEGER NOT NULL, prefix_bytes INTEGER NOT NULL, digest BLOB NOT NULL
                );

                CREATE TRIGGER IF NOT EXISTS sessions_delete_search_state AFTER DELETE ON sessions BEGIN
                  DELETE FROM session_search_state WHERE session_id = old.id;
                END;

                CREATE TABLE IF NOT EXISTS notes (
                  key TEXT PRIMARY KEY,
                  content TEXT NOT NULL,
                  updated_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS branches (
                  branch_id TEXT PRIMARY KEY,
                  session_id TEXT NOT NULL,
                  name TEXT NOT NULL,
                  json TEXT NOT NULL,
                  updated_at INTEGER NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_sessions_updated_at ON sessions(updated_at);
                CREATE INDEX IF NOT EXISTS idx_branches_updated_at ON branches(updated_at);
                """;
            cmd.ExecuteNonQuery();
        }

        using var indexCheck = conn.CreateCommand();
        indexCheck.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE name = 'notes_fts');";
        if (_enableFtsRequested || (long)indexCheck.ExecuteScalar()! != 0)
        {
            try
            {
                InitializeSearchIndex(conn);
                _ftsEnabled = _enableFtsRequested;
            }
            catch (SqliteException ex)
            {
                _logger?.LogWarning(ex, "SQLite full-text search initialization failed. Using transcript search.");
                // Avoid another write-lock timeout when a different process owns the database.
                if (ex.SqliteErrorCode is not (5 or 6))
                    TryDetachSearchTriggers(conn);
            }
        }

        if (_enableVectors)
        {
            try
            {
                using var vecCmd = conn.CreateCommand();
                vecCmd.CommandText = "ALTER TABLE notes ADD COLUMN embedding BLOB;";
                vecCmd.ExecuteNonQuery();
            }
            catch
            {
                // Column already exists — safe to ignore
            }
        }
    }

    private void TryDetachSearchTriggers(SqliteConnection conn)
    {
        // A rolled-back migration can leave triggers that reference an unavailable index.
        try
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DROP TRIGGER IF EXISTS notes_ai;
                DROP TRIGGER IF EXISTS notes_ad;
                DROP TRIGGER IF EXISTS notes_au;
                DROP TRIGGER IF EXISTS notes_au_v2;
                DROP TRIGGER IF EXISTS sessions_delete_search_rows;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        catch (SqliteException ex)
        {
            _logger?.LogWarning(ex, "Could not detach SQLite search triggers. Writes using the damaged index may fail.");
        }
    }

    private void InitializeSearchIndex(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE VIRTUAL TABLE IF NOT EXISTS notes_fts USING fts5(key, content);
            CREATE VIRTUAL TABLE IF NOT EXISTS session_turns_fts USING fts5(session_id, channel_id, sender_id, role, content, timestamp UNINDEXED);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE name = 'notes_au_v2');";
        if ((long)cmd.ExecuteScalar()! == 0)
        {
            // Older triggers used the FTS5 external-content delete command on a regular table.
            cmd.CommandText = """
                DROP TRIGGER IF EXISTS notes_ai;
                DROP TRIGGER IF EXISTS notes_ad;
                DROP TRIGGER IF EXISTS notes_au;
                DELETE FROM notes_fts;
                INSERT INTO notes_fts(rowid, key, content) SELECT rowid, key, content FROM notes;
                CREATE TRIGGER notes_ai AFTER INSERT ON notes BEGIN
                  INSERT INTO notes_fts(rowid, key, content) VALUES(new.rowid, new.key, new.content);
                END;
                CREATE TRIGGER notes_ad AFTER DELETE ON notes BEGIN
                  DELETE FROM notes_fts WHERE rowid = old.rowid;
                END;
                CREATE TRIGGER notes_au_v2 AFTER UPDATE OF key, content ON notes
                WHEN new.key <> old.key OR new.content <> old.content BEGIN
                  DELETE FROM notes_fts WHERE rowid = old.rowid;
                  INSERT INTO notes_fts(rowid, key, content) VALUES(new.rowid, new.key, new.content);
                END;
                """;
            cmd.ExecuteNonQuery();
        }

        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE name = 'sessions_delete_search_rows');";
        if ((long)cmd.ExecuteScalar()! == 0)
        {
            cmd.CommandText = "DELETE FROM session_turns_fts WHERE session_id NOT IN (SELECT id FROM sessions);";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = """
            CREATE TRIGGER IF NOT EXISTS sessions_delete_search_rows AFTER DELETE ON sessions BEGIN
              DELETE FROM session_turns_fts WHERE session_id = old.id;
            END;
            """;
        cmd.ExecuteNonQuery();
        if (_enableFtsRequested)
        {
            // Sessions saved with FTS disabled (and pre-migration rows) have no index checkpoint.
            cmd.CommandText = "SELECT json, id FROM sessions WHERE json_valid(json) AND id NOT IN (SELECT session_id FROM session_search_state);";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                Session? session;
                try
                {
                    session = JsonSerializer.Deserialize(reader.GetString(0), CoreJsonContext.Default.Session);
                }
                catch (JsonException ex)
                {
                    _logger?.LogWarning(ex, "Skipping unreadable session during search index migration.");
                    continue;
                }
                if (session is null || session.Id != reader.GetString(1) || !HasIndexableTranscript(session))
                {
                    _logger?.LogWarning("Skipping invalid transcript for session {SessionId} during index migration.", reader.GetString(1));
                    continue;
                }
                SyncSessionSearchIndex(conn, tx, session);
            }
        }
        tx.Commit();
    }

    private static bool HasIndexableTranscript(Session session)
        => session.Id is not null && session.ChannelId is not null && session.SenderId is not null &&
           session.History is not null && session.History.All(static turn =>
               turn?.Role is not null && (turn.ToolCalls is null || turn.ToolCalls.All(static call => call is not null)));

    public IAsyncEnumerable<Session> ReadSnapshotsAsync(DateTimeOffset? since, CancellationToken ct)
        => ReadSnapshotsAsync(since, null, ct);

    private async IAsyncEnumerable<Session> ReadSnapshotsAsync(DateTimeOffset? since, SessionSearchQuery? filter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = since is null ? "SELECT json FROM sessions;" : "SELECT json FROM sessions WHERE updated_at >= $since;";
        if (since is { } cutoff) command.Parameters.AddWithValue("$since", cutoff.ToUnixTimeSeconds());
        if (!string.IsNullOrWhiteSpace(filter?.ChannelId) || !string.IsNullOrWhiteSpace(filter?.SenderId))
        {
            connection.CreateCollation("ORDINAL_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
            command.CommandText = """
                SELECT json FROM sessions WHERE CASE WHEN json_valid(json) THEN
                  ($channel IS NULL OR json_extract(json, '$.channelId') = $channel COLLATE ORDINAL_NOCASE)
                  AND ($sender IS NULL OR json_extract(json, '$.senderId') = $sender COLLATE ORDINAL_NOCASE)
                END;
                """;
            command.Parameters.AddWithValue("$channel", string.IsNullOrWhiteSpace(filter.ChannelId) ? DBNull.Value : filter.ChannelId);
            command.Parameters.AddWithValue("$sender", string.IsNullOrWhiteSpace(filter.SenderId) ? DBNull.Value : filter.SenderId);
        }
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            Session? snapshot;
            try { snapshot = JsonSerializer.Deserialize(reader.GetString(0), CoreJsonContext.Default.Session); }
            catch (JsonException ex) { _logger?.LogWarning(ex, "Skipping an unreadable capture snapshot."); continue; }
            if (snapshot is not null && (filter is null || HasIndexableTranscript(snapshot)))
                yield return snapshot;
        }
    }

    public async ValueTask<Session?> GetSessionAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM sessions WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", sessionId);

        var json = await cmd.ExecuteScalarAsync(ct) as string;
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize(json, CoreJsonContext.Default.Session);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "A persisted sqlite session row is corrupt or unreadable; consult the returned corruption error for recovery details");
            throw new MemoryStoreCorruptionException(
                $"Session '{sessionId}' could not be loaded because its persisted sqlite state is corrupt.",
                sessionId,
                $"{_dbPath}#sessions/{sessionId}",
                ex);
        }
    }

    public async ValueTask SaveSessionAsync(Session session, CancellationToken ct)
    {
        if (session is null)
            throw new ArgumentNullException(nameof(session));

        var persistedSession = _redaction?.RedactSession(session) ?? session;
        var json = JsonSerializer.Serialize(persistedSession, CoreJsonContext.Default.Session);
        var updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        using var tx = conn.BeginTransaction();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO sessions(id, json, updated_at)
            VALUES($id, $json, $updated_at)
            ON CONFLICT(id) DO UPDATE SET
              json=excluded.json,
              updated_at=excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$id", session.Id);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.Parameters.AddWithValue("$updated_at", updatedAt);

        await cmd.ExecuteNonQueryAsync(ct);
        if (_ftsEnabled)
        {
            SyncSessionSearchIndex(conn, tx, persistedSession);
        }
        else
        {
            cmd.CommandText = "DELETE FROM session_search_state WHERE session_id = $id;";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        tx.Commit();
    }

    public ValueTask<IReadOnlyList<Session>> ListBackgroundRunnableSessionsAsync(int limit, CancellationToken ct)
        => ListBackgroundSessionsAsync(limit, null, recoveryOrder: false, ct);

    public ValueTask<IReadOnlyList<Session>> ListBackgroundRecoveryPageAsync(int limit, string? afterSessionId, CancellationToken ct)
        => ListBackgroundSessionsAsync(limit, afterSessionId, recoveryOrder: true, ct);

    private async ValueTask<IReadOnlyList<Session>> ListBackgroundSessionsAsync(int limit, string? afterSessionId, bool recoveryOrder, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 500);
        var sessions = new List<Session>();

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = recoveryOrder
            ? """
                SELECT json FROM sessions
                WHERE ($after IS NULL OR id > $after COLLATE BINARY)
                  AND CASE WHEN json_valid(json) THEN
                    json_type(json, '$.backgroundRun') = 'object'
                    AND json_extract(json, '$.runState') IN (1, 2)
                    ELSE 0 END
                ORDER BY id COLLATE BINARY ASC;
                """
            : "SELECT json FROM sessions ORDER BY updated_at ASC;";
        if (recoveryOrder) cmd.Parameters.AddWithValue("$after", (object?)afterSessionId ?? DBNull.Value);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            Session? session;
            try
            {
                var json = reader.GetString(0);
                session = JsonSerializer.Deserialize(json, CoreJsonContext.Default.Session);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (JsonException ex)
            {
                _logger?.LogWarning(ex, "Skipping corrupt session row during background recovery scan");
                session = null;
            }
            catch (InvalidOperationException ex)
            {
                _logger?.LogWarning(ex, "Skipping corrupt session row during background recovery scan");
                session = null;
            }

            if (session is { BackgroundRun: not null, RunState: SessionRunState.Running or SessionRunState.Continuing })
                sessions.Add(session);
            // The reader streams the indexed ID range; stop as soon as a full valid page is read.
            // Invalid rows can be skipped without prematurely ending recovery.
            if (recoveryOrder && sessions.Count == limit) break;
        }
        if (recoveryOrder) return sessions;

        return sessions.OrderBy(static s => s.BackgroundRun?.LastContinuedAtUtc ?? s.LastActiveAt)
            .Take(limit).ToArray();
    }
    
    public async ValueTask DeleteSessionAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return;

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await DeleteSessionsByIdAsync(conn, [sessionId], ct);
    }

    public async ValueTask<string?> LoadNoteAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT content FROM notes WHERE key = $key LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", key);

        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async ValueTask SaveNoteAsync(string key, string content, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("key must be set.", nameof(key));

        content = _redaction?.Redact(content) ?? content ?? "";
        var updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO notes(key, content, updated_at)
            VALUES($key, $content, $updated_at)
            ON CONFLICT(key) DO UPDATE SET
              content=excluded.content,
              updated_at=excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$content", content);
        cmd.Parameters.AddWithValue("$updated_at", updatedAt);

        await cmd.ExecuteNonQueryAsync(ct);

        if (_enableVectors && _embeddingGenerator is not null)
        {
            try
            {
                var embeddingResult = await _embeddingGenerator.GenerateAsync([content], cancellationToken: ct);
                if (embeddingResult is { Count: > 0 })
                {
                    var blob = SerializeEmbedding(embeddingResult[0]);
                    await using var vecCmd = conn.CreateCommand();
                    vecCmd.CommandText = "UPDATE notes SET embedding = $embedding WHERE key = $key;";
                    vecCmd.Parameters.AddWithValue("$embedding", blob);
                    vecCmd.Parameters.AddWithValue("$key", key);
                    await vecCmd.ExecuteNonQueryAsync(ct);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to generate embedding for note '{Key}'", key);
            }
        }
    }

    public async ValueTask DeleteNoteAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM notes WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", key);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask<IReadOnlyList<string>> ListNotesWithPrefixAsync(string prefix, CancellationToken ct)
    {
        prefix ??= "";

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key FROM notes WHERE key LIKE $prefix || '%' ORDER BY key LIMIT 500;";
        cmd.Parameters.AddWithValue("$prefix", prefix);

        var results = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }

    public async ValueTask<IReadOnlyList<MemoryNoteHit>> SearchNotesAsync(string query, string? prefix, int limit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
            return [];

        prefix ??= "";
        limit = Math.Clamp(limit, 1, 50);

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        if (_ftsEnabled)
        {
            if (_enableVectors && _embeddingGenerator is not null)
            {
                // Generate query embedding
                float[]? queryEmbedding = null;
                try
                {
                    var qEmb = await _embeddingGenerator.GenerateAsync([query], cancellationToken: ct);
                    if (qEmb is { Count: > 0 })
                        queryEmbedding = qEmb[0].Vector.ToArray();
                }
                catch { /* fall through to FTS-only */ }

                if (queryEmbedding is not null)
                {
                    var widerLimit = Math.Min(limit * 5, 100);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"""
                        SELECT n.key, n.content, n.updated_at, bm25(notes_fts) AS rank, n.embedding
                        FROM notes_fts
                        JOIN notes n ON n.key = notes_fts.key
                        WHERE notes_fts MATCH $q
                          AND n.key LIKE $prefix || '%'
                        ORDER BY rank ASC, n.updated_at DESC
                        LIMIT $limit;
                        """;
                    cmd.Parameters.AddWithValue("$q", query);
                    cmd.Parameters.AddWithValue("$prefix", prefix);
                    cmd.Parameters.AddWithValue("$limit", widerLimit);

                    var candidates = new List<(string Key, string Content, DateTimeOffset UpdatedAt, double Bm25, byte[]? EmbeddingBlob)>();
                    try
                    {
                        await using var reader = await cmd.ExecuteReaderAsync(ct);
                        while (await reader.ReadAsync(ct))
                        {
                            var embBlob = reader.IsDBNull(4) ? null : (byte[])reader.GetValue(4);
                            candidates.Add((
                                reader.GetString(0),
                                reader.GetString(1),
                                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)),
                                reader.GetDouble(3),
                                embBlob
                            ));
                        }
                    }
                    catch (SqliteException)
                    {
                        // Malformed FTS5 query syntax; treat as no matches.
                        return [];
                    }

                    if (candidates.Count == 0)
                        return [];

                    // Normalize BM25 scores (they're negative, lower = better)
                    var minBm25 = candidates.Min(c => c.Bm25);
                    var maxBm25 = candidates.Max(c => c.Bm25);
                    var bm25Range = maxBm25 - minBm25;

                    var scored = candidates.Select(c =>
                    {
                        var bm25Norm = bm25Range > 0 ? 1.0 - (c.Bm25 - minBm25) / bm25Range : 1.0;
                        var embFloats = DeserializeEmbedding(c.EmbeddingBlob);
                        var cosine = embFloats is not null
                            ? (double)CosineSimilarity(queryEmbedding.AsSpan(), embFloats.AsSpan())
                            : 0.0;
                        var combined = embFloats is not null
                            ? bm25Norm * 0.4 + cosine * 0.6
                            : bm25Norm; // FTS-only score for candidates without embeddings

                        return new MemoryNoteHit
                        {
                            Key = c.Key,
                            Content = c.Content,
                            UpdatedAt = c.UpdatedAt,
                            Score = (float)combined
                        };
                    })
                    .OrderByDescending(h => h.Score)
                    .Take(limit)
                    .ToList();

                    return scored;
                }
            }

            // Standard FTS search (no vectors or embedding generation failed)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT n.key, n.content, n.updated_at, bm25(notes_fts) AS rank
                    FROM notes_fts
                    JOIN notes n ON n.key = notes_fts.key
                    WHERE notes_fts MATCH $q
                      AND n.key LIKE $prefix || '%'
                    ORDER BY rank ASC, n.updated_at DESC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$q", query);
                cmd.Parameters.AddWithValue("$prefix", prefix);
                cmd.Parameters.AddWithValue("$limit", limit);

                var hits = new List<MemoryNoteHit>();
                try
                {
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        var key = reader.GetString(0);
                        var content = reader.GetString(1);
                        var updatedAt = reader.GetInt64(2);
                        var rank = reader.GetDouble(3);

                        hits.Add(new MemoryNoteHit
                        {
                            Key = key,
                            Content = content,
                            UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(updatedAt),
                            Score = (float)(-rank)
                        });
                    }
                }
                catch (SqliteException)
                {
                    return [];
                }
                return hits;
            }
        }
        else
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT key, content, updated_at
                FROM notes
                WHERE key LIKE $prefix || '%'
                  AND (key LIKE '%' || $q || '%' OR content LIKE '%' || $q || '%')
                ORDER BY updated_at DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$q", query);
            cmd.Parameters.AddWithValue("$prefix", prefix);
            cmd.Parameters.AddWithValue("$limit", limit);

            var hits = new List<MemoryNoteHit>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                hits.Add(new MemoryNoteHit
                {
                    Key = reader.GetString(0),
                    Content = reader.GetString(1),
                    UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)),
                    Score = 1.0f
                });
            }
            return hits;
        }
    }

    public async ValueTask<IReadOnlyList<MemoryNoteCatalogEntry>> ListNotesAsync(string prefix, int limit, CancellationToken ct)
    {
        prefix ??= "";
        limit = Math.Clamp(limit, 1, 500);

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT key, content, updated_at
            FROM notes
            WHERE key LIKE $prefix || '%'
            ORDER BY updated_at DESC, key ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$prefix", prefix);
        cmd.Parameters.AddWithValue("$limit", limit);

        var items = new List<MemoryNoteCatalogEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var content = reader.GetString(1);
            items.Add(new MemoryNoteCatalogEntry
            {
                Key = reader.GetString(0),
                PreviewContent = content.Length <= 4_096 ? content : content[..4_096] + "…",
                UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2))
            });
        }

        return items;
    }

    public async ValueTask<MemoryNoteCatalogEntry?> GetNoteEntryAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT key, content, updated_at
            FROM notes
            WHERE key = $key
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$key", key);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        var content = reader.GetString(1);
        return new MemoryNoteCatalogEntry
        {
            Key = reader.GetString(0),
            PreviewContent = content.Length <= 4_096 ? content : content[..4_096] + "…",
            UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2))
        };
    }

    public async ValueTask SaveBranchAsync(SessionBranch branch, CancellationToken ct)
    {
        if (branch is null)
            throw new ArgumentNullException(nameof(branch));

        var persistedBranch = _redaction?.RedactBranch(branch) ?? branch;
        var json = JsonSerializer.Serialize(persistedBranch, CoreJsonContext.Default.SessionBranch);
        var updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO branches(branch_id, session_id, name, json, updated_at)
            VALUES($bid, $sid, $name, $json, $updated_at)
            ON CONFLICT(branch_id) DO UPDATE SET
              session_id=excluded.session_id,
              name=excluded.name,
              json=excluded.json,
              updated_at=excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$bid", branch.BranchId);
        cmd.Parameters.AddWithValue("$sid", branch.SessionId);
        cmd.Parameters.AddWithValue("$name", branch.Name);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.Parameters.AddWithValue("$updated_at", updatedAt);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask<SessionBranch?> LoadBranchAsync(string branchId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branchId))
            return null;

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM branches WHERE branch_id = $bid LIMIT 1;";
        cmd.Parameters.AddWithValue("$bid", branchId);

        var json = await cmd.ExecuteScalarAsync(ct) as string;
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize(json, CoreJsonContext.Default.SessionBranch);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Persisted sqlite branch row for {BranchId} is corrupt or unreadable", branchId);
            throw new InvalidDataException($"Branch '{branchId}' could not be loaded because its persisted sqlite state is corrupt.", ex);
        }
    }

    public async ValueTask<IReadOnlyList<SessionBranch>> ListBranchesAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return [];

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM branches WHERE session_id = $sid ORDER BY updated_at DESC LIMIT 200;";
        cmd.Parameters.AddWithValue("$sid", sessionId);

        var list = new List<SessionBranch>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var json = reader.GetString(0);
            var b = JsonSerializer.Deserialize(json, CoreJsonContext.Default.SessionBranch);
            if (b is not null)
                list.Add(b);
        }

        return list;
    }

    public async ValueTask DeleteBranchAsync(string branchId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branchId))
            return;

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM branches WHERE branch_id = $bid;";
        cmd.Parameters.AddWithValue("$bid", branchId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask<RetentionSweepResult> SweepAsync(
        RetentionSweepRequest request,
        IReadOnlySet<string> protectedSessionIds,
        CancellationToken ct)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));
        protectedSessionIds ??= new HashSet<string>(StringComparer.Ordinal);

        var result = new RetentionSweepResult
        {
            StartedAtUtc = request.NowUtc,
            DryRun = request.DryRun
        };

        var remaining = Math.Max(1, request.MaxItems);

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        remaining = await SweepSessionsAsync(conn, request, protectedSessionIds, result, remaining, ct);
        if (remaining > 0)
            remaining = await SweepBranchesAsync(conn, request, result, remaining, ct);

        if (remaining <= 0)
            result.MaxItemsLimitReached = true;

        if (request.ArchiveEnabled && !request.DryRun)
        {
            var purgeResult = MemoryRetentionArchive.PurgeExpiredArchives(
                request.ArchivePath,
                request.NowUtc,
                request.ArchiveRetentionDays,
                ct);

            result.ArchivePurgedFiles = purgeResult.DeletedFiles;
            result.ArchivePurgeErrors = purgeResult.Errors;
            foreach (var error in purgeResult.ErrorMessages)
            {
                if (result.Errors.Count >= 16)
                    break;
                result.Errors.Add(error);
            }
        }

        result.CompletedAtUtc = DateTimeOffset.UtcNow;
        return result;
    }

    public async ValueTask<RetentionStoreStats> GetRetentionStatsAsync(CancellationToken ct)
    {
        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM sessions) AS sessions_count,
              (SELECT COUNT(*) FROM branches) AS branches_count;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return new RetentionStoreStats
            {
                Backend = "sqlite",
                PersistedSessions = 0,
                PersistedBranches = 0
            };
        }

        return new RetentionStoreStats
        {
            Backend = "sqlite",
            PersistedSessions = reader.GetInt64(0),
            PersistedBranches = reader.GetInt64(1)
        };
    }

    private async ValueTask<int> SweepSessionsAsync(
        SqliteConnection conn,
        RetentionSweepRequest request,
        IReadOnlySet<string> protectedSessionIds,
        RetentionSweepResult result,
        int remaining,
        CancellationToken ct)
    {
        if (remaining <= 0)
            return 0;

        var cutoff = request.SessionExpiresBeforeUtc.ToUnixTimeSeconds();
        var scanLimit = Math.Min(Math.Max(remaining * 4, remaining), 20_000);
        var pendingDeletes = new List<string>(capacity: Math.Min(remaining, 256));

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, json
            FROM sessions
            WHERE updated_at < $cutoff
            ORDER BY updated_at ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        cmd.Parameters.AddWithValue("$limit", scanLimit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (remaining <= 0)
            {
                result.MaxItemsLimitReached = true;
                break;
            }

            ct.ThrowIfCancellationRequested();

            var sessionId = reader.GetString(0);
            var payloadJson = reader.GetString(1);

            Session? session;
            try
            {
                session = JsonSerializer.Deserialize(payloadJson, CoreJsonContext.Default.Session);
            }
            catch
            {
                session = null;
            }

            if (session is null)
            {
                result.SkippedCorruptSessionItems++;
                continue;
            }

            if (protectedSessionIds.Contains(sessionId))
            {
                result.SkippedProtectedSessions++;
                continue;
            }

            if (session.LastActiveAt >= request.SessionExpiresBeforeUtc)
                continue;

            result.EligibleSessions++;
            remaining--;

            if (request.DryRun)
                continue;

            if (request.ArchiveEnabled)
            {
                try
                {
                    await MemoryRetentionArchive.ArchivePayloadAsync(
                        request.ArchivePath,
                        request.NowUtc,
                        kind: "sessions",
                        sessionId,
                        request.SessionExpiresBeforeUtc,
                        sourceBackend: "sqlite",
                        payloadJson,
                        ct);
                    result.ArchivedSessions++;
                }
                catch (Exception ex)
                {
                    if (result.Errors.Count < 16)
                        result.Errors.Add($"Failed to archive session '{sessionId}': {ex.Message}");
                    continue;
                }
            }

            pendingDeletes.Add(sessionId);
        }

        if (pendingDeletes.Count > 0)
        {
            result.DeletedSessions += await DeleteSessionsByIdAsync(conn, pendingDeletes, ct);
        }

        return remaining;
    }

    private async ValueTask<int> SweepBranchesAsync(
        SqliteConnection conn,
        RetentionSweepRequest request,
        RetentionSweepResult result,
        int remaining,
        CancellationToken ct)
    {
        if (remaining <= 0)
            return 0;

        var cutoffIso = request.BranchExpiresBeforeUtc.ToString("O");
        var scanLimit = Math.Min(Math.Max(remaining * 4, remaining), 20_000);
        var pendingDeletes = new List<string>(capacity: Math.Min(remaining, 256));

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT branch_id, json
            FROM branches
            WHERE json_extract(json, '$.createdAt') < $cutoff
            ORDER BY json_extract(json, '$.createdAt') ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$cutoff", cutoffIso);
        cmd.Parameters.AddWithValue("$limit", scanLimit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (remaining <= 0)
            {
                result.MaxItemsLimitReached = true;
                break;
            }

            ct.ThrowIfCancellationRequested();

            var branchId = reader.GetString(0);
            var payloadJson = reader.GetString(1);

            SessionBranch? branch;
            try
            {
                branch = JsonSerializer.Deserialize(payloadJson, CoreJsonContext.Default.SessionBranch);
            }
            catch
            {
                branch = null;
            }

            if (branch is null)
            {
                result.SkippedCorruptBranchItems++;
                continue;
            }

            if (branch.CreatedAt >= request.BranchExpiresBeforeUtc)
                continue;

            result.EligibleBranches++;
            remaining--;

            if (request.DryRun)
                continue;

            if (request.ArchiveEnabled)
            {
                try
                {
                    await MemoryRetentionArchive.ArchivePayloadAsync(
                        request.ArchivePath,
                        request.NowUtc,
                        kind: "branches",
                        branchId,
                        request.BranchExpiresBeforeUtc,
                        sourceBackend: "sqlite",
                        payloadJson,
                        ct);
                    result.ArchivedBranches++;
                }
                catch (Exception ex)
                {
                    if (result.Errors.Count < 16)
                        result.Errors.Add($"Failed to archive branch '{branchId}': {ex.Message}");
                    continue;
                }
            }

            pendingDeletes.Add(branchId);
        }

        if (pendingDeletes.Count > 0)
            result.DeletedBranches += await DeleteBranchesByIdAsync(conn, pendingDeletes, ct);

        return remaining;
    }

    private static async ValueTask<int> DeleteSessionsByIdAsync(
        SqliteConnection conn,
        IReadOnlyList<string> ids,
        CancellationToken ct)
    {
        return await DeleteByIdInBatchesAsync(conn, ids, ct, static (cmd, id) =>
        {
            cmd.CommandText = "DELETE FROM sessions WHERE id = $id;";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", id);
        });
    }

    private static async ValueTask<int> DeleteBranchesByIdAsync(
        SqliteConnection conn,
        IReadOnlyList<string> ids,
        CancellationToken ct)
    {
        return await DeleteByIdInBatchesAsync(conn, ids, ct, static (cmd, id) =>
        {
            cmd.CommandText = "DELETE FROM branches WHERE branch_id = $id;";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", id);
        });
    }

    private static async ValueTask<int> DeleteByIdInBatchesAsync(
        SqliteConnection conn,
        IReadOnlyList<string> ids,
        CancellationToken ct,
        Action<SqliteCommand, string> configureCommand)
    {
        if (ids.Count == 0)
            return 0;

        var deleted = 0;
        const int batchSize = 100;

        for (var i = 0; i < ids.Count; i += batchSize)
        {
            var count = Math.Min(batchSize, ids.Count - i);

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;

            for (var j = 0; j < count; j++)
            {
                configureCommand(cmd, ids[i + j]);
                deleted += await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }

        return deleted;
    }

    internal static byte[] SerializeEmbedding(Embedding<float> embedding)
    {
        var vector = embedding.Vector;
        return MemoryMarshal.AsBytes(vector.Span).ToArray();
    }

    internal static float[]? DeserializeEmbedding(byte[]? blob)
    {
        if (blob is null || blob.Length == 0 || blob.Length % sizeof(float) != 0)
            return null;
        var floats = new float[blob.Length / sizeof(float)];
        Buffer.BlockCopy(blob, 0, floats, 0, blob.Length);
        return floats;
    }

    internal static float CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0f;

        float dot = 0, normA = 0, normB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }

        var denom = MathF.Sqrt(normA) * MathF.Sqrt(normB);
        return denom == 0f ? 0f : dot / denom;
    }

    public async Task BackfillEmbeddingsAsync(int batchSize = 50, CancellationToken ct = default)
    {
        if (!_enableVectors || _embeddingGenerator is null)
            return;

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        while (!ct.IsCancellationRequested)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, content FROM notes WHERE embedding IS NULL LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", batchSize);

            var batch = new List<(string Key, string Content)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                batch.Add((reader.GetString(0), reader.GetString(1)));

            if (batch.Count == 0)
                break;

            var updates = new List<(string Key, byte[] Embedding)>(batch.Count);

            foreach (var (key, content) in batch)
            {
                try
                {
                    var result = await _embeddingGenerator.GenerateAsync([content], cancellationToken: ct);
                    if (result is { Count: > 0 })
                    {
                        updates.Add((key, SerializeEmbedding(result[0])));
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Backfill embedding failed for note '{Key}'", key);
                }
            }

            if (updates.Count == 0)
                continue;

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
            await using var updateCmd = conn.CreateCommand();
            updateCmd.Transaction = tx;
            updateCmd.CommandText = "UPDATE notes SET embedding = $embedding WHERE key = $key;";
            var embeddingParam = updateCmd.Parameters.Add("$embedding", SqliteType.Blob);
            var keyParam = updateCmd.Parameters.Add("$key", SqliteType.Text);

            foreach (var update in updates)
            {
                embeddingParam.Value = update.Embedding;
                keyParam.Value = update.Key;
                await updateCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
    }

    public void Dispose()
    {
        // Clear only the pool for this instance's database, not all pools globally.
        using var conn = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(conn);
    }

    // ── ISessionAdminStore ────────────────────────────────────────────────

    public async ValueTask<PagedSessionList> ListSessionsAsync(
        int page, int pageSize, SessionListQuery query, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync(ct);

        // Build a filtered count + paged query
        var where = new System.Text.StringBuilder("WHERE 1=1");
        if (!string.IsNullOrEmpty(query.ChannelId))
            where.Append(" AND json_extract(json,'$.channelId') = $channelId");
        if (!string.IsNullOrEmpty(query.SenderId))
            where.Append(" AND json_extract(json,'$.senderId') = $senderId");
        if (query.FromUtc is not null)
            where.Append(" AND json_extract(json,'$.lastActiveAt') >= $fromUtc");
        if (query.ToUtc is not null)
            where.Append(" AND json_extract(json,'$.lastActiveAt') <= $toUtc");
        if (query.State is not null)
            where.Append(" AND (json_extract(json,'$.state') = $stateInt OR json_extract(json,'$.state') = $stateText)");
        if (!string.IsNullOrEmpty(query.Search))
            where.Append(" AND (id LIKE $search OR json_extract(json,'$.channelId') LIKE $search OR json_extract(json,'$.senderId') LIKE $search)");
        if (!string.IsNullOrEmpty(query.OwnerAccountId))
            where.Append(" AND json_extract(json,'$.ownerAccountId') = $ownerAccountId");

        await using var countCmd = conn.CreateCommand();
        countCmd.CommandText = $"SELECT COUNT(*) FROM sessions {where}";
        if (!string.IsNullOrEmpty(query.ChannelId)) countCmd.Parameters.AddWithValue("$channelId", query.ChannelId);
        if (!string.IsNullOrEmpty(query.SenderId)) countCmd.Parameters.AddWithValue("$senderId", query.SenderId);
        if (query.FromUtc is not null) countCmd.Parameters.AddWithValue("$fromUtc", query.FromUtc.Value.ToString("O"));
        if (query.ToUtc is not null) countCmd.Parameters.AddWithValue("$toUtc", query.ToUtc.Value.ToString("O"));
        if (query.State is not null)
        {
            countCmd.Parameters.AddWithValue("$stateInt", (int)query.State.Value);
            countCmd.Parameters.AddWithValue("$stateText", query.State.Value.ToString());
        }
        if (!string.IsNullOrEmpty(query.Search)) countCmd.Parameters.AddWithValue("$search", $"%{query.Search}%");
        if (!string.IsNullOrEmpty(query.OwnerAccountId)) countCmd.Parameters.AddWithValue("$ownerAccountId", query.OwnerAccountId);

        var total = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct) ?? 0);
        var skip = (page - 1) * pageSize;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT json FROM sessions {where}
            ORDER BY json_extract(json,'$.lastActiveAt') DESC, id ASC
            LIMIT $limit OFFSET $offset;
            """;
        if (!string.IsNullOrEmpty(query.ChannelId)) cmd.Parameters.AddWithValue("$channelId", query.ChannelId);
        if (!string.IsNullOrEmpty(query.SenderId)) cmd.Parameters.AddWithValue("$senderId", query.SenderId);
        if (query.FromUtc is not null) cmd.Parameters.AddWithValue("$fromUtc", query.FromUtc.Value.ToString("O"));
        if (query.ToUtc is not null) cmd.Parameters.AddWithValue("$toUtc", query.ToUtc.Value.ToString("O"));
        if (query.State is not null)
        {
            cmd.Parameters.AddWithValue("$stateInt", (int)query.State.Value);
            cmd.Parameters.AddWithValue("$stateText", query.State.Value.ToString());
        }
        if (!string.IsNullOrEmpty(query.Search)) cmd.Parameters.AddWithValue("$search", $"%{query.Search}%");
        if (!string.IsNullOrEmpty(query.OwnerAccountId)) cmd.Parameters.AddWithValue("$ownerAccountId", query.OwnerAccountId);
        cmd.Parameters.AddWithValue("$limit", pageSize);
        cmd.Parameters.AddWithValue("$offset", skip);

        var items = new List<SessionSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var session = JsonSerializer.Deserialize(reader.GetString(0), CoreJsonContext.Default.Session);
            if (session is null) continue;
            items.Add(new SessionSummary
            {
                Id = session.Id,
                ChannelId = session.ChannelId,
                SenderId = session.SenderId,
                StableSessionId = session.StableSessionBinding?.ExternalSessionId,
                StableSessionNamespace = session.StableSessionBinding?.Namespace,
                StableSessionOwnerKey = session.StableSessionBinding?.OwnerKey,
                CreatedAt = session.CreatedAt,
                LastActiveAt = session.LastActiveAt,
                State = session.State,
                HistoryTurns = session.History.Count,
                TotalInputTokens = session.TotalInputTokens,
                TotalOutputTokens = session.TotalOutputTokens,
                TotalCacheReadTokens = session.TotalCacheReadTokens,
                TotalCacheWriteTokens = session.TotalCacheWriteTokens,
                RunState = session.RunState,
                BackgroundRunObjective = session.BackgroundRun?.Objective,
                BackgroundContinuationCount = session.BackgroundRun?.ContinuationCount ?? 0,
                IsActive = false,
                OwnerAccountId = session.OwnerAccountId
            });
        }

        return new PagedSessionList
        {
            Page = page,
            PageSize = pageSize,
            HasMore = total > skip + pageSize,
            Items = items
        };
    }

    public async ValueTask<SessionSearchResult> SearchSessionsAsync(SessionSearchQuery query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query.Text))
            return new SessionSearchResult { Query = query, Items = [] };

        if (_ftsEnabled)
        {
            await using var conn = new SqliteConnection(ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            var sql = new System.Text.StringBuilder("""
                SELECT session_id, channel_id, sender_id, role, timestamp, snippet(session_turns_fts, 4, '<<', '>>', '...', 16), bm25(session_turns_fts) AS rank
                FROM session_turns_fts
                WHERE session_turns_fts MATCH $q
                """);
            if (!string.IsNullOrWhiteSpace(query.ChannelId))
                sql.AppendLine("  AND channel_id = $channelId");
            if (!string.IsNullOrWhiteSpace(query.SenderId))
                sql.AppendLine("  AND sender_id = $senderId");
            if (query.FromUtc is not null)
                sql.AppendLine("  AND timestamp >= $fromUtc");
            if (query.ToUtc is not null)
                sql.AppendLine("  AND timestamp <= $toUtc");
            sql.AppendLine();
            sql.AppendLine("ORDER BY rank ASC");
            sql.AppendLine("LIMIT $limit;");
            cmd.CommandText = sql.ToString();
            cmd.Parameters.AddWithValue("$q", query.Text);
            if (!string.IsNullOrWhiteSpace(query.ChannelId))
                cmd.Parameters.AddWithValue("$channelId", query.ChannelId);
            if (!string.IsNullOrWhiteSpace(query.SenderId))
                cmd.Parameters.AddWithValue("$senderId", query.SenderId);
            if (query.FromUtc is not null)
                cmd.Parameters.AddWithValue("$fromUtc", query.FromUtc.Value.ToUnixTimeSeconds());
            if (query.ToUtc is not null)
                cmd.Parameters.AddWithValue("$toUtc", query.ToUtc.Value.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 200));
            var hits = new List<SessionSearchHit>();
            try
            {
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    hits.Add(new SessionSearchHit
                    {
                        SessionId = reader.GetString(0),
                        ChannelId = reader.GetString(1),
                        SenderId = reader.GetString(2),
                        Role = reader.GetString(3),
                        Timestamp = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                        Snippet = reader.GetString(5),
                        Score = (float)(-reader.GetDouble(6))
                    });
                }
            }
            catch (SqliteException)
            {
                // Malformed FTS5 query syntax; treat as no matches.
                return new SessionSearchResult { Query = query, Items = [] };
            }

            return new SessionSearchResult
            {
                Query = query,
                Items = hits
            };
        }

        var limit = Math.Clamp(query.Limit, 1, 200);
        var best = new PriorityQueue<SessionSearchHit, (float Score, long Time, long Order)>();
        long sequence = 0;
        await foreach (var session in ReadSnapshotsAsync(null, query, ct))
        {
            foreach (var turn in session.History)
            {
                ct.ThrowIfCancellationRequested();
                if (turn.Timestamp < query.FromUtc || turn.Timestamp > query.ToUtc)
                    continue;

                AddMatch(session, turn.Role, turn.Timestamp, turn.Content);
                if (turn.ToolCalls is null) continue;
                foreach (var call in turn.ToolCalls)
                    AddMatch(session, "tool", turn.Timestamp, string.IsNullOrWhiteSpace(call.Result) ? call.Arguments : call.Result);
            }
        }

        void AddMatch(Session session, string role, DateTimeOffset timestamp, string? content)
        {
            if (string.IsNullOrWhiteSpace(content)) return;
            var index = content.IndexOf(query.Text, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return;
            var score = 1f + Math.Max(0, 100 - index) / 100f;
            var priority = (score, timestamp.UtcTicks, -sequence++);
            if (best.Count == limit && best.TryPeek(out _, out var lowest) && priority.CompareTo(lowest) <= 0)
                return;
            if (best.Count == limit) best.Dequeue();
            best.Enqueue(new SessionSearchHit
            {
                SessionId = session.Id, ChannelId = session.ChannelId, SenderId = session.SenderId,
                Role = role, Timestamp = timestamp, Snippet = BuildSnippet(content, index, query.SnippetLength), Score = score
            }, priority);
        }

        return new SessionSearchResult
        {
            Query = query,
            Items = best.UnorderedItems.OrderByDescending(static item => item.Priority)
                .Select(static item => item.Element)
                .ToArray()
        };
    }

    private static string BuildSnippet(string content, int index, int snippetLength)
    {
        snippetLength = Math.Clamp(snippetLength, 40, 400);
        var start = Math.Max(0, index - (snippetLength / 3));
        var length = Math.Min(snippetLength, content.Length - start);
        var snippet = content.Substring(start, length).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (start > 0)
            snippet = $"...{snippet}";
        if (start + length < content.Length)
            snippet = $"{snippet}...";
        return snippet;
    }

    private static void SyncSessionSearchIndex(SqliteConnection conn, SqliteTransaction tx, Session session)
    {
        // Exclude the closing bracket so a previously indexed array is a prefix after an append.
        var history = JsonSerializer.SerializeToUtf8Bytes(session.History, CoreJsonContext.Default.ListChatTurn);
        var prefixLength = history.Length - 1;
        var start = 0;
        var rebuild = true;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", session.Id);
        cmd.CommandText = "SELECT channel_id, sender_id, turns, prefix_bytes, digest FROM session_search_state WHERE session_id = $id;";
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read() && reader.GetString(0) == session.ChannelId && reader.GetString(1) == session.SenderId)
            {
                var count = reader.GetInt32(2);
                var length = reader.GetInt32(3);
                if (count <= session.History.Count && length <= prefixLength &&
                    SHA256.HashData(history.AsSpan(0, length)).AsSpan().SequenceEqual((byte[])reader[4]))
                {
                    if (count == session.History.Count && length == prefixLength) return;
                    start = count;
                    rebuild = false;
                }
            }
        }

        if (rebuild)
        {
            cmd.CommandText = "DELETE FROM session_turns_fts WHERE session_id = $id;";
            cmd.ExecuteNonQuery();
        }
        for (var i = start; i < session.History.Count; i++)
        {
            var turn = session.History[i];
            InsertSessionTurn(conn, tx, session, turn.Role, turn.Content, turn.Timestamp);
            if (turn.ToolCalls is null)
                continue;

            foreach (var toolCall in turn.ToolCalls)
            {
                var toolText = !string.IsNullOrWhiteSpace(toolCall.Result)
                    ? toolCall.Result
                    : toolCall.Arguments;
                if (!string.IsNullOrWhiteSpace(toolText))
                    InsertSessionTurn(conn, tx, session, "tool", toolText, turn.Timestamp);
            }
        }

        cmd.CommandText = """
            INSERT OR REPLACE INTO session_search_state(session_id, channel_id, sender_id, turns, prefix_bytes, digest)
            VALUES($id, $channel, $sender, $turns, $length, $digest);
            """;
        cmd.Parameters.AddWithValue("$channel", session.ChannelId);
        cmd.Parameters.AddWithValue("$sender", session.SenderId);
        cmd.Parameters.AddWithValue("$turns", session.History.Count);
        cmd.Parameters.AddWithValue("$length", prefixLength);
        cmd.Parameters.AddWithValue("$digest", SHA256.HashData(history.AsSpan(0, prefixLength)));
        cmd.ExecuteNonQuery();
    }

    private static void InsertSessionTurn(SqliteConnection conn, SqliteTransaction tx, Session session, string role, string? content, DateTimeOffset timestamp)
    {
        if (string.IsNullOrWhiteSpace(content))
            return;

        using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO session_turns_fts(session_id, channel_id, sender_id, role, content, timestamp)
            VALUES($session_id, $channel_id, $sender_id, $role, $content, $timestamp);
            """;
        insert.Parameters.AddWithValue("$session_id", session.Id);
        insert.Parameters.AddWithValue("$channel_id", session.ChannelId);
        insert.Parameters.AddWithValue("$sender_id", session.SenderId);
        insert.Parameters.AddWithValue("$role", role);
        insert.Parameters.AddWithValue("$content", content);
        insert.Parameters.AddWithValue("$timestamp", timestamp.ToUnixTimeSeconds());
        insert.ExecuteNonQuery();
    }
}
