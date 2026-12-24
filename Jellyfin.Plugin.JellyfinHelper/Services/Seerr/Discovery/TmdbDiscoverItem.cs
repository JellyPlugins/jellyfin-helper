using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>
///     A single result from TMDb discover/search via Seerr.
/// </summary>
internal sealed class TmdbDiscoverItem
{
    private List<int> _genreIds = [];
    private List<int>? _independentGenreIds;
    private IReadOnlyList<string>? _independentSourceGenres;
    private IReadOnlyList<string>? _projectedSourceGenres;
    private IReadOnlyList<string>? _sourceGenres;

    /// <summary>Gets or sets the server-owned acquisition route; provider JSON cannot assert it.</summary>
    [JsonIgnore]
    public PredictionOrigin? PredictionOrigin { get; set; }

    /// <summary>
    ///     Gets or sets the TMDb ID.
    /// </summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>
    ///     Gets or sets the media type ("movie" or "tv").
    /// </summary>
    [JsonPropertyName("mediaType")]
    public string MediaType { get; set; } = "movie";

    /// <summary>
    ///     Gets or sets the movie title (null for TV).
    /// </summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>
    ///     Gets or sets the TV series name (null for movies).
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>
    ///     Gets the display title, preferring Title over Name.
    /// </summary>
    [JsonIgnore]
    public string DisplayTitle => Title ?? Name ?? "Unknown";

    /// <summary>
    ///     Gets or sets the TMDb genre IDs. Setter null-coalesces to empty list to prevent NullReferenceException when JSON deserialization yields a null value for this field.
    /// </summary>
    [JsonPropertyName("genreIds")]
    public List<int> GenreIds
    {
        get
        {
            return _genreIds;
        }

        set
        {
            _genreIds = value ?? [];
            _independentGenreIds = null;
        }
    }

    internal bool HasIndependentGenreIds => (_independentGenreIds ?? _genreIds).Count > 0;

    /// <summary>
    ///     Gets or sets the observed vote score; missing or invalid source values remain unavailable.
    /// </summary>
    [JsonPropertyName("voteAverage")]
    public double? VoteAverageValue
    {
        get;
        set => field = value is { } number && double.IsFinite(number) && number >= 0 ? number : null;
    }

    /// <summary>Gets or sets the compatible numeric projection without making absence a known zero.</summary>
    [JsonIgnore]
    public double VoteAverage { get => VoteAverageValue.GetValueOrDefault(); set => VoteAverageValue = value; }

    /// <summary>Gets a value indicating whether a finite non-negative rating was actually supplied.</summary>
    [JsonIgnore]
    public bool HasRatingMetadata => VoteAverageValue.HasValue;

    /// <summary>
    ///     Gets or sets observed popularity; explicit zero is distinct from unavailable metadata.
    /// </summary>
    [JsonPropertyName("popularity")]
    public double? PopularityValue
    {
        get;
        set => field = value is { } number && double.IsFinite(number) && number >= 0 ? number : null;
    }

    /// <summary>Gets or sets the compatible numeric popularity projection.</summary>
    [JsonIgnore]
    public double Popularity { get => PopularityValue.GetValueOrDefault(); set => PopularityValue = value; }

    /// <summary>Gets a value indicating whether finite non-negative popularity was actually supplied.</summary>
    [JsonIgnore]
    public bool HasPopularityMetadata => PopularityValue.HasValue;

    /// <summary>
    ///     Gets or sets the movie release date.
    ///     Uses a custom converter to handle empty strings from TMDb/Seerr gracefully.
    /// </summary>
    [JsonPropertyName("releaseDate")]
    [JsonConverter(typeof(NullableDateTimeConverter))]
    public DateTime? ReleaseDate { get; set; }

    /// <summary>
    ///     Gets or sets the TV first air date.
    ///     Uses a custom converter to handle empty strings from TMDb/Seerr gracefully.
    /// </summary>
    [JsonPropertyName("firstAirDate")]
    [JsonConverter(typeof(NullableDateTimeConverter))]
    public DateTime? FirstAirDate { get; set; }

    /// <summary>
    ///     Gets the effective release date, preferring ReleaseDate over FirstAirDate.
    /// </summary>
    [JsonIgnore]
    public DateTime? EffectiveReleaseDate => ReleaseDate ?? FirstAirDate;

    /// <summary>Gets or sets a value indicating whether the source supplied only a year, not an actual release date.</summary>
    [JsonIgnore]
    public bool ReleaseDateFromYear { get; set; }

    /// <summary>Gets or sets a supplied production year without claiming release-date precision.</summary>
    [JsonIgnore]
    public int? SourceYear { get; set; }

    /// <summary>
    ///     Gets or sets the poster path (relative to TMDb CDN).
    /// </summary>
    [JsonPropertyName("posterPath")]
    public string? PosterPath { get; set; }

