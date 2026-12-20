using Jellyfin.Plugin.Janthina.Services;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

public class RecommendationEngineTests
{
    [Fact]
    public void ResolveTags_RespectsMultiLabelAndPrecedence()
    {
        // Crossover Kids + Christmas
        var crossover = RecommendationEngine.ResolveTags(
            itemTags: null,
            itemGenres: ["Children's", "Christmas"],
            libraryId: null,
            inheritedTags: null);
        Assert.Contains("kids", crossover);
        Assert.Contains("christmas", crossover);
        Assert.DoesNotContain("adult", crossover);

        // Explicit janthina:adult overrides Kids genre
        var overridden = RecommendationEngine.ResolveTags(
            itemTags: ["janthina:adult"],
            itemGenres: ["Disney"],
            libraryId: null,
            inheritedTags: ["kids"]);
        Assert.Contains("adult", overridden);
        Assert.DoesNotContain("kids", overridden);
    }

    [Fact]
    public void IsInSeasonalWindow_HandlesStandardAndYearWrap()
    {
        // Standard Nov 25 - Dec 26
        Assert.True(RecommendationEngine.IsInSeasonalWindow(new DateTime(2026, 12, 10), 11, 25, 12, 26));
        Assert.False(RecommendationEngine.IsInSeasonalWindow(new DateTime(2026, 7, 15), 11, 25, 12, 26));

        // Year-wrapping Nov 15 - Jan 6
        Assert.True(RecommendationEngine.IsInSeasonalWindow(new DateTime(2026, 12, 31), 11, 15, 1, 6));
        Assert.True(RecommendationEngine.IsInSeasonalWindow(new DateTime(2027, 1, 3), 11, 15, 1, 6));
        Assert.False(RecommendationEngine.IsInSeasonalWindow(new DateTime(2027, 2, 1), 11, 15, 1, 6));
    }

    [Fact]
    public void ComputeDayOfYearBoost_BoostsWithin14DaysOfPriorYear()
    {
        var now = new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(0.25, RecommendationEngine.ComputeDayOfYearBoost(now, new DateTime(2025, 10, 15, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(0.0, RecommendationEngine.ComputeDayOfYearBoost(now, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(0.0, RecommendationEngine.ComputeDayOfYearBoost(now, new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void NormalizeAffinityByLane_NormalizesKidsAndAdultIndependently()
    {
        var adultTop = MakeCandidate("AdultTop", ["adult"], plays: 50);
        var kidsTop = MakeCandidate("KidsTop", ["kids"], plays: 1000);

        var norm = RecommendationEngine.NormalizeAffinityByLane([adultTop, kidsTop]);

        Assert.Equal(1.0, norm[adultTop.Id], 3);
        Assert.Equal(1.0, norm[kidsTop.Id], 3);
    }

    [Fact]
    public void JaccardOverlap_ComputesExpectedRatio()
    {
        var a = new HashSet<string> { "1", "2", "3", "4" };
        var b = new HashSet<string> { "3", "4", "5", "6" };
        Assert.Equal(2.0 / 6.0, RecommendationEngine.JaccardOverlap(a, b), 4);
    }

    [Fact]
    public void SelectWithColdStartFloor_OmitsBelowTenTracks()
    {
        var small = Enumerable.Range(0, 5)
            .Select(i => (MakeCandidate($"T{i}", ["adult"], plays: 2), 1.0, "Core"))
            .ToList();

        var (selected, _, _) = RecommendationEngine.SelectWithColdStartFloor(small, targetCount: 25, minTracks: 10);
        Assert.Empty(selected);
    }

    private static RecommendationEngine.TrackCandidate MakeCandidate(
        string title,
        string[] tags,
        int plays,
        bool fav = false)
    {
        return new RecommendationEngine.TrackCandidate(
            Id: Guid.NewGuid(),
            Title: title,
            Artist: $"Artist-{title}",
            PrimaryArtistId: title,
            Album: null,
            AlbumId: null,
            ArtistId: null,
            RunTimeTicks: null,
            DateCreated: DateTime.UtcNow,
            Genres: [],
            Tags: new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase),
            Plays: plays,
            IsFavorite: fav,
            LastPlayedUtc: DateTime.UtcNow.AddDays(-5),
            EarlySkips: 0,
            HouseholdOtherUserPlays: 0);
    }
}
