using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Janthina.Api;
using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Jellyfin.Plugin.Janthina.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

[Collection("PluginInstance")]
public sealed class ContractFixtureTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static readonly string FixturesDir =
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "contracts");

    private static readonly string[] ExpectedFixtures =
    [
        "capabilities.json",
        "podcast_sync_v2_request.json",
        "podcast_sync_v2_response.json",
        "user_preferences.json",
        "media_requests.json",
        "followed_artists.json",
        "dislikes.json",
        "mix_catalog.json",
        "smart_mix_response.json",
        "speed_dial_response.json",
        "mix_hub_response.json",
        "recommendation_mix_and_radio.json",
        "exclusions.json",
        "telemetry_batch.json",
        "admin_config.json"
    ];

    private readonly PluginTestHost _host;
    private readonly string _dbPath;
    private readonly JanthinaStore _store;

    public ContractFixtureTests(PluginTestHost host)
    {
        _host = host;
        _host.SaveConfigSnapshot();
        _dbPath = Path.Combine(Path.GetTempPath(), $"janthina_contract_{Guid.NewGuid():N}.db");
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

    private static string ReadFixture(string name)
    {
        var path = Path.Combine(FixturesDir, name);
        Assert.True(File.Exists(path), $"Expected contract fixture at '{path}'.");
        return File.ReadAllText(path);
    }

    private static T RoundTrip<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, WebJson);
        var roundTripped = JsonSerializer.Deserialize<T>(json, WebJson);
        Assert.NotNull(roundTripped);
        return roundTripped;
    }

    private JanthinaController CreateController(Guid userId)
    {
        var libraryManager = InterfaceStub<ILibraryManager>.Create();
        var userManager = InterfaceStub<IUserManager>.Create();
        var userDataManager = InterfaceStub<IUserDataManager>.Create();
        var audioMuse = new AudioMuseClient(NullLogger<AudioMuseClient>.Instance);
        var sheets = new GoogleSheetsSyncClient(NullLogger<GoogleSheetsSyncClient>.Instance);
        var recommendations = new RecommendationEngine(
            _store, libraryManager, userManager, userDataManager, audioMuse);

        var controller = new JanthinaController(
            _store, libraryManager, userManager, userDataManager, audioMuse, sheets, recommendations);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("Jellyfin-UserId", userId.ToString("D"))],
                    "TestAuth"))
            }
        };
        return controller;
    }

    [Fact]
    public void AllFifteenContractFixturesExist()
    {
        Assert.True(Directory.Exists(FixturesDir));
        var actual = Directory.GetFiles(FixturesDir, "*.json")
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        var expected = ExpectedFixtures.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void PluginAssemblyReferencesHostCompatibleMicrosoftDataSqlite()
    {
        var sqliteRef = typeof(JanthinaController).Assembly
            .GetReferencedAssemblies()
            .Single(a => a.Name == "Microsoft.Data.Sqlite");
        Assert.Equal(new Version(10, 0, 0, 0), sqliteRef.Version);
    }

    [Fact]
    public void CapabilitiesFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("capabilities.json");
        var dto = JsonSerializer.Deserialize<CapabilitiesResponse>(raw, WebJson)!;

        Assert.Equal("Janthina", dto.PluginName);
        Assert.Equal("0.1.8", dto.Version);
        Assert.Equal(1, dto.ApiVersion);
        Assert.Equal(1735084800000L, dto.ServerTimeMs);
        Assert.True(dto.Features.PodcastSync);
        Assert.True(dto.Features.SmartMixes);
        Assert.True(dto.Features.PreferencesSync);
        Assert.True(dto.Features.MediaRequests);
        Assert.True(dto.Features.AudioMuse);

        var serialized = JsonSerializer.Serialize(dto, WebJson);
        Assert.Contains("\"pluginName\"", serialized, StringComparison.Ordinal);
        Assert.Contains("\"apiVersion\"", serialized, StringComparison.Ordinal);
        var rt = RoundTrip(dto);
        Assert.Equal(dto.Version, rt.Version);
        Assert.Equal(dto.Features.AudioMuse, rt.Features.AudioMuse);
    }

    [Fact]
    public void PodcastSyncV2RequestFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("podcast_sync_v2_request.json");
        var dto = JsonSerializer.Deserialize<PodcastSyncRequest>(raw, WebJson)!;

        Assert.Equal(2, dto.CursorVersion);
        Assert.Equal(42L, dto.SinceMs);
        Assert.Equal(2, dto.Subscriptions.Count);
        Assert.False(dto.Subscriptions[0].IsDeleted);
        Assert.True(dto.Subscriptions[0].AutoDownload);
        Assert.False(dto.Subscriptions[0].AutoAddToInbox);
        Assert.Equal(1.25, dto.Subscriptions[0].DefaultSpeed);
        Assert.True(dto.Subscriptions[1].IsDeleted);
        Assert.Single(dto.EpisodeStates);
        Assert.True(dto.EpisodeStates[0].Played);
        Assert.Equal(-1, dto.EpisodeStates[0].InboxState);
        Assert.Equal(0L, dto.EpisodeStates[0].PositionMs);
        Assert.Equal(1735084710000L, dto.EpisodeStates[0].PlayedUpdatedAt);

        var rt = RoundTrip(dto);
        Assert.Equal(dto.CursorVersion, rt.CursorVersion);
        Assert.Equal(dto.Subscriptions[0].FeedUrl, rt.Subscriptions[0].FeedUrl);
        Assert.Equal(dto.Subscriptions[1].IsDeleted, rt.Subscriptions[1].IsDeleted);
        Assert.Equal(dto.EpisodeStates[0].EpisodeId, rt.EpisodeStates[0].EpisodeId);
    }

    [Fact]
    public void PodcastSyncV2ResponseFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("podcast_sync_v2_response.json");
        var dto = JsonSerializer.Deserialize<PodcastSyncResponse>(raw, WebJson)!;

        Assert.Equal(2, dto.CursorVersion);
        Assert.Equal(108L, dto.ServerTimeMs);
        Assert.Equal(2, dto.Subscriptions.Count);
        Assert.True(dto.Subscriptions[1].IsDeleted);
        Assert.Equal(2, dto.EpisodeStates.Count);
        Assert.True(dto.EpisodeStates[0].Played);
        Assert.Equal(-1, dto.EpisodeStates[0].InboxState);
        Assert.False(dto.EpisodeStates[1].Played);
        Assert.Equal(1, dto.EpisodeStates[1].InboxState);
        Assert.Equal(185000L, dto.EpisodeStates[1].PositionMs);
        Assert.Equal(1735084790000L, dto.EpisodeStates[1].PositionUpdatedAt);

        var rt = RoundTrip(dto);
        Assert.Equal(dto.ServerTimeMs, rt.ServerTimeMs);
        Assert.Equal(dto.EpisodeStates[1].PositionMs, rt.EpisodeStates[1].PositionMs);
    }

    [Fact]
    public void UserPreferencesFixture_DeserializesAndExcludesDeviceLocalKeys()
    {
        var raw = ReadFixture("user_preferences.json");
        var dto = JsonSerializer.Deserialize<UserPreferencesDto>(raw, WebJson)!;

        Assert.Equal(1735084800000L, dto.UpdatedAt);
        using var inner = JsonDocument.Parse(dto.Json);
        var root = inner.RootElement;
        Assert.Equal(10, root.GetProperty("autoRewindSeconds").GetInt32());
        Assert.False(root.GetProperty("autoDeletePlayedPodcasts").GetBoolean());
        Assert.Equal(3, root.GetProperty("kidsSpeedDialQuota").GetInt32());
        Assert.Equal(11, root.GetProperty("christmasStartMonth").GetInt32());
        Assert.Equal(20, root.GetProperty("christmasStartDay").GetInt32());
        Assert.Equal(1, root.GetProperty("christmasEndMonth").GetInt32());
        Assert.Equal(6, root.GetProperty("christmasEndDay").GetInt32());
        Assert.True(root.GetProperty("showMusic").GetBoolean());
        Assert.False(root.GetProperty("showAudiobooks").GetBoolean());
        Assert.True(root.GetProperty("showPodcasts").GetBoolean());
        Assert.False(root.GetProperty("enableExternalLyrics").GetBoolean());
        Assert.True(root.GetProperty("enableExternalDiscovery").GetBoolean());

        foreach (var deviceLocalKey in new[]
        {
            "themeMode", "useMaterialYou", "liquidGlassUi", "offlineMode",
            "streamingQuality", "replayGainEnabled", "smartDownloadsEnabled"
        })
        {
            Assert.False(root.TryGetProperty(deviceLocalKey, out _),
                $"Synced preferences must not contain device-local key '{deviceLocalKey}'.");
        }

        var rt = RoundTrip(dto);
        Assert.Equal(dto.Json, rt.Json);
        Assert.Equal(dto.UpdatedAt, rt.UpdatedAt);
    }

    [Fact]
    public void MediaRequestsFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("media_requests.json");
        using var doc = JsonDocument.Parse(raw);

        var create = JsonSerializer.Deserialize<CreateMediaRequestDto>(
            doc.RootElement.GetProperty("create").GetRawText(), WebJson)!;
        var update = JsonSerializer.Deserialize<UpdateMediaRequestDto>(
            doc.RootElement.GetProperty("update").GetRawText(), WebJson)!;
        var items = JsonSerializer.Deserialize<List<MediaRequestDto>>(
            doc.RootElement.GetProperty("items").GetRawText(), WebJson)!;

        Assert.Equal("Random Access Memories", create.Title);
        Assert.Equal("Daft Punk", create.Artist);
        Assert.Equal("music", create.Kind);
        Assert.Equal("fulfilled", update.Status);
        Assert.Equal(2, items.Count);
        Assert.Equal("alice", items[0].Username);
        Assert.Equal("pending", items[0].Status);
        Assert.Equal("audiobook", items[1].Kind);
        Assert.Equal("fulfilled", items[1].Status);

        Assert.Equal(create.Title, RoundTrip(create).Title);
        Assert.Equal(update.Status, RoundTrip(update).Status);
        Assert.Equal(items[0].Id, RoundTrip(items)[0].Id);
    }

    [Fact]
    public void FollowedArtistsFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("followed_artists.json");
        var dto = JsonSerializer.Deserialize<FollowedArtistsDto>(raw, WebJson)!;

        Assert.Equal(["Daft Punk", "Boards of Canada", "Tycho"], dto.Artists);
        Assert.Equal(1735084800000L, dto.UpdatedAt);

        var rt = RoundTrip(dto);
        Assert.Equal(dto.Artists, rt.Artists);
        Assert.Equal(dto.UpdatedAt, rt.UpdatedAt);
    }

    [Fact]
    public async Task DislikesFixture_MatchesControllerSerializedOutput()
    {
        var raw = ReadFixture("dislikes.json");
        var expectedDoc = JsonNode.Parse(raw)!.AsObject();
        var expectedIds = expectedDoc["itemIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(2, expectedIds.Length);

        var userId = Guid.NewGuid();
        foreach (var id in expectedIds)
        {
            await _store.SetDislikedTrackAsync(userId, id, disliked: true);
        }

        var controller = CreateController(userId);
        var actionResult = await controller.GetDislikes();
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var serialized = JsonSerializer.Serialize(ok.Value, WebJson);
        var actualDoc = JsonNode.Parse(serialized)!.AsObject();

        Assert.True(actualDoc.ContainsKey("itemIds"));
        var actualIds = actualDoc["itemIds"]!.AsArray().Select(n => n!.GetValue<string>()).OrderBy(x => x).ToArray();
        Assert.Equal(expectedIds.OrderBy(x => x).ToArray(), actualIds);
    }

    [Fact]
    public void MixCatalogFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("mix_catalog.json");
        var cards = JsonSerializer.Deserialize<List<MixCardDto>>(raw, WebJson)!;

        Assert.Equal(2, cards.Count);
        Assert.Equal("supermix", cards[0].Id);
        Assert.Null(cards[0].ArtworkItemId);
        Assert.Equal(4, cards[0].PreviewArtworkIds.Count);
        Assert.Equal("artist", cards[1].Category);
        Assert.NotNull(cards[1].ArtworkItemId);

        var rt = RoundTrip(cards);
        Assert.Equal(cards[0].AccentHex, rt[0].AccentHex);
        Assert.Equal(cards[1].ArtworkItemId, rt[1].ArtworkItemId);
    }

    [Fact]
    public void SmartMixResponseFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("smart_mix_response.json");
        var dto = JsonSerializer.Deserialize<SmartMixResponse>(raw, WebJson)!;

        Assert.Equal("My Mix", dto.Name);
        Assert.Equal("supermix", dto.MixType);
        Assert.Equal("hybrid", dto.Source);
        Assert.Equal(1735084800000L, dto.GeneratedAtMs);
        Assert.Equal(2, dto.Items.Count);
        Assert.Equal("Veridis Quo", dto.Items[0].Title);
        Assert.Equal(3450000000L, dto.Items[0].RunTimeTicks);
        Assert.NotNull(dto.Items[0].ArtistId);
        Assert.Null(dto.Items[1].ArtistId);

        var rt = RoundTrip(dto);
        Assert.Equal(dto.Items[0].Id, rt.Items[0].Id);
        Assert.Equal(dto.Items[1].RunTimeTicks, rt.Items[1].RunTimeTicks);
    }

    [Fact]
    public void SpeedDialResponseFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("speed_dial_response.json");
        var dto = JsonSerializer.Deserialize<SpeedDialResponse>(raw, WebJson)!;

        Assert.Equal("chill", dto.ActiveMood);
        Assert.True(dto.ChristmasActive);
        Assert.Equal(3, dto.KidsQuota);
        Assert.True(dto.FromCache);
        Assert.False(dto.DegradedFallback);
        Assert.Equal(2, dto.Tiles.Count);
        Assert.Equal("adult", dto.Tiles[0].Lane);
        Assert.Equal(0.94, dto.Tiles[0].Score);
        Assert.Equal("kids", dto.Tiles[1].Lane);
        Assert.NotNull(dto.Debug);
        Assert.Equal("Chill", dto.Debug.Recipe);
        Assert.Single(dto.Debug.IncludedTracks);
        Assert.Single(dto.Debug.DroppedCandidates);

        var rt = RoundTrip(dto);
        Assert.Equal(dto.ActiveMood, rt.ActiveMood);
        Assert.Equal(dto.Tiles[0].TrackIds, rt.Tiles[0].TrackIds);
        Assert.Equal(dto.Debug.IncludedTracks[0].Score, rt.Debug!.IncludedTracks[0].Score);
    }

    [Fact]
    public void MixHubResponseFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("mix_hub_response.json");
        var dto = JsonSerializer.Deserialize<MixHubResponse>(raw, WebJson)!;

        Assert.True(dto.ChristmasActive);
        Assert.Equal(1735084800000L, dto.GeneratedAtMs);
        Assert.Equal(2, dto.Sections.Count);
        Assert.Equal("for-you", dto.Sections[0].Id);
        Assert.Equal("christmas", dto.Sections[1].Mixes[0].Id);

        var rt = RoundTrip(dto);
        Assert.Equal(dto.Sections[1].Mixes[0].ArtworkItemId, rt.Sections[1].Mixes[0].ArtworkItemId);
    }

    [Fact]
    public void RecommendationMixAndRadioFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("recommendation_mix_and_radio.json");
        using var doc = JsonDocument.Parse(raw);

        var radio = JsonSerializer.Deserialize<RadioRequestDto>(
            doc.RootElement.GetProperty("radioRequest").GetRawText(), WebJson)!;
        var mix = JsonSerializer.Deserialize<RecommendationMixResponse>(
            doc.RootElement.GetProperty("recommendationMix").GetRawText(), WebJson)!;

        Assert.NotEqual(Guid.Empty, radio.SeedItemId);
        Assert.Single(radio.RecentCompletedIds);
        Assert.Single(radio.EarlySkippedIds);
        Assert.Equal(25, radio.Limit);

        Assert.Equal("chill", mix.MixId);
        Assert.Equal("audiomuse+jellyfin", mix.Source);
        Assert.Single(mix.Items);
        Assert.NotNull(mix.Debug);
        Assert.Single(mix.Debug.IncludedTracks);

        Assert.Equal(radio.SeedItemId, RoundTrip(radio).SeedItemId);
        Assert.Equal(mix.MixId, RoundTrip(mix).MixId);
    }

    [Fact]
    public void ExclusionsFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("exclusions.json");
        using var doc = JsonDocument.Parse(raw);

        var addRequest = JsonSerializer.Deserialize<ExclusionRequestDto>(
            doc.RootElement.GetProperty("addRequest").GetRawText(), WebJson)!;
        var response = JsonSerializer.Deserialize<ExclusionsResponse>(
            doc.RootElement.GetProperty("response").GetRawText(), WebJson)!;

        Assert.Equal("album", addRequest.ItemKind);
        Assert.Equal(2, response.Items.Count);
        Assert.Equal("artist", response.Items[0].ItemKind);
        Assert.Equal("album", response.Items[1].ItemKind);
        Assert.Equal(2, response.ItemIds.Count);

        var addResp = doc.RootElement.GetProperty("addResponse");
        Assert.Equal("aaaaaaaa111122223333444444444444", addResp.GetProperty("itemId").GetString());
        Assert.Equal("album", addResp.GetProperty("itemKind").GetString());
        Assert.True(addResp.GetProperty("excluded").GetBoolean());

        Assert.Equal(addRequest.ItemKind, RoundTrip(addRequest).ItemKind);
        var rtResp = RoundTrip(response);
        Assert.Equal(response.Items, rtResp.Items);
        Assert.Equal(response.ItemIds, rtResp.ItemIds);
    }

    [Fact]
    public void TelemetryBatchFixture_DeserializesAndRoundTrips()
    {
        var raw = ReadFixture("telemetry_batch.json");
        var dto = JsonSerializer.Deserialize<TelemetryBatchRequest>(raw, WebJson)!;

        Assert.Equal(2, dto.Events.Count);
        Assert.Equal("early_skip", dto.Events[0].EventType);
        Assert.NotNull(dto.Events[0].PayloadJson);
        Assert.Null(dto.Events[1].PayloadJson);
        Assert.Equal(1735084805000L, dto.Events[1].CreatedAt);

        var rt = RoundTrip(dto);
        Assert.Equal(dto.Events[0].EventType, rt.Events[0].EventType);
        Assert.Equal(dto.Events[0].PayloadJson, rt.Events[0].PayloadJson);
    }

    [Fact]
    public void AdminConfigFixture_MatchesControllerSerializedOutput()
    {
        var raw = ReadFixture("admin_config.json");
        var expected = JsonNode.Parse(raw)!.AsObject();

        var cfg = Plugin.Instance!.Configuration;
        cfg.EnablePodcastSync = expected["enablePodcastSync"]!.GetValue<bool>();
        cfg.EnableSmartMixes = expected["enableSmartMixes"]!.GetValue<bool>();
        cfg.EnablePreferencesSync = expected["enablePreferencesSync"]!.GetValue<bool>();
        cfg.EnableMediaRequests = expected["enableMediaRequests"]!.GetValue<bool>();
        cfg.AudioMuseBaseUrl = expected["audioMuseBaseUrl"]!.GetValue<string>();
        cfg.AudioMuseApiToken = expected["hasAudioMuseToken"]!.GetValue<bool>() ? "secret-token" : string.Empty;
        cfg.TombstoneRetentionDays = expected["tombstoneRetentionDays"]!.GetValue<int>();
        cfg.KidsGenres = expected["kidsGenres"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        cfg.ChristmasGenres = expected["christmasGenres"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        cfg.HalloweenGenres = expected["halloweenGenres"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        cfg.SoundtrackGenres = expected["soundtrackGenres"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        cfg.KidsLibraryIds = expected["kidsLibraryIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        cfg.HolidayLibraryIds = expected["holidayLibraryIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        cfg.DefaultKidsSpeedDialQuota = expected["defaultKidsSpeedDialQuota"]!.GetValue<int>();
        cfg.DefaultChristmasStartMonth = expected["defaultChristmasStartMonth"]!.GetValue<int>();
        cfg.DefaultChristmasStartDay = expected["defaultChristmasStartDay"]!.GetValue<int>();
        cfg.DefaultChristmasEndMonth = expected["defaultChristmasEndMonth"]!.GetValue<int>();
        cfg.DefaultChristmasEndDay = expected["defaultChristmasEndDay"]!.GetValue<int>();

        var controller = CreateController(Guid.NewGuid());
        var ok = Assert.IsType<OkObjectResult>(controller.GetAdminConfig());
        var serialized = JsonSerializer.Serialize(ok.Value, WebJson);
        var actual = JsonNode.Parse(serialized)!.AsObject();

        Assert.Equal(18, expected.Count);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var kv in expected)
        {
            Assert.True(actual.ContainsKey(kv.Key), $"Missing admin config property '{kv.Key}'.");
            Assert.True(JsonNode.DeepEquals(kv.Value, actual[kv.Key]),
                $"Mismatch for '{kv.Key}': expected {kv.Value?.ToJsonString()}, got {actual[kv.Key]?.ToJsonString()}.");
        }
    }
}
