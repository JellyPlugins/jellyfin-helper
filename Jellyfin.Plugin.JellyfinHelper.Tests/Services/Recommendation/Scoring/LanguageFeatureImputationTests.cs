using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Missing-language flags, model-specific v6 means and independent fitting splits remain distinct from observed affinity.</summary>
public sealed class LanguageFeatureImputationTests
{
    [Fact]
    public void NullLanguageFlagsPreserveLanguageCoordinatesWhileUnknownThemesUseV6Means()
    {
        var legacy = JsonSerializer.Deserialize<CandidateFeatures>("""{"LanguageAffinity":0.3,"SubtitleLanguageAffinity":0.85,"GenreSimilarity":0.7,"TagSimilarity":0.001}""")!;
        var raw = legacy.ToVector();
        var means = Enumerable.Repeat(.9, CandidateFeatures.FeatureCount).ToArray();
        Assert.Equal(raw.Take((int)FeatureIndex.ContentFitAffinity), legacy.ToModelVector(means).Take((int)FeatureIndex.ContentFitAffinity));
        Assert.Equal(means.Skip((int)FeatureIndex.ContentFitAffinity), legacy.ToModelVector(means).Skip((int)FeatureIndex.ContentFitAffinity));
        Assert.Null(legacy.HasAudioLanguageEvidence);
        Assert.Null(legacy.HasSubtitleLanguageEvidence);
        Assert.Equal(legacy.ToModelVector(means), JsonSerializer.Deserialize<CandidateFeatures>(JsonSerializer.Serialize(legacy))!.ToModelVector(means));
        Assert.Null(LanguageFeatureImputation.Fit([new TrainingExample { Features = legacy }], [0], null));
    }

    [Fact]
    public void UnknownAndKnownLanguages_UseDifferentModelMeansWithoutChangingCapturedFeatures()
    {
        var features = new CandidateFeatures { LanguageAffinity = .5, SubtitleLanguageAffinity = .85, HasAudioLanguageEvidence = false, HasSubtitleLanguageEvidence = true };
        var first = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var second = Enumerable.Repeat(.2, CandidateFeatures.FeatureCount).ToArray();
        Assert.Equal(.8, features.ToModelVector(first)[28]);
        Assert.Equal(.2, features.ToModelVector(second)[28]);
        Assert.Equal(.85, features.ToModelVector(first)[30]);
        Assert.Equal(.85, features.ToModelVector(second)[30]);
        Assert.Equal(.5, features.ToModelVector(null)[28]);
        Assert.Equal(.5, features.LanguageAffinity);
        Assert.Equal(features.ToVector(), JsonSerializer.Deserialize<CandidateFeatures>(JsonSerializer.Serialize(features))!.ToVector());
    }

    [Fact]
    public void FittingMeans_ExcludeValidationUnknownLegacyAndUnevidencedExternalPlaceholders()
    {
        TrainingExample[] examples =
        [
            Example(.8, true), Example(.4, true), Example(.99, false),
            Example(.99, null), Example(.1, true), Example(.99, true)
        ];
        examples[5].Features.IsExternalCandidate = true;
        var means = LanguageFeatureImputation.Fit(examples, [0, 1, 2, 3, 5], null)!;
        Assert.Equal(.6, means[28], 12);
        Assert.Equal(.5, means[30]);
        examples[4].Features.LanguageAffinity = 1;
        examples[4].Label = 0;
        Assert.Equal(means, LanguageFeatureImputation.Fit(examples, [5, 3, 2, 1, 0], null));
        var vectors = examples.Select(row => row.Features.ToModelVector(null)).ToArray();
        LanguageFeatureImputation.Apply(examples, vectors, means);
        Assert.Equal(.6, vectors[2][28], 12);
        Assert.Equal(.6, vectors[5][28], 12);
        Assert.Equal(.99, vectors[3][28]);
        Assert.Equal(.99, examples[2].Features.LanguageAffinity);
    }

