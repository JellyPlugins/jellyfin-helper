using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

/// <summary>Detached numeric title metadata with its actual acquisition boundary, never an inferred playback date.</summary>
public sealed record TitleScoringMetadataSnapshot
{
    /// <summary>Gets the physical movie or parent series that supplied this metadata.</summary>
    public Guid SourceItemId { get; init; }

    /// <summary>Gets or initializes a value indicating whether the source was a parent series.</summary>
    public bool IsSeries { get; init; }

    /// <summary>Gets the actual UTC read boundary.</summary>
    public DateTime AcquiredAtUtc { get; init; }

    /// <summary>Gets the age-feature reference clock, distinct from acquisition and publication.</summary>
    public DateTime RecencyReferenceAtUtc { get; init; }

    /// <summary>Gets the observed community rating, or null when unavailable.</summary>
    public float? CommunityRating { get; init; }

    /// <summary>Gets the observed critic rating, or null when unavailable.</summary>
    public float? CriticRating { get; init; }

    /// <summary>Gets the observed premiere date, not a fabricated date from the production year.</summary>
    public DateTime? PremiereDate { get; init; }

    /// <summary>Gets the observed library addition date.</summary>
    public DateTime? DateCreated { get; init; }

    /// <summary>Gets the observed production year.</summary>
    public int? Year { get; init; }

    /// <summary>Gets independently captured title links for same-title lifecycle fallback.</summary>
    public int TmdbId { get; init; }

    /// <summary>Gets the independently captured television link.</summary>
    public int TvdbId { get; init; }

    /// <summary>Gets the independently captured IMDb title link.</summary>
    public string? ImdbId { get; init; }

    /// <summary>Gets the native lifecycle at this acquisition, never a later provider projection.</summary>
    public string? SeriesStatus { get; init; }

    /// <summary>Gets the native series end date observed at this acquisition.</summary>
    public DateTime? EndDate { get; init; }

    /// <summary>Gets independently dated supplemental year without overwriting the native observation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SupplementalYear { get; init; }

    /// <summary>Gets the original provider acquisition of the supplemental year.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime SupplementalYearAtUtc { get; init; }

    /// <summary>Gets independently dated supplemental community rating; native zero remains authoritative.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? SupplementalCommunityRating { get; init; }

    /// <summary>Gets the original provider acquisition of the supplemental rating.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime SupplementalRatingAtUtc { get; init; }

    /// <summary>Gets an explicit same-title provider premiere, never a year midpoint or library-added date.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? SupplementalPremiereDate { get; init; }

    /// <summary>Gets the original provider acquisition of the supplemental premiere.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime SupplementalPremiereAtUtc { get; init; }

    /// <summary>Gets lean, originally dated provider evidence for a cutoff earlier than the native capture.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TitleMetadataSnapshot? SupplementalEvidence { get; init; }

    /// <summary>Captures the already-read owning title without an additional library or network lookup.</summary>
    /// <param name="item">The allowed physical movie or series.</param>
    /// <param name="acquiredAtUtc">The actual read instant.</param>
    /// <param name="recencyReferenceAtUtc">Optional fixed scoring clock; never used to backdate acquisition.</param>
    /// <returns>Immutable numeric inputs with truthful acquisition.</returns>
    internal static TitleScoringMetadataSnapshot Capture(BaseItem item, DateTime acquiredAtUtc, DateTime? recencyReferenceAtUtc = null) => new()
    {
        SourceItemId = item.Id,
        IsSeries = item is Series,
        AcquiredAtUtc = DateTimeNormalization.ToUtc(acquiredAtUtc),
        RecencyReferenceAtUtc = DateTimeNormalization.ToUtc(recencyReferenceAtUtc ?? acquiredAtUtc),
        CommunityRating = ValidRating(item.CommunityRating),
        CriticRating = ValidRating(item.CriticRating),
        PremiereDate = ValidDate(item.PremiereDate),
        DateCreated = ValidAddedDate(item.DateCreated),
        Year = item.ProductionYear is >= 1 and <= 9999 ? item.ProductionYear : null,
        TmdbId = int.TryParse(item.ProviderIds.GetValueOrDefault("Tmdb"), out var id) && id > 0 ? id : 0,
        TvdbId = TitleProviderIdentity.Tvdb(item),
        ImdbId = TitleProviderIdentity.Imdb(item),
        SeriesStatus = item is Series series && series.Status.HasValue ? series.Status.Value.ToString() : null,
        EndDate = item is Series owningSeries ? ValidDate(owningSeries.EndDate) : null
    };

