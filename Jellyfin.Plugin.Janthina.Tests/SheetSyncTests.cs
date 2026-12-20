using System.Net;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Janthina.Api;
using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Jellyfin.Plugin.Janthina.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

public sealed class SheetSyncTests : IDisposable
{
    [Theory]
    [InlineData(nameof(JanthinaController.SyncRequestsWithSheet))]
    [InlineData(nameof(JanthinaController.GetAdminRequests))]
    public void GlobalSyncUsesJellyfinElevationPolicy(string action)
    {
        var endpoint = typeof(JanthinaController).GetMethod(action)!;
        Assert.Contains(endpoint.GetCustomAttributes<AuthorizeAttribute>(), attr => attr.Policy == "RequiresElevation");
    }

    private readonly string _directory = Directory.CreateTempSubdirectory("janthina-sheet-").FullName;

    [Fact]
    public async Task PendingLocalStatusCannotBeRevertedByThePreviousSheetSnapshot()
    {
        using var store = OpenStore();
        var user = Guid.NewGuid();
        var request = await store.CreateMediaRequestAsync(user, new CreateMediaRequestDto { Title = "Fixture" });
        await store.AcknowledgeSheetRequestAsync(request.Id, revision: 1);
        await store.UpdateMediaRequestAsync(user, request.Id, new UpdateMediaRequestDto { Status = "fulfilled" }, isAdmin: true);

        Assert.Equal(0, await store.ApplySheetStatusUpdatesAsync(new Dictionary<string, SheetStatus>
        {
            [request.Id] = new("pending", Revision: 1, EditRevision: 1)
        }));

        Assert.Equal("fulfilled", Assert.Single(await store.GetMediaRequestsAsync(user)).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"error\":\"unauthorized\"}", false)]
    [InlineData(HttpStatusCode.BadGateway, "{\"ok\":true}", false)]
    [InlineData(HttpStatusCode.OK, "not JSON", false)]
    [InlineData(HttpStatusCode.OK, "{\"ok\":true}", true)]
    public async Task PushRequiresSuccessfulApplicationAcknowledgement(HttpStatusCode code, string body, bool acknowledged)
    {
        using var client = NewClient(new FixtureHandler((_, _) => Task.FromResult(new HttpResponseMessage(code)
        {
            Content = new StringContent(body)
        })));
        Assert.Equal(acknowledged, await client.PushDeleteAsync(Url, "fixture", "id"));
    }

    [Fact]
    public async Task UnversionedSnapshotsCannotChangeStatus()
    {
        using var store = OpenStore();
        var user = Guid.NewGuid();
        var request = await store.CreateMediaRequestAsync(user, new CreateMediaRequestDto { Title = "Fixture" });
        await store.UpdateMediaRequestAsync(user, request.Id, new UpdateMediaRequestDto { Status = "fulfilled" }, isAdmin: true);
        Assert.Equal(0, await store.ApplySheetStatusUpdatesAsync(new Dictionary<string, string> { [request.Id] = "pending" }));
    }

