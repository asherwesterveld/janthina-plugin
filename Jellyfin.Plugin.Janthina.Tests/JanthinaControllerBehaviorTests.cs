using System.Net;
using System.Security.Claims;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Janthina.Api;
using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Jellyfin.Plugin.Janthina.Services;
using Jellyfin.Plugin.Janthina.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

[Collection("PluginInstance")]
public sealed class JanthinaControllerBehaviorTests : IDisposable
{
    private readonly PluginTestHost _host;
    private readonly string _dbPath;
    private readonly JanthinaStore _store;

    public JanthinaControllerBehaviorTests(PluginTestHost host)
    {
        _host = host;
        _host.SaveConfigSnapshot();
        var cfg = Plugin.Instance!.Configuration;
        cfg.EnablePodcastSync = true;
        cfg.EnableSmartMixes = true;
        cfg.EnablePreferencesSync = true;
        cfg.EnableMediaRequests = true;
        cfg.GoogleSheetsWebhookUrl = string.Empty;
        cfg.GoogleSheetsWebhookSecret = string.Empty;
        cfg.TombstoneRetentionDays = 30;

        _dbPath = Path.Combine(Path.GetTempPath(), $"janthina_behavior_{Guid.NewGuid():N}.db");
        _store = new JanthinaStore(_dbPath);
    }

    public void Dispose()
    {
        _host.RestoreConfigSnapshot();
        _store.Dispose();
        if (File.Exists(_dbPath))
        {
            File.Delete(_dbPath);
        }
    }

