using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <content>Detached challenger fitting and atomic, scope-bound independent model promotion.</content>
public sealed partial class EnsembleScoringStrategy
{
    private const string CheckpointCommitFailure = "CheckpointCommitFailed";
    private const string AssessmentSuffix = ".assessment.json";
    private const int MaximumReservedOperatingInputs = 256;
    private const double ProvisionalRefreshLossTolerance = 1e-12;
    internal const int CurrentProvisionalOperatingPolicyVersion = 3;
    internal const int CurrentOperatingOptimizerInputVersion = 1;
    private static readonly JsonSerializerOptions AssessmentJsonOptions = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private readonly HashSet<Guid> _spentAcceptanceObservations = [];
    private readonly HashSet<string> _reservedOperatingInputs = new(StringComparer.Ordinal);
    private readonly List<ModelTrainingAssessment.OperatingNoSelection> _operatingNoSelections = [];
    private readonly List<string> _retirementApprovalDigests = [];
    private int _validationTraining;
    private AcceptedPrediction? _acceptedPrediction;
    private LearnedScoringStrategy? _acceptedLearnedTrainer;
    private NeuralScoringStrategy? _acceptedNeuralTrainer;
    private AcceptedModelBundle? _acceptedBundle;
    private AcceptedModelStore.SupersededCheckpoint? _supersededCheckpoint;
    private long _lastKnownAcceptedRevision;
    private long _withdrawnThroughModelRevision;
    private DateTime? _modelRetiredAtUtc;
    private long? _retiredThroughModelRevision;
    private string? _provisionalServingReason;
    private Func<NeuralScoringStrategy.PredictionSnapshot?>? _sharedPredictionProvider;
    private NeuralTrainingPrior? _pinnedSharedNeuralPrior;
    private int _trainingPriorFeatureDerivationVersion;
    private HashSet<Guid> _seedAcceptanceObservations = [];
    private long _acceptanceBlockCursor;
    private bool _acceptanceLedgerRequired;
    private bool _usesInheritedPrior;
    private bool _requiresIndependentRecovery;
    private long _configurationRevision;

    private bool _legacyModelSuppressed;
    private AdmissionUtility? _legacyWithdrawalUtility;
    private Guid[] _legacyWithdrawalObservations = [];
    private volatile bool _independentAdmissionEnabled;
    private volatile bool _independentAdmissionDisposed;
    private AdmissionDecision? _lastAdmission;

    private enum HistoricalRestoration
    {
        NotSelected,
        SelectedRejected,
        Restored
    }

    /// <summary>Gets the assessment writer for deterministic pre/post-publication storage faults.</summary>
    internal Action<string, string> AssessmentWriter { get; init; } = (path, json) => AtomicFile.WriteAllText(path, json);

    /// <summary>Gets the UTC cycle clock shared by effective-input replay checks and actual challenger fitting.</summary>
    internal Func<DateTime> ValidationClock { get; init; } = () => DateTime.UtcNow;

    /// <summary>Gets the last independent assessment, without confusing a failed challenger with an active model.</summary>
    internal AdmissionDecision? LastAdmission
    {
        get
        {
            lock (_syncRoot)
            {
                return _lastAdmission;
            }
        }
    }

    /// <summary>Gets a value indicating whether this scope has its own fitted operating parameters rather than a global starting prior.</summary>
    internal bool HasOwnOperatingModel
    {
        get
        {
            lock (_syncRoot)
            {
                var unverifiedLegacyFallback = _acceptedBundle is null && _qualityGateFrozen && !_legacyModelSuppressed
                    && !_requiresIndependentRecovery && _reservedOperatingInputs.Count == 0
                    && _lastAdmission?.Reason is "HomogeneousObservedOutcomes" or "InsufficientIndependentRankingEvidence";
                return !_usesInheritedPrior && (_acceptedBundle is not null || (LearnedStrategy.HasOwnWeights && !unverifiedLegacyFallback));
            }
        }
    }