    [Fact]
    public void FittingMeansPreserveCanonicalScalarAdditionAndRepeatedFittingIndices()
    {
        TrainingExample[] examples = [Example(.1, true), Example(.2, true), Example(.3, true), Example(.99, false)];
        int[] indices = [2, 1, 3, 1, 0];
        var sum = 0d;
        var count = 0;
        foreach (var index in indices.Order())
        {
            if (examples[index].Features.HasAudioLanguageEvidence != true) continue;
            sum += examples[index].Features.LanguageAffinity;
            count++;
        }

        var expected = sum / count;
        var first = LanguageFeatureImputation.Fit(examples, indices, null)!;
        var reversed = LanguageFeatureImputation.Fit(examples, indices.Reverse().ToArray(), null)!;
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(first[(int)FeatureIndex.LanguageAffinity]));
        Assert.Equal(first, reversed);
        Assert.Equal(.5, first[(int)FeatureIndex.SubtitleLanguageAffinity]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothFittedModels_PersistMissingInputMeansAndPinTheirPredictionsAcrossContinuingFits(bool neural)
    {
        IScoringStrategy strategy = neural ? new NeuralScoringStrategy() : new LearnedScoringStrategy();
        using (strategy as IDisposable)
        {
            var fit = Enumerable.Range(0, 60).Select(index => Example(index % 3 == 0 ? .5 : 1, index % 3 != 0)).ToArray();
            var holdout = Enumerable.Range(0, 20).Select(_ => Example(.1, true)).ToArray();
            Assert.True(((ITrainableStrategy)strategy).Train(fit, holdout));
            var unknown = Example(.5, false).Features;
            var observed = unknown.Copy();
            observed.HasAudioLanguageEvidence = true;
            observed.LanguageAffinity = 1;
            Assert.Equal(strategy.Score(observed), strategy.Score(unknown));
            if (strategy is NeuralScoringStrategy n)
            {
                var snapshot = n.CapturePredictionSnapshot()!;
                Assert.Equal(1, snapshot.ExportParameters().ImputationMeans![28]);
                var expected = snapshot.Score(unknown);
                Assert.True(n.Train(Enumerable.Range(0, 60).Select(_ => Example(.2, true)).ToArray(), holdout));
                Assert.Equal(expected, snapshot.Score(unknown));
                Assert.Equal(snapshot.Score(unknown), snapshot.ScoreWithExplanation(unknown).FinalScore);
            }
            else
            {
                var learned = (LearnedScoringStrategy)strategy;
                var snapshot = learned.CapturePredictionSnapshot();
                Assert.Equal(1, snapshot.ExportParameters().ImputationMeans![28]);
                var expected = snapshot.Score(unknown);
                Assert.True(learned.Train(Enumerable.Range(0, 60).Select(_ => Example(.2, true)).ToArray(), holdout));
                Assert.Equal(expected, snapshot.Score(unknown));
                Assert.Equal(snapshot.Score(unknown), snapshot.ScoreWithExplanation(unknown).FinalScore);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SubtitleOnlyFittingClonesThePriorAndUsesOnlyKnownFittingMetadata(bool external)
    {
        var prior = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var before = prior.ToArray();
        TrainingExample[] examples =
        [
            new() { Features = new() { HasAudioLanguageEvidence = false, HasSubtitleLanguageEvidence = true, SubtitleLanguageAffinity = .2 } },
            new() { Features = new() { HasAudioLanguageEvidence = false, HasSubtitleLanguageEvidence = true, SubtitleLanguageAffinity = .6 } },
            new() { Features = new() { HasSubtitleLanguageEvidence = true, SubtitleLanguageAffinity = 1 } }
        ];
        examples[1].Features.IsExternalCandidate = external;
        if (external) examples[1].Features.MarkExternalFeatureKnown(FeatureIndex.SubtitleLanguageAffinity);
        var means = LanguageFeatureImputation.Fit(examples, [1, 0], prior)!;
        Assert.NotSame(prior, means);
        Assert.Equal(before, prior);
        Assert.Equal(.5, means[(int)FeatureIndex.LanguageAffinity]);
        Assert.Equal(.4, means[(int)FeatureIndex.SubtitleLanguageAffinity], 12);
        Assert.Equal(.8, means[(int)FeatureIndex.ContentFitAffinity]);
        var vectors = examples.Select(example => example.Features.ToModelVector(prior)).ToArray();
        LanguageFeatureImputation.Apply(examples, vectors, means);
        Assert.Equal(.2, vectors[0][(int)FeatureIndex.SubtitleLanguageAffinity]);
        Assert.Equal(.6, vectors[1][(int)FeatureIndex.SubtitleLanguageAffinity]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    [InlineData(42)]
    public void ApplyingAbsentOrWrongSchemaMeansLeavesFoldVectorsAndSnapshotsUntouched(int length)
    {
        var example = Example(.9, false);
        example.Features.HasSubtitleLanguageEvidence = false;
        var captured = JsonSerializer.Serialize(example.Features);
        var vectors = new[] { example.Features.ToModelVector(null) };
        var original = vectors[0].ToArray();
        LanguageFeatureImputation.Apply([example], vectors, length == 0 ? null : new double[length]);
        Assert.Equal(original, vectors[0]);
        Assert.Equal(captured, JsonSerializer.Serialize(example.Features));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void BothModelsLegacyRefitsPreserveSavedImputationWithoutCopyingNormalization(bool savedPrior, bool neural)
    {
        var prior = savedPrior ? Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray() : null;
        var examples = LegacyExternalExamples();
        var capturedFeatures = examples.Select(row => JsonSerializer.Serialize(row.Features)).ToArray();
        // Public refitting selects policy 1; legacy popularity is not a compatible local-support prior.
        var expected = ModelInputFeatures.FitImputation(examples, Enumerable.Range(0, examples.Length).ToArray(), prior,
            modelInputPolicyVersion: ModelInputFeatures.CurrentPolicyVersion, priorPolicyVersion: 0);
        Assert.Equal(0, expected[(int)FeatureIndex.PopularityScore]);
        if (savedPrior)
        {
            Assert.All(expected.Where((_, index) => index != (int)FeatureIndex.PopularityScore), value => Assert.Equal(.8, value));
        }
        ITrainableStrategy model = neural ? NeuralWithSeparateMeans(.1, prior) : LearnedWithSeparateMeans(.1, prior);

        try
        {
            for (var fit = 0; fit < 2; fit++)
            {
                Assert.True(model.Train(examples));
                Assert.Equal(capturedFeatures, examples.Select(row => JsonSerializer.Serialize(row.Features)));
                if (model is NeuralScoringStrategy n)
                {
                    var checkpoint = n.CaptureTrainingCheckpoint();
                    Assert.Equal(ModelInputFeatures.CurrentPolicyVersion, checkpoint.ModelInputPolicyVersion);
                    Assert.Equal(expected, checkpoint.ImputationMeans);
                    model = NeuralScoringStrategy.FromParameters(JsonSerializer.Deserialize<NeuralScoringStrategy.NeuralWeightsData>(JsonSerializer.Serialize(checkpoint))!)!;
                    n.Dispose();
                }
                else
                {
                    var parameters = ((LearnedScoringStrategy)model).CapturePredictionSnapshot().ExportParameters();
                    Assert.Equal(ModelInputFeatures.CurrentPolicyVersion, parameters.ModelInputPolicyVersion);
                    Assert.Equal(expected, parameters.ImputationMeans);
                    model = LearnedScoringStrategy.FromParameters(JsonSerializer.Deserialize<LearnedScoringStrategy.WeightsData>(JsonSerializer.Serialize(parameters))!)!;
                }
            }
        }
        finally
        {
            (model as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void NeuralLegacyRefitsPreserveSavedImputationWithoutNormalizationStatistics()
    {
        var prior = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        using var model = NeuralWithSeparateMeans(null, prior);
        var snapshot = model.CapturePredictionSnapshot()!;
        var probe = LegacyExternalExamples()[0].Features;
        var pinnedScore = snapshot.Score(probe);
        var expected = prior.ToArray();
        expected[(int)FeatureIndex.PopularityScore] = ModelInputFeatures.CreateImputationDefaults()[(int)FeatureIndex.PopularityScore];

        Assert.True(model.Train(LegacyExternalExamples()));
        var checkpoint = model.CaptureTrainingCheckpoint();
        Assert.Equal(ModelInputFeatures.CurrentPolicyVersion, checkpoint.ModelInputPolicyVersion);
        Assert.Equal(0, expected[(int)FeatureIndex.PopularityScore]);
        Assert.Equal(expected, checkpoint.ImputationMeans);
        Assert.Equal(0, snapshot.ExportParameters().ModelInputPolicyVersion);
        Assert.Equal(prior, snapshot.ExportParameters().ImputationMeans);
        Assert.Equal(pinnedScore, snapshot.Score(probe));
        Assert.Equal(snapshot.Score(probe), snapshot.ScoreWithExplanation(probe).FinalScore);
    }

    [Fact]
    public void NeuralExternalRefitNormalizationUsesSavedMissingCoordinates()
    {
        var prior = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        using var model = NeuralWithSeparateMeans(.1, prior);

        Assert.True(model.Train(LegacyExternalExamples()));
        var parameters = model.CaptureTrainingCheckpoint();
        foreach (var coordinate in new[]
        {
            FeatureIndex.CollaborativeScore, FeatureIndex.PeopleSimilarity, FeatureIndex.DayOfWeekAffinity,
            FeatureIndex.LanguageAffinity, FeatureIndex.ContentFitAffinity, FeatureIndex.ContentFitSupport, FeatureIndex.AudienceMismatch
        })
        {
            Assert.Equal(prior[(int)coordinate], parameters.FeatureMeans![(int)coordinate], 12);
            Assert.Equal(0, parameters.FeatureStdDevs![(int)coordinate], 12);
        }
    }

    [Fact]
    public void LearnedCrossValidationUsesSavedImputationIndependentOfPreviousNormalization()
    {
        var prior = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var examples = LegacyExternalExamples();
        var first = LearnedWithSeparateMeans(.1, prior);
        var second = LearnedWithSeparateMeans(.9, prior);

        Assert.True(first.Train(examples));
        Assert.True(second.Train(examples));
        Assert.True(double.IsFinite(first.LastValidationLoss));
        Assert.Equal(first.LastValidationLoss, second.LastValidationLoss);
        Assert.Equal(first.LastBaselineValidationLoss, second.LastBaselineValidationLoss);
    }

    [Fact]
    public void LearnedRawExternalVectorsUseSavedImputationBeforeFittingNormalization()
    {
        var prior = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        var examples = LegacyExternalExamples();
        var expectedVectors = examples.Select(row => row.Features.ToModelVector(prior)).ToArray();
        var (expectedMeans, expectedDeviations) = LearnedScoringStrategy.ComputeFeatureStatistics(expectedVectors);
        var model = LearnedWithSeparateMeans(.1, prior);

        Assert.True(model.Train(examples));
        var parameters = model.CapturePredictionSnapshot().ExportParameters();
        Assert.Equal(expectedMeans, parameters.FeatureMeans);
        Assert.Equal(expectedDeviations, parameters.FeatureStdDevs);
    }

    private static LearnedScoringStrategy LearnedWithSeparateMeans(double normalizationMean, double[]? imputation) =>
        LearnedScoringStrategy.FromParameters(new LearnedScoringStrategy.WeightsData
        {
            Version = LearnedScoringStrategy.CurrentWeightsVersion,
            TrainingGeneration = 1,
            Weights = new double[CandidateFeatures.FeatureCount],
            Bias = .5,
            FeatureMeans = Enumerable.Repeat(normalizationMean, CandidateFeatures.FeatureCount).ToArray(),
            FeatureStdDevs = Enumerable.Repeat(1.0, CandidateFeatures.FeatureCount).ToArray(),
            ImputationMeans = imputation
        })!;

    private static NeuralScoringStrategy NeuralWithSeparateMeans(double? normalizationMean, double[]? imputation)
    {
        using var initializer = new NeuralScoringStrategy();
        var parameters = initializer.CapturePredictionSnapshot()!.ExportParameters();
        parameters.TrainingGeneration = 1;
        parameters.FeatureMeans = normalizationMean.HasValue ? Enumerable.Repeat(normalizationMean.Value, CandidateFeatures.FeatureCount).ToArray() : null;
        parameters.FeatureStdDevs = normalizationMean.HasValue ? Enumerable.Repeat(1.0, CandidateFeatures.FeatureCount).ToArray() : null;
        parameters.ImputationMeans = imputation;
        return NeuralScoringStrategy.FromParameters(parameters)!;
    }

    private static TrainingExample[] LegacyExternalExamples() => Enumerable.Range(0, 60).Select(index => new TrainingExample
    {
        Features = new CandidateFeatures
        {
            GenreSimilarity = index % 2 == 0 ? .3 : .7,
            LanguageAffinity = .15,
            SubtitleLanguageAffinity = .85,
            IsExternalCandidate = true,
            HasPeopleMetadata = false
        },
        Label = index % 2 == 0 ? .2 : .8,
        IsObserved = true,
        GeneratedAtUtc = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    }).ToArray();

    private static TrainingExample Example(double affinity, bool? known) => new()
    {
        Features = new CandidateFeatures { GenreSimilarity = .7, LanguageAffinity = affinity, HasAudioLanguageEvidence = known, HasSubtitleLanguageEvidence = false },
        Label = .8, GeneratedAtUtc = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };
}
