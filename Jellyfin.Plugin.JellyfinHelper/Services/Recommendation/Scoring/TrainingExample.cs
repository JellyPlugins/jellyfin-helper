using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.JellyfinHelper.Services;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>Server-owned acquisition route, independent of provider metadata and model coordinates.</summary>
public enum PredictionOrigin
{
    /// <summary>Unrecorded legacy acquisition.</summary>
    Unknown = 0,

    /// <summary>A library prediction or organic library outcome.</summary>
    Library = 1,

    /// <summary>A personal Seerr discovery prediction.</summary>
    SeerrPersonal = 2,

    /// <summary>A personal Trakt prediction.</summary>
    TraktPersonal = 3,

    /// <summary>A non-personal Trakt trending prediction.</summary>
    TraktTrending = 4,

    /// <summary>A personal SIMKL prediction.</summary>
    SimklPersonal = 5,

    /// <summary>A non-personal SIMKL trending prediction.</summary>
    SimklTrending = 6
}

/// <summary>
///     A labelled training example for strategies that support learning.
/// </summary>
public sealed class TrainingExample
{
    /// <summary>
    ///     Half-life for temporal decay weighting in days (~90 days).
    ///     Examples older than this receive exponentially less weight during training.
    /// </summary>
    internal const double TemporalDecayHalfLifeDays = 90.0;

    /// <summary>Decay constant derived from half-life: ln(2) / halfLife.</summary>
    internal static readonly double TemporalDecayConstant = Math.Log(2.0) / TemporalDecayHalfLifeDays;

    private double _label;
    private double _sampleWeight = 1.0;
    private DateTime _generatedAtUtc = DateTime.UtcNow;
    private IReadOnlyList<Guid>? _observationAliases;

    /// <summary>Gets or sets the feature signals for this example.</summary>
    public required CandidateFeatures Features { get; set; }

    /// <summary>
    ///     Gets or sets target relevance: higher for observed watch/intent, lower for explicit rejection or a qualified fitting contrast.
    ///     Mere publication or absence of playback is not an observed rejection.
    ///     Values are clamped to [0, 1].
    /// </summary>
    public double Label
    {
        get => _label;
        set => _label = double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;
    }

    /// <summary>
    ///     Gets or sets the sample weight for this training example (0-1). Higher weights mean the example has more influence during training.
    /// </summary>
    public double SampleWeight
    {
        get => _sampleWeight;
        set => _sampleWeight = double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;
    }

    /// <summary>
    ///     Gets or sets the original prediction/feature clock. Outcome aging never rewrites prediction inputs.
    /// </summary>
    public DateTime GeneratedAtUtc
    {
        get => _generatedAtUtc;
        set => _generatedAtUtc = DateTimeNormalization.ToUtc(value);
    }

    /// <summary>Gets or initializes current candidate acquisition for an undated opinion; never an outcome or decay timestamp.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? FeatureEvidenceAtUtc { get; init; }

    /// <summary>Gets or sets the original prediction boundary, separate from the outcome aging clock.</summary>
    public DateTime? PredictionAtUtc { get; set; }

    /// <summary>Gets or initializes the dated supporting outcome; null cannot establish fresh chronology.</summary>
    public DateTime? OutcomeAtUtc { get; init; }

    /// <summary>Gets or initializes a value indicating whether a genuine current preference has unknown event age, usable only at conservative fitting confidence.</summary>
    public bool HasUnknownOutcomeAge { get; init; }

    /// <summary>Gets or initializes independently confirmed completion proof; absent legacy choice snapshots remain unproven.</summary>
    public int CompletionProofVersion { get; init; }

    /// <summary>Gets or initializes the completion source epoch so clock-fault epochs cannot replay as fresh completion proof.</summary>
    public Guid? CompletionEpoch { get; init; }

    /// <summary>Gets or initializes a value indicating whether recommendation utility has explicit proof; organic relevance is independent of this claim.</summary>
    public bool HasRecommendationUtilityProof { get; init; }

    /// <summary>Gets or initializes explicit choice-proof policy; older membership-based choice records cannot be grandfathered.</summary>
    public int ChoiceProofVersion { get; init; }

    /// <summary>Gets or initializes a value indicating whether offered-membership feedback after confirmed completion is inferred, not causal or explicit choice proof.</summary>
    public bool IsInferredRecommendationOutcome { get; init; }

    /// <summary>Gets or initializes a value indicating whether this is a weak unplayed-playlist fitting comparison, never an observed rejection or independent utility proof.</summary>
    public bool IsInferredPlaylistContrast { get; init; }

    /// <summary>Gets or sets the server-owned acquisition route; absent legacy values remain unknown.</summary>
    public PredictionOrigin PredictionOrigin { get; set; }

    /// <summary>Gets or sets the owning user. Used to compute per-user ranking metrics.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or initializes the observation identity; builders assign a stable user/title key.</summary>
    public Guid ObservationId { get; init; } = Guid.NewGuid();

    /// <summary>Gets or initializes original title aliases; spent identities remain protected after provider resolution.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? ObservationAliases { get => _observationAliases; init => _observationAliases = value?.ToArray(); }

