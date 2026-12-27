using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Services;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

public class MusicFeaturesTests
{
    [Fact]
    public void NormalizeBias_DefaultsUnsupportedValuesToBalanced()
    {
        Assert.Equal("familiar", RecommendationEngine.NormalizeBias("familiar"));
        Assert.Equal("familiar", RecommendationEngine.NormalizeBias(" Familiar "));
        Assert.Equal("explore", RecommendationEngine.NormalizeBias("EXPLORE"));
        Assert.Equal("balanced", RecommendationEngine.NormalizeBias("balanced"));
        Assert.Equal("balanced", RecommendationEngine.NormalizeBias("invalid"));
        Assert.Equal("balanced", RecommendationEngine.NormalizeBias(null));
    }

    [Fact]
    public void ApplyBiasAndSessionScore_RespectsBiasAndSessionSignals()
    {
        var familiarFav = RecommendationEngine.ApplyBiasAndSessionScore(
            0.5, affinity: 0.8, plays: 10, isFavorite: true, "familiar", false, false);
        var familiarNew = RecommendationEngine.ApplyBiasAndSessionScore(
            0.5, affinity: 0.0, plays: 0, isFavorite: false, "familiar", false, false);
        Assert.True(familiarFav > familiarNew);

        var exploreFav = RecommendationEngine.ApplyBiasAndSessionScore(
            0.5, affinity: 0.8, plays: 10, isFavorite: true, "explore", false, false);
        var exploreNew = RecommendationEngine.ApplyBiasAndSessionScore(
            0.5, affinity: 0.0, plays: 0, isFavorite: false, "explore", false, false);
        Assert.True(exploreNew > exploreFav);

        var skipped = RecommendationEngine.ApplyBiasAndSessionScore(
            0.5, affinity: 0.5, plays: 2, isFavorite: false, "balanced", skippedThisSession: true, savedThisSession: false);
        var saved = RecommendationEngine.ApplyBiasAndSessionScore(
            0.5, affinity: 0.5, plays: 2, isFavorite: false, "balanced", skippedThisSession: false, savedThisSession: true);
        Assert.True(saved > 0.5);
        Assert.True(skipped < 0.5);
    }

    [Fact]
    public void NormalizeMood_AllowsKnownMoodsPlusKidsAndChristmas()
    {
        Assert.Equal("chill", RecommendationEngine.NormalizeMood(" Chill "));
        Assert.Equal("kids", RecommendationEngine.NormalizeMood("kids"));
        Assert.Equal("christmas", RecommendationEngine.NormalizeMood("CHRISTMAS"));
        Assert.Null(RecommendationEngine.NormalizeMood("random-arbitrary-query"));
        Assert.Null(RecommendationEngine.NormalizeMood("   "));
    }

    [Fact]
    public async Task GetListeningStatsEventsAsync_AggregatesPerUserOnly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"janthina-stats-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new JanthinaStore(Path.Combine(tempDir, "janthina.db"));
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();

            await store.InsertTelemetryEventsAsync(userA, [
                ("play_complete", "track-1", "{}", 0L),
                ("play_complete", "track-1", "{}", 0L),
                ("play_start", "track-2", "{}", 0L),
                ("early_skip", "track-3", "{}", 0L),
            ]);
            await store.InsertTelemetryEventsAsync(userB, [
                ("play_complete", "track-9", "{}", 0L),
            ]);

            var (total, earliest, perTrack) = await store.GetListeningStatsEventsAsync(userA, 0);
            Assert.Equal(3, total);
            Assert.True(earliest > 0);
            Assert.Equal(2, perTrack["track-1"]);
            Assert.Equal(1, perTrack["track-2"]);
            Assert.False(perTrack.ContainsKey("track-3"));
            Assert.False(perTrack.ContainsKey("track-9"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
