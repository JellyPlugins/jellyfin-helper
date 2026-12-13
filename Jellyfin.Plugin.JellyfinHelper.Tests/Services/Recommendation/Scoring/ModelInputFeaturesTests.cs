using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Exact v6 dimensions, fitting-only context means and detached known-versus-missing model inputs.</summary>
public sealed class ModelInputFeaturesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VersionedPopularityProjectionPreservesLegacyVectorsAndRawSnapshots(bool external)
    {
        var legacy = new CandidateFeatures { FeatureDerivationVersion = 4, IsExternalCandidate = external, PopularityScore = .9, HasPopularityMetadata = true, GenreSimilarity = .7, HasRatingMetadata = false };
        var current = legacy.Copy();
        var means = Enumerable.Repeat(.2, 41).ToArray();
        var captured = JsonSerializer.Serialize(current);
        var legacyVector = legacy.ToModelVector(means);
        Assert.Equal(legacyVector, current.ToModelVector(means, 0));
        Assert.Equal(legacyVector, ModelInputFeatures.Vector(current, means, 41, 0));
        var projected = current.ToModelVector(means, 1);
        Assert.Equal(external ? .2 : .9, projected[16]);
        Assert.Equal(projected, legacy.ToModelVector(means, 1));
        Assert.Equal(legacy.ToVector(), current.ToVector());
        Assert.Equal(captured, JsonSerializer.Serialize(current));
        Assert.Equal(legacyVector.Where((_, index) => index != 16), projected.Where((_, index) => index != 16));
    }

    [Fact]
    public void CurrentExternalModelPopularityIgnoresPublicPopularityWhileLegacyUsesItsCapturedValue()
    {
        var features = new CandidateFeatures { FeatureDerivationVersion = 4, IsExternalCandidate = true, HasPopularityMetadata = true, PopularityScore = .1 };
        features.MarkExternalFeatureKnown(FeatureIndex.PopularityScore);
        var means = Enumerable.Repeat(.3, 41).ToArray();
        var before = features.ToModelVector(means, 1);
        features.PopularityScore = .9;
        Assert.Equal(before, features.ToModelVector(means, 1));
        Assert.Equal(.9, features.ToModelVector(means, 0)[16]);
        Assert.Equal(0, features.ToModelVector(null, 1)[16]);
        Assert.Equal(.9, features.ToVector()[16]);
    }

    [Fact]
    public void PopularityMeanUsesOnlyFiniteAvailableLocalFittingValuesIncludingMeasuredZero()
    {
        var corrupt = new CandidateFeatures { FeatureDerivationVersion = 4, HasPopularityMetadata = true };
        typeof(CandidateFeatures).GetField("_popularityScore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(corrupt, double.NaN);
        TrainingExample[] examples =
        [
            new() { Features = new() { FeatureDerivationVersion = 4, HasPopularityMetadata = true, PopularityScore = 0 } },
            new() { Features = new() { FeatureDerivationVersion = 4, HasPopularityMetadata = true, PopularityScore = .4 } },
            new() { Features = new() { FeatureDerivationVersion = 4, HasPopularityMetadata = true, PopularityScore = 1, IsExternalCandidate = true } },
            new() { Features = new() { FeatureDerivationVersion = 4, HasPopularityMetadata = false, PopularityScore = 1 } },
            new() { Features = corrupt },
            new() { Features = new() { FeatureDerivationVersion = 4, HasPopularityMetadata = true, PopularityScore = 1 } }
        ];
        var prior = Enumerable.Repeat(.8, 41).ToArray();
        var means = ModelInputFeatures.FitImputation(examples, [0, 1, 2, 3, 4], prior, 1);
        Assert.Equal(.2, means[16]);
        Assert.Equal(.2, ModelInputFeatures.FitImputation(examples, [0, 1, 2, 3, 4], prior, 1, 0)[16]);
        Assert.Equal(.8, ModelInputFeatures.FitImputation(examples, [0, 1, 2, 3, 4], prior, 0)[16]);
        Assert.Equal(.2, examples[2].Features.ToModelVector(means, 1)[16]);
        Assert.Equal(.2, examples[3].Features.ToModelVector(means, 1)[16]);
        Assert.Equal(0, examples[0].Features.ToModelVector(means, 1)[16]);
        var vectors = examples.Select(row => row.Features.ToVector()).ToArray();
        ModelInputFeatures.ApplyMissing(examples, vectors, means, 1);
        for (var index = 0; index < examples.Length; index++)
        {
            Assert.Equal(examples[index].Features.ToModelVector(means, 1), vectors[index]);
        }

        Assert.Equal(.8, ModelInputFeatures.FitImputation(examples, [2, 3, 4], prior, 1)[16]);
        Assert.Equal(0, ModelInputFeatures.FitImputation(examples, [2, 3, 4], prior, 1, 0)[16]);
        Assert.Equal(0, ModelInputFeatures.FitImputation(examples, [2, 3, 4], null, 1)[16]);
        examples[0].Label = 1;
        examples[1].Label = 0;
        Assert.Equal(means, ModelInputFeatures.FitImputation(examples, [4, 3, 2, 1, 0], prior, 1));
        Assert.All(prior, value => Assert.Equal(.8, value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadedLegacyPredictorKeepsExactScoreForCurrentRawSnapshot(bool external)
    {
        var weights = new double[41];
        weights[16] = .7;
        var source = LearnedScoringStrategy.FromAcceptedParameters(new()
        {
            Version = 6, TrainingGeneration = 1, Weights = weights, Bias = .1,
            FeatureMeans = Enumerable.Repeat(.2, 41).ToArray(), FeatureStdDevs = Enumerable.Repeat(.8, 41).ToArray(),
            ImputationMeans = Enumerable.Repeat(.3, 41).ToArray()
        });
        var legacy = new CandidateFeatures { FeatureDerivationVersion = 4, IsExternalCandidate = external, HasPopularityMetadata = true, PopularityScore = .9 };
        var current = legacy.Copy();
        var frozen = source.CapturePredictionSnapshot();
        var before = frozen.Score(legacy);
        var originalVector = legacy.ToModelVector(Enumerable.Repeat(.3, 41).ToArray(), 0);
        for (var index = 0; index < originalVector.Length; index++)
        {
            originalVector[index] = (originalVector[index] - .2) / .8;
        }

        Assert.Equal(ScoringHelper.ComputeRawScore(originalVector, weights, .1), before);
        var legacyDocument = JsonNode.Parse(JsonSerializer.Serialize(frozen.ExportParameters()))!.AsObject();
        legacyDocument.Remove(nameof(LearnedScoringStrategy.WeightsData.ModelInputPolicyVersion));
        var reloaded = LearnedScoringStrategy.FromAcceptedParameters(legacyDocument.Deserialize<LearnedScoringStrategy.WeightsData>()!);
        Assert.Equal(before, frozen.Score(current));
        Assert.Equal(before, reloaded.Score(current));
        Assert.Equal(.9, current.PopularityScore);
        Assert.Equal(4, current.FeatureDerivationVersion);
        Assert.Equal(0, reloaded.CapturePredictionSnapshot().ExportParameters().ModelInputPolicyVersion);

        var newParameters = frozen.ExportParameters();
        newParameters.ModelInputPolicyVersion = 1;
        var newModel = LearnedScoringStrategy.FromAcceptedParameters(JsonSerializer.Deserialize<LearnedScoringStrategy.WeightsData>(JsonSerializer.Serialize(newParameters))!);
        var newScore = newModel.Score(current);
        if (external)
        {
            current.PopularityScore = .1;
            Assert.Equal(newScore, newModel.Score(current));
            Assert.NotEqual(before, newScore);
        }

        Assert.Equal(1, newModel.CapturePredictionSnapshot().ExportParameters().ModelInputPolicyVersion);
        Assert.Equal(0, frozen.ExportParameters().ModelInputPolicyVersion);
        Assert.Equal(before, frozen.Score(legacy));
    }

    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(1, false, .8)]
    [InlineData(0, true, .2)]
    [InlineData(1, true, .2)]
    public void PopularityPriorMigrationDiscardsOnlyIncompatibleCoordinateBeforeFitting(int priorPolicy, bool localFitting, double expected)
    {
        var prior = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var original = prior.ToArray();
        TrainingExample[] examples =
        [
            new() { Features = new() { IsExternalCandidate = true, HasPopularityMetadata = true, PopularityScore = .9 } },
            new() { Features = new() { HasPopularityMetadata = true, PopularityScore = 0 } },
            new() { Features = new() { HasPopularityMetadata = true, PopularityScore = .4 } },
            new() { Features = new() { HasPopularityMetadata = true, PopularityScore = 1 } }
        ];
        var fitting = localFitting ? new[] { 0, 1, 2 } : new[] { 0 };
        var compatible = ModelInputFeatures.CopyCompatiblePrior(prior, priorPolicy, 1)!;
        Assert.NotSame(prior, compatible);
        Assert.Equal(priorPolicy == 0 ? ModelInputFeatures.CreateImputationDefaults()[16] : .8, compatible[16]);
        Assert.Equal(prior.Where((_, index) => index != 16), compatible.Where((_, index) => index != 16));
        var raw = examples.Select(row => row.Features.ToVector()).ToArray();
        var legacy = examples.Select(row => row.Features.ToModelVector(prior, 0)).ToArray();
        var means = ModelInputFeatures.FitImputation(examples, fitting, prior, 1, priorPolicy);
        Assert.Equal(expected, means[16]);
        Assert.Equal(means, ModelInputFeatures.FitImputation(examples, fitting, compatible, 1));
        var working = examples.Select(row => row.Features.ToModelVector(compatible, 1)).ToArray();
        ModelInputFeatures.ApplyMissing(examples, working, means, 1);
        for (var index = 0; index < examples.Length; index++)
        {
            Assert.Equal(examples[index].Features.ToModelVector(means, 1), working[index]);
            Assert.Equal(raw[index], examples[index].Features.ToVector());
            Assert.Equal(legacy[index], examples[index].Features.ToModelVector(prior, 0));
        }

        Assert.Equal(original, prior);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(99)]
    public void UnsupportedInputPolicyCannotSilentlyUseLegacyOrCurrentPreprocessing(int policy)
    {
        var features = new CandidateFeatures();
        Assert.Throws<ArgumentException>(() => features.ToModelVector(null, policy));
        Assert.Throws<ArgumentException>(() => ModelInputFeatures.FitImputation([], [], null, policy));
    }

    [Fact]
    public void CollaborativeMeanUsesOnlyMeasuredFittingCoordinatesIncludingKnownZeroRegardlessOfLabel()
    {
        var local = new CandidateFeatures { FeatureDerivationVersion = 4, CollaborativeScore = .2 };
        var knownZero = new CandidateFeatures { FeatureDerivationVersion = 4, IsExternalCandidate = true, CollaborativeScore = 0 };
        knownZero.MarkExternalFeatureKnown(FeatureIndex.CollaborativeScore);
        var knownExternal = new CandidateFeatures { FeatureDerivationVersion = 4, IsExternalCandidate = true, CollaborativeScore = .4 };
        knownExternal.MarkExternalFeatureKnown(FeatureIndex.CollaborativeScore);
        var unavailable = new CandidateFeatures { FeatureDerivationVersion = 4, IsExternalCandidate = true, CollaborativeScore = 1 };
        var legacy = new CandidateFeatures { CollaborativeScore = 1 };
        TrainingExample[] examples =
        [
            new() { Features = local, IsObserved = false, IsContrastSample = true, Label = 0 },
            new() { Features = knownZero, Label = 1 },
            new() { Features = unavailable, Label = 1 },
            new() { Features = legacy },
            new() { Features = knownExternal },
            new() { Features = new() { FeatureDerivationVersion = 4, CollaborativeScore = 1 }, Label = 1 }
        ];
        var prior = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var means = ModelInputFeatures.FitImputation(examples, [4, 3, 2, 1, 0], prior);

        Assert.Equal(.2, means[(int)FeatureIndex.CollaborativeScore], 12);
        Assert.Equal(means, ModelInputFeatures.FitImputation(examples, [0, 1, 2, 3, 4], prior));
        examples[0].Label = 1;
        examples[1].Label = 0;
        Assert.Equal(means, ModelInputFeatures.FitImputation(examples, [0, 1, 2, 3, 4], prior));
        Assert.All(prior, value => Assert.Equal(.8, value));
    }

    [Theory]
    [InlineData("none", .5)]
    [InlineData("valid", .07)]
    [InlineData("wrong-schema", .5)]
    [InlineData("nan", .5)]
    [InlineData("positive-infinity", .5)]
    [InlineData("negative-infinity", .5)]
    [InlineData("negative", .5)]
    [InlineData("above-one", .5)]
    public void CollaborativeMeanWithoutMeasuredFittingDataRetainsOnlyValidPriorOrDocumentedDefault(string kind, double expected)
    {
        var priorLength = kind == "wrong-schema" ? 40 : CandidateFeatures.FeatureCount;
        double[]? prior = kind == "none" ? null : new double[priorLength];
        if (prior is not null)
        {
            prior[(int)FeatureIndex.CollaborativeScore] = kind switch
            {
                "nan" => double.NaN,
                "positive-infinity" => double.PositiveInfinity,
                "negative-infinity" => double.NegativeInfinity,
                "negative" => -.1,
                "above-one" => 1.1,
                _ => .07
            };
        }

        TrainingExample[] examples =
        [
            new() { Features = new() { FeatureDerivationVersion = 4, IsExternalCandidate = true, CollaborativeScore = 1 } },
            new() { Features = new() { CollaborativeScore = 1 } }
        ];
        var means = ModelInputFeatures.FitImputation(examples, [0, 1], prior);

        Assert.Equal(expected, means[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(expected, ModelInputFeatures.FitImputation(examples, [], prior)[(int)FeatureIndex.CollaborativeScore]);
        Assert.NotSame(prior, means);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void CollaborativeMeanIgnoresNonfiniteCorruptedMeasuredCoordinates(double invalid)
    {
        var corrupted = new CandidateFeatures { FeatureDerivationVersion = 4 };
        // The public setter guards nonfinite input; inject corruption to exercise the fitter's independent finite check.
        typeof(CandidateFeatures).GetField("_collaborativeScore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(corrupted, invalid);
        TrainingExample[] examples =
        [
            new() { Features = corrupted },
            new() { Features = new() { FeatureDerivationVersion = 4, CollaborativeScore = .04 } }
        ];
        var prior = Enumerable.Repeat(.3, CandidateFeatures.FeatureCount).ToArray();

        Assert.Equal(.04, ModelInputFeatures.FitImputation(examples, [0, 1], prior)[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(.3, ModelInputFeatures.FitImputation(examples, [0], prior)[(int)FeatureIndex.CollaborativeScore]);
    }

    [Fact]
    public void CollaborativeMeanAndDerivedInteractionUseTheSameDetachedFittingPriorForTrainingAndInference()
    {
        TrainingExample[] examples =
        [
            new() { Features = new() { FeatureDerivationVersion = 4, CollaborativeScore = 0, GenreSimilarity = .6 } },
            new() { Features = new() { FeatureDerivationVersion = 4, CollaborativeScore = .04, GenreSimilarity = .8 } },
            new() { Features = new() { FeatureDerivationVersion = 4, IsExternalCandidate = true, CollaborativeScore = .5, GenreSimilarity = .7 } },
            new() { Features = new() { FeatureDerivationVersion = 4, CollaborativeScore = 1, GenreSimilarity = 1 } }
        ];
        var prior = ModelInputFeatures.CreateImputationDefaults();
        var originalPrior = prior.ToArray();
        var originals = examples.Select(row => JsonSerializer.Serialize(row.Features)).ToArray();
        var frozen = examples[2].Features.ToModelVector(prior);
        var means = ModelInputFeatures.FitImputation(examples, [0, 1, 2], prior);
        var vectors = examples.Select(row => row.Features.ToVector()).ToArray();
        ModelInputFeatures.ApplyMissing(examples, vectors, means);

        Assert.Equal(.02, means[(int)FeatureIndex.CollaborativeScore], 12);
        for (var index = 0; index < examples.Length; index++)
        {
            Assert.Equal(examples[index].Features.ToModelVector(means), vectors[index]);
            Assert.Equal(examples[index].Features.GenreSimilarity * vectors[index][(int)FeatureIndex.CollaborativeScore], vectors[index][(int)FeatureIndex.GenreCollabInteraction]);
        }

        Assert.Equal(.02, vectors[2][(int)FeatureIndex.CollaborativeScore], 12);
        Assert.Equal(1, vectors[3][(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(originalPrior, prior);
        Assert.Equal(frozen, examples[2].Features.ToModelVector(prior));
        Assert.Equal(originals, examples.Select(row => JsonSerializer.Serialize(row.Features)));
        Assert.Equal(.04, ModelInputFeatures.FitImputation(examples, [1, 2], means)[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(.02, means[(int)FeatureIndex.CollaborativeScore], 12);
        Assert.Equal(41, means.Length);
        Assert.Equal(4, CandidateFeatures.CurrentFeatureDerivationVersion);
    }

    [Fact]
    public void FittedCollaborativePriorDoesNotMakeUnknownExternalCandidatesSyntheticSupportOutliers()
    {
        var positive = new CandidateFeatures { FeatureDerivationVersion = 4, CollaborativeScore = .04, GenreSimilarity = .9, CombinedCriticScore = .8 };
        var negative = new CandidateFeatures { FeatureDerivationVersion = 4, CollaborativeScore = 0, GenreSimilarity = .1, CombinedCriticScore = .2 };
        TrainingExample[] examples = [new() { Features = positive, Label = 1 }, new() { Features = negative, Label = 0 }];
        var means = ModelInputFeatures.FitImputation(examples, [0, 1], null);
        var externalPositive = positive.Copy();
        externalPositive.IsExternalCandidate = true;
        externalPositive.CollaborativeScore = .5;
        var externalNegative = negative.Copy();
        externalNegative.IsExternalCandidate = true;
        externalNegative.CollaborativeScore = .5;

        foreach (var features in new[] { externalPositive, externalNegative })
        {
            var vector = features.ToModelVector(means);
            Assert.InRange(vector[(int)FeatureIndex.CollaborativeScore], negative.CollaborativeScore, positive.CollaborativeScore);
            Assert.Equal(features.GenreSimilarity * .02, vector[(int)FeatureIndex.GenreCollabInteraction], 12);
        }

        externalPositive.CollaborativeScore = positive.CollaborativeScore;
        externalPositive.MarkExternalFeatureKnown(FeatureIndex.CollaborativeScore);
        externalNegative.CollaborativeScore = negative.CollaborativeScore;
        externalNegative.MarkExternalFeatureKnown(FeatureIndex.CollaborativeScore);
        Assert.Equal(positive.ToModelVector(means)[(int)FeatureIndex.CollaborativeScore], externalPositive.ToModelVector(means)[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(negative.ToModelVector(means)[(int)FeatureIndex.CollaborativeScore], externalNegative.ToModelVector(means)[(int)FeatureIndex.CollaborativeScore]);
        Assert.Equal(positive.ToModelVector(means)[(int)FeatureIndex.GenreCollabInteraction], externalPositive.ToModelVector(means)[(int)FeatureIndex.GenreCollabInteraction]);
        Assert.Equal(negative.ToModelVector(means)[(int)FeatureIndex.GenreCollabInteraction], externalNegative.ToModelVector(means)[(int)FeatureIndex.GenreCollabInteraction]);
        Assert.True(externalPositive.GenreSimilarity > externalNegative.GenreSimilarity);
        Assert.True(externalPositive.CombinedCriticScore > externalNegative.CombinedCriticScore);
    }

    [Fact]
    public void RetrainingCandidateFitsNewCollaborativePriorWithoutChangingFrozenModelOrSyntheticRankingControls()
    {
        static TrainingExample[] Examples(double support) => Enumerable.Range(0, 80).Select(index =>
        {
            var positive = index % 2 == 0;
            return new TrainingExample
            {
                Features = new()
                {
                    FeatureDerivationVersion = 4,
                    GenreSimilarity = positive ? .9 : .1,
                    CombinedCriticScore = positive ? .8 : .2,
                    HasRatingMetadata = true,
                    CollaborativeScore = positive ? support : 0
                },
                Label = positive ? .9 : .1
            };
        }).ToArray();
        var source = new LearnedScoringStrategy();
        var fitting = Examples(.04);
        Assert.True(source.Train(fitting));
        var frozen = source.CapturePredictionSnapshot();
        var parameters = frozen.ExportParameters();
        Assert.Equal(.02, parameters.ImputationMeans![(int)FeatureIndex.CollaborativeScore], 12);
        var positive = fitting[0].Features.Copy();
        positive.IsExternalCandidate = true;
        positive.CollaborativeScore = .5;
        var negative = fitting[1].Features.Copy();
        negative.IsExternalCandidate = true;
        negative.CollaborativeScore = .5;
        var frozenScores = new[] { frozen.Score(positive), frozen.Score(negative) };
        Assert.True(frozenScores[0] > frozenScores[1]);

        var challenger = source.CreateChallenger();
        Assert.True(challenger.Train(Examples(.16)));
        Assert.Equal(.08, challenger.CapturePredictionSnapshot().ExportParameters().ImputationMeans![(int)FeatureIndex.CollaborativeScore], 12);
        Assert.Equal(.02, source.CapturePredictionSnapshot().ExportParameters().ImputationMeans![(int)FeatureIndex.CollaborativeScore], 12);
        Assert.Equal(frozenScores, new[] { frozen.Score(positive), frozen.Score(negative) });
        Assert.Equal(frozenScores, new[] { source.Score(positive), source.Score(negative) });
        Assert.Equal(.5, positive.CollaborativeScore);
        Assert.Equal(.5, negative.CollaborativeScore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryExternalFittingCoordinateAndInteractionMatchesInferenceWithFreshOrRetainedMeans(bool retainedMeans)
    {
        var now = DateTime.UtcNow;
        CreditMetadataSnapshot Credits(Guid owner) => new()
        {
            SourceItemId = owner,
            Cast = new() { Complete = true, AcquiredAtUtc = now.AddDays(-5), People = [new() { Name = "Actor", Kind = PersonKind.Actor, Identities = [new("tmdb", "42")], BillingWeight = 1 }] },
            Crew = new() { Complete = true, AcquiredAtUtc = now.AddDays(-5), People = [] }
        };
        var profile = new UserWatchProfile
        {
            WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"], LastPlayedDate = now.AddDays(-1), Credits = Credits(Guid.Empty) }]
        };
        var genres = new Dictionary<string, double> { ["Drama"] = 1 };
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile);
        var prior = retainedMeans ? Enumerable.Repeat(.7, 41).ToArray() : null;
        var observed = ExternalCandidateFeatureBuilder.Build(new() { Id = 700, MediaType = "movie", GenreIds = [18], VoteAverage = 7, Popularity = 80, KnownPeople = ["Actor"], Credits = Credits(Guid.Empty) }, genres, ["Actor"], 2000, exposure, profile, prior);
        var missing = ExternalCandidateFeatureBuilder.Build(new() { Id = 701, MediaType = "movie", GenreIds = [18] }, genres, ["Actor"], 2000, exposure, profile, prior);
        var holdout = observed.Copy();
        holdout.PeopleSimilarity = 1;
        TrainingExample[] examples = [new() { Features = observed }, new() { Features = missing }, new() { Features = holdout }];
        var originals = examples.Select(row => JsonSerializer.Serialize(row.Features)).ToArray();
        var vectors = examples.Select(row => row.Features.ToModelVector(prior)).ToArray();
        var means = ModelInputFeatures.FitImputation(examples, [0, 1], prior);
        ModelInputFeatures.ApplyMissing(examples, vectors, means);
        for (var index = 0; index < examples.Length; index++)
        {
            Assert.Equal(examples[index].Features.ToModelVector(means), vectors[index]);
            Assert.Equal(41, vectors[index].Length);
        }

        Assert.Equal(originals, examples.Select(row => JsonSerializer.Serialize(row.Features)));
        Assert.Equal(.7, means[(int)FeatureIndex.CombinedCriticScore]);
        Assert.Equal(observed.PeopleSimilarity, means[(int)FeatureIndex.PeopleSimilarity]);
        Assert.Equal(missing.GenreSimilarity * vectors[1][(int)FeatureIndex.CollaborativeScore], vectors[1][(int)FeatureIndex.GenreCollabInteraction]);
        Assert.Equal(missing.GenreSimilarity * vectors[1][(int)FeatureIndex.CombinedCriticScore], vectors[1][(int)FeatureIndex.GenreCriticInteraction]);
        Assert.False(missing.HasRatingMetadata);
        Assert.False(missing.HasPopularityMetadata);
        if (prior is not null) Assert.All(prior, value => Assert.Equal(.7, value));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(42)]
    public void WritingOrAllocatingUnsupportedInputDimensionsIsRejected(int count)
    {
        var features = new CandidateFeatures();
        Assert.Throws<ArgumentException>(() => ModelInputFeatures.Write(features, new double[count], null, count));
        Assert.Throws<ArgumentException>(() => ModelInputFeatures.Vector(features, null, count));
    }

    [Fact]
    public void CompleteV6NamesAndVectorsUseTheSharedContract()
    {
        var features = new CandidateFeatures { GenreSimilarity = .7, ContentFitAffinity = .6, ContentFitSupport = .4, AudienceMismatch = .2 };
        Assert.Equal(CandidateFeatures.FeatureCount, ModelInputFeatures.Names(CandidateFeatures.FeatureCount).Count);
        Assert.Equal("ContentFitAffinity", ModelInputFeatures.Name(38));
        Assert.Equal(features.ToModelVector(null), ModelInputFeatures.Vector(features, null, CandidateFeatures.FeatureCount));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("wrong-schema")]
    [InlineData("nonfinite")]
    [InlineData("bounded")]
    public void MissingContextUsesOnlyFiniteSchemaMatchedBoundedMeans(string kind)
    {
        var features = new CandidateFeatures { GenreSimilarity = .7 };
        var captured = JsonSerializer.Serialize(features);
        var buffer = features.ToVector();
        var meanCount = kind == "wrong-schema" ? 40 : CandidateFeatures.FeatureCount;
        double[]? means = kind == "none" ? null : new double[meanCount];
        if (kind == "nonfinite")
        {
            means![38] = double.NaN;
            means[39] = double.PositiveInfinity;
            means[40] = double.NegativeInfinity;
        }
        if (kind == "bounded")
        {
            means![38] = 2;
            means[39] = -1;
            means[40] = .4;
        }
        ModelInputFeatures.WriteContext(features, buffer, means);
        Assert.Equal(kind == "bounded" ? new[] { 1.0, 0, .4 } : new[] { 0.0, 0, 0 }, buffer.Skip(38));
        Assert.Equal(.7, buffer[(int)FeatureIndex.GenreSimilarity]);
        Assert.Equal(captured, JsonSerializer.Serialize(features));
    }

    [Fact]
    public void FittingMeansExcludeHoldoutAndUnknownRowsButRetainGenuineKnownZeroes()
    {
        TrainingExample[] examples =
        [
            new() { Features = new() { ContentFitAffinity = .2, ContentFitSupport = .6, AudienceMismatch = .4 } },
            new() { Features = new() { HasContentMetadata = true, ContentFitAffinity = 0 } },
            new() { Features = new() },
            new() { Features = new() { ContentFitAffinity = 1, ContentFitSupport = 1, AudienceMismatch = 1 } }
        ];
        var captured = examples.Select(example => JsonSerializer.Serialize(example.Features)).ToArray();
        var prior = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var means = ModelInputFeatures.FitImputation(examples, [2, 1, 0], prior);
        Assert.Equal(.1, means[38], 12);
        Assert.Equal(.3, means[39], 12);
        Assert.Equal(.2, means[40], 12);
        Assert.Equal(means, ModelInputFeatures.FitImputation(examples, [0, 1, 2], prior));
        var vectors = examples.Select(example => example.Features.ToModelVector(prior)).ToArray();
        ModelInputFeatures.ApplyMissing(examples, vectors, means);
        Assert.Equal(means.Skip(38), vectors[2].Skip(38));
        Assert.Equal(new[] { 0.0, 0, 0 }, vectors[1].Skip(38));
        Assert.Equal(new[] { 1.0, 1, 1 }, vectors[3].Skip(38));
        Assert.Equal(captured, examples.Select(example => JsonSerializer.Serialize(example.Features)));
        Assert.All(prior, value => Assert.Equal(.8, value));
    }
}
