using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Jellyfin.Plugin.Janthina.Services;
using Xunit;
using Track = Jellyfin.Plugin.Janthina.Services.RecommendationEngine.TrackCandidate;

namespace Jellyfin.Plugin.Janthina.Tests;

public sealed class RadioRankingTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly Guid _user = Guid.NewGuid();
    private readonly JanthinaStore _store;
    private readonly RecommendationEngine _engine;
    private readonly List<Track> _tracks = Enumerable.Range(0, 12).Select(i => new Track(
        Guid.NewGuid(), $"Song {i}", $"Artist {i}", null, "Album", Guid.NewGuid(), Guid.NewGuid(),
        null, DateTime.UtcNow, [], ["adult"], 2, false, DateTime.UtcNow, 0, 0)).ToList();

    public RadioRankingTests()
    {
        _store = new JanthinaStore(_path);
        _engine = new RecommendationEngine(_store, () => _tracks.ToList());
    }
    [Theory]
    [InlineData("genre")]
    [InlineData("artist")]
    [InlineData("credit")]
    [InlineData("name")]
    public async Task LocalSeedEvidenceBeatsUnrelatedFavorite(string match)
    {
        var seed = _tracks[0] = _tracks[0] with { Genres = ["Jazz"] };
        _tracks[1] = _tracks[1] with { Affinity = 1 };
        var other = _tracks[2];
        _tracks[2] = match switch
        {
            "genre" => other with { Genres = [" jazz ", "Swing"] },
            "artist" => other with { ArtistId = seed.ArtistId },
            "credit" => other with { ArtistIds = [seed.ArtistId!.Value] },
            _ => other with { ArtistId = null, Artist = seed.Artist.ToUpperInvariant() }
        };
        var result = await _engine.BuildRadioAsync(_user, new() { SeedItemId = seed.Id }, false);
        Assert.Equal(other.Id, result.Items.First().Id);
        Assert.Null(result.Debug);
    }

    [Fact]
    public async Task OnlyLastThreeRelatedCompletionsSteerTheSeedAndExplainTheOrder()
    {
        var seed = _tracks[0] = _tracks[0] with { Genres = ["Jazz", "Old"] };
        var favorite = _tracks[1] = _tracks[1] with { Genres = ["Jazz", "Old"], Affinity = 0.2 };
        var target = _tracks[2] = _tracks[2] with { Genres = ["Jazz", "Swing"] };
        var old = _tracks[3] = _tracks[3] with { Genres = ["Old"] };
        var latest = _tracks[4] = _tracks[4] with { Genres = ["Swing"], ArtistId = seed.ArtistId };
        var request = new RadioRequestDto { SeedItemId = seed.Id };
        Assert.Equal(favorite.Id, (await _engine.BuildRadioAsync(_user, request, false)).Items.First().Id);
        request.RecentCompletedIds = [old.Id, _tracks[5].Id, _tracks[6].Id, latest.Id];
        var result = await _engine.BuildRadioAsync(_user, request, true);
        Assert.Equal(target.Id, result.Items.First().Id);
        Assert.DoesNotContain(result.Items, i => i.Id == latest.Id);
        var report = result.Debug!;
        Assert.Equal("RollingAnchorRadio", report.Recipe);
        Assert.Equal(result.Items.Select(i => i.Id.ToString("N")), report.IncludedTracks.Select(i => i.ItemId));
        var top = report.IncludedTracks.First();
        Assert.Contains("Rolling Anchor", top.Slice);
        Assert.Equal(0.4, top.Score, 6);
        var second = report.IncludedTracks.Single(i => i.ItemId == favorite.Id.ToString("N"));
        Assert.Equal(0.2, second.Affinity);
        Assert.Equal(0.8 * 0.55 * 0.5 + 0.2 * favorite.Affinity, second.Score, 6);
        Assert.DoesNotContain("Rolling Anchor", second.Slice);
    }

    [Theory]
    [InlineData("kids")]
    [InlineData("christmas")]
    [InlineData("soundtrack")]
    [InlineData("unrelated")]
    [InlineData("skipped")]
    [InlineData("excluded")]
    public async Task InvalidAnchorsKeepSeedOnlyRankingAndReport(string kind)
    {
        var seed = _tracks[0] = _tracks[0] with { Genres = ["Jazz"] };
        var anchor = _tracks[1] = _tracks[1] with
        {
            Tags = [kind], Genres = ["Swing"], ArtistId = kind == "unrelated" ? null : seed.ArtistId
        };
        _tracks[2] = _tracks[2] with { Genres = ["Jazz", "Swing"] };
        _tracks[3] = _tracks[3] with { Genres = ["Jazz"], Affinity = 0.1 };
        if (kind == "excluded") await _store.SetExcludedAsync(_user, anchor.Id.ToString("N"), true, "song");
        var request = new RadioRequestDto { SeedItemId = seed.Id, RecentCompletedIds = [anchor.Id],
            EarlySkippedIds = kind == "skipped" ? [anchor.Id] : [] };
        var radio = await _engine.BuildRadioAsync(_user, request, true);
        Assert.Equal(_tracks[3].Id, radio.Items.First().Id);
        if (kind != "unrelated") Assert.DoesNotContain(radio.Items, i => i.Id == anchor.Id);
        Assert.Equal("jellyfin", radio.Source);
        var report = radio.Debug!;
        Assert.Equal("SeedRadio", report.Recipe);
        Assert.Equal(kind == "excluded" ? 11 : 12, report.FetchedCount);
        Assert.Equal(kind == "unrelated" ? 11 : 10, report.FilteredCount);
        Assert.Equal(radio.Items.Count, report.SelectedCount);
        Assert.Equal("Seed Match", report.IncludedTracks.First().Slice);
        Assert.DoesNotContain(report.IncludedTracks, i => i.Slice.Contains("Rolling Anchor"));
        Assert.DoesNotContain(report.DroppedCandidates, i => i.ItemId == anchor.Id.ToString("N") && kind == "excluded");
        if (kind == "skipped") Assert.Contains(report.DroppedCandidates,
            i => i.ItemId == anchor.Id.ToString("N") && i.Reason == "Early skip");
    }

    [Fact]
    public async Task NoEvidenceFallbackIsHonestAndStableAcrossLibraryOrder()
    {
        var request = new RadioRequestDto { SeedItemId = _tracks[0].Id };
        var first = await _engine.BuildRadioAsync(_user, request, true);
        _tracks.Reverse();
        var second = await _engine.BuildRadioAsync(_user, request, false);
        Assert.Equal(first.Items.Select(i => i.Id), second.Items.Select(i => i.Id));
        Assert.All(first.Debug!.IncludedTracks, row =>
        {
            Assert.Equal("Library fallback", row.Slice);
            Assert.Equal(0, row.Score);
            Assert.Equal(0, row.ClapSim);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceReflectsUsableSimilarityHitsNotRawResponse(bool usable)
    {
        // Exercise the post-fetch boundary without a network client or new public test hook.
        var select = typeof(RecommendationEngine).GetMethod("SelectRadio",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var hit = _tracks[1];
        if (!usable) hit.Tags.Add("kids");
        var request = new RadioRequestDto { SeedItemId = _tracks[0].Id };
        var result = (RecommendationMixResponse)select.Invoke(null,
            [_tracks, _tracks[0], request, new HashSet<Guid> { hit.Id }, true, System.Diagnostics.Stopwatch.StartNew()])!;
        Assert.Equal(usable ? "audiomuse+jellyfin" : "jellyfin", result.Source);
        if (usable)
        {
            Assert.Equal(hit.Id, result.Items.First().Id);
            var row = result.Debug!.IncludedTracks.First();
            Assert.Contains("AudioMuse", row.Slice);
            Assert.Equal(0, row.ClapSim); // Similar IDs are not measured CLAP scores.
        }
    }

    public void Dispose()
    {
        _store.Dispose();
        File.Delete(_path);
    }
}