    /// <summary>Supplies the current globally accepted immutable predictor to future personal challengers.</summary>
    /// <param name="provider">The global predictor provider, never a per-user fitting callback.</param>
    internal void SetSharedPredictionProvider(Func<NeuralScoringStrategy.PredictionSnapshot?> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_syncRoot)
        {
            _sharedPredictionProvider = provider;
            _pinnedSharedNeuralPrior = null;
        }
    }

    /// <summary>Pins a coordinator-owned Neural value, including explicit absence, before global promotion.</summary>
    /// <param name="prediction">The pre-cycle immutable predictor, or null for pinned absence.</param>
    internal void SetPinnedNeuralTrainingPrior(NeuralScoringStrategy.PredictionSnapshot? prediction)
    {
        lock (_syncRoot)
        {
            _pinnedSharedNeuralPrior = new NeuralTrainingPrior(prediction);
            _sharedPredictionProvider = null;
        }
    }

    /// <summary>Returns labels previously used to choose the global seed, never exposing the mutable ledger.</summary>
    /// <returns>A defensive acceptance-identity copy.</returns>
    internal Guid[]? GetAcceptedObservationIds()
        => GetAcceptedObservationIds((bundle, required) => new AcceptedModelStore(_statePath, _logger).ReadSpentAcceptanceIds(bundle, required));

    /// <summary>Reads the exact ledger with an injectable persistence boundary for deterministic concurrency tests.</summary>
    /// <param name="read">The ledger reader, never a scoring or fitting callback.</param>
    /// <returns>A defensive identity copy, or null on an integrity failure.</returns>
    internal Guid[]? GetAcceptedObservationIds(Func<AcceptedModelBundle?, bool, HashSet<Guid>> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        while (true)
        {
            AcceptedModelBundle? bundle;
            bool required;
            int spentCount;
            lock (_syncRoot)
            {
                bundle = _acceptedBundle;
                required = _acceptanceLedgerRequired;
                spentCount = _spentAcceptanceObservations.Count;
            }

            HashSet<Guid>? observations = null;
            Exception? failure = null;
            try
            {
                observations = read(bundle, required);
            }
            catch (Exception exception) when (!exception.IsFatal())
            {
                failure = exception;
            }

            lock (_syncRoot)
            {
                // Bundle publication and the exact spent set are monotonic under this lock.
                if (!ReferenceEquals(bundle, _acceptedBundle) || required != _acceptanceLedgerRequired || spentCount != _spentAcceptanceObservations.Count)
                {
                    continue;
                }

                if (observations is not null)
                {
                    _spentAcceptanceObservations.UnionWith(observations);
                    return _spentAcceptanceObservations.ToArray();
                }

                _logger?.LogWarning("Acceptance reuse ledger unavailable; retaining incumbent and skipping admission. HResult {HResult}", failure?.HResult ?? 0);
                _lastAdmission = AdmissionDecision.Unknown("AcceptanceLedgerUnavailable", 0, 0);
                SaveAssessment(DateTime.UtcNow);
                return null;
            }
        }
    }

    /// <summary>Excludes a global seed's already-used acceptance labels from a personal promotion.</summary>
    /// <param name="observations">The seed selection's observation identities.</param>
    internal void SetSeedAcceptanceObservations(IReadOnlyCollection<Guid> observations) => _seedAcceptanceObservations = observations.ToHashSet();

    /// <summary>Returns the globally accepted prediction coordinates, not a rejected mutable training refresh.</summary>
    /// <returns>The current immutable Neural predictor.</returns>
    internal NeuralScoringStrategy.PredictionSnapshot? GetAcceptedNeuralPrediction()
    {
        lock (_syncRoot)
        {
            if (_independentAdmissionEnabled)
            {
                return !_qualityGateFrozen && _acceptedPrediction is { } prediction && prediction.Resolve(_alphaMax).Neural > 0 ? prediction.Neural : null;
            }

            return !_qualityGateFrozen && _neuralBeta > 0 && _neural is { HasTrainedWeights: true } neural ? neural.CapturePredictionSnapshot() : null;
        }
    }

    /// <summary>Returns a retained prior for warm borrowing; scoring still requires matching input derivation, never an inactive/rejected Neural refresh.</summary>
    /// <returns>An immutable retained prior or null when no fitted global model is retained.</returns>
    internal AcceptedPrediction? GetOperatingPrior()
    {
        lock (_syncRoot)
        {
            if (!_independentAdmissionEnabled || _qualityGateFrozen || _acceptedPrediction is not { } prediction)
            {
                return null;
            }

            var mixture = prediction.Resolve(_alphaMax);
            if (mixture.Alpha <= 0)
            {
                return null;
            }

            var neural = mixture.Neural > 0 ? prediction.Neural : null;
            return mixture == prediction.Mixture && ReferenceEquals(neural, prediction.Neural)
                ? prediction
                : new AcceptedPrediction(_heuristic, prediction.Learned, neural, mixture, prediction.NeuralCap, prediction.FeatureDerivationVersion);
        }
    }

    /// <summary>Initializes a user's own bounded mixture from global coordinates without fitting or writing files.</summary>
    /// <param name="prior">The immutable currently participating global predictor.</param>
    internal void InitializeOperatingPrior(AcceptedPrediction? prior)
    {
        lock (_syncRoot)
        {
            if (_independentAdmissionDisposed || _acceptedBundle is not null || _legacyModelSuppressed || _requiresIndependentRecovery || _reservedOperatingInputs.Count > 0)
            {
                return;
            }

            if (prior is null)
            {
                if (_usesInheritedPrior && _acceptedPrediction is { } previous)
                {
                    _acceptedPrediction = new AcceptedPrediction(_heuristic, previous.Learned, null, default, 0, previous.FeatureDerivationVersion);
                    _qualityGateFrozen = true;
                    _neuralBeta = 0;
                }

                return;
            }

            var maturity = _trainingExampleCount == 0 ? _alphaMin : OperatingMixturePolicy.Maturity(_trainingExampleCount, DefaultSigmoidMidpoint + _sigmoidMidpointOffset, _alphaMin, _alphaMax);
            var alpha = Math.Min(prior.Mixture.Alpha, maturity);
            var current = _usesInheritedPrior && _acceptedPrediction is { } inherited && inherited.Mixture.Alpha > 0 ? inherited.Mixture : prior.Resolve(alpha);
            var neural = prior.Mixture.Neural > 0 && prior.Neural is { HasTrainedParameters: true } ? prior.Neural : null;
            if (neural is null)
            {
                current = new AdmissionMixture(current.Alpha, 0);
            }
            else if (current.Neural <= 0)
            {
                current = prior.Resolve(Math.Min(alpha, current.Alpha));
            }

            if (prior.Mixture.Learned <= 0)
            {
                current = new AdmissionMixture(0, current.Neural);
            }

            var limited = new AcceptedPrediction(_heuristic, prior.Learned, neural, current, prior.NeuralCap, prior.FeatureDerivationVersion);
            var mixture = limited.Resolve(alpha);
            if (neural is not null)
            {
                var minimum = OperatingMixturePolicy.NeuralMinimum(_trainingExampleCount, ownsNeural: false, available: true);
                mixture = OperatingMixturePolicy.WithNeuralMinimum(mixture, minimum, alpha, Math.Min(prior.NeuralCap, _alphaMax * NeuralMaxBetaFraction));
            }

            _acceptedPrediction = new AcceptedPrediction(_heuristic, prior.Learned, neural, mixture, _alphaMax * NeuralMaxBetaFraction, prior.FeatureDerivationVersion);
            _usesInheritedPrior = true;
            _independentAdmissionEnabled = true;
            _qualityGateFrozen = mixture.Alpha <= 0;
            _alpha = mixture.Alpha;
            _neuralBeta = mixture.Beta;
        }
    }

    /// <summary>Pins a new personal training seed before the global cycle; serving-prior refreshes never mutate it.</summary>
    /// <param name="prior">The training coordinator's pre-cycle Learned coordinates.</param>
    /// <param name="featureDerivationVersion">The seed's actual captured input contract.</param>
    internal void InitializeTrainingPrior(LearnedScoringStrategy prior, int featureDerivationVersion = 0)
    {
        lock (_syncRoot)
        {
            if (!_independentAdmissionDisposed && _acceptedBundle is null && !_learned.HasOwnWeights)
            {
                _learned.SeedFrom(prior);
                _trainingPriorFeatureDerivationVersion = featureDerivationVersion;
            }
        }
    }

    /// <summary>Captures immutable evaluation bounds and their internal revision, without exposing a tuning control.</summary>
    /// <returns>The coherent configuration used by every prediction in an evaluation.</returns>
    internal EvaluationConfiguration CaptureEvaluationConfiguration()
    {
        lock (_syncRoot)
        {
            return new EvaluationConfiguration(_configurationRevision, _alphaMax, _genrePenaltyFloor);
        }
    }

    /// <summary>Fits detached candidates, selects coefficients on calibration and commits only independently useful versions.</summary>
    /// <param name="examples">Permanent fitting partition, excluding every calibration/acceptance title.</param>
    /// <param name="holdout">Authoritative permanent holdout, including empty/unknown evidence.</param>
    /// <param name="trainNeural">Whether this scope owns global Neural fitting.</param>
    /// <param name="cancellationToken">Cancellation checked before the atomic commit point.</param>
    /// <returns>Whether fitting was performed; approval and retention are reported separately.</returns>
    internal bool TrainValidated(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample> holdout, bool trainNeural, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(examples);
        ArgumentNullException.ThrowIfNull(holdout);
        cancellationToken.ThrowIfCancellationRequested();
        if (_independentAdmissionDisposed || Interlocked.CompareExchange(ref _validationTraining, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            return TrainValidatedCore(examples, holdout, trainNeural, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _validationTraining, 0);
        }
    }

    private bool TrainValidatedCore(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample> holdout, bool trainNeural, CancellationToken cancellationToken)
    {
        var now = DateTimeNormalization.ToUtc(ValidationClock());
        var fit = TrainingMath.FilterEffectiveExamples(examples, now, LearnedScoringStrategy.MinSampleWeight);
        holdout = holdout.Where(row => !row.IdentityQuarantined).ToArray();
        if (fit.Select(row => row.ObservationId).Intersect(holdout.Select(row => row.ObservationId)).Any())
        {
            throw new ArgumentException("Fitting and permanent holdout must not share observation identities.", nameof(holdout));
        }

        // Derivation is provenance, not a label or a new observation identity. Keep permanent
        // partitions and spent-title protection; older captures cannot pad a sparse current cohort.
        var derivationVersion = FeatureDerivationContract.SelectTrainingVersion(fit, holdout);
        fit = FeatureDerivationContract.SelectCohort(fit, derivationVersion);
        holdout = FeatureDerivationContract.SelectCohort(holdout, derivationVersion);

        var (calibration, acceptance) = SplitIndependentHoldout(holdout);
        var spent = GetAcceptedObservationIds();
        if (spent is null)
        {
            return false;
        }

        var originalCalibration = calibration;
        calibration = EnsembleAdmissionEvaluator.SelectEvaluationBlock(calibration.Where(row => EnsembleAdmissionEvaluator.IsCalibrationEligible(row, now)).ToArray(), now);
        var used = spent.Concat(_seedAcceptanceObservations).ToHashSet();
        var unusedAcceptance = acceptance.Where(row => !used.Contains(row.ObservationId) && !(row.ObservationAliases?.Any(used.Contains) ?? false));
        var freshAcceptance = SelectFreshAcceptanceBlock(unusedAcceptance, now);
        if (freshAcceptance is null)
        {
            return false;
        }

        if (TrySkipUnchangedOperatingInputs(fit, calibration, freshAcceptance, now, originalCalibration, trainNeural))
        {
            return false;
        }

        using (var neuralChallenger = CreateNeuralChallenger(trainNeural, derivationVersion))
        {
            var context = PrepareChallengers(fit, neuralChallenger, now) with { TrainNeural = trainNeural };
            if (!context.Learned.TrainWithCalibration(fit, calibration, now, context.Bounds.Floor))
            {
                return false;
            }

            var candidates = CaptureFittedCandidates(context, fit, calibration, now, cancellationToken);
            var models = BuildAdmissionModels(context, candidates);
            var inputDigest = ComputeOperatingInputDigest(fit, calibration, context.Bounds, GetBorrowedOperatingPrior(candidates.Neural));
            var reservedThisCycle = new HashSet<Guid>();
            string? reservationFailure = null;
            string? Reserve(IReadOnlyCollection<Guid> ids)
            {
                if (reservationFailure is not null)
                {
                    return reservationFailure;
                }

                var aliases = freshAcceptance.Where(row => ids.Contains(row.ObservationId)).SelectMany(row => row.ObservationAliases ?? []);
                reservationFailure = ReserveAcceptanceEvidence(ids.Concat(aliases).Distinct().ToArray(), context.Bounds.Configuration, reservedThisCycle, inputDigest);
                return reservationFailure;
            }

            var examined = new ExaminedAcceptance(Reserve);
            var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, freshAcceptance, models, now, context.Bounds.AlphaCap, context.Bounds.NeuralCap, examined.Reserve)
                with { FeatureDerivationVersion = context.Bounds.FeatureDerivationVersion };
            RecordAdmissionAttempt(decision, fit.Count, now);

            var batch = new ValidationBatch(calibration, freshAcceptance, models, now) { ReserveEvidence = Reserve };
            var restoration = TryRestoreAgainstChallenger(context, candidates, decision, batch, cancellationToken);
            if (restoration == HistoricalRestoration.Restored)
            {
                return true;
            }

            if (!decision.Accepted || restoration == HistoricalRestoration.SelectedRejected)
            {
                TryWithdrawOnFreshEvidence(context, batch, cancellationToken);
                if (CanRebalanceProvisionalServing(decision) && TryRebalanceProvisionalServing(context, candidates, batch, fit, decision, cancellationToken))
                {
                    return true;
                }

                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            // A useful linear refresh is not permission to publish an unvalidated Neural refresh.
            var accepted = candidates;
            if (decision.Candidate.Neural <= 0)
            {
                accepted = candidates with { NeuralTrainer = null, Neural = context.Incumbent.Neural };
            }

            return CommitAcceptedChallenger(accepted, decision, examined.Observations, context.Bounds with { InputDigest = inputDigest }, cancellationToken);
        }
    }

    private TrainingExample[]? SelectFreshAcceptanceBlock(IEnumerable<TrainingExample> acceptance, DateTime evaluatedAt)
    {
        long cursor;
        lock (_syncRoot)
        {
            cursor = _acceptanceBlockCursor;
        }

        var block = EnsembleAdmissionEvaluator.SelectEvaluationBlock(acceptance, cursor, out var next, evaluatedAt);
        lock (_syncRoot)
        {
            if (_independentAdmissionDisposed)
            {
                return null;
            }

            if (next != cursor)
            {
                _acceptanceBlockCursor = next;
                // Durable before evaluation/early replay exits; unsupported blocks remain unspent.
                if (!WriteAssessment(CreateAssessment(evaluatedAt)))
                {
                    return null;
                }
            }
        }

        return block;
    }

    private bool TrySkipUnchangedOperatingInputs(IReadOnlyList<TrainingExample> fit, TrainingExample[] calibration, TrainingExample[] acceptance, DateTime referenceTime, TrainingExample[] originalCalibration, bool trainNeural)
    {
        if (EnsembleAdmissionEvaluator.HasIndependentAcceptanceSupport(acceptance, referenceTime))
        {
            return false;
        }

        PromotionBounds bounds;
        AcceptedModelBundle? bundle;
        NeuralTrainingPrior? pinned;
        lock (_syncRoot)
        {
            // Dynamic expert/test providers must run at the ordinary preparation boundary exactly once.
            if (_sharedPredictionProvider is not null || (!_ownsNeural && _pinnedSharedNeuralPrior is null)
                || (_acceptedBundle?.OperatingInputDigest is null && _reservedOperatingInputs.Count == 0 && _operatingNoSelections.Count == 0))
            {
                return false;
            }

            ReconcileObservedAliases(fit);
            UpdateObservedMaturity(fit.Where(row => row.IsObserved && row.HasStableObservationId).Select(row => row.ObservationId).Distinct().ToArray());
            var alpha = OperatingMixturePolicy.Maturity(_trainingExampleCount, DefaultSigmoidMidpoint + _sigmoidMidpointOffset, _alphaMin, _alphaMax);
            var configuration = CaptureEvaluationConfiguration();
            FeatureDerivationContract.TryResolveUniformVersion(fit, out var derivationVersion);
            bounds = new PromotionBounds(alpha, alpha * OperatingMixturePolicy.NeuralTarget(_trainingExampleCount, _ownsNeural, available: true), configuration.Floor, configuration, _alphaMin, _trainingExampleCount)
            {
                FeatureDerivationVersion = derivationVersion
            };
            bundle = _acceptedBundle;
            pinned = _pinnedSharedNeuralPrior;
        }

        var prior = CompatibleNeuralTrainingPrior(pinned?.Prediction, bounds.FeatureDerivationVersion);
        var borrowedPrior = GetBorrowedOperatingPrior(prior);
        var digest = ComputeOperatingInputDigest(fit, calibration, bounds, borrowedPrior);
        var legacyDigest = calibration.Length == 0 && bundle is { IsProvisional: true, ProvisionalOperatingPolicyVersion: < CurrentProvisionalOperatingPolicyVersion }
            ? ComputeOperatingInputDigest(fit, EnsembleAdmissionEvaluator.SelectEvaluationBlock(originalCalibration, referenceTime), bounds, borrowedPrior)
            : null;
        lock (_syncRoot)
        {
            var reserved = _reservedOperatingInputs.Contains(digest) || _reservedOperatingInputs.Contains("*")
                || _reservedOperatingInputs.Count >= MaximumReservedOperatingInputs;
            var noSelection = HasOperatingNoSelection(digest, calibration, referenceTime, fit, trainNeural);
            if (!ConfigurationIsCurrent(bounds.Configuration) || !ReferenceEquals(bundle, _acceptedBundle)
                || !ReferenceEquals(pinned, _pinnedSharedNeuralPrior)
                || (bundle?.OperatingInputDigest != digest && (legacyDigest is null || bundle?.OperatingInputDigest != legacyDigest) && !_reservedOperatingInputs.Contains(digest) && !noSelection))
            {
                return false;
            }

            // Policy upgrades may revisit an accepted provisional input once, never
            // a reserved input. Reservation digests remain unchanged across algorithms.
            if (!reserved && NeedsProvisionalPolicyUpgrade(bundle) && EnsembleAdmissionEvaluator.HasServingCalibrationSupport(calibration, referenceTime)
                && !noSelection)
            {
                return false;
            }

            _lastAdmission = AdmissionDecision.Unknown("UnchangedOperatingInputs", calibration.Length, acceptance.Length) with { Candidate = _lastAdmission?.Candidate ?? default, ProvisionalServing = _lastAdmission?.ProvisionalServing };
            return true;
        }
    }

    private NeuralScoringStrategy.PredictionSnapshot? GetBorrowedOperatingPrior(NeuralScoringStrategy.PredictionSnapshot? prior)
        => _ownsNeural ? null : prior;

    private string GetOperatingValidationLevel()
    {
        if (_independentAdmissionEnabled && _qualityGateFrozen)
        {
            return "Heuristic";
        }

        if (_usesInheritedPrior)
        {
            return "GlobalPrior";
        }

        if (_acceptedBundle is null)
        {
            return "Legacy";
        }

        if (_acceptedBundle.Utility?.IsChoiceRanking == true)
        {
            return "ChoiceRanking";
        }

        return _acceptedBundle.IsProvisional ? "Provisional" : "Verified";
    }

    private bool CanRebalanceProvisionalServing(AdmissionDecision decision)
    {
        lock (_syncRoot)
        {
            return !_legacyModelSuppressed && !_requiresIndependentRecovery && (_acceptedBundle is null || _acceptedBundle is { IsProvisional: true, Retired: false })
                && decision.Reason is "HomogeneousObservedOutcomes" or "InsufficientIndependentRankingEvidence";
        }
    }

    private bool NeedsProvisionalPolicyUpgrade(AcceptedModelBundle? bundle)
        => !_legacyModelSuppressed && !_requiresIndependentRecovery
            && bundle is { IsProvisional: true, Retired: false }
            && bundle.ProvisionalOperatingPolicyVersion < CurrentProvisionalOperatingPolicyVersion;

    private bool TryRebalanceProvisionalServing(ChallengerContext context, TrainedCandidates candidates, ValidationBatch batch, IReadOnlyList<TrainingExample> fit, AdmissionDecision independentDecision, CancellationToken cancellationToken)
    {
        var digest = ComputeOperatingInputDigest(fit, batch.Calibration, context.Bounds, _ownsNeural ? null : candidates.Neural);
        lock (_syncRoot)
        {
            if ((_acceptedBundle?.OperatingInputDigest == digest && !NeedsProvisionalPolicyUpgrade(_acceptedBundle)) || HasOperatingNoSelection(digest, batch.Calibration, batch.EvaluatedAt, fit, context.TrainNeural) || _reservedOperatingInputs.Contains(digest)
                || _reservedOperatingInputs.Contains("*") || _reservedOperatingInputs.Count >= MaximumReservedOperatingInputs)
            {
                return false;
            }
        }

        var beta = OperatingMixturePolicy.NeuralTarget(context.Bounds.MaturityCount, _ownsNeural, candidates.Neural is { HasTrainedParameters: true });
        var alpha = context.Bounds.AlphaCap;
        var target = new AdmissionMixture(alpha * (1 - beta), alpha * beta);
        var measured = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, batch.Models, target, batch.EvaluatedAt);
        if (measured is null)
        {
            return false;
        }

        var maturityTarget = target;
        var maturityCalibration = measured;
        target = OperatingMixturePolicy.Target(alpha, context.Bounds.Minimum, beta, measured);
        var current = context.Incumbent.Resolve(alpha);
        if (candidates.Neural is null)
        {
            current = new AdmissionMixture(current.Alpha, 0);
        }

        var mixture = current.Alpha > 0 ? OperatingMixturePolicy.Approach(current, target) : target;
        var minimum = OperatingMixturePolicy.NeuralMinimum(context.Bounds.MaturityCount, _ownsNeural, HasUsableNeuralCalibration(measured));
        mixture = OperatingMixturePolicy.WithNeuralMinimum(mixture, minimum, context.Bounds.AlphaCap, context.Bounds.AlphaCap * NeuralMaxBetaFraction);
        measured = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, batch.Models, mixture, batch.EvaluatedAt);
        if (measured is null)
        {
            return false;
        }

        var attemptedMixture = mixture;
        var attemptedCalibration = measured;
        var selected = SelectProvisionalServing(context, candidates, batch, mixture, measured);
        if (selected is null)
        {
            PersistOperatingNoSelection(context, digest, batch.Calibration, batch.EvaluatedAt, fit, context.TrainNeural, cancellationToken);
            return false;
        }

        var retainedLearnedLineage = selected.RetainedParameters || (!_ownsNeural && _acceptedBundle is { IsProvisional: true, Retired: false }
            && selected.Candidates.LearnedTrainer.GetFinalCalibrationResult() is { SelectedEpoch: 0 }
            && HasRetainedLearnedCoordinates(selected.Candidates.Learned, context.Incumbent.Learned));
        if (retainedLearnedLineage)
        {
            selected = selected with { Candidates = selected.Candidates with { Learned = context.Incumbent.Learned, LearnedTrainer = LearnedStrategy } };
        }

        (mixture, measured, candidates) = (selected.Mixture, selected.Calibration, selected.Candidates);

        var decision = independentDecision with
        {
            Reason = selected.Reason,
            Candidate = mixture,
            ProvisionalServing = new ProvisionalServingAssessment(independentDecision.Reason, independentDecision.Candidate, maturityTarget, maturityCalibration, attemptedMixture, attemptedCalibration, measured)
            {
                FrozenIncumbentMixture = selected.FrozenIncumbentMixture,
                FrozenIncumbentCalibration = selected.FrozenIncumbentCalibration
            }
        };
        var bounds = context.Bounds with { NeuralCap = context.Bounds.AlphaCap * NeuralMaxBetaFraction };
        var serving = candidates with { Neural = mixture.Neural > 0 ? candidates.Neural : context.Incumbent.Neural, NeuralTrainer = mixture.Neural > 0 ? candidates.NeuralTrainer : null };
        RecordAdmissionAttempt(decision, fit.Count, batch.EvaluatedAt);
        return CommitAcceptedChallenger(serving, decision, [], bounds, cancellationToken, new ProvisionalCommit(measured, digest, retainedLearnedLineage)
        {
            OwnedNeuralRefresh = selected.RetainedParameters && _ownsNeural && serving.NeuralTrainer is not null
        });
    }

    private static bool HasRetainedLearnedCoordinates(LearnedScoringStrategy.PredictionSnapshot candidate, LearnedScoringStrategy.PredictionSnapshot incumbent)
    {
        var proposed = candidate.ExportParameters();
        var original = incumbent.ExportParameters();
        proposed.TrainingGeneration = original.TrainingGeneration;
        return AcceptedModelStore.SameFittedLearnedCoordinates(proposed, original);
    }

    private ProvisionalSelection? SelectProvisionalServing(ChallengerContext context, TrainedCandidates candidates, ValidationBatch batch, AdmissionMixture mixture, EnsembleAdmissionEvaluator.ServingCalibration measured)
    {
        if (UsableProvisionalCandidate(measured))
        {
            return new ProvisionalSelection(mixture, measured, candidates, false);
        }

        var (frozenMixture, frozenCalibration) = MeasureFrozenIncumbentMixture(context, candidates, batch);
        if (frozenMixture is { } previous && frozenCalibration is { } refreshed && UsableProvisionalRefresh(refreshed))
        {
            return new ProvisionalSelection(previous, refreshed, candidates, false)
            {
                FrozenIncumbentMixture = previous,
                FrozenIncumbentCalibration = refreshed
            };
        }

        var retention = TryCalibrateRetainedProvisional(context, candidates, batch);
        if (retention is null)
        {
            return null;
        }

        var retained = new TrainedCandidates(LearnedStrategy, retention.NeuralTrainer, context.Incumbent.Learned, retention.Neural);
        return new ProvisionalSelection(retention.Mixture, retention.Calibration, retained, true)
        {
            FrozenIncumbentMixture = frozenMixture,
            FrozenIncumbentCalibration = frozenCalibration
        };
    }

    private (AdmissionMixture? Mixture, EnsembleAdmissionEvaluator.ServingCalibration? Calibration) MeasureFrozenIncumbentMixture(ChallengerContext context, TrainedCandidates candidates, ValidationBatch batch)
    {
        var previous = context.Incumbent.Resolve(context.Bounds.Configuration.Maximum);
        if (_acceptedBundle is not { IsProvisional: true, Retired: false }
            || !FeatureDerivationContract.IsCompatible(context.Bounds.FeatureDerivationVersion, context.Incumbent.FeatureDerivationVersion)
            || previous.Alpha <= 0 || previous.Alpha > context.Bounds.AlphaCap
            || previous.Neural > context.Bounds.AlphaCap * NeuralMaxBetaFraction
            || (previous.Neural > 0 && candidates.Neural is null))
        {
            return default;
        }

        var measured = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, batch.Models, previous, batch.EvaluatedAt);
        return measured is null ? default : (previous, measured);
    }

    private static bool UsableProvisionalCandidate(EnsembleAdmissionEvaluator.ServingCalibration measured)
        => measured.LearnedLoss <= ValidationLossCeiling && measured.MixtureLoss <= ValidationLossCeiling
            && measured.MixtureLoss <= measured.HeuristicLoss && measured.RankingSafe
            && (measured.IncumbentLoss is not double incumbent || measured.MixtureLoss <= incumbent);

    private static bool UsableProvisionalRefresh(EnsembleAdmissionEvaluator.ServingCalibration measured)
        => UsableProvisionalCandidate(measured) && measured.IncumbentLoss is double incumbent
            && measured.MixtureLoss < incumbent - ProvisionalRefreshLossTolerance;

    private static bool HasUsableNeuralCalibration(EnsembleAdmissionEvaluator.ServingCalibration calibration)
        => calibration.NeuralLoss is double loss && double.IsFinite(loss) && loss <= ValidationLossThreshold;

    private static bool UsableMinimumParticipation(EnsembleAdmissionEvaluator.ServingCalibration calibration)
        => HasUsableNeuralCalibration(calibration) && calibration.LearnedLoss <= ValidationLossCeiling
            && calibration.MixtureLoss <= ValidationLossThreshold && calibration.MixtureLoss <= calibration.HeuristicLoss
            && calibration.RankingSafe;

    private ProvisionalRetention? TryCalibrateRetainedProvisional(ChallengerContext context, TrainedCandidates candidates, ValidationBatch batch)
    {
        if (_acceptedBundle is not { IsProvisional: true, Retired: false }
            || !FeatureDerivationContract.IsCompatible(context.Bounds.FeatureDerivationVersion, context.Incumbent.FeatureDerivationVersion))
        {
            return null;
        }

        var current = context.Incumbent.Resolve(context.Bounds.AlphaCap);
        var incoming = TryRetainedLearnedWithNeuralPrior(context, candidates, batch, current);
        if (incoming is not null)
        {
            return incoming;
        }

        var alpha = context.Bounds.Minimum + ((current.Alpha - context.Bounds.Minimum) * TrendDegradationDamping);
        alpha = Math.Min(current.Alpha, alpha);
        var beta = current.Beta * .5;
        if (beta < NeuralBetaMinFloor)
        {
            beta = 0;
        }

        var reduced = new AdmissionMixture(alpha * (1 - beta), alpha * beta);
        var models = batch.Models with
        {
            Learned = new PenalizedPredictor(context.Incumbent.Learned, context.Bounds.Floor),
            Neural = CompatibleRetainedNeural(context)
        };
        var calibration = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, models, reduced, batch.EvaluatedAt);
        if (calibration is not null && current.Neural > 0 && context.Incumbent.Neural is { HasTrainedParameters: true } && HasUsableNeuralCalibration(calibration))
        {
            var floor = OperatingMixturePolicy.NeuralMinimum(context.Bounds.MaturityCount, _ownsNeural, available: true);
            reduced = OperatingMixturePolicy.WithNeuralMinimum(reduced, floor, context.Bounds.AlphaCap, context.Bounds.AlphaCap * NeuralMaxBetaFraction);
            calibration = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, models, reduced, batch.EvaluatedAt);
        }

        if (calibration is not null && UsableProvisionalCandidate(calibration))
        {
            return new ProvisionalRetention(reduced, calibration, context.Incumbent.Neural, null);
        }

        calibration = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, models, current, batch.EvaluatedAt);
        if (calibration is not null && current.Neural > 0 && context.Incumbent.Neural is { HasTrainedParameters: true } && HasUsableNeuralCalibration(calibration))
        {
            var floor = OperatingMixturePolicy.NeuralMinimum(context.Bounds.MaturityCount, _ownsNeural, available: true);
            var floored = OperatingMixturePolicy.WithNeuralMinimum(current, floor, context.Bounds.AlphaCap, context.Bounds.AlphaCap * NeuralMaxBetaFraction);
            var floorCalibration = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, models, floored, batch.EvaluatedAt);
            if (floorCalibration is not null && UsableMinimumParticipation(floorCalibration))
            {
                return new ProvisionalRetention(floored, floorCalibration, context.Incumbent.Neural, null);
            }
        }

        return calibration is not null && calibration.MixtureLoss <= ValidationLossCeiling
            ? new ProvisionalRetention(current, calibration, context.Incumbent.Neural, null)
            : null;
    }

    private ProvisionalRetention? TryRetainedLearnedWithNeuralPrior(ChallengerContext context, TrainedCandidates candidates, ValidationBatch batch, AdmissionMixture current)
    {
        if (candidates.Neural is not { HasTrainedParameters: true } neural)
        {
            return null;
        }

        var models = batch.Models with { Learned = new PenalizedPredictor(context.Incumbent.Learned, context.Bounds.Floor) };
        var beta = OperatingMixturePolicy.NeuralTarget(context.Bounds.MaturityCount, _ownsNeural, available: true);
        var target = new AdmissionMixture(current.Alpha * (1 - beta), current.Alpha * beta);
        var measured = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, models, target, batch.EvaluatedAt);
        if (measured is null || !HasUsableNeuralCalibration(measured))
        {
            return null;
        }

        var floor = OperatingMixturePolicy.NeuralMinimum(context.Bounds.MaturityCount, _ownsNeural, available: true);
        target = OperatingMixturePolicy.Target(current.Alpha, context.Bounds.Minimum, beta, measured);
        var mixture = OperatingMixturePolicy.WithNeuralMinimum(OperatingMixturePolicy.Approach(current, target), floor, context.Bounds.AlphaCap, context.Bounds.AlphaCap * NeuralMaxBetaFraction);
        measured = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, models, mixture, batch.EvaluatedAt);
        if (measured is not null && UsableProvisionalCandidate(measured))
        {
            return new ProvisionalRetention(mixture, measured, neural, candidates.NeuralTrainer);
        }

        // Entry is bounded serving participation, not a claim that an unknown ranking has improved.
        // Never replace an already-participating Neural version with a worse refresh just to satisfy a floor.
        if (current.Beta < floor)
        {
            mixture = OperatingMixturePolicy.WithNeuralMinimum(current, floor, context.Bounds.AlphaCap, context.Bounds.AlphaCap * NeuralMaxBetaFraction);
            measured = EnsembleAdmissionEvaluator.EvaluateServingCalibration(batch.Calibration, models, mixture, batch.EvaluatedAt);
            if (measured is not null && UsableMinimumParticipation(measured)
                && (current.Neural <= 0 || UsableProvisionalCandidate(measured)))
            {
                return new ProvisionalRetention(mixture, measured, neural, candidates.NeuralTrainer);
            }
        }

        return null;
    }

    private static PenalizedPredictor? CompatibleRetainedNeural(ChallengerContext context)
        => context.Incumbent.Neural is { } retained && FeatureDerivationContract.IsCompatible(context.Bounds.FeatureDerivationVersion, retained.FeatureDerivationVersion)
            ? new PenalizedPredictor(retained, context.Bounds.Floor)
            : null;

    private static string ComputeOperatingInputDigest(IReadOnlyList<TrainingExample> fit, IReadOnlyList<TrainingExample> calibration, PromotionBounds bounds, NeuralScoringStrategy.PredictionSnapshot? neuralPrior)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { bounds.AlphaCap, bounds.Minimum, bounds.Floor, bounds.MaturityCount }, AssessmentJsonOptions));
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(neuralPrior?.ExportParameters(), AssessmentJsonOptions));
        foreach (var partition in new[] { fit, calibration })
        {
            hash.AppendData(BitConverter.GetBytes(partition.Count));
            foreach (var row in partition.OrderBy(row => row.UserId).ThenBy(row => row.ObservationId))
            {
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(row, AssessmentJsonOptions));
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string ComputeEffectiveOperatingEvidenceDigest(IReadOnlyList<TrainingExample> calibration, DateTime evaluatedAt)
    {
        // Uniform decay cancels in calibration loss and effective support. Only eligibility or relative mass changes invalidate identical evidence.
        var rows = calibration.OrderBy(row => row.UserId).ThenBy(row => row.ObservationId)
            .Select(row => (row.ObservationId, Weight: row.ComputeEffectiveWeight(evaluatedAt))).ToArray();
        var total = rows.Sum(row => row.Weight);
        var evidence = rows.Select(row => new { row.ObservationId, Eligible = row.Weight >= LearnedScoringStrategy.MinSampleWeight, Weight = total > 0 ? Math.Round(row.Weight / total, 12) : 0 });
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence, AssessmentJsonOptions)));
    }

    private static string ComputeEffectiveFittingWeightDigest(IReadOnlyList<TrainingExample> fit, DateTime evaluatedAt)
    {
        var weights = fit.OrderBy(row => row.UserId).ThenBy(row => row.ObservationId)
            .Select(row => new { row.ObservationId, Weight = row.ComputeEffectiveWeight(evaluatedAt) });
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(weights, AssessmentJsonOptions)));
    }

    private bool HasOperatingNoSelection(string digest, IReadOnlyList<TrainingExample> calibration, DateTime evaluatedAt, IReadOnlyList<TrainingExample> fit, bool trainNeural)
    {
        var effective = ComputeEffectiveOperatingEvidenceDigest(calibration, evaluatedAt);
        var fitting = ComputeEffectiveFittingWeightDigest(fit, evaluatedAt);
        return _operatingNoSelections.Any(receipt => receipt.InputDigest == digest && receipt.EffectiveEvidenceDigest == effective
            && receipt.OptimizerInputVersion == CurrentOperatingOptimizerInputVersion
            && receipt.EffectiveFittingWeightDigest == fitting && receipt.TrainNeural == trainNeural
            && receipt.PolicyVersion == CurrentProvisionalOperatingPolicyVersion && receipt.ModelRevision == (_acceptedBundle?.Revision ?? 0)
            && (receipt.ModelRevision != 0 || receipt.LearnedSeedDigest == ComputeLearnedSeedDigest())
            && evaluatedAt >= receipt.EvaluatedAtUtc);
    }

    private string ComputeLearnedSeedDigest()
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                Parameters = _learned.CapturePredictionSnapshot().ExportParameters(),
                FeatureDerivationVersion = _trainingPriorFeatureDerivationVersion
            },
            AssessmentJsonOptions)));

    private void PersistOperatingNoSelection(ChallengerContext context, string digest, IReadOnlyList<TrainingExample> calibration, DateTime evaluatedAt, IReadOnlyList<TrainingExample> fit, bool trainNeural, CancellationToken cancellationToken)
    {
        lock (_syncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ConfigurationIsCurrent(context.Bounds.Configuration) || _independentAdmissionDisposed
                || !ReferenceEquals(context.Incumbent, _acceptedPrediction) || !ReferenceEquals(context.AcceptedBundle, _acceptedBundle)
                || !ReferenceEquals(context.PinnedSharedNeuralPrior, _pinnedSharedNeuralPrior) || !ReferenceEquals(context.SharedPredictionProvider, _sharedPredictionProvider)
                || (context.AcceptedBundle is null && context.LearnedSeedDigest != ComputeLearnedSeedDigest()))
            {
                return;
            }

            var modelRevision = context.AcceptedBundle?.Revision ?? 0;
            var receipt = new ModelTrainingAssessment.OperatingNoSelection(digest, ComputeEffectiveOperatingEvidenceDigest(calibration, evaluatedAt), CurrentProvisionalOperatingPolicyVersion, modelRevision, evaluatedAt)
            {
                LearnedSeedDigest = modelRevision == 0 ? context.LearnedSeedDigest : null,
                OptimizerInputVersion = CurrentOperatingOptimizerInputVersion,
                EffectiveFittingWeightDigest = ComputeEffectiveFittingWeightDigest(fit, evaluatedAt),
                TrainNeural = trainNeural
            };
            var receipts = _operatingNoSelections.Where(previous => previous.ModelRevision == modelRevision && previous.PolicyVersion == CurrentProvisionalOperatingPolicyVersion
                && (previous.InputDigest != digest || previous.TrainNeural != trainNeural))
                .TakeLast(MaximumReservedOperatingInputs - 1).Append(receipt).ToArray();
            var assessment = CreateAssessment(evaluatedAt);
            assessment.OperatingNoSelections = receipts;
            if (WriteAssessment(assessment))
            {
                _operatingNoSelections.Clear();
                _operatingNoSelections.AddRange(receipts);
            }
        }
    }

    private string? ReserveAcceptanceEvidence(IReadOnlyCollection<Guid> ids, EvaluationConfiguration configuration, HashSet<Guid> reservedThisCycle, string inputDigest)
    {
        lock (_syncRoot)
        {
            if (!ConfigurationIsCurrent(configuration))
            {
                RejectChangedEvaluationConfiguration();
                return "EvaluationConfigurationChanged";
            }

            if (_independentAdmissionDisposed)
            {
                return "EnsembleDisposed";
            }

            var fresh = ids.Where(id => !reservedThisCycle.Contains(id)).ToArray();
            if (fresh.Length == 0)
            {
                return null;
            }

            try
            {
                new AcceptanceObservationLedger(AcceptedModelStore.GetLedgerPath(_statePath), (path, text) => AtomicFile.WriteAllText(path, text))
                    .Spend(fresh, _spentAcceptanceObservations, _acceptanceLedgerRequired);
                _spentAcceptanceObservations.UnionWith(fresh);
                _acceptanceLedgerRequired = _statePath is not null;
                if (_reservedOperatingInputs.Count < MaximumReservedOperatingInputs)
                {
                    _reservedOperatingInputs.Add(inputDigest);
                }

                if (!WriteAssessment(CreateAssessment(DateTime.UtcNow)))
                {
                    return CheckpointCommitFailure;
                }

                reservedThisCycle.UnionWith(fresh);
                return null;
            }
            catch (Exception exception) when (!exception.IsFatal())
            {
                ReportAdmissionPersistenceFailure("Acceptance reservation failed; retaining the current model without using these outcomes", exception.HResult);
                return CheckpointCommitFailure;
            }
        }
    }

    /// <summary>Returns ownership to the caller's using scope before any further preparation can fail.</summary>
    /// <param name="trainNeural">Whether this scope should fit its own Neural challenger.</param>
    /// <param name="derivationVersion">The selected fitting contract.</param>
    /// <returns>A detached owned challenger, or null for shared/non-training scopes.</returns>
    private NeuralScoringStrategy? CreateNeuralChallenger(bool trainNeural, int derivationVersion)
    {
        lock (_syncRoot)
        {
            var source = _acceptedNeuralTrainer ?? _neural;
            if (!trainNeural || !_ownsNeural || source is null)
            {
                return null;
            }

            // Changed feature/binding contracts cannot borrow fitted title knowledge
            // into a newly reserved permanent holdout partition.
            return FeatureDerivationContract.IsCompatible(derivationVersion, _acceptedPrediction?.Neural?.FeatureDerivationVersion ?? 0)
                ? source.CreateChallenger()
                : new NeuralScoringStrategy(logger: _logger);
        }
    }

    private ChallengerContext PrepareChallengers(IReadOnlyList<TrainingExample> fit, NeuralScoringStrategy? neural, DateTime evaluatedAt)
    {
        lock (_syncRoot)
        {
            EnableIndependentAdmission();
            FeatureDerivationContract.TryResolveUniformVersion(fit, out var derivationVersion);
            var seedVersion = _acceptedBundle is null && !_learned.HasOwnWeights ? _trainingPriorFeatureDerivationVersion : _acceptedPrediction!.FeatureDerivationVersion;
            var learned = FeatureDerivationContract.IsCompatible(derivationVersion, seedVersion)
                ? LearnedStrategy.CreateChallenger()
                : new LearnedScoringStrategy(logger: _logger);
            ReconcileObservedAliases(fit);
            UpdateObservedMaturity(fit.Where(row => row.IsObserved && row.HasStableObservationId).Select(row => row.ObservationId).Distinct().ToArray());
            var alphaCap = OperatingMixturePolicy.Maturity(_trainingExampleCount, DefaultSigmoidMidpoint + _sigmoidMidpointOffset, _alphaMin, _alphaMax);
            var neuralCap = alphaCap * OperatingMixturePolicy.NeuralTarget(_trainingExampleCount, _ownsNeural, available: true);
            var configuration = CaptureEvaluationConfiguration();
            var context = new ChallengerContext(learned, neural, _acceptedPrediction!, new PromotionBounds(alphaCap, neuralCap, configuration.Floor, configuration, _alphaMin, _trainingExampleCount)
            {
                FeatureDerivationVersion = derivationVersion
            })
            {
                AcceptedBundle = _acceptedBundle,
                LearnedSeedDigest = _acceptedBundle is null ? ComputeLearnedSeedDigest() : null,
                PinnedSharedNeuralPrior = _pinnedSharedNeuralPrior,
                SharedPredictionProvider = _sharedPredictionProvider
            };
            // Absence is a pinned result too. Resolve before fitting, not from a later inherited serving refresh.
            var sharedPrior = _pinnedSharedNeuralPrior ?? (_sharedPredictionProvider is { } provider ? new NeuralTrainingPrior(provider()) : null);
            SaveAssessment(evaluatedAt);
            return context with { SharedNeuralPrior = sharedPrior };
        }
    }

    private void ReconcileObservedAliases(IReadOnlyList<TrainingExample> fitting)
    {
        foreach (var row in fitting.Where(row => row.IsObserved && row.ObservationAliases is { Count: > 0 }))
        {
            var aliases = row.ObservationAliases!;
            var used = aliases.Count(_observedTrainingIds.Contains);
            if (used == 0)
            {
                continue;
            }

            _observedTrainingIds.ExceptWith(aliases);
            _observedTrainingIds.Add(row.ObservationId);
            _trainingExampleCount = Math.Max(0, _trainingExampleCount - used + 1);
        }
    }

    private static TrainedCandidates CaptureFittedCandidates(ChallengerContext context, IReadOnlyList<TrainingExample> fit, IReadOnlyList<TrainingExample> calibration, DateTime referenceTime, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NeuralScoringStrategy? fittedNeural = null;
        NeuralScoringStrategy.PredictionSnapshot? neural = null;
        if (context.Neural is { } challenger && challenger.TrainWithCalibration(fit, calibration, referenceTime, context.Bounds.Floor))
        {
            fittedNeural = challenger;
            neural = challenger.CapturePredictionSnapshot(context.Bounds.FeatureDerivationVersion);
        }

        cancellationToken.ThrowIfCancellationRequested();
        neural ??= ResolveNeuralTrainingPrior(context);
        if (neural is not { HasTrainedParameters: true })
        {
            fittedNeural = null;
            neural = null;
        }

        return new TrainedCandidates(context.Learned, fittedNeural, context.Learned.CapturePredictionSnapshot(), neural);
    }

    private static NeuralScoringStrategy.PredictionSnapshot? ResolveNeuralTrainingPrior(ChallengerContext context)
    {
        var prior = context.SharedNeuralPrior?.Prediction;
        if (context.SharedNeuralPrior is null && context.Incumbent.Resolve(context.Bounds.Configuration.Maximum).Neural > 0)
        {
            prior = context.Incumbent.Neural;
        }

        return CompatibleNeuralTrainingPrior(prior, context.Bounds.FeatureDerivationVersion);
    }

    private static NeuralScoringStrategy.PredictionSnapshot? CompatibleNeuralTrainingPrior(NeuralScoringStrategy.PredictionSnapshot? prior, int derivationVersion)
        => prior is { HasTrainedParameters: true } && FeatureDerivationContract.IsCompatible(derivationVersion, prior.FeatureDerivationVersion)
            ? prior
            : null;

    private AdmissionModels BuildAdmissionModels(ChallengerContext context, TrainedCandidates candidates)
    {
        var floor = context.Bounds.Floor;
        return new AdmissionModels(
            new PenalizedPredictor(_heuristic, floor),
            new PenalizedPredictor(candidates.Learned, floor),
            candidates.Neural is null ? null : new PenalizedPredictor(candidates.Neural, floor),
            context.Incumbent.Mixture.Alpha > 0 ? new PinnedMixturePredictor(context.Incumbent, context.Bounds.Configuration.Maximum, floor) : null);
    }

    private void RecordAdmissionAttempt(AdmissionDecision decision, int fittingCount, DateTime evaluatedAt)
    {
        lock (_syncRoot)
        {
            if (_independentAdmissionDisposed)
            {
                return;
            }

            _lastAdmission = AdmissionAttemptStatus(decision);
            RecordMetricsSnapshot(decision.Utility.CandidateLoss ?? double.NaN, fittingCount, decision.Utility);
            SaveAssessment(evaluatedAt);
        }
    }

    private static AdmissionDecision AdmissionAttemptStatus(AdmissionDecision decision)
    {
        if (!decision.Accepted && decision.ProvisionalServing is null)
        {
            return decision;
        }

        // Selected measurements describe publication, not a plan; the incumbent remains authoritative until commit.
        var reason = decision.ProvisionalServing is null ? "AdmissionCommitPending" : "ProvisionalServingPending";
        return decision with { Accepted = false, Reason = reason, ProvisionalServing = null };
    }

    private HistoricalRestoration TryRestoreAgainstChallenger(ChallengerContext context, TrainedCandidates candidates, AdmissionDecision decision, ValidationBatch batch, CancellationToken cancellationToken)
    {
        // Archives currently use ordinary mixed-outcome assessment. Do not let an
        // unassessable archive veto an independently accepted choice-ranking challenger.
        var acceptance = EnsembleAdmissionEvaluator.SelectOrdinaryAcceptanceEvidence(batch.Calibration, batch.Acceptance, batch.EvaluatedAt);
        if (!ShouldAssessOrdinaryArchive(decision, acceptance, batch.EvaluatedAt))
        {
            return HistoricalRestoration.NotSelected;
        }

        var store = new AcceptedModelStore(_statePath, _logger);
        var historical = store.ReadHistory();
        if (historical.Length == 0)
        {
            return HistoricalRestoration.NotSelected;
        }

        var configuration = context.Bounds.Configuration;
        var attempted = new AcceptedPrediction(_heuristic, candidates.Learned, candidates.Neural, decision.Candidate, context.Bounds.NeuralCap, context.Bounds.FeatureDerivationVersion);
        var calibrated = EnsembleAdmissionEvaluator.EvaluateFixedVersion(batch.Calibration, batch.Models.Heuristic, new PinnedMixturePredictor(attempted, configuration.Maximum, configuration.Floor), batch.Models.Incumbent ?? batch.Models.Heuristic, batch.EvaluatedAt);
        var restoration = new RestorationContext(batch.Calibration, acceptance, context.Incumbent, configuration.Floor, batch.EvaluatedAt, calibrated?.CandidateLoss ?? double.PositiveInfinity, batch.Models.Learned, configuration) { ReserveEvidence = batch.ReserveEvidence };
        return TryRestoreHistoricalModel(restoration, historical, store, cancellationToken);
    }

    internal static bool ShouldAssessOrdinaryArchive(AdmissionDecision decision, IReadOnlyList<TrainingExample> acceptance, DateTime evaluatedAt)
        => !(decision.Accepted && decision.Utility.IsChoiceRanking)
            && EnsembleAdmissionEvaluator.HasOrdinaryRankingSupport(acceptance, evaluatedAt);

    private void TryWithdrawOnFreshEvidence(ChallengerContext context, ValidationBatch batch, CancellationToken cancellationToken)
    {
        if (batch.Models.Incumbent is null)
        {
            return;
        }

        var examined = new ExaminedAcceptance(batch.ReserveEvidence);
        var evidence = EnsembleAdmissionEvaluator.EvaluateWithdrawal(batch.Acceptance, batch.Models.Heuristic, batch.Models.Incumbent, batch.EvaluatedAt, examined.Reserve);
        if (evidence is not null)
        {
            CommitWithdrawal(context.Incumbent, evidence, examined.Observations, context.Bounds.Configuration, cancellationToken);
        }
    }

    private bool CommitAcceptedChallenger(TrainedCandidates candidates, AdmissionDecision decision, IReadOnlyCollection<Guid> examinedObservations, PromotionBounds bounds, CancellationToken cancellationToken, ProvisionalCommit? provisional = null)
    {
        lock (_syncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ConfigurationIsCurrent(bounds.Configuration))
            {
                RejectChangedEvaluationConfiguration();
                return true;
            }

            if (_independentAdmissionDisposed || bounds.AlphaCap > _alphaMax)
            {
                return true;
            }

            var ids = examinedObservations.ToArray();

            var now = DateTime.UtcNow;
            var bundle = CreateAcceptedBundle(candidates, decision, ids, bounds, provisional, now);
            if (!PersistRetirementBoundaryBeforeReplacement(bundle) || !new AcceptedModelStore(_statePath, _logger).Commit(bundle, _acceptedBundle))
            {
                _lastAdmission = AdmissionAttemptStatus(decision) with { Accepted = false, Reason = CheckpointCommitFailure };
                SaveAssessment(DateTime.UtcNow);
                return true;
            }

            // After the atomic disk commit, finish publication even if cancellation arrived meanwhile.
            _acceptedPrediction = new AcceptedPrediction(_heuristic, candidates.Learned, candidates.Neural, decision.Candidate, bounds.NeuralCap, bundle.FeatureDerivationVersion);
            _acceptedBundle = bundle;
            _lastAdmission = decision;
            _provisionalServingReason = decision.ProvisionalServing is null ? null : decision.Reason;
            _lastKnownAcceptedRevision = bundle.Revision;
            _supersededCheckpoint = null;
            _usesInheritedPrior = false;
            _legacyModelSuppressed = false;
            _requiresIndependentRecovery = false;
            if (provisional is null)
            {
                _reservedOperatingInputs.Clear();
            }

            _legacyWithdrawalUtility = null;
            _legacyWithdrawalObservations = [];
            _acceptanceLedgerRequired = bundle.AcceptanceLedgerRequired;
            _spentAcceptanceObservations.UnionWith(ids);
            _acceptedLearnedTrainer = candidates.LearnedTrainer;
            _qualityGateFrozen = false;
            _alpha = bounds.AlphaCap;
            _neuralBeta = decision.Candidate.Beta;
            // Capture a continuing optimizer independently: the caller disposes its temporary challenger.
            if (_ownsNeural && candidates.NeuralTrainer is not null)
            {
                var previous = _acceptedNeuralTrainer;
                _acceptedNeuralTrainer = candidates.NeuralTrainer.CreateChallenger();
                previous?.Dispose();
            }

            SaveAssessment(DateTime.UtcNow);
            return true;
        }
    }

    private AcceptedModelBundle CreateAcceptedBundle(TrainedCandidates candidates, AdmissionDecision decision, Guid[] ids, PromotionBounds bounds, ProvisionalCommit? provisional, DateTime now)
    {
        var borrowedNeuralRefresh = provisional is { RetainedLearnedLineage: true, OwnedNeuralRefresh: false } && !_ownsNeural
            && !AcceptedModelStore.SameFittedNeuralCoordinates(candidates.Neural?.ExportParameters(), _acceptedBundle?.Neural);
        return new AcceptedModelBundle
        {
            Version = provisional is null ? 1 : 2,
            FeatureDerivationVersion = FeatureDerivationContract.PublicationVersion(bounds.FeatureDerivationVersion, provisional is { RetainedLearnedLineage: true }, _acceptedBundle?.FeatureDerivationVersion ?? 0),
            NeuralFeatureDerivationVersion = candidates.Neural?.FeatureDerivationVersion ?? 0,
            IsProvisional = provisional is not null,
            ProvisionalOperatingPolicyVersion = provisional is null ? 0 : CurrentProvisionalOperatingPolicyVersion,
            CalibrationLoss = provisional?.Calibration.MixtureLoss,
            BorrowedNeuralCalibrationLoss = borrowedNeuralRefresh ? provisional!.Calibration.NeuralLoss : null,
            CalibrationTitleCount = provisional?.Calibration.Titles ?? 0,
            OperatingInputDigest = provisional?.Digest ?? bounds.InputDigest,
            Learned = candidates.Learned.ExportParameters(),
            Neural = candidates.NeuralTrainer is { } trainer ? trainer.CaptureTrainingCheckpoint() : RetainedNeuralParameters(candidates.Neural),
            Mixture = decision.Candidate,
            AlphaCap = bounds.AlphaCap,
            NeuralCap = bounds.NeuralCap,
            Revision = Math.Max(_acceptedBundle?.Revision ?? 0, _lastKnownAcceptedRevision) + 1,
            TrainedAtUtc = provisional is { RetainedLearnedLineage: true, OwnedNeuralRefresh: false } ? _acceptedBundle!.TrainedAtUtc : now,
            PublishedAtUtc = now,
            RestoredFromRevision = borrowedNeuralRefresh ? _acceptedBundle!.Revision : RetainedPublicationSourceRevision(provisional, now),
            AcceptanceObservationIds = ids,
            Utility = provisional is null ? decision.Utility : null,
            State = new EnsembleStateData
            {
                ObservedTrainingIds = _observedTrainingIds.ToArray(),
                TrainingExampleCount = _trainingExampleCount,
                Alpha = bounds.AlphaCap,
                NeuralBeta = decision.Candidate.Beta,
                QualityGateFrozen = false,
                SigmoidMidpointOffset = _sigmoidMidpointOffset,
                MetricsHistory = _metricsHistory.ToList(),
                UpdatedAt = provisional is { RetainedLearnedLineage: true, OwnedNeuralRefresh: false } ? _acceptedBundle!.State.UpdatedAt : now.ToString("O", CultureInfo.InvariantCulture)
            }
        };
    }

    private long? RetainedPublicationSourceRevision(ProvisionalCommit? provisional, DateTime publishedAtUtc)
        => provisional is { RetainedLearnedLineage: true, OwnedNeuralRefresh: false } && publishedAtUtc < _acceptedBundle!.TrainedAtUtc ? _acceptedBundle.Revision : null;

    private bool PersistRetirementBoundaryBeforeReplacement(AcceptedModelBundle bundle)
    {
        if (_modelRetiredAtUtc is null)
        {
            return true;
        }

        // Persist before either checkpoint replacement: interrupted migration cannot revive an old publication.
        var boundary = _retiredThroughModelRevision ?? bundle.Revision - 1;
        var digest = RetirementPublicationDigest(bundle);
        var incumbentDigest = _acceptedBundle is { } incumbent && !IsRetiredPublication(incumbent)
            ? RetirementPublicationDigest(incumbent)
            : _retirementApprovalDigests.LastOrDefault();
        var approvals = incumbentDigest is not null && incumbentDigest != digest ? new[] { incumbentDigest, digest } : new[] { digest };
        var assessment = CreateAssessment(DateTime.UtcNow);
        assessment.RetiredThroughModelRevision = boundary;
        assessment.RetirementApprovalDigests = approvals;
        if (!WriteAssessment(assessment))
        {
            return false;
        }

        _retiredThroughModelRevision = boundary;
        _retirementApprovalDigests.Clear();
        _retirementApprovalDigests.AddRange(approvals);
        return true;
    }

    private static string RetirementPublicationDigest(AcceptedModelBundle bundle)
    {
        var publication = new
        {
            bundle.Revision, bundle.TrainedAtUtc, bundle.PublishedAtUtc, bundle.RestoredFromRevision,
            bundle.FeatureDerivationVersion, bundle.NeuralFeatureDerivationVersion, bundle.Learned, bundle.Neural,
            bundle.Mixture, bundle.AlphaCap, bundle.NeuralCap, bundle.IsProvisional, bundle.ProvisionalOperatingPolicyVersion,
            bundle.CalibrationLoss, bundle.BorrowedNeuralCalibrationLoss, bundle.Utility
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(publication, AssessmentJsonOptions)));
    }

    private NeuralScoringStrategy.NeuralWeightsData? RetainedNeuralParameters(NeuralScoringStrategy.PredictionSnapshot? prediction)
    {
        if (prediction is null)
        {
            return null;
        }

        var data = prediction.ExportParameters();
        // Serving-only snapshots deliberately omit Adam state. Preserve the complete checkpoint only for the same retained predictor.
        if (ReferenceEquals(prediction, _acceptedPrediction?.Neural) && _acceptedBundle?.Neural?.TrainingState is { } state)
        {
            data.TrainingState = state.Copy();
        }

        return data;
    }

    private void EnableIndependentAdmission()
    {
        if (_independentAdmissionEnabled)
        {
            return;
        }

        var alpha = _legacyModelSuppressed || _qualityGateFrozen || !LearnedStrategy.HasOwnWeights ? 0 : _alpha;
        var beta = _neural?.HasTrainedWeights == true ? _neuralBeta : 0;
        _acceptedPrediction = new AcceptedPrediction(_heuristic, LearnedStrategy.CapturePredictionSnapshot(), _neural?.HasTrainedWeights == true ? _neural.CapturePredictionSnapshot() : null, new AdmissionMixture(alpha * (1 - beta), alpha * beta), _alphaMax * NeuralMaxBetaFraction);
        _independentAdmissionEnabled = true;
        _qualityGateFrozen = alpha <= 0;
    }

    private void CommitWithdrawal(AcceptedPrediction incumbent, AdmissionUtility evidence, IReadOnlyCollection<Guid> examinedObservations, EvaluationConfiguration configuration, CancellationToken cancellationToken)
    {
        lock (_syncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ConfigurationIsCurrent(configuration))
            {
                RejectChangedEvaluationConfiguration();
                return;
            }

            var previous = _acceptedBundle;
            if (_independentAdmissionDisposed || previous?.Retired == true)
            {
                return;
            }

            if (previous is null)
            {
                CommitLegacyWithdrawal(incumbent, evidence, examinedObservations);
                return;
            }

            var ids = examinedObservations.ToArray();

            var retired = new AcceptedModelBundle
            {
                Version = previous.Version,
                FeatureDerivationVersion = previous.FeatureDerivationVersion,
                NeuralFeatureDerivationVersion = previous.NeuralFeatureDerivationVersion,
                IsProvisional = previous.IsProvisional,
                ProvisionalOperatingPolicyVersion = previous.ProvisionalOperatingPolicyVersion,
                CalibrationLoss = previous.CalibrationLoss,
                CalibrationTitleCount = previous.CalibrationTitleCount,
                OperatingInputDigest = previous.OperatingInputDigest,
                Learned = previous.Learned,
                Neural = previous.Neural,
                Mixture = previous.Mixture,
                AlphaCap = previous.AlphaCap,
                NeuralCap = previous.NeuralCap,
                Revision = Math.Max(previous.Revision, _lastKnownAcceptedRevision) + 1,
                TrainedAtUtc = previous.TrainedAtUtc,
                PublishedAtUtc = previous.PublishedAtUtc,
                RestoredFromRevision = previous.IsProvisional && previous.RestoredFromRevision is not null ? previous.Revision : previous.RestoredFromRevision,
                AcceptanceObservationIds = ids,
                Utility = previous.Utility,
                Retired = true,
                RetirementUtility = evidence,
                State = new EnsembleStateData
                {
                    Alpha = previous.State.Alpha,
                    NeuralBeta = previous.State.NeuralBeta,
                    QualityGateFrozen = true,
                    TrainingExampleCount = _trainingExampleCount,
                    ObservedTrainingIds = _observedTrainingIds.ToArray(),
                    SigmoidMidpointOffset = _sigmoidMidpointOffset,
                    UpdatedAt = previous.State.UpdatedAt,
                    MetricsHistory = _metricsHistory.ToList()
                }
            };
            if (!new AcceptedModelStore(_statePath, _logger).Commit(retired, previous))
            {
                _lastAdmission = _lastAdmission! with { Accepted = false, Reason = CheckpointCommitFailure };
                SaveAssessment(DateTime.UtcNow);
                return;
            }

            _acceptedBundle = retired;
            _withdrawnThroughModelRevision = Math.Max(_withdrawnThroughModelRevision, retired.Revision);
            _acceptanceLedgerRequired = retired.AcceptanceLedgerRequired;
            _spentAcceptanceObservations.UnionWith(ids);
            _acceptedPrediction = new AcceptedPrediction(_heuristic, incumbent.Learned, incumbent.Neural, default, incumbent.NeuralCap, incumbent.FeatureDerivationVersion);
            _qualityGateFrozen = true;
            _neuralBeta = 0;
            _lastAdmission = new AdmissionDecision(false, "IncumbentWithdrawnOnNewEvidence", default, _lastAdmission!.Evidence, evidence)
            {
                ExaminedObservationIds = ids,
                FeatureDerivationVersion = _lastAdmission.FeatureDerivationVersion
            };
            SaveAssessment(DateTime.UtcNow);
        }
    }

    private void CommitLegacyWithdrawal(AcceptedPrediction incumbent, AdmissionUtility evidence, IReadOnlyCollection<Guid> examinedObservations)
    {
        var ids = examinedObservations.ToArray();
        var decision = new AdmissionDecision(false, "LegacyModelWithdrawnOnNewEvidence", default, _lastAdmission!.Evidence, evidence)
        {
            ExaminedObservationIds = ids,
            FeatureDerivationVersion = _lastAdmission.FeatureDerivationVersion
        };
        var assessment = CreateAssessment(DateTime.UtcNow);
        assessment.LegacyModelSuppressed = true;
        assessment.HeuristicFallbackRequired = true;
        assessment.LegacyWithdrawalUtility = evidence;
        assessment.LegacyWithdrawalObservationIds = ids;
        assessment.Decision = decision;
        assessment.AcceptanceLedgerRequired = _statePath is not null;
        if (!ValidLegacySuppression(assessment))
        {
            return;
        }

        try
        {
            new AcceptanceObservationLedger(AcceptedModelStore.GetLedgerPath(_statePath), (path, text) => AtomicFile.WriteAllText(path, text))
                .Spend(ids, _spentAcceptanceObservations, _acceptanceLedgerRequired);
            if (!WriteAssessment(assessment))
            {
                _lastAdmission = decision with { Reason = CheckpointCommitFailure };
                return;
            }
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            ReportAdmissionPersistenceFailure("Legacy suppression could not be committed; legacy weights remain untouched", exception.HResult);
            _lastAdmission = decision with { Reason = CheckpointCommitFailure };
            return;
        }

        _legacyModelSuppressed = true;
        _legacyWithdrawalUtility = evidence;
        _legacyWithdrawalObservations = ids;
        _acceptanceLedgerRequired = assessment.AcceptanceLedgerRequired;
        _spentAcceptanceObservations.UnionWith(ids);
        _acceptedPrediction = new AcceptedPrediction(_heuristic, incumbent.Learned, incumbent.Neural, default, incumbent.NeuralCap, incumbent.FeatureDerivationVersion);
        _qualityGateFrozen = true;
        _neuralBeta = 0;
        _lastAdmission = decision;
    }

    private static bool ValidLegacySuppression(ModelTrainingAssessment assessment)
        => assessment.LegacyModelSuppressed && assessment.LegacyWithdrawalObservationIds is { Length: >= EnsembleAdmissionEvaluator.MinimumEffectiveTitles }
            && assessment.LegacyWithdrawalObservationIds.All(id => id != Guid.Empty)
            && assessment.LegacyWithdrawalObservationIds.Distinct().Count() == assessment.LegacyWithdrawalObservationIds.Length
            && ValidLegacyWithdrawalUtility(assessment.LegacyWithdrawalUtility);

    private static bool ValidLegacyWithdrawalUtility(AdmissionUtility? utility)
        => utility is { LowerIncumbentImprovement: double improvement, CandidateLoss: double loss, CandidateNdcg: double ndcg }
            && double.IsFinite(improvement) && improvement > 0 && double.IsFinite(loss) && loss >= 0 && double.IsFinite(ndcg) && ndcg is >= 0 and <= 1;

    private HistoricalRestoration TryRestoreHistoricalModel(RestorationContext context, IReadOnlyList<AcceptedModelBundle> historical, AcceptedModelStore store, CancellationToken cancellationToken)
    {
        context = context with { HighestHistoricalRevision = historical.Select(bundle => bundle.Revision).DefaultIfEmpty().Max() };
        lock (_syncRoot)
        {
            _lastKnownAcceptedRevision = Math.Max(_lastKnownAcceptedRevision, context.HighestHistoricalRevision);
        }

        var heuristic = new PenalizedPredictor(_heuristic, context.Floor);
        var current = new PinnedMixturePredictor(context.Incumbent, context.Configuration.Maximum, context.Floor);
        var selected = SelectHistoricalCandidate(historical, context, heuristic, current);
        if (selected is null)
        {
            return HistoricalRestoration.NotSelected;
        }

        var evidence = EvaluateHistoricalAcceptance(selected, context, heuristic, current);
        if (evidence is null)
        {
            return HistoricalRestoration.SelectedRejected;
        }

        return CommitHistoricalCandidate(selected, context, evidence, store, cancellationToken);
    }

    private HistoricalCandidate? SelectHistoricalCandidate(IReadOnlyList<AcceptedModelBundle> historical, RestorationContext context, PenalizedPredictor heuristic, PinnedMixturePredictor current)
    {
        HistoricalCandidate? selected = null;
        foreach (var bundle in historical)
        {
            var candidate = CalibrateHistoricalCandidate(bundle, context, heuristic, current);
            if (candidate is not null && (selected is null || candidate.CalibrationLoss < selected.CalibrationLoss))
            {
                selected = candidate;
            }
        }

        return selected;
    }

    private HistoricalCandidate? CalibrateHistoricalCandidate(AcceptedModelBundle bundle, RestorationContext context, PenalizedPredictor heuristic, PinnedMixturePredictor current)
    {
        if (!FeatureDerivationContract.TryResolveUniformVersion(context.Calibration.Concat(context.Acceptance), out var derivationVersion)
            || bundle.FeatureDerivationVersion != derivationVersion)
        {
            // Keep older archives intact; current evidence cannot silently relabel an old receipt.
            return null;
        }

        var learned = new LearnedScoringStrategy.PredictionSnapshot(bundle.Learned);
        var neural = bundle.Neural is null ? null : new NeuralScoringStrategy.PredictionSnapshot(bundle.Neural, bundle.NeuralFeatureDerivationVersion);
        var prediction = new AcceptedPrediction(_heuristic, learned, neural, bundle.Mixture, bundle.NeuralCap, bundle.FeatureDerivationVersion);
        var scorer = new PinnedMixturePredictor(prediction, context.Configuration.Maximum, context.Floor);
        var metrics = EnsembleAdmissionEvaluator.EvaluateFixedVersion(context.Calibration, heuristic, scorer, current, context.ReferenceTime);
        if (metrics?.CandidateLoss is not double loss || !double.IsFinite(loss)
            || double.IsNaN(context.CandidateCalibrationLoss) || loss >= context.CandidateCalibrationLoss)
        {
            return null;
        }

        IScoringStrategy? noNeural = null;
        if (bundle.Mixture.Neural > 0)
        {
            var alternatives = new IScoringStrategy[] { context.LearnedChallenger, new PenalizedPredictor(context.Incumbent.Learned, context.Floor), new PenalizedPredictor(learned, context.Floor) };
            noNeural = EnsembleAdmissionEvaluator.CalibrateNoNeuralReference(context.Calibration, heuristic, alternatives, context.ReferenceTime, Math.Min(bundle.AlphaCap, context.Configuration.Maximum));
            if (noNeural is null || EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(context.Calibration, heuristic, scorer, noNeural, context.ReferenceTime) is null)
            {
                return null;
            }
        }

        return new HistoricalCandidate(bundle, prediction, loss, noNeural);
    }

    private static VerifiedAcceptance? EvaluateHistoricalAcceptance(HistoricalCandidate selected, RestorationContext context, PenalizedPredictor heuristic, PinnedMixturePredictor current)
    {
        var examined = new ExaminedAcceptance(context.ReserveEvidence);
        var prediction = new PinnedMixturePredictor(selected.Prediction, context.Configuration.Maximum, context.Floor);
        var evidence = EnsembleAdmissionEvaluator.EvaluateFixedVersion(context.Acceptance, heuristic, prediction, current, context.ReferenceTime, examined.Reserve);
        var neuralEvidence = selected.NoNeuralReference is null ? null : EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(context.Acceptance, heuristic, prediction, selected.NoNeuralReference, context.ReferenceTime, examined.Reserve);
        if (evidence?.LowerHeuristicImprovement is not > 0 || evidence.LowerIncumbentImprovement is not > 0
            || (selected.Prediction.Mixture.Neural > 0 && neuralEvidence is null))
        {
            return null;
        }

        return new VerifiedAcceptance(evidence with { LowerNeuralImprovement = neuralEvidence }, examined.Observations);
    }

    private HistoricalRestoration CommitHistoricalCandidate(HistoricalCandidate selected, RestorationContext context, VerifiedAcceptance evidence, AcceptedModelStore store, CancellationToken cancellationToken)
    {
        lock (_syncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ConfigurationIsCurrent(context.Configuration))
            {
                RejectChangedEvaluationConfiguration();
                return HistoricalRestoration.SelectedRejected;
            }

            if (_independentAdmissionDisposed)
            {
                return HistoricalRestoration.SelectedRejected;
            }

            var original = selected.Bundle;
            var ids = evidence.Observations.ToArray();

            var restored = new AcceptedModelBundle
            {
                FeatureDerivationVersion = original.FeatureDerivationVersion,
                NeuralFeatureDerivationVersion = original.NeuralFeatureDerivationVersion,
                Learned = original.Learned,
                Neural = original.Neural,
                Mixture = original.Mixture,
                AlphaCap = original.AlphaCap,
                NeuralCap = original.NeuralCap,
                Revision = Math.Max(context.HighestHistoricalRevision, Math.Max(_acceptedBundle?.Revision ?? 0, _lastKnownAcceptedRevision)) + 1,
                TrainedAtUtc = original.TrainedAtUtc,
                PublishedAtUtc = DateTime.UtcNow,
                RestoredFromRevision = original.Revision,
                AcceptanceObservationIds = ids,
                Utility = evidence.Utility,
                State = new EnsembleStateData
                {
                    Alpha = original.AlphaCap,
                    NeuralBeta = original.Mixture.Beta,
                    QualityGateFrozen = false,
                    ObservedTrainingIds = _observedTrainingIds.ToArray(),
                    TrainingExampleCount = _trainingExampleCount,
                    UpdatedAt = original.State.UpdatedAt,
                    SigmoidMidpointOffset = _sigmoidMidpointOffset,
                    MetricsHistory = _metricsHistory.ToList()
                }
            };
            if (!PersistRetirementBoundaryBeforeReplacement(restored) || !store.Commit(restored))
            {
                _lastAdmission = _lastAdmission! with { Accepted = false, Reason = CheckpointCommitFailure };
                SaveAssessment(DateTime.UtcNow);
                return HistoricalRestoration.SelectedRejected;
            }

            _acceptedBundle = restored;
            _lastKnownAcceptedRevision = restored.Revision;
            _requiresIndependentRecovery = false;
            _legacyModelSuppressed = false;
            _legacyWithdrawalUtility = null;
            _legacyWithdrawalObservations = [];
            _acceptanceLedgerRequired = restored.AcceptanceLedgerRequired;
            _spentAcceptanceObservations.UnionWith(ids);
            _acceptedPrediction = selected.Prediction;
            _acceptedLearnedTrainer = LearnedScoringStrategy.FromParameters(restored.Learned);
            if (_ownsNeural)
            {
                var previous = _acceptedNeuralTrainer;
                _acceptedNeuralTrainer = restored.Neural is null ? null : NeuralScoringStrategy.FromParameters(restored.Neural);
                previous?.Dispose();
            }

            _alpha = restored.AlphaCap;
            _neuralBeta = restored.Mixture.Beta;
            _qualityGateFrozen = false;
            _lastAdmission = new AdmissionDecision(true, "HistoricalModelRestoredOnNewEvidence", original.Mixture, _lastAdmission!.Evidence, evidence.Utility)
            {
                ExaminedObservationIds = ids,
                FeatureDerivationVersion = original.FeatureDerivationVersion
            };
            SaveAssessment(DateTime.UtcNow);
            return HistoricalRestoration.Restored;
        }
    }

    private bool ConfigurationIsCurrent(EvaluationConfiguration configuration)
        => configuration.Revision == _configurationRevision
            && ScoringHelper.SameConfigurationValue(configuration.Maximum, _alphaMax)
            && ScoringHelper.SameConfigurationValue(configuration.Floor, _genrePenaltyFloor);

    private void RejectChangedEvaluationConfiguration()
    {
        _lastAdmission = (_lastAdmission ?? AdmissionDecision.Unknown("EvaluationConfigurationChanged", 0, 0)) with { Accepted = false, Reason = "EvaluationConfigurationChanged" };
        SaveAssessment(DateTime.UtcNow);
    }

    private void TryLoadAcceptedModel()
    {
        var bundle = new AcceptedModelStore(_statePath, _logger).Read(out _supersededCheckpoint, out var receiptRevision);
        _lastKnownAcceptedRevision = receiptRevision;
        if (bundle is null)
        {
            if (_supersededCheckpoint is not null)
            {
                // Schema replacement is not serving permission: all old parameters remain excluded until a fresh fit qualifies.
                _qualityGateFrozen = true;
                EnableIndependentAdmission();
            }
            else if (_statePath is not null && (File.Exists(AcceptedModelStore.GetBundlePath(_statePath)) || Directory.Exists(AcceptedModelStore.GetBundlePath(_statePath))))
            {
                // A rejected checkpoint without a validated schema receipt is not a clean first fitting, even if its journal is also lost.
                RetainUntrustedFallback("IncompatibleOrDamagedAcceptedModel", requireLedger: false);
            }

            TryLoadAssessment();
            return;
        }

        var learned = LearnedScoringStrategy.FromAcceptedParameters(bundle.Learned);
        _acceptedLearnedTrainer = learned;
        _acceptedNeuralTrainer = _ownsNeural && bundle.Neural is not null ? NeuralScoringStrategy.FromParameters(bundle.Neural) : null;
        var neural = bundle.Neural is null ? null : new NeuralScoringStrategy.PredictionSnapshot(bundle.Neural, bundle.NeuralFeatureDerivationVersion);
        _acceptedPrediction = new AcceptedPrediction(_heuristic, learned.CapturePredictionSnapshot(), neural, bundle.Retired ? default : bundle.Mixture, bundle.NeuralCap, bundle.FeatureDerivationVersion);
        _acceptedBundle = bundle;
        _acceptanceLedgerRequired = bundle.AcceptanceLedgerRequired;
        _independentAdmissionEnabled = true;
        ApplyLoadedState(bundle.State);
        _alpha = bundle.AlphaCap;
        _neuralBeta = bundle.Retired ? 0 : bundle.Mixture.Beta;
        _qualityGateFrozen = bundle.Retired;
        TryLoadAssessment();
    }

    private ModelTrainingAssessment CreateAssessment(DateTime evaluatedAt)
    {
        var modelRevision = _acceptedBundle?.Revision ?? 0;
        var seenRevision = Math.Max(modelRevision, _lastKnownAcceptedRevision);
        var retirementActive = (_retiredThroughModelRevision is not null || _modelRetiredAtUtc is not null) && (_acceptedBundle is null || IsRetiredPublication(_acceptedBundle));
        var diagnosticsMatch = !retirementActive && modelRevision == seenRevision;
        return new ModelTrainingAssessment
        {
            EvaluatedAtUtc = evaluatedAt,
            ObservedTrainingIds = _observedTrainingIds.ToArray(),
            TrainingExampleCount = _trainingExampleCount,
            Decision = diagnosticsMatch ? _lastAdmission : null,
            ReservedOperatingInputDigests = _reservedOperatingInputs.Order(StringComparer.Ordinal).ToArray(),
            OperatingNoSelections = _operatingNoSelections.ToArray(),
            IndependentAdmissionEnabled = _independentAdmissionEnabled,
            HeuristicFallbackRequired = _qualityGateFrozen || (_acceptedBundle is null && _acceptedPrediction?.Mixture.Alpha <= 0),
            IndependentRecoveryRequired = _requiresIndependentRecovery,
            AcceptanceLedgerRequired = _acceptanceLedgerRequired,
            AcceptedModelRevision = retirementActive ? 0 : modelRevision,
            HighestSeenAcceptedModelRevision = seenRevision,
            WithdrawnThroughModelRevision = _withdrawnThroughModelRevision,
            ModelRetired = retirementActive,
            RetiredAtUtc = _modelRetiredAtUtc,
            RetiredThroughModelRevision = _retiredThroughModelRevision,
            RetirementApprovalDigests = _retirementApprovalDigests.ToArray(),
            ProvisionalServingReason = diagnosticsMatch && _lastAdmission?.ProvisionalServing is not null ? _provisionalServingReason : null,
            AcceptanceBlockCursor = _acceptanceBlockCursor,
            LegacyModelSuppressed = _legacyModelSuppressed,
            LegacyWithdrawalUtility = _legacyWithdrawalUtility,
            LegacyWithdrawalObservationIds = _legacyWithdrawalObservations,
            MetricsHistory = diagnosticsMatch ? _metricsHistory.ToList() : []
        };
    }

    private void SaveAssessment(DateTime evaluatedAt) => WriteAssessment(CreateAssessment(evaluatedAt));

    private bool WriteAssessment(ModelTrainingAssessment assessment)
    {
        if (_independentAdmissionDisposed)
        {
            return false;
        }

        if (_statePath is null)
        {
            return true;
        }

        try
        {
            AssessmentWriter(_statePath + AssessmentSuffix, JsonSerializer.Serialize(assessment, AssessmentJsonOptions));
            return true;
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            ReportAdmissionPersistenceFailure("Model attempt diagnostics could not be saved; accepted weights remain unchanged", exception.HResult);
            return false;
        }
    }

    private void TryLoadAssessment()
    {
        if (_statePath is null || !File.Exists(_statePath + AssessmentSuffix))
        {
            if (_statePath is not null && (_acceptedBundle?.IsProvisional == true || _supersededCheckpoint is not null || File.Exists(AcceptedModelStore.GetLedgerPath(_statePath)) || Directory.Exists(_statePath + AssessmentSuffix)))
            {
                RetainUntrustedFallback("MissingAdmissionAssessment");
            }

            return;
        }

        try
        {
            var path = _statePath + AssessmentSuffix;
            var assessment = ReadAssessment(path, _acceptedBundle?.IsProvisional == true || _supersededCheckpoint is not null);
            if (assessment is null)
            {
                RetainUntrustedFallback("UnreadableAdmissionAssessment");
                return;
            }

            if (assessment.ModelRetired && _acceptedBundle is null)
            {
                // Retirement cannot release spent titles or hide a missing/corrupt required ledger.
                _spentAcceptanceObservations.UnionWith(new AcceptedModelStore(_statePath, _logger).ReadSpentAcceptanceIds(null, assessment.AcceptanceLedgerRequired));
            }

            ApplyAssessment(assessment);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            ReportAdmissionPersistenceFailure("Model attempt diagnostics could not be read; using model checkpoint state only", exception.HResult);
            RetainUntrustedFallback("UnreadableAdmissionAssessment");
        }
    }

    /// <summary>Reads bounded assessment receipts without granting model trust or repairing malformed journals.</summary>
    /// <param name="path">The scope-bound assessment file.</param>
    /// <param name="requireOperatingReceipts">Whether complete recovery and reserved-input fields are required.</param>
    /// <returns>Validated diagnostics/receipts, or null for an incompatible journal.</returns>
    internal static ModelTrainingAssessment? ReadAssessment(string path, bool requireOperatingReceipts)
    {
        if (new FileInfo(path).Length > 1024 * 1024)
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!SupersededModelSchema.HasUniqueFields(document.RootElement))
        {
            return null;
        }

        if (requireOperatingReceipts && (!document.RootElement.TryGetProperty(nameof(ModelTrainingAssessment.ReservedOperatingInputDigests), out _)
            || !document.RootElement.TryGetProperty(nameof(ModelTrainingAssessment.IndependentRecoveryRequired), out _)))
        {
            return null;
        }

        var assessment = document.RootElement.Deserialize<ModelTrainingAssessment>(AssessmentJsonOptions);
        if (assessment is not { Version: 1, ObservedTrainingIds: not null, AcceptanceBlockCursor: >= 0, AcceptedModelRevision: >= 0 and < long.MaxValue, HighestSeenAcceptedModelRevision: >= 0 and < long.MaxValue, WithdrawnThroughModelRevision: >= 0 and < long.MaxValue })
        {
            return null;
        }

        if (HasInvalidRetirementReceipt(assessment))
        {
            return null;
        }

        if (!ValidAssessmentReceipts(assessment))
        {
            return null;
        }

        return assessment;
    }

    private void ReportAdmissionPersistenceFailure(string operation, int hResult)
        => _logger?.LogWarning("{Operation}. HResult {HResult}", operation, hResult);

    private static bool HasInvalidRetirementReceipt(ModelTrainingAssessment assessment)
        => assessment.RetiredThroughModelRevision is < 0 or >= long.MaxValue
            || assessment.RetirementApprovalDigests is not { Length: <= 2 }
            || assessment.RetirementApprovalDigests.Any(digest => digest is not { Length: 64 } || !digest.All(Uri.IsHexDigit))
            || assessment.RetirementApprovalDigests.Distinct(StringComparer.Ordinal).Count() != assessment.RetirementApprovalDigests.Length
            || (assessment.ModelRetired && (assessment.AcceptedModelRevision != 0 || assessment.RetiredAtUtc is null));

    private static bool ValidAssessmentReceipts(ModelTrainingAssessment assessment)
        => assessment.MetricsHistory?.Any(snapshot => snapshot is null) != true
            && (assessment.Decision is null || assessment.Decision.Utility is not null)
            && (assessment.Decision?.ProvisionalServing is null || assessment.Decision.ProvisionalServing.Valid())
            && ValidFixedMixtureRefreshProof(assessment.Decision, assessment.ProvisionalServingReason)
            && assessment.OperatingNoSelections is { Length: <= MaximumReservedOperatingInputs }
            && assessment.OperatingNoSelections.All(receipt => receipt is not null && ValidDigest(receipt.InputDigest) && ValidDigest(receipt.EffectiveEvidenceDigest)
                && receipt.PolicyVersion is > 0 and <= CurrentProvisionalOperatingPolicyVersion && receipt.ModelRevision is >= 0 and < long.MaxValue
                && (receipt.LearnedSeedDigest is null || ValidDigest(receipt.LearnedSeedDigest))
                && receipt.OptimizerInputVersion >= 0 && (receipt.EffectiveFittingWeightDigest is null || ValidDigest(receipt.EffectiveFittingWeightDigest))
                && receipt.EvaluatedAtUtc.Kind == DateTimeKind.Utc)
            && assessment.ReservedOperatingInputDigests is { Length: <= MaximumReservedOperatingInputs }
            && !assessment.ReservedOperatingInputDigests.Any(digest => digest is null || (digest != "*" && (digest.Length != 64 || !digest.All(Uri.IsHexDigit))));

    private static bool ValidDigest(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    private static bool HasFixedMixtureRefreshTrace(AdmissionDecision? decision, string? servingReason)
        => decision?.Reason == "ProvisionalFixedMixtureRefresh" || servingReason == "ProvisionalFixedMixtureRefresh"
            || (servingReason is null && decision?.Reason is not "ProvisionalParametersRetained" and not "ProvisionalMaturityMix"
                && decision?.ProvisionalServing is { FrozenIncumbentCalibration: { } frozen } trace
                && trace.SelectedCalibration == frozen && UsableProvisionalRefresh(frozen));

    private static bool ValidFixedMixtureRefreshProof(AdmissionDecision? decision, string? servingReason)
        => !HasFixedMixtureRefreshTrace(decision, servingReason)
            || (decision is { Accepted: false, ProvisionalServing.FrozenIncumbentMixture: { } mixture, ProvisionalServing.FrozenIncumbentCalibration: { } measured }
                && decision.Candidate == mixture && decision.ProvisionalServing.SelectedCalibration == measured
                && decision.Utility == new AdmissionUtility(null, null, null, null, null) && UsableProvisionalRefresh(measured));

    private void ApplyAssessment(ModelTrainingAssessment assessment)
    {
        MergeAssessmentReceipts(assessment);
        if (!ApplyAssessmentFallback(assessment))
        {
            return;
        }

        ApplyLegacySuppression(assessment);
        ApplyAssessmentWithdrawal();
        if (assessment.IndependentAdmissionEnabled || assessment.Decision is not null || assessment.AcceptedModelRevision > 0)
        {
            EnableIndependentAdmission();
        }

        // Diagnostics belong to one exact model revision; cumulative protection receipts do not.
        if (assessment.ModelRetired || assessment.AcceptedModelRevision != (_acceptedBundle?.Revision ?? 0))
        {
            return;
        }

        if (!DiagnosticsMatchAcceptedBundle(assessment.Decision, assessment.ProvisionalServingReason))
        {
            _lastAdmission = null;
            _metricsHistory.Clear();
            return;
        }

        _lastAdmission = assessment.Decision;
        _provisionalServingReason = assessment.ProvisionalServingReason ?? assessment.Decision?.Reason;
        if (assessment.MetricsHistory is { Count: > 0 })
        {
            _metricsHistory.Clear();
            _metricsHistory.AddRange(assessment.MetricsHistory.TakeLast(10));
        }
    }

    private bool DiagnosticsMatchAcceptedBundle(AdmissionDecision? decision, string? servingReason)
    {
        if (decision?.ProvisionalServing is null && !HasFixedMixtureRefreshTrace(decision, servingReason))
        {
            return true;
        }

        return _acceptedBundle is { IsProvisional: true } bundle
            && decision is not null && decision.Candidate == bundle.Mixture
            && decision.ProvisionalServing?.SelectedCalibration is { } selected
            && bundle.CalibrationLoss.Equals(selected.MixtureLoss)
            && bundle.CalibrationTitleCount == selected.Titles;
    }

    private void MergeAssessmentReceipts(ModelTrainingAssessment assessment)
    {
        _lastKnownAcceptedRevision = Math.Max(_lastKnownAcceptedRevision, Math.Max(assessment.AcceptedModelRevision, assessment.HighestSeenAcceptedModelRevision));
        if (assessment.RetiredThroughModelRevision is { } boundary)
        {
            _retiredThroughModelRevision = Math.Max(_retiredThroughModelRevision ?? 0, boundary);
            _lastKnownAcceptedRevision = Math.Max(_lastKnownAcceptedRevision, boundary);
        }

        if (assessment.RetiredAtUtc is { } retiredAt && (_modelRetiredAtUtc is null || retiredAt > _modelRetiredAtUtc))
        {
            _modelRetiredAtUtc = retiredAt;
        }

        _retirementApprovalDigests.Clear();
        _retirementApprovalDigests.AddRange(assessment.RetirementApprovalDigests);

        UpdateObservedMaturity(assessment.ObservedTrainingIds.Where(id => id != Guid.Empty).Take(MaxTrackedObservations).ToArray());
        // An interrupted post-commit journal write cannot erase earlier rejection or recovery receipts.
        _reservedOperatingInputs.UnionWith(assessment.ReservedOperatingInputDigests);
        _operatingNoSelections.AddRange(assessment.OperatingNoSelections.Take(MaximumReservedOperatingInputs - _operatingNoSelections.Count));
        var coveredWithdrawal = assessment.HeuristicFallbackRequired || ValidLegacySuppression(assessment)
            || (assessment.Decision?.Reason == "IncumbentWithdrawnOnNewEvidence" && ValidLegacyWithdrawalUtility(assessment.Decision.Utility));
        _withdrawnThroughModelRevision = Math.Max(_withdrawnThroughModelRevision, Math.Max(assessment.WithdrawnThroughModelRevision, coveredWithdrawal ? assessment.AcceptedModelRevision : 0));
        if (_reservedOperatingInputs.Count == 0 && assessment.Decision?.Reason == "RejectedIndependentUtility")
        {
            // A pre-operational-policy journal has no exact digest: it cannot grant the old rejected input a new entry.
            _reservedOperatingInputs.Add("*");
        }

        _acceptanceLedgerRequired |= assessment.AcceptanceLedgerRequired;
        _requiresIndependentRecovery |= assessment.IndependentRecoveryRequired;
        _acceptanceBlockCursor = Math.Max(_acceptanceBlockCursor, assessment.AcceptanceBlockCursor);
        if (ValidLegacySuppression(assessment))
        {
            _spentAcceptanceObservations.UnionWith(assessment.LegacyWithdrawalObservationIds);
        }
    }

    private void ApplyAssessmentWithdrawal()
    {
        if (_acceptedBundle is not { } bundle)
        {
            return;
        }

        var retirement = IsRetiredPublication(bundle);
        var withdrawal = _withdrawnThroughModelRevision >= bundle.Revision;
        if (!retirement && !withdrawal)
        {
            return;
        }

        var prediction = _acceptedPrediction!;
        _acceptedPrediction = new AcceptedPrediction(_heuristic, prediction.Learned, prediction.Neural, default, prediction.NeuralCap, prediction.FeatureDerivationVersion);
        _qualityGateFrozen = true;
        _requiresIndependentRecovery = true;
        _neuralBeta = 0;
    }

    private bool IsRetiredPublication(AcceptedModelBundle bundle)
    {
        var approved = _retirementApprovalDigests.Count > 0
            && _retirementApprovalDigests.Contains(RetirementPublicationDigest(bundle), StringComparer.Ordinal);
        // A nullable-boundary prewrite can reach the live incumbent's ordinal before replacement commits.
        // Only its exact already-eligible publication remains exempt, never dormant coordinates at that ordinal.
        return (_retiredThroughModelRevision is { } revision && bundle.Revision <= revision
                && !(bundle.Revision == revision && approved))
            || (_modelRetiredAtUtc is { } retiredAt && retiredAt >= (bundle.PublishedAtUtc ?? bundle.TrainedAtUtc)
                && !(_retiredThroughModelRevision is { } boundary
                    && ((bundle.Revision >= boundary && approved)
                        || (bundle.Revision > boundary && _retirementApprovalDigests.Count == 0 && boundary > 0))));
    }

    private bool ApplyAssessmentFallback(ModelTrainingAssessment assessment)
    {
        if (_acceptedBundle is null && (assessment.HeuristicFallbackRequired || assessment.AcceptedModelRevision > 0
                || (assessment.HighestSeenAcceptedModelRevision > 0 && !assessment.ModelRetired) || _supersededCheckpoint is not null))
        {
            _qualityGateFrozen = true;
            var intactSchemaReplacement = HasMatchingSchemaReplacementAssessment(assessment);
            _requiresIndependentRecovery |= assessment.IndependentRecoveryRequired
                || ((assessment.AcceptedModelRevision > 0 || (assessment.HighestSeenAcceptedModelRevision > 0 && !assessment.ModelRetired) || _supersededCheckpoint is not null) && !intactSchemaReplacement);
        }

        if (assessment.LegacyModelSuppressed && !ValidLegacySuppression(assessment))
        {
            RetainUntrustedFallback("InvalidLegacySuppressionAssessment");
            return false;
        }

        return true;
    }

    private bool HasMatchingSchemaReplacementAssessment(ModelTrainingAssessment assessment)
    {
        if (_supersededCheckpoint is not { } previous || (assessment.AcceptedModelRevision != previous.Revision
                && !(assessment.AcceptedModelRevision == 0 && assessment.HighestSeenAcceptedModelRevision == previous.Revision))
            || assessment.ModelRetired || assessment.LegacyModelSuppressed)
        {
            return false;
        }

        var ids = assessment.ObservedTrainingIds.ToHashSet();
        return !ids.Contains(Guid.Empty) && ids.Count == assessment.ObservedTrainingIds.Length
            && ids.Count == assessment.TrainingExampleCount && ids.Count <= MaxTrackedObservations
            && previous.ObservedTrainingIds.IsSubsetOf(ids);
    }

    private void ApplyLegacySuppression(ModelTrainingAssessment assessment)
    {
        if (!ValidLegacySuppression(assessment) || (_acceptedBundle is not null && assessment.AcceptedModelRevision < _acceptedBundle.Revision))
        {
            return;
        }

        _legacyModelSuppressed = true;
        _legacyWithdrawalUtility = assessment.LegacyWithdrawalUtility;
        _legacyWithdrawalObservations = assessment.LegacyWithdrawalObservationIds;
    }

    private void RetainUntrustedFallback(string reason, bool requireLedger = true)
    {
        if (_acceptedBundle is not null)
        {
            if (_acceptedBundle.IsProvisional)
            {
                _requiresIndependentRecovery = true;
                _lastAdmission = AdmissionDecision.Unknown(reason, 0, 0);
            }

            return;
        }

        // An unreadable/missing suppression journal cannot grant suppressed weights influence again.
        // Keep the parameter checkpoint intact; a genuinely useful fresh candidate can still be admitted.
        _qualityGateFrozen = true;
        _requiresIndependentRecovery = true;
        EnableIndependentAdmission();
        var previous = _acceptedPrediction!;
        _acceptedPrediction = new AcceptedPrediction(_heuristic, previous.Learned, previous.Neural, default, previous.NeuralCap, previous.FeatureDerivationVersion);
        _neuralBeta = 0;
        _acceptanceLedgerRequired |= requireLedger && _statePath is not null;
        _lastAdmission = AdmissionDecision.Unknown(reason, 0, 0);
    }

    private bool TryScoreAccepted(CandidateFeatures features, out double score)
    {
        AcceptedPrediction? prediction;
        double maximum;
        double floor;
        lock (_syncRoot)
        {
            prediction = _acceptedPrediction;
            maximum = _alphaMax;
            floor = _genrePenaltyFloor;
        }

        score = prediction?.Score(features, maximum, floor) ?? 0;
        return prediction is not null;
    }

    /// <summary>Supplies the accepted explanation scorer; callers use it for the full score and every removal.</summary>
    /// <returns>The explanation scorer, or null for the legacy explanation path.</returns>
    internal Func<CandidateFeatures, double>? CaptureAcceptedExplanationScore()
    {
        lock (_syncRoot)
        {
            var prediction = _acceptedPrediction;
            var maximum = _alphaMax;
            var floor = _genrePenaltyFloor;
            return prediction is null ? null : features => prediction.Score(features, maximum, floor);
        }
    }

    private static (TrainingExample[] Calibration, TrainingExample[] Acceptance) SplitIndependentHoldout(IReadOnlyList<TrainingExample> holdout)
    {
        var calibration = new List<TrainingExample>();
        var acceptance = new List<TrainingExample>();
        foreach (var row in holdout)
        {
            var hash = SHA256.HashData(row.ObservationId.ToByteArray());
            ((hash[0] & 1) == 0 ? calibration : acceptance).Add(row);
        }

        return (calibration.ToArray(), acceptance.ToArray());
    }

    /// <summary>One revision of effective configuration; a commit must not reuse evidence from another revision.</summary>
    /// <param name="Revision">Internal configuration generation.</param>
    /// <param name="Maximum">Captured absolute ML ceiling.</param>
    /// <param name="Floor">Captured final genre-penalty floor.</param>
    internal readonly record struct EvaluationConfiguration(long Revision, double Maximum, double Floor);

    private readonly record struct PromotionBounds(double AlphaCap, double NeuralCap, double Floor, EvaluationConfiguration Configuration, double Minimum, int MaturityCount)
    {
        public string? InputDigest { get; init; }

        public int FeatureDerivationVersion { get; init; }
    }

    private readonly record struct ChallengerContext(LearnedScoringStrategy Learned, NeuralScoringStrategy? Neural, AcceptedPrediction Incumbent, PromotionBounds Bounds)
    {
        public bool TrainNeural { get; init; }

        public string? LearnedSeedDigest { get; init; }

        public NeuralTrainingPrior? SharedNeuralPrior { get; init; }

        public AcceptedModelBundle? AcceptedBundle { get; init; }

        public NeuralTrainingPrior? PinnedSharedNeuralPrior { get; init; }

        public Func<NeuralScoringStrategy.PredictionSnapshot?>? SharedPredictionProvider { get; init; }
    }

    private readonly record struct ValidationBatch(IReadOnlyList<TrainingExample> Calibration, IReadOnlyList<TrainingExample> Acceptance, AdmissionModels Models, DateTime EvaluatedAt)
    {
        public Func<IReadOnlyCollection<Guid>, string?>? ReserveEvidence { get; init; }
    }

    private readonly record struct RestorationContext(IReadOnlyList<TrainingExample> Calibration, IReadOnlyList<TrainingExample> Acceptance, AcceptedPrediction Incumbent, double Floor, DateTime ReferenceTime, double CandidateCalibrationLoss, IScoringStrategy LearnedChallenger, EvaluationConfiguration Configuration)
    {
        public long HighestHistoricalRevision { get; init; }

        public Func<IReadOnlyCollection<Guid>, string?>? ReserveEvidence { get; init; }
    }

    private readonly record struct TrainedCandidates(LearnedScoringStrategy LearnedTrainer, NeuralScoringStrategy? NeuralTrainer, LearnedScoringStrategy.PredictionSnapshot Learned, NeuralScoringStrategy.PredictionSnapshot? Neural);

    private sealed record NeuralTrainingPrior(NeuralScoringStrategy.PredictionSnapshot? Prediction);

    private sealed record ProvisionalCommit(EnsembleAdmissionEvaluator.ServingCalibration Calibration, string Digest, bool RetainedLearnedLineage)
    {
        public bool OwnedNeuralRefresh { get; init; }
    }

    private sealed record ProvisionalRetention(AdmissionMixture Mixture, EnsembleAdmissionEvaluator.ServingCalibration Calibration, NeuralScoringStrategy.PredictionSnapshot? Neural, NeuralScoringStrategy? NeuralTrainer);

    private sealed record ProvisionalSelection(AdmissionMixture Mixture, EnsembleAdmissionEvaluator.ServingCalibration Calibration, TrainedCandidates Candidates, bool RetainedParameters)
    {
        public AdmissionMixture? FrozenIncumbentMixture { get; init; }

        public EnsembleAdmissionEvaluator.ServingCalibration? FrozenIncumbentCalibration { get; init; }

        public string Reason => (RetainedParameters, FrozenIncumbentMixture.HasValue) switch
        {
            (true, _) => "ProvisionalParametersRetained",
            (false, true) => "ProvisionalFixedMixtureRefresh",
            _ => "ProvisionalMaturityMix"
        };
    }

    private sealed record HistoricalCandidate(AcceptedModelBundle Bundle, AcceptedPrediction Prediction, double CalibrationLoss, IScoringStrategy? NoNeuralReference);

    private sealed record VerifiedAcceptance(AdmissionUtility Utility, IReadOnlyCollection<Guid> Observations);

    private sealed class ExaminedAcceptance(Func<IReadOnlyCollection<Guid>, string?>? reserve)
    {
        private readonly HashSet<Guid> _observations = [];

        public IReadOnlyCollection<Guid> Observations => _observations;

        public string? Reserve(IReadOnlyCollection<Guid> observations)
        {
            var failure = reserve?.Invoke(observations);
            if (failure is null)
            {
                _observations.UnionWith(observations);
            }

            return failure;
        }
    }

    private sealed class PenalizedPredictor(IScoringStrategy source, double floor) : IScoringStrategy
    {
        public string Name => source.Name;

        public string NameKey => source.NameKey;

        public double Score(CandidateFeatures features)
            => ScoringHelper.ComputeContextualScore(source is HeuristicScoringStrategy ? HeuristicScoringStrategy.ScoreRaw(features) : source.Score(features), features, floor);

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => ScoringHelper.BuildMarginalExplanation(features, Score, Name);
    }

    private sealed class PinnedMixturePredictor(AcceptedPrediction source, double maximum, double floor) : IScoringStrategy
    {
        public string Name => "Pinned incumbent";

        public string NameKey => "strategyEnsemble";

        public double Score(CandidateFeatures features) => source.Score(features, maximum, floor);

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => ScoringHelper.BuildMarginalExplanation(features, Score, Name);
    }
}