    internal TitleMetadataSnapshot TitleIdentity() => new() { TmdbId = TmdbId, TvdbId = TvdbId, ImdbId = ImdbId, MediaType = IsSeries ? "tv" : "movie" };

    internal TitleScoringMetadataSnapshot WithSupplement(TitleMetadataSnapshot? metadata)
    {
        var identity = TitleIdentity();
        if (AcquiredAtUtc <= DateTime.UnixEpoch || metadata is null || !TitleProviderIdentity.Compatible(identity, metadata) || !TitleProviderIdentity.SharesIdentity(identity, metadata))
        {
            return this;
        }

        var available = metadata.At(AcquiredAtUtc, AcquiredAtUtc.AddDays(-30));
        if (available is null || !TitleProviderIdentity.Compatible(identity, available) || !TitleProviderIdentity.SharesIdentity(identity, available))
        {
            return this;
        }

        return WithSupplementFields(available) with { SupplementalEvidence = NumericEvidence(available) };
    }

    private TitleScoringMetadataSnapshot WithSupplementFields(TitleMetadataSnapshot available)
    {
        DateTime Acquired(string field) => available.FieldFetchedAtUtc?.GetValueOrDefault(field, available.FetchedAtUtc) ?? available.FetchedAtUtc;
        return this with
        {
            SupplementalYear = Year is null && available.Year is >= 1 and <= 9999 ? available.Year : null,
            SupplementalYearAtUtc = Year is null && available.Year is >= 1 and <= 9999 ? Acquired(nameof(TitleMetadataSnapshot.Year)) : default,
            SupplementalCommunityRating = CommunityRating is null ? ValidRating(available.CommunityRating) : null,
            SupplementalRatingAtUtc = CommunityRating is null && ValidRating(available.CommunityRating).HasValue ? Acquired(nameof(TitleMetadataSnapshot.CommunityRating)) : default,
            SupplementalPremiereDate = PremiereDate is null ? ValidDate(available.PremiereDate) : null,
            SupplementalPremiereAtUtc = PremiereDate is null && ValidDate(available.PremiereDate).HasValue ? Acquired(nameof(TitleMetadataSnapshot.PremiereDate)) : default
        };
    }

    private static TitleMetadataSnapshot NumericEvidence(TitleMetadataSnapshot source)
    {
        var numeric = NumericFields(source);
        return source.NumericSourceObservations is { IsDefaultOrEmpty: false } || source.SourceObservations is { IsDefaultOrEmpty: false }
            ? numeric with { SourceObservations = NumericObservations(source).Select(NumericFields).ToImmutableArray() }
            : numeric;
    }

    internal static IEnumerable<TitleMetadataSnapshot> NumericObservations(TitleMetadataSnapshot source)
    {
        if (source.NumericSourceObservations is { IsDefaultOrEmpty: false } numeric)
        {
            return numeric;
        }

        return TitleMetadataMerger.Observations(source).SelectMany(NumericWitnesses);
    }

    private static IEnumerable<TitleMetadataSnapshot> NumericWitnesses(TitleMetadataSnapshot observation)
        => observation.NumericSourceObservations is { IsDefaultOrEmpty: false } numeric ? numeric : new[] { observation };

