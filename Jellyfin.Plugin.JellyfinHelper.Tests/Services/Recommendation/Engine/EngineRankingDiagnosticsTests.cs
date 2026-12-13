using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>Ranking diagnostics are bounded, detached and never manufacture independent negative evidence.</summary>
public sealed class EngineRankingDiagnosticsTests
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, true, true)]
    public void NativeFallbackTitleKeysSurviveScorerAndSelectedCaptureIdentityMutations(bool batch, bool duringSelectedCapture, bool collapseIds, bool verifiedMetadata)
    {
        var configuration = new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SeerrUrl = "https://fallback-identity.example.test", SeerrApiKey = "synthetic" };
        var metadata = new TitleMetadataCache();
        var candidates = new[] { CreateRankedTitle(2, true), CreateRankedTitle(1, true) };
        candidates[0].ProviderIds["Tmdb"] = "1";
        candidates[1].ProviderIds["Tmdb"] = "2";
        ConfigureIdentityProbeMetadata(configuration, metadata, verifiedMetadata);

        var mutated = false;
        var explanationInputs = new List<double[]>();
        void Mutate() => MutateProbeIdentity(candidates, collapseIds, ref mutated);

        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("fallback identity probe");
        strategy.SetupGet(value => value.NameKey).Returns("fallback identity probe");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns(() =>
        {
            if (!duringSelectedCapture) Mutate();
            return .8;
        });
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>())).Returns((CandidateFeatures features) =>
        {
            explanationInputs.Add(features.ToVector());
            if (duringSelectedCapture) Mutate();
            return new ScoreExplanation { FinalScore = .8 };
        });
        var harness = EngineTestFactory.Create(strategy.Object, titleMetadataCache: metadata);
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var permitted = candidates.Select(item => item.Id).ToHashSet();
        var profile = new UserWatchProfile { UserId = user, AccessibleItemIds = permitted, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        harness.ConfigService.Setup(service => service.GetConfiguration()).Returns(configuration);
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, null));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Returns(permitted);
        var episodes = candidates.Select(item => (BaseItem)new Episode { Id = Guid.NewGuid(), SeriesId = item.Id, Path = item.Path + "/episode.mkv" }).ToArray();
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IncludeItemTypes.Contains(BaseItemKind.Series)) return candidates;
            return query.IncludeItemTypes.Contains(BaseItemKind.Episode) ? episodes : [];
        });

        var result = batch
            ? Assert.Single(engine.GetAllRecommendations(2, TestContext.Current.CancellationToken))
            : Assert.IsType<RecommendationResult>(engine.GetRecommendations(user, 2, TestContext.Current.CancellationToken));
        Assert.True(mutated);
        Assert.Equal(2, result.Recommendations.Count);
        Assert.Equal(candidates.Select(item => item.Id), result.Recommendations.Select(item => item.ItemId));
        Assert.Equal(new[] { 1, 2 }, result.Recommendations.Select(item => item.TmdbId));
        Assert.Equal(new[] { 1, 2 }, result.Recommendations.Select(item => Assert.IsType<TitleScoringMetadataSnapshot>(item.ScoringMetadata).TmdbId));
        Assert.Equal(explanationInputs, result.Recommendations.Select(item => Assert.IsType<CandidateFeatures>(item.ScoringFeatures).ToVector()).ToList());
        Assert.All(result.Recommendations, item =>
        {
            Assert.Equal(41, item.ScoringFeatures!.ToVector().Length);
            Assert.Equal(4, item.ScoringFeatures.FeatureDerivationVersion);
            Assert.Equal(.8, item.Score);
            Assert.Equal(item.TmdbId, item.TitleMetadata?.TmdbId ?? item.ScoringMetadata!.TmdbId);
        });
        Assert.All(result.Recommendations, item => Assert.Equal(verifiedMetadata, item.TitleMetadata is not null));
        var trace = Assert.IsType<CandidateRankingDiagnostics>(result.RankingDiagnostics);
        Assert.True(trace.IsComplete);
        Assert.Equal(2, trace.ScoredCandidateCount);
        Assert.Equal(candidates.Select(item => item.Id), trace.Entries.Select(item => item.ItemId));
        Assert.Equal(new[] { 1, 2 }, trace.Entries.Select(item => item.InitialRank));
        Assert.Equal(new[] { 1, 2 }, trace.Entries.Select(item => item.TmdbId));
        Assert.All(trace.Entries, item => { Assert.Equal("Selected", item.SelectionStage); Assert.Equal(.8, item.InitialScore); });
        Assert.Equal("2", candidates[0].ProviderIds["Tmdb"]);
        Assert.Equal(collapseIds ? "2" : "1", candidates[1].ProviderIds["Tmdb"]);
    }

    private static void ConfigureIdentityProbeMetadata(Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration configuration, TitleMetadataCache metadata, bool verifiedMetadata)
    {
        if (verifiedMetadata)
        {
            foreach (var id in new[] { 1, 2 }) metadata.Store(configuration, new() { TmdbId = id, MediaType = "tv", Source = "seerr", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        }
    }

    private static void MutateProbeIdentity(BaseItem[] candidates, bool collapseIds, ref bool mutated)
    {
        if (mutated) return;
        mutated = true;
        candidates[0].ProviderIds["Tmdb"] = "2";
        candidates[1].ProviderIds["Tmdb"] = collapseIds ? "2" : "1";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PhysicalSeriesCopiesCannotPushAnEligibleCanonicalTitleOutsideItsActualSelectionPool(bool duplicateFirstTitle)
    {
        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("constant pool probe");
        strategy.SetupGet(value => value.NameKey).Returns("constant pool probe");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns(.8);
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>())).Returns(new ScoreExplanation { FinalScore = .8 });
        var metadata = new TitleMetadataCache();
        var harness = EngineTestFactory.Create(strategy.Object, titleMetadataCache: metadata);
        using var engine = harness.Engine;
        var candidates = Enumerable.Range(1, duplicateFirstTitle ? 7 : 2).Select(index => CreateRankedTitle(index, true)).ToArray();
        foreach (var candidate in candidates[..^1]) candidate.ProviderIds["Tmdb"] = "1";
        candidates[^1].ProviderIds["Tmdb"] = "2";
        foreach (var id in new[] { 1, 2 }) metadata.Store(harness.ConfigService.Object.GetConfiguration(), new() { TmdbId = id, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var episodes = candidates.Select(item => (BaseItem)new Episode { Id = Guid.NewGuid(), SeriesId = item.Id, Path = item.Path + "/episode.mkv" }).ToArray();
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IncludeItemTypes.Contains(BaseItemKind.Series)) return candidates;
            return query.IncludeItemTypes.Contains(BaseItemKind.Episode) ? episodes : [];
        });

        var result = Assert.IsType<RecommendationResult>(engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken));
        Assert.Equal(1, Assert.Single(result.Recommendations).TmdbId);
        var trace = Assert.IsType<CandidateRankingDiagnostics>(result.RankingDiagnostics);
        Assert.True(trace.IsComplete);
        Assert.Equal(candidates.Length, trace.ScoredCandidateCount);
        Assert.Equal(candidates.Select(item => item.Id), trace.Entries.Select(entry => entry.ItemId));
        Assert.Equal(Enumerable.Range(1, candidates.Length), trace.Entries.Select(entry => entry.InitialRank));
        Assert.All(trace.Entries, entry => Assert.Equal(.8, entry.InitialScore));
        Assert.All(trace.Entries.Where(entry => entry.ItemId != result.Recommendations[0].ItemId), entry => Assert.Equal("NotSelectedInMmrPool", entry.SelectionStage));
        Assert.Equal("NotSelectedInMmrPool", Assert.Single(trace.Entries, entry => entry.ItemId == candidates[^1].Id).SelectionStage);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public void EqualScoreDiagnosticRanksUseTheSameCapturedTitleIdentityAsSelection(bool television, bool capturedIdentity, bool changeLiveIds)
    {
        var (result, candidates) = GenerateIdentityProbe(television, capturedIdentity, changeLiveIds);
        var expected = Enumerable.Range(1, 6).ToArray();
        Assert.Equal(candidates[expected[0] - 1].Id, Assert.Single(result.Recommendations).ItemId);
        Assert.Equal(.8, result.Recommendations[0].Score);
        var trace = Assert.IsType<CandidateRankingDiagnostics>(result.RankingDiagnostics);
        Assert.True(trace.IsComplete);
        Assert.Equal(6, trace.ScoredCandidateCount);
        Assert.Equal(expected.Select(index => candidates[index - 1].Id), trace.Entries.Select(entry => entry.ItemId));
        foreach (var (index, rank) in expected.Select((index, position) => (index, position + 1)))
        {
            var entry = Assert.Single(trace.Entries, item => item.ItemId == candidates[index - 1].Id);
            Assert.Equal(rank, entry.InitialRank);
            Assert.Equal(.8, entry.InitialScore);
            var stage = rank == 1 ? "Selected" : "NotSelectedInMmrPool";
            if (rank > DiversityReranker.MmrPoolFactor) stage = "NotSelectedInExplorationPool";
            Assert.Equal(stage, entry.SelectionStage);
        }

        Assert.Equal(changeLiveIds ? "1" : "6", candidates[5].ProviderIds["Tmdb"]);
    }

    private static (RecommendationResult Result, BaseItem[] Candidates) GenerateIdentityProbe(bool television, bool capturedIdentity, bool changeLiveIds)
    {
        var configuration = new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SeerrUrl = "https://diagnostic-identity.example.test", SeerrApiKey = "synthetic" };
        var metadata = new TitleMetadataCache();
        var candidates = Enumerable.Range(1, 6).Select(index => CreateRankedTitle(index, television)).ToArray();
        var mediaType = television ? "tv" : "movie";
        if (capturedIdentity)
        {
            foreach (var index in Enumerable.Range(1, 6)) metadata.Store(configuration, new() { TmdbId = index, MediaType = mediaType, Source = "seerr", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        }

        var calls = 0;
        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("constant identity probe");
        strategy.SetupGet(value => value.NameKey).Returns("constant identity probe");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns(() =>
        {
            if (++calls == 1 && changeLiveIds)
            {
                candidates[0].ProviderIds["Tmdb"] = "6";
                candidates[5].ProviderIds["Tmdb"] = "1";
            }

            return .8;
        });
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>())).Returns(new ScoreExplanation { FinalScore = .8 });
        var harness = EngineTestFactory.Create(strategy.Object, titleMetadataCache: metadata);
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var permitted = candidates.Select(item => item.Id).ToHashSet();
        var profile = new UserWatchProfile { UserId = user, AccessibleItemIds = permitted, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        harness.ConfigService.Setup(service => service.GetConfiguration()).Returns(configuration);
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, null));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Returns(permitted);
        var episodes = candidates.Select(item => (BaseItem)new Episode { Id = Guid.NewGuid(), SeriesId = item.Id, Path = item.Path + "/episode.mkv" }).ToArray();
        var kind = television ? BaseItemKind.Series : BaseItemKind.Movie;
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IncludeItemTypes.Contains(kind)) return candidates;
            return query.IncludeItemTypes.Contains(BaseItemKind.Episode) ? episodes : [];
        });

        var result = Assert.IsType<RecommendationResult>(engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken));
        return (result, candidates);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DeliveryFilteringCannotClaimACompleteTraceAfterLosingAnEntry(bool complete, bool retainAll)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv" };
        var second = new Movie { Id = Guid.NewGuid(), Path = "/media/second.mkv" };
        var profile = new UserWatchProfile { UserId = user, AccessibleItemIds = retainAll ? new HashSet<Guid> { first.Id, second.Id } : new HashSet<Guid> { first.Id } };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, null));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Returns(profile.AccessibleItemIds);
        var result = new RecommendationResult { UserId = user, RankingDiagnostics = new CandidateRankingDiagnostics { IsComplete = complete, ScoredCandidateCount = 2, Entries = [new() { ItemId = first.Id }, new() { ItemId = second.Id }] } };
        var method = Assert.IsType<System.Reflection.MethodInfo>(typeof(RecommendationEngine).GetMethod("AdmitDelivery", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic), exactMatch: false);
        var delivered = Assert.IsType<RecommendationResult>(method.Invoke(engine, [result, new BaseItem[] { first, second }]));
        var trace = Assert.IsType<CandidateRankingDiagnostics>(delivered.RankingDiagnostics);
        Assert.Equal(complete && retainAll, trace.IsComplete);
        Assert.Equal(2, trace.ScoredCandidateCount);
        Assert.Equal(retainAll ? 2 : 1, trace.Entries.Count);
        var cache = new Mock<IRecommendationCacheService>();
        cache.Setup(service => service.LoadResults()).Returns([delivered]);
        var config = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess.IPluginConfigurationService>();
        config.Setup(service => service.GetConfiguration()).Returns(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { RecommendationsTaskMode = Jellyfin.Plugin.JellyfinHelper.Configuration.TaskMode.Activate });
        var controller = new Jellyfin.Plugin.JellyfinHelper.Api.RecommendationController(new Mock<IRecommendationEngine>(MockBehavior.Strict).Object, cache.Object, new Mock<IWatchHistoryService>(MockBehavior.Strict).Object, config.Object);
        var response = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.GetRankingDiagnostics(user, second.Id));
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(response.Value));
        Assert.Equal(complete && retainAll ? "NotScoredInSavedSnapshot" : "NotCapturedInBoundedTrace", json.RootElement.GetProperty("AbsenceMeaning").GetString());
    }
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
    private static BaseItem CreateRankedTitle(int index, bool television)
    {
        BaseItem item = new Movie();
        if (television) item = new Series();
        item.Id = new Guid(index, 0, 0, new byte[8]);
        item.Name = "Title " + index;
        item.Path = "/media/title-" + index;
        item.Genres = ["Drama"];
        item.ProviderIds["Tmdb"] = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return item;
    }
}