    /// <summary>Gets or initializes a value indicating whether conflicting previously used identities forbid fitting and evaluation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IdentityQuarantined { get; init; }

    /// <summary>Gets or initializes a value indicating whether the identity remains stable across builds and restarts.</summary>
    public bool HasStableObservationId { get; init; }

    /// <summary>Gets or initializes a value indicating whether this label is observed feedback rather than an unlabeled contrast sample.</summary>
    public bool IsObserved { get; init; } = true;

    /// <summary>Gets or initializes a value indicating whether an unobserved title is intentionally sampled as an implicit contrast.</summary>
    public bool IsContrastSample { get; init; }

    /// <summary>Gets or initializes a value indicating whether this is bounded non-engagement after confirmed visibility, never an observed dislike or choice comparison.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPassiveSample { get; init; }

    /// <summary>Gets or sets a detached relative choice, separate from absolute outcome labels and ML coordinates.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecommendationChoiceEvidence? Choice { get; set; }

    /// <summary>Gets or sets bounded inferred fitting comparisons, separate from certified independent choice evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecommendationChoiceEvidence? FittingOpportunity { get; set; }

    /// <summary>Gets a value indicating whether this stable observation belongs to the permanent held-out partition.</summary>
    internal bool IsPermanentHoldout
    {
        get
        {
            if (!HasStableObservationId)
            {
                return false;
            }

            Span<byte> bytes = stackalloc byte[16];
            ObservationId.TryWriteBytes(bytes);
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes) % 10 == 0;
        }
    }

    /// <summary>
    ///     Computes a temporal decay weight based on the age of this example.
    ///     Newer examples get weight closer to 1.0, older examples decay exponentially.
    /// </summary>
    /// <param name="referenceTimeUtc">
    ///     The reference point in time to compute age against.
    ///     If <c>null</c>, <see cref="DateTime.UtcNow"/> is used.
    ///     Passing an explicit value ensures consistent weights within a single training batch.
    ///     The value is normalized to UTC to match <see cref="GeneratedAtUtc"/>.
    /// </param>
    /// <returns>A decay weight between 0 and 1.</returns>
    public double ComputeTemporalWeight(DateTime? referenceTimeUtc = null)
    {
        var reference = DateTimeNormalization.ToUtc(referenceTimeUtc ?? DateTime.UtcNow);
        var ageDays = (reference - DateTimeNormalization.ToUtc(OutcomeAtUtc ?? GeneratedAtUtc)).TotalDays;
        var decay = Math.Exp(-TemporalDecayConstant * Math.Max(0, ageDays));
        if (HasUnknownOutcomeAge && IsObserved)
        {
            // Age only the feature snapshot, not the undated opinion. Keep current preferences
            // usable at bounded conservative confidence without asserting a fresh outcome.
            return 0.5 * Math.Max(0.5, decay);
        }

        if (ageDays <= 0)
        {
            return 1.0;
        }

        return decay;
    }

    /// <summary>
    ///     Computes the effective weight for this example, combining the explicit sample weight
    ///     with the temporal decay weight.
    /// </summary>
    /// <param name="referenceTimeUtc">
    ///     The reference point in time for temporal decay.
    ///     If <c>null</c>, <see cref="DateTime.UtcNow"/> is used.
    /// </param>
    /// <returns>The effective weight between 0 and 1.</returns>
    public double ComputeEffectiveWeight(DateTime? referenceTimeUtc = null)
    {
        return SampleWeight * ComputeTemporalWeight(referenceTimeUtc);
    }

    /// <summary>Creates detached replay data without changing original labels, prediction inputs or acquisition time.</summary>
    /// <returns>An independently mutable copy of the original observation and choice snapshots.</returns>
    internal TrainingExample Copy()
        => Copy(Choice);

    /// <summary>Creates detached replay data while omitting the supplied choice snapshot.</summary>
    /// <param name="choice">The choice to clone; null omits the choice without dereferencing its features.</param>
    /// <returns>An independently mutable copy of the original observation without the supplied choice.</returns>
    internal TrainingExample Copy(RecommendationChoiceEvidence? choice)
        => Copy(choice, ObservationId, ObservationAliases, IdentityQuarantined);

    private TrainingExample Copy(RecommendationChoiceEvidence? choice, Guid observation, IReadOnlyList<Guid>? aliases, bool quarantined, bool uncertifiedCompletion = false, bool uncertifiedUtility = false)
        => new()
        {
            UserId = UserId,
            ObservationId = observation,
            ObservationAliases = aliases,
            IdentityQuarantined = quarantined,
            HasStableObservationId = HasStableObservationId,
            IsObserved = IsObserved,
            IsContrastSample = IsContrastSample,
            IsPassiveSample = IsPassiveSample,
            Label = Label,
            SampleWeight = SampleWeight,
            GeneratedAtUtc = GeneratedAtUtc,
            FeatureEvidenceAtUtc = FeatureEvidenceAtUtc,
            PredictionAtUtc = uncertifiedCompletion ? PredictionAtUtc ?? Choice?.RecommendedAtUtc ?? GeneratedAtUtc : PredictionAtUtc,
            OutcomeAtUtc = uncertifiedCompletion ? null : OutcomeAtUtc,
            HasUnknownOutcomeAge = uncertifiedCompletion || HasUnknownOutcomeAge,
            CompletionProofVersion = uncertifiedCompletion ? 0 : CompletionProofVersion,
            CompletionEpoch = CompletionEpoch,
            HasRecommendationUtilityProof = !uncertifiedCompletion && !uncertifiedUtility && HasRecommendationUtilityProof,
            ChoiceProofVersion = uncertifiedCompletion || uncertifiedUtility ? 0 : ChoiceProofVersion,
            IsInferredRecommendationOutcome = !uncertifiedCompletion && IsInferredRecommendationOutcome,
            IsInferredPlaylistContrast = IsInferredPlaylistContrast,
            PredictionOrigin = PredictionOrigin,
            Features = Features.Copy(),
            Choice = choice?.Copy(),
            FittingOpportunity = uncertifiedCompletion ? null : CopyFittingOpportunity(FittingOpportunity)
        };

    private static RecommendationChoiceEvidence? CopyFittingOpportunity(RecommendationChoiceEvidence? opportunity)
    {
        // Malformed optional comparisons cannot erase an otherwise valid observed preference.
        if (opportunity is null || opportunity.ChosenFeatures is null || opportunity.Alternatives.IsDefault
            || opportunity.Alternatives.Any(alternative => alternative?.Features is null))
        {
            return null;
        }

        return opportunity.Copy();
    }

    /// <summary>Creates an undated fitting view when the original completion source is unavailable or crossed a clock-fault epoch.</summary>
    /// <returns>A detached unknown-age view, preserving original labels, features, acquisition and spent identities.</returns>
    internal TrainingExample WithUncertifiedCompletion()
        => Copy(null, ObservationId, ObservationAliases, IdentityQuarantined, uncertifiedCompletion: true);

    /// <summary>Omits unsupported utility claims without discarding genuine observed relevance or its original date.</summary>
    /// <returns>A detached preference-only view with unchanged completion, rating, label and identity evidence.</returns>
    internal TrainingExample WithoutUtilityProof()
        => Copy(null, ObservationId, ObservationAliases, IdentityQuarantined, uncertifiedUtility: true);

    /// <summary>Reconciles detached title identities without relabeling or rewriting prediction inputs.</summary>
    /// <param name="observation">The permanently bound root.</param>
    /// <param name="aliases">All original same-title aliases.</param>
    /// <param name="quarantined">Whether independent prior identities conflicted.</param>
    /// <returns>A detached replay/fitting view with unchanged evidence.</returns>
    internal TrainingExample WithObservationBinding(Guid observation, IReadOnlyList<Guid> aliases, bool quarantined)
        => Copy(null, observation, aliases, quarantined);

    /// <summary>Creates a stable, name-free observation key for one user's interaction with a title.</summary>
    /// <param name="userId">The owning user.</param>
    /// <param name="titleKey">The namespaced library or TMDb title key.</param>
    /// <returns>A stable observation identifier.</returns>
    internal static Guid CreateObservationId(Guid userId, string titleKey)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes(userId.ToString("N") + ":" + titleKey)).AsSpan(0, 16));

    /// <summary>Creates the canonical library observation key without duplicating the namespace at call sites.</summary>
    /// <param name="userId">The owning user.</param>
    /// <param name="itemId">The library title or aggregated series id.</param>
    /// <returns>The unchanged stable library observation identifier.</returns>
    internal static Guid CreateLibraryObservationId(Guid userId, Guid itemId)
        => CreateObservationId(userId, "library:" + itemId.ToString("N"));

    /// <summary>Creates the same provider-based identity for library and external observations, with a library fallback only when the provider id is unknown.</summary>
    /// <param name="userId">The owning user.</param>
    /// <param name="itemId">The library title id used only as a fallback.</param>
    /// <param name="tmdbId">The known provider title id, or zero.</param>
    /// <param name="isSeries">Whether the title is television rather than a movie.</param>
    /// <returns>The stable shared user/title identity.</returns>
    internal static Guid CreateTitleObservationId(Guid userId, Guid itemId, int tmdbId, bool isSeries)
    {
        if (tmdbId <= 0)
        {
            return CreateLibraryObservationId(userId, itemId);
        }

        var mediaType = isSeries ? "tv" : "movie";
        return CreateProviderObservationId(userId, tmdbId, mediaType);
    }

    /// <summary>Creates a canonical, culture-independent provider identity without conflating movie/TV ids.</summary>
    /// <param name="userId">The owning user.</param>
    /// <param name="tmdbId">The provider title id.</param>
    /// <param name="mediaType">The normalized movie/TV namespace.</param>
    /// <returns>The stable user/provider/title identity.</returns>
    internal static Guid CreateProviderObservationId(Guid userId, int tmdbId, string mediaType)
        => CreateObservationId(userId, "tmdb:" + mediaType.Trim().ToLowerInvariant() + ":" + tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