    internal static TitleMetadataSnapshot NumericFields(TitleMetadataSnapshot source) => new()
    {
        TmdbId = source.TmdbId, TvdbId = source.TvdbId, ImdbId = source.ImdbId, MediaType = source.MediaType,
        Year = source.Year, CommunityRating = source.CommunityRating, PremiereDate = source.PremiereDate,
        FetchedAtUtc = source.FetchedAtUtc, Source = source.Source, ObservationScope = source.ObservationScope,
        FieldFetchedAtUtc = source.FieldFetchedAtUtc?.Where(pair => pair.Key is nameof(TitleMetadataSnapshot.TmdbId) or nameof(TitleMetadataSnapshot.TvdbId)
            or nameof(TitleMetadataSnapshot.ImdbId) or nameof(TitleMetadataSnapshot.Year)
            or nameof(TitleMetadataSnapshot.CommunityRating) or nameof(TitleMetadataSnapshot.PremiereDate)).ToImmutableDictionary()
    };

    internal int? ObservedYear(DateTime cutoff)
    {
        var available = At(cutoff);
        return available?.Year ?? (available is not null && SupplementAvailable(available.SupplementalYearAtUtc, cutoff) && available.SupplementalYear is >= 1 and <= 9999 ? available.SupplementalYear : null);
    }

    internal float? ObservedCommunityRating(DateTime cutoff)
    {
        var available = At(cutoff);
        return available?.CommunityRating ?? (available is not null && SupplementAvailable(available.SupplementalRatingAtUtc, cutoff) ? ValidRating(available.SupplementalCommunityRating) : null);
    }

    internal DateTime? ObservedPremiere(DateTime cutoff)
    {
        var available = At(cutoff);
        return available?.PremiereDate ?? (available is not null && SupplementAvailable(available.SupplementalPremiereAtUtc, cutoff) ? ValidDate(available.SupplementalPremiereDate) : null);
    }

    private static bool SupplementAvailable(DateTime acquired, DateTime cutoff) => acquired != default && acquired <= cutoff && acquired > cutoff.AddDays(-30);

    /// <summary>Projects only numeric metadata actually acquired by the requested prediction boundary.</summary>
    /// <param name="cutoff">The original prediction time.</param>
    /// <returns>Available native or originally dated same-title supplemental inputs; otherwise null.</returns>
    internal TitleScoringMetadataSnapshot? At(DateTime cutoff)
    {
        if (SourceItemId == Guid.Empty || AcquiredAtUtc == default)
        {
            return null;
        }

        if (DateTimeNormalization.ToUtc(AcquiredAtUtc) <= DateTimeNormalization.ToUtc(cutoff))
        {
            return this;
        }

        var evidence = SupplementalEvidence?.At(cutoff, cutoff.AddDays(-30));
        var identity = TitleIdentity();
        if (evidence is null || !TitleProviderIdentity.Compatible(identity, evidence) || !TitleProviderIdentity.SharesIdentity(identity, evidence))
        {
            return null;
        }

        var projected = (this with
        {
            Year = null, CommunityRating = null, CriticRating = null, PremiereDate = null, DateCreated = null,
            SeriesStatus = null, EndDate = null
        }).WithSupplementFields(evidence);
        return projected.SupplementalYear.HasValue || projected.SupplementalCommunityRating.HasValue || projected.SupplementalPremiereDate.HasValue ? projected : null;
    }

    private static float? ValidRating(float? rating) => rating is { } value && float.IsFinite(value) && value >= 0 ? value : null;

    /// <summary>Uses the same missing-date sentinel for native captures and legacy recommendation reconstruction.</summary>
    /// <param name="date">The captured date, including a legacy default sentinel.</param>
    /// <returns>A normalized observed date, or null when no date was supplied.</returns>
    internal static DateTime? ValidDate(DateTime? date) => date is { } value && value != default ? DateTimeNormalization.ToUtc(value) : null;

    /// <summary>Preserves missing library-creation metadata, including legacy epoch sentinels.</summary>
    /// <param name="date">The observed creation date or a missing-value sentinel.</param>
    /// <returns>A known UTC creation date, or null; premiere-date semantics remain separate.</returns>
    internal static DateTime? ValidAddedDate(DateTime? date)
    {
        var valid = ValidDate(date);
        return valid == DateTime.UnixEpoch ? null : valid;
    }
}
