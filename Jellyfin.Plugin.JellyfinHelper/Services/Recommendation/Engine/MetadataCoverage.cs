using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using CoverageComponent = (System.Collections.Generic.List<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.CandidateFeatures> Features, int? Policy, int InputCount);

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

/// <summary>Bounded process-local selection/component frames; observes imputation without changing models, predictions or trend history.</summary>
public sealed class MetadataCoverage
{
    private static readonly double[] LowerMeans = Enumerable.Repeat(.25, CandidateFeatures.FeatureCount).ToArray();
    private static readonly double[] UpperMeans = Enumerable.Repeat(.75, CandidateFeatures.FeatureCount).ToArray();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CoverageFrame> _frames = new(StringComparer.Ordinal);

    internal void RecordLibrary(IEnumerable<CandidateFeatures> features, int modelInputPolicyVersion = 1) => Record("library-selection", features, modelInputPolicyVersion);

    internal void RecordDiscovery(IEnumerable<CandidateFeatures> features, int modelInputPolicyVersion = 1) => Record("discovery-selection", features, modelInputPolicyVersion);

    internal void RecordLibrarySelections(IEnumerable<(IReadOnlyList<CandidateFeatures> Features, IScoringStrategy? Strategy)> selections)
        => RecordSelections("library-selection", selections);

    internal void RecordDiscoverySelection(IEnumerable<CandidateFeatures> features, IScoringStrategy? strategy)
        => RecordSelections("discovery-selection", [(features.ToArray(), strategy)]);

    internal void RecordDiscoverySelections(IEnumerable<(IReadOnlyList<CandidateFeatures> Features, IScoringStrategy? Strategy)> selections)
        => RecordSelections("discovery-selection", selections);

    private void RecordSelections(string prefix, IEnumerable<(IReadOnlyList<CandidateFeatures> Features, IScoringStrategy? Strategy)> selections)
    {
        var components = new Dictionary<string, CoverageComponent>(StringComparer.Ordinal);
        foreach (var selection in selections)
        {
            if (selection.Strategy is EnsembleScoringStrategy.ServingScorer scorer)
            {
                AddScorerComponents(components, prefix, selection.Features, scorer);
            }
            else
            {
                AddComponent(components, prefix, selection.Strategy is null or HeuristicScoringStrategy ? "heuristic" : "unreported", null, selection.Features);
            }
        }

        lock (_gate)
        {
            foreach (var stage in _frames.Keys.Where(stage => stage == prefix || stage.StartsWith(prefix + ":", StringComparison.Ordinal)).ToArray())
            {
                _frames.Remove(stage);
            }

            foreach (var component in components)
            {
                PublishComponent(component.Key, component.Value);
            }
        }
    }

    private static void AddComponent(Dictionary<string, CoverageComponent> components, string prefix, string component, int? policy, IReadOnlyList<CandidateFeatures> features, int inputCount = CandidateFeatures.FeatureCount)
    {
        var stage = prefix + ":" + component + (policy.HasValue ? "-policy" + policy.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);
        if (policy.HasValue && inputCount != CandidateFeatures.FeatureCount)
        {
            stage += "-inputs" + inputCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!components.TryGetValue(stage, out var entry))
        {
            entry = ([], policy, inputCount);
            components.Add(stage, entry);
        }

        entry.Features.AddRange(features);
    }

    private static void AddScorerComponents(Dictionary<string, CoverageComponent> components, string prefix, IReadOnlyList<CandidateFeatures> features, EnsembleScoringStrategy.ServingScorer scorer)
    {
        var learnedFeatures = features.Where(feature => scorer.LearnedParticipatesIn(feature.FeatureDerivationVersion, 0)).ToArray();
        var neuralFeatures = features.Where(feature => scorer.NeuralParticipatesIn(feature.FeatureDerivationVersion, 0)).ToArray();
        if (learnedFeatures.Length > 0 && scorer.LearnedModelInputPolicyVersion is { } learned)
        {
            AddComponent(components, prefix, "learned", learned, learnedFeatures, scorer.LearnedInputFeatureCount.GetValueOrDefault());
        }

        if (neuralFeatures.Length > 0 && scorer.NeuralModelInputPolicyVersion is { } neural)
        {
            AddComponent(components, prefix, "neural", neural, neuralFeatures, scorer.NeuralInputFeatureCount.GetValueOrDefault());
        }

        var heuristicFeatures = features.Where(feature => !scorer.LearnedParticipatesIn(feature.FeatureDerivationVersion, 0)
            && !scorer.NeuralParticipatesIn(feature.FeatureDerivationVersion, 0)).ToArray();
        if (heuristicFeatures.Length > 0 || features.Count == 0)
        {
            AddComponent(components, prefix, "heuristic", null, heuristicFeatures);
        }
    }

