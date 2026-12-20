using System.Reflection;
using Jellyfin.Plugin.Janthina.Api;
using Jellyfin.Plugin.Janthina.Data;
using Microsoft.AspNetCore.Mvc;
using Jellyfin.Plugin.Janthina.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

public sealed class PodcastSyncTests : IDisposable
{
    private readonly Guid _user = Guid.NewGuid();

    [Fact]
    public void LegacyWholeRowUploadsCannotReachSparseMerge()
    {
        var endpoint = typeof(JanthinaController).GetMethod(nameof(JanthinaController.PostPodcastSync))!;
        var route = Assert.Single(endpoint.GetCustomAttributes<HttpPostAttribute>());
        Assert.Equal("podcasts/sync/v2", route.Template);
    }
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.db");

    public void Dispose()
    {
        using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared
        }.ToString());
        SqliteConnection.ClearPool(pool);
        File.Delete(_path);
        File.Delete(_path + "-shm");
        File.Delete(_path + "-wal");
    }

    private object? Sql(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", _user.ToString("D"));
        return cmd.ExecuteScalar();
    }

    [Fact]
    public async Task ReplayDoesNotRepublishRowsOrAdvanceCursor()
    {
        using var store = new JanthinaStore(_path);
        var request = new PodcastSyncRequest
        {
            Subscriptions = [new() { FeedUrl = "gone", IsDeleted = true, UpdatedAt = 100 }],
            EpisodeStates = [new() { EpisodeId = "pod:e", PositionMs = 400, UpdatedAt = 100 }]
        };
        var first = await store.MergePodcastSyncAsync(_user, request);
        request.SinceMs = first.ServerTimeMs;
        var replay = await store.MergePodcastSyncAsync(_user, request);
        Assert.Empty(replay.Subscriptions);
        Assert.Empty(replay.EpisodeStates);
        Assert.Equal(first.ServerTimeMs, replay.ServerTimeMs);
        request.Subscriptions[0].IsDeleted = false;
        request.EpisodeStates[0].UpdatedAt = 50;
        var stale = await store.MergePodcastSyncAsync(_user, request);
        Assert.Equal(first.ServerTimeMs, stale.ServerTimeMs);
        Assert.True(Assert.Single((await store.GetPodcastSyncAsync(_user, 0)).Subscriptions).IsDeleted);
    }

    [Fact]
    public async Task IndependentFieldRevisionsSurviveInboxEditAndReplay()
    {
        using var store = new JanthinaStore(_path);
        async Task<EpisodeStateDto> Patch(string json)
        {
            var state = System.Text.Json.JsonSerializer.Deserialize<EpisodeStateDto>(json)!;
            var response = await store.MergePodcastSyncAsync(_user, new() { EpisodeStates = [state] });
            return Assert.Single(response.EpisodeStates);
        }

        await Patch("""{"EpisodeId":"pod:e","PositionMs":45000,"UpdatedAt":100}""");
        var inbox = await Patch("""{"EpisodeId":"pod:e","InboxState":1,"UpdatedAt":500}""");
        Assert.Equal(45000, inbox.PositionMs);
        var done = await Patch("""{"EpisodeId":"pod:e","Played":true,"PositionMs":0,"UpdatedAt":200}""");
        Assert.True(done.Played);
        Assert.Equal(0, done.PositionMs);
        Assert.Equal(1, done.InboxState);
        var edited = await Patch("""
            {"EpisodeId":"pod:e","Played":false,"PlayedUpdatedAt":100,"PositionMs":45000,"PositionUpdatedAt":100,
              "InboxState":-1,"InboxUpdatedAt":600,"UpdatedAt":600}
            """);
        Assert.True(edited.Played);
        Assert.Equal(0, edited.PositionMs);
        Assert.Equal(-1, edited.InboxState);
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(edited);
        Assert.Equal(200, wire.GetProperty("PositionUpdatedAt").GetInt64());
        Assert.Equal(200, wire.GetProperty("PlayedUpdatedAt").GetInt64());
        Assert.Equal(600, wire.GetProperty("InboxUpdatedAt").GetInt64());
        var reset = await Patch("""{"EpisodeId":"pod:e","Played":false,"InboxState":0,"UpdatedAt":700}""");
        Assert.False(reset.Played);
        Assert.Equal(0, reset.InboxState);
    }

    [Fact]
    public async Task ZeroDefaultUpgradePreservesPublishedCursorAndExistingSequence()
    {
        SeedLegacy();
        Sql("""
            ALTER TABLE podcast_subscriptions ADD COLUMN server_seq INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE episode_states ADD COLUMN server_seq INTEGER NOT NULL DEFAULT 0;
            UPDATE podcast_subscriptions SET server_seq = 9 WHERE feed_url = 'feed';
            CREATE TABLE sync_meta (key TEXT PRIMARY KEY, val INTEGER NOT NULL DEFAULT 0);
            INSERT INTO sync_meta VALUES ('podcast_seq', 15);
            """);
        using var store = new JanthinaStore(_path);
        var delta = await store.GetPodcastSyncAsync(_user, 15);
        Assert.True(Assert.Single(delta.Subscriptions).IsDeleted);
        Assert.Single(delta.EpisodeStates);
        Assert.Equal(17, delta.ServerTimeMs);
        Assert.Equal(2, System.Text.Json.JsonSerializer.SerializeToElement(delta).GetProperty("CursorVersion").GetInt32());
    }

    [Fact]
    public async Task EqualRevisionCompletionBeatsLastSampleAndStaysReset()
    {
        using var store = new JanthinaStore(_path);
        var sample = new PodcastSyncRequest
        {
            EpisodeStates = [new() { EpisodeId = "pod:e", PositionMs = 45000, UpdatedAt = 100 }]
        };
        var first = await store.MergePodcastSyncAsync(_user, sample);
        var done = await store.MergePodcastSyncAsync(_user, new()
        {
            SinceMs = first.ServerTimeMs,
            EpisodeStates = [new() { EpisodeId = "pod:e", PositionMs = 0, Played = true, UpdatedAt = 100 }]
        });
        Assert.Equal(0, Assert.Single(done.EpisodeStates).PositionMs);
        sample.SinceMs = done.ServerTimeMs;
        var replay = await store.MergePodcastSyncAsync(_user, sample);
        Assert.Empty(replay.EpisodeStates);
        Assert.Equal(done.ServerTimeMs, replay.ServerTimeMs);
    }

    private void SeedLegacy() => Sql("""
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
            INSERT INTO podcast_subscriptions (user_id,feed_url,title,author,is_deleted,updated_at)
            VALUES ($id,'feed','Fixture','Host',0,1000), ($id,'gone','','',1,2000);
            INSERT INTO episode_states (user_id,episode_id,position_ms,updated_at)
            VALUES ($id,'pod:fixture',30000,1000);
            """);

    [Fact]
    public async Task UpgradeReturnsAllRowsOnceEvenWithLegacyTimestampCursor()
    {
        SeedLegacy();
        using var store = new JanthinaStore(_path);
        var fresh = await store.GetPodcastSyncAsync(_user, 0);
        Assert.Equal(2, fresh.Subscriptions.Count);
        Assert.Equal(2000, Assert.Single(fresh.Subscriptions, s => s.IsDeleted).UpdatedAt);
        Assert.Equal(30000, Assert.Single(fresh.EpisodeStates).PositionMs);
        Assert.True(fresh.ServerTimeMs > 0);
        var old = await store.MergePodcastSyncAsync(_user, new() { SinceMs = 1700000000000 });
        Assert.Equal(2, old.Subscriptions.Count);
        Assert.Single(old.EpisodeStates);
        using var reopened = new JanthinaStore(_path);
        var delta = await reopened.GetPodcastSyncAsync(_user, fresh.ServerTimeMs);
        Assert.Empty(delta.Subscriptions);
        Assert.Empty(delta.EpisodeStates);
        Assert.Equal(fresh.ServerTimeMs, delta.ServerTimeMs);
    }

    [Fact]
    public void InterruptedBackfillRollsBackBothTablesAndRetries()
    {
        SeedLegacy();
        Sql("""
            CREATE TRIGGER fail BEFORE UPDATE ON episode_states BEGIN SELECT RAISE(ABORT,'stop'); END;
            """);
        Assert.Throws<SqliteException>(() => new JanthinaStore(_path));
        Assert.Equal(0L, Sql("SELECT count(*) FROM pragma_table_info('podcast_subscriptions') WHERE name='server_seq'"));
        Assert.Null(Sql("SELECT val FROM sync_meta WHERE key='podcast_seq'"));
        Sql("DROP TRIGGER fail");
        using var store = new JanthinaStore(_path);
        Assert.Equal(3L, Sql("SELECT val FROM sync_meta WHERE key='podcast_seq'"));
    }
}
