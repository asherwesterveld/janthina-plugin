using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Jellyfin.Plugin.Janthina.Services;
using Xunit;
using Track = Jellyfin.Plugin.Janthina.Services.RecommendationEngine.TrackCandidate;

namespace Jellyfin.Plugin.Janthina.Tests;

public sealed class RecommendationPathTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly Guid _user = Guid.NewGuid();
    private readonly JanthinaStore _store;
    private readonly RecommendationEngine _engine;
    private readonly List<Track> _tracks = Enumerable.Range(0, 12).Select(i => new Track(
        Guid.NewGuid(), $"Song {i}", $"Artist {i}", null, "Album", Guid.NewGuid(), Guid.NewGuid(),
        null, DateTime.UtcNow, [], ["adult"], 2, false, DateTime.UtcNow, 0, 0)).ToList();

    public RecommendationPathTests()
    {
        _store = new JanthinaStore(_path);
        _engine = new RecommendationEngine(_store, () => _tracks.ToList());
    }

    public void Dispose()
    {
        _store.Dispose();
        File.Delete(_path);
    }

    [Fact]
    public async Task ARecentlyPlayedHalloweenSongGetsATemporaryDialLiftOutsideOctober()
    {
        var now = DateTime.UtcNow;
        var last = _tracks[^1];
        _tracks[^1] = last with { Tags = ["adult", "halloween"], LastPlayedUtc = now.AddDays(-1) };
        var fresh = await _engine.BuildSpeedDialAsync(_user, null, 0, null, false);
        var id = last.Id.ToString("N");
        Assert.Equal(id, fresh.Tiles.First(t => t.TileType == "song").Id);
        _tracks[^1] = _tracks[^1] with { LastPlayedUtc = now.AddDays(-16) };
        var faded = await _engine.BuildSpeedDialAsync(_user, null, 0, null, false);
        Assert.True(fresh.Tiles.Single(t => t.Id == id).Score > faded.Tiles.Single(t => t.Id == id).Score);
    }

    [Fact]
    public async Task DefaultDialCapsHolidayTilesWithoutCappingExplicitHolidayView()
    {
        _tracks.ForEach(t => t.Tags.Add("christmas"));
        var dial = await _engine.BuildSpeedDialAsync(_user, null, 0, "0101-1231", false);
        Assert.InRange(dial.Tiles.Count(t => t.MixId == "christmas" || t.Tags.Contains("christmas")), 1, 3);
        var explicitDial = await _engine.BuildSpeedDialAsync(_user, "christmas", 0, "0101-1231", false);
        Assert.True(explicitDial.Tiles.Count > 3);
        _tracks.AddRange(_tracks.Select(t => t with { Id = Guid.NewGuid(), Tags = ["kids", "christmas"] }).ToArray());
        var mixed = await _engine.BuildSpeedDialAsync(_user, null, 4, "0101-1231", false);
        Assert.InRange(mixed.Tiles.Count(t => t.Tags.Contains("christmas")), 1, 3);
    }

    [Fact]
    public async Task KidsInspectorDoesNotDescribeAnAdultSelection()
    {
        _tracks.ForEach(t => { t.Tags.Clear(); t.Tags.Add("kids"); });
        var dial = await _engine.BuildSpeedDialAsync(_user, "kids", 0, "0101-1231", true);
        Assert.NotEmpty(dial.Tiles);
        Assert.Contains("kids", dial.Debug!.ActiveTags);
        Assert.DoesNotContain("adult", dial.Debug.ActiveTags);
    }

    [Fact]
    public async Task ChristmasCannotBypassClosedWindowExceptSeededRadio()
    {
        _tracks.ForEach(t => t.Tags.Add("christmas"));
        _tracks.AddRange(_tracks.Select(t => t with { Id = Guid.NewGuid(), Tags = ["kids", "christmas"] }).ToArray());
        var closed = DateTime.UtcNow.Month == 1 ? "0201-0228" : "0101-0131";
        foreach (var id in new[] { "christmas", "kids-christmas" })
        {
            var warm = await _engine.BuildMixAsync(_user, id, false, false, christmasWindow: "0101-1231");
            Assert.NotNull(warm);
            Assert.All(warm.Items, i => Assert.Equal(id.StartsWith("kids-", StringComparison.Ordinal),
                _tracks.Single(t => t.Id == i.Id).Tags.Contains("kids")));
            Assert.Null(await _engine.BuildMixAsync(_user, id, false, false, christmasWindow: closed));
        }
        var home = await _engine.BuildSpeedDialAsync(_user, "christmas", 2, closed, false);
        Assert.Empty(home.Tiles);
        var radio = await _engine.BuildRadioAsync(_user, new() { SeedItemId = _tracks[0].Id }, false);
        Assert.NotEmpty(radio.Items);
        Assert.All(radio.Items, t => Assert.Contains(t.Id, _tracks.Take(12).Select(x => x.Id)));
    }

    [Fact]
    public async Task KidsPreviewAndPlaybackReuseTheSameMixedLibrarySelection()
    {
        _tracks.AddRange(_tracks.Select(t => t with { Id = Guid.NewGuid(), Tags = ["kids"] }).ToArray());
        var home = await _engine.BuildSpeedDialAsync(_user, "kids", null, null, false);
        var card = Assert.Single(home.Tiles, t => t.MixId == "kids-favorites");
        var played = await _engine.BuildMixAsync(_user, "kids-favorites", false, false);
        Assert.True(played!.FromCache);
        Assert.Equal(card.TrackIds, played.Items.Select(i => i.Id.ToString("N")));
    }

    [Fact]
    public async Task CustomWindowChangesInvalidateWarmSelection()
    {
        _tracks[0] = _tracks[0] with { Tags = ["christmas"] };
        var otherMonth = DateTime.UtcNow.Month == 1 ? "0201-0228" : "0101-0131";
        var warm = await _engine.BuildMixAsync(_user, "supermix", false, false, christmasWindow: "0101-1231");
        Assert.DoesNotContain(warm!.Items, t => t.Id == _tracks[0].Id);
        Assert.Null(await _engine.BuildMixAsync(_user, "christmas", false, false, christmasWindow: otherMonth));
        var home = await _engine.BuildSpeedDialAsync(_user, null, null, otherMonth, false);
        var played = await _engine.BuildMixAsync(_user, "supermix", false, false, christmasWindow: otherMonth);
        Assert.True(played!.FromCache);
        Assert.DoesNotContain(played.Items, t => t.Id == _tracks[0].Id);
        Assert.Equal(Assert.Single(home.Tiles, t => t.MixId == "supermix").TrackIds,
            played.Items.Select(t => t.Id.ToString("N")));
    }

    [Theory]
    [InlineData("song")]
    [InlineData("album")]
    [InlineData("artist")]
    [InlineData("guest")]
    public async Task CurrentMembershipAppliesEvenToWarmSelections(string kind)
    {
        var guest = Guid.NewGuid();
        var hidden = _tracks[0] = _tracks[0] with { ArtistIds = [guest] };
        var id = kind switch
        {
            "album" => hidden.AlbumId!.Value,
            "artist" => hidden.ArtistId!.Value,
            "guest" => guest,
            _ => hidden.Id
        };
        if (kind == "guest") kind = "artist";
        var warm = await _engine.BuildMixAsync(_user, "supermix", false, false);
        Assert.Contains(warm!.Items, t => t.Id == hidden.Id);
        Assert.True((await _engine.BuildMixAsync(_user, "supermix", false, false))!.FromCache);
        var key = $"mix:{_user:N}:supermix";
        var cache = await _store.GetCacheAsync(key);
        await _store.SetExcludedAsync(_user, id.ToString("N"), true, kind);
        // Simulate an in-flight stale writer after invalidation.
        await _store.SetCacheAsync(key, cache!.Value.PayloadJson);
        var mix = await _engine.BuildMixAsync(_user, "supermix", false, false);
        Assert.DoesNotContain(mix!.Items, t => t.Id == hidden.Id);
        var home = await _engine.BuildSpeedDialAsync(_user, null, null, null, false);
        Assert.DoesNotContain(home.Tiles.SelectMany(t => t.TrackIds), x => x == hidden.Id.ToString("N"));
        Assert.Equal(mix.Items.Select(i => i.Id.ToString("N")), home.Tiles.Single(t => t.MixId == "supermix").TrackIds);
        var hub = await _engine.BuildMixHubAsync(_user, null);
        var cards = hub.Sections.SelectMany(s => s.Mixes).ToList();
        Assert.DoesNotContain(cards, c => c.Id == "forgotten-favorites");
        Assert.Equal(mix.Subtitle, cards.Single(c => c.Id == "supermix").Subtitle);
        var radio = await _engine.BuildRadioAsync(_user, new() { SeedItemId = _tracks[1].Id }, false);
        Assert.NotEmpty(radio.Items);
        Assert.DoesNotContain(radio.Items, t => t.Id == hidden.Id);
        await _store.SetExcludedAsync(_user, id.ToString("N"), false, kind);
        Assert.Contains((await _engine.BuildMixAsync(_user, "supermix", false, false))!.Items, t => t.Id == hidden.Id);
    }

    [Fact]
    public async Task InspectorReadsPlaybackWithoutWritingAndRefreshReplacesSelection()
    {
        var played = await _engine.BuildMixAsync(_user, "supermix", false, false);
        Assert.Null(played!.Debug);
        _tracks.Reverse();
        var inspected = await _engine.BuildMixAsync(_user, "supermix", false, true);
        Assert.Equal(played.Items.Select(t => t.Id.ToString("N")), inspected!.Debug!.IncludedTracks.Select(t => t.ItemId));
        var again = await _engine.BuildMixAsync(_user, "supermix", false, false);
        Assert.Null(again!.Debug);
        Assert.Equal(played.GeneratedAtMs, again.GeneratedAtMs);
        var refreshed = await _engine.BuildMixAsync(_user, "supermix", true, false);
        Assert.NotEqual(played.Items.First().Id, refreshed!.Items.First().Id);
        var chillDial = await _engine.BuildSpeedDialAsync(_user, "chill", null, null, false);
        Assert.NotEmpty(chillDial.Tiles);
        Assert.Contains(chillDial.Tiles, t => t.MixId == "chill");
    }

    [Fact]
    public async Task MoodMixesPopulateViaMetadataFallbackWhenAudioMuseUnavailable()
    {
        var chill = await _engine.BuildMixAsync(_user, "chill", false, false);
        Assert.NotNull(chill);
        Assert.True(chill!.Items.Count >= 10);
        Assert.Equal("jellyfin-mood-fallback", chill.Source);

        var energize = await _engine.BuildMixAsync(_user, "energize", false, false);
        Assert.NotNull(energize);
        Assert.True(energize!.Items.Count >= 10);
        Assert.Equal("jellyfin-mood-fallback", energize.Source);
    }

    [Fact]
    public async Task SpeedDialAllowsUpTo45Tiles()
    {
        _tracks.AddRange(Enumerable.Range(12, 42).Select(i => new Track(
            Guid.NewGuid(), $"Song {i}", $"Artist {i}", $"artist-{i}", "Album", Guid.NewGuid(), Guid.NewGuid(),
            null, DateTime.UtcNow, [], ["adult"], 2, false, DateTime.UtcNow, 0, 0)));
        var dial = await _engine.BuildSpeedDialAsync(_user, null, 0, null, false);
        Assert.Equal(45, dial.Tiles.Count);
    }

    [Fact]
    public async Task MixesReturnUpTo50TracksWithoutFeaturingPrefix()
    {
        _tracks.AddRange(Enumerable.Range(12, 50).Select(i => new Track(
            Guid.NewGuid(), $"Song {i}", $"Artist {i}", $"artist-{i}", "Album", Guid.NewGuid(), Guid.NewGuid(),
            null, DateTime.UtcNow, [], ["adult"], 2, false, DateTime.UtcNow, 0, 0)));
        var mix = await _engine.BuildMixAsync(_user, "supermix", false, false);
        Assert.NotNull(mix);
        Assert.Equal(50, mix!.Items.Count);
        Assert.DoesNotContain("Featuring", mix.Subtitle, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CurrentLaneAndMinimumAreCheckedBeforeReusingACard()
    {
        var first = await _engine.BuildMixAsync(_user, "supermix", false, false);
        Assert.NotNull(first);
        foreach (var track in _tracks.Take(3)) track.Tags.Add("kids");
        Assert.Null(await _engine.BuildMixAsync(_user, "supermix", false, false));
        var hub = await _engine.BuildMixHubAsync(_user, null);
        Assert.DoesNotContain(hub.Sections.SelectMany(s => s.Mixes), m => m.Id == "supermix");
        var kids = await _engine.BuildSpeedDialAsync(_user, "kids", null, null, false);
        Assert.Equal(3, kids.Tiles.Count);
        Assert.All(kids.Tiles, tile => Assert.Equal("kids", tile.Lane));
    }

    [Fact]
    public async Task DebugMissDoesNotPrimePlaybackAndKindsAreNotInterchangeable()
    {
        await _store.SetExcludedAsync(_user, _tracks[0].Id.ToString("N"), true, "album");
        Assert.NotNull((await _engine.BuildMixAsync(_user, "supermix", false, true))!.Debug);
        Assert.Null(await _store.GetCacheAsync($"mix:{_user:N}:supermix"));
        var played = await _engine.BuildMixAsync(_user, "supermix", false, false);
        Assert.Contains(played!.Items, i => i.Id == _tracks[0].Id);
    }

    [Fact]
    public async Task MissingSeedNeverFallsBackAndKidsHolidayNeedsBothTags()
    {
        Assert.Empty((await _engine.BuildRadioAsync(_user, new() { SeedItemId = Guid.NewGuid() }, false)).Items);
        _tracks[0].Tags.UnionWith(["kids", "christmas"]);
        _tracks[1].Tags.Add("kids");
        _tracks[2].Tags.Add("christmas");
        _tracks[3].Tags.UnionWith(["kids", "christmas"]);
        var result = await _engine.BuildRadioAsync(_user, new() { SeedItemId = _tracks[0].Id }, false);
        Assert.Equal(_tracks[3].Id, Assert.Single(result.Items).Id);
    }
}
