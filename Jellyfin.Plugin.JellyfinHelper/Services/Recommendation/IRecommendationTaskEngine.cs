using System;
using System.Collections.Generic;
using System.Threading;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;

/// <summary>Optional task-only observation and read-only generation; legacy engine entry points stay compatible.</summary>
internal interface IRecommendationTaskEngine
{
    /// <summary>Generates with explicit persistence policy and completed-work observations.</summary>
    /// <param name="maximum">Maximum recommendations per user.</param>
    /// <param name="persistGeneration">Whether to advance the durable batch counter.</param>
    /// <param name="progress">Generation progress.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The complete recommendation batch.</returns>
    IReadOnlyList<RecommendationResult> GenerateForTask(int maximum, bool persistGeneration, IProgress<double> progress, CancellationToken cancellationToken);

    /// <summary>Trains with observations without changing model admission decisions.</summary>
    /// <param name="previous">Previous complete recommendations.</param>
    /// <param name="progress">Training progress.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether training was accepted.</returns>
    bool TrainForTask(IReadOnlyList<RecommendationResult> previous, IProgress<double> progress, CancellationToken cancellationToken);
}
