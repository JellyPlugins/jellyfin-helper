using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>Attempt diagnostics and bounded unique-observation maturity, never an active model checkpoint.</summary>
internal sealed class ModelTrainingAssessment
{
    /// <summary>Gets or sets the assessment metadata version.</summary>
    [JsonRequired]
    public int Version { get; set; } = 1;

    /// <summary>Gets or sets when this assessment was produced, not when incumbent weights were trained.</summary>
    public DateTime EvaluatedAtUtc { get; set; }

    /// <summary>Gets or sets the bounded distinct fitting observation identities.</summary>
    [JsonRequired]
    public Guid[] ObservedTrainingIds { get; set; } = [];

    /// <summary>Gets or sets the latest independent challenger decision.</summary>
    public AdmissionDecision? Decision { get; set; }

    /// <summary>Gets or sets bounded reserved-input digests, durably recorded before acceptance utility is inspected.</summary>
    public string[] ReservedOperatingInputDigests { get; set; } = [];

    /// <summary>Gets or sets bounded calibration-only no-selection receipts; these never reserve acceptance evidence.</summary>
    public OperatingNoSelection[] OperatingNoSelections { get; set; } = [];

    /// <summary>Gets or sets the cumulative distinct observed fitting count.</summary>
    [JsonRequired]
    public int TrainingExampleCount { get; set; }

    /// <summary>Gets or sets a value indicating whether validated mode must survive even without an accepted checkpoint.</summary>
    [JsonRequired]
    public bool IndependentAdmissionEnabled { get; set; }

    /// <summary>Gets or sets a value indicating whether an unadmitted/unknown legacy fallback must remain heuristic-only on restart.</summary>
    [JsonRequired]
    public bool HeuristicFallbackRequired { get; set; }

    /// <summary>Gets or sets a value indicating whether damaged/missing trust metadata forbids inherited-prior reactivation.</summary>
    public bool IndependentRecoveryRequired { get; set; }

    /// <summary>Gets or sets a value indicating whether losing the accepted bundle must not recycle a missing spent-identity ledger.</summary>
    [JsonRequired]
    public bool AcceptanceLedgerRequired { get; set; }

    /// <summary>Gets or sets the actual checkpoint revision covered by diagnostics and fallback, not the highest observed revision.</summary>
    [JsonRequired]
    public long AcceptedModelRevision { get; set; }

    /// <summary>Gets or sets cumulative revision protection when the retirement receipt has no active checkpoint revision.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long HighestSeenAcceptedModelRevision { get; set; }

    /// <summary>Gets or sets the actual revision range withdrawn, independently of the highest observed publication.</summary>
    public long WithdrawnThroughModelRevision { get; set; }

    /// <summary>Gets or sets a value indicating whether regular lifecycle retirement removed the personal checkpoint, not its trust receipts.</summary>
    public bool ModelRetired { get; set; }

    /// <summary>Gets or sets cumulative retirement time, retained after fresh approval to suppress copied-back older publications.</summary>
    public DateTime? RetiredAtUtc { get; set; }

    /// <summary>Gets or sets the durable retirement revision boundary; null preserves legacy timestamp receipts.</summary>
    public long? RetiredThroughModelRevision { get; set; }

    /// <summary>Gets or sets at most two exact post-retirement publication receipts committed before checkpoint replacement; unknown older revisions remain timestamp-protected.</summary>
    public string[] RetirementApprovalDigests { get; set; } = [];

    /// <summary>Gets or sets the original published serving trace reason, independent of the latest cycle outcome.</summary>
    public string? ProvisionalServingReason { get; set; }

    /// <summary>Gets or sets outcome-independent progress through bounded fresh acceptance blocks.</summary>
    public long AcceptanceBlockCursor { get; set; }

    /// <summary>Gets or sets a value indicating whether fresh counterevidence suppressed an operating model without overwriting it.</summary>
    [JsonRequired]
    public bool LegacyModelSuppressed { get; set; }

    /// <summary>Gets or sets actual independent evidence for legacy withdrawal, not a fabricated original acceptance.</summary>
    public AdmissionUtility? LegacyWithdrawalUtility { get; set; }

    /// <summary>Gets or sets the observed independent block supporting legacy suppression.</summary>
    public Guid[] LegacyWithdrawalObservationIds { get; set; } = [];

    /// <summary>Gets or sets at most ten actual mixture assessments, including explicitly unknown metrics.</summary>
    public List<EnsembleScoringStrategy.MetricsSnapshot> MetricsHistory { get; set; } = [];

    /// <summary>A calibration-only result valid while its policy, model and effective input cohort remain unchanged.</summary>
    internal sealed record OperatingNoSelection(string InputDigest, string EffectiveEvidenceDigest, int PolicyVersion, long ModelRevision, DateTime EvaluatedAtUtc)
    {
        /// <summary>Gets the revision-zero Learned starting coordinates, separate from acceptance reservation digests.</summary>
        public string? LearnedSeedDigest { get; init; }

        /// <summary>Gets the optimizer-input proof version; absent legacy proofs cannot establish unchanged fitting.</summary>
        public int OptimizerInputVersion { get; init; }

        /// <summary>Gets the exact absolute effective fitting weights used by the optimizer, without mass normalization.</summary>
        public string? EffectiveFittingWeightDigest { get; init; }

        /// <summary>Gets the requested Neural fitting mode; absent legacy mode remains unknown.</summary>
        public bool? TrainNeural { get; init; }
    }
}