    private JanthinaController CreateController(
        User user,
        ILibraryManager? libraryManager = null,
        IUserDataManager? userDataManager = null,
        GoogleSheetsSyncClient? sheets = null)
    {
        libraryManager ??= InterfaceStub<ILibraryManager>.Create();
        userDataManager ??= InterfaceStub<IUserDataManager>.Create();
        var userManager = InterfaceStub<IUserManager>.Create((_, method, args) =>
        {
            if (method.Name == nameof(IUserManager.GetUserById) && args is [Guid id] && id == user.Id)
            {
                return user;
            }

            return null;
        });

        var audioMuse = new AudioMuseClient(NullLogger<AudioMuseClient>.Instance);
        sheets ??= new GoogleSheetsSyncClient(NullLogger<GoogleSheetsSyncClient>.Instance);
        var recommendations = new RecommendationEngine(
            _store, libraryManager, userManager, userDataManager, audioMuse);

        var controller = new JanthinaController(
            _store, libraryManager, userManager, userDataManager, audioMuse, sheets, recommendations);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("Jellyfin-UserId", user.Id.ToString("D"))],
                    "TestAuth"))
            }
        };
        return controller;
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("00000000000000000000000000000000")]
    public async Task Exclusions_RejectGuidEmptyWithBadRequest(string emptyGuid)
    {
        var user = new User("tester", "default", "default");
        var controller = CreateController(user);

        Assert.IsType<BadRequestResult>(await controller.AddExclusion(emptyGuid, new ExclusionRequestDto { ItemKind = "song" }));
        Assert.IsType<BadRequestResult>(await controller.RemoveExclusion(emptyGuid, "song"));
    }

    [Fact]
    public async Task DislikesAndExclusions_InvalidateMixCatalogCache()
    {
        var user = new User("tester", "default", "default");
        var track = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Holiday Song",
            Artists = ["Artist A"],
            Genres = ["Pop"]
        };

        var queryCalls = 0;
        var libraryManager = InterfaceStub<ILibraryManager>.Create((_, method, _) =>
        {
            if (method.Name == nameof(ILibraryManager.GetItemList))
            {
                Interlocked.Increment(ref queryCalls);
                return new List<BaseItem> { track };
            }

            return null;
        });

        var controller = CreateController(user, libraryManager);

        var first = Assert.IsType<OkObjectResult>(controller.GetMixCatalog().Result);
        var firstCards = Assert.IsType<List<MixCardDto>>(first.Value);
        var callsAfterFirst = queryCalls;
        Assert.True(callsAfterFirst > 0);

        // Second call hits MixCatalogCache without querying library again.
        var cached = Assert.IsType<OkObjectResult>(controller.GetMixCatalog().Result);
        Assert.Same(firstCards, cached.Value);
        Assert.Equal(callsAfterFirst, queryCalls);

        // AddDislike invalidates cache -> next GetMixCatalog rebuilds.
        Assert.IsType<NoContentResult>(await controller.AddDislike(track.Id.ToString("D")));
        var afterAddDislike = Assert.IsType<OkObjectResult>(controller.GetMixCatalog().Result);
        Assert.NotSame(firstCards, afterAddDislike.Value);
        Assert.True(queryCalls > callsAfterFirst);
        var callsAfterAddDislike = queryCalls;

        // RemoveDislike invalidates cache.
        Assert.IsType<NoContentResult>(await controller.RemoveDislike(track.Id.ToString("D")));
        var afterRemoveDislike = Assert.IsType<OkObjectResult>(controller.GetMixCatalog().Result);
        Assert.NotSame(afterAddDislike.Value, afterRemoveDislike.Value);
        Assert.True(queryCalls > callsAfterAddDislike);
        var callsAfterRemoveDislike = queryCalls;

        // AddExclusion invalidates cache.
        Assert.IsType<OkObjectResult>(await controller.AddExclusion(track.Id.ToString("D"), new ExclusionRequestDto { ItemKind = "song" }));
        var afterAddExclusion = Assert.IsType<OkObjectResult>(controller.GetMixCatalog().Result);
        Assert.NotSame(afterRemoveDislike.Value, afterAddExclusion.Value);
        Assert.True(queryCalls > callsAfterRemoveDislike);
        var callsAfterAddExclusion = queryCalls;

        // RemoveExclusion invalidates cache.
        Assert.IsType<OkObjectResult>(await controller.RemoveExclusion(track.Id.ToString("D"), "song"));
        var afterRemoveExclusion = Assert.IsType<OkObjectResult>(controller.GetMixCatalog().Result);
        Assert.NotSame(afterAddExclusion.Value, afterRemoveExclusion.Value);
        Assert.True(queryCalls > callsAfterAddExclusion);
    }

    [Fact]
    public void GetMixCatalog_UsesConfiguredSeasonalChristmasWindow()
    {
        var user = new User("seasonal", "default", "default");
        var christmasTrack = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Jingle Bells",
            Artists = ["Holiday Ensemble"],
            Genres = ["Christmas"]
        };

        var libraryManager = InterfaceStub<ILibraryManager>.Create((_, method, args) =>
        {
            if (method.Name == nameof(ILibraryManager.GetItemList) && args is [InternalItemsQuery q])
            {
                if (q.Genres is { Count: > 0 } && q.Genres.Contains("Christmas", StringComparer.OrdinalIgnoreCase))
                {
                    return new List<BaseItem> { christmasTrack };
                }

                if (!string.IsNullOrEmpty(q.SearchTerm))
                {
                    return new List<BaseItem> { christmasTrack };
                }

                return new List<BaseItem> { christmasTrack };
            }

            return null;
        });

        var cfg = Plugin.Instance!.Configuration;
        var controller = CreateController(user, libraryManager);

        // Configure window to cover the entire calendar year -> Christmas card must appear.
        cfg.DefaultChristmasStartMonth = 1;
        cfg.DefaultChristmasStartDay = 1;
        cfg.DefaultChristmasEndMonth = 12;
        cfg.DefaultChristmasEndDay = 31;

        var activeResult = Assert.IsType<OkObjectResult>(controller.GetMixCatalog(refresh: true).Result);
        var activeCards = Assert.IsType<List<MixCardDto>>(activeResult.Value);
        Assert.Contains(activeCards, c => c.Id == "christmas");

        // Configure window to a single day in a different month from today -> Christmas card must NOT appear.
        var offMonth = DateTime.UtcNow.Month == 6 ? 7 : 6;
        cfg.DefaultChristmasStartMonth = offMonth;
        cfg.DefaultChristmasStartDay = 10;
        cfg.DefaultChristmasEndMonth = offMonth;
        cfg.DefaultChristmasEndDay = 15;

        var inactiveResult = Assert.IsType<OkObjectResult>(controller.GetMixCatalog(refresh: true).Result);
        var inactiveCards = Assert.IsType<List<MixCardDto>>(inactiveResult.Value);
        Assert.DoesNotContain(inactiveCards, c => c.Id == "christmas");
    }

    [Fact]
    public async Task MaintenanceTask_RunsFullStoreMaintenanceAndReportsProgress()
    {
        var user = Guid.NewGuid();
        var nowMs = JanthinaStore.NowMs();
        const long dayMs = 24L * 60 * 60 * 1000;

        Plugin.Instance!.Configuration.TombstoneRetentionDays = 30;

        await _store.MergePodcastSyncAsync(user, new PodcastSyncRequest
        {
            CursorVersion = PodcastSyncResponse.CurrentVersion,
            Subscriptions =
            [
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/old-deleted.xml",
                    Title = "Old Deleted",
                    IsDeleted = true,
                    UpdatedAt = nowMs - 45 * dayMs
                },
                new PodcastSubscriptionDto
                {
                    FeedUrl = "https://example.com/active.xml",
                    Title = "Active Show",
                    IsDeleted = false,
                    UpdatedAt = nowMs - 45 * dayMs
                }
            ]
        });

        await _store.SetCacheAsync("mix:expired", "{}", nowMsOverride: nowMs - 2 * dayMs);
        await _store.SetCacheAsync("mix:fresh", "{}", nowMsOverride: nowMs);
        await _store.InsertTelemetryEventsAsync(user,
        [
            ("early_skip", "track1", null, nowMs - 45 * dayMs),
            ("early_skip", "track1", null, nowMs - 2 * dayMs)
        ]);

        using var sheets = new GoogleSheetsSyncClient(NullLogger<GoogleSheetsSyncClient>.Instance);
        var task = new JanthinaMaintenanceTask(_store, sheets);

        var reported = new List<double>();
        var progress = new SyncProgress<double>(v => reported.Add(v));

        await task.ExecuteAsync(progress, CancellationToken.None);

        Assert.Equal([10, 60, 100], reported);

        var syncAfter = await _store.GetPodcastSyncAsync(user, 0);
        Assert.Single(syncAfter.Subscriptions);
        Assert.Equal("https://example.com/active.xml", syncAfter.Subscriptions[0].FeedUrl);

        Assert.Null(await _store.GetCacheAsync("mix:expired"));
        Assert.NotNull(await _store.GetCacheAsync("mix:fresh"));

        var skips = await _store.GetEarlySkipCountsAsync(user);
        Assert.Equal(1, skips["track1"]);
    }

    [Fact]
    public async Task SyncRequestsWithSheet_SerializesWithOtherSheetEndpointsWithoutDeadlocking()
    {
        var user = new User("syncer", "default", "default");
        var cfg = Plugin.Instance!.Configuration;
        cfg.GoogleSheetsWebhookUrl = "https://bridge.invalid/webhook";
        cfg.GoogleSheetsWebhookSecret = "secret";

        var activeCalls = 0;
        var maxConcurrent = 0;
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            var current = Interlocked.Increment(ref activeCalls);
            lock (this)
            {
                if (current > maxConcurrent) maxConcurrent = current;
            }
            await Task.Delay(25, ct);
            Interlocked.Decrement(ref activeCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"statuses\":{}}")
            };
        });

        using var sheets = new GoogleSheetsSyncClient(NullLogger<GoogleSheetsSyncClient>.Instance, handler);
        var controller = CreateController(user, sheets: sheets);

        var createTask = controller.CreateRequest(new CreateMediaRequestDto { Title = "Track 1", Artist = "Artist 1" });
        var syncTask = controller.SyncRequestsWithSheet();
        var adminListTask = controller.GetAdminRequests(sync: true);

        await Task.WhenAll(createTask, syncTask, adminListTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, maxConcurrent);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
