using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine.Training;

/// <summary>End-to-end data invariants across historical features, immutable snapshots, quality evidence and holdout ownership.</summary>
public sealed class TrainingPipelineIntegrityTests
{
    private static readonly DateTime Prediction = new(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DiscoveryPhaseCountsDoNotDependOnALegacySavedExternalFeatureFlagOrRewriteIt(bool legacyExternal)
    {
        var user = Guid.NewGuid();
        var saved = new CandidateFeatures { GenreSimilarity = .7, IsExternalCandidate = legacyExternal };
        var original = saved.ToVector();
        var feedback = new DiscoveryFeedbackResult { UserId = user, Entries = [new DiscoveryFeedbackEntry
        {
            TmdbId = 700, MediaType = "tv", ShownAtUtc = DateTime.UtcNow.AddDays(-9), ImpressionAtUtc = DateTime.UtcNow.AddDays(-8), ScoringFeatures = saved
        }] };
        var built = TrainingDataBuilder.BuildExamples([], [new UserWatchProfile { UserId = user }], [feedback], TestContext.Current.CancellationToken);
        var passive = Assert.Single(built.Examples);
        Assert.Equal(1, built.DiscoveryCount);
        Assert.True(passive.IsPassiveSample);
        Assert.False(passive.IsObserved);
        Assert.True(passive.Features.IsExternalCandidate);
        Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, passive.Features.FeatureDerivationVersion);
        Assert.Equal(legacyExternal, saved.IsExternalCandidate);
        Assert.Equal(0, saved.FeatureDerivationVersion);
        Assert.Equal(original, saved.ToVector());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnfinishedLibraryPlaybackSuppressesTheSameTitlesPassiveVisibilitySample(bool engaged)
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var predicted = DateTime.UtcNow.AddDays(-12);
        var result = new RecommendationResult { UserId = user, GeneratedAt = predicted, Recommendations = [new() { ItemId = item, ItemType = "Movie", TmdbId = 700, DateCreated = predicted.AddDays(-1), ScoringFeatures = new CandidateFeatures { GenreSimilarity = .7, HasGenreEvidence = true } }] };
        var profile = new UserWatchProfile { UserId = user };
        if (engaged) profile.WatchedItems.Add(new() { ItemId = item, ItemType = "Movie", TmdbId = 700, Played = false, PlaybackPositionTicks = 80, RuntimeTicks = 100, LastPlayedDate = predicted.AddDays(1) });
        var feedback = new DiscoveryFeedbackResult { UserId = user, Entries = [new() { TmdbId = 700, MediaType = "movie", ShownAtUtc = predicted, ImpressionAtUtc = predicted.AddDays(1), ScoringFeatures = new CandidateFeatures { GenreSimilarity = .7, IsExternalCandidate = true } }] };
        var examples = TrainingDataBuilder.BuildExamples([result], [profile], [feedback], TestContext.Current.CancellationToken).Examples;
        Assert.Equal(!engaged, examples.Any(example => example.IsPassiveSample));
        Assert.DoesNotContain(profile.WatchedItems, row => row.Played);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChoosingTheFifthPlaylistTitleIsRelativeEvidenceAgainstTheUnchosenFirstNotAnObservedDislike(bool completed)
    {
        var user = Guid.NewGuid();
        var listed = Enumerable.Range(1, 5).Select(rank => new RecommendedItem
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", Score = 1 - rank * .1, DateCreated = Prediction.AddDays(-1),
            ScoringFeatures = new CandidateFeatures { GenreSimilarity = 1 - rank * .1, HasGenreEvidence = true }
        }).ToArray();
        while (new TrainingExample { Features = new CandidateFeatures(), HasStableObservationId = true, ObservationId = TrainingExample.CreateLibraryObservationId(user, listed[4].ItemId) }.IsPermanentHoldout)
        {
            listed[4].ItemId = Guid.NewGuid();
        }

        var firstVector = listed[0].ScoringFeatures!.ToVector();
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = new Collection<RecommendedItem>(listed), TrainingContrasts = [] };
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo
        {
            ItemId = listed[4].ItemId, ItemType = "Movie", Played = completed, PlaybackPositionTicks = completed ? 0 : 80,
            RuntimeTicks = 100, LastPlayedDate = Prediction.AddDays(1), DateCreated = Prediction.AddDays(-1)
        }] };
        var built = TrainingDataBuilder.BuildExamples([result], [profile], Prediction.AddDays(3), TestContext.Current.CancellationToken);
        var firstId = TrainingExample.CreateLibraryObservationId(user, listed[0].ItemId);
        Assert.DoesNotContain(built.Examples, example => example.ObservationId == firstId && example.IsObserved);
        if (completed)
        {
            var first = Assert.Single(built.Examples, example => example.ObservationId == firstId);
            Assert.True(first.IsContrastSample);
            Assert.False(first.IsPassiveSample);
            Assert.Equal(firstVector, first.Features.ToVector());
            Assert.Equal(Prediction, first.GeneratedAtUtc);
            var chosen = Assert.Single(built.Examples, example => example.IsObserved);
            Assert.Null(chosen.Choice);
            Assert.False(chosen.HasRecommendationUtilityProof);
            Assert.True(chosen.HasUnknownOutcomeAge);
            Assert.Null(chosen.OutcomeAtUtc);
            Assert.Equal(0, chosen.CompletionProofVersion);
            Assert.NotNull(chosen.FittingOpportunity);
            Assert.Equal(listed[4].ItemId, chosen.FittingOpportunity.ChosenItemId);
            Assert.Contains(chosen.FittingOpportunity.Alternatives, alternative => alternative.ObservationId == firstId);
            Assert.True(first.IsInferredPlaylistContrast);
            Assert.InRange(built.Examples.Where(example => example.IsContrastSample).Sum(example => example.SampleWeight), .24, .26);

            profile.WatchedItems.Add(new WatchedItemInfo { ItemId = listed[0].ItemId, ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(2), DateCreated = Prediction.AddDays(-1) });
            var afterAlsoWatchingFirst = TrainingDataBuilder.BuildExamples([result], [profile], Prediction.AddDays(3), TestContext.Current.CancellationToken);
            Assert.DoesNotContain(afterAlsoWatchingFirst.Examples, example => example.ObservationId == firstId && example.IsContrastSample);
        }
        else
        {
            Assert.DoesNotContain(built.Examples, example => example.IsContrastSample || example.Choice is not null);
            Assert.Empty(TrainingMath.FilterEffectiveExamples(built.Examples, DateTime.UtcNow, .01));
        }

        Assert.Equal(firstVector, listed[0].ScoringFeatures!.ToVector());
        Assert.Equal(.9, listed[0].Score);
        Assert.All(profile.WatchedItems, item => Assert.Null(item.UserRating));
    }

    [Fact]
    public void HistoricalProfile_DoesNotBorrowTargetFutureOrUndatedPreferences()
    {
        var past = Watch(Guid.NewGuid(), Prediction.AddDays(-1), ["Drama"]);
        var target = Watch(Guid.NewGuid(), Prediction.AddDays(1), ["Action"]);
        var undated = Watch(Guid.NewGuid(), null, ["Comedy"]);
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [past, target, undated], GenreDistribution = new Dictionary<string, int> { ["Action"] = 99 }, LanguageProfile = new Dictionary<string, LanguageProfileEntry> { ["de"] = new() { ChosenCount = 100 } } };

        var historical = TrainingHistory.Before(profile, Prediction);

        var historicalItem = Assert.Single(historical.WatchedItems);
        Assert.NotSame(past, historicalItem);
        Assert.Equal(past.ItemId, historicalItem.ItemId);
        Assert.Equal(past.LastPlayedDate, historicalItem.LastPlayedDate);
        Assert.Empty(historical.GenreDistribution);
        Assert.Empty(historical.LanguageProfile);
        Assert.Equal(3, profile.WatchedItems.Count);
        Assert.Equal(99, profile.GenreDistribution["Action"]);
    }

    [Fact]
    public void HistoricalProfile_LaterFavoriteAndRatingEditsDoNotRewritePastInputsOrSharedSnapshots()
    {
        var past = Watch(Guid.NewGuid(), Prediction.AddDays(-2), ["Drama"]);
        past.PeopleNames = ["Actor"];
        past.PeopleWeights = [0.5];
        past.WriterNames = ["Writer"];
        past.ProductionCountries = ["DE"];
        past.InheritedTags = ["Tag"];
        var favoriteOnly = new WatchedItemInfo { ItemId = Guid.NewGuid(), LastPlayedDate = Prediction.AddDays(-1), IsFavorite = true, UserRating = 10 };
        var source = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [past, favoriteOnly] };
        var baseline = TrainingHistory.Before(source, Prediction);
        var oldFeatures = ContentScoring.ComputeGenreRatingScore(["Drama"], baseline);
        var cache = new TrainingHistoryCache([source], CancellationToken.None);
        var shared = cache.Get(source.UserId, Prediction, new HashSet<Guid>());
        past.IsFavorite = true;
        past.UserRating = 10;
        var rebuilt = TrainingHistory.Before(source, Prediction);
        Assert.Equal(oldFeatures, ContentScoring.ComputeGenreRatingScore(["Drama"], rebuilt));
        Assert.Equal(PreferenceBuilder.BuildGenrePreferenceVector(baseline), PreferenceBuilder.BuildGenrePreferenceVector(rebuilt));
        var rebuiltItem = Assert.Single(rebuilt.WatchedItems);
        Assert.DoesNotContain(favoriteOnly.ItemId, shared.Collaborative.UserSets[source.UserId]);
        Assert.Empty(rebuilt.FavoriteSeriesIds);
        Assert.True(past.IsFavorite);
        Assert.Equal(10, past.UserRating);
        Assert.Null(shared.Profile.WatchedItems[0].UserRating);
        Assert.False(shared.Profile.WatchedItems[0].IsFavorite);
        foreach (var info in new[] { nameof(WatchedItemInfo.Genres), nameof(WatchedItemInfo.PeopleNames), nameof(WatchedItemInfo.PeopleWeights), nameof(WatchedItemInfo.WriterNames), nameof(WatchedItemInfo.ProductionCountries), nameof(WatchedItemInfo.InheritedTags) }
                     .Select(property => typeof(WatchedItemInfo).GetProperty(property)!))
        {
            Assert.NotSame(info.GetValue(past), info.GetValue(rebuiltItem));
        }
    }

    [Theory]
    [InlineData(false, false, 0.1)]
    [InlineData(true, false, 0.1)]
    [InlineData(false, true, 0.5)]
    [InlineData(true, true, 0.5)]
    public void RecommendedSeries_ExplicitRatingsSurviveNewerUnratedPartialPlayback(bool recorded, bool secondRating, double expected)
    {
        var user = Guid.NewGuid();
        var series = Guid.NewGuid();
        var completed = Watch(Guid.NewGuid(), Prediction.AddDays(1), ["Drama"]);
        completed.ItemType = "Episode";
        completed.SeriesId = series;
        completed.UserRating = 1;
        var partial = Watch(Guid.NewGuid(), Prediction.AddDays(2), ["Drama"]);
        partial.ItemType = "Episode";
        partial.SeriesId = series;
        partial.Played = false;
        partial.PlayCount = 0;
        partial.PlaybackPositionTicks = partial.RuntimeTicks / 5;
        partial.UserRating = secondRating ? 9 : null;
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [completed, partial] };
        var recommendation = new RecommendedItem { ItemId = series, ItemType = "Series", Genres = ["Drama"], ScoringFeatures = recorded ? new CandidateFeatures { IsSeries = true } : null };
        var cached = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [recommendation] };
        var observed = Assert.Single(TrainingDataBuilder.BuildExamples([cached], [profile], CancellationToken.None).Examples);
        var organic = Assert.Single(TrainingDataBuilder.BuildExamples([], [profile], CancellationToken.None).Examples);
        Assert.True(observed.IsObserved);
        Assert.Equal(expected, observed.Label);
        Assert.Equal(organic.Label, observed.Label);

        var parent = Watch(series, Prediction.AddDays(1), ["Drama"]);
        parent.ItemType = "Series";
        parent.UserRating = 2;
        profile.WatchedItems.Add(parent);
        Assert.Equal(0.2, Assert.Single(TrainingDataBuilder.BuildExamples([cached], [profile], CancellationToken.None).Examples).Label);
        Assert.Equal(0.2, Assert.Single(TrainingDataBuilder.BuildExamples([], [profile], CancellationToken.None).Examples).Label);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void LibraryAndDiscoveryAliases_ShareCanonicalTitleIdentityAndPermanentPartition(bool series, bool heldout)
    {
        var user = Guid.NewGuid();
        var mediaType = series ? "tv" : "movie";
        var tmdb = Enumerable.Range(1, 500).First(id => new TrainingExample { Features = new CandidateFeatures(), HasStableObservationId = true, ObservationId = TrainingExample.CreateProviderObservationId(user, id, mediaType) }.IsPermanentHoldout == heldout);
        var libraryTitle = Guid.NewGuid();
        var row = Watch(series ? Guid.NewGuid() : libraryTitle, Prediction.AddDays(1), ["Drama"]);
        row.ItemType = series ? "Episode" : "Movie";
        row.SeriesId = series ? libraryTitle : null;
        row.TmdbId = series ? 999999 : tmdb;
        row.SeriesTmdbId = series ? tmdb : 0;
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [row] };
        var feedback = new DiscoveryFeedbackResult { UserId = user, Entries = [new DiscoveryFeedbackEntry { TmdbId = tmdb, MediaType = mediaType, ShownAtUtc = Prediction, RequestedAtUtc = Prediction.AddDays(1), PredictionEvidenceAtUtc = Prediction, ScoringFeatures = new CandidateFeatures { IsExternalCandidate = true } }] };
        var built = TrainingDataBuilder.BuildExamples([], [profile], [feedback], CancellationToken.None).Examples;
        var expected = TrainingExample.CreateProviderObservationId(user, tmdb, mediaType);
        Assert.Collection(built, example => Assert.Equal(expected, example.ObservationId), example => Assert.Equal(expected, example.ObservationId));
        Assert.All(built, example => Assert.Equal(heldout, example.IsPermanentHoldout));
        var split = Split(built);
        Assert.Empty(heldout ? split.Fit : split.Holdout);
        Assert.Collection(heldout ? split.Holdout : split.Fit, example => Assert.Equal(expected, example.ObservationId), example => Assert.Equal(expected, example.ObservationId));
        Assert.NotEqual(expected, TrainingExample.CreateProviderObservationId(user, tmdb, series ? "movie" : "tv"));
        Assert.Equal(TrainingExample.CreateLibraryObservationId(user, libraryTitle), TrainingExample.CreateTitleObservationId(user, libraryTitle, 0, series));

        var cached = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = libraryTitle, ItemType = series ? "Series" : "Movie", TmdbId = tmdb, ScoringFeatures = new CandidateFeatures { IsSeries = series } }] };
        var recorded = TrainingDataBuilder.BuildExamples([cached], [profile], [feedback], CancellationToken.None).Examples;
        Assert.Collection(recorded, example => Assert.Equal(expected, example.ObservationId), example => Assert.Equal(expected, example.ObservationId));
        Assert.All(recorded, example => Assert.True(example.IsObserved));

        // Duplicate source rows and subsequent replay represent one observed title, not two.
        var fit = Balanced(20).Concat(split.Fit).ToArray();
        using var global = new EnsembleScoringStrategy();
        using var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1.0), ownsNeural: false);
        foreach (var ensemble in new[] { global, personal })
        {
            Assert.True(ensemble.Train(fit, split.Holdout));
            Assert.Equal(heldout ? 0 : 1, ensemble.TrainingExampleCount);
            var replay = Balanced(20).Concat(Split(recorded).Fit).ToArray();
            Assert.True(ensemble.Train(replay, split.Holdout));
            Assert.Equal(heldout ? 0 : 1, ensemble.TrainingExampleCount);
        }
    }

    [Fact]
    public void LegacyCachedLibraryPrediction_UsesLiveProviderIdentityWithoutInventingAnIgnoreSignal()
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var cached = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = item, ItemType = "Movie", ScoringFeatures = new CandidateFeatures() }] };
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>(), new Dictionary<Guid, int> { [item] = 555 });
        var result = TrainingDataBuilder.BuildExamples([cached], [new UserWatchProfile { UserId = user }], null, null, null, (metadata, null), CancellationToken.None);
        var contrast = Assert.Single(result.Examples);
        Assert.Equal(TrainingExample.CreateProviderObservationId(user, 555, "movie"), contrast.ObservationId);
        Assert.False(contrast.IsContrastSample);
        Assert.Empty(TrainingMath.FilterEffectiveExamples([contrast], Prediction.AddDays(1), .01));
    }

    [Fact]
    public void RecordedFeatures_RoundTripAndIgnoreAllLaterProfileChanges()
    {
        var id = Guid.NewGuid();
        var user = Guid.NewGuid();
        var features = new CandidateFeatures { GenreSimilarity = 0.2, CollaborativeScore = 0.7, StudioMatch = false, ContentNearestNeighborScore = 0.15 };
        var recommendation = new RecommendedItem { ItemId = id, ItemType = "Movie", Genres = ["Action"], Studios = ["Target studio"], ScoringFeatures = features.Copy() };
        var cached = JsonSerializer.Deserialize<RecommendationResult>(JsonSerializer.Serialize(new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [recommendation] }))!;
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [Watch(id, Prediction.AddDays(1), ["Action"])] };
        features.GenreSimilarity = 1.0;
        var example = TrainingDataBuilder.BuildExamples([cached], new Collection<UserWatchProfile> { profile }, CancellationToken.None).Examples.Single();

        Assert.Equal(0.2, example.Features.GenreSimilarity);
        Assert.Equal(0.7, example.Features.CollaborativeScore);
        Assert.False(example.Features.StudioMatch);
        Assert.Equal(0.15, example.Features.ContentNearestNeighborScore);
        Assert.NotSame(cached.Recommendations[0].ScoringFeatures, example.Features);
        Assert.True(example.HasStableObservationId);
    }

    [Fact]
    public void LegacyFeatures_UseCollaborativeEvidenceAvailableBeforeTargetWatch()
    {
        var user = Guid.NewGuid();
        var neighbor = Guid.NewGuid();
        var target = Guid.NewGuid();
        var shared = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var a = new UserWatchProfile { UserId = user };
        var b = new UserWatchProfile { UserId = neighbor };
        foreach (var id in shared)
        {
            a.WatchedItems.Add(Watch(id, Prediction.AddDays(-3), ["Drama"]));
            b.WatchedItems.Add(Watch(id, Prediction.AddDays(-3), ["Drama"]));
        }
        a.WatchedItems.Add(Watch(target, Prediction.AddDays(1), ["Action"]));
        b.WatchedItems.Add(Watch(target, Prediction.AddDays(-2), ["Action"]));
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = target, ItemType = "Movie", Genres = ["Action"], Studios = ["Unique studio"], PeopleNames = ["Unique actor"] }] };
        var built = TrainingDataBuilder.BuildExamples([result], new Collection<UserWatchProfile> { a, b }, CancellationToken.None);
        var example = built.Examples.Single(e => e.UserId == user && e.GeneratedAtUtc == Prediction && e.Label > 0.5);

        Assert.True(example.Features.CollaborativeScore > 0.0);
        Assert.False(example.Features.StudioMatch);
        Assert.Equal(0.0, example.Features.ContentNearestNeighborScore);
    }

    [Theory]
    [InlineData(1.0, 0.1)]
    [InlineData(10.0, 1.0)]
    public void ExplicitRating_IsNotOverwrittenByRecommendationInfluence(double rating, double expected)
    {
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        var watch = Watch(id, Prediction.AddDays(1), ["Action"]);
        watch.UserRating = rating;
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [watch] };
        var cached = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = id, ItemType = "Movie", ScoringFeatures = new CandidateFeatures() }] };
        var example = TrainingDataBuilder.BuildExamples([cached], new Collection<UserWatchProfile> { profile }, CancellationToken.None).Examples.Single();

        Assert.Equal(expected, example.Label);
        Assert.True(example.IsObserved);
    }

    [Fact]
    public void StartedPlayback_IsNotAnObservedAbandonmentOutcome()
    {
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        var watch = Watch(id, Prediction.AddDays(1), ["Action"]);
        watch.Played = false;
        watch.PlayCount = 0;
        watch.PlaybackPositionTicks = watch.RuntimeTicks / 10;
        var cached = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = id, ItemType = "Movie", ScoringFeatures = new CandidateFeatures() }] };
        var example = TrainingDataBuilder.BuildExamples([cached], new Collection<UserWatchProfile> { new() { UserId = user, WatchedItems = [watch] } }, CancellationToken.None).Examples.Single();

        Assert.False(example.IsObserved);
        Assert.Empty(TrainingMath.FilterEffectiveExamples([example], Prediction.AddDays(1), 0.01));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnwatchedRecommendationsWithoutAChoice_AreNeitherFittingNorObservedNegativeEvidence(bool recorded)
    {
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        var cached = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = id, ItemType = "Movie", ScoringFeatures = recorded ? new CandidateFeatures { GenreSimilarity = 0.6 } : null }] };
        var example = Assert.Single(TrainingDataBuilder.BuildExamples([cached], [new UserWatchProfile { UserId = user }], CancellationToken.None).Examples);
        Assert.False(example.IsObserved);
        Assert.False(example.IsContrastSample);
        Assert.Equal(EngineConstants.ExposureLabel, example.Label);
        Assert.Empty(TrainingMath.FilterEffectiveExamples([example], Prediction.AddDays(1), 0.01));
        Assert.False(TrainingMath.HasRankingEvidence([example], Prediction.AddDays(1), 0.01));
    }

    [Fact]
    public void CapturedContrasts_UseTheSamePreferenceBasisAsRecordedPositivesAndUnwatchedRecommendations()
    {
        var user = Guid.NewGuid();
        Guid playedId;
        do { playedId = Guid.NewGuid(); } while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = TrainingExample.CreateLibraryObservationId(user, playedId), HasStableObservationId = true }.IsPermanentHoldout);
        var exposedId = Guid.NewGuid();
        var contrastId = Guid.NewGuid();
        var features = new CandidateFeatures { GenreSimilarity = 0.7, LanguageAffinity = 0.8, SubtitleLanguageAffinity = 0.3 };
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction,
            Recommendations = [new RecommendedItem { ItemId = playedId, ItemType = "Movie", ScoringFeatures = features.Copy() }, new RecommendedItem { ItemId = exposedId, ItemType = "Movie", ScoringFeatures = features.Copy() }],
            TrainingContrasts = [new RecommendedItem { ItemId = contrastId, ItemType = "Movie", ScoringFeatures = features.Copy() }] };
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [Watch(playedId, Prediction.AddDays(1), ["Drama"])] };
        var built = TrainingDataBuilder.BuildExamples([result], [profile], Prediction.AddDays(3), TestContext.Current.CancellationToken);
        Assert.Equal(1, built.RandomNegativeCount);
        Assert.All(built.Examples, example => { Assert.Equal(0.8, example.Features.LanguageAffinity); Assert.Equal(0.3, example.Features.SubtitleLanguageAffinity); });
        Assert.Single(built.Examples, example => example.IsObserved);
        var positive = Assert.Single(built.Examples, example => example.IsObserved);
        Assert.False(positive.IsPermanentHoldout);
        Assert.Single(built.Examples, example => example.IsContrastSample);
        Assert.DoesNotContain(built.Examples, example => example.ObservationId == TrainingExample.CreateLibraryObservationId(user, contrastId));
        Assert.All(built.Examples, example => Assert.NotSame(features, example.Features));
        profile.WatchedItems.Add(Watch(contrastId, Prediction.AddDays(1), ["Drama"]));
        Assert.Equal(1, TrainingDataBuilder.BuildExamples([result], [profile], Prediction.AddDays(3), TestContext.Current.CancellationToken).RandomNegativeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecommendedSeries_FinishedEarlierEpisodesRemainObservedWhenTheLatestEpisodeIsPartial(bool recorded)
    {
        var user = Guid.NewGuid();
        var series = Guid.NewGuid();
        var completed = Watch(Guid.NewGuid(), Prediction.AddDays(1), ["Drama"]);
        completed.ItemType = "Episode";
        completed.SeriesId = series;
        var partial = Watch(Guid.NewGuid(), Prediction.AddDays(2), ["Drama"]);
        partial.ItemType = "Episode";
        partial.SeriesId = series;
        partial.Played = false;
        partial.PlayCount = 0;
        partial.PlaybackPositionTicks = partial.RuntimeTicks / 5;
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [completed, partial] };
        var cached = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = series, ItemType = "Series", Genres = ["Drama"], ScoringFeatures = recorded ? new CandidateFeatures { IsSeries = true, GenreSimilarity = 0.4 } : null }] };

        var example = Assert.Single(TrainingDataBuilder.BuildExamples([cached], [profile], CancellationToken.None).Examples);
        Assert.True(example.IsObserved);
        Assert.Single(TrainingMath.FilterEffectiveExamples([example], Prediction.AddDays(3), 0.01));
    }

    [Fact]
    public void QualifiedContrastsKeepOriginalPredictionInputsInsteadOfBorrowingLaterPreferences()
    {
        var user = Guid.NewGuid();
        var prior = Watch(Guid.NewGuid(), Prediction.AddDays(-1), ["Drama"]);
        var later = Watch(Guid.NewGuid(), Prediction.AddDays(1), ["Action"]);
        while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = TrainingExample.CreateLibraryObservationId(user, later.ItemId), HasStableObservationId = true }.IsPermanentHoldout) later.ItemId = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [prior, later], LanguageProfile = new Dictionary<string, LanguageProfileEntry> { ["de"] = new() { ChosenCount = 100 } } };
        var original = new CandidateFeatures { GenreSimilarity = 0, HasUserInteraction = false, LanguageAffinity = .5, SubtitleLanguageAffinity = .5, IsWeekend = Prediction.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday };
        var negative = new RecommendedItem { ItemId = Guid.NewGuid(), ItemType = "Movie", Genres = ["Action"], AudioLanguages = ["de"], SubtitleLanguages = ["de"], ScoringFeatures = original };
        var cached = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = later.ItemId, ItemType = "Movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .7 } }, negative] };
        var built = TrainingDataBuilder.BuildExamples([cached], [profile], Prediction.AddDays(3), TestContext.Current.CancellationToken);
        var contrast = Assert.Single(built.Examples, example => example.UserId == user && example.IsContrastSample);

        Assert.Equal(Prediction, contrast.GeneratedAtUtc);
        Assert.Equal(0.0, contrast.Features.GenreSimilarity);
        Assert.False(contrast.Features.HasUserInteraction);
        Assert.Equal(0.5, contrast.Features.LanguageAffinity);
        Assert.Equal(0.5, contrast.Features.SubtitleLanguageAffinity);
        Assert.Equal(Prediction.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday, contrast.Features.IsWeekend);
        Assert.Equal(original.ToVector(), contrast.Features.ToVector());
        Assert.NotSame(original, contrast.Features);
    }

    [Fact]
    public void DiscoverySnapshot_PreservesPersonalInputsInsteadOfRebuildingWithGlobalMeans()
    {
        var user = Guid.NewGuid();
        var entry = new DiscoveryFeedbackEntry { TmdbId = 123, RequestedAtUtc = Prediction.AddDays(1), PredictionEvidenceAtUtc = Prediction.AddDays(1), ShownAtUtc = Prediction, ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, IsExternalCandidate = true, CollaborativeScore = 0.6, GenreSimilarity = 0.3 } };
        var globalMeans = Enumerable.Repeat(0.2, CandidateFeatures.FeatureCount).ToArray();
        var built = DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([new DiscoveryFeedbackResult { UserId = user, Entries = [entry] }], new Dictionary<Guid, UserWatchProfile> { [user] = new() { UserId = user } }, null, globalMeans, CancellationToken.None);

        Assert.Equal(0.6, built.Examples[0].Features.CollaborativeScore);
        Assert.Equal(0.3, built.Examples[0].Features.GenreSimilarity);
        Assert.NotSame(entry.ScoringFeatures, built.Examples[0].Features);
    }

    [Fact]
    public void EachModel_ImputesMissingExternalSignalsInItsOwnFixedCoordinates()
    {
        var raw = new CandidateFeatures { IsExternalCandidate = true, CollaborativeScore = 0.9, GenreSimilarity = 0.8, CombinedCriticScore = 0.7 };
        var globalMeans = Enumerable.Repeat(0.2, CandidateFeatures.FeatureCount).ToArray();
        var personalMeans = Enumerable.Repeat(0.6, CandidateFeatures.FeatureCount).ToArray();
        var globalVector = raw.ToModelVector(globalMeans);
        var personalVector = raw.ToModelVector(personalMeans);

        Assert.Equal(0.2, globalVector[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(0.6, personalVector[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(0.8 * 0.2, globalVector[(int)FeatureIndex.GenreCollabInteraction]);
        Assert.Equal(0.8 * 0.6, personalVector[(int)FeatureIndex.GenreCollabInteraction]);
        Assert.Equal(0.8, globalVector[(int)FeatureIndex.GenreSimilarity]);
        Assert.Equal(0.9, raw.CollaborativeScore);
        var library = raw.Copy();
        library.IsExternalCandidate = false;
        Assert.Equal(library.ToVector().Take((int)FeatureIndex.ContentFitAffinity), library.ToModelVector(personalMeans).Take((int)FeatureIndex.ContentFitAffinity));
        Assert.Equal(personalMeans.Skip((int)FeatureIndex.ContentFitAffinity), library.ToModelVector(personalMeans).Skip((int)FeatureIndex.ContentFitAffinity));
    }

    [Fact]
    public void PermanentHoldouts_AreSharedByGlobalAndPersonalSplitsAndDoNotDrift()
    {
        var examples = Enumerable.Range(0, 300).Select(i => new TrainingExample
        {
            Features = new CandidateFeatures(), Label = i % 2, UserId = new Guid(i % 3 + 1, 0, 0, new byte[8]),
            GeneratedAtUtc = Prediction.AddMinutes(i), HasStableObservationId = true,
            ObservationId = TrainingExample.CreateObservationId(new Guid(i % 3 + 1, 0, 0, new byte[8]), "title:" + i)
        }).ToList();
        var global = Split(examples);
        Assert.NotEmpty(global.Holdout);
        foreach (var personal in examples.GroupBy(e => e.UserId).Select(group => Split(group.ToList())))
        {
            Assert.All(personal.Holdout, example => Assert.Contains(example, global.Holdout));
            Assert.DoesNotContain(personal.Holdout, example => global.Fit.Contains(example));
        }
        foreach (var example in examples) example.GeneratedAtUtc = example.GeneratedAtUtc.AddDays(90);
        var repeated = Split(examples);
        Assert.Equal(global.Holdout.Select(e => e.ObservationId), repeated.Holdout.Select(e => e.ObservationId));
    }

    [Fact]
    public void ConstantBaseline_CannotEarnModelTrustAndUninformativeLabelsAreUnavailable()
    {
        Assert.Equal(0.0, TrainingMath.QualityFactor(0.25, 0.25));
        Assert.Equal(0.0, TrainingMath.QualityFactor(0.3, 0.25));
        Assert.Equal(0.5, TrainingMath.QualityFactor(0.125, 0.25));
        Assert.Equal(0.0, TrainingMath.QualityFactor(double.NaN, 0.25));
        var uniform = Enumerable.Range(0, 20).Select(_ => new TrainingExample { Features = new CandidateFeatures(), Label = 0.05, GeneratedAtUtc = Prediction }).ToArray();
        Assert.False(TrainingMath.HasRankingEvidence(uniform, Prediction, 0.01));
        Assert.True(double.IsNaN(TrainingMath.BaselineValidationLoss(uniform, uniform, Prediction, 0.01)));
    }

    [Fact]
    public void ReplayingTheSameObservations_DoesNotIncreaseInformationCount()
    {
        using var ensemble = new EnsembleScoringStrategy();
        var examples = Balanced(20).Select(example => new TrainingExample { Features = example.Features, Label = example.Label, GeneratedAtUtc = example.GeneratedAtUtc, ObservationId = example.ObservationId, HasStableObservationId = true }).ToArray();
        var heldout = Balanced(20);
        for (var i = 0; i < 10; i++) Assert.True(ensemble.Train(examples, heldout));
        Assert.Equal(20, ensemble.TrainingExampleCount);
        Assert.Equal(0.0, ensemble.CurrentNeuralBeta);
    }

    [Fact]
    public void WeekendContext_FollowsPredictionTimeNotLastActivity()
    {
        var profile = new UserWatchProfile { LastActivityDate = new DateTime(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc) };
        Assert.False(TemporalFeatures.ResolveIsWeekend(profile, new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc)));
        Assert.True(TemporalFeatures.ResolveIsWeekend(profile, new DateTime(2026, 11, 8, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void UndatedOrganicWeekends_DoNotBorrowPublicationOrAnotherPlaybacksClock(bool series, bool datedPlayback, bool cachedPrediction)
    {
        var user = Guid.NewGuid();
        var title = Guid.NewGuid();
        var undated = Watch(series ? Guid.NewGuid() : title, null, ["Drama"]);
        undated.ItemType = series ? "Episode" : "Movie";
        undated.SeriesId = series ? title : null;
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [undated] };
        var priorPlayback = Prediction.AddDays(-2); // Sunday, while the cached prediction is Tuesday.
        if (datedPlayback)
        {
            profile.WatchedItems.Add(Watch(Guid.NewGuid(), priorPlayback, ["Drama"]));
        }

        var previous = new List<RecommendationResult>();
        if (cachedPrediction)
        {
            previous.Add(new RecommendationResult { UserId = user, GeneratedAt = Prediction });
        }

        var expected = DateTime.UnixEpoch;

        var observation = TrainingExample.CreateLibraryObservationId(user, title);
        var first = Assert.Single(TrainingDataBuilder.BuildExamples(previous, [profile], CancellationToken.None).Examples, example => example.ObservationId == observation);
        var repeated = Assert.Single(TrainingDataBuilder.BuildExamples(previous, [profile], CancellationToken.None).Examples, example => example.ObservationId == observation);

        Assert.Equal(expected, first.GeneratedAtUtc);
        Assert.Equal(expected.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday, first.Features.IsWeekend);
        Assert.Equal(first.GeneratedAtUtc, repeated.GeneratedAtUtc);
        Assert.Equal(first.Features.IsWeekend, repeated.Features.IsWeekend);
        Assert.Null(undated.LastPlayedDate);
        Assert.True(first.IsObserved);
        Assert.True(first.HasUnknownOutcomeAge);
        Assert.Null(first.OutcomeAtUtc);
        Assert.Equal(0, first.CompletionProofVersion);
        Assert.False(first.HasRecommendationUtilityProof);
        Assert.Null(first.Choice);
        Assert.Null(first.FittingOpportunity);
        Assert.Single(TrainingMath.FilterEffectiveExamples([first], Prediction, LearnedScoringStrategy.MinSampleWeight));
    }

    private static List<TrainingExample> Balanced(int count) => Enumerable.Range(0, count).Select(i => new TrainingExample
    {
        Features = new CandidateFeatures { GenreSimilarity = i % 2 == 0 ? 0.9 : 0.1 }, Label = i % 2 == 0 ? 0.9 : 0.1
    }).ToList();

    private static (List<TrainingExample> Fit, List<TrainingExample> Holdout) Split(List<TrainingExample> examples)
    {
        object?[] arguments = [examples, null, null];
        typeof(TrainingService).GetMethod("SplitHeldOut", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, arguments);
        return ((List<TrainingExample>)arguments[1]!, (List<TrainingExample>)arguments[2]!);
    }

    private static WatchedItemInfo Watch(Guid id, DateTime? time, IReadOnlyList<string> genres) => new()
    {
        ItemId = id, ItemType = "Movie", Genres = genres, LastPlayedDate = time, Played = true,
        PlayCount = 1, RuntimeTicks = TimeSpan.FromMinutes(100).Ticks
    };
}
