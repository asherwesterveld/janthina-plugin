using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Services;
using Xunit;
using Track = Jellyfin.Plugin.Janthina.Services.RecommendationEngine.TrackCandidate;

namespace Jellyfin.Plugin.Janthina.Tests;

public sealed class MixRecipeTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly Guid _user = Guid.NewGuid();
    private readonly JanthinaStore _store;
    private readonly RecommendationEngine _engine;
    private readonly DateTime _now = DateTime.UtcNow;
    private readonly List<Track> _pool = [];

    public MixRecipeTests()
    {
        _store = new JanthinaStore(_path);
        _engine = new RecommendationEngine(_store, () => _pool.ToList());
    }

    public void Dispose()
    {
        _store.Dispose();
        File.Delete(_path);
    }

    private Track Song(int i) => new(new Guid(i, 0, 0, new byte[8]), $"Song {i}", $"Artist {i}",
        null, $"Album {i}", Guid.NewGuid(), Guid.NewGuid(), null, _now.AddDays(-90), ["Soul"],
        ["adult"], 0, false, null, 0, 0, Recency: 0.1);

    [Fact]
    public async Task RecentlyAddedUsesCreationNotPlaybackAndStableTies()
    {
        _pool.AddRange(Enumerable.Range(1, 20).Reverse().Select(i => Song(i) with
        {
            DateCreated = _now.AddDays(i <= 2 ? -1 : -i),
            Plays = i > 10 ? 2 : 0, Recency = i > 10 ? 1 : 0.1,
            LastPlayedUtc = i > 10 ? _now.AddDays(-3) : null
        }));
        var mix = await _engine.BuildMixAsync(_user, "recently-added", false, true);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => Song(i).Id), mix!.Items.Select(i => i.Id));
        Assert.True(mix.Debug!.IncludedTracks.First().Score > mix.Debug.IncludedTracks.Last().Score);
    }

    private void PopulateLibrary()
    {
        foreach (var i in Enumerable.Range(1, 26))
        {
            var cut = Song(i) with { Genres = ["Jazz"] };
            _pool.Add(cut);
            _pool.Add(Song(i + 100) with { AlbumId = cut.AlbumId, Genres = ["Jazz"], Plays = 2,
                LastPlayedUtc = _now.AddDays(-120), Affinity = 0.1 });
            _pool.Add(Song(i + 200) with { AlbumId = cut.AlbumId, Genres = ["Jazz"], Plays = 2,
                LastPlayedUtc = _now.AddDays(-120), Affinity = 0.1 });
            _pool.Add(Song(i + 300) with { Plays = 30, IsFavorite = true, Affinity = 1,
                LastPlayedUtc = _now.AddDays(-100) });
            _pool.Add(Song(i + 400) with { Plays = 15, Affinity = 0.45, Recency = 0.4,
                LastPlayedUtc = _now.AddHours(-1) });
            _pool.Add(Song(i + 500) with { HouseholdOtherUserPlays = 99 });
        }
    }

    [Fact]
    public async Task DiscoverFindsNewAlbumsInFavoriteGenresAndDeepCutsRequiresPlayedAlbumMates()
    {
        PopulateLibrary();
        var discover = await _engine.BuildMixAsync(_user, "discover", false, true);
        Assert.Equal(50, discover!.Items.Count);
        Assert.All(discover.Items.Take(26), item => Assert.StartsWith("Song 5", item.Title));
        Assert.Equal("jellyfin", discover.Source);
        var deep = await _engine.BuildMixAsync(_user, "deep-cuts", false, true);
        Assert.Equal(26, deep!.Debug!.FilteredCount);
        Assert.Empty(deep.Items.Select(t => t.Id).Intersect(discover.Items.Take(26).Select(t => t.Id)));
        _pool.RemoveAll(t => t.Id == Song(101).Id);
        Assert.DoesNotContain((await _engine.BuildMixAsync(_user, "deep-cuts", false, true))!.Items,
            i => i.Id == Song(1).Id);
    }

    [Fact]
    public async Task RepeatFavorsRecentRotationWhileSupermixReservesRoomForOlderFavorites()
    {
        PopulateLibrary();
        var repeat = await _engine.BuildMixAsync(_user, "on-repeat", false, true);
        Assert.All(repeat!.Items.Take(26), item => Assert.StartsWith("Song 4", item.Title));
        var mix = await _engine.BuildMixAsync(_user, "supermix", false, true);
        Assert.Contains(mix!.Items, item => item.Title.StartsWith("Song 3"));
        Assert.Contains(mix.Items, item => item.Title.StartsWith("Song 4"));
        Assert.Equal(8, mix.Debug!.IncludedTracks.Count(item => item.Slice == "Rediscovery"));
        Assert.Equal(18, mix.Debug.IncludedTracks.Count(item => item.Slice == "Favorites"));
        Assert.Equal(24, mix.Debug.IncludedTracks.Count(item => item.Slice == "Recent"));
        _pool.Reverse();
        Assert.Equal(mix.Items.Select(i => i.Id),
            (await _engine.BuildMixAsync(_user, "supermix", false, true))!.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task MoodReservesDiscoveryForThisUserAndReusesPlaybackEvidence()
    {
        _pool.AddRange(Enumerable.Range(1, 40).Select(i => Song(i) with
        {
            Affinity = i <= 30 ? 1 : 0.1, Plays = i <= 30 ? 12 : 0
        }));
        var hits = _pool.Select(t => t.Id).ToList();
        var engine = new RecommendationEngine(_store, () => _pool.ToList(), hits);
        var played = await engine.BuildMixAsync(_user, "chill", false, false);
        var debug = await engine.BuildMixAsync(_user, "chill", false, true);
        Assert.NotNull(played);
        Assert.True(debug!.FromCache);
        var tracks = debug.Debug!.IncludedTracks;
        Assert.Equal(played.Items.Select(t => t.Id.ToString("N")), tracks.Select(t => t.ItemId));
        Assert.Equal(30, tracks.Count(t => t.Slice == "Core"));
        Assert.Equal(10, tracks.Count(t => t.Slice == "Discovery"));
        Assert.Equal("audiomuse+jellyfin", debug.Source);
        Assert.Equal(0.9, tracks.First().Score);
        for (var i = 0; i < _pool.Count; i++) _pool[i] = _pool[i] with { Plays = 0, Affinity = 0 };
        var other = await engine.BuildMixAsync(Guid.NewGuid(), "chill", false, true);
        Assert.False(other!.FromCache);
        Assert.Equal(40, other.Items.Count);
        Assert.All(other.Debug!.IncludedTracks, t => Assert.Equal("Discovery", t.Slice));
    }

    [Fact]
    public async Task UnversionedCacheIsIgnoredAndDropsExplainRealRejections()
    {
        _pool.AddRange(Enumerable.Range(1, 90).Select(i => Song(i) with { Plays = i <= 30 ? 5 : 0 }));
        await _engine.BuildMixAsync(_user, "on-repeat", false, false);
        var key = $"mix:{_user:N}:on-repeat";
        var cached = await _store.GetCacheAsync(key);
        var old = System.Text.Json.Nodes.JsonNode.Parse(cached!.Value.PayloadJson)!.AsObject();
        old.Remove("version");
        await _store.SetCacheAsync(key, old.ToJsonString());
        var rebuilt = await _engine.BuildMixAsync(_user, "on-repeat", false, true);
        Assert.False(rebuilt!.FromCache);
        var report = rebuilt.Debug!;
        Assert.Equal(90, report.FetchedCount);
        Assert.Equal(30, report.FilteredCount);
        Assert.Equal(30, report.SelectedCount);
        Assert.InRange(report.DroppedCandidates.Count, 1, 40);
        Assert.Contains(report.DroppedCandidates, t => t.Reason.Contains("plays"));
        Assert.DoesNotContain(report.DroppedCandidates, d => report.IncludedTracks.Any(i => i.ItemId == d.ItemId));
    }

}
