using System.Text.Json;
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
        Assert.Equal(features.GenreSimilarity * expected, features.ToModelVector(means)[(int)FeatureIndex.PeopleGenreInteraction]);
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
        if (matchingDirector) expected = .4;
        Assert.Equal(expected, example.Features.PeopleSimilarity);
        Assert.True(example.Features.HasPeopleMetadata);
        Assert.True(example.Features.IsExternalFeatureKnown(FeatureIndex.PeopleSimilarity));
        Assert.Equal(0, Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).FeatureDerivationVersion);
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
}
