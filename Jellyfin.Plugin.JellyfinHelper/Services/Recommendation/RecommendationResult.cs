using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;

/// <summary>
///     Recommendation result for a single user containing their profile and recommended items.
/// </summary>
public sealed class RecommendationResult
{
    private DateTime _generatedAt = DateTime.UtcNow;

    /// <summary>
    ///     Gets or sets the user ID these recommendations belong to.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    ///     Gets or sets the user's display name.
    /// </summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the user's watch profile summary.
    /// </summary>
    public UserWatchProfile? Profile { get; set; }

    /// <summary>
    ///     Gets the recommended items sorted by score descending.
    /// </summary>
    public Collection<RecommendedItem> Recommendations { get; init; } = [];

    /// <summary>Gets a bounded private publication pool; normal API/cache serialization never exposes or rotates it.</summary>
    [JsonIgnore]
    internal IReadOnlyList<RecommendedItem>? PlaylistCandidates { get; init; }

    /// <summary>Gets the generation's bounded personal media mix, outside model scores and ordinary API responses.</summary>
    [JsonIgnore]
    internal double? PlaylistTargetSeriesShare { get; init; }

    /// <summary>Gets the generation's stable exploration seed for its private publication selection.</summary>
    [JsonIgnore]
    internal int? PlaylistSelectionSeed { get; init; }

    /// <summary>Gets or initializes bounded, unshown contrast candidates scored with this user's actual serve-time feature basis.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Collection<RecommendedItem>? TrainingContrasts { get; init; }

    /// <summary>Gets captured, bounded ranking diagnostics. Entries are unshown metadata, never independent feedback or training contrasts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CandidateRankingDiagnostics? RankingDiagnostics { get; init; }

    /// <summary>
    ///     Gets or sets the UTC timestamp when these recommendations were generated. Normalized to UTC on set to ensure consistency after JSON deserialization (mirrors GeneratedAt).
    /// </summary>
    public DateTime GeneratedAt
    {
        get => _generatedAt;
        set => _generatedAt = DateTimeNormalization.ToUtc(value);
    }

    /// <summary>
    ///     Gets or sets the name of the scoring strategy used to generate these recommendations.
    /// </summary>
    public string ScoringStrategy { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the i18n key for the scoring strategy name.
    /// </summary>
    public string ScoringStrategyKey { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the A/B test cohort name for this user's recommendations. Assigned by GetCohortName based on deterministic user-ID hashing.
    /// </summary>
    public string? Cohort { get; set; }
}
