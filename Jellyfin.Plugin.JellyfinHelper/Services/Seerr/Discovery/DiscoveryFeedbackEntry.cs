using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>
///     Represents a single user interaction with a discovery recommendation.
///     Tracks whether the user saw, dismissed, or requested the item.
/// </summary>
public sealed class DiscoveryFeedbackEntry
{
    private string _mediaType = "movie";

    /// <summary>Gets or sets the immutable-by-copy prediction-time features, absent on legacy feedback.</summary>
    public CandidateFeatures? ScoringFeatures { get; set; }

    /// <summary>Gets or sets the acquisition route captured from the server-owned delivered prediction.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PredictionOrigin? PredictionOrigin { get; set; }

    /// <summary>Gets or sets immutable underlying metadata from the confirmed prediction, never a later provider refresh.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.TitleMetadataSnapshot? TitleMetadata { get; set; }

    /// <summary>Gets or sets the first confirmed viewport impression, distinct from candidate generation.</summary>
    public DateTime? ImpressionAtUtc { get; set; }

    /// <summary>Gets or sets when the currently retained prediction inputs were confirmed by a delivery-bound action or impression.</summary>
    public DateTime? PredictionEvidenceAtUtc { get; set; }

    /// <summary>Gets or sets the latest card-backed action that owns the prediction inputs; ID-only actions never establish this provenance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? PredictionActionAtUtc { get; set; }

    /// <summary>Gets or sets the durable receipt-order epoch that owns the prediction inputs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PredictionReceiptEpoch { get; set; }

    /// <summary>Gets or sets the admission order within that epoch; legacy absent order preserves first committed inputs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PredictionReceiptOrder { get; set; }

    /// <summary>Gets or sets the latest explicitly card-backed request that may supersede earlier dismissal or impression inputs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? CardRequestedAtUtc { get; set; }

    /// <summary>Gets or sets a value indicating whether size compaction erased prediction inputs; outcomes remain exclusion history, not training evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PredictionInputsCompacted { get; set; }

    /// <summary>Gets a value indicating whether features belong to a confirmed delivery rather than an unseen generation.</summary>
    internal bool HasConfirmedPrediction => ImpressionAtUtc.HasValue || PredictionEvidenceAtUtc.HasValue;

    /// <summary>
    ///     Gets or sets the TMDb ID of the discovery item.
    /// </summary>
    public int TmdbId { get; set; }

    /// <summary>
    ///     Gets or sets the media type ("movie" or "tv").
    ///     Normalized to lowercase on assignment to ensure consistent composite key behavior.
    /// </summary>
    public string MediaType
    {
        get
        {
            return _mediaType;
        }

        set => _mediaType = string.IsNullOrWhiteSpace(value)
            ? "movie"
            : value.Trim().ToLowerInvariant();
    }

    /// <summary>
    ///     Gets or sets the display title (for logging/debugging; not used in scoring).
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the production year.
    /// </summary>
    public int? Year { get; set; }

    /// <summary>
    ///     Gets or sets the list of genre names (Jellyfin-normalized).
    /// </summary>
    public IReadOnlyList<string> Genres { get; set; } = [];

    /// <summary>
    ///     Gets or sets the TMDb community rating (0-10) at the time of discovery.
    /// </summary>
    public double TmdbRating { get; set; }

    /// <summary>Gets or sets prediction-time rating availability; absent legacy provenance remains null.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasRatingMetadata { get; set; }

    /// <summary>Gets or sets prediction-time popularity availability, distinct from its numeric projection.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasPopularityMetadata { get; set; }

    /// <summary>
    ///     Gets or sets the raw TMDb popularity value at the time of discovery. Persisted so the training pipeline can reconstruct the exact PopularityScore feature used at inference via ExternalCandidateFeatureBuilder.NormalizePopularity.
    /// </summary>
    public double Popularity { get; set; }

    /// <summary>
    ///     Gets or sets the recommendation score that was computed when this item was shown.
    /// </summary>
    public double Score { get; set; }

    /// <summary>
    ///     Gets or sets the UTC timestamp when this item was first shown to the user.
    /// </summary>
    public DateTime ShownAtUtc { get; set; }

    /// <summary>
    ///     Gets or sets the UTC timestamp when the user dismissed this item.
    ///     Null if not dismissed.
    /// </summary>
    public DateTime? DismissedAtUtc { get; set; }

