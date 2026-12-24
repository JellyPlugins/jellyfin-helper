using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>Which watched titles suggestions are based on, and how the suggestions are ordered.</summary>
public sealed class SimklSuggestionBuilderTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("completed", null, true)]
    [InlineData("completed", 6, false)]
    [InlineData("completed", 7, true)]
    [InlineData("completed", 10, true)]
    [InlineData("watching", null, false)]
    [InlineData("watching", 6, false)]
    [InlineData("watching", 7, true)]
    [InlineData("hold", null, false)]
    [InlineData("hold", 10, true)]
    [InlineData("dropped", null, false)]
    [InlineData("dropped", 10, false)]
    [InlineData("notinteresting", null, false)]
    [InlineData("notinteresting", 10, false)]
    [InlineData("plantowatch", null, false)]
    [InlineData("plantowatch", 10, false)]
    public void PickSeeds_TakesLikedTitlesOnly(string status, int? rating, bool expected)
        => Assert.Equal(expected, SimklSuggestionBuilder.PickSeeds([Seed(1, rating, status: status)]).Count == 1);

    [Fact]
    public void PickSeeds_KeepsTheTwentyBest()
    {
        var items = Enumerable.Range(1, 25).Select(id => Seed(id, id <= 5 ? 7 : 8)).ToArray();

        Assert.Equal(Enumerable.Range(6, 20).Select(id => (long)id), SimklSuggestionBuilder.PickSeeds(items).Select(item => item.SimklId).Order());
    }

    [Fact]
    public void PickSeeds_OrdersByRatingThenNewestAndPutsUnknownDatesLast()
    {
        var seeds = SimklSuggestionBuilder.PickSeeds(
        [
            Seed(1, 7, days: null), Seed(2, null, days: 5), Seed(3, 7, days: 1), Seed(4, 10, days: 900), Seed(5, 8, days: 3),
        ]);

        Assert.Equal([4L, 5, 3, 2, 1], seeds.Select(item => item.SimklId));
    }

    [Fact]
    public void Rank_TitleSuggestedByTwoSeedsBeatsAFirstPlaceFromOne()
    {
        var ranked = Rank((Seed(1, 8), [11, 12]), (Seed(2, 8), [13, 12]));

        Assert.Equal([12L, 11, 13], ranked);
    }

    [Fact]
    public void Rank_LaterPlacesCountSlightlyLess()
    {
        // 0.8 / 1.1 is more than 0.7, and 0.8 / 1.2 is less: the place counts in tenths.
        Assert.Equal([11L, 12, 21, 13], Rank((Seed(1, 8), [11, 12, 13]), (Seed(2, 7), [21])));
    }

    [Theory]
    [InlineData(0, 365, 1)]
    [InlineData(null, 364, 2)]
    [InlineData(null, 366, 1)]
    [InlineData(-30, 0, 1)]
    public void Rank_WeighsRecentSeedsHigherAndUnknownDatesAsAYear(int? firstDays, int secondDays, long winner)
        => Assert.Equal(winner * 10, Rank((Seed(1, 8, days: firstDays), [10]), (Seed(2, 8, days: secondDays), [20]))[0]);

    [Fact]
    public void Rank_UnratedSeedCountsAsSeven()
        => Assert.Equal([10L, 20, 30], Rank((Seed(3, 6), [30]), (Seed(2, null), [20]), (Seed(1, 7), [10])));

    [Fact]
    public void Rank_MergesRepeatedTitlesAndCountsEachSeedOnce()
    {
        // Counted twice, 11 would score 0.7 + 0.35 and beat 12.
        Assert.Equal([12L, 11], Rank((Seed(1, 7), [11, 11]), (Seed(2, 10), [12])));
    }

    [Fact]
    public void Rank_BreaksTiesByLowerId()
        => Assert.Equal([5L, 9], Rank((Seed(1, 8), [9]), (Seed(2, 8), [5])));

    [Fact]
    public void Interleave_TakesTurnsUntilEveryListIsEmpty()
    {
        Assert.Equal(["a", "x", "b", "c"], SimklSuggestionBuilder.Interleave<string>(["a", "b", "c"], ["x"]));
        Assert.Equal(["x"], SimklSuggestionBuilder.Interleave<string>([], ["x"], []));
        Assert.Empty(SimklSuggestionBuilder.Interleave<string>());
    }

    private static long[] Rank(params (SimklHistoryItem Seed, long[] Ids)[] input)
        => [.. SimklSuggestionBuilder.Rank(
            [.. input.Select(row => (row.Seed, (IReadOnlyList<SimklRecommendation>)[.. row.Ids.Select(Suggestion)]))], Now)
            .Select(title => title.Media.Ids.Simkl)];

    private static SimklRecommendation Suggestion(long id)
        => new(new SimklMedia("Title", 2020, new SimklIds(id, null, (int)id, 0, null)), SimklType.Movie, null);

    private static SimklHistoryItem Seed(long id, int? rating, int? days = 0, string status = "completed")
        => new(id, SimklType.Movie, null, status, rating, days is { } age ? Now.AddDays(-age) : null, (int)id, 0, null, true);
}
