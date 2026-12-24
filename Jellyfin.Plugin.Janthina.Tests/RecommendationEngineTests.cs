using Jellyfin.Plugin.Janthina.Services;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

public class RecommendationEngineTests
{
    [Fact]
    public void InheritedLabelsNeverCreateTwoPrimaryLanes()
    {
        var tags = RecommendationEngine.ResolveTags(["janthina:kids"], null, null,
            ["adult", "janthina:christmas", "soundtrack", "irrelevant artist tag"]);
        Assert.True(tags.SetEquals(["kids", "christmas", "soundtrack"]));
        var designated = RecommendationEngine.ResolveTags(null, null, "library", ["adult"], kidsLibraryIds: ["library"]);
        Assert.True(designated.SetEquals(["kids"]));
    }

    [Fact]
    public void ArtistBareChristmasTag_DoesNotLeakIntoChristmasOrExcludeRegularTracks()
    {
        var tags = RecommendationEngine.ResolveTags(
            itemTags: null,
            itemGenres: ["Pop", "Disco"],
            libraryId: null,
            inheritedTags: null,
            artistTags: ["christmas", "soul", "pop"]);
        Assert.DoesNotContain("christmas", tags);
        Assert.Contains("adult", tags);
    }

    [Fact]
    public void ArtistExplicitJanthinaChristmasTag_IsInherited()
    {
        var tags = RecommendationEngine.ResolveTags(
            itemTags: null,
            itemGenres: ["Pop"],
            libraryId: null,
            inheritedTags: null,
            artistTags: ["janthina:christmas"]);
        Assert.Contains("christmas", tags);
    }

    [Fact]
    public void AlbumBareChristmasTag_IsInheritedUnderSplitPolicy()
    {
        var tags = RecommendationEngine.ResolveTags(
            itemTags: null,
            itemGenres: ["Christmas Music"],
            libraryId: null,
            inheritedTags: ["christmas"],
            artistTags: null);
        Assert.Contains("christmas", tags);
    }

    [Fact]
    public void ArtistBareSoundtrackTag_DoesNotExcludeComposerTracks()
    {
        var tags = RecommendationEngine.ResolveTags(
            itemTags: null,
            itemGenres: ["Classical"],
            libraryId: null,
            inheritedTags: null,
            artistTags: ["soundtrack"]);
        Assert.DoesNotContain("soundtrack", tags);
        Assert.Contains("adult", tags);
    }

    [Theory]
    [InlineData("Christmas")]
    [InlineData("Christmas Music")]
    [InlineData("Holiday")]
    [InlineData("Holiday Music")]
    [InlineData("Xmas")]
    public void ChristmasGenreExactMatches_TagChristmas(string genre)
    {
        var tags = RecommendationEngine.ResolveTags(
            itemTags: null,
            itemGenres: [genre],
            libraryId: null,
            inheritedTags: null);
        Assert.Contains("christmas", tags);
    }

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

    [Theory]
    [InlineData(11, 24, 18, 30, 330, 12, 26, true)] // Local midnight starts the window.
    [InlineData(11, 25, 0, 30, -60, 12, 26, false)]
    [InlineData(1, 7, 4, 59, -300, 1, 6, true)] // Still Jan 6 in a wrapping window.
    [InlineData(1, 6, 23, 0, 60, 1, 6, false)]
    [InlineData(11, 24, 9, 59, int.MaxValue, 12, 26, false)]
    [InlineData(11, 25, 14, 0, int.MinValue, 12, 26, true)]
    public void SeasonalWindowUsesBoundedDeviceOffset(
        int month, int day, int hour, int minute, int offset, int endMonth, int endDay, bool expected)
    {
        var utc = new DateTime(2026, month, day, hour, minute, 0, DateTimeKind.Utc);
        Assert.Equal(expected, RecommendationEngine.IsInSeasonalWindow(utc, 11, 25, endMonth, endDay, offset));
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
    public void AnnualBoostUsesCalendarDatesAndNotLastWeeksDecemberPlays()
    {
        Assert.Equal(0, RecommendationEngine.ComputeDayOfYearBoost(new(2027, 1, 2), new(2026, 12, 31)));
        Assert.Equal(0.25, RecommendationEngine.ComputeDayOfYearBoost(new(2025, 3, 1), new(2024, 3, 15)));
        Assert.Equal(0, RecommendationEngine.ComputeDayOfYearBoost(new(2025, 3, 1), new(2024, 3, 16)));
        Assert.Equal(0.25, RecommendationEngine.ComputeDayOfYearBoost(new(2027, 1, 2), new(2025, 12, 31)));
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
