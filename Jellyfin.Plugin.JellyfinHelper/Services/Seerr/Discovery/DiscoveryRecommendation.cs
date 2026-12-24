using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>
///     A single discovery recommendation for a user - represents a media item
///     not yet in the library that the user would likely enjoy.
/// </summary>
public sealed class DiscoveryRecommendation
{
    /// <summary>Gets or sets the raw features captured when this candidate was scored.</summary>
    public CandidateFeatures? ScoringFeatures { get; set; }

    /// <summary>Gets or initializes the server-owned acquisition route, never inferred from provider metadata.</summary>
    public PredictionOrigin? PredictionOrigin { get; init; }

    /// <summary>Gets or sets immutable provider metadata captured with this prediction, not fetched when feedback arrives.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.TitleMetadataSnapshot? TitleMetadata { get; set; }

    /// <summary>Gets or sets the verified Jellyfin-scale certification score; null means unknown, never child-safe.</summary>
    public int? CertificationScore { get; set; }

    /// <summary>Gets or sets the country-policy context that verified the cached rating; null means legacy/unverified.</summary>
    public string? CertificationPolicyCountry { get; set; }

    /// <summary>Gets or sets a value indicating whether the score contains personal evidence rather than a metadata-only prior.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool IsPersonalized { get; set; } = true;

    /// <summary>Gets or sets the stable provider collection identity used only to limit repetitive suggestions.</summary>
    public int TmdbCollectionId { get; set; }

    /// <summary>
    ///     Gets or sets the TMDb ID of the recommended item.
    /// </summary>
    public int TmdbId { get; set; }

    /// <summary>
    ///     Gets or sets the media type ("movie" or "tv").
    /// </summary>
    public string MediaType { get; set; } = "movie";

    /// <summary>Gets or sets the IMDb id from the title's verified Seerr record. For recognising the title only; not prediction evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImdbId { get; set; }

    /// <summary>Gets or sets the TVDB id from the title's verified Seerr record. For recognising the title only; not prediction evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TvdbId { get; set; }

    /// <summary>
    ///     Gets or sets the display title.
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the production year.
    /// </summary>
    public int? Year { get; set; }

    /// <summary>
    ///     Gets or sets the computed recommendation score (0-1). Clamped to valid range.
    /// </summary>
    public double Score
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;
    }

    /// <summary>
    ///     Gets or sets the human-readable reason text (fallback when i18n key is not available).
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the i18n key for the reason text.
    /// </summary>
    public string ReasonKey { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets related information for reason text placeholders (e.g. person name, genre name).
    /// </summary>
    public string? RelatedInfo { get; set; }

    /// <summary>
    ///     Gets or sets the list of genre names.
    /// </summary>
    public IReadOnlyList<string> Genres { get; set; } = [];

    /// <summary>
    ///     Gets or sets the TMDb community rating (0-10). Clamped to valid range.
    /// </summary>
    public double TmdbRating
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 0.0, 10.0) : 0.0;
    }

    /// <summary>Gets or sets rating availability captured with this prediction; null is unknown legacy provenance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasRatingMetadata { get; set; }

    /// <summary>Gets or sets popularity availability captured with this prediction.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasPopularityMetadata { get; set; }

    /// <summary>
    ///     Gets or sets the poster path (relative to TMDb CDN).
    /// </summary>
    public string? PosterPath { get; set; }

    /// <summary>
    ///     Gets or sets the short overview/description of the media item (1-3 sentences).
    /// </summary>
    public string? Overview { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether this item has already been requested in Seerr.
    /// </summary>
    public bool AlreadyRequested { get; set; }

    /// <summary>Gets or sets a value indicating whether the selected title's Seerr status was checked during generation. This is not a Request permission or an age certification.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool AvailabilityVerified { get; set; }

    /// <summary>
    ///     Gets or sets the Trakt URL slug for linking to the canonical trakt.tv page. Null for non-Trakt
    ///     sources or when Trakt returned no slug; the frontend renders no Trakt link then.
    /// </summary>
    public string? TraktSlug { get; set; }

    /// <summary>Gets or sets the title's path on simkl.com; null for titles from other sources.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SimklPath { get; set; }

    /// <summary>
    ///     Gets or sets the source-assigned rank (0-based, lower is better) when the recommendation came from an
    ///     external source that supplies its own ordering (e.g. Trakt). Lets a rank-based tab preserve the
    ///     source's order instead of sorting by <see cref="Score"/>. Null for score-ordered (local) results.
    /// </summary>
    [JsonIgnore]
    public int? SourceRank { get; set; }

    /// <summary>
    ///     Gets or sets the known people (actors/directors) from credits enrichment. Excluded from JSON serialization to the frontend (not needed for display).
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string>? KnownPeople { get; set; }

    /// <summary>
    ///     Gets or sets the raw TMDb popularity value at the time of discovery.
    /// </summary>
    public double Popularity
    {
        get;
        set => field = double.IsFinite(value) && value > 0 ? value : 0.0;
    }

    /// <summary>
    ///     Returns a detached copy, including independent metadata collections and raw feature signals.
    /// </summary>
    /// <returns>A detached copy of this <see cref="DiscoveryRecommendation"/>.</returns>
    public DiscoveryRecommendation Clone() => new()
    {
        PredictionOrigin = PredictionOrigin,
        TmdbId = TmdbId,
        MediaType = MediaType,
        ImdbId = ImdbId,
        TvdbId = TvdbId,
        Title = Title,
        Year = Year,
        Score = Score,
        Reason = Reason,
        ReasonKey = ReasonKey,
        RelatedInfo = RelatedInfo,
        Genres = Genres?.ToArray() ?? [],
        TmdbRating = TmdbRating,
        HasRatingMetadata = HasRatingMetadata,
        HasPopularityMetadata = HasPopularityMetadata,
        PosterPath = PosterPath,
        Overview = Overview,
        AlreadyRequested = AlreadyRequested,
        AvailabilityVerified = AvailabilityVerified,
        KnownPeople = KnownPeople?.ToArray(),
        Popularity = Popularity,
        TraktSlug = TraktSlug,
        SimklPath = SimklPath,
        SourceRank = SourceRank,
        ScoringFeatures = ScoringFeatures?.Copy(),
        TitleMetadata = TitleMetadata,
        CertificationScore = CertificationScore,
        CertificationPolicyCountry = CertificationPolicyCountry,
        IsPersonalized = IsPersonalized,
        TmdbCollectionId = TmdbCollectionId,
    };
}
