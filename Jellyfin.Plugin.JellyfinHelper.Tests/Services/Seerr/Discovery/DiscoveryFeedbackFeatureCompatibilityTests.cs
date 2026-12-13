using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;

/// <summary>Legacy actions get newly derived training inputs, never relabeled prediction snapshots or renewed outcomes.</summary>
public sealed class DiscoveryFeedbackFeatureCompatibilityTests
{
    private static readonly DateTime Prediction = new(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid User = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void LegacyConfirmedDismissalsAndRequestsAreRebuiltFromOriginalEvidenceNotRelabeled(int version, bool requested)
    {
        var entry = Entry(version, requested);
        var profile = Profile();
        var savedEntry = JsonSerializer.Serialize(entry);
        var savedProfile = JsonSerializer.Serialize(profile);
        var originalFeatures = Assert.IsType<CandidateFeatures>(entry.ScoringFeatures);
        var originalVector = originalFeatures.ToVector();
        var means = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var example = Build(entry, profile, means);

        Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, example.Features.FeatureDerivationVersion);
        Assert.True(example.Features.IsExternalCandidate);
        Assert.NotSame(originalFeatures, example.Features);
        Assert.Equal(TrainingExample.CreateProviderObservationId(User, entry.TmdbId, entry.MediaType), example.ObservationId);
        Assert.True(example.HasStableObservationId);
        Assert.True(example.IsObserved);
        Assert.False(example.IsPassiveSample);
        Assert.False(example.IsContrastSample);
        Assert.Null(example.Choice);
        Assert.Equal(requested ? EngineConstants.DiscoveryRequestedLabel : EngineConstants.DiscoveryDismissedLabel, example.Label);
        Assert.Equal(Prediction.AddDays(1), example.GeneratedAtUtc);
        Assert.Equal(EngineConstants.DiscoveryFeedbackSampleWeight, example.SampleWeight);

        var withoutCapture = Assert.IsType<DiscoveryFeedbackEntry>(JsonSerializer.Deserialize<DiscoveryFeedbackEntry>(savedEntry));
        withoutCapture.ScoringFeatures = null;
        Assert.Equal(JsonSerializer.Serialize(Build(withoutCapture, profile).Features), JsonSerializer.Serialize(example.Features));
        Assert.True(example.Features.HasGenreEvidence);
        Assert.True(example.Features.GenreSimilarity > .7);
        Assert.Equal(.8, example.Features.CombinedCriticScore, 6);
        Assert.Equal(.5, example.Features.PopularityScore);
        Assert.True(example.Features.HasRatingMetadata);
        Assert.True(example.Features.HasPopularityMetadata);
        Assert.False(example.Features.HasRecencyMetadata);
        Assert.False(example.Features.HasLibraryAddedMetadata);
        Assert.Equal(.5, example.Features.RecencyScore);
        Assert.True(example.Features.IsWeekend);
        Assert.Null(example.Features.HasContentMetadata);
        Assert.Null(example.Features.ContentFitAffinity);
        Assert.Null(example.Features.ContentFitSupport);
        Assert.Null(example.Features.AudienceMismatch);
        Assert.Same(example, Assert.Single(FeatureDerivationContract.SelectCohort([example], CandidateFeatures.CurrentFeatureDerivationVersion)));
        Assert.Equal(version, originalFeatures.FeatureDerivationVersion);
        Assert.Equal(originalVector, originalFeatures.ToVector());
        Assert.Equal(savedEntry, JsonSerializer.Serialize(entry));
        Assert.Equal(savedProfile, JsonSerializer.Serialize(profile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyMissingMetadataAndObservedZerosKeepDistinctAvailabilityAndModelOwnedImputation(bool observed)
    {
        var entry = Entry(0, requested: false);
        entry.TmdbRating = 0;
        entry.Popularity = 0;
        entry.HasRatingMetadata = observed ? true : null;
        entry.HasPopularityMetadata = observed ? true : null;
        entry.KnownPeople = observed ? [] : null;
        var original = JsonSerializer.Serialize(entry);
        var lowMeans = Enumerable.Repeat(.2, CandidateFeatures.FeatureCount).ToArray();
        var highMeans = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var example = Build(entry, Profile(), lowMeans);
        var features = example.Features;
        Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, features.FeatureDerivationVersion);
        Assert.Equal(observed, features.HasRatingMetadata);
        Assert.Equal(observed, features.HasPopularityMetadata);
        Assert.Equal(observed, features.HasPeopleMetadata);
        Assert.Equal(observed, features.IsExternalFeatureKnown(FeatureIndex.CombinedCriticScore));
        Assert.Equal(observed, features.IsExternalFeatureKnown(FeatureIndex.PopularityScore));
        Assert.Equal(observed, features.IsExternalFeatureKnown(FeatureIndex.PeopleSimilarity));
        Assert.Equal(EngineConstants.DiscoveryFeedbackSampleWeight * (observed ? 1 : .5), example.SampleWeight);
        Assert.Equal(JsonSerializer.Serialize(features), JsonSerializer.Serialize(Build(entry, Profile(), highMeans).Features));
        var raw = features.ToVector();
        var low = features.ToModelVector(lowMeans);
        var high = features.ToModelVector(highMeans);
        foreach (var index in new[] { FeatureIndex.CombinedCriticScore, FeatureIndex.PopularityScore, FeatureIndex.PeopleSimilarity })
        {
            Assert.Equal(observed ? 0 : .2, low[(int)index]);
            Assert.Equal(observed ? 0 : .8, high[(int)index]);
        }

        Assert.Equal(.2, low[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(.8, high[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(raw, features.ToVector());
        Assert.Equal(original, JsonSerializer.Serialize(entry));
    }

    [Theory]
    [InlineData(CandidateFeatures.CurrentFeatureDerivationVersion)]
    [InlineData(-1)]
    [InlineData(CandidateFeatures.CurrentFeatureDerivationVersion + 1)]
    public void CurrentAndUnsupportedConfirmedCapturesKeepTheirExactInputsAndOriginalDerivation(int version)
    {
        var entry = Entry(version, requested: true);
        var captured = Assert.IsType<CandidateFeatures>(entry.ScoringFeatures);
        captured.ContentFitAffinity = .83;
        captured.ContentFitSupport = .72;
        captured.HasContentMetadata = true;
        captured.AudienceMismatch = .16;
        var original = JsonSerializer.Serialize(entry);
        var example = Build(entry, Profile(), Enumerable.Repeat(.2, CandidateFeatures.FeatureCount).ToArray());
        Assert.NotSame(captured, example.Features);
        Assert.Equal(JsonSerializer.Serialize(captured), JsonSerializer.Serialize(example.Features));
        Assert.Equal(version, example.Features.FeatureDerivationVersion);
        Assert.Equal(version == CandidateFeatures.CurrentFeatureDerivationVersion,
            FeatureDerivationContract.SelectCohort([example], CandidateFeatures.CurrentFeatureDerivationVersion).Length == 1);
        Assert.Equal(original, JsonSerializer.Serialize(entry));
        example.Features.GenreSimilarity = 0;
        Assert.Equal(.13, captured.GenreSimilarity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RebuiltLegacyActionsCannotBorrowLaterOrUndatedHistoryOrRenewTheirOutcomeAge(bool undatedOutcome)
    {
        var entry = Entry(0, requested: true);
        entry.Genres = ["Comedy"];
        entry.RequestedAtUtc = undatedOutcome ? DateTime.UnixEpoch : Prediction.AddDays(1);
        entry.ImpressionAtUtc = DateTime.UtcNow.AddHours(-1);
        var profile = Profile();
        profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Genres = ["Comedy"], Played = true });
        profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Genres = ["Comedy"], Played = true, LastPlayedDate = Prediction.AddDays(2) });
        var example = Build(entry, profile);
        Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, example.Features.FeatureDerivationVersion);
        Assert.True(example.Features.HasGenreEvidence);
        Assert.Equal(0, example.Features.GenreSimilarity);
        Assert.False(example.Features.HasUserInteraction);
        Assert.Equal(.5, example.Features.UserRatingScore);
        Assert.Equal(.5, example.Features.CompletionRatio);
        Assert.Equal(entry.RequestedAtUtc, example.GeneratedAtUtc);
        var reference = Prediction.AddDays(91);
        Assert.Equal(undatedOutcome ? 0 : .3, example.ComputeEffectiveWeight(reference), 12);
        Assert.Equal(!undatedOutcome, TrainingMath.FilterEffectiveExamples([example], reference, LearnedScoringStrategy.MinSampleWeight).Any());
        Assert.Equal(Prediction, entry.ShownAtUtc);
        Assert.Equal(0, Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).FeatureDerivationVersion);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(null)]
    public void RebuiltLegacyCreditInputsUseTheirOriginalFieldDatesNotTheLaterConfirmation(int? acquiredDays)
    {
        var entry = Entry(0, requested: true);
        var profile = Profile();
        var person = new PersonCredit { Name = "Synthetic actor", Kind = Jellyfin.Data.Enums.PersonKind.Actor, Identities = [new("tmdb", "70")] };
        var historical = new CreditMetadataSnapshot
        {
            Cast = new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-2), People = [person] },
            Crew = new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-2), People = [] }
        };
        var watched = Assert.Single(profile.WatchedItems);
        watched.Credits = historical with { SourceItemId = watched.ItemId };
        var captured = historical with
        {
            TmdbId = entry.TmdbId, MediaType = entry.MediaType,
            Cast = historical.Cast with { AcquiredAtUtc = acquiredDays.HasValue ? Prediction.AddDays(acquiredDays.Value) : null }
        };
        Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).Credits = captured;
        entry.KnownPeople = null;
        entry.PredictionEvidenceAtUtc = Prediction.AddDays(2);
        var original = JsonSerializer.Serialize(entry);
        var example = Build(entry, profile);
        var credits = Assert.IsType<CreditMetadataSnapshot>(example.Features.Credits);
        Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, example.Features.FeatureDerivationVersion);
        Assert.Equal(acquiredDays == -1, example.Features.HasPeopleMetadata);
        if (acquiredDays == -1)
        {
            Assert.Equal(Prediction.AddDays(-1), Assert.IsType<CreditField>(credits.Cast).AcquiredAtUtc);
            Assert.True(example.Features.PeopleSimilarity > 0);
        }
        else
        {
            Assert.Null(credits.Cast);
            Assert.Equal(0, example.Features.PeopleSimilarity);
        }

        Assert.Same(captured, Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).Credits);
        Assert.Equal(original, JsonSerializer.Serialize(entry));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public void LegacyRebuildPreservesObservedNamesWhenTypedCastIsFutureOrUndated(int? acquiredDays, bool observedEmpty)
    {
        var entry = Entry(0, requested: true);
        entry.KnownPeople = observedEmpty ? [] : ["Synthetic actor"];
        var profile = PeopleProfile();
        var credits = new CreditMetadataSnapshot
        {
            TmdbId = entry.TmdbId, MediaType = entry.MediaType,
            Cast = new() { Complete = true, AcquiredAtUtc = acquiredDays.HasValue ? Prediction.AddDays(acquiredDays.Value) : null, People = [new() { Name = "Later actor", Kind = Jellyfin.Data.Enums.PersonKind.Actor, Identities = [new("tmdb", "99")] }] },
            Crew = new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-1), People = [] }
        };
        Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).Credits = credits;
        var originalEntry = JsonSerializer.Serialize(entry);
        var originalProfile = JsonSerializer.Serialize(profile);
        var means = Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray();
        var example = Build(entry, profile, means);
        var features = example.Features;
        var projected = Assert.IsType<CreditMetadataSnapshot>(features.Credits);
        var expected = observedEmpty ? 0 : 1;
        Assert.Null(projected.Cast);
        Assert.True(features.HasPeopleMetadata);
        Assert.True(features.IsExternalFeatureKnown(FeatureIndex.PeopleSimilarity));
        Assert.Equal(expected, features.PeopleSimilarity);
        Assert.Equal(expected, features.ToModelVector(means)[(int)FeatureIndex.PeopleSimilarity]);
        Assert.Equal(observedEmpty ? 0 : .37, features.ToModelVector(means)[(int)FeatureIndex.PeopleGenreInteraction]);
        Assert.Equal(observedEmpty, features.HasPersonGenreMetadata);
        Assert.Equal(Prediction.AddDays(1), example.GeneratedAtUtc);
        Assert.Equal(EngineConstants.DiscoveryRequestedLabel, example.Label);
        Assert.Equal(originalEntry, JsonSerializer.Serialize(entry));
        Assert.Equal(originalProfile, JsonSerializer.Serialize(profile));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void LegacyNamesCannotOverrideAvailableTypedCastOrAConfirmedDirectorMatch(bool castAvailable, bool matchingDirector)
    {
        var entry = Entry(0, requested: true);
        entry.KnownPeople = matchingDirector ? [] : ["Synthetic actor"];
        Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).Credits = new CreditMetadataSnapshot
        {
            TmdbId = entry.TmdbId, MediaType = entry.MediaType,
            Cast = castAvailable ? new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-1), People = [new() { Name = "Synthetic actor", Kind = Jellyfin.Data.Enums.PersonKind.Actor, Identities = [new("tmdb", "99")] }] } : null,
            Crew = new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-1), People = [new() { Name = "Synthetic actor", Kind = Jellyfin.Data.Enums.PersonKind.Director, Identities = [new("tmdb", matchingDirector ? "70" : "99")] }] }
        };
        var example = Build(entry, PeopleProfile());
        var expected = castAvailable ? 0d : 1d;
        if (matchingDirector) expected = (Math.Exp(-Math.Log(2) / EngineConstants.GenreDecayHalfLifeDays) + Math.Exp(-2 * Math.Log(2) / EngineConstants.GenreDecayHalfLifeDays)) / EngineConstants.WeightedPeopleSimilarityMinDenominator;
        Assert.Equal(expected, example.Features.PeopleSimilarity);
        Assert.True(example.Features.HasPeopleMetadata);
        Assert.True(example.Features.IsExternalFeatureKnown(FeatureIndex.PeopleSimilarity));
        Assert.Equal(0, Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).FeatureDerivationVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(18000)]
    public void ObservedEmptyNamesCannotEraseEvenVerySmallPositiveDirectorContextInTrainingOrServing(int playbackAgeDays)
    {
        var entry = Entry(0, requested: true);
        var profile = PeopleProfile();
        profile.CreditMetadataCutoffUtc = Prediction;
        var credits = new CreditMetadataSnapshot
        {
            TmdbId = entry.TmdbId, MediaType = entry.MediaType,
            Cast = new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-3), People = [] },
            Crew = new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-3), People = [new() { Name = "Director", Kind = Jellyfin.Data.Enums.PersonKind.Director, Identities = [new("tmdb", "70")] }] }
        };
        var index = 0;
        foreach (var row in profile.WatchedItems)
        {
            row.LastPlayedDate = Prediction.AddDays(-playbackAgeDays - ++index);
            row.Credits = credits with { SourceItemId = row.ItemId, TmdbId = 0 };
        }

        Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).Credits = credits;
        var historical = Build(entry, profile).Features;
        var genres = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var serving = ExternalCandidateFeatureBuilder.Build(new TmdbDiscoverItem { Id = entry.TmdbId, MediaType = entry.MediaType, GenreIds = [28], KnownPeople = [], Credits = credits },
            genres, [], 2015, PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile), profile);
        Assert.True(historical.PeopleSimilarity > 0);
        Assert.True(historical.PersonGenreAffinity > 0);
        Assert.True(historical.HasPersonGenreMetadata);
        Assert.Equal(historical.PeopleSimilarity, serving.PeopleSimilarity);
        Assert.Equal(historical.PersonGenreAffinity, serving.PersonGenreAffinity);
        if (playbackAgeDays > 0) Assert.True(historical.PersonGenreAffinity < 1e-20);
        Assert.Equal(0, Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).FeatureDerivationVersion);
    }

    [Theory]
    [InlineData(-1, false, false)]
    [InlineData(-1, true, false)]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(-1, false, true)]
    public void RebuiltLegacyKeywordsRetainOnlyTheOriginalTitleEvidenceAvailableWhenShown(int acquiredDays, bool empty, bool wrongTitle)
    {
        var entry = Entry(2, requested: true);
        var profile = Profile();
        Assert.Single(profile.WatchedItems).Tags = ["pirate", "friendship"];
        entry.TitleMetadata = new TitleMetadataSnapshot
        {
            TmdbId = wrongTitle ? entry.TmdbId + 1 : entry.TmdbId, MediaType = entry.MediaType,
            FetchedAtUtc = Prediction.AddDays(-2), Keywords = empty ? [] : ["PIRATE", "friendship"],
            FieldFetchedAtUtc = System.Collections.Immutable.ImmutableDictionary<string, DateTime>.Empty
                .Add(nameof(TitleMetadataSnapshot.Keywords), Prediction.AddDays(acquiredDays))
        };
        Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).TagSimilarity = 1;
        var original = JsonSerializer.Serialize(entry);
        var originalProfile = JsonSerializer.Serialize(profile);
        var frames = new[] { TagFrame(User, Assert.Single(profile.WatchedItems).ItemId, Prediction.AddDays(-2), ["pirate", "friendship"]) };
        var originalFrames = JsonSerializer.Serialize(frames);
        var means = Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray();
        var withoutFrames = Build(entry, profile, means);
        var example = BuildThroughProducer(entry, profile, frames, means);
        var raw = example.Features.ToVector();
        var known = acquiredDays < 0 && !wrongTitle;
        var expected = .37;
        if (known) expected = empty ? 0 : 1;
        Assert.Equal(known, example.Features.IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        Assert.Equal(expected, example.Features.ToModelVector(means)[(int)FeatureIndex.TagSimilarity]);
        Assert.Equal(raw, example.Features.ToVector());
        Assert.Equal(withoutFrames.Label, example.Label);
        Assert.Equal(withoutFrames.SampleWeight, example.SampleWeight);
        Assert.Equal(withoutFrames.ObservationId, example.ObservationId);
        AssertSameNonTagVector(withoutFrames.Features.ToVector(), raw);
        Assert.Equal(original, JsonSerializer.Serialize(entry));
        Assert.Equal(originalProfile, JsonSerializer.Serialize(profile));
        Assert.Equal(originalFrames, JsonSerializer.Serialize(frames));
        Assert.Equal(2, Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).FeatureDerivationVersion);
        Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, example.Features.FeatureDerivationVersion);
        Assert.Equal(CandidateFeatures.FeatureCount, example.Features.ToVector().Length);
        Assert.Equal(Prediction, example.PredictionAtUtc);
        Assert.Equal(Prediction.AddDays(1), example.GeneratedAtUtc);
    }

    [Theory]
    [InlineData("missing", 0, false)]
    [InlineData("undated", 0, false)]
    [InlineData("future", 0, false)]
    [InlineData("wrong-user", 0, false)]
    [InlineData("wrong-item", 0, false)]
    [InlineData("empty", 0, false)]
    [InlineData("latest-empty", 0, false)]
    [InlineData("latest-qualified", 1, false)]
    [InlineData("latest-qualified", 1, true)]
    [InlineData("exact-boundary", 1, false)]
    [InlineData("playback-at-boundary", 0, false)]
    [InlineData("future-playback", 0, false)]
    [InlineData("invalid-epoch", 0, false)]
    [InlineData("invalid-time", 0, false)]
    [InlineData("keyword-at-boundary", 1, false)]
    [InlineData("candidate-wrong-type", .37, false)]
    [InlineData("after-action-only", 0, false)]
    [InlineData("valid-before", 1, false)]
    public void LegacyKeywordMatchUsesOnlyOriginalOwnedTagFramesThroughTheRealProducer(string evidence, double expected, bool reverse)
    {
        var entry = Entry(2, requested: true);
        entry.TitleMetadata = new TitleMetadataSnapshot
        {
            TmdbId = entry.TmdbId, MediaType = evidence == "candidate-wrong-type" ? "tv" : entry.MediaType,
            FetchedAtUtc = Prediction.AddDays(-3), Keywords = ["PIRATE", "friendship"],
            FieldFetchedAtUtc = System.Collections.Immutable.ImmutableDictionary<string, DateTime>.Empty
                .Add(nameof(TitleMetadataSnapshot.Keywords), evidence == "keyword-at-boundary" ? Prediction : Prediction.AddDays(-1))
        };
        Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).TagSimilarity = 1;
        var profile = Profile();
        var watched = Assert.Single(profile.WatchedItems);
        watched.Tags = ["pirate", "friendship"];
        if (evidence == "playback-at-boundary") watched.LastPlayedDate = Prediction;
        if (evidence == "future-playback") watched.LastPlayedDate = Prediction.AddDays(1);
        var frames = TagFrames(evidence, watched.ItemId);
        if (reverse) Array.Reverse(frames);
        if (evidence is "valid-before" or "exact-boundary" or "keyword-at-boundary" or "latest-qualified")
        {
            watched.Tags = ["later unrelated edit"];
        }
        var original = JsonSerializer.Serialize(entry);
        var originalProfile = JsonSerializer.Serialize(profile);
        var originalFrames = JsonSerializer.Serialize(frames);
        var means = Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray();
        var withoutFrames = Build(entry, profile, means);
        var example = BuildThroughProducer(entry, profile, frames, means);
        var raw = example.Features.ToVector();

        Assert.Equal(evidence != "candidate-wrong-type", example.Features.IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        Assert.Equal(expected, example.Features.ToModelVector(means)[(int)FeatureIndex.TagSimilarity]);
        Assert.Equal(raw, example.Features.ToVector());
        Assert.Equal(withoutFrames.Label, example.Label);
        Assert.Equal(withoutFrames.SampleWeight, example.SampleWeight);
        Assert.Equal(withoutFrames.ObservationId, example.ObservationId);
        AssertSameNonTagVector(withoutFrames.Features.ToVector(), raw);
        Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, example.Features.FeatureDerivationVersion);
        Assert.Equal(CandidateFeatures.FeatureCount, example.Features.ToVector().Length);
        Assert.Equal(EngineConstants.DiscoveryRequestedLabel, example.Label);
        Assert.Equal(Prediction, example.PredictionAtUtc);
        Assert.Equal(Prediction.AddDays(1), example.OutcomeAtUtc);
        Assert.Equal(Prediction.AddDays(1), example.GeneratedAtUtc);
        Assert.Equal(original, JsonSerializer.Serialize(entry));
        Assert.Equal(originalProfile, JsonSerializer.Serialize(profile));
        Assert.Equal(originalFrames, JsonSerializer.Serialize(frames));
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void SharedOriginalTagSelectorRejectsUnqualifiedFrameTimeRatherThanNormalizingIt(DateTimeKind kind)
    {
        var item = Guid.NewGuid();
        var frames = new Dictionary<Guid, (Guid ItemId, DateTime CapturedAtUtc, IReadOnlyList<string> Tags)[]>
        {
            [User] = [(item, DateTime.SpecifyKind(Prediction.AddDays(-1), kind), new[] { "pirate" })]
        };
        Assert.Empty(TrainingHistory.OriginalTagCaptures(frames, User, Prediction));
        Assert.Equal(kind, Assert.Single(frames[User]).CapturedAtUtc.Kind);
    }

    [Theory]
    [InlineData("matching")]
    [InlineData("different")]
    [InlineData("missing-history")]
    [InlineData("no-profile")]
    [InlineData("network")]
    public void LegacyProducerReconstructionUsesQualifiedHistoricalEvidenceAndPreservesTheOriginalAction(string evidence)
    {
        var entry = Entry(0, requested: true);
        var profile = Profile();
        var watched = Assert.Single(profile.WatchedItems);
        watched.TmdbId = 600;
        watched.TitleMetadata = new TitleMetadataSnapshot
        {
            TmdbId = 600, FetchedAtUtc = Prediction.AddDays(-3),
            ProductionCompanies = [new("tmdb", ProducerEvidence.CompanyKind, 1, "Observed company")]
        };
        if (evidence == "missing-history") watched.TitleMetadata = null;
        entry.TitleMetadata = new TitleMetadataSnapshot
        {
            TmdbId = entry.TmdbId, MediaType = entry.MediaType, FetchedAtUtc = Prediction.AddDays(-2), Keywords = ["space pirates"],
            ProductionCompanies = [new("tmdb", evidence == "network" ? ProducerEvidence.NetworkKind : ProducerEvidence.CompanyKind, evidence == "different" ? 2 : 1, "Translated company label")]
        };
        var originalEntry = JsonSerializer.Serialize(entry);
        var originalProfile = JsonSerializer.Serialize(profile);
        var profiles = evidence == "no-profile" ? new Dictionary<Guid, UserWatchProfile>() : new Dictionary<Guid, UserWatchProfile> { [User] = profile };
        var means = Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray();
        var example = Assert.Single(DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples(
            [new DiscoveryFeedbackResult { UserId = User, Entries = [entry] }], profiles, null, means, TestContext.Current.CancellationToken).Examples);
        var unknown = evidence is "missing-history" or "network";
        Assert.Equal(!unknown, example.Features.HasProducerMetadata);
        Assert.Equal(!unknown, example.Features.IsExternalFeatureKnown(FeatureIndex.StudioMatch));
        if (evidence == "matching") Assert.InRange(example.Features.ProducerAffinity!.Value, .1, .5);
        else Assert.Equal(unknown ? .37 : 0, example.Features.ToModelVector(means)[(int)FeatureIndex.StudioMatch]);
        Assert.Equal(TrainingExample.CreateProviderObservationId(User, entry.TmdbId, entry.MediaType), example.ObservationId);
        Assert.Equal(Prediction.AddDays(1), example.GeneratedAtUtc);
        Assert.Equal(originalEntry, JsonSerializer.Serialize(entry));
        Assert.Equal(originalProfile, JsonSerializer.Serialize(profile));
    }

    [Theory]
    [InlineData("wrong-type")]
    [InlineData("wrong-id")]
    [InlineData("future")]
    public void LegacyContextCannotUseKeywordsOrCompaniesFromAFutureOrDifferentTitle(string evidence)
    {
        var entry = Entry(0, requested: true);
        entry.TitleMetadata = new TitleMetadataSnapshot
        {
            TmdbId = evidence == "wrong-id" ? 999 : entry.TmdbId,
            MediaType = evidence == "wrong-type" ? "tv" : entry.MediaType,
            FetchedAtUtc = evidence == "future" ? Prediction.AddDays(1) : Prediction.AddDays(-1),
            Keywords = ["space pirates"], ProductionCompanies = [new("tmdb", ProducerEvidence.CompanyKind, 1, "Observed company")]
        };
        var features = Build(entry, Profile(), Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray()).Features;
        Assert.False(features.HasProducerMetadata);
        Assert.False(features.IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        Assert.Equal(.37, features.ToModelVector(Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray())[(int)FeatureIndex.StudioMatch]);
    }

    private static UserWatchProfile PeopleProfile()
    {
        var profile = Profile();
        profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Genres = ["Action"], Played = true, LastPlayedDate = Prediction.AddDays(-2) });
        foreach (var row in profile.WatchedItems)
        {
            row.Credits = new CreditMetadataSnapshot
            {
                SourceItemId = row.ItemId,
                Cast = new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-3), People = [new() { Name = "Synthetic actor", Kind = Jellyfin.Data.Enums.PersonKind.Actor, Identities = [new("tmdb", "70")] }] },
                Crew = new() { Complete = true, AcquiredAtUtc = Prediction.AddDays(-3), People = [] }
            };
        }

        return profile;
    }

    private static DiscoveryFeedbackEntry Entry(int version, bool requested) => new()
    {
        TmdbId = 700, MediaType = "movie", Title = "Synthetic discovery evidence", Year = 2015,
        Genres = ["Action"], TmdbRating = 8, Popularity = 100, KnownPeople = [],
        ShownAtUtc = Prediction, ImpressionAtUtc = Prediction.AddMinutes(1), PredictionEvidenceAtUtc = Prediction.AddMinutes(1),
        RequestedAtUtc = requested ? Prediction.AddDays(1) : null,
        DismissedAtUtc = requested ? null : Prediction.AddDays(1),
        ScoringFeatures = new CandidateFeatures
        {
            FeatureDerivationVersion = version, GenreSimilarity = .13, IsExternalCandidate = false,
            CollaborativeScore = .97, CombinedCriticScore = .21, PopularityScore = .91, RecencyScore = .99,
            HasRatingMetadata = true, HasPopularityMetadata = true, IsWeekend = false
        }
    };

    private static UserWatchProfile Profile() => new()
    {
        UserId = User, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Genres = ["Action"], Year = 2015, Played = true, LastPlayedDate = Prediction.AddDays(-1) }]
    };

    private static TrainingExample Build(DiscoveryFeedbackEntry entry, UserWatchProfile profile, IReadOnlyList<double>? means = null)
        => Assert.Single(DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples(
            [new DiscoveryFeedbackResult { UserId = User, Entries = [entry] }],
            new Dictionary<Guid, UserWatchProfile> { [User] = profile }, null, means, TestContext.Current.CancellationToken).Examples);

    private static TrainingExample BuildThroughProducer(DiscoveryFeedbackEntry entry, UserWatchProfile profile, IReadOnlyList<RecommendationResult> frames, IReadOnlyList<double> means)
    {
        var result = TrainingDataBuilder.BuildExamples(frames, new System.Collections.ObjectModel.Collection<UserWatchProfile> { profile },
            [new DiscoveryFeedbackResult { UserId = User, Entries = [entry] }], null, null, (null, means), TestContext.Current.CancellationToken);
        Assert.Equal(1, result.DiscoveryCount);
        var id = TrainingExample.CreateProviderObservationId(User, entry.TmdbId, entry.MediaType);
        return Assert.Single(result.Examples, example => example.UserId == User && example.ObservationId == id);
    }

    private static RecommendationResult TagFrame(Guid user, Guid item, DateTime capturedAt, IReadOnlyList<string> tags)
        => new()
        {
            UserId = user, GeneratedAt = capturedAt,
            Recommendations = [new RecommendedItem { ItemId = item, ItemType = "Movie", Genres = ["Action"], Year = 2015, Tags = tags }]
        };

    private static RecommendationResult[] TagFrames(string evidence, Guid item)
    {
        IReadOnlyList<string> matching = ["pirate", "friendship"];
        return evidence switch
        {
            "missing" => [],
            "undated" or "invalid-time" => [TagFrame(User, item, DateTime.MinValue, matching)],
            "invalid-epoch" => [TagFrame(User, item, DateTime.UnixEpoch, matching)],
            "future" => [TagFrame(User, item, Prediction.AddDays(1), matching)],
            "after-action-only" => [TagFrame(User, item, Prediction.AddDays(2), matching)],
            "wrong-user" => [TagFrame(Guid.Parse("22222222-3333-4444-5555-666666666666"), item, Prediction.AddDays(-2), matching)],
            "wrong-item" => [TagFrame(User, Guid.NewGuid(), Prediction.AddDays(-2), matching)],
            "empty" => [TagFrame(User, item, Prediction.AddDays(-2), [])],
            "latest-empty" => [TagFrame(User, item, Prediction.AddDays(-4), matching), TagFrame(User, item, Prediction.AddDays(-2), [])],
            "latest-qualified" => [TagFrame(User, item, Prediction.AddDays(1), ["future"]), TagFrame(User, item, Prediction.AddDays(-4), ["older"]), TagFrame(User, item, Prediction.AddDays(-2), matching)],
            "exact-boundary" => [TagFrame(User, item, Prediction, matching)],
            _ => [TagFrame(User, item, Prediction.AddDays(-2), matching)]
        };
    }

    private static void AssertSameNonTagVector(double[] original, double[] current)
    {
        for (var index = 0; index < CandidateFeatures.FeatureCount; index++)
        {
            if (index != (int)FeatureIndex.TagSimilarity) Assert.Equal(original[index], current[index]);
        }
    }
}
