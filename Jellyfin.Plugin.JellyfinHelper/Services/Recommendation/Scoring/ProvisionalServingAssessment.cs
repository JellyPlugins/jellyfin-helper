using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>Calibration-only serving measurements, separate from the preserved independent admission evidence and utility.</summary>
/// <param name="IndependentReason">The actual independent evidence limitation, never a provisional approval.</param>
/// <param name="IndependentCandidate">The candidate selected exclusively by independent calibration, when available.</param>
/// <param name="MaturityTarget">The requested maturity-bounded mixture before quality damping.</param>
/// <param name="MaturityTargetCalibration">Component losses measured for exactly that target.</param>
/// <param name="AttemptedMixture">The damped/approached mixture tested before any retained-parameter fallback.</param>
/// <param name="AttemptedCalibration">Component losses measured for exactly that attempt.</param>
/// <param name="SelectedCalibration">The final calibration measurements paired with the decision's serving mixture.</param>
internal sealed record ProvisionalServingAssessment(
    [property: JsonRequired] string IndependentReason,
    [property: JsonRequired] AdmissionMixture IndependentCandidate,
    [property: JsonRequired] AdmissionMixture MaturityTarget,
    [property: JsonRequired] EnsembleAdmissionEvaluator.ServingCalibration MaturityTargetCalibration,
    [property: JsonRequired] AdmissionMixture AttemptedMixture,
    [property: JsonRequired] EnsembleAdmissionEvaluator.ServingCalibration AttemptedCalibration,
    [property: JsonRequired] EnsembleAdmissionEvaluator.ServingCalibration SelectedCalibration)
{
    /// <summary>Gets the unchanged incumbent coefficients tested with fresh predictors, null when not evaluated.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdmissionMixture? FrozenIncumbentMixture { get; init; }

    /// <summary>Gets fresh-predictor calibration at the incumbent coefficients, never the retained model's loss.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EnsembleAdmissionEvaluator.ServingCalibration? FrozenIncumbentCalibration { get; init; }

    internal bool Valid()
        => IndependentReason is "HomogeneousObservedOutcomes" or "InsufficientIndependentRankingEvidence"
            && ValidMixture(IndependentCandidate) && ValidMixture(MaturityTarget) && ValidMixture(AttemptedMixture)
            && ValidCalibration(MaturityTargetCalibration) && ValidCalibration(AttemptedCalibration) && ValidCalibration(SelectedCalibration)
            && ((FrozenIncumbentMixture is null && FrozenIncumbentCalibration is null)
                || (FrozenIncumbentMixture is { } mixture && ValidMixture(mixture) && ValidCalibration(FrozenIncumbentCalibration)
                    && (mixture.Neural <= 0 || FrozenIncumbentCalibration!.NeuralLoss is not null)
                    && FrozenIncumbentCalibration!.Titles == AttemptedCalibration.Titles
                    && FrozenIncumbentCalibration.IncumbentLoss.Equals(AttemptedCalibration.IncumbentLoss)
                    && EqualityComparer<double>.Default.Equals(FrozenIncumbentCalibration.LearnedLoss, AttemptedCalibration.LearnedLoss)
                    && FrozenIncumbentCalibration.NeuralLoss.Equals(AttemptedCalibration.NeuralLoss)
                    && EqualityComparer<double>.Default.Equals(FrozenIncumbentCalibration.HeuristicLoss, AttemptedCalibration.HeuristicLoss)));

    private static bool ValidMixture(AdmissionMixture mixture)
        => double.IsFinite(mixture.Learned) && mixture.Learned >= 0 && double.IsFinite(mixture.Neural) && mixture.Neural >= 0 && mixture.Alpha <= 1 + 1e-12;

    private static bool ValidCalibration(EnsembleAdmissionEvaluator.ServingCalibration? calibration)
        => calibration is not null && calibration.Titles >= LearnedScoringStrategy.MinExamplesPerFold
            && ValidLoss(calibration.MixtureLoss) && ValidLoss(calibration.LearnedLoss) && ValidLoss(calibration.HeuristicLoss)
            && (calibration.NeuralLoss is null || ValidLoss(calibration.NeuralLoss.Value))
            && (calibration.IncumbentLoss is null || ValidLoss(calibration.IncumbentLoss.Value));

    private static bool ValidLoss(double value) => double.IsFinite(value) && value is >= 0 and <= 1 + 1e-12;
}
