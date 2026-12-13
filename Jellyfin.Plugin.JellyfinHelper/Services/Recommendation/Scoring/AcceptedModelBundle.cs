using System;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>One atomic accepted v6 model version; transaction metadata is independent of parameter schema.</summary>
internal sealed class AcceptedModelBundle
{
    /// <summary>Gets or sets the compound-model metadata version.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Gets or sets the uniform feature-derivation cohort of this publication, outside v6 parameter dimensions. Missing old metadata remains unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FeatureDerivationVersion { get; set; }

    /// <summary>Gets or sets the pinned Neural component's own fitting provenance; missing old metadata is never inferred from the compound marker.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int NeuralFeatureDerivationVersion { get; set; }

    /// <summary>Gets or sets a value indicating whether the checkpoint is allowed for bounded serving but has no verified ranking approval.</summary>
    public bool IsProvisional { get; set; }

    /// <summary>Gets or sets the completed provisional operating-policy revision; absent older snapshots remain upgradeable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ProvisionalOperatingPolicyVersion { get; set; }

    /// <summary>Gets or sets calibration-only loss for provisional serving; never substituted for acceptance utility.</summary>
    public double? CalibrationLoss { get; set; }

    /// <summary>Gets or sets the independently calibrated borrowed Neural loss when Learned fitting lineage is retained; absent metadata requires full predictor retention.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? BorrowedNeuralCalibrationLoss { get; set; }

    /// <summary>Gets or sets the unique observed calibration support for provisional serving.</summary>
    public int CalibrationTitleCount { get; set; }

    /// <summary>Gets or sets the exact-input digest for replay-idempotent provisional correction, excluding acceptance outcomes.</summary>
    public string? OperatingInputDigest { get; set; }

    /// <summary>Gets or sets the accepted learned coordinates.</summary>
    public LearnedScoringStrategy.WeightsData Learned { get; set; } = new();

    /// <summary>Gets or sets the pinned Neural version, including borrowed personal-model coordinates.</summary>
    public NeuralScoringStrategy.NeuralWeightsData? Neural { get; set; }

    /// <summary>Gets or sets the accepted complete scoring mixture.</summary>
    public AdmissionMixture Mixture { get; set; }

    /// <summary>Gets or sets the unchanged maturity/configuration ceiling at acceptance.</summary>
    public double AlphaCap { get; set; }

    /// <summary>Gets or sets the absolute Neural influence ceiling.</summary>
    public double NeuralCap { get; set; }

    /// <summary>Gets or sets the model revision; diagnostics refresh must never invent a trained revision.</summary>
    public long Revision { get; set; }

    /// <summary>Gets or sets when these accepted weights were fitted.</summary>
    public DateTime TrainedAtUtc { get; set; }

    /// <summary>Gets or sets fresh serving approval time, including restoration of historically fitted parameters.</summary>
    public DateTime? PublishedAtUtc { get; set; }

    /// <summary>Gets or sets the source revision for historical fresh approval or provisional parameter retention; lineage alone is never acceptance proof.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RestoredFromRevision { get; set; }

    /// <summary>Gets or sets this version's evaluated title block, or the cumulative set in pre-ledger bundles.</summary>
    public Guid[] AcceptanceObservationIds { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether the exact external reuse ledger must exist before further admissions.</summary>
    public bool AcceptanceLedgerRequired { get; set; }

    /// <summary>Gets or sets the independently measured utility attached to this version.</summary>
    public AdmissionUtility? Utility { get; set; }

    /// <summary>Gets or sets the bounded maturity/trend metadata paired with these weights.</summary>
    public EnsembleScoringStrategy.EnsembleStateData State { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether fresh counterevidence withdrew influence without deleting weights.</summary>
    public bool Retired { get; set; }

    /// <summary>Gets or sets independent evidence that the heuristic now outperforms this incumbent.</summary>
    public AdmissionUtility? RetirementUtility { get; set; }
}