    [Fact]
    public async Task RetryBeforePullSurvivesRestartAndSerializesConcurrentSyncs()
    {
        var user = Guid.NewGuid();
        var snapshot = new Dictionary<string, object>();
        var calls = new List<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = NewClient(new FixtureHandler(async (body, ct) =>
        {
            var action = body.GetProperty("action").GetString()!;
            calls.Add(action);
            if (action == "sync-upsert")
            {
                Assert.Equal(3, body.GetProperty("revision").GetInt64());
                Assert.Equal(2, body.GetProperty("statusRevision").GetInt64());
                Assert.Equal("fulfilled", body.GetProperty("item").GetProperty("status").GetString());
                if (calls.Count == 1) return Reply("{\"error\":\"busy\"}");
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return Reply("{\"ok\":true}");
            }

            return Reply(JsonSerializer.Serialize(new { ok = true, statuses = snapshot }));
        }));
        using (var first = OpenStore())
        {
            var item = await first.CreateMediaRequestAsync(user, new CreateMediaRequestDto { Title = "test" });
            await first.UpdateMediaRequestAsync(user, item.Id, new UpdateMediaRequestDto { Status = "fulfilled" }, true);
            await first.UpdateMediaRequestAsync(user, item.Id, new UpdateMediaRequestDto { Title = "edited" });
            snapshot[item.Id] = new { revision = 3, editRevision = 2, status = "rejected" };
            await client.SyncAsync(first, Url, "fixture");
            Assert.Equal("fulfilled", Assert.Single(await first.GetMediaRequestsAsync(user)).Status);
        }

        using var store = OpenStore();
        var retry = client.SyncAsync(store, Url, "fixture");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var concurrent = client.SyncAsync(store, Url, "fixture");
        Assert.Equal(new[] { "sync-upsert", "sync-upsert" }, calls);
        release.SetResult();
        await Task.WhenAll(retry, concurrent);
        Assert.Equal(new[] { "sync-upsert", "sync-upsert", "sync-list", "sync-list" }, calls);
        var updated = Assert.Single(await store.GetMediaRequestsAsync(user));
        Assert.Equal("rejected", updated.Status);
        foreach (var edit in new[] { new SheetStatus("pending", 3, 1), new SheetStatus("bogus", 3, 3), new SheetStatus("pending", 2, 9) })
        {
            Assert.Equal(0, await store.ApplySheetStatusUpdatesAsync(new Dictionary<string, SheetStatus> { [updated.Id] = edit }));
        }
    }

    [Fact]
    public async Task FailedDeleteIsRetriedOnceAfterRestartAndOnlyForAnAuthorizedDeletion()
    {
        var calls = new List<string>();
        var user = Guid.NewGuid();
        using var client = NewClient(new FixtureHandler((body, _) =>
        {
            var action = body.GetProperty("action").GetString()!;
            calls.Add(action);
            return Task.FromResult(Reply(calls.Count == 1 ? "{}" : "{\"ok\":true,\"statuses\":{}}"));
        }));
        using (var first = OpenStore())
        {
            var item = await first.CreateMediaRequestAsync(user, new CreateMediaRequestDto { Title = "test" });
            Assert.False(await first.DeleteMediaRequestAsync(Guid.NewGuid(), item.Id));
            Assert.True(await first.DeleteMediaRequestAsync(user, item.Id));
            await client.SyncAsync(first, Url, "fixture", requestId: item.Id);
        }

        using var store = OpenStore();
        await client.SyncAsync(store, Url, "fixture");
        await client.SyncAsync(store, Url, "fixture");
        Assert.Equal(new[] { "sync-delete", "sync-delete", "sync-list", "sync-list" }, calls);
    }

    [Fact]
    public async Task BrokenPushDoesNotBlockEditsOnAcknowledgedRows()
    {
        using var store = OpenStore();
        var user = Guid.NewGuid();
        var good = await store.CreateMediaRequestAsync(user, new CreateMediaRequestDto { Title = "good" });
        await store.AcknowledgeSheetRequestAsync(good.Id, 1);
        var bad = await store.CreateMediaRequestAsync(user, new CreateMediaRequestDto { Title = "bad" });
        var statuses = new Dictionary<string, object>
        {
            [good.Id] = new { revision = 1, editRevision = 1, status = "fulfilled" },
            [bad.Id] = new { revision = 1, editRevision = 1, status = "rejected" }
        };
        using var client = NewClient(new FixtureHandler((body, _) => Task.FromResult(Reply(
            body.GetProperty("action").GetString() == "sync-list"
                ? JsonSerializer.Serialize(new { ok = true, statuses }) : "{}"))));
        await client.SyncAsync(store, Url, "fixture");
        var results = (await store.GetMediaRequestsAsync(user)).ToDictionary(row => row.Id);
        Assert.Equal("fulfilled", results[good.Id].Status);
        Assert.Equal("pending", results[bad.Id].Status);
    }

    private const string Url = "https://bridge.invalid";
    private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static GoogleSheetsSyncClient NewClient(HttpMessageHandler handler) =>
        new(NullLogger<GoogleSheetsSyncClient>.Instance, handler);

    private sealed class FixtureHandler(Func<JsonElement, CancellationToken, Task<HttpResponseMessage>> reply)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var text = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var body = JsonDocument.Parse(text);
            return await reply(body.RootElement, cancellationToken);
        }
    }

    private JanthinaStore OpenStore() => new(Path.Combine(_directory, "fixture.db"));

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
