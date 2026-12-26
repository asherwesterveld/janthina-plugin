using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Jellyfin.Plugin.Janthina.Services;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

public sealed class JanthinaStoreTests : IDisposable
{
    private readonly string _dbPath;
    private readonly JanthinaStore _store;

    public JanthinaStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"janthina_test_{Guid.NewGuid():N}.db");
        _store = new JanthinaStore(_dbPath);
    }

    public void Dispose()
    {
        _store.Dispose();
        if (File.Exists(_dbPath))
        {
            File.Delete(_dbPath);
        }
    }

    [Fact]
    public async Task Exclusions_KeepKindsAndInvalidateOnlyOwnersCachesOnBothChanges()
    {
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var id = Guid.NewGuid();
        var mix = $"mix:{owner:N}:supermix";
        var dial = $"speeddial:{owner:N}:all:2:0";
        var untouched = $"mix:{other:N}:supermix";
        await _store.SetCacheAsync(untouched, "other");
        await _store.SetCacheAsync(mix, "old");
        await _store.SetCacheAsync(dial, "old");
        await _store.SetExcludedAsync(owner, id.ToString("D").ToUpperInvariant(), true, "Artist");
        Assert.Null(await _store.GetCacheAsync(mix));
        Assert.Null(await _store.GetCacheAsync(dial));
        await _store.SetExcludedAsync(owner, id.ToString("N"), true, "album");
        Assert.Equal(id.ToString("N"), Assert.Single(await _store.GetExcludedIdsAsync(owner)));
        Assert.Contains(("artist", id.ToString("N")), await _store.GetTypedExclusionsAsync(owner));
        await _store.SetCacheAsync(mix, "filtered");
        await _store.SetExcludedAsync(owner, id.ToString("N"), false, "artist");
        Assert.Equal(("album", id.ToString("N")), Assert.Single(await _store.GetTypedExclusionsAsync(owner)));
        Assert.Null(await _store.GetCacheAsync(mix));
        Assert.NotNull(await _store.GetCacheAsync(untouched));
        Assert.Empty(await _store.GetExcludedIdsAsync(other));
        await _store.SetExcludedAsync(owner, id.ToString(), false);
        Assert.Empty(await _store.GetExcludedIdsAsync(owner));
    }

    [Fact]
    public async Task Exclusions_UpgradeLegacyRowsAndAllowCanonicalRemoval()
    {
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                DROP TABLE excluded_recommendations;
                CREATE TABLE excluded_recommendations(user_id TEXT, item_id TEXT, item_kind TEXT,
                    excluded_at INTEGER, PRIMARY KEY(user_id, item_id));
                INSERT INTO excluded_recommendations VALUES($user, $id, 'Artist', 10);
                """;
            cmd.Parameters.AddWithValue("$user", user.ToString());
            cmd.Parameters.AddWithValue("$id", id.ToString().ToUpperInvariant());
            cmd.ExecuteNonQuery();
        }

        using var upgraded = new JanthinaStore(_dbPath);
        Assert.Equal(("artist", id.ToString("N")), Assert.Single(await upgraded.GetTypedExclusionsAsync(user)));
        await upgraded.SetExcludedAsync(user, id.ToString("N"), false, "artist");
        Assert.Empty(await upgraded.GetExcludedIdsAsync(user));
    }

    [Fact]
    public async Task PodcastSync_IsolatesUsersAndResolvesLww()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        await _store.MergePodcastSyncAsync(userA, new PodcastSyncRequest
        {
            SinceMs = 0,
            Subscriptions =
            [
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/a.xml",
                    Title = "Show A",
                    Author = "Host",
                    AutoDownload = false,
                    DefaultSpeed = 1.25,
                    UpdatedAt = 1000
                }
            ],
            EpisodeStates =
            [
                new EpisodeStateDto
                {
                    EpisodeId = "pod:1",
                    Played = true,
                    InboxState = -1,
                    PositionMs = 45000,
                    UpdatedAt = 1000
                }
            ]
        });

        // Stale update (older timestamp) must NOT overwrite newer row.
        await _store.MergePodcastSyncAsync(userA, new PodcastSyncRequest
        {
            SinceMs = 0,
            Subscriptions =
            [
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/a.xml",
                    Title = "Stale Title",
                    Author = "Host",
                    UpdatedAt = 500
                }
            ],
            EpisodeStates =
            [
                new EpisodeStateDto
                {
                    EpisodeId = "pod:1",
                    Played = false,
                    InboxState = 0,
                    PositionMs = 0,
                    UpdatedAt = 500
                }
            ]
        });

        // Newer update MUST overwrite.
        var merge2 = await _store.MergePodcastSyncAsync(userA, new PodcastSyncRequest
        {
            SinceMs = 0,
            Subscriptions =
            [
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/a.xml",
                    Title = "Show A v2",
                    Author = "Host",
                    AutoDownload = true,
                    DefaultSpeed = 1.5,
                    UpdatedAt = 2000
                }
            ]
        });

        var resA = await _store.GetPodcastSyncAsync(userA, 0);
        Assert.Single(resA.Subscriptions);
        Assert.Equal("Show A v2", resA.Subscriptions[0].Title);
        Assert.True(resA.Subscriptions[0].AutoDownload);
        Assert.Equal(1.5, resA.Subscriptions[0].DefaultSpeed);
        Assert.Single(resA.EpisodeStates);
        Assert.True(resA.EpisodeStates[0].Played);
        Assert.Equal(-1, resA.EpisodeStates[0].InboxState);
        Assert.Equal(45000, resA.EpisodeStates[0].PositionMs);

        // User B must be completely isolated.
        var resB = await _store.GetPodcastSyncAsync(userB, 0);
        Assert.Empty(resB.Subscriptions);
        Assert.Empty(resB.EpisodeStates);

        // Incremental sync using server_seq cursor returns only rows changed after cursor.
        var deltaA = await _store.GetPodcastSyncAsync(userA, merge2.ServerTimeMs - 1);
        Assert.Single(deltaA.Subscriptions);
        Assert.Empty(deltaA.EpisodeStates);

        // Skewed client clock in the far future is clamped to ~now + 5 min.
        var farFuture = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 365L * 24 * 60 * 60 * 1000;
        var skewed = await _store.MergePodcastSyncAsync(userA, new PodcastSyncRequest
        {
            SinceMs = merge2.ServerTimeMs,
            Subscriptions =
            [
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/skewed.xml",
                    Title = "Skewed",
                    UpdatedAt = farFuture
                }
            ]
        });
        Assert.Single(skewed.Subscriptions);
        Assert.True(skewed.Subscriptions[0].UpdatedAt < farFuture);
    }

    [Fact]
    public async Task PruneOldTombstones_DeletesOnlyExpiredDeletedSubscriptions()
    {
        var user = Guid.NewGuid();
        const long dayMs = 24L * 60 * 60 * 1000;
        const long now = 200 * dayMs;

        await _store.MergePodcastSyncAsync(user, new PodcastSyncRequest
        {
            Subscriptions =
            [
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/old-deleted.xml",
                    Title = "Old Deleted",
                    IsDeleted = true,
                    UpdatedAt = now - 100 * dayMs
                },
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/recent-deleted.xml",
                    Title = "Recent Deleted",
                    IsDeleted = true,
                    UpdatedAt = now - 10 * dayMs
                },
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/old-active.xml",
                    Title = "Old Active",
                    IsDeleted = false,
                    UpdatedAt = now - 150 * dayMs
                }
            ]
        });

        var pruned = await _store.PruneOldTombstonesAsync(90, nowMsOverride: now);
        Assert.Equal(1, pruned);

        var remaining = await _store.GetPodcastSyncAsync(user, 0);
        Assert.Equal(2, remaining.Subscriptions.Count);
        Assert.DoesNotContain(remaining.Subscriptions, s => s.FeedUrl.EndsWith("old-deleted.xml", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preferences_UseLwwAndIsolateUsers()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        await _store.UpsertPreferencesAsync(userA, new UserPreferencesDto
        {
            Json = "{\"theme\":\"gruvbox\"}",
            UpdatedAt = 2000
        });
        await _store.UpsertPreferencesAsync(userA, new UserPreferencesDto
        {
            Json = "{\"theme\":\"old\"}",
            UpdatedAt = 1000
        });

        var prefsA = await _store.GetPreferencesAsync(userA);
        Assert.NotNull(prefsA);
        Assert.Equal("{\"theme\":\"gruvbox\"}", prefsA.Json);
        Assert.Equal(2000, prefsA.UpdatedAt);

        Assert.Null(await _store.GetPreferencesAsync(userB));
    }

    [Fact]
    public async Task MediaRequests_CreateListDelete()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var created = await _store.CreateMediaRequestAsync(userA, new CreateMediaRequestDto
        {
            Title = "Shut Up",
            Artist = "Alan Walker",
            Kind = "music",
            SourceUrl = "https://example.com/track"
        });

        var listA = await _store.GetMediaRequestsAsync(userA);
        Assert.Single(listA);
        Assert.Equal(created.Id, listA[0].Id);
        Assert.Equal("pending", listA[0].Status);

        Assert.Empty(await _store.GetMediaRequestsAsync(userB));
        Assert.False(await _store.DeleteMediaRequestAsync(userB, created.Id));
        Assert.True(await _store.DeleteMediaRequestAsync(userA, created.Id));
        Assert.Empty(await _store.GetMediaRequestsAsync(userA));
    }

    [Fact]
    public async Task MediaRequests_UpdateAndApplySheetStatuses()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var created = await _store.CreateMediaRequestAsync(
            userA,
            new CreateMediaRequestDto
            {
                Title = "Original",
                Artist = "Band",
                Notes = "FLAC preferred"
            },
            username: "asher");

        Assert.Equal("asher", created.Username);
        Assert.Equal("FLAC preferred", created.Notes);

        // User B cannot update User A's request unless admin.
        Assert.Null(await _store.UpdateMediaRequestAsync(
            userB,
            created.Id,
            new UpdateMediaRequestDto { Title = "Hacked" }));

        var updated = await _store.UpdateMediaRequestAsync(
            userA,
            created.Id,
            new UpdateMediaRequestDto { Title = "Edited Title", Notes = "Deluxe edition", Status = "fulfilled" });
        Assert.NotNull(updated);
        Assert.Equal("Edited Title", updated.Title);
        Assert.Equal("Deluxe edition", updated.Notes);
        Assert.Equal("pending", updated.Status);

        var adminUpdated = await _store.UpdateMediaRequestAsync(
            Guid.Empty,
            created.Id,
            new UpdateMediaRequestDto { Status = "rejected" },
            isAdmin: true);
        Assert.NotNull(adminUpdated);
        Assert.Equal("rejected", adminUpdated.Status);

        await _store.AcknowledgeSheetRequestAsync(created.Id, revision: 3);
        var applied = await _store.ApplySheetStatusUpdatesAsync(new Dictionary<string, SheetStatus>
        {
            [created.Id] = new("fulfilled", Revision: 3, EditRevision: 1)
        });
        Assert.Equal(1, applied);

        var list = await _store.GetMediaRequestsAsync(userA);
        Assert.Equal("fulfilled", list[0].Status);

        using var sheetsClient = new GoogleSheetsSyncClient(Microsoft.Extensions.Logging.Abstractions.NullLogger<GoogleSheetsSyncClient>.Instance);
        var noSecretRes = await sheetsClient.PullStatusesAsync("https://bridge.invalid", "");
        Assert.Null(noSecretRes);
    }

    [Fact]
    public async Task SchemaUserVersionAndMaintenance_WorkCleanly()
    {
        Assert.Equal(2, _store.GetSchemaUserVersion());
        var pruned = await _store.RunMaintenanceAsync(tombstoneRetentionDays: 30);
        Assert.True(pruned >= 0);
    }

    [Fact]
    public async Task RunMaintenance_PrunesTombstonesStaleCachesAndOldTelemetryWhileKeepingActiveRows()
    {
        var user = Guid.NewGuid();
        const long dayMs = 24L * 60 * 60 * 1000;
        const long now = 200 * dayMs;

        await _store.MergePodcastSyncAsync(user, new PodcastSyncRequest
        {
            CursorVersion = PodcastSyncResponse.CurrentVersion,
            Subscriptions =
            [
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/expired-deleted.xml",
                    Title = "Expired Deleted",
                    IsDeleted = true,
                    UpdatedAt = now - 45 * dayMs
                },
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/recent-deleted.xml",
                    Title = "Recent Deleted",
                    IsDeleted = true,
                    UpdatedAt = now - 5 * dayMs
                },
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/old-active.xml",
                    Title = "Old Active",
                    IsDeleted = false,
                    UpdatedAt = now - 90 * dayMs
                }
            ],
            EpisodeStates =
            [
                new EpisodeStateDto
                {
                    EpisodeId = "ep:old-active",
                    Played = true,
                    InboxState = -1,
                    PositionMs = 1234,
                    UpdatedAt = now - 90 * dayMs
                }
            ]
        });

        var trackId = Guid.NewGuid().ToString("N");
        await _store.SetDislikedTrackAsync(user, trackId, disliked: true);
        await _store.UpsertFollowedArtistsAsync(user, new FollowedArtistsDto
        {
            Artists = ["Daft Punk"],
            UpdatedAt = now - 90 * dayMs
        });

        await _store.SetCacheAsync("mix:stale", "{}", nowMsOverride: now - 2 * dayMs);
        await _store.SetCacheAsync("mix:fresh", "{}", nowMsOverride: now - 60_000);

        await _store.InsertTelemetryEventsAsync(user,
        [
            ("early_skip", trackId, null, now - 45 * dayMs),
            ("early_skip", trackId, null, now - 5 * dayMs)
        ]);

        var pruned = await _store.RunMaintenanceAsync(tombstoneRetentionDays: 30, nowMsOverride: now);
        Assert.Equal(3, pruned);

        var syncAfter = await _store.GetPodcastSyncAsync(user, 0);
        Assert.Equal(2, syncAfter.Subscriptions.Count);
        Assert.DoesNotContain(syncAfter.Subscriptions, s => s.FeedUrl.EndsWith("expired-deleted.xml", StringComparison.Ordinal));
        Assert.Single(syncAfter.EpisodeStates);

        Assert.Contains(trackId, await _store.GetDislikedTrackIdsAsync(user));
        Assert.Single((await _store.GetFollowedArtistsAsync(user))!.Artists);

        Assert.Null(await _store.GetCacheAsync("mix:stale"));
        Assert.NotNull(await _store.GetCacheAsync("mix:fresh"));

        var skipCounts = await _store.GetEarlySkipCountsAsync(user);
        Assert.Equal(1, skipCounts[trackId]);
    }

    [Fact]
    public async Task GetDislikedTrackIds_RespectsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _store.GetDislikedTrackIdsAsync(Guid.NewGuid(), cts.Token));
    }
}
