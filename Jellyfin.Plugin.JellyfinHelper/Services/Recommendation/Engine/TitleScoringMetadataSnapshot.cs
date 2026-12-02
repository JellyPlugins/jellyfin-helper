using System;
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
        Year = item.ProductionYear is >= 1 and <= 9999 ? item.ProductionYear : null
    };

    /// <summary>Projects only numeric metadata actually acquired by the requested prediction boundary.</summary>
    /// <param name="cutoff">The original prediction time.</param>
    /// <returns>The unchanged observation, or unknown when acquisition was undated or later.</returns>
    internal TitleScoringMetadataSnapshot? At(DateTime cutoff)
        => SourceItemId != Guid.Empty && AcquiredAtUtc != default && DateTimeNormalization.ToUtc(AcquiredAtUtc) <= DateTimeNormalization.ToUtc(cutoff) ? this : null;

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
