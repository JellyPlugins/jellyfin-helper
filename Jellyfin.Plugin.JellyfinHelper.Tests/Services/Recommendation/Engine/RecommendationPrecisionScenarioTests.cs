using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>Original preference failures checked through real ranking, not mocked score predictions.</summary>
public sealed class RecommendationPrecisionScenarioTests
{
    [Theory]
    [InlineData("anime", false, false)]
    [InlineData("anime", true, true)]
    [InlineData("children", false, false)]
    [InlineData("children", true, true)]
    [InlineData("mixed", false, false)]
    [InlineData("mixed", true, true)]
    public void ActualSelectionRetainsTheIntendedTasteAndChildSafety(string scenario, bool batch, bool reverse)
    {
        var measured = RecommendationPrecisionScenarios.Run(scenario, batch, reverse, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Equal(12, measured.Selected);
        if (scenario == "children") Assert.Equal(measured.Selected, measured.InterestMatches);
        else Assert.InRange(measured.InterestMatches, 11, 12);
        Assert.Equal(measured.Scores.OrderByDescending(score => score), measured.Scores);
        if (scenario == "mixed")
        {
            Assert.Equal(0, measured.ChildrenSelected);
            Assert.True(measured.AnimeSelected);
            Assert.True(measured.FilmSelected);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APositiveSecondaryChildrensInterestIsNotBannedByTheMajorityOrLowAgeRating(bool batch)
    {
        var measured = RecommendationPrecisionScenarios.Run("secondary-children", batch, batch, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Equal(2, measured.Selected);
        Assert.Equal(1, measured.ChildrenSelected);
        Assert.True(measured.AnimeSelected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealConsumptionChangesTheSelectedFormatMixWithoutChangingStoredScoreOrdering(bool batch)
    {
        var now = DateTime.UtcNow;
        var series = RecommendationPrecisionScenarios.Run("series-heavy", batch, false, now, TestContext.Current.CancellationToken);
        var movies = RecommendationPrecisionScenarios.Run("movie-heavy", batch, true, now, TestContext.Current.CancellationToken);
        Assert.Equal(20, series.Selected);
        Assert.Equal(20, movies.Selected);
        Assert.InRange(series.SeriesSelected, 13, 18);
        Assert.InRange(movies.SeriesSelected, 2, 7);
        Assert.True(series.SeriesSelected > movies.SeriesSelected);
        Assert.Equal(series.Scores.OrderByDescending(score => score), series.Scores);
        Assert.Equal(movies.Scores.OrderByDescending(score => score), movies.Scores);
    }
}
