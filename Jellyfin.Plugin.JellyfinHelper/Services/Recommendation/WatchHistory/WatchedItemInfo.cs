using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

using ConfirmedCompletionEvidence = (System.DateTime CompletedAtUtc, System.Guid Epoch, long Sequence);

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

/// <summary>
///     Represents watch data for a single media item by a specific user.
/// </summary>
public sealed class WatchedItemInfo
{
    private IReadOnlyList<string> _genres = [];
    private IReadOnlyList<string> _inheritedTags = [];
    private IReadOnlyList<string> _productionCountries = [];
    private IReadOnlyList<string> _writerNames = [];
    private IReadOnlyList<string> _peopleNames = [];
    private IReadOnlyList<double> _peopleWeights = [];
    private IReadOnlyList<string> _studios = [];
    private IReadOnlyList<string> _tags = [];

    /// <summary>
    ///     Gets or sets the Jellyfin item ID.
    /// </summary>
    public Guid ItemId { get; set; }

    /// <summary>
    ///     Gets or sets the item name/title.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the item type (e.g. "Movie", "Episode", "Series").
    /// </summary>
    public string ItemType { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the number of times the user has played this item.
    /// </summary>
    public int PlayCount { get; set; }

    /// <summary>
    ///     Gets or sets the date the user last played this item (UTC).
    /// </summary>
    public DateTime? LastPlayedDate { get; set; }

    /// <summary>Gets or sets independently confirmed completion time; cumulative played state and last playback never establish this evidence.</summary>
    public DateTime? ConfirmedCompletedAtUtc
    {
        get;
        set => field = value.HasValue ? DateTimeNormalization.ToUtc(value.Value) : null;
    }

    /// <summary>Gets or sets the persisted source epoch owning independently confirmed completion.</summary>
    public Guid? CompletionEpoch { get; set; }

    /// <summary>Gets or sets the durable event order, never a cumulative play count.</summary>
    public long? CompletionSequence { get; set; }

    /// <summary>Gets independently dated completion proof, absent on legacy or scalar-only snapshots.</summary>
    internal ConfirmedCompletionEvidence? ConfirmedCompletion => Played && ConfirmedCompletedAtUtc is { } date
        && date.Kind == DateTimeKind.Utc && date > DateTime.UnixEpoch && CompletionEpoch is { } epoch && epoch != Guid.Empty && CompletionSequence is > 0
            ? new(date, epoch, CompletionSequence.Value)
            : null;

    /// <summary>
    ///     Gets or sets the playback position in ticks (for partially watched items).
    /// </summary>
    public long PlaybackPositionTicks { get; set; }

    /// <summary>
    ///     Gets or sets the total runtime of the item in ticks.
    /// </summary>
    public long RuntimeTicks { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the item is marked as played/watched.
    /// </summary>
    public bool Played { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the item is a user favorite.
    /// </summary>
    public bool IsFavorite { get; set; }

    /// <summary>
    ///     Gets or sets the user's personal rating (if any).
    /// </summary>
    public double? UserRating { get; set; }

    /// <summary>
    ///     Gets or sets the community rating from metadata providers.
    /// </summary>
    public float? CommunityRating { get; set; }

    /// <summary>Gets or sets dated numeric metadata from the owning title; absent legacy data remains unknown.</summary>
    public TitleScoringMetadataSnapshot? ScoringMetadata { get; set; }

    /// <summary>Gets or sets captured provider certification, never the user's explicit rating or a target-age ban.</summary>
    public string? OfficialRating { get; set; }

    /// <summary>Gets or sets an immutable title-level provider snapshot captured without any network request.</summary>
    public Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.TitleMetadataSnapshot? TitleMetadata { get; set; }

    /// <summary>
    ///     Gets or sets the genres associated with this item.
    ///     Setter coalesces null to empty to prevent NRE from deserialized cache data.
    /// </summary>
    public IReadOnlyList<string> Genres
    {
        get => _genres;
        set => _genres = value ?? [];
    }

    /// <summary>Gets or sets captured Jellyfin genres before provider fallback; null denotes unknown legacy provenance.</summary>
    public IReadOnlyList<string>? LocalGenres { get; set; }

    /// <summary>
    ///     Gets or sets the production year.
    /// </summary>
    public int? Year { get; set; }

    /// <summary>
    ///     Gets or sets the parent series ID (for episodes only).
    /// </summary>
    public Guid? SeriesId { get; set; }

    /// <summary>
    ///     Gets or sets the item's TMDb id, or 0 when the item carries no TMDb provider id. Used to
    ///     exclude duplicate library entries (same title, different Jellyfin id) from recommendations.
    /// </summary>
    public int TmdbId { get; set; }

    /// <summary>
    ///     Gets or sets the parent series' TMDb id for a watched episode, or 0 when unknown or not an
    ///     episode. Episodes rarely carry a useful TMDb id of their own, so this holds the series-level
    ///     id, letting recommendations exclude a duplicate series entry of a show the user has watched
    ///     episodes of.
    /// </summary>
    public int SeriesTmdbId { get; set; }

    /// <summary>
    ///     Gets or sets the date the item was added to the library.
    /// </summary>
    public DateTime? DateCreated { get; set; }

    /// <summary>
    ///     Gets or sets the primary image tag for poster display.
    /// </summary>
    public string? PrimaryImageTag { get; set; }

    /// <summary>
    ///     Gets or sets the TMDb collection name if any.
    /// </summary>
    public string? TmdbCollectionName { get; set; }

    /// <summary>Gets or sets the stable TMDb collection identity, independent of localized collection names.</summary>
    public int TmdbCollectionId { get; set; }

    /// <summary>Gets or sets captured studio names used by external and local content-affinity scoring.</summary>
    public IReadOnlyList<string> Studios
    {
        get => _studios;
        set => _studios = value ?? [];
    }

    /// <summary>Gets or sets own item/series tags, kept separate from folder-inherited tags.</summary>
    public IReadOnlyList<string> Tags
    {
        get => _tags;
        set => _tags = value ?? [];
    }

    /// <summary>Gets or sets the item's own studios; null denotes legacy metadata with unknown provenance.</summary>
    public IReadOnlyList<string>? OwnStudios { get; set; }

    /// <summary>Gets or sets the item's own tags; null denotes legacy metadata with unknown provenance.</summary>
    public IReadOnlyList<string>? OwnTags { get; set; }

    /// <summary>Gets or sets detached parent-series studios, separate from the item's own metadata.</summary>
    public IReadOnlyList<string>? SeriesStudios { get; set; }

    /// <summary>Gets or sets detached parent-series tags, separate from the item's own metadata.</summary>
    public IReadOnlyList<string>? SeriesTags { get; set; }

    /// <summary>Gets or sets captured normalized audio availability; null is unknown, empty is known empty.</summary>
    public IReadOnlyList<string>? AudioLanguages { get; set; }

    /// <summary>Gets or sets captured normalized subtitle availability; null is unknown, empty is known empty.</summary>
    public IReadOnlyList<string>? SubtitleLanguages { get; set; }

    /// <summary>Gets or sets whether every captured audio track has identifiable language metadata; null denotes legacy availability.</summary>
    public bool? HasAudioLanguageMetadata { get; set; }

    /// <summary>Gets or sets whether every captured subtitle track has identifiable language metadata; null denotes legacy availability.</summary>
    public bool? HasSubtitleLanguageMetadata { get; set; }

    /// <summary>Gets or sets the valid saved audio selection, or the sole fully labelled audio language; never an ambiguous default.</summary>
    public string? PlaybackAudioLanguage { get; set; }

    /// <summary>Gets or sets the valid saved subtitle selection; off, absent and invalid indexes establish no language preference.</summary>
    public string? PlaybackSubtitleLanguage { get; set; }

    /// <summary>Gets or sets the last-play timestamp associated with captured saved stream selections, not a reconstructed earlier play.</summary>
    public DateTime? LanguagePlaybackDate { get; set; }

    /// <summary>
    ///     Gets or sets the production countries.
    /// </summary>
    public IReadOnlyList<string> ProductionCountries
    {
        get => _productionCountries;
        set => _productionCountries = value ?? [];
    }

    /// <summary>
    ///     Gets or sets the inherited tags (own tags unioned with parent/collection/library-folder tags).
    /// </summary>
    public IReadOnlyList<string> InheritedTags
    {
        get => _inheritedTags;
        set => _inheritedTags = value ?? [];
    }

    /// <summary>
    ///     Gets or sets the series status.
    /// </summary>
    public string? SeriesStatus { get; set; }

    /// <summary>
    ///     Gets or sets the series end date if any.
    /// </summary>
    public DateTime? EndDate { get; set; }

    /// <summary>
    ///     Gets or sets the writer names.
    /// </summary>
    public IReadOnlyList<string> WriterNames
    {
        get => _writerNames;
        set => _writerNames = value ?? [];
    }

    /// <summary>
    ///     Gets or sets the billed cast and director names.
    /// </summary>
    public IReadOnlyList<string> PeopleNames
    {
        get => _peopleNames;
        set => _peopleNames = value ?? [];
    }

    /// <summary>
    ///     Gets or sets the billing weights aligned to PeopleNames.
    /// </summary>
    public IReadOnlyList<double> PeopleWeights
    {
        get => _peopleWeights;
        set => _peopleWeights = value ?? [];
    }

    /// <summary>Gets or sets detached own credits/countries with actual field acquisition; null is legacy unknown.</summary>
    public Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.CreditMetadataSnapshot? Credits { get; set; }

    /// <summary>Gets or sets detached parent-series credits/countries, never queried per episode.</summary>
    public Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.CreditMetadataSnapshot? SeriesCredits { get; set; }

    /// <summary>
    ///     Checks if the user meaningfully interacted with this item.
    /// </summary>
    /// <returns>True if played, favorited, explicitly rated or has any playback.</returns>
    public bool HasMeaningfulInteraction()
        => Played || IsFavorite || PlayCount > 0 || PlaybackPositionTicks > 0 || (UserRating is > 0 && double.IsFinite(UserRating.Value));

    /// <summary>Checks for playback, a favorite or a genuinely positive explicit rating; dislikes alone never establish collaborative affinity.</summary>
    /// <returns>Whether this row can supply positive collaborative overlap.</returns>
    public bool HasPositiveInteraction()
        => HasPlaybackActivity() || IsFavorite || (UserRating is > 5 && double.IsFinite(UserRating.Value));

    /// <summary>
    ///     Checks if the user actually played this item.
    /// </summary>
    /// <returns>True if there is real playback.</returns>
    public bool HasPlaybackActivity()
        => Played || PlayCount > 0 || PlaybackPositionTicks > 0;

    /// <summary>Copies dated playback without treating untimestamped current favorite/rating edits as historical facts.</summary>
    /// <returns>A detached playback row; the live profile and its explicit feedback remain unchanged.</returns>
    internal WatchedItemInfo CopyPlaybackHistory()
    {
        var copy = (WatchedItemInfo)MemberwiseClone();
        copy.IsFavorite = false;
        copy.UserRating = null;
        copy.LastPlayedDate = LastPlayedDate.HasValue ? DateTimeNormalization.ToUtc(LastPlayedDate.Value) : null;
        copy.Genres = Genres.ToArray();
        copy.LocalGenres = LocalGenres?.ToArray();
        copy.PeopleNames = PeopleNames.ToArray();
        copy.PeopleWeights = PeopleWeights.ToArray();
        copy.WriterNames = WriterNames.ToArray();
        copy.ProductionCountries = ProductionCountries.ToArray();
        copy.InheritedTags = InheritedTags.ToArray();
        copy.Studios = Studios.ToArray();
        copy.Tags = Tags.ToArray();
        copy.OwnStudios = OwnStudios?.ToArray();
        copy.OwnTags = OwnTags?.ToArray();
        copy.SeriesStudios = SeriesStudios?.ToArray();
        copy.SeriesTags = SeriesTags?.ToArray();
        copy.AudioLanguages = AudioLanguages?.ToArray();
        copy.SubtitleLanguages = SubtitleLanguages?.ToArray();
        copy.LanguagePlaybackDate = LanguagePlaybackDate.HasValue ? DateTimeNormalization.ToUtc(LanguagePlaybackDate.Value) : null;
        if (!copy.HasPlaybackActivity() || !copy.LastPlayedDate.HasValue || copy.LanguagePlaybackDate != copy.LastPlayedDate)
        {
            copy.PlaybackAudioLanguage = null;
            copy.PlaybackSubtitleLanguage = null;
            copy.LanguagePlaybackDate = null;
        }

        return copy;
    }

    internal WatchedItemInfo AtMetadataCutoff(DateTime cutoff)
    {
        var metadata = TitleMetadata?.At(cutoff);
        var episode = SeriesId.GetValueOrDefault() != Guid.Empty || string.Equals(ItemType, "Episode", StringComparison.OrdinalIgnoreCase);
        var title = episode ? SeriesId.GetValueOrDefault() : ItemId;
        var series = episode || string.Equals(ItemType, "Series", StringComparison.OrdinalIgnoreCase);
        var numeric = ScoringMetadata?.SourceItemId == title && ScoringMetadata.IsSeries == series ? ScoringMetadata.At(cutoff) : null;
        if (HasUnchangedMetadata(metadata, numeric, episode, cutoff))
        {
            // Training's detached rows are immutable. A metadata-free prefix
            // needs no second row allocation for every historical cutoff.
            return this;
        }

        var copy = (WatchedItemInfo)MemberwiseClone();
        copy.ScoringMetadata = numeric;
        if (ScoringMetadata is not null)
        {
            copy.SeriesStatus = numeric?.SeriesStatus;
            copy.EndDate = numeric?.EndDate;
        }

        if (episode || ScoringMetadata is not null)
        {
            copy.Year = numeric?.ObservedYear(cutoff);
            copy.CommunityRating = numeric?.ObservedCommunityRating(cutoff);
        }

        copy.Credits = Credits?.At(cutoff);
        copy.SeriesCredits = SeriesCredits?.At(cutoff);
        var countrySource = Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.CreditPreferenceProfile.Resolve(copy);
        copy.ProductionCountries = countrySource?.ProductionCountries is { IsDefault: false } countries ? countries.ToArray() : [];
        if (ReferenceEquals(metadata, TitleMetadata))
        {
            return copy;
        }

        copy.Genres = LocalGenres?.ToArray() ?? Genres.ToArray();
        copy.TitleMetadata = metadata;
        if (copy.Genres.Count == 0 && metadata?.GenreIds is { } ids)
        {
            copy.Genres = GenreNormalizer.Set(Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.TmdbGenreMap.ToJellyfinGenres(ids)).ToArray();
        }

        if (copy.Genres.Count == 0 && metadata?.SourceGenres is { } labels)
        {
            copy.Genres = GenreNormalizer.Set(labels).ToArray();
        }

        return copy;
    }

    private bool HasUnchangedMetadata(TitleMetadataSnapshot? metadata, TitleScoringMetadataSnapshot? numeric, bool episode, DateTime cutoff)
        => Credits is null && SeriesCredits is null && ProductionCountries.Count == 0
            && ReferenceEquals(metadata, TitleMetadata) && ReferenceEquals(numeric, ScoringMetadata)
            && (ScoringMetadata is null || (SeriesStatus == numeric?.SeriesStatus && Nullable.Equals(EndDate, numeric?.EndDate)))
            && ((!episode && ScoringMetadata is null) || (Year == numeric?.ObservedYear(cutoff) && Nullable.Equals(CommunityRating, numeric?.ObservedCommunityRating(cutoff))));
}