    /// <summary>
    ///     Gets or sets the UTC timestamp when the user requested this item.
    ///     Null if not requested.
    /// </summary>
    public DateTime? RequestedAtUtc { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the item was later found
    ///     in the user's watch history (requested AND watched).
    /// </summary>
    public bool WasWatched { get; set; }

    /// <summary>
    ///     Gets or sets the compatible watched timestamp. Legacy values are reconciliation clocks, not certified playback chronology.
    ///     Newly dated receipts retain actual playback here and separately in <see cref="ConfirmedPlaybackAtUtc"/>.
    /// </summary>
    public DateTime? WatchedAtUtc { get; set; }

    /// <summary>Gets or sets actual dated Jellyfin playback evidence; legacy reconciliation times never populate it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ConfirmedPlaybackAtUtc { get; set; }

    /// <summary>Gets or sets the reconciliation instant, separate from actual playback chronology.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? WatchedConfirmedAtUtc { get; set; }

    /// <summary>Gets or sets original received completion evidence even when request chronology cannot be certified.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ObservedCompletionAtUtc { get; set; }

    /// <summary>Gets or sets the source epoch of the durably retained original completion receipt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ObservedCompletionEpoch { get; set; }

    /// <summary>Gets or sets the source order of that original receipt, not the request's classified outcome.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ObservedCompletionSequence { get; set; }

    /// <summary>Gets or sets the completion source watermark captured before the owning request.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RequestCompletionEpoch { get; set; }

    /// <summary>Gets or sets the durable completion sequence captured before the owning request.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RequestCompletionSequence { get; set; }

    /// <summary>Gets or sets the detached watermark without serializing value-tuple fields as an empty JSON object.</summary>
    internal (Guid Epoch, long Sequence)? RequestCompletionBaseline
    {
        get
        {
            return RequestCompletionEpoch is { } epoch && RequestCompletionSequence is { } sequence ? (epoch, sequence) : null;
        }

        set
        {
            RequestCompletionEpoch = value?.Epoch;
            RequestCompletionSequence = value?.Sequence;
        }
    }

    /// <summary>Gets or sets the durable completion source epoch, absent on legacy receipts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CompletionEpoch { get; set; }

    /// <summary>Gets or sets the actual completion event order, never a cumulative play count.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CompletionSequence { get; set; }

    /// <summary>Gets a value indicating whether playback is proven to follow the request and precede confirmation.</summary>
    internal bool HasCertifiedPostRequestPlayback => CompletionSourceCurrent && HasProvenPostRequestPlayback;

    /// <summary>Gets or sets a value indicating whether the detached read snapshot has current source qualification, never persisted as original proof.</summary>
    internal bool CompletionSourceCurrent { get; set; }

    /// <summary>Gets a value indicating whether original durable source order and timestamps prove post-request completion.</summary>
    internal bool HasProvenPostRequestPlayback => WasWatched && RequestedAtUtc is { } request
        && ConfirmedPlaybackAtUtc is { } played && WatchedConfirmedAtUtc is { } confirmed
        && request < played && played <= confirmed && confirmed <= DateTime.UtcNow
        && RequestCompletionBaseline is { } baseline && baseline.Epoch != Guid.Empty
        && CompletionEpoch == baseline.Epoch && CompletionSequence > baseline.Sequence;

    /// <summary>
    ///     Gets or sets the known people (actors/directors) associated with this item
    ///     at the time of discovery. Null means credits are unknown; an empty list means
    ///     credits were observed but contained no usable people. Used for PeopleSimilarity during training.
    /// </summary>
    public IReadOnlyList<string>? KnownPeople { get; set; }

    /// <summary>
    ///     Gets the interaction status of this entry.
    /// </summary>
    /// <returns>The most significant interaction status.</returns>
    public DiscoveryInteractionStatus GetStatus()
    {
        if (RequestedAtUtc.HasValue && WasWatched)
        {
            return DiscoveryInteractionStatus.RequestedAndWatched;
        }

        if (RequestedAtUtc.HasValue)
        {
            return DiscoveryInteractionStatus.Requested;
        }

        if (DismissedAtUtc.HasValue)
        {
            return DiscoveryInteractionStatus.Dismissed;
        }

        return ImpressionAtUtc.HasValue ? DiscoveryInteractionStatus.Shown : DiscoveryInteractionStatus.Generated;
    }
}