    private void PublishComponent(string stage, CoverageComponent component)
    {
        if (component.Policy is { } policy)
        {
            Record(stage, component.Features, policy, component.InputCount);
            return;
        }

        var features = component.Features;
        var raw = Enumerable.Repeat(stage.EndsWith(":heuristic", StringComparison.Ordinal) ? features.Count : 0, CandidateFeatures.FeatureCount).ToArray();
        _frames[stage] = new(stage, features.Count, features.Count(feature => feature.FeatureDerivationVersion != CandidateFeatures.CurrentFeatureDerivationVersion), DateTime.UtcNow, raw, new int[CandidateFeatures.FeatureCount]);
    }

    internal IReadOnlyList<CoverageFrame> Capture()
    {
        lock (_gate)
        {
            return _frames.Values.Select(frame => frame with { Raw = frame.Raw.ToArray(), Imputed = frame.Imputed.ToArray() }).OrderBy(frame => frame.Stage, StringComparer.Ordinal).ToArray();
        }
    }

    private void Record(string stage, IEnumerable<CandidateFeatures> features, int modelInputPolicyVersion, int inputFeatureCount = CandidateFeatures.FeatureCount)
    {
        var raw = new int[CandidateFeatures.FeatureCount];
        var imputed = new int[CandidateFeatures.FeatureCount];
        var lower = new double[CandidateFeatures.FeatureCount];
        var upper = new double[CandidateFeatures.FeatureCount];
        var missing = new bool[CandidateFeatures.FeatureCount];
        var vectors = 0;
        var legacy = 0;
        foreach (var feature in features)
        {
            feature.WriteForModel(lower, LowerMeans, modelInputPolicyVersion);
            feature.WriteForModel(upper, UpperMeans, modelInputPolicyVersion);
            for (var index = 0; index < inputFeatureCount; index++)
            {
                missing[index] = Math.Abs(lower[index] - upper[index]) > 1e-12;
            }

            missing[(int)FeatureIndex.GenreCriticInteraction] |= missing[(int)FeatureIndex.GenreSimilarity] || missing[(int)FeatureIndex.CombinedCriticScore];
            missing[(int)FeatureIndex.GenreCollabInteraction] |= missing[(int)FeatureIndex.GenreSimilarity] || missing[(int)FeatureIndex.CollaborativeScore];
            missing[(int)FeatureIndex.PeopleGenreInteraction] |= missing[(int)FeatureIndex.PeopleSimilarity] || missing[(int)FeatureIndex.GenreSimilarity];
            missing[(int)FeatureIndex.RecencyCriticInteraction] |= missing[(int)FeatureIndex.RecencyScore] || missing[(int)FeatureIndex.CombinedCriticScore];
            for (var index = 0; index < inputFeatureCount; index++)
            {
                if (missing[index])
                {
                    imputed[index]++;
                }
                else
                {
                    raw[index]++;
                }
            }

            vectors++;
            if (feature.FeatureDerivationVersion != CandidateFeatures.CurrentFeatureDerivationVersion)
            {
                legacy++;
            }
        }

        lock (_gate)
        {
            _frames[stage] = new(stage, vectors, legacy, DateTime.UtcNow, raw, imputed);
        }
    }

    internal sealed record CoverageFrame(string Stage, int Vectors, int LegacyVectors, DateTime CapturedAtUtc, IReadOnlyList<int> Raw, IReadOnlyList<int> Imputed);
}
