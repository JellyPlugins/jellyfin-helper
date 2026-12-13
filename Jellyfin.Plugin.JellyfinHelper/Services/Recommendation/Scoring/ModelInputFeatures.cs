using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>Shared v6 model inputs, names and fitting-only missing-feature coordinates.</summary>
internal static class ModelInputFeatures
{
    internal const int FeatureCount = CandidateFeatures.FeatureCount;

    internal const int CurrentPolicyVersion = 1;

    internal static bool IsSupportedPolicy(int version) => version is 0 or CurrentPolicyVersion;

    internal static IReadOnlyList<string> Names(int count) => Array.AsReadOnly(Enumerable.Range(0, count).Select(Name).ToArray());

    internal static string Name(int index) => ScoringHelper.GetFeatureName((FeatureIndex)index);

    /// <summary>Creates detached shared priors for unavailable coordinates, never raw zero defaults for a missing rating.</summary>
    /// <returns>Exact v6 preprocessing defaults, independent of labels or observed outcomes.</returns>
    internal static double[] CreateImputationDefaults()
        => new CandidateFeatures { IsExternalCandidate = true, HasPeopleMetadata = false, HasRatingMetadata = false, HasPopularityMetadata = false }.ToModelVector(null);

    internal static void Write(CandidateFeatures features, double[] buffer, IReadOnlyList<double>? means, int count)
        => Write(features, buffer, means, count, 0);

    internal static void Write(CandidateFeatures features, double[] buffer, IReadOnlyList<double>? means, int count, int modelInputPolicyVersion)
    {
        if (count != FeatureCount)
        {
            throw new ArgumentException("Model inputs require the exact v6 feature count.", nameof(count));
        }

        features.WriteForModel(buffer, means, modelInputPolicyVersion);
    }

    internal static void WriteContext(CandidateFeatures features, double[] buffer, IReadOnlyList<double>? means)
    {
        for (var index = (int)FeatureIndex.ContentFitAffinity; index < FeatureCount; index++)
        {
            buffer[index] = Value(features, index) ?? (means?.Count == FeatureCount && double.IsFinite(means[index]) ? Math.Clamp(means[index], 0, 1) : 0);
        }
    }

    internal static double[] Vector(CandidateFeatures features, IReadOnlyList<double>? means, int count)
        => Vector(features, means, count, 0);

    internal static double[] Vector(CandidateFeatures features, IReadOnlyList<double>? means, int count, int modelInputPolicyVersion)
    {
        var vector = new double[count];
        Write(features, vector, means, count, modelInputPolicyVersion);
        return vector;
    }

    /// <summary>Imputes explicitly unknown numeric fields in model-owned vectors, never raw snapshots.</summary>
    /// <param name="features">Original prediction inputs.</param>
    /// <param name="buffer">The model-owned vector.</param>
    /// <param name="means">This predictor's fixed fitting coordinates.</param>
    internal static void WriteNumeric(CandidateFeatures features, double[] buffer, IReadOnlyList<double>? means)
    {
        if (features.FeatureDerivationVersion < 3 && !features.IsExternalCandidate)
        {
            return;
        }

        void Missing(bool? available, FeatureIndex coordinate)
        {
            if (available == false)
            {
                var index = (int)coordinate;
                buffer[index] = means?.Count == FeatureCount && double.IsFinite(means[index]) ? Math.Clamp(means[index], 0, 1) : .5;
            }
        }

        Missing(features.HasRatingMetadata, FeatureIndex.CombinedCriticScore);
        Missing(features.HasRecencyMetadata, FeatureIndex.RecencyScore);
        Missing(features.HasLibraryAddedMetadata, FeatureIndex.LibraryAddedRecency);
        Missing(features.HasYearMetadata, FeatureIndex.YearProximityScore);
        buffer[(int)FeatureIndex.GenreCriticInteraction] = features.GenreSimilarity * buffer[(int)FeatureIndex.CombinedCriticScore];
        buffer[(int)FeatureIndex.RecencyCriticInteraction] = buffer[(int)FeatureIndex.RecencyScore] * buffer[(int)FeatureIndex.CombinedCriticScore];
    }

    internal static double[]? CopyCompatiblePrior(double[]? prior, int priorPolicyVersion, int modelInputPolicyVersion)
    {
        if (!IsSupportedPolicy(priorPolicyVersion) || !IsSupportedPolicy(modelInputPolicyVersion))
        {
            throw new ArgumentException("Unsupported model-input preprocessing policy.");
        }

        var copy = prior is null ? null : (double[])prior.Clone();
        if (copy is { Length: FeatureCount } && priorPolicyVersion == 0 && modelInputPolicyVersion == CurrentPolicyVersion)
        {
            // Legacy popularity describes a different population, not missing local support.
            copy[(int)FeatureIndex.PopularityScore] = CreateImputationDefaults()[(int)FeatureIndex.PopularityScore];
        }

        return copy;
    }

