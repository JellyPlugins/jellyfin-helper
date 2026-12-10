using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine.Training;

/// <summary>Historical age features are fixed at prediction/watch time; only training weights decay later.</summary>
public sealed class HistoricalRecencyTests
{
    private static readonly DateTime Prediction = new(2026, 8, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Release = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Added = Prediction.AddDays(-7);

    private static TitleScoringMetadataSnapshot Numeric(Guid item, bool series = false) => new()
    {
        SourceItemId = item, IsSeries = series, AcquiredAtUtc = Added,
        PremiereDate = Release, DateCreated = Added, Year = 2026
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyRecommendation_UsesPredictionTimeWithoutInventingAnOtherUsersNegative(bool hasPremiere)
    {
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var item = Guid.NewGuid();
        var recommendation = new RecommendedItem { ItemId = item, ItemType = "Movie", Genres = ["Drama"], PremiereDate = hasPremiere ? Release : null, DateCreated = Added };
        var result = new RecommendationResult { UserId = owner, GeneratedAt = Prediction, Recommendations = [recommendation] };
        var ownerProfile = new UserWatchProfile { UserId = owner, WatchedItems = [new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(2) }] };
        var otherProfile = new UserWatchProfile { UserId = other };

        var built = TrainingDataBuilder.BuildExamples([result], [ownerProfile, otherProfile], TestContext.Current.CancellationToken);

        Assert.Equal(0, built.RandomNegativeCount);
        Assert.Single(built.Examples);
        var positive = Assert.Single(built.Examples, example => example.UserId == owner);
        Assert.True(positive.IsObserved);
        Assert.DoesNotContain(built.Examples, example => example.UserId == other);
        AssertRecency(positive, hasPremiere ? Release : Added, Added, Prediction);
    }

    [Fact]
    public void LegacyColdStartWithoutNumericMetadataMarksEveryNumericCoordinateUnknown()
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var recommendation = new RecommendedItem { ItemId = item, ItemType = "Movie", Genres = ["Drama"] };
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [recommendation] };
        var profile = new UserWatchProfile
        {
            UserId = user,
            WatchedItems = [new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(2), Genres = ["Drama"] }]
        };

        var example = Assert.Single(TrainingDataBuilder.BuildExamples([result], [profile], TestContext.Current.CancellationToken).Examples);

        Assert.False(example.Features.HasRatingMetadata);
        Assert.False(example.Features.HasRecencyMetadata);
        Assert.False(example.Features.HasLibraryAddedMetadata);
        Assert.False(example.Features.HasYearMetadata);
        Assert.Equal(.5, example.Features.CombinedCriticScore);
        Assert.Equal(.5, example.Features.RecencyScore);
        Assert.Equal(.5, example.Features.LibraryAddedRecency);
        Assert.Equal(.5, example.Features.YearProximityScore);
    }

    [Theory]
    [InlineData("premiere")]
    [InlineData("added")]
    [InlineData("both")]
    [InlineData("premiere-with-added")]
    public void LegacyColdStartTreatsDefaultDateSentinelsAsMissing(string state)
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var recommendation = new RecommendedItem { ItemId = item, ItemType = "Movie", Genres = ["Drama"] };
        if (state != "added") recommendation.PremiereDate = default(DateTime);
        if (state is "added" or "both") recommendation.DateCreated = default(DateTime);
        if (state == "premiere-with-added") recommendation.DateCreated = Added;
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [recommendation] };
        var profile = new UserWatchProfile
        {
            UserId = user,
            WatchedItems = [new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(2) }]
        };

        var features = Assert.Single(TrainingDataBuilder.BuildExamples([result], [profile], TestContext.Current.CancellationToken).Examples).Features;
        var hasAdded = state == "premiere-with-added";
        Assert.Equal(hasAdded, features.HasRecencyMetadata);
        Assert.Equal(hasAdded, features.HasLibraryAddedMetadata);
        var expected = hasAdded ? ContentScoring.ComputeRecencyScore(Added, Prediction) : .5;
        Assert.Equal(expected, features.RecencyScore);
        Assert.Equal(expected, features.LibraryAddedRecency);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(float.NaN, float.PositiveInfinity, false)]
    [InlineData(-1f, -1f, false)]
    [InlineData(0f, null, true)]
    [InlineData(null, 0f, true)]
    [InlineData(8f, 20f, true)]
    [InlineData(float.NaN, 20f, true)]
    public void ReconstructedRatingsPreserveKnownZeroAndImputeOnlyUnavailableNumericInputs(float? community, float? critic, bool known)
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var recommendation = new RecommendedItem { ItemId = item, ItemType = "Movie", CommunityRating = community, CriticRating = critic };
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [recommendation] };
        var profile = new UserWatchProfile
        {
            UserId = user,
            WatchedItems = [new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(2) }]
        };
        var features = Assert.Single(TrainingDataBuilder.BuildExamples([result], [profile], TestContext.Current.CancellationToken).Examples).Features;
        var observed = ContentScoring.ComputeCombinedCriticScore(community, critic);
        Assert.Equal(known, features.HasRatingMetadata);
        Assert.Equal(observed, features.CombinedCriticScore);
        var raw = features.ToVector();
        var means = Enumerable.Repeat(.73, CandidateFeatures.FeatureCount).ToArray();
        var model = features.ToModelVector(means);
        Assert.Equal(known ? observed : .73, model[(int)FeatureIndex.CombinedCriticScore]);
        Assert.Equal(.73, model[(int)FeatureIndex.RecencyScore]);
        Assert.Equal(.73, model[(int)FeatureIndex.LibraryAddedRecency]);
        Assert.Equal(.73, model[(int)FeatureIndex.YearProximityScore]);
        Assert.Equal(raw, features.ToVector());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EpochCreationSentinelsStayUnknownWithoutDiscardingAGenuinePremiereDate(bool premiere)
    {
        var recommendation = new RecommendedItem { DateCreated = DateTime.UnixEpoch, PremiereDate = premiere ? Release : null };
        var features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion };
        TrainingFeatureComputer.ApplyRecommendationNumericMetadata(features, recommendation, Prediction, 2026);
        Assert.False(features.HasLibraryAddedMetadata);
        Assert.Equal(premiere, features.HasRecencyMetadata);
        var means = Enumerable.Repeat(.73, CandidateFeatures.FeatureCount).ToArray();
        var model = features.ToModelVector(means);
        Assert.Equal(.73, model[(int)FeatureIndex.LibraryAddedRecency]);
        Assert.Equal(premiere ? ContentScoring.ComputeRecencyScore(Release, Prediction) : .73, model[(int)FeatureIndex.RecencyScore]);
    }

    [Fact]
    public void HistoricalChoiceProjectionPreservesAMissingCreationDateRatherThanInventingAnEpochObservation()
    {
        var method = typeof(TrainingDataBuilder).GetMethod("ProjectHistoricalChoice", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var row = new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true };
        var recommendation = Assert.IsType<RecommendedItem>(method.Invoke(null, [row, Prediction]));
        Assert.Null(recommendation.DateCreated);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EpisodeChoicesUseOnlyTheAcceptedParentsCreationDateIncludingUnknownDates(bool accepted, bool dated)
    {
        var parent = Guid.NewGuid();
        var numeric = Numeric(parent, series: true) with { AcquiredAtUtc = accepted ? Added : Prediction.AddTicks(1), DateCreated = dated ? Added : null, CommunityRating = 8 };
        var row = new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = parent, Played = true, DateCreated = Added.AddDays(1), Year = 2026, CommunityRating = 1, ScoringMetadata = numeric };
        var method = typeof(TrainingDataBuilder).GetMethod("ProjectHistoricalChoice", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var recommendation = Assert.IsType<RecommendedItem>(method.Invoke(null, [row, Prediction]));
        Assert.Equal(accepted && dated ? Added : (DateTime?)null, recommendation.DateCreated);
        var reconstructed = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion };
        var aggregated = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion };
        TrainingFeatureComputer.ApplyRecommendationNumericMetadata(reconstructed, recommendation, Prediction, 2026);
        TrainingFeatureComputer.ApplyNumericMetadata(aggregated, numeric, Prediction, 2026);
        Assert.Equal(aggregated.HasLibraryAddedMetadata, reconstructed.HasLibraryAddedMetadata);
        Assert.Equal(aggregated.LibraryAddedRecency, reconstructed.LibraryAddedRecency);
        Assert.Equal(aggregated.RecencyScore, reconstructed.RecencyScore);
        Assert.Equal(aggregated.HasRatingMetadata, reconstructed.HasRatingMetadata);
        Assert.Equal(aggregated.CombinedCriticScore, reconstructed.CombinedCriticScore);
        Assert.Equal(accepted ? 8 : (float?)null, recommendation.CommunityRating);
        Assert.Equal(1, row.CommunityRating);
        Assert.Equal(Added.AddDays(1), row.DateCreated);
    }

    [Fact]
    public void OrganicSeriesDuplicatesRetainTheirOwnPhysicalParentsWithoutInventingAnOfferedChoice()
    {
        var user = Guid.NewGuid();
        var selectedParent = Guid.NewGuid();
        var laterParent = Guid.NewGuid();
        var selectedEpisode = Guid.NewGuid();
        var alternative = Guid.NewGuid();
        var profile = new UserWatchProfile
        {
            UserId = user, WatchedItems =
            [
                new WatchedItemInfo { ItemId = selectedEpisode, ItemType = "Episode", SeriesId = selectedParent, SeriesTmdbId = 11, Played = true, LastPlayedDate = Prediction.AddDays(1), DateCreated = Added, ScoringMetadata = Numeric(selectedParent, true) },
                new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = laterParent, SeriesTmdbId = 11, Played = true, LastPlayedDate = Prediction.AddDays(2), DateCreated = Added, ScoringMetadata = Numeric(laterParent, true) }
            ]
        };
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new RecommendedItem { ItemId = alternative, ItemType = "Movie", ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion } }] };
        var examples = TrainingDataBuilder.BuildExamples([result], [profile], TestContext.Current.CancellationToken).Examples;
        Assert.DoesNotContain(examples, row => row.Choice is not null || row.FittingOpportunity is not null || row.IsContrastSample);
        var chosen = Assert.Single(examples, row => row.IsObserved && row.GeneratedAtUtc == Prediction.AddDays(1));
        Assert.Equal(TrainingExample.CreateLibraryObservationId(user, selectedParent), Assert.Single(chosen.ObservationAliases!));
        Assert.DoesNotContain(TrainingExample.CreateLibraryObservationId(user, laterParent), chosen.ObservationAliases!);
        var later = Assert.Single(examples, row => row.IsObserved && row.GeneratedAtUtc == Prediction.AddDays(2));
        Assert.Equal(TrainingExample.CreateLibraryObservationId(user, laterParent), Assert.Single(later.ObservationAliases!));
        Assert.Equal(chosen.ObservationId, later.ObservationId);
        Assert.All(new[] { chosen, later }, row => { Assert.True(row.HasUnknownOutcomeAge); Assert.Null(row.OutcomeAtUtc); Assert.False(row.HasRecommendationUtilityProof); });
    }

    [Theory]
    [InlineData("Movie", true)]
    [InlineData("Movie", false)]
    [InlineData("Series", true)]
    public void OrganicStandalone_UsesDatedWatchOrStableHistoricalFallback(string type, bool dated)
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = item, ItemType = type, Played = true, Year = 2026, DateCreated = Added, LastPlayedDate = dated ? Prediction : null, ScoringMetadata = Numeric(item, type == "Series") }] };
        var fallback = new RecommendationResult { UserId = user, GeneratedAt = Prediction };

        var built = TrainingDataBuilder.BuildExamples(dated ? [] : [fallback], [profile], TestContext.Current.CancellationToken);

        Assert.Equal(1, built.OrganicCount);
        var example = Assert.Single(built.Examples);
        if (dated)
        {
            AssertRecency(example, Release, Added, Prediction);
        }
        else
        {
            Assert.Equal(DateTime.UnixEpoch, example.GeneratedAtUtc);
            Assert.False(example.Features.HasRecencyMetadata);
            Assert.Equal(.5, example.Features.RecencyScore);
            Assert.True(example.IsObserved);
            Assert.True(example.HasUnknownOutcomeAge);
            Assert.Null(example.OutcomeAtUtc);
            Assert.Null(example.Choice);
            Assert.Null(example.FittingOpportunity);
            Assert.False(example.HasRecommendationUtilityProof);
            Assert.Single(TrainingMath.FilterEffectiveExamples([example], Prediction, LearnedScoringStrategy.MinSampleWeight));
        }
    }

    [Fact]
    public void OrganicEpisodes_UseLatestWatchAndEarliestLibraryAdditionWithoutCountingEveryEpisode()
    {
        var user = Guid.NewGuid();
        var series = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems =
        [
            new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = series, Played = true, Year = 2026, LastPlayedDate = Prediction.AddDays(-3), DateCreated = Added, ScoringMetadata = Numeric(series, true) },
            new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = series, Played = true, Year = 2026, LastPlayedDate = Prediction, DateCreated = Added.AddDays(1), ScoringMetadata = Numeric(series, true) }
        ] };

        var built = TrainingDataBuilder.BuildExamples([], [profile], TestContext.Current.CancellationToken);

        Assert.Equal(1, built.OrganicCount);
        var example = Assert.Single(built.Examples);
        Assert.True(example.Features.IsSeries);
        AssertRecency(example, Release, Added, Prediction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordedRecommendationAndContrast_RetainExactStoredAgeFeatures(bool contrast)
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var stored = new CandidateFeatures { RecencyScore = 0.123, LibraryAddedRecency = 0.456, HasGenreEvidence = false };
        var recommendation = new RecommendedItem { ItemId = item, ItemType = "Movie", PremiereDate = Release, DateCreated = Added, ScoringFeatures = stored };
        Guid chosen;
        do { chosen = Guid.NewGuid(); } while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = TrainingExample.CreateLibraryObservationId(user, chosen), HasStableObservationId = true }.IsPermanentHoldout);
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = contrast ? [new RecommendedItem { ItemId = chosen, ItemType = "Movie", DateCreated = Added, ScoringFeatures = new CandidateFeatures() }, recommendation] : [recommendation], TrainingContrasts = [] };
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = contrast ? chosen : item, ItemType = "Movie", Played = true, DateCreated = Added, LastPlayedDate = Prediction.AddDays(2) }] };

        var example = Assert.Single(TrainingDataBuilder.BuildExamples([result], [profile], Prediction.AddDays(3), TestContext.Current.CancellationToken).Examples,
            candidate => candidate.ObservationId == TrainingExample.CreateLibraryObservationId(user, item));

        Assert.Equal(stored.ToVector(), example.Features.ToVector());
        Assert.False(example.Features.HasGenreEvidence);
        Assert.NotSame(stored, example.Features);
        Assert.Equal(Prediction, example.GeneratedAtUtc);
        Assert.Equal(contrast, example.IsContrastSample);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DiscoveryFeedback_UsesShownTimeUnlessConfirmedCurrentPredictionInputsAlreadyExist(bool recorded)
    {
        var user = Guid.NewGuid();
        var interaction = Prediction.AddDays(30);
        var stored = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, IsExternalCandidate = true, RecencyScore = 0.123, LibraryAddedRecency = 0.456 };
        var entry = new DiscoveryFeedbackEntry { TmdbId = 123, MediaType = "movie", Year = 2026, Popularity = 50, ShownAtUtc = Prediction, RequestedAtUtc = interaction, PredictionEvidenceAtUtc = recorded ? Prediction : null, ScoringFeatures = recorded ? stored : null };

        var built = DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([new DiscoveryFeedbackResult { UserId = user, Entries = [entry] }], new Dictionary<Guid, UserWatchProfile>(), null, null, TestContext.Current.CancellationToken);

        var example = Assert.Single(built.Examples);
        Assert.Equal(interaction, example.GeneratedAtUtc); // Example weight follows the outcome; the feature does not.
        Assert.Equal(recorded ? stored.RecencyScore : .5, example.Features.RecencyScore);
        if (!recorded) Assert.False(example.Features.HasRecencyMetadata);
        Assert.Equal(recorded ? stored.LibraryAddedRecency : 0.5, example.Features.LibraryAddedRecency);
        if (recorded)
        {
            Assert.Equal(stored.ToVector(), example.Features.ToVector());
            Assert.NotSame(stored, example.Features);
        }
    }

    [Theory]
    [InlineData("tv")]
    [InlineData("TV")]
    [InlineData(" TV ")]
    public void LegacyTvTypeEngagementSuppressesPassiveShownSamplesInsteadOfTreatingTheEpisodeAsAMovie(string type)
    {
        var user = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var entry = new DiscoveryFeedbackEntry { TmdbId = 700, MediaType = "tv", ShownAtUtc = now.AddDays(-40), ImpressionAtUtc = now.AddDays(-30), Genres = ["Drama"], ScoringFeatures = new CandidateFeatures { IsExternalCandidate = true, IsSeries = true, HasGenreEvidence = true, GenreSimilarity = .8 } };
        // A dormant legacy row can predate setter normalization; physical TV
        // engagement must still match its typed title rather than an episode ID.
        typeof(DiscoveryFeedbackEntry).GetField("_mediaType", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(entry, type);
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = Guid.NewGuid(), SeriesTmdbId = 700, TmdbId = 9000, Played = true, LastPlayedDate = now.AddDays(-20) }] };
        var examples = DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([new() { UserId = user, Entries = [entry] }], new Dictionary<Guid, UserWatchProfile> { [user] = profile }, null, null, TestContext.Current.CancellationToken);
        Assert.Empty(examples.Examples);
        var control = DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([new() { UserId = user, Entries = [entry] }], new Dictionary<Guid, UserWatchProfile>(), null, null, TestContext.Current.CancellationToken);
        Assert.NotEmpty(control.Examples);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void WriterSemanticsHistoricalFeaturesUsePredictionNotFittingClock(int earlierRows)
    {
        var user = Guid.NewGuid();
        var target = Guid.NewGuid();
        var rows = Enumerable.Range(1, earlierRows).Select(i => new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(-i), Genres = ["Drama"], WriterNames = ["Writer A"], IsFavorite = true, UserRating = 9 }).ToList();
        rows.Add(new() { ItemId = target, ItemType = "Movie", Played = true, LastPlayedDate = Prediction, Genres = ["Drama"], WriterNames = ["Writer A"] });
        foreach (var row in rows)
        {
            // This fixture explicitly observed these credits at the historical
            // boundary; undated current credits must not repair an older sample.
            row.Credits = new CreditMetadataSnapshot
            {
                SourceItemId = row.ItemId,
                Crew = new CreditField { Complete = true, AcquiredAtUtc = row.LastPlayedDate, People = [new() { Name = "Writer A", Kind = Jellyfin.Data.Enums.PersonKind.Writer }] }
            };
        }
        var profile = new UserWatchProfile { UserId = user, WatchedItems = new System.Collections.ObjectModel.Collection<WatchedItemInfo>(rows) };
        var expectedWeight = Enumerable.Range(1, earlierRows).Sum(i => Math.Exp(-Math.Log(2) / 180 * i));
        var expected = SimilarityComputer.ComputeWriterAffinity(["Writer A"], new Dictionary<string, double> { ["Writer A"] = expectedWeight });
        var key = TrainingExample.CreateLibraryObservationId(user, target);
        foreach (var fitting in new[] { Prediction.AddDays(2), Prediction.AddDays(182) })
        {
            var example = Assert.Single(TrainingDataBuilder.BuildExamples([], [profile], fitting, TestContext.Current.CancellationToken).Examples, value => value.ObservationId == key);
            Assert.Equal(Prediction, example.GeneratedAtUtc);
            Assert.Equal(expected, example.Features.WriterAffinity, 10);
            Assert.Equal(41, example.Features.ToVector().Length);
        }
        Assert.All(rows.Take(earlierRows), row => Assert.True(row.IsFavorite));
    }

    [Fact]
    public void WriterSemanticsDirectWeightsUseOneProvidedUtcClockAndRecordedVectorsStayImmutable()
    {
        var user = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(-1).ToLocalTime(), WriterNames = ["Writer A"] }] };
        var initial = PreferenceBuilder.BuildWriterPreferenceWeights(profile, Prediction)["Writer A"];
        var later = PreferenceBuilder.BuildWriterPreferenceWeights(profile, Prediction.AddDays(180))["Writer A"];
        Assert.Equal(Math.Exp(-Math.Log(2) / 180), initial, 10);
        Assert.Equal(initial * .5, later, 10);
        var item = Guid.NewGuid();
        var stored = new CandidateFeatures { WriterAffinity = .72, DayOfWeekAffinity = .31, HourOfDayAffinity = .41, CombinedCriticScore = .123, PopularityScore = .456 };
        var raw = stored.ToVector();
        var result = new RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new() { ItemId = item, ItemType = "Movie", ScoringFeatures = stored }] };
        profile.WatchedItems.Add(new() { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(1) });
        foreach (var fitting in new[] { Prediction.AddDays(2), Prediction.AddDays(182) })
        {
            var example = Assert.Single(TrainingDataBuilder.BuildExamples([result], [profile], fitting, TestContext.Current.CancellationToken).Examples, value => value.ObservationId == TrainingExample.CreateLibraryObservationId(user, item));
            Assert.Equal(raw, example.Features.ToVector());
            Assert.Equal(Prediction, example.GeneratedAtUtc);
        }
        Assert.Equal(raw, stored.ToVector());
    }

    private static void AssertRecency(TrainingExample example, DateTime release, DateTime added, DateTime reference)
    {
        Assert.Equal(reference, example.GeneratedAtUtc);
        Assert.Equal(ContentScoring.ComputeRecencyScore(release, reference), example.Features.RecencyScore);
        Assert.Equal(ContentScoring.ComputeRecencyScore(added, reference), example.Features.LibraryAddedRecency);
        // A fixed positive control catches the old wall-clock implementation, even in a later pipeline run.
        Assert.NotEqual(ContentScoring.ComputeRecencyScore(release, reference.AddDays(90)), example.Features.RecencyScore);
        Assert.True(example.ComputeEffectiveWeight(reference.AddDays(90)) < example.ComputeEffectiveWeight(reference));
    }
}
