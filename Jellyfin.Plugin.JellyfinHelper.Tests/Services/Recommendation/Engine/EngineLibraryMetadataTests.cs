using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Querying;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>
///     Coverage for the live-library metadata pipeline (BuildLibraryItemMetadata /
///     AddLibraryItemMetadata, driven by TrainStrategy) and the GetEnsembleDiagnostics accessor on the
///     RecommendationEngine.
/// </summary>
public sealed class EngineLibraryMetadataTests : IDisposable
{
    private readonly string _tempDir;

    [Theory]
    [InlineData(false, false, 0, true)]
    [InlineData(true, false, 0, true)]
    [InlineData(false, true, 0, true)]
    [InlineData(true, true, 0, true)]
    [InlineData(false, false, 31, true)]
    [InlineData(true, false, 31, true)]
    [InlineData(false, false, 0, false)]
    [InlineData(true, false, 0, false)]
    public void CurrentLibraryNumericGapsUseOnlyFreshSameTitleProviderEvidenceWithoutOverwritingNativeSnapshots(bool series, bool nativeKnown, int ageDays, bool identityMatches)
    {
        var now = DateTime.UtcNow;
        var metadata = new TitleMetadataCache();
        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("capture");
        strategy.SetupGet(value => value.NameKey).Returns("capture");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns(.9);
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>())).Returns(new ScoreExplanation { FinalScore = .9, StrategyName = "capture" });
        var harness = EngineTestFactory.Create(strategy.Object, titleMetadataCache: metadata);
        using var engine = harness.Engine;
        var candidate = NativeNumericGapCandidate(series, nativeKnown);

        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"], Year = 2020, LastPlayedDate = now.AddDays(-1) }] };
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = candidate.Id, Path = "/media/candidate/1.mkv", ParentIndexNumber = 1, IndexNumber = 1 };
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => NumericGapLibraryItems(query, candidate, episode));
        var acquired = ageDays == 0 ? now.AddMinutes(-1) : now.AddDays(-ageDays);
        metadata.Store(harness.ConfigService.Object.GetConfiguration(), TitleMetadataSnapshot.FromDetail(new SeerrMediaDetailResponse
        {
            Id = identityMatches ? 123 : 999, VoteAverage = 8, ReleaseDate = "2020-06-01", FirstAirDate = "2020-06-01"
        }, series ? "tv" : "movie", acquired));
        var actual = Assert.Single(Assert.Single(engine.GetAllRecommendations(1, TestContext.Current.CancellationToken)).Recommendations);
        var available = nativeKnown || (identityMatches && ageDays < 30);
        Assert.Equal(available, actual.ScoringFeatures!.HasRatingMetadata);
        Assert.Equal(available, actual.ScoringFeatures.HasYearMetadata);
        Assert.Equal(available, actual.ScoringFeatures.HasRecencyMetadata);
        var observedCriticScore = available ? .8 : .5;
        Assert.Equal(nativeKnown ? 0 : observedCriticScore, actual.ScoringFeatures.CombinedCriticScore, 12);
        Assert.Equal(nativeKnown ? 2015 : null, actual.ScoringMetadata!.Year);
        Assert.Equal(nativeKnown ? 0 : null, actual.ScoringMetadata.CommunityRating);
        Assert.Equal(nativeKnown ? 2015 : null, candidate.ProductionYear);
        Assert.Equal(nativeKnown ? 0 : null, candidate.CommunityRating);
        Assert.False(actual.ScoringFeatures.HasLibraryAddedMetadata);
    }

    private static BaseItem NativeNumericGapCandidate(bool series, bool nativeKnown)
    {
        BaseItem candidate = series ? new Series() : new Movie();
        candidate.Id = Guid.NewGuid();
        candidate.Path = "/media/candidate";
        candidate.Genres = ["Drama"];
        candidate.ProviderIds["Tmdb"] = "123";
        candidate.DateCreated = default;
        if (nativeKnown)
        {
            candidate.CommunityRating = 0;
            candidate.ProductionYear = 2015;
            candidate.PremiereDate = new DateTime(2015, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        return candidate;
    }

    private static IReadOnlyList<BaseItem> NumericGapLibraryItems(InternalItemsQuery query, BaseItem candidate, Episode episode)
    {
        if (candidate is Series && query.IncludeItemTypes.Contains(BaseItemKind.Episode)) return [episode];
        var kind = candidate is Series ? BaseItemKind.Series : BaseItemKind.Movie;
        return query.IncludeItemTypes.Contains(kind) ? [candidate] : [];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturedLibraryCreditsKeepUnavailableReadsUnknownAndPropagateCancellation(bool cancelled)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/synthetic/credits.mkv" };
        Exception failure = cancelled ? new OperationCanceledException() : new IOException("credit source unavailable");
        harness.LibraryManager.Setup(manager => manager.GetPeople(movie)).Throws(failure);
        var capture = typeof(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine).GetMethod("BuildTrainingLibraryMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (cancelled)
        {
            Assert.IsType<OperationCanceledException>(Assert.Throws<TargetInvocationException>(() => capture.Invoke(engine, [new BaseItem[] { movie }, Array.Empty<BaseItem>()])).InnerException);
        }
        else
        {
            var metadata = Assert.IsType<LibraryItemMetadata>(capture.Invoke(engine, [new BaseItem[] { movie }, Array.Empty<BaseItem>()]));
            Assert.Null(metadata.Credits![movie.Id].Cast);
            Assert.Null(metadata.Credits[movie.Id].Crew);
        }
    }

    [Fact]
    public void VerifiedCachedAliasesReachTrainingIdentityLookupsWithoutChangingNativeProviderIds()
    {
        var cache = new TitleMetadataCache();
        var harness = EngineTestFactory.Create(titleMetadataCache: cache);
        using var engine = harness.Engine;
        var config = harness.ConfigService.Object.GetConfiguration();
        var series = new Series { Id = Guid.NewGuid(), Path = "/synthetic/alias-series", ProviderIds = new() { ["Tvdb"] = "456" } };
        cache.Store(config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        var metadata = engine.BuildTrainingLibraryMetadata([], [series]);
        Assert.True(metadata.TmdbIds!.TryGetValue(series.Id, out var id));
        Assert.Equal(123, id);
        var lookup = TrainingDataBuilder.BuildTitleIdLookup([], new Collection<UserWatchProfile>(), metadata);
        Assert.Equal(123, lookup[series.Id]);
        Assert.False(series.ProviderIds.ContainsKey("Tmdb"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GlobalCohortCalibrationUsesTheSameCurrentPerUserAccessScopeAndProfileCompletenessAsFitting(bool missingEnabledProfile)
    {
        using var global = new EnsembleScoringStrategy();
        var harness = EngineTestFactory.Create(global);
        using var engine = harness.Engine;
        var control = Guid.NewGuid();
        var high = Guid.NewGuid();
        var hidden = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var visible = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var profiles = new Collection<UserWatchProfile>
        {
            new() { UserId = control, AccessibleItemIds = missingEnabledProfile ? hidden.ToHashSet() : new HashSet<Guid>() },
            new() { UserId = high, AccessibleItemIds = visible.ToHashSet(), WatchedItems = new Collection<WatchedItemInfo>(visible.Select(id => new WatchedItemInfo { ItemId = id, Played = true }).ToList()) }
        };
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns(profiles);
        harness.WatchHistory.Setup(history => history.GetAllUserIds()).Returns(missingEnabledProfile ? [control, high, Guid.NewGuid()] : [control, high]);
        var previous = new[]
        {
            new RecommendationResult { UserId = control, Cohort = "control", Recommendations = new Collection<RecommendedItem>(hidden.Select(id => new RecommendedItem { ItemId = id }).ToList()) },
            new RecommendationResult { UserId = high, Cohort = "explore-high", Recommendations = new Collection<RecommendedItem>(visible.Select(id => new RecommendedItem { ItemId = id }).ToList()) }
        };
        typeof(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine).GetMethod("ApplyGlobalCohortFeedback", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(engine, [previous]);
        Assert.Equal(0, global.SigmoidMidpointOffset);
        using var unscoped = new EnsembleScoringStrategy();
        unscoped.ApplyCohortFeedback(previous, new Dictionary<Guid, HashSet<Guid>> { [control] = [], [high] = visible.ToHashSet() });
        Assert.True(unscoped.SigmoidMidpointOffset < 0);
        Assert.Equal(5, previous[0].Recommendations.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActualTrainingEntryPointScopesHistoricalInputsAndReplayWhileKeepingAnAllowedProviderCopy(bool detectVirtual)
    {
        var replay = new RecommendationChoiceHistory();
        var harness = EngineTestFactory.Create(virtualItems: detectVirtual ? TestMockFactory.CreateVirtualItemDetector() : null, choiceHistory: replay);
        using var engine = harness.Engine;
        harness.ConfigService.Object.GetConfiguration().ExcludedLibraries = "Excluded";
        harness.LibraryManager.Setup(manager => manager.GetVirtualFolders()).Returns(
        [
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Allowed", Locations = ["/media"] },
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Excluded", Locations = ["/media/excluded"] }
        ]);
        var chosen = MakeMovie("Chosen");
        var unseen = MakeMovie("Still eligible");
        var excluded = MakeMovie("Excluded");
        excluded.Path = "/media/excluded/movie.mkv";
        excluded.ProviderIds["Tmdb"] = "700";
        var duplicate = MakeMovie("Allowed copy");
        duplicate.ProviderIds["Tmdb"] = "800";
        var excludedCopy = MakeMovie("Excluded copy");
        excludedCopy.Path = "/media/excluded/copy.mkv";
        excludedCopy.ProviderIds["Tmdb"] = "800";
        var all = new BaseItem[] { chosen, unseen, excluded, duplicate, excludedCopy };
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? all : []);
        var user = Guid.NewGuid();
        // This fitting-scope fixture must not randomly become an admission holdout.
        foreach (var item in new[] { chosen, unseen })
        {
            while (new TrainingExample { UserId = user, Features = new CandidateFeatures(), ObservationId = TrainingExample.CreateLibraryObservationId(user, item.Id), HasStableObservationId = true }.IsPermanentHoldout)
            {
                item.Id = Guid.NewGuid();
            }
        }

        var now = DateTime.UtcNow;
        var chosenId = TrainingExample.CreateLibraryObservationId(user, chosen.Id);
        var unseenId = TrainingExample.CreateLibraryObservationId(user, unseen.Id);
        var excludedId = TrainingExample.CreateLibraryObservationId(user, excluded.Id);
        var removedItem = Guid.NewGuid();
        var removedId = TrainingExample.CreateLibraryObservationId(user, removedItem);
        var providerId = TrainingExample.CreateProviderObservationId(user, 700, "movie");
        var features = new CandidateFeatures { GenreSimilarity = .9 };
        var savedChoice = new TrainingExample
        {
            UserId = user, ObservationId = chosenId, HasStableObservationId = true, IsObserved = true, Label = .85,
            GeneratedAtUtc = now.AddDays(-3), PredictionAtUtc = now.AddDays(-3), HasUnknownOutcomeAge = true, Features = features.Copy(),
            FittingOpportunity = new RecommendationChoiceEvidence
            {
                ChosenObservationId = chosenId, ChosenItemId = chosen.Id, ChosenFeatures = features.Copy(), AvailableAtUtc = now.AddDays(-5),
                RecommendedAtUtc = now.AddDays(-3), ChosenAtUtc = now.AddDays(-2),
                Alternatives = [new(excludedId, features.Copy()) { LibraryItemId = excluded.Id }, new(providerId, features.Copy()) { LibraryItemId = excluded.Id }, new(unseenId, features.Copy()) { LibraryItemId = unseen.Id }, new(removedId, features.Copy()) { LibraryItemId = removedItem }]
            }
        };
        replay.Merge([savedChoice], new HashSet<Guid> { user }, now);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = chosen.Id, ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Action"] }]
        }]);
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns([new DiscoveryFeedbackResult
        {
            UserId = user, Entries = new[] { (700, "movie"), (700, "tv"), (800, "movie") }.Select(key => new DiscoveryFeedbackEntry
            {
                TmdbId = key.Item1, MediaType = key.Item2, ShownAtUtc = now.AddDays(-3), RequestedAtUtc = now.AddDays(-1), WasWatched = true, Genres = ["Action"]
            }).ToList()
        }]);
        var previous = new RecommendationResult
        {
            UserId = user, GeneratedAt = now.AddDays(-3),
            Recommendations = [new RecommendedItem { ItemId = excluded.Id, ItemType = "Movie", TmdbId = 700, ScoringFeatures = features.Copy() }],
            TrainingContrasts = [new RecommendedItem { ItemId = excludedCopy.Id, ItemType = "Movie", TmdbId = 800, ScoringFeatures = features.Copy() }]
        };
        engine.TrainStrategy([previous], cancellationToken: TestContext.Current.CancellationToken);
        harness.PluginLog.Verify(log => log.LogInfo("Recommendations", It.Is<string>(message => message.Contains("2 discovery", StringComparison.Ordinal)), It.IsAny<Microsoft.Extensions.Logging.ILogger>()), Times.Once);
        // Legacy playback has no completion or utility certificate. Its fitting-only
        // view must enforce current scope while preserving dormant original comparisons.
        var organic = savedChoice.Copy();
        organic.FittingOpportunity = null;
        var dormant = replay.Merge([organic], new HashSet<Guid> { user }, now);
        Assert.Equal(4, Assert.Single(dormant, row => row.FittingOpportunity is not null).FittingOpportunity!.Alternatives.Length);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var scope = engine.GetType().GetMethod("GetCandidateLibraryScope", flags)!.Invoke(engine, null);
        var loadArguments = new object?[] { scope, null, null };
        engine.GetType().GetMethods(flags).Single(method => method.Name == "LoadCandidateItems" && method.GetParameters().Length == 3).Invoke(engine, loadArguments);
        var movies = Assert.IsType<IReadOnlyList<BaseItem>>(loadArguments[1], exactMatch: false);
        var series = Assert.IsType<IReadOnlyList<BaseItem>>(loadArguments[2], exactMatch: false);
        var metadata = engine.BuildTrainingLibraryMetadata(movies, series);
        var scoped = Assert.IsType<LibraryItemMetadata>(engine.GetType().GetMethod("ScopeTrainingLibraryMetadata", flags)!.Invoke(engine, [metadata, movies.Concat(series).ToArray(), scope, TestContext.Current.CancellationToken]));
        Assert.Contains(duplicate.Id, scoped.AllowedItemIds!);
        Assert.DoesNotContain((800, "movie"), scoped.ExcludedTitleKeys!);
        Assert.Contains((700, "movie"), scoped.ExcludedTitleKeys!);
        var training = Assert.IsType<TrainingService>(engine.GetType().GetField("_trainingService", flags)!.GetValue(engine));
        var batch = typeof(TrainingService).GetMethod("BuildTrainingExamples", flags)!.Invoke(training, [harness.PerUserRegistry.Object.GlobalEnsemble, new[] { previous }, null, null, scoped, TestContext.Current.CancellationToken, harness.PerUserRegistry.Object])!;
        var retained = Assert.IsType<IReadOnlyList<TrainingExample>>(batch.GetType().GetProperty("Examples")!.GetValue(batch), exactMatch: false);
        var retainedOpportunity = Assert.Single(retained, row => row.FittingOpportunity is not null);
        var choice = retainedOpportunity.FittingOpportunity!;
        Assert.Equal(unseenId, Assert.Single(choice.Alternatives).ObservationId);
        Assert.All(retained, row =>
        {
            Assert.Null(row.Choice);
            Assert.False(row.HasRecommendationUtilityProof);
            Assert.Equal(0, row.ChoiceProofVersion);
            Assert.Equal(0, row.CompletionProofVersion);
        });
        Assert.All(retained.Where(row => !row.Features.IsExternalCandidate), row => Assert.Null(row.OutcomeAtUtc));
        Assert.All(retained.Where(row => row.IsObserved && !row.Features.IsExternalCandidate), row =>
        {
            Assert.True(row.HasUnknownOutcomeAge);
            Assert.InRange(row.ComputeTemporalWeight(now), .25, .5);
        });
        var requests = retained.Where(row => row.Features.IsExternalCandidate).ToArray();
        Assert.Equal(new[] { TrainingExample.CreateProviderObservationId(user, 700, "tv"), TrainingExample.CreateProviderObservationId(user, 800, "movie") }.Order(), requests.Select(row => row.ObservationId).Order());
        Assert.All(requests, row =>
        {
            Assert.Equal(now.AddDays(-1), row.OutcomeAtUtc);
            Assert.False(row.HasUnknownOutcomeAge);
        });
        var fittingContrast = Assert.Single(retained, row => row.IsContrastSample);
        Assert.False(fittingContrast.IsObserved);
        Assert.Equal(unseenId, fittingContrast.ObservationId);
        Assert.Equal(now.AddDays(-3), retainedOpportunity.PredictionAtUtc);
        Assert.Equal(now.AddDays(-3), retainedOpportunity.GeneratedAtUtc);
        Assert.Equal(.9, choice.ChosenFeatures.GenreSimilarity);
        Assert.Equal(4, savedChoice.FittingOpportunity.Alternatives.Length);
        var retainedPrediction = Assert.Single(previous.Recommendations);
        Assert.Single(previous.TrainingContrasts);
        Assert.Equal(.9, retainedPrediction.ScoringFeatures!.GenreSimilarity);
        Assert.Equal(now.AddDays(-3), previous.GeneratedAt);
    }

    [Fact]
    public void LibraryIdentityBoundariesUseOnlyTrustedTypedCacheAliasesAndPreserveAnAllowedDuplicate()
    {
        var config = new PluginConfiguration { SeerrUrl = "https://seerr.example.test", SeerrApiKey = "test" };
        var cache = new TitleMetadataCache();
        cache.Store(config, new TitleMetadataSnapshot { TmdbId = 100, TvdbId = 111, ImdbId = "tt0000100", MediaType = "tv", FetchedAtUtc = DateTime.UtcNow });
        cache.Store(config, new TitleMetadataSnapshot { TmdbId = 200, ImdbId = "tt0000100", MediaType = "movie", FetchedAtUtc = DateTime.UtcNow });
        var excluded = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tvdb"] = "111" } };
        var duplicate = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "TT0000100" } };
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "tt0000100" } };
        var unrelatedMovie = new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["Tvdb"] = "111" } };
        var direct = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "300", ["Tvdb"] = "111" } };
        var episode = new Episode { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "400" } };
        var keys = TitleProviderIdentity.ResolveTmdbKeys([excluded, duplicate, movie, unrelatedMovie, direct, episode], cache, config, TestContext.Current.CancellationToken);
        Assert.Equal(new HashSet<(int, string)> { (100, "tv"), (200, "movie"), (300, "tv") }, keys);
        var excludedOnly = TitleProviderIdentity.ResolveTmdbKeys([excluded], cache, config, TestContext.Current.CancellationToken);
        excludedOnly.ExceptWith(TitleProviderIdentity.ResolveTmdbKeys([duplicate], cache, config, TestContext.Current.CancellationToken));
        Assert.Empty(excludedOnly);
        config.SeerrApiKey = "changed-scope";
        Assert.Empty(TitleProviderIdentity.ResolveTmdbKeys([excluded, duplicate, movie], cache, config, TestContext.Current.CancellationToken));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => TitleProviderIdentity.ResolveTmdbKeys([direct], cache, config, cancellation.Token));
    }

    public EngineLibraryMetadataTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), $"engine_libmeta_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch (DirectoryNotFoundException)
        {
            // best-effort cleanup
        }
        catch (IOException)
        {
            // best-effort cleanup - file may be locked on CI
        }
        catch (UnauthorizedAccessException)
        {
            // best-effort cleanup
        }
    }

    private static Movie MakeMovie(string name, string[]? studios = null, string[]? tags = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Path = $"/media/movies/{Guid.NewGuid():N}.mkv",
            ProductionYear = 2020,
            Genres = ["Action"],
            Studios = studios ?? [],
            Tags = tags ?? [],
            PremiereDate = new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            DateCreated = DateTime.UtcNow.AddDays(-30)
        };

    private static void SetupLibrary(TestFixtures.EngineTestFactory.EngineHarness harness, IReadOnlyList<BaseItem> movies, IReadOnlyList<BaseItem> series)
    {
        harness.LibraryManager
            .Setup(lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Movie)))
            .Returns(new List<BaseItem>(movies));
        harness.LibraryManager
            .Setup(lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Series)))
            .Returns(new List<BaseItem>(series));
        harness.LibraryManager
            .Setup(lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Episode)))
            .Returns([]);
    }

    private static IReadOnlyList<RecommendationResult> OneUserResult()
    {
        return
        [
            new RecommendationResult { UserId = Guid.NewGuid(), UserName = "Alice" }
        ];
    }

    [Fact]
    public void PartialMembershipFailure_MergesResolvedPositivesWithoutLosingCachedMemberships()
    {
        var linked = new Mock<ILinkedChildrenService>();
        var harness = EngineTestFactory.Create(linkedChildren: linked.Object);
        var watched = MakeMovie("Watched sibling");
        var oldProbe = MakeMovie("Cached collection probe");
        var newProbe = MakeMovie("Newly resolved collection probe");
        var oldCollection = new BoxSet { Id = Guid.NewGuid() };
        var currentCollection = new BoxSet { Id = Guid.NewGuid() };
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.BoxSet)))).Returns([oldCollection, currentCollection]);
        linked.Setup(service => service.GetLinkedChildrenIds(oldCollection.Id, (int)LinkedChildType.Manual)).Throws(new InvalidOperationException("one collection unavailable"));
        linked.Setup(service => service.GetLinkedChildrenIds(currentCollection.Id, (int)LinkedChildType.Manual)).Returns([watched.Id, newProbe.Id]);
        var metadata = harness.Engine.BuildTrainingLibraryMetadata([watched, oldProbe, newProbe], []);
        Assert.False(metadata.BoxSetMembershipsComplete);
        Assert.Equal([currentCollection.Id], metadata.BoxSetIds[watched.Id]);
        var user = Guid.NewGuid();
        var at = DateTime.UtcNow.AddDays(-2);
        var profiles = new Collection<UserWatchProfile> { new() { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = watched.Id, ItemType = "Movie", Played = true, LastPlayedDate = at.AddDays(-1) }] } };
        var previous = new RecommendationResult { UserId = user, GeneratedAt = at, Recommendations =
        [
            new RecommendedItem { ItemId = watched.Id, BoxSetIds = [oldCollection.Id] },
            new RecommendedItem { ItemId = oldProbe.Id, BoxSetIds = [oldCollection.Id] },
            new RecommendedItem { ItemId = newProbe.Id }
        ] };
        var examples = TrainingDataBuilder.BuildExamples([previous], profiles, null, null, null, (metadata, null), TestContext.Current.CancellationToken).Examples;
        foreach (var id in new[] { oldProbe.Id, newProbe.Id })
        {
            var example = Assert.Single(examples, item => item.ObservationId == TrainingExample.CreateTitleObservationId(user, id, 0, false));
            Assert.Equal(0.3, example.Features.CollectionProgressionBoost, 12);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CollectionQueryFailure_PreservesPreviouslyCorroboratedIdsButConfirmedRemovalClearsThem(bool failure, bool linkedFailure)
    {
        var linked = new Mock<ILinkedChildrenService>();
        var harness = EngineTestFactory.Create(linkedChildren: linked.Object);
        var probe = MakeMovie("Previously corroborated");
        probe.ProviderIds["Tmdb"] = "123";
        probe.ProviderIds["TmdbCollection"] = "123";
        var collection = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        var roster = harness.LibraryManager.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.BoxSet))));
        if (failure && !linkedFailure) roster.Throws(new InvalidOperationException("roster unavailable"));
        else roster.Returns([collection]);
        if (linkedFailure) linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)LinkedChildType.Manual)).Throws(new InvalidOperationException("membership unavailable"));
        else linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)LinkedChildType.Manual)).Returns([]);
        var metadata = harness.Engine.BuildTrainingLibraryMetadata([probe], []);
        Assert.Equal(!failure, metadata.TmdbCollectionIds!.ContainsKey(probe.Id));
        var user = Guid.NewGuid();
        var at = DateTime.UtcNow.AddDays(-2);
        var profiles = new Collection<UserWatchProfile> { new() { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), TmdbCollectionId = 123, Played = true, ItemType = "Movie", LastPlayedDate = at.AddDays(-1) }] } };
        var previous = new RecommendationResult { UserId = user, GeneratedAt = at, Recommendations = [new RecommendedItem { ItemId = probe.Id, TmdbId = 123, TmdbCollectionId = 123, ItemType = "Movie", Genres = ["Action"] }] };
        var examples = TrainingDataBuilder.BuildExamples([previous], profiles, null, null, null, (metadata, null), TestContext.Current.CancellationToken).Examples;
        var recommendation = Assert.Single(examples, example => example.ObservationId == TrainingExample.CreateTitleObservationId(user, probe.Id, 123, false));
        Assert.Equal(failure ? 1 : 0, recommendation.Features.FranchiseAffinity);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public void OrganicSeries_UseHistoricalDistinctSiblingCountsAndExcludeTheirOwnEpisodes(int siblings, bool membership)
    {
        var linked = new Mock<ILinkedChildrenService>();
        var harness = EngineTestFactory.Create(linkedChildren: linked.Object);
        var seriesId = Guid.NewGuid();
        var siblingId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var collection = new BoxSet { Id = Guid.NewGuid() };
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.BoxSet)))).Returns(membership ? [collection] : []);
        linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)LinkedChildType.Manual)).Returns([seriesId, siblingId, movieId]);
        var metadata = harness.Engine.BuildTrainingLibraryMetadata([new Movie { Id = movieId }], [new Series { Id = seriesId }, new Series { Id = siblingId }]);
        var user = Guid.NewGuid();
        var at = DateTime.UtcNow.AddDays(-1);
        var profile = new UserWatchProfile { UserId = user };
        for (var i = 0; i < 5; i++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = seriesId, Played = true, LastPlayedDate = at.AddMinutes(-i), Genres = ["Drama"] });
        if (siblings > 0)
        {
            for (var i = 0; i < 5; i++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = siblingId, Played = true, LastPlayedDate = at.AddDays(-1).AddMinutes(-i), Genres = ["Action"] });
        }

        if (siblings > 1) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = movieId, ItemType = "Movie", Played = true, LastPlayedDate = at.AddDays(-1), Genres = ["Action"] });
        var examples = TrainingDataBuilder.BuildExamples([], new Collection<UserWatchProfile> { profile }, null, null, null, (metadata, null), TestContext.Current.CancellationToken).Examples;
        var series = Assert.Single(examples, example => example.ObservationId == TrainingExample.CreateTitleObservationId(user, seriesId, 0, true));
        Assert.Equal(membership && siblings > 0 ? 0.3 + ((siblings - 1) * 0.2) : 0, series.Features.CollectionProgressionBoost, 12);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("library")]
    [InlineData("linked")]
    [InlineData("null")]
    public void RemovedMembershipsAndMetadata_ClearCachedValuesOnlyWhenConfirmed(string failure)
    {
        var linked = new Mock<ILinkedChildrenService>();
        var harness = EngineTestFactory.Create(linkedChildren: linked.Object);
        var watched = MakeMovie("Metadata removed");
        var probe = MakeMovie("Still in collection", ["OldStudio"], ["old tag"]);
        var collection = new BoxSet { Id = Guid.NewGuid() };
        var query = harness.LibraryManager.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.BoxSet))));
        if (failure == "library") query.Throws(new InvalidOperationException("roster unavailable"));
        else if (failure == "null") query.Returns((IReadOnlyList<BaseItem>)null!);
        else query.Returns([collection]);
        if (failure == "linked") linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)LinkedChildType.Manual)).Throws(new InvalidOperationException("membership unavailable"));
        else linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)LinkedChildType.Manual)).Returns([probe.Id]);
        var metadata = harness.Engine.BuildTrainingLibraryMetadata([watched, probe], []);
        Assert.Empty(metadata.Studios[watched.Id]);
        Assert.Empty(metadata.Tags[watched.Id]);
        if (failure == "none") Assert.Empty(metadata.BoxSetIds[watched.Id]);
        else Assert.False(metadata.BoxSetIds.ContainsKey(watched.Id));

        var user = Guid.NewGuid();
        var at = DateTime.UtcNow.AddDays(-2);
        var profiles = new Collection<UserWatchProfile>
        {
            new() { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = watched.Id, ItemType = "Movie", Played = true, LastPlayedDate = at.AddDays(-1), Genres = ["Action"], Studios = ["OldStudio"], Tags = ["old tag"] }] }
        };
        var previous = new RecommendationResult { UserId = user, GeneratedAt = at, Recommendations =
        [
            new RecommendedItem { ItemId = watched.Id, ItemType = "Movie", Genres = ["Action"], Studios = ["OldStudio"], Tags = ["old tag"], BoxSetIds = [collection.Id] },
            new RecommendedItem { ItemId = probe.Id, ItemType = "Movie", Genres = ["Comedy", "Indie"], Studios = ["OldStudio"], Tags = ["old tag"], BoxSetIds = [collection.Id] }
        ] };
        var examples = TrainingDataBuilder.BuildExamples([previous], profiles, null, null, null, (metadata, null), TestContext.Current.CancellationToken).Examples;
        var features = Assert.Single(examples, example => example.Features.GenreCount == 2).Features;
        Assert.False(features.StudioMatch);
        // Confirmed current emptiness must not rewrite original historical tags.
        Assert.Equal(1, features.TagSimilarity);
        Assert.Equal("old tag", Assert.Single(previous.Recommendations[0].Tags));
        Assert.Empty(metadata.Tags[watched.Id]);
        Assert.Equal(failure == "none" ? 0 : 0.3, features.CollectionProgressionBoost);
    }

    [Fact]
    public void TrainStrategy_QueriesLibraryForMovieAndSeriesMetadata()
    {
        // Driving TrainStrategy runs BuildLibraryItemMetadata, which loads Movies and Series from the library
        // so watched-item studios/tags resolve from the same source the serve path reads.
        var harness = EngineTestFactory.Create();
        SetupLibrary(
            harness,
            [MakeMovie("Studio Movie", studios: ["A24"], tags: ["cult"])],
            [new Series { Id = Guid.NewGuid(), Name = "HBO Show", Studios = ["HBO"], Tags = ["prestige"] }]);

        var trained = harness.Engine.TrainStrategy(OneUserResult(), incremental: false, CancellationToken.None);

        // Heuristic strategy (harness default) is not trainable, so trained==false, but the metadata build
        // must still have queried the library for both item types.
        Assert.False(trained);
        harness.LibraryManager.Verify(
            lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Movie)),
            Times.AtLeastOnce);
        harness.LibraryManager.Verify(
            lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Series)),
            Times.AtLeastOnce);
    }

    [Fact]
    public void TrainStrategy_ItemsWithEmptyStudiosAndTags_DoNotThrow()
    {
        // Empty/whitespace metadata must be accepted and recorded as a known empty value.
        var harness = EngineTestFactory.Create();
        SetupLibrary(
            harness,
            [MakeMovie("Blank", studios: ["", "  "], tags: ["", " "])],
            []);

        var ex = Record.Exception(() => harness.Engine.TrainStrategy(OneUserResult(), incremental: false, CancellationToken.None));

        Assert.Null(ex);
    }

    [Fact]
    public void GetEnsembleDiagnostics_NonEnsembleStrategy_ReturnsNull()
    {
        // The harness default is a HeuristicScoringStrategy, so the engine has no ensemble to report on.
        var harness = EngineTestFactory.Create();

        Assert.Null(harness.Engine.GetEnsembleDiagnostics());
    }

    [Fact]
    public void GetEnsembleDiagnostics_EnsembleStrategy_ReturnsCoherentSnapshot()
    {
        using var ensemble = new EnsembleScoringStrategy(Path.Join(_tempDir, "ml_weights.json"));
        var harness = EngineTestFactory.Create(ensemble);

        var diag = harness.Engine.GetEnsembleDiagnostics();

        Assert.NotNull(diag);
        Assert.InRange(diag!.Alpha, diag.AlphaMin, diag.AlphaMax);
        Assert.True(diag.TrainingExampleCount >= 0);
    }

    [Fact]
    public void TrainStrategy_EnsembleStrategy_ResolvesFeatureMeansFromLearnedSubStrategy()
    {
        // Covers the EnsembleScoringStrategy arm of the featureMeans switch in TrainingService: training an
        // ensemble-backed engine reads the learned sub-strategy's means to impute discovery examples.
        using var ensemble = new EnsembleScoringStrategy(Path.Join(_tempDir, "ens_weights.json"));
        var harness = EngineTestFactory.Create(ensemble);
        SetupLibrary(harness, [MakeMovie("M", studios: ["A24"])], []);

        var ex = Record.Exception(() => harness.Engine.TrainStrategy(OneUserResult(), incremental: false, CancellationToken.None));

        Assert.Null(ex);
    }

    [Fact]
    public void TrainStrategy_LearnedStrategy_ResolvesFeatureMeansDirectly()
    {
        // Covers the LearnedScoringStrategy arm of the featureMeans switch (a bare learned strategy, not
        // wrapped in an ensemble).
        var learned = new LearnedScoringStrategy(Path.Join(_tempDir, "learned_weights.json"));
        var harness = EngineTestFactory.Create(learned);
        SetupLibrary(harness, [MakeMovie("M", studios: ["A24"])], []);

        var ex = Record.Exception(() => harness.Engine.TrainStrategy(OneUserResult(), incremental: false, CancellationToken.None));

        Assert.Null(ex);
    }
}