    internal static double[] FitImputation(IReadOnlyList<TrainingExample> examples, IReadOnlyList<int> fitting, double[]? prior, int modelInputPolicyVersion = 0, int? priorPolicyVersion = null)
    {
        if (!IsSupportedPolicy(modelInputPolicyVersion))
        {
            throw new ArgumentException("Unsupported model-input preprocessing policy.", nameof(modelInputPolicyVersion));
        }

        prior = CopyCompatiblePrior(prior, priorPolicyVersion ?? modelInputPolicyVersion, modelInputPolicyVersion);
        var language = LanguageFeatureImputation.Fit(examples, fitting, prior) ?? prior;
        var credits = CreditFeatureImputation.Fit(examples, fitting, language) ?? language;
        var means = new double[FeatureCount];
        var defaults = CreateImputationDefaults();
        Array.Copy(credits is { Length: FeatureCount } ? credits : defaults, means, CandidateFeatures.FeatureCount);

        means[(int)FeatureIndex.CollaborativeScore] = FitCollaborativeMean(examples, fitting, prior, defaults[(int)FeatureIndex.CollaborativeScore]);

        if (modelInputPolicyVersion == 1)
        {
            means[(int)FeatureIndex.PopularityScore] = FitPopularityMean(examples, fitting, prior);
        }

        if (fitting.Any(index => examples[index].Features.FeatureDerivationVersion >= 3))
        {
            foreach (var coordinate in new[] { FeatureIndex.CombinedCriticScore, FeatureIndex.RecencyScore, FeatureIndex.LibraryAddedRecency, FeatureIndex.YearProximityScore })
            {
                var values = fitting.Order().Select(index => examples[index].Features).Where(features => NumericAvailable(features, coordinate) == true)
                    .Select(features => NumericValue(features, coordinate)).ToArray();
                means[(int)coordinate] = values.Length > 0 ? values.Average() : .5;
            }
        }

        foreach (var index in Enumerable.Range((int)FeatureIndex.ContentFitAffinity, 3))
        {
            var values = fitting.Order().Select(row => Value(examples[row].Features, index)).Where(value => value.HasValue).Select(value => value!.Value).ToArray();
            var fallback = prior is { Length: FeatureCount } ? prior[index] : 0;
            means[index] = values.Length > 0 ? values.Average() : fallback;
        }

        return means;
    }

    private static double FitPopularityMean(IReadOnlyList<TrainingExample> examples, IReadOnlyList<int> fitting, double[]? prior)
    {
        var values = fitting.Order().Select(index => examples[index].Features)
            .Where(features => !features.IsExternalCandidate && features.HasPopularityMetadata == true)
            .Select(features => features.PopularityScore).Where(double.IsFinite).ToArray();
        var index = (int)FeatureIndex.PopularityScore;
        var fallback = prior is { Length: FeatureCount } && double.IsFinite(prior[index]) ? Math.Clamp(prior[index], 0, 1) : 0;
        return values.Length > 0 ? values.Average() : fallback;
    }

    internal static void ApplyMissing(IReadOnlyList<TrainingExample> examples, double[][] vectors, double[] means, int modelInputPolicyVersion = 0)
    {
        for (var index = 0; index < examples.Count; index++)
        {
            // Fold-owned raw vectors must use all of inference's missing-field
            // replacements and derived interactions before standardization.
            Write(examples[index].Features, vectors[index], means, FeatureCount, modelInputPolicyVersion);
        }
    }

    private static double FitCollaborativeMean(IReadOnlyList<TrainingExample> examples, IReadOnlyList<int> fitting, double[]? prior, double defaultValue)
    {
        var collaborativeIndex = (int)FeatureIndex.CollaborativeScore;
        var collaborativeValues = fitting.Order().Select(index => examples[index].Features)
            .Where(features => features.FeatureDerivationVersion >= 3
                && (!features.IsExternalCandidate || features.IsExternalFeatureKnown(FeatureIndex.CollaborativeScore)))
            .Select(features => features.CollaborativeScore).Where(double.IsFinite).ToArray();
        // Local zero support is measured evidence; external placeholders must not preserve an arbitrary warm-start prior.
        var collaborativePrior = prior is { Length: FeatureCount } && prior[collaborativeIndex] is >= 0 and <= 1
            ? prior[collaborativeIndex]
            : defaultValue;
        return collaborativeValues.Length > 0 ? collaborativeValues.Average() : collaborativePrior;
    }

    private static double? Value(CandidateFeatures features, int index) => index switch
    {
        38 => features.ContentFitAffinity,
        39 => features.HasContentMetadata == true ? features.ContentFitSupport ?? 0 : features.ContentFitSupport,
        40 => features.HasContentMetadata == true ? features.AudienceMismatch ?? 0 : features.AudienceMismatch,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    private static bool? NumericAvailable(CandidateFeatures features, FeatureIndex coordinate) => coordinate switch
    {
        FeatureIndex.CombinedCriticScore => features.HasRatingMetadata,
        FeatureIndex.RecencyScore => features.HasRecencyMetadata,
        FeatureIndex.LibraryAddedRecency => features.HasLibraryAddedMetadata,
        _ => features.HasYearMetadata
    };

    private static double NumericValue(CandidateFeatures features, FeatureIndex coordinate) => coordinate switch
    {
        FeatureIndex.CombinedCriticScore => features.CombinedCriticScore,
        FeatureIndex.RecencyScore => features.RecencyScore,
        FeatureIndex.LibraryAddedRecency => features.LibraryAddedRecency,
        _ => features.YearProximityScore
    };
}
