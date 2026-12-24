using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>Calibrates one candidate and independently screens its calibration and per-user ranking utility.</summary>
internal static class EnsembleAdmissionEvaluator
{
    /// <summary>Minimum effective independent titles in each coefficient-selection and acceptance slice.</summary>
    internal const int MinimumEffectiveTitles = 20;

    /// <summary>Minimum effective observed titles for descriptive source loss safety, not ranking proof.</summary>
    internal const int MinimumEffectiveSourceLossTitles = 6;

    /// <summary>Deterministic paired resamples; predictions are never recomputed inside this loop.</summary>
    internal const int BootstrapReplicates = 2048;

    /// <summary>Bounds one evaluation/archived evidence block, not the lifetime number of spent titles.</summary>
    internal const int MaximumEvaluationTitles = 4096;

    private const double StandardErrorMultiplier = 2.5;
    private const int BootstrapTailDivisor = 60;
    private const int FullListRankingK = 20;
    private const double MetricRoundingTolerance = 1e-12;

    private enum EvidenceDomain
    {
        Unknown,
        Library,
        External
    }

    /// <summary>Evaluates one preselected mixture; rejection never reselects coefficients using acceptance labels.</summary>
    /// <param name="calibration">Independent coefficient-selection observations.</param>
    /// <param name="acceptance">Separate final observations, not used for fitting or calibration.</param>
    /// <param name="models">Detached/coherent prediction sources.</param>
    /// <param name="referenceTime">The fixed time for evidence eligibility and decay.</param>
    /// <param name="alphaCap">The unchanged sigmoid maturity ceiling.</param>
    /// <param name="neuralCap">The absolute Neural influence ceiling after its existing maturity ramp.</param>
    /// <param name="reserveEvidence">Optional lifecycle reservation before informative acceptance utility is examined.</param>
    /// <returns>An immutable decision; applying or persisting it is a separate lifecycle responsibility.</returns>
    internal static AdmissionDecision Evaluate(
        IReadOnlyList<TrainingExample> calibration,
        IReadOnlyList<TrainingExample> acceptance,
        AdmissionModels models,
        DateTime referenceTime,
        double alphaCap,
        double neuralCap,
        Func<IReadOnlyCollection<Guid>, string?>? reserveEvidence = null)
    {
        ValidateAdmissionInputs(calibration, acceptance, models, alphaCap, neuralCap);
        if (!FeatureDerivationContract.TryResolveUniformVersion(calibration.Concat(acceptance), out var derivationVersion))
        {
            return AdmissionDecision.Unknown("MixedOrUnsupportedFeatureDerivationEvidence", calibration.Count, acceptance.Count);
        }

        var cal = CaptureEvidence(calibration, referenceTime);
        var test = CaptureEvidence(acceptance, referenceTime);
        if (cal.Select(row => (row.UserId, row.ObservationId)).Intersect(test.Select(row => (row.UserId, row.ObservationId))).Any())
        {
            return AdmissionDecision.Unknown("OverlappingEvidence", cal.Length, test.Length);
        }

        var plan = PrepareCalibration(cal, test.Length, models, alphaCap, neuralCap);
        if (plan.Limitation is { } limitation)
        {
            return ResolveChoiceLimitation(limitation, calibration, acceptance, models, referenceTime, (alphaCap, neuralCap), reserveEvidence) with { FeatureDerivationVersion = derivationVersion };
        }

        var availableAcceptanceTitles = test.Length;
        var originalAcceptance = test;
        var sourceRows = DomainSafetyRows(test);
        var testUsers = MixedUsers(test).ToHashSet();
        test = test.Where(row => plan.Users.Contains(row.UserId) && testUsers.Contains(row.UserId)).ToArray();
        if (!HasSupport(test))
        {
            var reason = testUsers.Count == 0 ? "HomogeneousObservedOutcomes" : "InsufficientIndependentRankingEvidence";
            // Calibration has already selected ordinary admission and its fixed mixture.
            // Acceptance outcomes may reject/withhold it, never select another procedure.
            return AdmissionDecision.Unknown(reason, plan.Rows.Length, availableAcceptanceTitles) with { Candidate = plan.Selected };
        }

        var rankingIds = test.Select(row => (row.UserId, row.ObservationId)).ToHashSet();
        var examined = test.Concat(sourceRows).DistinctBy(row => (row.UserId, row.ObservationId)).ToArray();
        var reservationFailure = ReserveEvidence(examined, reserveEvidence);
        if (reservationFailure is not null)
        {
            return AdmissionDecision.Unknown(reservationFailure, plan.Rows.Length, test.Length) with { Candidate = plan.Selected };
        }

        test = ScoreEvidence(test, models, neuralCap > 0);
        if (!ValidScores(test))
        {
            return AdmissionDecision.Unknown("InvalidPrediction", plan.Rows.Length, test.Length) with { Candidate = plan.Selected, ExaminedObservationIds = test.Select(row => row.ObservationId).Distinct().ToArray() };
        }

        examined = test.Concat(ScoreEvidence(sourceRows.Where(row => !rankingIds.Contains((row.UserId, row.ObservationId))).ToArray(), models, neuralCap > 0)).ToArray();
        if (!ValidScores(examined))
        {
            return AdmissionDecision.Unknown("InvalidPrediction", plan.Rows.Length, test.Length) with { Candidate = plan.Selected, ExaminedObservationIds = examined.Select(row => row.ObservationId).Distinct().ToArray() };
        }

        test = examined.Where(row => rankingIds.Contains((row.UserId, row.ObservationId))).ToArray();
        return AssessSelectedMixture(plan, test, models.Incumbent is not null, examined, originalAcceptance) with
        {
            FeatureDerivationVersion = derivationVersion,
            ExaminedObservationIds = examined.Select(row => row.ObservationId).Distinct().ToArray()
        };
    }

