using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>Ranking diagnostics are bounded, detached and never manufacture independent negative evidence.</summary>
public sealed class EngineRankingDiagnosticsTests
{
    [Theory]
    [InlineData(30)]
    [InlineData(1001)]
    public void TraceCapturesSelectionPoolsAndClearlyMarksIncompletePopulations(int count)
    {
        var harness = EngineTestFactory.Create();
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Genres = ["Drama"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var movies = Enumerable.Range(0, count).Select(index => (BaseItem)new Movie
        {
            Id = Guid.NewGuid(), Name = "Candidate " + index, Path = "/media/" + index + ".mkv", Genres = ["Drama"],
            CommunityRating = 7, ProductionYear = 2020, DateCreated = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }).ToArray();
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery query) => query.IncludeItemTypes?.Contains(BaseItemKind.Movie) == true ? movies : []);
        var result = harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken)!;
        var trace = Assert.IsType<CandidateRankingDiagnostics>(result.RankingDiagnostics);
        Assert.Equal(count, trace.ScoredCandidateCount);
        Assert.Equal(count <= EngineConstants.MaximumRankingTraceCandidates, trace.IsComplete);
        Assert.Equal(Math.Min(count, EngineConstants.MaximumRankingTraceCandidates), trace.Entries.Count);
        Assert.Equal(result.Recommendations.Select(item => item.ItemId), trace.Entries.Where(item => item.SelectionStage == "Selected").Select(item => item.ItemId));
        Assert.All(trace.Entries, entry =>
        {
            Assert.InRange(entry.InitialRank, 1, count);
            Assert.InRange(entry.InitialScore!.Value, 0, 1);
            Assert.Equal(entry.InitialScore, entry.PreContentScore);
            Assert.Null(entry.ContentFitSupport);
            Assert.Null(entry.AudienceMismatch);
            var expected = entry.InitialRank switch { <= 5 => "NotSelectedInMmrPool", <= 20 => "NotSelectedInExplorationPool", _ => "BelowSelectionPools" };
            Assert.Equal(result.Recommendations.Any(item => item.ItemId == entry.ItemId) ? "Selected" : expected, entry.SelectionStage);
        });
        movies[0].Name = "Changed metadata";
        Assert.DoesNotContain(trace.Entries, entry => entry.Name == "Changed metadata");
    }

    [Fact]
    public void UnselectedRankingTraceEntriesCannotBecomeTrainingOrIndependentRejectionEvidence()
    {
        var user = Guid.NewGuid();
        var result = new RecommendationResult
        {
            UserId = user,
            RankingDiagnostics = new CandidateRankingDiagnostics
            {
                ScoredCandidateCount = 1, IsComplete = true,
                Entries = [new CandidateRankingEntry { ItemId = Guid.NewGuid(), Name = "Unseen story", InitialRank = 1, InitialScore = .9, SelectionStage = "NotSelectedInMmrPool" }]
            }
        };
        var built = TrainingDataBuilder.BuildExamples([result], [new UserWatchProfile { UserId = user }], TestContext.Current.CancellationToken);
        Assert.Empty(built.Examples);
    }

    [Theory]
    [InlineData(1001, 1)]
    [InlineData(1200, 20)]
    [InlineData(2200, 100)]
    public void SelectedTitlesAfterTheTraceLimitStillHaveTheirActualInitialRankAndScore(int count, int results)
    {
        var strategy = new HeuristicScoringStrategy(genrePenaltyFloor: 1.0);
        var harness = EngineTestFactory.Create(strategy);
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Genres = ["Drama"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var movies = Enumerable.Range(0, count).Select(index => (BaseItem)new Movie
        {
            Id = Guid.NewGuid(), Name = "Candidate " + index, Path = "/media/" + index + ".mkv", Genres = ["Drama"],
            CommunityRating = index switch
            {
                < EngineConstants.MaximumRankingTraceCandidates => 1,
                EngineConstants.MaximumRankingTraceCandidates => 10,
                _ => 9f - ((index - EngineConstants.MaximumRankingTraceCandidates) / (float)count)
            },
            ProductionYear = 2020, DateCreated = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }).ToArray();
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery query) => query.IncludeItemTypes?.Contains(BaseItemKind.Movie) == true ? movies : []);

        var result = harness.Engine.GetRecommendations(user, results, TestContext.Current.CancellationToken)!;
        var trace = result.RankingDiagnostics!;
        Assert.False(trace.IsComplete);
        Assert.Equal(EngineConstants.MaximumRankingTraceCandidates, trace.Entries.Count);
        Assert.Equal(count, trace.ScoredCandidateCount);
        Assert.Contains(result.Recommendations, item => item.ItemId == movies[EngineConstants.MaximumRankingTraceCandidates].Id);
        Assert.Equal(result.Recommendations.Select(item => item.ItemId).Order(), trace.Entries.Where(entry => entry.SelectionStage == "Selected").Select(entry => entry.ItemId).Order());
        var expectedRanks = movies.OrderByDescending(movie => movie.CommunityRating)
            .ThenBy(movie => movie.Id.ToString("N"), StringComparer.Ordinal)
            .Select((movie, index) => (movie.Id, Rank: index + 1)).ToDictionary(item => item.Id, item => item.Rank);
        foreach (var selected in result.Recommendations)
        {
            var entry = Assert.Single(trace.Entries, entry => entry.ItemId == selected.ItemId);
            Assert.Equal(strategy.Score(selected.ScoringFeatures!), entry.InitialScore);
            Assert.Equal(selected.Score, Math.Round(entry.InitialScore!.Value, 4));
            Assert.Equal(expectedRanks[selected.ItemId], entry.InitialRank);
        }
        Assert.Equal(1, Assert.Single(trace.Entries, entry => entry.ItemId == movies[EngineConstants.MaximumRankingTraceCandidates].Id).InitialRank);
        if (results == 1) Assert.Equal(1, Assert.Single(trace.Entries, entry => entry.SelectionStage == "Selected").InitialRank);
    }
}
