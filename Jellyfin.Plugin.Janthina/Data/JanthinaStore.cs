using System.Text.Json;
using Jellyfin.Plugin.Janthina.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.Janthina.Data;

/// <summary>
/// Thread-safe SQLite store for Janthina per-user podcast sync, preferences,
/// and media requests. Uses last-write-wins (LWW) merging on <c>updated_at</c>.
/// </summary>
public sealed class JanthinaStore : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public JanthinaStore(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA busy_timeout = 5000;

            CREATE TABLE IF NOT EXISTS podcast_subscriptions (
                user_id TEXT NOT NULL,
                feed_url TEXT NOT NULL,
                title TEXT NOT NULL,
                author TEXT NOT NULL,
                artwork_url TEXT,
                description TEXT,
                auto_download INTEGER NOT NULL DEFAULT 0,
                auto_add_to_inbox INTEGER NOT NULL DEFAULT 1,
                default_speed REAL NOT NULL DEFAULT 1.0,
                is_deleted INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY (user_id, feed_url)
            );

            CREATE TABLE IF NOT EXISTS episode_states (
                user_id TEXT NOT NULL,
                episode_id TEXT NOT NULL,
                played INTEGER NOT NULL DEFAULT 0,
                inbox_state INTEGER NOT NULL DEFAULT 0,
                position_ms INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY (user_id, episode_id)
            );

            CREATE TABLE IF NOT EXISTS user_preferences (
                user_id TEXT PRIMARY KEY,
                prefs_json TEXT NOT NULL,
                updated_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS media_requests (
                id TEXT PRIMARY KEY,
                user_id TEXT NOT NULL,
                title TEXT NOT NULL,
                artist TEXT NOT NULL,
                album TEXT,
                kind TEXT NOT NULL,
                external_id TEXT,
                source_url TEXT,
                notes TEXT,
                username TEXT,
                status TEXT NOT NULL,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS pending_sheet_deletes (id TEXT PRIMARY KEY);
            CREATE TRIGGER IF NOT EXISTS queue_sheet_delete AFTER DELETE ON media_requests
            BEGIN
                INSERT OR IGNORE INTO pending_sheet_deletes (id) VALUES (OLD.id);
            END;

            CREATE TABLE IF NOT EXISTS followed_artists (
                user_id TEXT PRIMARY KEY,
                artists_json TEXT NOT NULL,
                updated_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS disliked_tracks (
                user_id TEXT NOT NULL,
                item_id TEXT NOT NULL,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY (user_id, item_id)
            );

            CREATE TABLE IF NOT EXISTS sync_meta (
                key TEXT PRIMARY KEY,
                val INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS excluded_recommendations (
                user_id TEXT NOT NULL,
                item_id TEXT NOT NULL,
                item_kind TEXT NOT NULL DEFAULT 'song',
                excluded_at INTEGER NOT NULL,
                PRIMARY KEY (user_id, item_kind, item_id)
            );

            CREATE TABLE IF NOT EXISTS telemetry_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                user_id TEXT NOT NULL,
                event_type TEXT NOT NULL,
                item_id TEXT,
                payload_json TEXT,
                created_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS recommendation_cache (
                cache_key TEXT PRIMARY KEY,
                payload_json TEXT NOT NULL,
                updated_at INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_podcast_subs_user_updated
                ON podcast_subscriptions (user_id, updated_at);
            CREATE INDEX IF NOT EXISTS idx_episode_states_user_updated
                ON episode_states (user_id, updated_at);
            CREATE INDEX IF NOT EXISTS idx_media_requests_user_created
                ON media_requests (user_id, created_at);
            CREATE INDEX IF NOT EXISTS idx_telemetry_user_type_created
                ON telemetry_events (user_id, event_type, created_at);
            """;
        cmd.ExecuteNonQuery();

        EnsureColumnExists(conn, "media_requests", "notes", "TEXT");
        EnsureColumnExists(conn, "media_requests", "username", "TEXT");
        EnsureColumnExists(conn, "media_requests", "updated_at", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "media_requests", "sheet_status_revision", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumnExists(conn, "media_requests", "sheet_revision", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumnExists(conn, "media_requests", "sheet_ack_revision", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "media_requests", "sheet_edit_revision", "INTEGER NOT NULL DEFAULT 0");
        UpgradePodcastSync(conn);
        UpgradeExclusions(conn);
    }

    private static void UpgradeExclusions(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT pk FROM pragma_table_info('excluded_recommendations') WHERE name = 'item_kind';";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
        {
            // The original key collapsed kinds and allowed D/N duplicates.
            cmd.CommandText = """
                ALTER TABLE excluded_recommendations RENAME TO legacy_exclusions;
                CREATE TABLE excluded_recommendations (
                    user_id TEXT NOT NULL,
                    item_id TEXT NOT NULL,
                    item_kind TEXT NOT NULL DEFAULT 'song',
                    excluded_at INTEGER NOT NULL,
                    PRIMARY KEY (user_id, item_kind, item_id)
                );
                INSERT OR REPLACE INTO excluded_recommendations
                    SELECT user_id, lower(replace(trim(item_id, ' {}()'), '-', '')),
                           lower(trim(item_kind)), excluded_at
                    FROM legacy_exclusions ORDER BY excluded_at;
                DROP TABLE legacy_exclusions;
                """;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static void UpgradePodcastSync(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        EnsureColumnExists(conn, "podcast_subscriptions", "server_seq", "INTEGER NOT NULL DEFAULT 0", tx);
        EnsureColumnExists(conn, "episode_states", "server_seq", "INTEGER NOT NULL DEFAULT 0", tx);

        // NULL is a pre-upgrade clock, zero is an absent field on a new row.
        foreach (var column in new[] { "played_at", "inbox_at", "position_at" })
        {
            EnsureColumnExists(conn, "episode_states", column, "INTEGER", tx);
            cmd.CommandText = $"UPDATE episode_states SET {column} = max(1, updated_at) WHERE {column} IS NULL;";
            cmd.ExecuteNonQuery();
        }

        // Also repair databases already upgraded to the zero-default schema.
        // Start above both the published high water and any surviving rows.
        cmd.CommandText = """
            INSERT INTO sync_meta (key, val) VALUES ('podcast_seq', 0) ON CONFLICT DO NOTHING;
            UPDATE sync_meta SET val = max(val,
                coalesce((SELECT max(server_seq) FROM podcast_subscriptions), 0),
                coalesce((SELECT max(server_seq) FROM episode_states), 0))
            WHERE key = 'podcast_seq';
            """;
        cmd.ExecuteNonQuery();
        foreach (var table in new[] { "podcast_subscriptions", "episode_states" })
        {
            cmd.CommandText = $"""
                WITH missing AS MATERIALIZED (
                    SELECT rowid AS id, row_number() OVER (ORDER BY rowid) AS n
                    FROM {table} WHERE server_seq <= 0
                )
                UPDATE {table} SET server_seq = (SELECT val FROM sync_meta WHERE key = 'podcast_seq') + missing.n
                FROM missing WHERE {table}.rowid = missing.id;
                UPDATE sync_meta SET val = val + changes() WHERE key = 'podcast_seq';
                """;
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "PRAGMA user_version = 2;";
        cmd.ExecuteNonQuery();
        tx.Commit();

    }

    public int GetSchemaUserVersion()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public async Task<int> RunMaintenanceAsync(
        int tombstoneRetentionDays = 90,
        CancellationToken ct = default,
        long? nowMsOverride = null)
    {
        var days = Math.Clamp(tombstoneRetentionDays, 7, 365);
        var nowMs = nowMsOverride ?? NowMs();
        var cutoffMs = nowMs - (long)days * 24L * 60L * 60L * 1000L;
        var cacheCutoffMs = nowMs - 24L * 60L * 60L * 1000L;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            var pruned = 0;

            await using (var delSubs = conn.CreateCommand())
            {
                delSubs.CommandText = "DELETE FROM podcast_subscriptions WHERE is_deleted = 1 AND updated_at < $cutoff;";
                delSubs.Parameters.AddWithValue("$cutoff", cutoffMs);
                pruned += await delSubs.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delCache = conn.CreateCommand())
            {
                delCache.CommandText = "DELETE FROM recommendation_cache WHERE updated_at < $cacheCutoff;";
                delCache.Parameters.AddWithValue("$cacheCutoff", cacheCutoffMs);
                pruned += await delCache.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delTelemetry = conn.CreateCommand())
            {
                delTelemetry.CommandText = "DELETE FROM telemetry_events WHERE created_at < $cutoff;";
                delTelemetry.Parameters.AddWithValue("$cutoff", cutoffMs);
                pruned += await delTelemetry.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var maint = conn.CreateCommand())
            {
                maint.CommandText = "PRAGMA optimize; PRAGMA wal_checkpoint(TRUNCATE);";
                await maint.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return pruned;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void EnsureColumnExists(
        SqliteConnection conn,
        string table,
        string column,
        string definition,
        SqliteTransaction? tx = null)
    {
        using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = $"PRAGMA table_info({table});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        using var alter = conn.CreateCommand();
        alter.Transaction = tx;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static async Task<long> ReadCurrentPodcastSeqAsync(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT val FROM sync_meta WHERE key = 'podcast_seq';";
        var res = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        return res is long v ? v : (res is int i ? i : 0L);
    }

    public async Task<PodcastSyncResponse> GetPodcastSyncAsync(Guid userId, long sinceMs)
    {
        var uid = userId.ToString("D");
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);

        var currentSeq = await ReadCurrentPodcastSeqAsync(conn).ConfigureAwait(false);
        if (sinceMs > currentSeq) sinceMs = 0;
        var subs = await ReadSubscriptionsSinceAsync(conn, uid, sinceMs).ConfigureAwait(false);
        var states = await ReadEpisodeStatesSinceAsync(conn, uid, sinceMs).ConfigureAwait(false);

        return new PodcastSyncResponse
        {
            ServerTimeMs = currentSeq,
            Subscriptions = subs,
            EpisodeStates = states
        };
    }

    public async Task<PodcastSyncResponse> MergePodcastSyncAsync(Guid userId, PodcastSyncRequest request)
    {
        var uid = userId.ToString("D");
        var now = NowMs();
        var maxClientTs = now + 5L * 60L * 1000L;
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false);

            var before = await ReadCurrentPodcastSeqAsync(conn, tx).ConfigureAwait(false);
            var currentSeq = before;
            var since = request.SinceMs > before ||
                (request.CursorVersion.HasValue && request.CursorVersion != PodcastSyncResponse.CurrentVersion)
                ? 0 : request.SinceMs;
            foreach (var sub in request.Subscriptions)
            {
                if (string.IsNullOrWhiteSpace(sub.FeedUrl))
                {
                    continue;
                }

                var clampedUpdatedAt = Math.Clamp(sub.UpdatedAt, 1, maxClientTs);

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO podcast_subscriptions (
                        user_id, feed_url, title, author, artwork_url, description,
                        auto_download, auto_add_to_inbox, default_speed, is_deleted, updated_at, server_seq
                    ) VALUES (
                        $uid, $feed_url, $title, $author, $artwork_url, $description,
                        $auto_download, $auto_add_to_inbox, $default_speed, $is_deleted, $updated_at, $server_seq
                    )
                    ON CONFLICT(user_id, feed_url) DO UPDATE SET
                        title = excluded.title,
                        author = excluded.author,
                        artwork_url = excluded.artwork_url,
                        description = excluded.description,
                        auto_download = excluded.auto_download,
                        auto_add_to_inbox = excluded.auto_add_to_inbox,
                        default_speed = excluded.default_speed,
                        is_deleted = excluded.is_deleted,
                        updated_at = excluded.updated_at,
                        server_seq = excluded.server_seq
                    WHERE excluded.updated_at > podcast_subscriptions.updated_at
                       OR (excluded.updated_at = podcast_subscriptions.updated_at
                           AND excluded.is_deleted > podcast_subscriptions.is_deleted);
                    """;
                cmd.Parameters.AddWithValue("$uid", uid);
                cmd.Parameters.AddWithValue("$feed_url", sub.FeedUrl.Trim());
                cmd.Parameters.AddWithValue("$title", sub.Title);
                cmd.Parameters.AddWithValue("$author", sub.Author);
                cmd.Parameters.AddWithValue("$artwork_url", (object?)sub.ArtworkUrl ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$description", (object?)sub.Description ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$auto_download", sub.AutoDownload ? 1 : 0);
                cmd.Parameters.AddWithValue("$auto_add_to_inbox", sub.AutoAddToInbox ? 1 : 0);
                cmd.Parameters.AddWithValue("$default_speed", sub.DefaultSpeed);
                cmd.Parameters.AddWithValue("$is_deleted", sub.IsDeleted ? 1 : 0);
                cmd.Parameters.AddWithValue("$updated_at", clampedUpdatedAt);
                cmd.Parameters.AddWithValue("$server_seq", currentSeq + 1);
                currentSeq += await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            foreach (var st in request.EpisodeStates)
            {
                if (string.IsNullOrWhiteSpace(st.EpisodeId))
                {
                    continue;
                }

                long Revision(long? value) => Math.Clamp(value ?? st.UpdatedAt, 1, maxClientTs);
                var playedAt = st.Played.HasValue ? Revision(st.PlayedUpdatedAt) : 0;
                var inboxAt = st.InboxState.HasValue ? Revision(st.InboxUpdatedAt) : 0;
                var positionAt = st.PositionMs is >= 0 ? Revision(st.PositionUpdatedAt) : 0;
                var updatedAt = Math.Max(playedAt, Math.Max(inboxAt, positionAt));
                if (updatedAt == 0) continue;

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO episode_states (
                        user_id, episode_id, played, inbox_state, position_ms, updated_at, server_seq,
                        played_at, inbox_at, position_at
                    ) VALUES (
                        $uid, $episode_id, $played, $inbox_state, $position_ms, $updated_at, $server_seq,
                        $played_at, $inbox_at, $position_at
                    )
                    ON CONFLICT(user_id, episode_id) DO UPDATE SET
                        played = CASE WHEN excluded.played_at > played_at THEN excluded.played ELSE played END,
                        inbox_state = CASE WHEN excluded.inbox_at > inbox_at THEN excluded.inbox_state ELSE inbox_state END,
                        position_ms = CASE
                            WHEN excluded.position_at > position_at THEN excluded.position_ms
                            WHEN excluded.position_at = position_at AND excluded.position_ms = 0 THEN 0
                            ELSE position_ms END,
                        played_at = max(played_at, excluded.played_at),
                        inbox_at = max(inbox_at, excluded.inbox_at),
                        position_at = max(position_at, excluded.position_at),
                        updated_at = max(updated_at, excluded.updated_at),
                        server_seq = excluded.server_seq
                    WHERE excluded.played_at > played_at OR excluded.inbox_at > inbox_at
                       OR excluded.position_at > position_at
                       OR (excluded.position_at = position_at AND excluded.position_ms = 0 AND position_ms > 0);
                    """;
                cmd.Parameters.AddWithValue("$uid", uid);
                cmd.Parameters.AddWithValue("$episode_id", st.EpisodeId.Trim());
                cmd.Parameters.AddWithValue("$played", st.Played == true ? 1 : 0);
                cmd.Parameters.AddWithValue("$inbox_state", st.InboxState ?? 0);
                cmd.Parameters.AddWithValue("$position_ms", Math.Max(0, st.PositionMs ?? 0));
                cmd.Parameters.AddWithValue("$played_at", playedAt);
                cmd.Parameters.AddWithValue("$inbox_at", inboxAt);
                cmd.Parameters.AddWithValue("$position_at", positionAt);
                cmd.Parameters.AddWithValue("$updated_at", updatedAt);
                cmd.Parameters.AddWithValue("$server_seq", currentSeq + 1);
                currentSeq += await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            if (currentSeq != before)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE sync_meta SET val = $seq WHERE key = 'podcast_seq';";
                cmd.Parameters.AddWithValue("$seq", currentSeq);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            await tx.CommitAsync().ConfigureAwait(false);

            var subs = await ReadSubscriptionsSinceAsync(conn, uid, since).ConfigureAwait(false);
            var states = await ReadEpisodeStatesSinceAsync(conn, uid, since).ConfigureAwait(false);

            return new PodcastSyncResponse
            {
                ServerTimeMs = currentSeq,
                Subscriptions = subs,
                EpisodeStates = states
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<List<PodcastSubscriptionDto>> ReadSubscriptionsSinceAsync(
        SqliteConnection conn,
        string uid,
        long sinceSeq)
    {
        var results = new List<PodcastSubscriptionDto>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT feed_url, title, author, artwork_url, description,
                   auto_download, auto_add_to_inbox, default_speed, is_deleted, updated_at
            FROM podcast_subscriptions
            WHERE user_id = $uid AND server_seq > $since
            ORDER BY server_seq ASC;
            """;
        cmd.Parameters.AddWithValue("$uid", uid);
        cmd.Parameters.AddWithValue("$since", sinceSeq);

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            results.Add(new PodcastSubscriptionDto
            {
                FeedUrl = reader.GetString(0),
                Title = reader.GetString(1),
                Author = reader.GetString(2),
                ArtworkUrl = reader.IsDBNull(3) ? null : reader.GetString(3),
                Description = reader.IsDBNull(4) ? null : reader.GetString(4),
                AutoDownload = reader.GetInt32(5) != 0,
                AutoAddToInbox = reader.GetInt32(6) != 0,
                DefaultSpeed = reader.GetDouble(7),
                IsDeleted = reader.GetInt32(8) != 0,
                UpdatedAt = reader.GetInt64(9)
            });
        }

        return results;
    }

    private static async Task<List<EpisodeStateDto>> ReadEpisodeStatesSinceAsync(
        SqliteConnection conn,
        string uid,
        long sinceSeq)
    {
        var results = new List<EpisodeStateDto>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT episode_id, played, inbox_state, position_ms, updated_at, played_at, inbox_at, position_at
            FROM episode_states
            WHERE user_id = $uid AND server_seq > $since
            ORDER BY server_seq ASC;
            """;
        cmd.Parameters.AddWithValue("$uid", uid);
        cmd.Parameters.AddWithValue("$since", sinceSeq);

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            results.Add(new EpisodeStateDto
            {
                EpisodeId = reader.GetString(0),
                Played = reader.GetInt64(5) > 0 ? reader.GetInt32(1) != 0 : null,
                InboxState = reader.GetInt64(6) > 0 ? reader.GetInt32(2) : null,
                PositionMs = reader.GetInt64(7) > 0 ? reader.GetInt64(3) : null,
                PlayedUpdatedAt = reader.GetInt64(5),
                InboxUpdatedAt = reader.GetInt64(6),
                PositionUpdatedAt = reader.GetInt64(7),
                UpdatedAt = reader.GetInt64(4)
            });
        }

        return results;
    }

    public async Task<UserPreferencesDto?> GetPreferencesAsync(Guid userId)
    {
        var uid = userId.ToString("D");
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT prefs_json, updated_at FROM user_preferences WHERE user_id = $uid;";
        cmd.Parameters.AddWithValue("$uid", uid);

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await reader.ReadAsync().ConfigureAwait(false))
        {
            return null;
        }

        return new UserPreferencesDto
        {
            Json = reader.GetString(0),
            UpdatedAt = reader.GetInt64(1)
        };
    }

    public async Task<UserPreferencesDto> UpsertPreferencesAsync(Guid userId, UserPreferencesDto dto)
    {
        var uid = userId.ToString("D");
        var ts = dto.UpdatedAt > 0 ? dto.UpdatedAt : NowMs();
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO user_preferences (user_id, prefs_json, updated_at)
                VALUES ($uid, $json, $updated_at)
                ON CONFLICT(user_id) DO UPDATE SET
                    prefs_json = excluded.prefs_json,
                    updated_at = excluded.updated_at
                WHERE excluded.updated_at >= user_preferences.updated_at;
                """;
            cmd.Parameters.AddWithValue("$uid", uid);
            cmd.Parameters.AddWithValue("$json", dto.Json);
            cmd.Parameters.AddWithValue("$updated_at", ts);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return (await GetPreferencesAsync(userId).ConfigureAwait(false)) ?? new UserPreferencesDto
        {
            Json = dto.Json,
            UpdatedAt = ts
        };
    }

    public async Task<List<MediaRequestDto>> GetMediaRequestsAsync(Guid userId)
    {
        var uid = userId.ToString("D");
        var results = new List<MediaRequestDto>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, artist, album, kind, external_id, source_url, notes, username, status, created_at, updated_at
            FROM media_requests
            WHERE user_id = $uid
            ORDER BY created_at DESC;
            """;
        cmd.Parameters.AddWithValue("$uid", uid);

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            results.Add(ReadMediaRequest(reader));
        }

        return results;
    }

    public async Task<List<SheetRequest>> GetSheetRequestsAsync(string? id = null)
    {
        var results = new List<SheetRequest>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, artist, album, kind, external_id, source_url, notes, username, status, created_at, updated_at, user_id,
                   sheet_revision, sheet_ack_revision, sheet_edit_revision, sheet_status_revision
            FROM media_requests WHERE $id IS NULL OR id = $id
            ORDER BY created_at DESC;
            """;

        cmd.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            var req = ReadMediaRequest(reader);
            var uid = Guid.TryParse(reader.GetString(12), out var g) ? g : Guid.Empty;
            results.Add(new SheetRequest(uid, req, reader.GetInt64(13), reader.GetInt64(14), reader.GetInt64(15), reader.GetInt64(16)));
        }

        return results;
    }

    public async Task<List<string>> GetPendingSheetDeletesAsync(string? id)
    {
        using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM pending_sheet_deletes WHERE $id IS NULL OR id = $id;";
        cmd.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    public async Task AcknowledgeSheetDeleteAsync(string id)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM pending_sheet_deletes WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task AcknowledgeSheetRequestAsync(string id, long revision)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            using var conn = OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE media_requests SET sheet_ack_revision = $revision
                WHERE id = $id AND sheet_revision = $revision;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$revision", revision);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task BackfillRequestUsernameAsync(string id, string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return;
        }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE media_requests
                SET username = $username, sheet_revision = sheet_revision + 1
                WHERE id = $id AND (username IS NULL OR trim(username) = '');
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$username", username);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<FollowedArtistsDto?> GetFollowedArtistsAsync(Guid userId)
    {
        var uid = userId.ToString("D");
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT artists_json, updated_at FROM followed_artists WHERE user_id = $uid;";
        cmd.Parameters.AddWithValue("$uid", uid);

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await reader.ReadAsync().ConfigureAwait(false))
        {
            return null;
        }

        var list = JsonSerializer.Deserialize<List<string>>(reader.GetString(0)) ?? [];
        return new FollowedArtistsDto
        {
            Artists = list,
            UpdatedAt = reader.GetInt64(1)
        };
    }

    public async Task<FollowedArtistsDto> UpsertFollowedArtistsAsync(Guid userId, FollowedArtistsDto dto)
    {
        var uid = userId.ToString("D");
        var ts = dto.UpdatedAt > 0 ? dto.UpdatedAt : NowMs();
        var json = JsonSerializer.Serialize(dto.Artists.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO followed_artists (user_id, artists_json, updated_at)
                VALUES ($uid, $json, $updated_at)
                ON CONFLICT(user_id) DO UPDATE SET
                    artists_json = excluded.artists_json,
                    updated_at = excluded.updated_at
                WHERE excluded.updated_at >= followed_artists.updated_at;
                """;
            cmd.Parameters.AddWithValue("$uid", uid);
            cmd.Parameters.AddWithValue("$json", json);
            cmd.Parameters.AddWithValue("$updated_at", ts);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return (await GetFollowedArtistsAsync(userId).ConfigureAwait(false)) ?? dto;
    }

    public async Task<HashSet<string>> GetDislikedTrackIdsAsync(Guid userId, CancellationToken ct = default)
    {
        var uid = userId.ToString("N");
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT item_id FROM disliked_tracks WHERE user_id = $uid;";
        cmd.Parameters.AddWithValue("$uid", uid);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetString(0);
            if (!string.IsNullOrWhiteSpace(id))
            {
                set.Add(id);
            }
        }

        return set;
    }

    public async Task SetDislikedTrackAsync(Guid userId, string itemId, bool disliked)
    {
        var uid = userId.ToString("N");
        var normalized = Guid.TryParse(itemId, out var g) ? g.ToString("N") : itemId.Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return;
        }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            if (disliked)
            {
                cmd.CommandText = """
                    INSERT INTO disliked_tracks (user_id, item_id, updated_at)
                    VALUES ($uid, $item_id, $updated_at)
                    ON CONFLICT(user_id, item_id) DO UPDATE SET updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$updated_at", NowMs());
            }
            else
            {
                cmd.CommandText = "DELETE FROM disliked_tracks WHERE user_id = $uid AND item_id = $item_id;";
            }

            cmd.Parameters.AddWithValue("$uid", uid);
            cmd.Parameters.AddWithValue("$item_id", normalized);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<MediaRequestDto>> GetAllMediaRequestsAsync()
    {
        var results = new List<MediaRequestDto>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, artist, album, kind, external_id, source_url, notes, username, status, created_at, updated_at
            FROM media_requests
            ORDER BY created_at DESC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            results.Add(ReadMediaRequest(reader));
        }

        return results;
    }

    private static MediaRequestDto ReadMediaRequest(SqliteDataReader reader)
    {
        var createdAt = reader.GetInt64(10);
        var updatedAt = reader.GetInt64(11);
        return new MediaRequestDto
        {
            Id = reader.GetString(0),
            Title = reader.GetString(1),
            Artist = reader.GetString(2),
            Album = reader.IsDBNull(3) ? null : reader.GetString(3),
            Kind = reader.GetString(4),
            ExternalId = reader.IsDBNull(5) ? null : reader.GetString(5),
            SourceUrl = reader.IsDBNull(6) ? null : reader.GetString(6),
            Notes = reader.IsDBNull(7) ? null : reader.GetString(7),
            Username = reader.IsDBNull(8) ? null : reader.GetString(8),
            Status = reader.GetString(9),
            CreatedAt = createdAt,
            UpdatedAt = updatedAt > 0 ? updatedAt : createdAt
        };
    }

    public async Task<MediaRequestDto> CreateMediaRequestAsync(
        Guid userId,
        CreateMediaRequestDto dto,
        string? username = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = NowMs();
        var item = new MediaRequestDto
        {
            Id = id,
            Title = dto.Title,
            Artist = dto.Artist,
            Album = dto.Album,
            Kind = string.IsNullOrWhiteSpace(dto.Kind) ? "music" : dto.Kind,
            ExternalId = dto.ExternalId,
            SourceUrl = dto.SourceUrl,
            Notes = dto.Notes,
            Username = username,
            Status = "pending",
            CreatedAt = now,
            UpdatedAt = now
        };

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO media_requests (
                    id, user_id, title, artist, album, kind, external_id, source_url, notes, username, status, created_at, updated_at
                ) VALUES (
                    $id, $uid, $title, $artist, $album, $kind, $external_id, $source_url, $notes, $username, $status, $created_at, $updated_at
                );
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
            cmd.Parameters.AddWithValue("$title", item.Title);
            cmd.Parameters.AddWithValue("$artist", item.Artist);
            cmd.Parameters.AddWithValue("$album", (object?)item.Album ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$kind", item.Kind);
            cmd.Parameters.AddWithValue("$external_id", (object?)item.ExternalId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$source_url", (object?)item.SourceUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$notes", (object?)item.Notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$username", (object?)item.Username ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", item.Status);
            cmd.Parameters.AddWithValue("$created_at", item.CreatedAt);
            cmd.Parameters.AddWithValue("$updated_at", item.UpdatedAt);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return item;
    }

    public async Task<MediaRequestDto?> UpdateMediaRequestAsync(
        Guid userId,
        string id,
        UpdateMediaRequestDto dto,
        bool isAdmin = false)
    {
        var now = NowMs();
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);

            await using var selectCmd = conn.CreateCommand();
            selectCmd.CommandText = isAdmin
                ? "SELECT id, title, artist, album, kind, external_id, source_url, notes, username, status, created_at, updated_at FROM media_requests WHERE id = $id;"
                : "SELECT id, title, artist, album, kind, external_id, source_url, notes, username, status, created_at, updated_at FROM media_requests WHERE id = $id AND user_id = $uid;";
            selectCmd.Parameters.AddWithValue("$id", id);
            if (!isAdmin)
            {
                selectCmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
            }

            MediaRequestDto? existing;
            await using (var reader = await selectCmd.ExecuteReaderAsync().ConfigureAwait(false))
            {
                existing = await reader.ReadAsync().ConfigureAwait(false)
                    ? ReadMediaRequest(reader)
                    : null;
            }

            if (existing is null)
            {
                return null;
            }

            var nextStatus = existing.Status;
            if (isAdmin && !string.IsNullOrWhiteSpace(dto.Status))
            {
                var candidate = dto.Status.Trim().ToLowerInvariant();
                if (candidate is "pending" or "fulfilled" or "rejected")
                {
                    nextStatus = candidate;
                }
            }

            var updated = new MediaRequestDto
            {
                Id = existing.Id,
                Title = string.IsNullOrWhiteSpace(dto.Title) ? existing.Title : dto.Title.Trim(),
                Artist = dto.Artist ?? existing.Artist,
                Album = dto.Album ?? existing.Album,
                Kind = string.IsNullOrWhiteSpace(dto.Kind) ? existing.Kind : dto.Kind.Trim(),
                ExternalId = existing.ExternalId,
                SourceUrl = existing.SourceUrl,
                Notes = dto.Notes ?? existing.Notes,
                Username = existing.Username,
                Status = nextStatus,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = now
            };

            await using var updateCmd = conn.CreateCommand();
            updateCmd.CommandText = """
                UPDATE media_requests
                SET title = $title, artist = $artist, album = $album, kind = $kind,
                    notes = $notes, status = $status, updated_at = $updated_at,
                    sheet_revision = sheet_revision + 1,
                    sheet_status_revision = CASE WHEN $statusEdit THEN sheet_revision + 1 ELSE sheet_status_revision END,
                    sheet_edit_revision = CASE WHEN $statusEdit THEN 0 ELSE sheet_edit_revision END
                WHERE id = $id;
                """;
            updateCmd.Parameters.AddWithValue("$statusEdit", isAdmin && !string.IsNullOrWhiteSpace(dto.Status)
                && dto.Status.Trim().ToLowerInvariant() == nextStatus);
            updateCmd.Parameters.AddWithValue("$id", updated.Id);
            updateCmd.Parameters.AddWithValue("$title", updated.Title);
            updateCmd.Parameters.AddWithValue("$artist", updated.Artist);
            updateCmd.Parameters.AddWithValue("$album", (object?)updated.Album ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("$kind", updated.Kind);
            updateCmd.Parameters.AddWithValue("$notes", (object?)updated.Notes ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("$status", updated.Status);
            updateCmd.Parameters.AddWithValue("$updated_at", updated.UpdatedAt);
            await updateCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // Older snapshots have no causal link to an acknowledged local write. Fail closed.
    public Task<int> ApplySheetStatusUpdatesAsync(IReadOnlyDictionary<string, string> statusById) => Task.FromResult(0);

    public async Task<int> ApplySheetStatusUpdatesAsync(IReadOnlyDictionary<string, SheetStatus> statusById)
    {
        if (statusById.Count == 0)
        {
            return 0;
        }

        var updatedCount = 0;
        var now = NowMs();
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false);

            foreach (var (id, change) in statusById)
            {
                var status = change.Status.Trim().ToLowerInvariant();
                if (status is not ("pending" or "fulfilled" or "rejected") || change.Revision <= 0 || change.EditRevision <= 0)
                {
                    continue;
                }

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE media_requests
                    SET updated_at = CASE WHEN status != $status THEN max($now, created_at, updated_at + 1) ELSE updated_at END,
                        status = $status, sheet_edit_revision = $edit
                    WHERE id = $id AND sheet_revision = $revision AND sheet_ack_revision = $revision
                        AND sheet_edit_revision < $edit;
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$status", status);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$revision", change.Revision);
                cmd.Parameters.AddWithValue("$edit", change.EditRevision);
                updatedCount += await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await tx.CommitAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return updatedCount;
    }

    public async Task<bool> DeleteMediaRequestAsync(Guid userId, string id, bool isAdmin = false)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = isAdmin
                ? "DELETE FROM media_requests WHERE id = $id;"
                : "DELETE FROM media_requests WHERE id = $id AND user_id = $uid;";
            cmd.Parameters.AddWithValue("$id", id);
            if (!isAdmin)
            {
                cmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
            }

            return await cmd.ExecuteNonQueryAsync().ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> PruneOldTombstonesAsync(int retentionDays, long? nowMsOverride = null)
    {
        var days = Math.Clamp(retentionDays, 1, 3650);
        var now = nowMsOverride ?? NowMs();
        var cutoff = now - (long)days * 24 * 60 * 60 * 1000;

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM podcast_subscriptions
                WHERE is_deleted = 1 AND updated_at < $cutoff;
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            return await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public static string? ExclusionKind(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "song" => "song",
        "album" => "album",
        "artist" => "artist",
        _ => null
    };

    public async Task<HashSet<string>> GetExcludedIdsAsync(Guid userId) =>
        (await GetTypedExclusionsAsync(userId).ConfigureAwait(false))
            .Select(entry => entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public async Task<HashSet<(string Kind, string Id)>> GetTypedExclusionsAsync(Guid userId)
    {
        var result = new HashSet<(string Kind, string Id)>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT item_kind, item_id FROM excluded_recommendations WHERE user_id = $uid;";
        cmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            if (ExclusionKind(reader.GetString(0)) is { } kind && Guid.TryParse(reader.GetString(1), out var id))
            {
                result.Add((kind, id.ToString("N")));
            }
        }

        return result;
    }

    public async Task SetExcludedAsync(Guid userId, string itemId, bool excluded, string? itemKind = null)
    {
        var id = Guid.Parse(itemId).ToString("N");
        var kind = itemKind == null && !excluded ? null :
            ExclusionKind(itemKind ?? "song") ?? throw new ArgumentException("Invalid exclusion kind", nameof(itemKind));
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            using var tx = conn.BeginTransaction();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
            cmd.Parameters.AddWithValue("$iid", id);
            cmd.Parameters.AddWithValue("$kind", (object?)kind ?? DBNull.Value);
            if (excluded)
            {
                cmd.CommandText = """
                    INSERT OR REPLACE INTO excluded_recommendations (user_id, item_id, item_kind, excluded_at)
                    VALUES ($uid, $iid, $kind, $ts);
                    """;
                cmd.Parameters.AddWithValue("$ts", NowMs());
            }
            else
            {
                // Older clients delete by ID alone.
                cmd.CommandText = """
                    DELETE FROM excluded_recommendations WHERE user_id = $uid AND item_id = $iid
                        AND ($kind IS NULL OR item_kind = $kind);
                    """;
            }

            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            cmd.Parameters.Clear();
            cmd.CommandText = "DELETE FROM recommendation_cache WHERE cache_key GLOB $mix OR cache_key GLOB $dial;";
            cmd.Parameters.AddWithValue("$mix", $"mix:{userId:N}:*");
            cmd.Parameters.AddWithValue("$dial", $"speeddial:{userId:N}:*");
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            tx.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task InsertTelemetryEventsAsync(
        Guid userId,
        IEnumerable<(string EventType, string? ItemId, string? PayloadJson, long CreatedAt)> events)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var tx = conn.BeginTransaction();
            foreach (var ev in events)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO telemetry_events (user_id, event_type, item_id, payload_json, created_at)
                    VALUES ($uid, $type, $iid, $payload, $ts);
                    """;
                cmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
                cmd.Parameters.AddWithValue("$type", ev.EventType);
                cmd.Parameters.AddWithValue("$iid", (object?)ev.ItemId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$payload", (object?)ev.PayloadJson ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ts", ev.CreatedAt > 0 ? ev.CreatedAt : NowMs());
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await tx.CommitAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<Dictionary<string, int>> GetEarlySkipCountsAsync(Guid userId)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT item_id, COUNT(*)
            FROM telemetry_events
            WHERE user_id = $uid AND event_type = 'early_skip' AND item_id IS NOT NULL
            GROUP BY item_id;
            """;
        cmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            counts[reader.GetString(0)] = reader.GetInt32(1);
        }

        return counts;
    }

    public async Task<Dictionary<string, int>> GetRecentImpressionsAsync(Guid userId, long sinceMs)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT item_id, COUNT(*)
            FROM telemetry_events
            WHERE user_id = $uid
              AND event_type = 'speed_dial_impression'
              AND item_id IS NOT NULL
              AND created_at >= $since
            GROUP BY item_id;
            """;
        cmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
        cmd.Parameters.AddWithValue("$since", sinceMs);
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            counts[reader.GetString(0)] = reader.GetInt32(1);
        }

        return counts;
    }

    public async Task<(int TotalPlays, long EarliestEventMs, Dictionary<string, int> TrackPlays)>
        GetListeningStatsEventsAsync(Guid userId, long sinceMs, CancellationToken ct = default)
    {
        var total = 0;
        long earliest = 0;
        var trackPlays = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT item_id, COUNT(*), MIN(created_at)
                FROM telemetry_events
                WHERE user_id = $uid
                  AND event_type IN ('play_start', 'play_complete', 'track_play')
                  AND item_id IS NOT NULL
                  AND created_at >= $since
                GROUP BY item_id;
                """;
            cmd.Parameters.AddWithValue("$uid", userId.ToString("D"));
            cmd.Parameters.AddWithValue("$since", sinceMs);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var count = reader.GetInt32(1);
                var minTs = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
                trackPlays[id] = count;
                total += count;
                if (minTs > 0 && (earliest == 0 || minTs < earliest))
                {
                    earliest = minTs;
                }
            }
        }

        return (total, earliest, trackPlays);
    }

    public async Task<(string PayloadJson, long UpdatedAt)?> GetCacheAsync(string cacheKey)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json, updated_at FROM recommendation_cache WHERE cache_key = $key LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", cacheKey);
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (await reader.ReadAsync().ConfigureAwait(false))
        {
            return (reader.GetString(0), reader.GetInt64(1));
        }

        return null;
    }

    public async Task SetCacheAsync(string cacheKey, string payloadJson, long? nowMsOverride = null)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO recommendation_cache (cache_key, payload_json, updated_at)
                VALUES ($key, $json, $ts)
                ON CONFLICT(cache_key) DO UPDATE SET
                    payload_json = excluded.payload_json,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$key", cacheKey);
            cmd.Parameters.AddWithValue("$json", payloadJson);
            cmd.Parameters.AddWithValue("$ts", nowMsOverride ?? NowMs());
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _writeLock.Dispose();
    }
}