    private static AdmissionDecision ResolveChoiceLimitation(AdmissionDecision limitation, IReadOnlyList<TrainingExample> calibration, IReadOnlyList<TrainingExample> acceptance, AdmissionModels models, DateTime referenceTime, (double Alpha, double Neural) caps, Func<IReadOnlyCollection<Guid>, string?>? reserve)
    {
        if (limitation.Reason is not ("HomogeneousObservedOutcomes" or "InsufficientIndependentRankingEvidence"))
        {
            return limitation;
        }

        return ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance, models, referenceTime, caps, reserve) ?? limitation;
    }

    private static void ValidateAdmissionInputs(IReadOnlyList<TrainingExample> calibration, IReadOnlyList<TrainingExample> acceptance, AdmissionModels models, double alphaCap, double neuralCap)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        ArgumentNullException.ThrowIfNull(acceptance);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(models.Heuristic);
        ArgumentNullException.ThrowIfNull(models.Learned);
        if (!double.IsFinite(alphaCap) || alphaCap is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(alphaCap));
        }

        if (!double.IsFinite(neuralCap) || neuralCap < 0 || neuralCap > alphaCap)
        {
            throw new ArgumentOutOfRangeException(nameof(neuralCap));
        }
    }

    private static CalibrationPlan PrepareCalibration(EvidenceRow[] cal, int acceptanceTitles, AdmissionModels models, double alphaCap, double neuralCap)
    {
        var originalCalibration = cal;
        var sourceRows = DomainSafetyRows(cal);
        // A cross-user positive/negative difference is not evidence that either user's own ranking is useful.
        var eligibleUsers = MixedUsers(cal).ToHashSet();
        if (eligibleUsers.Count == 0)
        {
            return new CalibrationPlan(cal, eligibleUsers, default, default, AdmissionDecision.Unknown("HomogeneousObservedOutcomes", cal.Length, acceptanceTitles));
        }

        cal = cal.Where(row => eligibleUsers.Contains(row.UserId)).ToArray();
        if (!HasSupport(cal))
        {
            return new CalibrationPlan(cal, eligibleUsers, default, default, AdmissionDecision.Unknown("InsufficientIndependentRankingEvidence", cal.Length, acceptanceTitles));
        }

        // Selection depends exclusively on calibration, including its user eligibility and prediction checks.
        var rankingIds = cal.Select(row => (row.UserId, row.ObservationId)).ToHashSet();
        var scored = ScoreEvidence(cal.Concat(sourceRows).DistinctBy(row => (row.UserId, row.ObservationId)).ToArray(), models, neuralCap > 0);
        if (!ValidScores(scored))
        {
            return new CalibrationPlan(cal, eligibleUsers, default, default, AdmissionDecision.Unknown("InvalidPrediction", cal.Length, acceptanceTitles));
        }

        cal = scored.Where(row => rankingIds.Contains((row.UserId, row.ObservationId))).ToArray();
        var noNeural = Calibrate(cal, alphaCap, 0);
        var selected = Calibrate(cal, alphaCap, models.Neural is null ? 0 : neuralCap);
        if (selected.Neural > 0 && !HasNeuralIncrement(cal, selected, noNeural))
        {
            selected = noNeural;
        }

        if (!SupportedDomainsSafe(scored, row => selected.Score(row.Scores), row => row.Scores.Heuristic, originalCalibration))
        {
            return new CalibrationPlan(cal, eligibleUsers, selected, noNeural, AdmissionDecision.Unknown("CalibrationDomainRegression", cal.Length, acceptanceTitles) with { Candidate = selected });
        }

        return new CalibrationPlan(cal, eligibleUsers, selected, noNeural, null);
    }

    private static bool ValidScores(EvidenceRow[] rows)
        => rows.All(row => ValidPrediction(row.Scores.Heuristic) && ValidPrediction(row.Scores.Learned)
            && ValidPrediction(row.Scores.Neural) && ValidPrediction(row.Scores.Incumbent));

    private static AdmissionDecision AssessSelectedMixture(CalibrationPlan plan, EvidenceRow[] test, bool hasIncumbent, EvidenceRow[] sourceRows, EvidenceRow[] originalAcceptance)
    {
        var selected = plan.Selected;
        AdmissionMixture heuristic = default;
        var weights = MacroWeights(test);
        var groups = BuildResamplingGroups(test);
        var lowerH = ImprovementLowerBound(test, row => row.Scores.Heuristic, row => selected.Score(row.Scores), weights, groups);
        var lowerN = selected.Neural > 0
            ? ImprovementLowerBound(test, row => plan.NoNeural.Score(row.Scores), row => selected.Score(row.Scores), weights, groups)
            : (double?)null;
        var lowerIncumbent = hasIncumbent
            ? ImprovementLowerBound(test, row => row.Scores.Incumbent, row => selected.Score(row.Scores), weights, groups)
            : (double?)null;
        var accepted = lowerH > 0 && RankSafe(test, selected, heuristic)
            && SupportedDomainsSafe(sourceRows, row => selected.Score(row.Scores), row => row.Scores.Heuristic, originalAcceptance)
            && (selected.Neural <= 0 || (lowerN > 0 && HasNeuralRankingIncrement(test, selected, plan.NoNeural)))
            && (!hasIncumbent || (lowerIncumbent > 0 && RankSafeAgainstIncumbent(test, selected)
                && SupportedDomainsSafe(sourceRows, row => selected.Score(row.Scores), row => row.Scores.Incumbent, originalAcceptance)));

        return new AdmissionDecision(
            accepted,
            accepted ? "Accepted" : "RejectedIndependentUtility",
            selected,
            new AdmissionEvidence(plan.Rows.Length, test.Length, EffectiveTitles(plan.Rows), EffectiveTitles(test)),
            new AdmissionUtility(
                Loss(test, row => selected.Score(row.Scores), weights),
                MeanNdcg(test, row => selected.Score(row.Scores), FullListRankingK),
                lowerH,
                lowerN,
                lowerIncumbent)
            {
                CandidatePrecisionAtK = MeanRankingMetric(test, row => selected.Score(row.Scores), RankingMetrics.ComputePrecisionAtK),
                CandidateRecallAtK = MeanRankingMetric(test, row => selected.Score(row.Scores), RankingMetrics.ComputeRecallAtK),
                CandidateNdcgAtK = MeanNdcg(test, row => selected.Score(row.Scores), RankingMetrics.DefaultK)
            });
    }

    private static bool ValidPrediction(double score) => double.IsFinite(score) && score is >= 0 and <= 1;

    /// <summary>Measures checkpoint selection on calibration only, using already contextualized fixed predictors.</summary>
    /// <param name="examples">Calibration observations, never independent acceptance labels.</param>
    /// <param name="candidate">The member or explicitly pinned mixture, contextualized exactly once by the caller.</param>
    /// <param name="baseline">The initial member checkpoint or explicitly pinned baseline mixture, with the same context.</param>
    /// <param name="referenceTime">Captured eligibility and temporal-weighting clock.</param>
    /// <returns>Macro-user loss and within-user ranking non-regression; invalid or absent evidence has infinite loss.</returns>
    internal static CheckpointCalibration EvaluateCheckpointCalibration(IReadOnlyList<TrainingExample> examples, IScoringStrategy candidate, IScoringStrategy baseline, DateTime referenceTime)
    {
        ArgumentNullException.ThrowIfNull(examples);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(baseline);
        if (!FeatureDerivationContract.TryResolveUniformVersion(examples, out _))
        {
            return new CheckpointCalibration(double.PositiveInfinity, double.PositiveInfinity, false, false);
        }

        var rows = CaptureEvidence(examples, referenceTime);
        if (rows.Length == 0)
        {
            return new CheckpointCalibration(double.PositiveInfinity, double.PositiveInfinity, false, false);
        }

        rows = rows.Select(row => row with { Scores = new AdmissionScores(baseline.Score(row.Features), candidate.Score(row.Features), 0, 0) }).ToArray();
        if (!ValidScores(rows))
        {
            return new CheckpointCalibration(double.PositiveInfinity, double.PositiveInfinity, false, false);
        }

        var mixedUsers = MixedUsers(rows).ToHashSet();
        var rankingRows = rows.Where(row => mixedUsers.Contains(row.UserId)).ToArray();
        return new CheckpointCalibration(Loss(rows, row => row.Scores.Learned), Loss(rows, row => row.Scores.Heuristic), rankingRows.Length > 0, RankSafe(rankingRows, row => row.Scores.Learned, row => row.Scores.Heuristic)
            && SupportedDomainsSafe(rows, row => row.Scores.Learned, row => row.Scores.Heuristic));
    }

    /// <summary>Measures calibration-only serving quality without claiming independently verified discrimination.</summary>
    /// <param name="calibration">Permanent calibration observations, never acceptance labels.</param>
    /// <param name="models">Fixed prediction snapshots.</param>
    /// <param name="mixture">The maturity-bounded operational mixture to measure.</param>
    /// <param name="referenceTime">Fixed eligibility/decay time.</param>
    /// <returns>Calibration metrics, or null if even the limited operational support is unavailable.</returns>
    internal static ServingCalibration? EvaluateServingCalibration(IReadOnlyList<TrainingExample> calibration, AdmissionModels models, AdmissionMixture mixture, DateTime referenceTime)
    {
        if (!FeatureDerivationContract.TryResolveUniformVersion(calibration, out _))
        {
            return null;
        }

        if (mixture.Neural > 0 && models.Neural is null)
        {
            return null;
        }

        var rows = CaptureEvidence(calibration, referenceTime);
        if (rows.Length < LearnedScoringStrategy.MinExamplesPerFold || EffectiveTitles(rows) + MetricRoundingTolerance < LearnedScoringStrategy.MinExamplesPerFold)
        {
            return null;
        }

        rows = ScoreEvidence(rows, models, models.Neural is not null);
        if (!ValidScores(rows))
        {
            return null;
        }

        var mixedUsers = MixedUsers(rows).ToHashSet();
        var rankingRows = rows.Where(row => mixedUsers.Contains(row.UserId)).ToArray();
        return new ServingCalibration(rows.Length, Loss(rows, row => mixture.Score(row.Scores)), Loss(rows, row => row.Scores.Learned), models.Neural is null ? null : Loss(rows, row => row.Scores.Neural))
        {
            HeuristicLoss = Loss(rows, row => row.Scores.Heuristic),
            IncumbentLoss = models.Incumbent is null ? null : Loss(rows, row => row.Scores.Incumbent),
            RankingSafe = RankSafe(rankingRows, row => mixture.Score(row.Scores), row => row.Scores.Heuristic)
                && SupportedDomainsSafe(rows, row => mixture.Score(row.Scores), row => row.Scores.Heuristic)
                && (models.Incumbent is null || (RankSafeAgainstIncumbent(rankingRows, mixture)
                    && SupportedDomainsSafe(rows, row => mixture.Score(row.Scores), row => row.Scores.Incumbent))),
            SupportedDomains = MeasureSupportedDomains(rows, row => mixture.Score(row.Scores), models.Incumbent is not null),
            UnknownOriginTitles = rows.Count(row => row.Domain == EvidenceDomain.Unknown),
            RankingPolicyVersion = RankingMetrics.PolicyVersion
        };
    }

    /// <summary>Checks calibration-only support without scoring predictors or examining acceptance outcomes.</summary>
    /// <param name="calibration">The permanently reserved calibration slice.</param>
    /// <param name="referenceTime">The same fixed clock used by fitting and admission.</param>
    /// <returns>Whether limited serving calibration has enough effective observed titles.</returns>
    internal static bool HasServingCalibrationSupport(IReadOnlyList<TrainingExample> calibration, DateTime referenceTime)
    {
        if (!FeatureDerivationContract.TryResolveUniformVersion(calibration, out _))
        {
            return false;
        }

        var rows = CaptureEvidence(calibration, referenceTime);
        return rows.Length >= LearnedScoringStrategy.MinExamplesPerFold
            && EffectiveTitles(rows) + MetricRoundingTolerance >= LearnedScoringStrategy.MinExamplesPerFold;
    }

    /// <summary>Selects a deterministic, user-balanced block without inspecting outcomes or prediction quality.</summary>
    /// <param name="examples">One partition, already excluding spent acceptance identities where applicable.</param>
    /// <returns>A bounded block; unused new identities remain available for later independent rounds.</returns>
    internal static TrainingExample[] SelectEvaluationBlock(IEnumerable<TrainingExample> examples)
        => SelectEvaluationBlock(examples, 0, out _, DateTime.UtcNow);

    internal static TrainingExample[] SelectEvaluationBlock(IEnumerable<TrainingExample> examples, DateTime referenceTime)
        => SelectEvaluationBlock(examples, 0, out _, referenceTime);

    /// <summary>Rotates a bounded balanced block using only identities, never labels, scores or admission results.</summary>
    /// <param name="examples">Fresh observations in one permanent partition.</param>
    /// <param name="offset">Persisted outcome-independent row rotation.</param>
    /// <param name="nextOffset">Next rotation, unchanged when the entire partition fits.</param>
    /// <returns>A unique bounded block; rotation does not spend or create evidence.</returns>
    internal static TrainingExample[] SelectEvaluationBlock(IEnumerable<TrainingExample> examples, long offset, out long nextOffset)
        => SelectEvaluationBlock(examples, offset, out nextOffset, DateTime.UtcNow);

    internal static TrainingExample[] SelectEvaluationBlock(IEnumerable<TrainingExample> examples, long offset, out long nextOffset, DateTime referenceTime)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        nextOffset = offset;
        var users = examples.GroupBy(row => (row.UserId, row.ObservationId))
            .Select(group => SelectObservationView(group, referenceTime))
            .GroupBy(row => row.UserId).OrderBy(group => group.Key)
            .Select(group => group.OrderBy(row => row.ObservationId).ToArray()).ToArray();
        var selected = new List<TrainingExample>();
        var truncated = users.Sum(rows => (long)rows.Length) > MaximumEvaluationTitles;
        var depth = users.Length == 0 ? 0 : Math.Min(users.Max(rows => rows.Length), MaximumEvaluationTitles);
        for (var index = 0; index < depth; index++)
        {
            foreach (var user in users.Where(rows => index < rows.Length))
            {
                var position = (int)((index + (offset % user.Length)) % user.Length);
                selected.Add(user[position]);
                if (selected.Count == MaximumEvaluationTitles)
                {
                    nextOffset = AdvanceEvaluationCursor(offset, index + 1, truncated);
                    return selected.ToArray();
                }
            }
        }

        return selected.ToArray();
    }

    internal static TrainingExample SelectObservationView(IEnumerable<TrainingExample> rows, DateTime referenceTime)
    {
        var ordered = rows.OrderByDescending(row => row.GeneratedAtUtc).ToArray();
        // An undated fitting opinion cannot borrow a retained outcome's date or choice proof.
        var latestOutcome = ordered.FirstOrDefault(row => row.IsObserved && !row.HasUnknownOutcomeAge) ?? ordered[0];
        var effective = ordered.Where(row => row.ComputeEffectiveWeight(referenceTime) >= LearnedScoringStrategy.MinSampleWeight).ToArray();
        var fallback = effective.FirstOrDefault() ?? ordered[0];
        // Fresh explicit negative outcomes supersede old positive comparisons. Otherwise
        // keep the original valid choice view instead of losing it to a newer publication.
        if (latestOutcome.IsObserved && latestOutcome.Label <= .5)
        {
            return latestOutcome;
        }

        var selected = effective.FirstOrDefault(row => row.IsObserved && row.Label > .5 && row.Choice?.IsValid(row.ObservationId, referenceTime) == true) ?? fallback;
        if (ReferenceEquals(selected, latestOutcome))
        {
            return selected;
        }

        var copy = selected.Copy();
        copy.Label = latestOutcome.Label;
        return copy;
    }

    internal static bool HasOrdinaryRankingSupport(IReadOnlyList<TrainingExample> examples, DateTime referenceTime)
    {
        var rows = CaptureEvidence(examples, referenceTime);
        var users = MixedUsers(rows).ToHashSet();
        return HasSupport(rows.Where(row => users.Contains(row.UserId)).ToArray());
    }

    internal static TrainingExample[] SelectOrdinaryAcceptanceEvidence(IReadOnlyList<TrainingExample> calibration, IReadOnlyList<TrainingExample> acceptance, DateTime referenceTime)
    {
        var users = MixedUsers(CaptureEvidence(calibration, referenceTime)).ToHashSet();
        var rows = CaptureEvidence(acceptance, referenceTime);
        var domains = DomainSafetyRows(rows).Select(row => row.Domain).ToHashSet();
        // Preserve domain support context here; only actually examined loss/ranking rows are later reserved.
        var sourceIds = rows.Where(row => domains.Contains(row.Domain)).Select(row => row.ObservationId).ToHashSet();
        return acceptance.Where(row => users.Contains(row.UserId) || sourceIds.Contains(row.ObservationId)).ToArray();
    }

    private static long AdvanceEvaluationCursor(long offset, int advance, bool truncated)
    {
        if (!truncated)
        {
            return offset;
        }

        return offset <= long.MaxValue - advance ? offset + advance : 0;
    }

    /// <summary>Checks whether fresh acceptance can inform any independent evaluation, without choosing coefficients.</summary>
    /// <param name="examples">Fresh, unspent acceptance observations.</param>
    /// <param name="referenceTime">Fixed eligibility/decay reference.</param>
    /// <returns>True when there is effective mixed-outcome support; homogeneous/insufficient evidence stays unspent.</returns>
    internal static bool HasIndependentAcceptanceSupport(IReadOnlyList<TrainingExample> examples, DateTime referenceTime)
    {
        var rows = CaptureEvidence(examples, referenceTime);
        var mixed = MixedUsers(rows).ToHashSet();
        return HasSupport(rows.Where(row => mixed.Contains(row.UserId)).ToArray()) || ChoiceRankingAdmissionEvaluator.HasSupport(examples, referenceTime);
    }

    /// <summary>Tests new observed counterevidence against a pinned incumbent, independently of challenger success.</summary>
    /// <param name="acceptance">Fresh acceptance outcomes.</param>
    /// <param name="heuristic">The actual heuristic reference.</param>
    /// <param name="incumbent">Pinned current model predictions.</param>
    /// <param name="referenceTime">Fixed eligibility/decay time.</param>
    /// <param name="reserveEvidence">Optional reservation of the observed block, including informative no-withdrawal results.</param>
    /// <returns>Withdrawal evidence, or null when harm is unknown or not established.</returns>
    internal static AdmissionUtility? EvaluateWithdrawal(IReadOnlyList<TrainingExample> acceptance, IScoringStrategy heuristic, IScoringStrategy incumbent, DateTime referenceTime, Func<IReadOnlyCollection<Guid>, string?>? reserveEvidence = null)
    {
        var rows = CaptureEvidence(acceptance, referenceTime);
        var mixed = MixedUsers(rows).ToHashSet();
        rows = rows.Where(row => mixed.Contains(row.UserId)).ToArray();
        if (!HasSupport(rows))
        {
            return null;
        }

        if (ReserveEvidence(rows, reserveEvidence) is not null)
        {
            return null;
        }

        rows = ScoreEvidence(rows, new AdmissionModels(heuristic, heuristic, Incumbent: incumbent), false);
        if (rows.Any(row => !ValidPrediction(row.Scores.Heuristic) || !ValidPrediction(row.Scores.Incumbent)))
        {
            return null;
        }

        var lower = ImprovementLowerBound(rows, row => row.Scores.Incumbent, row => row.Scores.Heuristic);
        if (lower <= 0 || !RankSafe(rows, row => row.Scores.Heuristic, row => row.Scores.Incumbent))
        {
            return null;
        }

        return new AdmissionUtility(Loss(rows, row => row.Scores.Heuristic), MeanNdcg(rows, row => row.Scores.Heuristic, FullListRankingK), null, null, lower);
    }

    /// <summary>Measures a fixed historical predictor; coefficients are never retuned on restoration acceptance labels.</summary>
    /// <param name="examples">Independent observed examples.</param>
    /// <param name="heuristic">Actual heuristic reference.</param>
    /// <param name="candidate">A fixed historical version.</param>
    /// <param name="incumbent">The current fixed version.</param>
    /// <param name="referenceTime">Fixed effective-weight reference.</param>
    /// <param name="reserveEvidence">Optional reservation when this call evaluates acceptance rather than calibration.</param>
    /// <returns>Calibration loss or independent restoration utility; unknown support is represented by null.</returns>
    internal static AdmissionUtility? EvaluateFixedVersion(IReadOnlyList<TrainingExample> examples, IScoringStrategy heuristic, IScoringStrategy candidate, IScoringStrategy incumbent, DateTime referenceTime, Func<IReadOnlyCollection<Guid>, string?>? reserveEvidence = null)
    {
        var rows = CaptureEvidence(examples, referenceTime);
        var originalRows = rows;
        var sourceRows = DomainSafetyRows(rows);
        var users = MixedUsers(rows).ToHashSet();
        rows = rows.Where(row => users.Contains(row.UserId)).ToArray();
        if (!HasSupport(rows))
        {
            return null;
        }

        var rankingIds = rows.Select(row => (row.UserId, row.ObservationId)).ToHashSet();
        var examined = rows.Concat(sourceRows).DistinctBy(row => (row.UserId, row.ObservationId)).ToArray();
        if (ReserveEvidence(examined, reserveEvidence) is not null)
        {
            return null;
        }

        examined = ScoreEvidence(examined, new AdmissionModels(heuristic, candidate, Incumbent: incumbent), false);
        if (!ValidScores(examined))
        {
            return null;
        }

        rows = examined.Where(row => rankingIds.Contains((row.UserId, row.ObservationId))).ToArray();
        var lowerH = ImprovementLowerBound(rows, row => row.Scores.Heuristic, row => row.Scores.Learned);
        var lowerCurrent = ImprovementLowerBound(rows, row => row.Scores.Incumbent, row => row.Scores.Learned);
        if (!RankSafe(rows, row => row.Scores.Learned, row => row.Scores.Heuristic)
            || !RankSafe(rows, row => row.Scores.Learned, row => row.Scores.Incumbent)
            || !SupportedDomainsSafe(examined, row => row.Scores.Learned, row => row.Scores.Heuristic, originalRows)
            || !SupportedDomainsSafe(examined, row => row.Scores.Learned, row => row.Scores.Incumbent, originalRows))
        {
            return null;
        }

        return new AdmissionUtility(Loss(rows, row => row.Scores.Learned), MeanNdcg(rows, row => row.Scores.Learned, FullListRankingK), lowerH, null, lowerCurrent);
    }

    /// <summary>Selects the strongest available no-Neural reference on calibration alone, never on restoration acceptance.</summary>
    /// <param name="calibration">Coefficient/reference selection evidence.</param>
    /// <param name="heuristic">Actual penalized heuristic.</param>
    /// <param name="learnedVersions">Pinned challenger, incumbent and historical linear predictors.</param>
    /// <param name="referenceTime">Fixed evidence eligibility/decay time.</param>
    /// <param name="alphaCap">The unchanged permitted ML ceiling.</param>
    /// <returns>A fixed no-Neural alternative, or null for insufficient/invalid calibration.</returns>
    internal static IScoringStrategy? CalibrateNoNeuralReference(IReadOnlyList<TrainingExample> calibration, IScoringStrategy heuristic, IReadOnlyList<IScoringStrategy> learnedVersions, DateTime referenceTime, double alphaCap)
    {
        var rows = CaptureEvidence(calibration, referenceTime);
        var users = MixedUsers(rows).ToHashSet();
        rows = rows.Where(row => users.Contains(row.UserId)).ToArray();
        if (!HasSupport(rows))
        {
            return null;
        }

        CalibratedNoNeuralPredictor? selected = null;
        var selectedLoss = double.PositiveInfinity;
        foreach (var learned in learnedVersions)
        {
            var scored = ScoreEvidence(rows, new AdmissionModels(heuristic, learned), false);
            if (scored.Any(row => !ValidPrediction(row.Scores.Heuristic) || !ValidPrediction(row.Scores.Learned)))
            {
                continue;
            }

            var mixture = Calibrate(scored, alphaCap, 0);
            var loss = Loss(scored, row => mixture.Score(row.Scores));
            if (loss < selectedLoss)
            {
                selected = new CalibratedNoNeuralPredictor(heuristic, learned, mixture);
                selectedLoss = loss;
            }
        }

        return selected;
    }

    /// <summary>Screens a fixed historical Neural mixture against its calibration-selected no-Neural alternative on new evidence.</summary>
    /// <param name="examples">Calibration or separate fresh acceptance evidence.</param>
    /// <param name="heuristic">Actual heuristic reference.</param>
    /// <param name="candidate">Fixed archived complete mixture.</param>
    /// <param name="noNeural">The fixed reference chosen on calibration.</param>
    /// <param name="referenceTime">Fixed eligibility/decay time.</param>
    /// <param name="reserveEvidence">Optional acceptance reservation; never supplied for coefficient selection.</param>
    /// <returns>Fresh positive incremental loss evidence with ranking gain, or null when unknown/harmful/redundant.</returns>
    internal static double? EvaluateFixedNeuralIncrement(IReadOnlyList<TrainingExample> examples, IScoringStrategy heuristic, IScoringStrategy candidate, IScoringStrategy noNeural, DateTime referenceTime, Func<IReadOnlyCollection<Guid>, string?>? reserveEvidence = null)
    {
        var rows = CaptureEvidence(examples, referenceTime);
        var originalRows = rows;
        var sourceRows = DomainSafetyRows(rows);
        var users = MixedUsers(rows).ToHashSet();
        rows = rows.Where(row => users.Contains(row.UserId)).ToArray();
        if (!HasSupport(rows))
        {
            return null;
        }

        var rankingIds = rows.Select(row => (row.UserId, row.ObservationId)).ToHashSet();
        var examined = rows.Concat(sourceRows).DistinctBy(row => (row.UserId, row.ObservationId)).ToArray();
        if (ReserveEvidence(examined, reserveEvidence) is not null)
        {
            return null;
        }

        examined = ScoreEvidence(examined, new AdmissionModels(heuristic, candidate, Incumbent: noNeural), false);
        if (!ValidScores(examined))
        {
            return null;
        }

        rows = examined.Where(row => rankingIds.Contains((row.UserId, row.ObservationId))).ToArray();
        var lower = ImprovementLowerBound(rows, row => row.Scores.Incumbent, row => row.Scores.Learned);
        if (lower > 0 && RankSafe(rows, row => row.Scores.Learned, row => row.Scores.Incumbent)
            && SupportedDomainsSafe(examined, row => row.Scores.Learned, row => row.Scores.Incumbent, originalRows)
            && MeanNdcg(rows, row => row.Scores.Learned, FullListRankingK) > MeanNdcg(rows, row => row.Scores.Incumbent, FullListRankingK) + MetricRoundingTolerance)
        {
            return lower;
        }

        return null;
    }

    /// <summary>Checks observed calibration eligibility before bounding its permanent partition, without inspecting prediction utility.</summary>
    /// <param name="example">An observation already assigned to calibration, never borrowed from fitting or acceptance.</param>
    /// <param name="referenceTime">The fixed eligibility and effective-weight clock.</param>
    /// <returns>Whether the observation can contribute dated calibration evidence.</returns>
    internal static bool IsCalibrationEligible(TrainingExample example, DateTime referenceTime)
        => example.IsObserved && !example.HasUnknownOutcomeAge && example.HasStableObservationId && example.ObservationId != Guid.Empty
            && example.ComputeEffectiveWeight(referenceTime) >= LearnedScoringStrategy.MinSampleWeight;

    private static EvidenceRow[] CaptureEvidence(IReadOnlyList<TrainingExample> examples, DateTime referenceTime)
        => examples.Where(example => IsCalibrationEligible(example, referenceTime))
            .GroupBy(example => (example.UserId, example.ObservationId))
            .Select(group => group.OrderByDescending(example => example.GeneratedAtUtc).First())
            .OrderBy(example => example.UserId).ThenBy(example => example.ObservationId)
            .Select(example => new EvidenceRow(
                example.UserId,
                example.ObservationId,
                example.Label,
                example.ComputeEffectiveWeight(referenceTime),
                example.Features,
                default,
                ResolveDomain(example)))
            .ToArray();

    private static string? ReserveEvidence(EvidenceRow[] rows, Func<IReadOnlyCollection<Guid>, string?>? reserve)
        => reserve?.Invoke(rows.Select(row => row.ObservationId).Distinct().ToArray());

    private static EvidenceRow[] ScoreEvidence(EvidenceRow[] rows, AdmissionModels models, bool scoreNeural)
        => rows.Select(row => row with
        {
            Scores = new AdmissionScores(
                models.Heuristic.Score(row.Features),
                models.Learned.Score(row.Features),
                scoreNeural && models.Neural is not null ? models.Neural.Score(row.Features) : 0,
                models.Incumbent?.Score(row.Features) ?? 0)
        }).ToArray();

    private static IEnumerable<Guid> MixedUsers(EvidenceRow[] rows)
        => rows.GroupBy(row => row.UserId).Where(group => group.Any(row => row.Label > RankingMetrics.DefaultRelevanceThreshold)
            && group.Any(row => row.Label <= RankingMetrics.DefaultRelevanceThreshold)).Select(group => group.Key);

    private static bool HasSupport(EvidenceRow[] rows)
        => rows.Length >= MinimumEffectiveTitles && EffectiveTitles(rows) + MetricRoundingTolerance >= MinimumEffectiveTitles;

    private static EvidenceDomain ResolveDomain(TrainingExample example)
        => example.PredictionOrigin switch
        {
            PredictionOrigin.Library => EvidenceDomain.Library,
            PredictionOrigin.SeerrPersonal or PredictionOrigin.TraktPersonal or PredictionOrigin.TraktTrending
                or PredictionOrigin.SimklPersonal or PredictionOrigin.SimklTrending => EvidenceDomain.External,
            PredictionOrigin.Unknown when example.Features.IsExternalCandidate => EvidenceDomain.External,
            _ => EvidenceDomain.Unknown
        };

    private static EvidenceRow[][] SupportedDomainSlices(EvidenceRow[] rows)
        => rows.Where(row => row.Domain != EvidenceDomain.Unknown).GroupBy(row => row.Domain)
            .Select(domain => domain.GroupBy(row => row.UserId)
                .Select(user => user.ToArray())
                .Where(user => MixedUsers(user).Any() && HasSupport(user))
                .SelectMany(user => user).ToArray())
            .Where(HasSupport).ToArray();

    private static EvidenceRow[][] SupportedLossSlices(EvidenceRow[] rows)
        => rows.Where(row => row.Domain != EvidenceDomain.Unknown).GroupBy(row => row.Domain).Select(domain => domain.ToArray())
            .Where(slice => slice.Length >= MinimumEffectiveSourceLossTitles && EffectiveTitles(slice) + MetricRoundingTolerance >= MinimumEffectiveSourceLossTitles).ToArray();

    private static EvidenceRow[] DomainSafetyRows(EvidenceRow[] rows)
        // Whole-domain macro loss can lack support even when one user's ranking is independently supported.
        => SupportedLossSlices(rows).Concat(SupportedDomainSlices(rows)).SelectMany(slice => slice)
            .DistinctBy(row => (row.UserId, row.ObservationId)).ToArray();

    private static bool SupportedDomainsSafe(EvidenceRow[] rows, Func<EvidenceRow, double> candidate, Func<EvidenceRow, double> reference, EvidenceRow[]? originalRows = null)
    {
        var lossIds = SupportedLossSlices(originalRows ?? rows).SelectMany(slice => slice).Select(row => (row.UserId, row.ObservationId)).ToHashSet();
        // Keeping ranking-only rows must not turn an unsupported whole-domain loss into a supported subset loss.
        return SupportedLossSlices(rows.Where(row => lossIds.Contains((row.UserId, row.ObservationId))).ToArray())
            .All(slice => Loss(slice, candidate) <= Loss(slice, reference) + MetricRoundingTolerance)
            && SupportedDomainSlices(rows).All(slice => RankSafe(slice, candidate, reference));
    }

    /// <summary>Identifies independently supported source loss or ranking evidence without reading prediction utility.</summary>
    /// <param name="examples">Observed examples in one evidence partition.</param>
    /// <param name="referenceTime">Captured effective-weight clock.</param>
    /// <returns>The supported source-safety title identities; homogeneous users contribute only to supported loss slices.</returns>
    internal static Guid[] SelectDomainSafetyObservationIds(IReadOnlyList<TrainingExample> examples, DateTime referenceTime)
        => DomainSafetyRows(CaptureEvidence(examples, referenceTime)).Select(row => row.ObservationId).Distinct().ToArray();

    /// <summary>Checks a fixed mixture on observed source losses; callers reserve acceptance identities before invoking this.</summary>
    /// <param name="examples">Calibration or already reserved acceptance observations.</param>
    /// <param name="models">Already contextualized prediction snapshots.</param>
    /// <param name="mixture">The fixed calibration-selected mixture.</param>
    /// <param name="referenceTime">Captured effective-weight clock.</param>
    /// <param name="againstIncumbent">Whether the incumbent is also a loss-safety reference.</param>
    /// <returns>Whether supported observed sources avoid loss and eligible ranking regressions.</returns>
    internal static bool EvaluateDomainSafety(IReadOnlyList<TrainingExample> examples, AdmissionModels models, AdmissionMixture mixture, DateTime referenceTime, bool againstIncumbent = false)
        => MeasureDomainSafety(examples, models, mixture, referenceTime, againstIncumbent).Safe;

    /// <summary>Separates invalid source predictions from finite regressions and records only scored source observations.</summary>
    /// <param name="examples">Calibration or already reserved acceptance observations.</param>
    /// <param name="models">Already contextualized prediction snapshots.</param>
    /// <param name="mixture">The fixed calibration-selected mixture.</param>
    /// <param name="referenceTime">Captured effective-weight clock.</param>
    /// <param name="againstIncumbent">Whether the incumbent is also a loss-safety reference.</param>
    /// <returns>Source safety, prediction validity and the exact scored source identities.</returns>
    internal static (bool Safe, bool ValidPredictions, Guid[] ExaminedObservationIds) MeasureDomainSafety(IReadOnlyList<TrainingExample> examples, AdmissionModels models, AdmissionMixture mixture, DateTime referenceTime, bool againstIncumbent = false)
    {
        var originalRows = CaptureEvidence(examples, referenceTime);
        var rows = DomainSafetyRows(originalRows);
        rows = ScoreEvidence(rows, models, mixture.Neural > 0);
        var valid = ValidScores(rows);
        var safe = valid && SupportedDomainsSafe(rows, row => mixture.Score(row.Scores), row => row.Scores.Heuristic, originalRows)
            && (!againstIncumbent || SupportedDomainsSafe(rows, row => mixture.Score(row.Scores), row => row.Scores.Incumbent, originalRows));
        return (safe, valid, rows.Select(row => row.ObservationId).Distinct().ToArray());
    }

    private static DomainCalibration[] MeasureSupportedDomains(EvidenceRow[] rows, Func<EvidenceRow, double> candidate, bool hasIncumbent)
        => SupportedLossSlices(rows).Select(slice => new DomainCalibration(slice[0].Domain.ToString(), slice.Length, EffectiveTitles(slice), Loss(slice, candidate), Loss(slice, row => row.Scores.Heuristic), hasIncumbent ? Loss(slice, row => row.Scores.Incumbent) : null)
        {
            RankingEligible = SupportedDomainSlices(slice).Length > 0
        }).ToArray();

    private static double[] MacroWeights(EvidenceRow[] rows)
    {
        var totals = rows.GroupBy(row => row.UserId).ToDictionary(group => group.Key, group => group.Sum(row => row.Weight));
        return rows.Select(row => row.Weight / totals[row.UserId] / totals.Count).ToArray();
    }

    private static double EffectiveTitles(EvidenceRow[] rows)
    {
        var weights = MacroWeights(rows);
        return weights.Length == 0 ? 0 : Math.Pow(weights.Sum(), 2) / weights.Sum(weight => weight * weight);
    }

    private static double Loss(EvidenceRow[] rows, Func<EvidenceRow, double> score, double[]? weights = null)
    {
        weights ??= MacroWeights(rows);
        return rows.Select((row, index) => weights[index] * Math.Pow(score(row) - row.Label, 2)).Sum();
    }

    private static AdmissionMixture Calibrate(EvidenceRow[] rows, double alphaCap, double neuralCap)
    {
        var weights = MacroWeights(rows);
        var form = QuadraticForm.Create(rows, weights);
        var vertices = new[]
        {
            default(AdmissionMixture),
            new AdmissionMixture(alphaCap, 0),
            new AdmissionMixture(alphaCap - neuralCap, neuralCap),
            new AdmissionMixture(0, neuralCap)
        };
        var candidates = new List<AdmissionMixture>(vertices);
        if (form.InteriorSolution(alphaCap, neuralCap) is { } interior)
        {
            candidates.Add(interior);
        }

        for (var i = 0; i < vertices.Length; i++)
        {
            candidates.Add(form.ProjectEdge(vertices[i], vertices[(i + 1) % vertices.Length]));
        }

        var best = candidates.OrderBy(mixture => Loss(rows, row => mixture.Score(row.Scores), weights)).First();
        var baseline = Loss(rows, row => row.Scores.Heuristic, weights);
        var bestLoss = Loss(rows, row => best.Score(row.Scores), weights);
        var trust = baseline > 0 ? Math.Clamp((baseline - bestLoss) / baseline, 0, 1) : 0;
        return new AdmissionMixture(best.Learned * trust, best.Neural * trust);
    }

    private static bool HasNeuralIncrement(EvidenceRow[] rows, AdmissionMixture candidate, AdmissionMixture reference)
        => ImprovementLowerBound(rows, row => reference.Score(row.Scores), row => candidate.Score(row.Scores)) > 0
            && HasNeuralRankingIncrement(rows, candidate, reference);

    private static bool HasNeuralRankingIncrement(EvidenceRow[] rows, AdmissionMixture candidate, AdmissionMixture reference)
        => RankSafe(rows, candidate, reference)
            && SupportedDomainsSafe(rows, row => candidate.Score(row.Scores), row => reference.Score(row.Scores))
            && MeanNdcg(rows, row => candidate.Score(row.Scores), FullListRankingK)
                > MeanNdcg(rows, row => reference.Score(row.Scores), FullListRankingK) + MetricRoundingTolerance;

    private static bool RankSafe(EvidenceRow[] rows, AdmissionMixture candidate, AdmissionMixture reference)
        => RankSafe(rows, row => candidate.Score(row.Scores), row => reference.Score(row.Scores));

    private static bool RankSafe(EvidenceRow[] rows, Func<EvidenceRow, double> candidate, Func<EvidenceRow, double> reference)
        => rows.GroupBy(row => row.UserId).All(group => new[] { RankingMetrics.DefaultK, FullListRankingK }
            .All(k => Ndcg(group.ToArray(), candidate, k) + MetricRoundingTolerance >= Ndcg(group.ToArray(), reference, k)));

    private static bool RankSafeAgainstIncumbent(EvidenceRow[] rows, AdmissionMixture candidate)
        => RankSafe(rows, row => candidate.Score(row.Scores), row => row.Scores.Incumbent);

    private static double Ndcg(EvidenceRow[] rows, Func<EvidenceRow, double> score, int k)
        => RankingMetrics.ComputeNdcgAtK(rows.Select(score).ToArray(), rows.Select(row => row.Label).ToArray(), k);

    private static double MeanNdcg(EvidenceRow[] rows, Func<EvidenceRow, double> score, int k)
        => rows.GroupBy(row => row.UserId).Average(group => Ndcg(group.ToArray(), score, k));

    private static double MeanRankingMetric(EvidenceRow[] rows, Func<EvidenceRow, double> score, Func<double[], double[], int, double, double> metric)
        => rows.GroupBy(row => row.UserId).Average(group => metric(group.Select(score).ToArray(), group.Select(row => row.Label).ToArray(), RankingMetrics.DefaultK, RankingMetrics.DefaultRelevanceThreshold));

    private static (double Weight, int Index)[][] BuildResamplingGroups(EvidenceRow[] rows)
        => rows.Select((row, index) => (row.Weight, Index: index)).GroupBy(item => rows[item.Index].UserId)
            .Select(group => group.ToArray()).ToArray();

    private static double ImprovementLowerBound(EvidenceRow[] rows, Func<EvidenceRow, double> reference, Func<EvidenceRow, double> candidate, double[]? weights = null, (double Weight, int Index)[][]? groups = null)
    {
        weights ??= MacroWeights(rows);
        var differences = rows.Select(row => Math.Pow(reference(row) - row.Label, 2) - Math.Pow(candidate(row) - row.Label, 2)).ToArray();
        var mean = differences.Select((difference, index) => weights[index] * difference).Sum();
        var squaredWeights = weights.Sum(weight => weight * weight);
        var variance = differences.Select((difference, index) => weights[index] * Math.Pow(difference - mean, 2)).Sum() / (1 - squaredWeights);
        var standardErrorBound = mean - (StandardErrorMultiplier * Math.Sqrt(variance * squaredWeights));
        groups ??= BuildResamplingGroups(rows);
        // A deterministic statistical resampler, not a security or session-identity generator.
        var random = new Random(9181);
        var samples = new double[BootstrapReplicates];
        for (var trial = 0; trial < samples.Length; trial++)
        {
            var total = 0.0;
            foreach (var group in groups)
            {
                var numerator = 0.0;
                var denominator = 0.0;
                for (var draw = 0; draw < group.Length; draw++)
                {
                    var item = group[random.Next(group.Length)];
                    numerator += item.Weight * differences[item.Index];
                    denominator += item.Weight;
                }

                total += numerator / denominator;
            }

            samples[trial] = total / groups.Length;
        }

        Array.Sort(samples);
        return Math.Min(standardErrorBound, samples[samples.Length / BootstrapTailDivisor]);
    }

    private readonly record struct EvidenceRow(Guid UserId, Guid ObservationId, double Label, double Weight, CandidateFeatures Features, AdmissionScores Scores, EvidenceDomain Domain);

    private readonly record struct QuadraticForm(double AA, double AB, double BB, double AY, double BY)
    {
        internal static QuadraticForm Create(EvidenceRow[] rows, double[] weights)
        {
            double aa = 0, ab = 0, bb = 0, ay = 0, by = 0;
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                var a = row.Scores.Learned - row.Scores.Heuristic;
                var b = row.Scores.Neural - row.Scores.Heuristic;
                var target = row.Label - row.Scores.Heuristic;
                var w = weights[i];
                aa += w * a * a;
                ab += w * a * b;
                bb += w * b * b;
                ay += w * a * target;
                by += w * b * target;
            }

            return new QuadraticForm(aa, ab, bb, ay, by);
        }

        internal AdmissionMixture? InteriorSolution(double alphaCap, double neuralCap)
        {
            var determinant = (AA * BB) - (AB * AB);
            if (determinant <= 0)
            {
                return null;
            }

            var x = ((AY * BB) - (BY * AB)) / determinant;
            var y = ((BY * AA) - (AY * AB)) / determinant;
            return x >= 0 && y >= 0 && x + y <= alphaCap && y <= neuralCap ? new AdmissionMixture(x, y) : null;
        }

        internal AdmissionMixture ProjectEdge(AdmissionMixture start, AdmissionMixture end)
        {
            var dx = end.Learned - start.Learned;
            var dy = end.Neural - start.Neural;
            var denominator = (AA * dx * dx) + (2 * AB * dx * dy) + (BB * dy * dy);
            var numerator = (dx * (AY - (AA * start.Learned) - (AB * start.Neural)))
                + (dy * (BY - (AB * start.Learned) - (BB * start.Neural)));
            var t = denominator > 0 ? Math.Clamp(numerator / denominator, 0, 1) : 0;
            return new AdmissionMixture(start.Learned + (t * dx), start.Neural + (t * dy));
        }
    }

    /// <summary>Calibration-only checkpoint objective; ranking availability is not independent admission evidence.</summary>
    /// <param name="CandidateLoss">Candidate macro-user temporal-weighted squared loss.</param>
    /// <param name="BaselineLoss">Initial checkpoint loss using identical captured evidence and context.</param>
    /// <param name="RankingEligible">Whether at least one user has both observed relevant and non-relevant outcomes.</param>
    /// <param name="RankingSafe">Whether evaluable rankings and supported domains avoid measured regressions.</param>
    internal sealed record CheckpointCalibration([property: JsonPropertyName("Loss")] double CandidateLoss, double BaselineLoss, bool RankingEligible, bool RankingSafe);

    /// <summary>Explicitly calibration-only metrics; not a replacement for the independent acceptance utility.</summary>
    /// <param name="Titles">Observed unique calibration titles.</param>
    /// <param name="MixtureLoss">Measured bounded operational loss.</param>
    /// <param name="LearnedLoss">Learned calibration loss.</param>
    /// <param name="NeuralLoss">Neural calibration loss, absent without a trained predictor.</param>
    internal sealed record ServingCalibration([property: JsonRequired] int Titles, [property: JsonRequired] double MixtureLoss, [property: JsonRequired] double LearnedLoss, [property: JsonRequired] double? NeuralLoss)
    {
        private readonly IReadOnlyList<DomainCalibration>? _supportedDomains = Array.Empty<DomainCalibration>();
        private readonly bool _rankingSafe;

        /// <summary>Gets the actual heuristic calibration loss.</summary>
        [JsonRequired]
        public double HeuristicLoss { get; init; }

        /// <summary>Gets the currently operating predictor's loss on these same calibration titles.</summary>
        [JsonRequired]
        public double? IncumbentLoss { get; init; }

        /// <summary>Gets a value indicating whether evaluable rankings and supported source losses avoid regressions with valid provenance.</summary>
        [JsonRequired]
        public bool RankingSafe
        {
            get => _rankingSafe && HasValidDomainEvidence() && _supportedDomains!.All(row => row.CandidateLoss <= row.HeuristicLoss + MetricRoundingTolerance && (row.IncumbentLoss is null || row.CandidateLoss <= row.IncumbentLoss.Value + MetricRoundingTolerance));
            init => _rankingSafe = value;
        }

        /// <summary>Gets calibration measurements for supported coarse domains; an empty list proves no source guard.</summary>
        public IReadOnlyList<DomainCalibration> SupportedDomains
        {
            get => _supportedDomains!;
            init => _supportedDomains = value is null ? null : Array.AsReadOnly(value.OrderBy(row => row?.SourceDomain, StringComparer.Ordinal).ToArray());
        }

        /// <summary>Gets the observed titles whose legacy provenance does not certify Library or External.</summary>
        public int UnknownOriginTitles { get; init; }

        /// <summary>Gets the ranking/domain evaluation policy; absent legacy measurements retain version zero.</summary>
        public int RankingPolicyVersion { get; init; }

        /// <summary>Compares every scalar and detached source measurement by value, including persisted refresh proofs.</summary>
        /// <param name="other">The independently captured or deserialized measurement.</param>
        /// <returns>Whether the complete measured traces are identical.</returns>
        public bool Equals(ServingCalibration? other)
            => other is not null && Titles == other.Titles && EqualityComparer<double>.Default.Equals(MixtureLoss, other.MixtureLoss) && EqualityComparer<double>.Default.Equals(LearnedLoss, other.LearnedLoss)
                && EqualityComparer<double?>.Default.Equals(NeuralLoss, other.NeuralLoss) && EqualityComparer<double>.Default.Equals(HeuristicLoss, other.HeuristicLoss) && EqualityComparer<double?>.Default.Equals(IncumbentLoss, other.IncumbentLoss)
                && RankingSafe == other.RankingSafe && UnknownOriginTitles == other.UnknownOriginTitles && RankingPolicyVersion == other.RankingPolicyVersion
                && (_supportedDomains is null ? other._supportedDomains is null : other._supportedDomains is not null && _supportedDomains.SequenceEqual(other._supportedDomains));

        /// <inheritdoc />
        public override int GetHashCode()
        {
            HashCode hash = default;
            hash.Add(Titles);
            hash.Add(MixtureLoss);
            hash.Add(LearnedLoss);
            hash.Add(NeuralLoss);
            hash.Add(HeuristicLoss);
            hash.Add(IncumbentLoss);
            hash.Add(RankingSafe);
            hash.Add(UnknownOriginTitles);
            hash.Add(RankingPolicyVersion);
            hash.Add(_supportedDomains is null);
            if (_supportedDomains is not null)
            {
                foreach (var row in _supportedDomains)
                {
                    hash.Add(row);
                }
            }

            return hash.ToHashCode();
        }

        /// <summary>Validates optional source traces; malformed evidence cannot satisfy existing serving proof gates.</summary>
        /// <returns>Whether source losses, support, identities and provenance are bounded and coherent.</returns>
        internal bool HasValidDomainEvidence()
            => _supportedDomains is { Count: <= 2 } && Titles >= 0 && UnknownOriginTitles >= 0 && UnknownOriginTitles <= Titles
                && RankingPolicyVersion is 0 or RankingMetrics.PolicyVersion
                && (RankingPolicyVersion == RankingMetrics.PolicyVersion || (_supportedDomains.Count == 0 && UnknownOriginTitles == 0))
                && _supportedDomains.All(row => row is not null && (row.SourceDomain is "Library" or "External")
                    && row.Titles >= MinimumEffectiveSourceLossTitles && row.Titles <= Titles && double.IsFinite(row.EffectiveTitleCount)
                    && row.EffectiveTitleCount + MetricRoundingTolerance >= MinimumEffectiveSourceLossTitles && row.EffectiveTitleCount <= row.Titles + (MetricRoundingTolerance * row.Titles)
                    && ValidPrediction(row.CandidateLoss) && ValidPrediction(row.HeuristicLoss) && (row.IncumbentLoss is null || ValidPrediction(row.IncumbentLoss.Value))
                    && (IncumbentLoss is null) == (row.IncumbentLoss is null)
                    && (!row.RankingEligible || row.EffectiveTitleCount + MetricRoundingTolerance >= MinimumEffectiveTitles))
                && _supportedDomains.Select(row => row.SourceDomain).Distinct(StringComparer.Ordinal).Count() == _supportedDomains.Count
                && _supportedDomains.Sum(row => (long)row.Titles) + UnknownOriginTitles <= Titles;
    }

    /// <summary>Calibration-only measurements for a supported coarse domain; no fine retrieval origin is inferred.</summary>
    /// <param name="SourceDomain">Library or External.</param>
    /// <param name="Titles">Supported observed unique titles.</param>
    /// <param name="EffectiveTitleCount">Macro-user temporal-weighted effective support.</param>
    /// <param name="CandidateLoss">Candidate calibration loss.</param>
    /// <param name="HeuristicLoss">Actual heuristic calibration loss.</param>
    /// <param name="IncumbentLoss">Pinned incumbent calibration loss when present.</param>
    internal sealed record DomainCalibration([property: JsonPropertyName("Domain")] string SourceDomain, int Titles, [property: JsonPropertyName("EffectiveTitles")] double EffectiveTitleCount, double CandidateLoss, double HeuristicLoss, double? IncumbentLoss)
    {
        /// <summary>Gets a value indicating whether this source also has supported within-user mixed outcomes for ranking.</summary>
        public bool RankingEligible { get; init; }
    }

    private sealed record CalibrationPlan(EvidenceRow[] Rows, HashSet<Guid> Users, AdmissionMixture Selected, AdmissionMixture NoNeural, AdmissionDecision? Limitation);

    private sealed class CalibratedNoNeuralPredictor(IScoringStrategy heuristic, IScoringStrategy learned, AdmissionMixture mixture) : IScoringStrategy
    {
        public string Name => "Calibrated no-Neural reference";

        public string NameKey => "strategyEnsemble";

        public double Score(CandidateFeatures features) => mixture.Score(new AdmissionScores(heuristic.Score(features), learned.Score(features), 0, 0));

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => ScoringHelper.BuildMarginalExplanation(features, Score, Name);
    }
}
