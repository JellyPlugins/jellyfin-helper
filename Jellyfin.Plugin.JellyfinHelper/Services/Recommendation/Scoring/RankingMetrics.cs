using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>
///     Ranking-based evaluation metrics for recommendation quality. Unlike MSE which penalizes inexact score predictions, these metrics measure what actually matters: whether the items the user likes appear in the top K results.
/// </summary>
internal static class RankingMetrics
{
    /// <summary>Default K for top-K metrics. The plugin recommends ~20 items; K=10 tests the top half.</summary>
    internal const int DefaultK = 10;

    /// <summary>Default relevance threshold. Training labels > this are considered "relevant" (user liked/watched).</summary>
    internal const double DefaultRelevanceThreshold = 0.5;

    /// <summary>Tie-aware ranking policy, separate from feature derivation and acceptance reservation identities.</summary>
    internal const int PolicyVersion = 3;

    /// <summary>
    ///     Computes Precision@K: the fraction of the top-K predicted items that are actually relevant.
    /// </summary>
    /// <param name="predictedScores">Model-predicted scores for each example.</param>
    /// <param name="labels">Ground-truth labels for each example.</param>
    /// <param name="k">Number of top items to consider.</param>
    /// <param name="relevanceThreshold">Label threshold above which an item is considered relevant.</param>
    /// <returns>Precision@K in [0, 1], or 0 if K is 0 or no examples.</returns>
    internal static double ComputePrecisionAtK(
        double[] predictedScores,
        double[] labels,
        int k = DefaultK,
        double relevanceThreshold = DefaultRelevanceThreshold)
    {
        if (predictedScores.Length == 0 || k <= 0)
        {
            return 0.0;
        }

        ValidateArrayLengths(predictedScores, labels);

        var effectiveK = Math.Min(k, predictedScores.Length);
        var relevantInTopK = ExpectedRelevantAtK(predictedScores, labels, effectiveK, relevanceThreshold);

        return relevantInTopK / effectiveK;
    }