    /// <summary>
    ///     Gets or sets the overview/description.
    /// </summary>
    [JsonPropertyName("overview")]
    public string? Overview { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether this is adult content.
    ///     TMDb marks explicit adult content with this flag.
    /// </summary>
    [JsonPropertyName("adult")]
    public bool Adult { get; set; }

    /// <summary>Gets or sets a verified Jellyfin-scale certification score obtained from detailed provider metadata.</summary>
    [JsonIgnore]
    public int? CertificationScore { get; set; }

    /// <summary>Gets or sets the country-policy context of the verified provider rating.</summary>
    [JsonIgnore]
    public string? CertificationPolicyCountry { get; set; }

    /// <summary>
    ///     Gets or sets the Seerr media availability info, present when Seerr already tracks this title.
    ///     Null for titles Seerr has never seen.
    /// </summary>
    [JsonPropertyName("mediaInfo")]
    public TmdbDiscoverMediaInfo? MediaInfo { get; set; }

    /// <summary>
    ///     Gets a value indicating whether Seerr reports this title as already partially or fully
    ///     available in the library.
    /// </summary>
    [JsonIgnore]
    public bool IsAlreadyAvailable =>
        MediaInfo is not null
        && (MediaInfo.Status == SeerrMediaStatus.PartiallyAvailable
            || MediaInfo.Status == SeerrMediaStatus.Available);

    /// <summary>
    ///     Gets or sets known people names (populated from search results where cast data is embedded).
    /// </summary>
    [JsonIgnore]
    public List<string>? KnownPeople { get; set; }

    /// <summary>Gets or sets immutable observed credits with provider-person identities and field acquisition.</summary>
    [JsonIgnore]
    public Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.CreditMetadataSnapshot? Credits { get; set; }

    /// <summary>Gets or sets the collection identity supplied by a movie detail response.</summary>
    [JsonIgnore]
    public int CollectionId { get; set; }

    /// <summary>Gets or sets the localized provider collection label, used only as a legacy fallback.</summary>
    [JsonIgnore]
    public string? CollectionName { get; set; }

    /// <summary>Gets or sets a value indicating whether the provider confirmed collection metadata.</summary>
    [JsonIgnore]
    public bool HasCollectionMetadata { get; set; }

    /// <summary>Gets or sets provider keywords; null means unknown, empty means known to be empty.</summary>
    [JsonIgnore]
    public List<string>? KnownKeywords { get; set; }

    /// <summary>Gets or sets optional external-source genre labels, separate from provider keyword evidence.</summary>
    [JsonIgnore]
    public IReadOnlyList<string>? SourceGenres
    {
        get
        {
            return _sourceGenres;
        }

        set
        {
            _independentSourceGenres = value?.ToArray();
            _sourceGenres = CombinedSourceGenres();
        }
    }

    /// <summary>Gets or sets structured title metadata, independent of availability and parental certification.</summary>
    [JsonIgnore]
    public Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.TitleMetadataSnapshot? TitleMetadata { get; set; }

    /// <summary>Gets or sets the isolated Seerr observation before cross-provider combination.</summary>
    internal Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.TitleMetadataSnapshot? SeerrTitleMetadata { get; set; }

    /// <summary>Gets or sets provider production companies; null means unknown.</summary>
    [JsonIgnore]
    public List<string>? KnownStudios { get; set; }

    /// <summary>Gets or sets a value indicating whether this pass already attempted the shared detail request.</summary>
    [JsonIgnore]
    public bool MetadataFetchAttempted { get; set; }

    /// <summary>Gets or sets a value indicating whether the attempted request supplied valid detail metadata.</summary>
    [JsonIgnore]
    public bool MetadataFetchSucceeded { get; set; }

    /// <summary>Gets or sets a value indicating whether local admission deferred this acquisition, distinct from an observed provider failure.</summary>
    [JsonIgnore]
    public bool MetadataFetchLocallyDeferred { get; set; }

    /// <summary>
    ///     Gets or sets the Trakt URL slug, carried through from external candidates so recommendations can
    ///     link to the canonical trakt.tv page. Never serialized: it is internal pipeline state.
    /// </summary>
    [JsonIgnore]
    public string? TraktSlug { get; set; }

    /// <summary>Gets or sets the title's path on simkl.com, carried through from external candidates.</summary>
    [JsonIgnore]
    public string? SimklPath { get; set; }

    /// <summary>Gets or sets the IMDb id that Seerr's own detail record must have, or null when any will do.</summary>
    [JsonIgnore]
    public string? RequiredImdbId { get; set; }

    /// <summary>
    ///     Gets or sets the source-assigned rank (0-based, lower is better) carried through from external
    ///     candidates so a rank-based pipeline can order by the source's own ranking instead of local score.
    ///     Never serialized: it is internal pipeline state.
    /// </summary>
    [JsonIgnore]
    public int? SourceRank { get; set; }

    /// <summary>Gets or sets the personal seed-title retrieval lane, never a keyword match, outcome or score bonus.</summary>
    [JsonIgnore]
    public string? PersonalSeedKey { get; set; }

    /// <summary>Replaces provider projections without losing the original discover-list evidence on expiry.</summary>
    /// <param name="genres">Validated metadata IDs; empty clears, null restores the independent input.</param>
    internal void ProjectGenreIds(IEnumerable<int>? genres)
    {
        _independentGenreIds ??= _genreIds.ToList();
        _genreIds = genres?.Distinct().ToList() ?? _independentGenreIds.ToList();
    }

    /// <summary>Replaces only metadata-derived labels; overlapping independent source labels retain their provenance.</summary>
    /// <param name="genres">Labels from the currently accepted metadata observations, or null when rejected.</param>
    internal void ProjectSourceGenres(IEnumerable<string>? genres)
    {
        _projectedSourceGenres = genres?.ToArray();
        _sourceGenres = CombinedSourceGenres();
    }

    private string[]? CombinedSourceGenres()
        => _independentSourceGenres is null && _projectedSourceGenres is null
            ? null
            : (_independentSourceGenres ?? []).Concat(_projectedSourceGenres ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
