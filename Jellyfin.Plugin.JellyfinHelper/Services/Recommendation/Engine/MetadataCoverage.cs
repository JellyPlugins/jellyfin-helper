using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

/// <summary>Two process-local last-selection frames; observes imputation without changing models, predictions or trend history.</summary>
public sealed class MetadataCoverage
{
    private static readonly double[] LowerMeans = Enumerable.Repeat(.25, CandidateFeatures.FeatureCount).ToArray();
    private static readonly double[] UpperMeans = Enumerable.Repeat(.75, CandidateFeatures.FeatureCount).ToArray();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CoverageFrame> _frames = new(StringComparer.Ordinal);

    internal void RecordLibrary(IEnumerable<CandidateFeatures> features) => Record("library-selection", features);

    internal void RecordDiscovery(IEnumerable<CandidateFeatures> features) => Record("discovery-selection", features);

    internal IReadOnlyList<CoverageFrame> Capture()
    {
        lock (_gate)
        {
            return _frames.Values.Select(frame => frame with { Raw = frame.Raw.ToArray(), Imputed = frame.Imputed.ToArray() }).OrderBy(frame => frame.Stage, StringComparer.Ordinal).ToArray();
        }
    }

    private void Record(string stage, IEnumerable<CandidateFeatures> features)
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
            feature.WriteForModel(lower, LowerMeans);
            feature.WriteForModel(upper, UpperMeans);
            for (var index = 0; index < missing.Length; index++)
            {
                missing[index] = Math.Abs(lower[index] - upper[index]) > 1e-12;
            }

            missing[(int)FeatureIndex.GenreCriticInteraction] |= missing[(int)FeatureIndex.GenreSimilarity] || missing[(int)FeatureIndex.CombinedCriticScore];
            missing[(int)FeatureIndex.GenreCollabInteraction] |= missing[(int)FeatureIndex.GenreSimilarity] || missing[(int)FeatureIndex.CollaborativeScore];
            missing[(int)FeatureIndex.PeopleGenreInteraction] |= missing[(int)FeatureIndex.PeopleSimilarity] || missing[(int)FeatureIndex.GenreSimilarity];
            missing[(int)FeatureIndex.RecencyCriticInteraction] |= missing[(int)FeatureIndex.RecencyScore] || missing[(int)FeatureIndex.CombinedCriticScore];
            for (var index = 0; index < missing.Length; index++)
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