    /// <summary>
    ///     Computes Recall@K: the fraction of all relevant items that appear in the top-K predictions.
    /// </summary>
    /// <param name="predictedScores">Model-predicted scores for each example.</param>
    /// <param name="labels">Ground-truth labels for each example.</param>
    /// <param name="k">Number of top items to consider.</param>
    /// <param name="relevanceThreshold">Label threshold above which an item is considered relevant.</param>
    /// <returns>Recall@K in [0, 1], or 0 if no relevant items exist.</returns>
    internal static double ComputeRecallAtK(
        double[] predictedScores,
        double[] labels,
        int k = DefaultK,
        double relevanceThreshold = DefaultRelevanceThreshold)
    {
        if (predictedScores.Length == 0 || k <= 0)
        {
            return 0.0;
        }

        ValidateArrayLengths(predictedScores, labels);

        var totalRelevant = 0;
        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] > relevanceThreshold)
            {
                totalRelevant++;
            }
        }

        if (totalRelevant == 0)
        {
            return 0.0;
        }

        var effectiveK = Math.Min(k, predictedScores.Length);
        var relevantInTopK = ExpectedRelevantAtK(predictedScores, labels, effectiveK, relevanceThreshold);

        return relevantInTopK / totalRelevant;
    }

    /// <summary>
    ///     Computes NDCG@K (Normalized Discounted Cumulative Gain): measures ranking quality by rewarding relevant items that appear earlier in the list.
    /// </summary>
    /// <param name="predictedScores">Model-predicted scores for each example.</param>
    /// <param name="labels">Ground-truth labels (gains) for each example.</param>
    /// <param name="k">Number of top items to consider.</param>
    /// <returns>NDCG@K in [0, 1], or 0 if no gain exists in the dataset.</returns>
    internal static double ComputeNdcgAtK(
        double[] predictedScores,
        double[] labels,
        int k = DefaultK)
    {
        if (predictedScores.Length == 0 || k <= 0)
        {
            return 0.0;
        }

        ValidateArrayLengths(predictedScores, labels);

        var effectiveK = Math.Min(k, predictedScores.Length);

        var dcg = 0.0;
        foreach (var (start, indices) in ScoreTieGroups(predictedScores))
        {
            if (start >= effectiveK)
            {
                break;
            }

            // Every item in a tied block has the same probability of occupying each slot,
            // including when the block crosses K. Identity order is not discrimination.
            var gains = indices.Select(index => Math.Pow(2.0, labels[index]) - 1.0).OrderBy(gain => gain).ToArray();
            var meanGain = gains[0] + (gains.Sum(gain => gain - gains[0]) / gains.Length);
            for (var rank = start; rank < Math.Min(start + indices.Length, effectiveK); rank++)
            {
                dcg += meanGain / Math.Log2(rank + 2.0);
            }
        }

        // IDCG@K: ideal DCG with labels sorted descending (best possible ranking)
        var sortedLabels = new double[labels.Length];
        Array.Copy(labels, sortedLabels, labels.Length);
        Array.Sort(sortedLabels, (a, b) => b.CompareTo(a));

        var idcg = 0.0;
        for (var rank = 0; rank < effectiveK; rank++)
        {
            var gain = Math.Pow(2.0, sortedLabels[rank]) - 1.0;
            idcg += gain / Math.Log2(rank + 2.0);
        }

        return idcg > 0 ? dcg / idcg : 0.0;
    }

    /// <summary>
    ///     Computes ranking metrics averaged per user so each user contributes equally regardless of library size.
    /// </summary>
    /// <param name="examples">Training examples with features and labels.</param>
    /// <param name="strategy">The scoring strategy to evaluate.</param>
    /// <param name="k">Number of top items to consider.</param>
    /// <param name="relevanceThreshold">Label threshold for Precision/Recall.</param>
    /// <returns>A tuple of (Precision@K, Recall@K, NDCG@K).</returns>
    internal static (double PrecisionAtK, double RecallAtK, double NdcgAtK) ComputeAll(
        IReadOnlyList<TrainingExample> examples,
        IScoringStrategy strategy,
        int k = DefaultK,
        double relevanceThreshold = DefaultRelevanceThreshold)
    {
        if (examples.Count == 0)
        {
            return (0.0, 0.0, 0.0);
        }

        // Group by user so precision reflects per-user top K rather than a global pool.
        // Examples without a user id collapse into a single Guid.Empty group so they still
        // contribute; a cache mixing legacy user-less examples with per-user ones would
        // otherwise measure only the per-user subset and bias the metrics.
        var groups = examples.GroupBy(e => e.UserId);
        var totalP = 0.0;
        var totalR = 0.0;
        var totalN = 0.0;
        var groupCount = 0;

        foreach (var list in groups.Select(group => group.ToList()))
        {
            var preds = new double[list.Count];
            var labs = new double[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                preds[i] = strategy.Score(list[i].Features);
                labs[i] = list[i].Label;
            }

            totalP += ComputePrecisionAtK(preds, labs, k, relevanceThreshold);
            totalR += ComputeRecallAtK(preds, labs, k, relevanceThreshold);
            totalN += ComputeNdcgAtK(preds, labs, k);
            groupCount++;
        }

        return groupCount == 0
            ? (0.0, 0.0, 0.0)
            : (totalP / groupCount, totalR / groupCount, totalN / groupCount);
    }

    /// <summary>
    ///     Computes all ranking metrics from pre-computed prediction and label arrays.
    ///     Used when predictions are already available (avoids re-scoring).
    /// </summary>
    /// <param name="predictions">Pre-computed predicted scores.</param>
    /// <param name="labels">Ground-truth labels.</param>
    /// <param name="k">Number of top items to consider.</param>
    /// <param name="relevanceThreshold">Label threshold for Precision/Recall.</param>
    /// <returns>A tuple of (Precision@K, Recall@K, NDCG@K).</returns>
    internal static (double PrecisionAtK, double RecallAtK, double NdcgAtK) ComputeAllFromArrays(
        double[] predictions,
        double[] labels,
        int k = DefaultK,
        double relevanceThreshold = DefaultRelevanceThreshold)
    {
        return (
            ComputePrecisionAtK(predictions, labels, k, relevanceThreshold),
            ComputeRecallAtK(predictions, labels, k, relevanceThreshold),
            ComputeNdcgAtK(predictions, labels, k));
    }

    /// <summary>
    ///     Validates that prediction and label arrays have matching lengths.
    /// </summary>
    private static void ValidateArrayLengths(double[] predictedScores, double[] labels)
    {
        if (labels.Length != predictedScores.Length)
        {
            throw new ArgumentException(
                $"labels length ({labels.Length}) must match predictedScores length ({predictedScores.Length}).",
                nameof(labels));
        }
    }

    private static double ExpectedRelevantAtK(double[] scores, double[] labels, int k, double threshold)
    {
        var relevant = 0.0;
        foreach (var (start, indices) in ScoreTieGroups(scores))
        {
            if (start >= k)
            {
                break;
            }

            var slots = Math.Min(indices.Length, k - start);
            relevant += (double)slots * indices.Count(index => labels[index] > threshold) / indices.Length;
        }

        return relevant;
    }

    private static IEnumerable<(int Start, int[] Indices)> ScoreTieGroups(double[] scores)
    {
        var start = 0;
        foreach (var group in Enumerable.Range(0, scores.Length).GroupBy(index => scores[index]).OrderByDescending(group => group.Key))
        {
            var indices = group.ToArray();
            yield return (start, indices);
            start += indices.Length;
        }
    }
}
