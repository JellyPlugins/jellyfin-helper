using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>
///     Ensemble scoring strategy that combines the learned (adaptive ML) strategy with the heuristic (rule-based) strategy for steadier recommendations.
/// </summary>
/// <remarks>
///     Architecture: score = (α × Learned.Score + (1 - α) × Heuristic.Score) × softPenalty(genreSimilarity) where α is computed via sigmoid: α = αMin + (αMax - αMin) / (1 + e^(-k × (n - midpoint))) but soft-dampened when the learned model's validation loss exceeds.
/// </remarks>
public sealed partial class EnsembleScoringStrategy : IScoringStrategy, ITrainableStrategy, IDisposable
{
    /// <summary>
    ///     Default minimum blending factor (heuristic dominates with no training data). Set to 0.3 so that even without ML data, the learned strategy contributes 30% (using its default genre-dominant weights) for a smoother cold-start experience.
    /// </summary>
    internal const double DefaultAlphaMin = 0.3;

    /// <summary>
    ///     Default maximum blending factor (learned dominates with abundant data). Capped at 0.75 instead of 1.0 so that heuristic rules always contribute at least 25% - this guards against overfitting when the ML model has limited diversity.
    /// </summary>
    internal const double DefaultAlphaMax = 0.75;

    /// <summary>
    ///     Sigmoid steepness for alpha transition.
    ///     k=0.05 yields a gentle S-curve that transitions over ~80 examples (from ~10 to ~90).
    /// </summary>
    internal const double AlphaSigmoidK = 0.05;

    /// <summary>
    ///     Default sigmoid midpoint (number of examples where alpha = (αMin + αMax) / 2). 50 examples is a reasonable threshold for a typical user's first few weeks of activity.
    /// </summary>
    internal const double DefaultSigmoidMidpoint = 50.0;

    /// <summary>
    ///     Maximum absolute shift allowed for the adaptive sigmoid midpoint. Prevents runaway adaptation from driving the midpoint to extreme values.
    /// </summary>
    internal const double MaxMidpointShift = 20.0;

    /// <summary>
    ///     Step size for sigmoid midpoint adaptation per training run with cohort signal.
    ///     Small steps ensure gradual convergence without oscillation.
    /// </summary>
    internal const double MidpointAdaptationStep = 3.0;

    /// <summary>
    ///     Multiplicative decay factor applied to the midpoint offset when neither exploration cohort beats control.
    /// </summary>
    internal const double MidpointDecayFactor = 0.98;

    /// <summary>
    ///     Genre similarity threshold below which the soft penalty ramps down. Items above this threshold receive no penalty (multiplier = 1.0).
    /// </summary>
    /// <remarks>
    ///     References the shared constant to stay consistent with <see cref="HeuristicScoringStrategy"/>.
    /// </remarks>
    internal const double GenrePenaltyThreshold = ScoringHelper.DefaultGenrePenaltyThreshold;

    /// <summary>
    ///     Default minimum penalty multiplier for items with zero genre overlap. Items with GenreSimilarity = 0 get score × 0.10 (a 90% penalty).
    /// </summary>
    internal const double DefaultGenrePenaltyFloor = 0.10;

    /// <summary>
    ///     Validation loss (MSE) threshold for full alpha progression. Below this threshold, alpha advances at full sigmoid rate.
    /// </summary>
    internal const double ValidationLossThreshold = 0.30;

    /// <summary>
    ///     Upper bound for soft damping. When validation loss reaches this value (2× threshold), alpha is fully dampened back to DefaultAlphaMin.
    /// </summary>
    internal const double ValidationLossCeiling = ValidationLossThreshold * 2.0;

    /// <summary>Examples needed before neural blending starts. Ensures enough data.</summary>
    internal const int NeuralActivationThreshold = 150;

    /// <summary>
    ///     Maximum fraction of the learned weight (α) that can be re-allocated to the neural strategy.
    /// </summary>
    internal const double NeuralMaxBetaFraction = 0.4;

    /// <summary>
    ///     Starting neural fraction for a per-user model the moment its own example count clears
    ///     <see cref="NeuralActivationThreshold"/>. Unlike the global ramp (which starts at 0 and climbs),
    ///     a data-rich per-user model gets an immediate small contribution so the shared MLP has a real say
    ///     without ever overwhelming the user's own learned weights, then grows toward the shared cap.
    /// </summary>
    internal const double NeuralPerUserBetaFloor = 0.12;

    /// <summary>
    ///     Minimum neural beta below which the neural strategy is deactivated. Prevents infinitesimal floating-point ghost values from keeping the neural path active with no meaningful contribution.
    /// </summary>
    internal const double NeuralBetaMinFloor = 0.01;

    /// <summary>
    ///     Minimum number of metrics snapshots required before trend analysis activates. Below this count, AnalyzeTrend returns InsufficientData.
    /// </summary>
    internal const int TrendMinSnapshots = 5;

    /// <summary>
    ///     Alpha damping factor applied per training round when a degrading trend is detected.
    /// </summary>
    internal const double TrendDegradationDamping = 0.90;

    /// <summary>
    ///     Alpha boost factor applied when an improving trend is detected. The quality factor is multiplied by this value (capped at 1.0) to allow faster alpha progression when the model is consistently improving.
    /// </summary>
    internal const double TrendImprovementBoost = 1.15;

    /// <summary>The trust curve is saturated before this bound; persisted identities stay bounded.</summary>
    internal const int MaxTrackedObservations = 1000;

    /// <summary>
    ///     Cached JSON serializer options for ensemble state persistence. Compact (non-indented) output - the ensemble state file is small (~400 bytes with defaults) and machine-read only, so indentation adds no operational value.
    /// </summary>
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly HeuristicScoringStrategy _heuristic;
    private readonly LearnedScoringStrategy _learned;
    private readonly ILogger? _logger;
    private readonly NeuralScoringStrategy? _neural;
    private readonly bool _ownsNeural;
    private readonly string? _statePath;
    private readonly Lock _syncRoot = new();
    private readonly HashSet<Guid> _observedTrainingIds = [];
    private double _alpha;
    private double _alphaMax;
    private double _alphaMin;
    private double _genrePenaltyFloor;
    private List<MetricsSnapshot> _metricsHistory = [];
    private double _neuralBeta;
    private bool _qualityGateFrozen;
    private double _sigmoidMidpointOffset;
    private int _trainingExampleCount;

    /// <summary>
    ///     Initializes a new instance of the <see cref="EnsembleScoringStrategy" /> class
    ///     with injected sub-strategies for testability and flexibility.
    /// </summary>
    /// <param name="learned">The learned (adaptive ML) sub-strategy.</param>
    /// <param name="heuristic">
    ///     The heuristic (rule-based) sub-strategy. Must be constructed with
    ///     <c>genrePenaltyFloor: 1.0</c> (penalty disabled) because the ensemble applies
    ///     the genre penalty centrally via <see cref="ComputeSoftGenrePenalty"/> after blending.
    ///     Passing a default-configured heuristic (floor 0.10) would cause double-penalization.
    /// </param>
    /// <param name="neural">Optional neural (MLP) sub-strategy. When provided, it is blended in after sufficient training data is available.</param>
    /// <param name="statePath">Optional file path for persisting ensemble state.</param>
    /// <param name="blendBounds">Cohesive blend and genre-penalty bounds; null uses the existing defaults.</param>
    /// <param name="logger">Optional logger for training diagnostics.</param>
    /// <param name="ownsNeural">
    ///     Whether this instance owns the neural sub-strategy's lifetime. When <c>true</c> (the default),
    ///     <see cref="Dispose"/> disposes the neural strategy. Per-user ensembles share ONE global neural
    ///     instance by reference and must pass <c>false</c>, or disposing one per-user ensemble would tear
    ///     down the shared neural (and its <see cref="System.Threading.ReaderWriterLockSlim"/>) for everyone.
    /// </param>
    public EnsembleScoringStrategy(
        LearnedScoringStrategy learned,
        HeuristicScoringStrategy heuristic,
        NeuralScoringStrategy? neural = null,
        string? statePath = null,
        EnsembleBlendBounds? blendBounds = null,
        ILogger? logger = null,
        bool ownsNeural = true)
    {
        ArgumentNullException.ThrowIfNull(learned);
        ArgumentNullException.ThrowIfNull(heuristic);

        // Guard: the heuristic must have its genre penalty disabled (floor = 1.0) because the ensemble applies the penalty centrally via ComputeSoftGenrePenalty after blending.
        if (BitConverter.DoubleToInt64Bits(heuristic.GenrePenaltyFloor) != BitConverter.DoubleToInt64Bits(1.0))
        {
            throw new ArgumentException(
                $"Heuristic sub-strategy must have genrePenaltyFloor=1.0 (penalty disabled) to avoid " +
                $"double-penalization. Got {heuristic.GenrePenaltyFloor:F3}.",
                nameof(heuristic));
        }

        var bounds = blendBounds ?? EnsembleBlendBounds.FromConfiguration(null);
        _alphaMin = Math.Clamp(bounds.AlphaMin, 0.0, 1.0);
        _alphaMax = Math.Clamp(bounds.AlphaMax, _alphaMin, 1.0);
        _genrePenaltyFloor = Math.Clamp(bounds.GenrePenaltyFloor, 0.0, 1.0);
        _alpha = _alphaMin;

        _learned = learned;
        _neural = neural;
        _ownsNeural = ownsNeural;
        _heuristic = heuristic;
        _logger = logger;

        _statePath = string.IsNullOrEmpty(statePath) ? null : statePath;
        TryLoadState();
        TryLoadAcceptedModel();
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="EnsembleScoringStrategy"/> class.
    ///     Convenience constructor that creates sub-strategies internally.
    ///     Kept for backward compatibility and simple usage scenarios.
    /// </summary>
    /// <param name="weightsPath">Optional file path for persisting learned weights.</param>
    /// <param name="alphaMin">Minimum blending factor.</param>
    /// <param name="alphaMax">Maximum blending factor.</param>
    /// <param name="genrePenaltyFloor">Minimum genre penalty multiplier.</param>
    public EnsembleScoringStrategy(
        string? weightsPath = null,
        double alphaMin = DefaultAlphaMin,
        double alphaMax = DefaultAlphaMax,
        double genrePenaltyFloor = DefaultGenrePenaltyFloor)
        : this(
            new LearnedScoringStrategy(weightsPath),
            new HeuristicScoringStrategy(genrePenaltyFloor: 1.0), // disable penalty in sub-strategy
            neural: null,
            statePath: DeriveStatePath(weightsPath),
            blendBounds: new(alphaMin, alphaMax, genrePenaltyFloor))
    {
    }

    /// <summary>
    ///     Detected trend direction from metrics history analysis.
    /// </summary>
    public enum MetricsTrend
    {
        /// <summary>Not enough snapshots for reliable trend detection.</summary>
        InsufficientData,

        /// <summary>Validation loss is decreasing and/or ranking metrics are improving.</summary>
        Improving,

        /// <summary>Metrics are fluctuating within a narrow band.</summary>
        Stable,

        /// <summary>Validation loss is increasing and/or ranking metrics are declining.</summary>
        Degrading
    }

    /// <inheritdoc />
    public string Name => "Ensemble (Adaptive ML + Rules)";

    /// <inheritdoc />
    public string NameKey => "strategyEnsemble";

    /// <summary>
    ///     Gets the current blending factor α (for testing/debugging).
    ///     α = weight of the learned strategy; (1 - α) = weight of the heuristic strategy.
    /// </summary>
    internal double CurrentAlpha
    {
        get
        {
            lock (_syncRoot)
            {
                return _alpha;
            }
        }
    }

    /// <summary>
    ///     Gets the bounded number of distinct observed training identities (replay and contrasts do not add maturity).
    /// </summary>
    internal int TrainingExampleCount
    {
        get
        {
            lock (_syncRoot)
            {
                return _trainingExampleCount;
            }
        }
    }

    /// <summary>
    ///     Gets a value indicating whether alpha progression is currently frozen by the quality gate (for testing/debugging).
    /// </summary>
    internal bool IsQualityGateFrozen
    {
        get
        {
            lock (_syncRoot)
            {
                return _qualityGateFrozen;
            }
        }
    }

    /// <summary>
    ///     Gets the underlying learned strategy (for testing/debugging).
    /// </summary>
    internal LearnedScoringStrategy LearnedStrategy
    {
        get
        {
            lock (_syncRoot)
            {
                return _acceptedLearnedTrainer ?? _learned;
            }
        }
    }

    /// <summary>
    ///     Gets the underlying heuristic strategy (for testing/debugging).
    /// </summary>
    internal HeuristicScoringStrategy HeuristicStrategy => _heuristic;

    /// <summary>
    ///     Gets the underlying neural strategy, if any (for testing/debugging).
    /// </summary>
    internal NeuralScoringStrategy? NeuralStrategy => _neural;

    /// <summary>
    ///     Gets the current neural blending factor β (for testing/debugging).
    ///     β is the fraction of the ML budget allocated to the neural strategy.
    /// </summary>
    internal double CurrentNeuralBeta
    {
        get
        {
            lock (_syncRoot)
            {
                return _neuralBeta;
            }
        }
    }

    /// <summary>
    ///     Gets the trend detected from the current metrics history (for testing/debugging).
    /// </summary>
    internal MetricsTrend LastTrend
    {
        get
        {
            lock (_syncRoot)
            {
                return AnalyzeTrend(_metricsHistory);
            }
        }
    }

    /// <summary>
    ///     Gets the current metrics history count (for testing/debugging).
    /// </summary>
    internal int MetricsHistoryCount
    {
        get
        {
            lock (_syncRoot)
            {
                return _metricsHistory.Count;
            }
        }
    }

    /// <summary>
    ///     Gets the current adaptive sigmoid midpoint offset (for testing/debugging). Negative values shift the midpoint earlier (ML trusted sooner), positive values shift it later (more conservative).
    /// </summary>
    internal double SigmoidMidpointOffset
    {
        get
        {
            lock (_syncRoot)
            {
                return _sigmoidMidpointOffset;
            }
        }
    }

    /// <summary>
    ///     Gets the effective sigmoid midpoint (default + adaptive offset) for testing/debugging.
    /// </summary>
    internal double EffectiveSigmoidMidpoint => DefaultSigmoidMidpoint + SigmoidMidpointOffset;

    /// <summary>
    ///     Captures a coherent immutable snapshot of the ensemble's live internal state under a single lock.
    ///     Reading the per-field getters individually would each take <c>_syncRoot</c> separately and risk a torn
    ///     read across fields; this method reads every field in one lock acquisition. Purely diagnostic - it never
    ///     mutates state or triggers persistence.
    /// </summary>
    /// <param name="inputDerivationVersion">The scored input contract; null reports the retained model's own cohort without claiming current-input compatibility.</param>
    /// <returns>A coherent model/cohort diagnostic snapshot; API serving explicitly requests current inputs.</returns>
    internal EnsembleDiagnostics GetDiagnosticsSnapshot(int? inputDerivationVersion = null)
    {
        lock (_syncRoot)
        {
            var neuralSchema = GetNeuralSchema();
            var inputVersion = inputDerivationVersion ?? _acceptedPrediction?.FeatureDerivationVersion ?? 0;
            return new EnsembleDiagnostics
            {
                Alpha = _alpha,
                NeuralBeta = _neuralBeta,
                QualityGateFrozen = _qualityGateFrozen,
                SigmoidMidpointOffset = _sigmoidMidpointOffset,
                EffectiveSigmoidMidpoint = DefaultSigmoidMidpoint + _sigmoidMidpointOffset,
                Trend = AnalyzeTrend(_metricsHistory),
                TrainingExampleCount = _trainingExampleCount,
                MetricsHistoryCount = _metricsHistory.Count,
                AlphaMin = _alphaMin,
                AlphaMax = _alphaMax,
                NeuralEnabled = _independentAdmissionEnabled ? _acceptedPrediction?.Neural is not null : _neural is not null,
                NeuralModelVersion = neuralSchema?.Version,
                NeuralInputFeatureCount = neuralSchema?.InputCount,
                NeuralFeatures = neuralSchema.HasValue ? ModelInputFeatures.Names(neuralSchema.Value.InputCount) : [],
                AdmittedAlpha = FeatureDerivationContract.IsCompatible(inputVersion, _acceptedPrediction?.FeatureDerivationVersion ?? 0) ? _acceptedPrediction?.Resolve(_alphaMax).Alpha : 0,
                AdmittedNeuralBeta = FeatureDerivationContract.IsCompatible(inputVersion, _acceptedPrediction?.FeatureDerivationVersion ?? 0) ? _acceptedPrediction?.Resolve(_alphaMax).Beta : 0,
                AllowsExploration = !_independentAdmissionEnabled,
                ModelRevision = _acceptedBundle?.Revision ?? 0,
                ValidationLevel = GetOperatingValidationLevel(),
                ModelFeatureDerivationVersion = _acceptedPrediction?.FeatureDerivationVersion ?? 0,
                InputFeatureDerivationVersion = inputVersion,
                HasOwnOperatingModel = HasOwnOperatingModel,
                AdmissionReason = _lastAdmission?.Reason,
                IndependentAdmissionReason = _lastAdmission?.ProvisionalServing?.IndependentReason ?? _lastAdmission?.Reason,
                ProvisionalCalibrationLoss = _lastAdmission?.ProvisionalServing?.SelectedCalibration.MixtureLoss,
                ProvisionalLearnedCalibrationLoss = _lastAdmission?.ProvisionalServing?.SelectedCalibration.LearnedLoss,
                ProvisionalNeuralCalibrationLoss = _lastAdmission?.ProvisionalServing?.SelectedCalibration.NeuralLoss,
                ProvisionalHeuristicCalibrationLoss = _lastAdmission?.ProvisionalServing?.SelectedCalibration.HeuristicLoss,
                ProvisionalIncumbentCalibrationLoss = _lastAdmission?.ProvisionalServing?.SelectedCalibration.IncumbentLoss,
                ProvisionalAttemptedCalibrationLoss = _lastAdmission?.ProvisionalServing?.AttemptedCalibration.MixtureLoss,
                ProvisionalAttemptedLearnedShare = _lastAdmission?.ProvisionalServing?.AttemptedMixture.Learned,
                ProvisionalAttemptedNeuralShare = _lastAdmission?.ProvisionalServing?.AttemptedMixture.Neural,
                ProvisionalFrozenMixtureCalibrationLoss = _lastAdmission?.ProvisionalServing?.FrozenIncumbentCalibration?.MixtureLoss,
                ProvisionalFrozenMixtureLearnedShare = _lastAdmission?.ProvisionalServing?.FrozenIncumbentMixture?.Learned,
                ProvisionalFrozenMixtureNeuralShare = _lastAdmission?.ProvisionalServing?.FrozenIncumbentMixture?.Neural,
                CalibrationTitleCount = _lastAdmission?.Evidence.CalibrationTitles ?? 0,
                AcceptanceTitleCount = _lastAdmission?.Evidence.AcceptanceTitles ?? 0,
                CandidateValidationLoss = _lastAdmission?.Utility.CandidateLoss
            };
        }
    }

    private (int Version, int InputCount)? GetNeuralSchema()
    {
        if (_independentAdmissionEnabled)
        {
            return _acceptedPrediction?.Neural is { } prediction ? (prediction.Version, NeuralScoringStrategy.PredictionSnapshot.InputCount) : null;
        }

        return _neural?.GetSchemaInfo();
    }

    /// <summary>
    ///     Updates the alpha bounds and genre-penalty floor from the current plugin configuration without requiring a server restart.
    /// </summary>
    /// <param name="alphaMin">New minimum blending factor.</param>
    /// <param name="alphaMax">New maximum blending factor.</param>
    /// <param name="genrePenaltyFloor">New minimum genre-penalty multiplier.</param>
    public void Reconfigure(double alphaMin, double alphaMax, double genrePenaltyFloor)
    {
        var newMin = Math.Clamp(alphaMin, 0.0, 1.0);
        var newMax = Math.Clamp(alphaMax, newMin, 1.0);
        var newFloor = Math.Clamp(genrePenaltyFloor, 0.0, 1.0);

        lock (_syncRoot)
        {
            if (!ScoringHelper.SameConfigurationValue(_alphaMin, newMin) || !ScoringHelper.SameConfigurationValue(_alphaMax, newMax) || !ScoringHelper.SameConfigurationValue(_genrePenaltyFloor, newFloor))
            {
                _configurationRevision++;
            }

            _alphaMin = newMin;
            _alphaMax = newMax;
            _genrePenaltyFloor = newFloor;
            _alpha = Math.Clamp(_alpha, newMin, newMax);
        }
    }

    /// <summary>Pins one coherent serving model, mixture and metadata priors for a complete ranking pass.</summary>
    /// <param name="alphaOffset">The captured cohort offset; independently accepted mixtures remain unchanged.</param>
    /// <returns>Resource-free immutable predictions and their own detached feature means.</returns>
    internal ServingSnapshot CaptureServingSnapshot(double alphaOffset = 0)
    {
        lock (_syncRoot)
        {
            var floor = _genrePenaltyFloor;
            var maximum = _alphaMax;
            var prediction = _acceptedPrediction;
            var learned = prediction?.Learned ?? _learned.CapturePredictionSnapshot();
            var means = learned.ExportParameters().FeatureMeans;
            var score = CapturePinnedScore(prediction, learned, alphaOffset, maximum, floor, out var components);
            return new ServingSnapshot(new ServingScorer(score, Name, NameKey, floor, components.Learned, components.Neural), means is null ? null : Array.AsReadOnly(means));
        }
    }

    /// <summary>Captures the pinned score function for one complete ranking pass from the accepted prediction or the current blend coordinates.</summary>
    /// <param name="prediction">The accepted prediction, when one is participating in serving.</param>
    /// <param name="learned">The learned predictor snapshot used by the independent blend.</param>
    /// <param name="alphaOffset">The captured cohort offset; independently accepted mixtures remain unchanged.</param>
    /// <param name="maximum">The captured alpha maximum used by an accepted prediction.</param>
    /// <param name="floor">The captured genre-penalty floor.</param>
    /// <param name="components">Component-specific preprocessing and participation from these exact predictors; absent or zero-share components remain null.</param>
    /// <returns>A resource-free score function bound to one coherent serving configuration.</returns>
    private Func<CandidateFeatures, double> CapturePinnedScore(AcceptedPrediction? prediction, LearnedScoringStrategy.PredictionSnapshot learned, double alphaOffset, double maximum, double floor, out (ServingComponent? Learned, ServingComponent? Neural) components)
    {
        if (prediction is not null)
        {
            components = CaptureAcceptedComponents(prediction, maximum);
            return features => prediction.Score(features, maximum, floor);
        }

        var alpha = _qualityGateFrozen ? 0 : _alpha;
        if (Math.Abs(alphaOffset) >= 1e-10)
        {
            alpha = ResolveOffsetAlpha(alphaOffset);
        }

        var beta = _neural is null ? 0 : _neuralBeta;
        var neural = alpha > 0 && beta > 0 ? _neural?.CapturePredictionSnapshot() : null;
        components = (alpha > 0 && beta < 1 ? new ServingComponent(learned.ModelInputPolicyVersion, 0, learned.InputFeatureCount) : null,
            neural is not null ? new ServingComponent(neural.ModelInputPolicyVersion, neural.FeatureDerivationVersion, NeuralScoringStrategy.PredictionSnapshot.InputCount) : null);
        return features => alpha > 0 && FeatureDerivationContract.IsCompatible(features.FeatureDerivationVersion, 0)
            ? ComputePinnedBlendedScore(features, learned, neural, alpha, beta, floor)
            : ScoringHelper.ComputeContextualScore(HeuristicScoringStrategy.ScoreRaw(features), features, floor);
    }

    private static (ServingComponent? Learned, ServingComponent? Neural) CaptureAcceptedComponents(AcceptedPrediction prediction, double maximum)
    {
        var mixture = prediction.Resolve(maximum);
        return (mixture.Learned > 0 ? new ServingComponent(prediction.Learned.ModelInputPolicyVersion, prediction.FeatureDerivationVersion, prediction.Learned.InputFeatureCount) : null,
            mixture.Neural > 0 && prediction.Neural is { } neural ? new ServingComponent(neural.ModelInputPolicyVersion, neural.FeatureDerivationVersion, NeuralScoringStrategy.PredictionSnapshot.InputCount) : null);
    }

    /// <inheritdoc />
    public double Score(CandidateFeatures features)
    {
        ArgumentNullException.ThrowIfNull(features);
        if (TryScoreAccepted(features, out var acceptedScore))
        {
            return acceptedScore;
        }

        // Snapshot blending factors atomically - sub-strategies handle their own thread safety.
        double alpha;
        double beta;
        double floor;
        lock (_syncRoot)
        {
            alpha = _qualityGateFrozen ? 0.0 : _alpha;
            beta = _neuralBeta;
            floor = _genrePenaltyFloor;
        }

        // Score calls are outside the lock to avoid nested locking (each sub-strategy
        // has its own internal lock) and to allow parallel scoring across threads.
        return ComputeBlendedScore(features, alpha, beta, floor);
    }

    /// <summary>
    ///     Blends the learned, neural, and heuristic sub-strategy scores using the supplied,
    ///     already-snapshotted factors and applies the genre penalty. Callers snapshot alpha/beta/floor
    ///     under the sync root first, then invoke this outside the lock so sub-strategy scoring can run
    ///     in parallel; centralizing the blend keeps the offset and non-offset paths byte-identical.
    /// </summary>
    /// <param name="features">The pre-computed feature signals for the candidate.</param>
    /// <param name="alpha">The snapshotted heuristic/ML blend factor.</param>
    /// <param name="beta">The snapshotted learned/neural blend factor.</param>
    /// <param name="floor">The snapshotted genre-penalty floor.</param>
    /// <returns>A score between 0.0 and 1.0, where higher means more recommended.</returns>
    private double ComputeBlendedScore(CandidateFeatures features, double alpha, double beta, double floor)
    {
        if (!FeatureDerivationContract.IsCompatible(features.FeatureDerivationVersion, 0))
        {
            alpha = 0;
        }

        var heuristicScore = HeuristicScoringStrategy.ScoreRaw(features);
        if (alpha <= 0.0)
        {
            return ScoringHelper.ComputeContextualScore(heuristicScore, features, floor);
        }

        var learnedScore = _learned.Score(features);

        double mlScore;
        if (_neural is not null && beta > 0)
        {
            var neuralScore = _neural.Score(features);
            // Split ML budget between learned and neural: β goes to neural, (1-β) stays with learned
            mlScore = ((1.0 - beta) * learnedScore) + (beta * neuralScore);
        }
        else
        {
            mlScore = learnedScore;
        }

        var blendedScore = (alpha * mlScore) + ((1.0 - alpha) * heuristicScore);
        return ScoringHelper.ComputeContextualScore(blendedScore, features, floor);
    }

    /// <summary>
    ///     Scores a candidate with an alpha offset applied for cohort-based exploration. The offset is added to the current alpha and clamped to [αMin, αMax].
    /// </summary>
    /// <param name="features">The pre-computed feature signals for the candidate.</param>
    /// <param name="alphaOffset">The alpha offset from the strategy selector (can be positive or negative).</param>
    /// <returns>A score between 0.0 and 1.0, where higher means more recommended.</returns>
    internal double ScoreWithOffset(CandidateFeatures features, double alphaOffset)
    {
        if (TryScoreAccepted(features, out var acceptedScore))
        {
            return acceptedScore;
        }

        // Fast path: no offset means standard scoring
        if (Math.Abs(alphaOffset) < 1e-10)
        {
            return Score(features);
        }

        double alpha;
        double beta;
        double floor;
        lock (_syncRoot)
        {
            alpha = ResolveOffsetAlpha(alphaOffset);
            beta = _neuralBeta;
            floor = _genrePenaltyFloor;
        }

        return ComputeBlendedScore(features, alpha, beta, floor);
    }

    /// <summary>
    ///     Scores a candidate with explanation and an alpha offset for cohort-based exploration.
    /// </summary>
    /// <param name="features">The pre-computed feature signals for the candidate.</param>
    /// <param name="alphaOffset">The alpha offset from the strategy selector.</param>
    /// <returns>A detailed score explanation including per-feature contributions.</returns>
    internal ScoreExplanation ScoreWithExplanationAndOffset(CandidateFeatures features, double alphaOffset)
    {
        if (CaptureAcceptedExplanationScore() is { } acceptedScore)
        {
            return ScoringHelper.BuildMarginalExplanation(features, acceptedScore, Name);
        }

        // Fast path: no offset means standard scoring
        if (Math.Abs(alphaOffset) < 1e-10)
        {
            return ScoreWithExplanation(features);
        }

        double alpha;
        double beta;
        double floor;
        lock (_syncRoot)
        {
            alpha = ResolveOffsetAlpha(alphaOffset);
            beta = _neuralBeta;
            floor = _genrePenaltyFloor;
        }

        return ComputeBlendedExplanation(features, alpha, beta, floor);
    }

    /// <summary>Resolves exploration under the caller's state lock; frozen fits ignore all offsets.</summary>
    /// <param name="offset">The requested exploration adjustment.</param>
    /// <returns>The effective ML blend.</returns>
    private double ResolveOffsetAlpha(double offset)
        => EnsembleDiagnostics.ResolveEffectiveAlpha(_alpha, offset, _alphaMin, _alphaMax, _qualityGateFrozen);

    /// <inheritdoc />
    public ScoreExplanation ScoreWithExplanation(CandidateFeatures features)
    {
        ArgumentNullException.ThrowIfNull(features);
        if (CaptureAcceptedExplanationScore() is { } acceptedScore)
        {
            return ScoringHelper.BuildMarginalExplanation(features, acceptedScore, Name);
        }

        // Snapshot blending factors atomically - sub-strategies handle their own thread safety.
        double alpha;
        double beta;
        double floor;
        lock (_syncRoot)
        {
            alpha = _qualityGateFrozen ? 0.0 : _alpha;
            beta = _neuralBeta;
            floor = _genrePenaltyFloor;
        }

        // Score calls are outside the lock to allow parallel scoring across threads.
        return ComputeBlendedExplanation(features, alpha, beta, floor);
    }

    /// <summary>
    ///     Blends the learned, neural, and heuristic sub-strategy explanations using the supplied,
    ///     already-snapshotted factors, applies the genre penalty, and resolves the dominant signal.
    ///     Callers snapshot alpha/beta/floor under the sync root first, then invoke this outside the lock;
    ///     centralizing the blend keeps the offset and non-offset explanation paths byte-identical.
    /// </summary>
    /// <param name="features">The pre-computed feature signals for the candidate.</param>
    /// <param name="alpha">The snapshotted heuristic/ML blend factor.</param>
    /// <param name="beta">The snapshotted learned/neural blend factor.</param>
    /// <param name="floor">The snapshotted genre-penalty floor.</param>
    /// <returns>A detailed score explanation including per-feature contributions.</returns>
    private ScoreExplanation ComputeBlendedExplanation(CandidateFeatures features, double alpha, double beta, double floor)
    {
        if (!FeatureDerivationContract.IsCompatible(features.FeatureDerivationVersion, 0))
        {
            alpha = 0;
        }

        if (features.ContentFitSupport is > 0 || features.AudienceMismatch is > 0 || features.CollectionContinuationSupport is > 0 || features.ContentFamilyMismatch is > 0)
        {
            var contextual = ScoringHelper.BuildMarginalExplanation(features, CaptureContextualScore(alpha, beta, floor), Name);
            contextual.GenrePenaltyMultiplier = ScoringHelper.ComputeGenrePenalty(features, floor);
            return contextual;
        }

        if (alpha <= 0.0)
        {
            var raw = _heuristic.ScoreWithExplanation(features);
            var fallback = ApplyExplanationPenalty(raw, features, floor);
            fallback.StrategyName = Name;
            return fallback;
        }

        var learnedExplanation = _learned.ScoreWithExplanation(features);
        var heuristicExplanation = _heuristic.ScoreWithExplanation(features);

        // When neural is active and beta > 0, blend learned + neural into an ML explanation first, then blend the ML explanation with heuristic.
        ScoreExplanation mlExplanation;
        if (_neural is not null && beta > 0)
        {
            var neuralExplanation = _neural.ScoreWithExplanation(features);
            // Blend learned + neural: result = (1-β) × learned + β × neural
            mlExplanation = learnedExplanation.Blend(neuralExplanation, beta);
        }
        else
        {
            mlExplanation = learnedExplanation;
        }

        // Blend heuristic + ML: result = (1-α) × heuristic + α × ML
        var blended = heuristicExplanation.Blend(mlExplanation, alpha);
        var result = ApplyExplanationPenalty(blended, features, floor);

        result.StrategyName = Name;
        result.DominantSignal = ResolveDominantSignal(result);

        return result;
    }

    private Func<CandidateFeatures, double> CaptureContextualScore(double alpha, double beta, double floor)
    {
        if (alpha <= 0)
        {
            return features => ScoringHelper.ComputeContextualScore(HeuristicScoringStrategy.ScoreRaw(features), features, floor);
        }

        var learned = _learned.CapturePredictionSnapshot();
        var capturedBeta = _neural is not null ? beta : 0;
        var neural = capturedBeta > 0 ? _neural?.CapturePredictionSnapshot() : null;
        return features => ComputePinnedBlendedScore(features, learned, neural, alpha, capturedBeta, floor);
    }

    private static double ComputePinnedBlendedScore(
        CandidateFeatures features,
        LearnedScoringStrategy.PredictionSnapshot learned,
        NeuralScoringStrategy.PredictionSnapshot? neural,
        double alpha,
        double beta,
        double floor)
    {
        var heuristicScore = HeuristicScoringStrategy.ScoreRaw(features);
        var learnedScore = learned.Score(features);
        var mlScore = beta > 0
            ? ((1 - beta) * learnedScore) + (beta * (neural?.Score(features) ?? ScoringHelper.NaNFallbackScore))
            : learnedScore;
        return ScoringHelper.ComputeContextualScore((alpha * mlScore) + ((1 - alpha) * heuristicScore), features, floor);
    }

    private static ScoreExplanation ApplyExplanationPenalty(ScoreExplanation raw, CandidateFeatures features, double floor)
    {
        var penalty = ScoringHelper.ComputeGenrePenalty(features, floor);
        var result = raw.WithPenalty(penalty);
        if (raw.ContributionsAreMarginalEffects)
        {
            var counterfactualPenalty = features.HasGenreEvidence ? floor : 1.0;
            result.GenreContribution = result.FinalScore - ((raw.FinalScore - raw.GenreContribution) * counterfactualPenalty);
            result.DominantSignal = ResolveDominantSignal(result);
        }

        return result;
    }

    private static string ResolveDominantSignal(ScoreExplanation explanation)
        => ScoreExplanation.DetermineDominantSignal(
            explanation.GenreContribution,
            explanation.CollaborativeContribution,
            explanation.RatingContribution,
            explanation.UserRatingContribution,
            explanation.RecencyContribution,
            explanation.YearProximityContribution,
            explanation.InteractionContribution,
            explanation.PeopleContribution,
            explanation.StudioContribution,
            explanation.FranchiseContribution,
            explanation.CollectionProgressionContribution,
            explanation.PopularityContribution);

    /// <summary>
    ///     Delegates training to the learned strategy and updates the blending factor.
    /// </summary>
    /// <param name="examples">Training examples with features and labels.</param>
    /// <returns>True if training was performed, false if insufficient data.</returns>
    public bool Train(IReadOnlyList<TrainingExample> examples) => Train(examples, heldOutForMetrics: null);

    /// <inheritdoc />
    public bool Train(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample>? heldOutForMetrics)
        => Train(examples, heldOutForMetrics, trainNeural: true);

    /// <summary>
    ///     Trains the learned sub-strategy and, when <paramref name="trainNeural"/> is true, the neural
    ///     sub-strategy, then updates this ensemble's blend factors.
    /// </summary>
    /// <remarks>
    ///     Per-user ensembles pass <c>trainNeural: false</c>: the neural MLP is trained once on the global
    ///     pooled set (it needs the large pool to avoid overfitting), while each per-user ensemble only fits
    ///     its own linear learned weights and doses the shared MLP via its own β. β still updates here off the
    ///     shared neural's last validation loss, so a data-poor user gets β≈0 and a power user ramps up.
    /// </remarks>
    /// <param name="examples">Training examples with features and labels.</param>
    /// <param name="heldOutForMetrics">Optional held-out slice for ranking-metric computation.</param>
    /// <param name="trainNeural">Whether to (re)train the neural sub-strategy on these examples.</param>
    /// <returns>True if learned training was performed, false if insufficient data.</returns>
    public bool Train(
        IReadOnlyList<TrainingExample> examples,
        IReadOnlyList<TrainingExample>? heldOutForMetrics,
        bool trainNeural)
    {
        ArgumentNullException.ThrowIfNull(examples);
        if (_independentAdmissionEnabled)
        {
            return TrainValidated(examples, heldOutForMetrics ?? [], trainNeural);
        }

        examples = TrainingMath.FilterEffectiveExamples(examples, DateTime.UtcNow, LearnedScoringStrategy.MinSampleWeight);
        var result = ((ITrainableStrategy)_learned).Train(examples, heldOutForMetrics);

        // Train the neural strategy only when this ensemble owns that responsibility (the global ensemble).
        // Per-user ensembles share one globally-trained MLP and must not re-fit it on a single user's slice.
        // The _ownsNeural check is what enforces this: the two-argument Train overload delegates with
        // trainNeural: true, so without it a per-user ensemble passed through that overload would overwrite
        // the shared MLP with one user's examples.
        var neuralTrained = trainNeural
            && _ownsNeural
            && _neural is not null
            && ((ITrainableStrategy)_neural).Train(examples, heldOutForMetrics);

        if (result)
        {
            // Check validation loss quality gate
            var validationLoss = _learned.LastValidationLoss;
            var qualityFactor = TrainingMath.QualityFactor(validationLoss, _learned.LastBaselineValidationLoss);
            var qualityGatePassed = qualityFactor > 0.0;
            var observedIds = examples.Where(example => example.IsObserved).Select(example => example.ObservationId).Distinct().ToArray();
            var stableObservedIds = examples.Where(example => example.IsObserved && example.HasStableObservationId && example.ObservationId != Guid.Empty)
                .Select(example => example.ObservationId).Distinct().ToArray();
            MetricsTrend trend;
            lock (_syncRoot)
            {
                UpdateObservedMaturity(stableObservedIds);

                // Compute the target alpha from the sigmoid curve using the adaptive midpoint.
                // The midpoint offset is adjusted by ApplyCohortFeedback based on cohort watch-rates.
                var effectiveMidpoint = DefaultSigmoidMidpoint + _sigmoidMidpointOffset;
                var sigmoidAlpha = ComputeSigmoidAlpha(_trainingExampleCount, effectiveMidpoint, _alphaMin, _alphaMax);

                UpdateAlphaFromQualityGate(qualityFactor, sigmoidAlpha);

                UpdateNeuralBeta(neuralTrained, observedIds.Length);

                RecordMetricsSnapshot(validationLoss, examples.Count);

                // Analyze trend from the updated history
                trend = AnalyzeTrend(_metricsHistory);

                ApplyTrendAdjustments(trend, qualityFactor);
            }

            if (_logger is not null && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Training complete: examples={ExampleCount}, valLoss={ValidationLoss:F6}, P@{K}={PrecisionAtK:F3}, R@{K2}={RecallAtK:F3}, NDCG@{K3}={NdcgAtK:F3}, qualityGate={QualityGate}, alpha={Alpha:F4}, neuralBeta={NeuralBeta:F4}, trend={Trend}",
                    examples.Count,
                    validationLoss,
                    RankingMetrics.DefaultK,
                    _learned.LastPrecisionAtK,
                    RankingMetrics.DefaultK,
                    _learned.LastRecallAtK,
                    RankingMetrics.DefaultK,
                    _learned.LastNdcgAtK,
                    qualityGatePassed ? "passed" : "dampened",
                    _alpha,
                    _neuralBeta,
                    trend);
            }

            // Refresh the persisted blend state (which carries the last-trained timestamp) only when the
            // learned weights were durably saved. If the weights write failed, stamping a fresh time here would
            // leave the old weights on disk looking freshly trained, so the idle sweep would keep a model that
            // was never actually persisted. Leaving the previous state untouched keeps the timestamp honest.
            if (_learned.LastWeightsSaveSucceeded)
            {
                TrySaveState();
            }
            else if (_logger is not null && _logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning("Skipping ensemble state save because the learned weights were not persisted this run.");
            }
        }
        else
        {
            // Learned training failed (insufficient data).
            lock (_syncRoot)
            {
                RecordColdStartPlaceholder(examples.Count);

                DecayNeuralBetaOnFailure();
            }

            // Both operations inside the lock always mutate state, so a save is always required.
            TrySaveState();
        }

        return result;
    }

    /// <summary>Updates bounded unique-observation maturity. The caller holds <c>_syncRoot</c>.</summary>
    /// <param name="observedIds">Distinct observed identities in first-occurrence order.</param>
    private void UpdateObservedMaturity(Guid[] observedIds)
    {
        foreach (var id in observedIds)
        {
            if (_observedTrainingIds.Count >= MaxTrackedObservations)
            {
                break;
            }

            _observedTrainingIds.Add(id);
        }

        _trainingExampleCount = _observedTrainingIds.Count;
    }

    /// <summary>
    ///     Updates _alpha and the quality-gate freeze flag from the sigmoid target. Caller must hold _syncRoot.
    /// </summary>
    private void UpdateAlphaFromQualityGate(double qualityFactor, double sigmoidAlpha)
    {
        _alpha = _alphaMin + ((sigmoidAlpha - _alphaMin) * qualityFactor);
        _qualityGateFrozen = qualityFactor <= 0.0;
    }

    /// <summary>
    ///     Updates the neural blending factor β via the activation ramp / decay logic. Caller must hold _syncRoot.
    /// </summary>
    private void UpdateNeuralBeta(bool neuralTrained, int examplesThisRound)
    {
        // A per-user ensemble (ownsNeural:false) never fits the shared MLP, so it cannot judge the MLP from
        // its own training. It instead doses the globally-trained-and-validated MLP by its OWN example count:
        // the MLP carries only universal non-linearities (no per-user taste), so the global validation is a
        // valid statement about its quality, while how much to blend scales with this user's data maturity.
        // Basing the ramp on the per-run count (not the accumulated total) is what keeps a data-poor user,
        // whose count never reaches the threshold, from ever activating neural.
        if (!_ownsNeural)
        {
            UpdatePerUserNeuralBeta(examplesThisRound);
            return;
        }

        // Update neural beta: blend neural in after NeuralActivationThreshold using a sigmoid ramp from 0 to NeuralMaxBetaFraction.
        if (_neural is not null && neuralTrained && _trainingExampleCount >= NeuralActivationThreshold)
        {
            var neuralValidationLoss = _neural.LastValidationLoss;
            var neuralQualityOk = TrainingMath.QualityFactor(neuralValidationLoss, _neural.LastBaselineValidationLoss) > 0.0;

            if (neuralQualityOk)
            {
                // Linear ramp from activation threshold over next 100 examples
                var progress = Math.Clamp(
                    (_trainingExampleCount - NeuralActivationThreshold) / 100.0,
                    0.0,
                    1.0);
                var rampTarget = NeuralMaxBetaFraction * progress;
                _neuralBeta = Math.Max(_neuralBeta, rampTarget);
            }
            else
            {
                // Neural not generalizing well - reduce its influence.
                // Apply floor to avoid infinitesimal ghost values.
                _neuralBeta *= 0.5;
                if (_neuralBeta < NeuralBetaMinFloor)
                {
                    _neuralBeta = 0.0;
                }
            }
        }
        else if (_neural is not null && !neuralTrained && _neuralBeta > 0)
        {
            // Neural strategy failed to train this round while learned succeeded -
            // decay β to avoid stale influence, analogous to the learned-failure branch.
            _neuralBeta *= 0.5;
            if (_neuralBeta < NeuralBetaMinFloor)
            {
                _neuralBeta = 0.0;
            }
        }
    }

    /// <summary>
    ///     Doses the shared MLP for a per-user model from that user's own example count, mirroring how the
    ///     global path in <see cref="UpdateNeuralBeta"/> nudges beta rather than reassigning it. A user who has
    ///     never reached the activation threshold keeps the MLP fully off. Once a richer round has activated it,
    ///     a later sub-threshold round holds the established beta rather than resetting it. At or above the
    ///     threshold the target is a floor (so a data-rich user gets an immediate but modest neural say) ramping
    ///     toward the shared cap over the next 100 examples, and beta only ever climbs toward that target, so a
    ///     run where this user's count dips does not yank the contribution back down. When the globally trained
    ///     MLP is not generalizing this round, beta is halved rather than reset, so one transient bad global loss
    ///     does not blank out a user's neural say only to snap it back next run. Gated on the GLOBAL MLP's
    ///     validation quality, since the per-user model never trains the MLP itself. Caller must hold _syncRoot.
    /// </summary>
    /// <param name="userExampleCount">Distinct observed identities in this user's current run (n_u), excluding contrasts and replay duplicates.</param>
    private void UpdatePerUserNeuralBeta(int userExampleCount)
    {
        if (_neural is null)
        {
            _neuralBeta = 0.0;
            return;
        }

        var neuralValidationLoss = _neural.LastValidationLoss;
        var globalNeuralQualityOk = TrainingMath.QualityFactor(neuralValidationLoss, _neural.LastBaselineValidationLoss) > 0.0;

        if (!globalNeuralQualityOk)
        {
            // The globally trained MLP is not generalizing this round. Decay toward zero the same way the
            // global path does, so a single bad run only dampens the contribution instead of erasing it.
            // The cutoff is the tiny ghost floor, not the per-user activation floor: halving against the
            // activation floor would snap any freshly activated beta (which starts at that floor) straight to
            // zero on the first bad round, which is the erase behaviour this branch exists to avoid.
            _neuralBeta *= 0.5;
            if (_neuralBeta < NeuralBetaMinFloor)
            {
                _neuralBeta = 0.0;
            }

            return;
        }

        // A lean round may retain a previously earned beta, but never bypass failed shared-model quality.
        if (userExampleCount < NeuralActivationThreshold)
        {
            return;
        }

        // Target: the floor the moment the user clears the threshold, climbing to the cap over 100 more
        // examples. The cap keeps the user's own learned weights and the heuristic dominant. Take the max so
        // beta rises toward the target but never drops on a run where n_u happens to be lower.
        var progress = Math.Clamp(
            (userExampleCount - NeuralActivationThreshold) / 100.0,
            0.0,
            1.0);
        var rampTarget = NeuralPerUserBetaFloor + ((NeuralMaxBetaFraction - NeuralPerUserBetaFloor) * progress);
        _neuralBeta = Math.Max(_neuralBeta, rampTarget);
    }

    /// <summary>
    ///     Appends a real (successful-training) metrics snapshot and trims history. Caller must hold _syncRoot.
    /// </summary>
    /// <param name="validationLoss">The held-out validation loss for this training round.</param>
    /// <param name="exampleCount">The number of examples this training round saw.</param>
    /// <param name="utility">Actual independently evaluated mixture metrics, or null for legacy fitting.</param>
    private void RecordMetricsSnapshot(double validationLoss, int exampleCount, AdmissionUtility? utility = null)
    {
        var ndcg = utility?.CandidateNdcgAtK ?? double.NaN;
        if (utility is null && double.IsFinite(_learned.LastBaselineValidationLoss))
        {
            ndcg = _learned.LastNdcgAtK;
        }

        // Record metrics snapshot and analyze trend BEFORE saving state,
        // so trend-driven alpha/beta adjustments are persisted in the same write.
        _metricsHistory.Add(
            new MetricsSnapshot
            {
                Timestamp = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ValidationLoss = validationLoss,
                PrecisionAtK = utility is null ? _learned.LastPrecisionAtK : utility.CandidatePrecisionAtK ?? double.NaN,
                RecallAtK = utility is null ? _learned.LastRecallAtK : utility.CandidateRecallAtK ?? double.NaN,
                NdcgAtK = ndcg,
                ExampleCount = exampleCount
            });
        const int maxHistory = 10;
        if (_metricsHistory.Count > maxHistory)
        {
            _metricsHistory.RemoveRange(0, _metricsHistory.Count - maxHistory);
        }
    }

    /// <summary>
    ///     Applies trend-driven alpha/beta adjustments after the trend is analyzed. Caller must hold _syncRoot.
    /// </summary>
    /// <param name="trend">The detected metrics trend.</param>
    /// <param name="qualityFactor">The validation-loss quality factor from the gate (1.0 when it passed).</param>
    private void ApplyTrendAdjustments(MetricsTrend trend, double qualityFactor)
    {
        // Apply trend-driven alpha/beta adjustments
        if (trend == MetricsTrend.Degrading)
        {
            // Roll alpha back toward heuristic
            _alpha = _alphaMin + ((_alpha - _alphaMin) * TrendDegradationDamping);

            // Also reduce neural influence when trend is degrading
            if (_neuralBeta > 0)
            {
                _neuralBeta *= TrendDegradationDamping;
                if (_neuralBeta < NeuralBetaMinFloor)
                {
                    _neuralBeta = 0.0;
                }
            }
        }
        else if (trend == MetricsTrend.Improving)
        {
            // Faster alpha progression toward the sigmoid target (using adaptive midpoint),
            // scaled by the boosted quality factor so a dampened gate keeps its effect:
            // an improving trend accelerates the climb but never restores the full
            // target the gate just denied.
            var sigmoidTarget = ComputeSigmoidAlpha(
                _trainingExampleCount,
                DefaultSigmoidMidpoint + _sigmoidMidpointOffset,
                _alphaMin,
                _alphaMax);
            _alpha = ApplyImprovementBoost(_alphaMin, sigmoidTarget, qualityFactor);
        }
    }

    /// <summary>
    ///     Computes the boosted alpha for an improving trend: the standard dampened-target
    ///     position, but with the quality factor multiplied by <see cref="TrendImprovementBoost"/>
    ///     and capped at 1.0. A well-generalizing model still climbs at full rate while a
    ///     dampened one keeps its dampening with only modest acceleration, so an improving
    ///     trend can never erase the quality gate the way climbing toward the raw sigmoid
    ///     target would. Pure function so the blend math is directly unit-testable.
    /// </summary>
    /// <param name="alphaMin">The minimum blending factor.</param>
    /// <param name="sigmoidTarget">The sigmoid-curve target alpha.</param>
    /// <param name="qualityFactor">The validation-loss quality factor (1.0 when the gate passed).</param>
    /// <returns>The boosted alpha between <paramref name="alphaMin"/> and <paramref name="sigmoidTarget"/>.</returns>
    internal static double ApplyImprovementBoost(double alphaMin, double sigmoidTarget, double qualityFactor)
    {
        var boostedFactor = Math.Min(1.0, qualityFactor * TrendImprovementBoost);
        return alphaMin + ((sigmoidTarget - alphaMin) * boostedFactor);
    }

    /// <summary>
    ///     Appends a cold-start placeholder metrics snapshot (NaN loss) and trims history. Caller must hold _syncRoot.
    /// </summary>
    private void RecordColdStartPlaceholder(int exampleCount)
    {
        _metricsHistory.Add(
            new MetricsSnapshot
            {
                Timestamp = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ValidationLoss = double.NaN,
                PrecisionAtK = 0.0,
                RecallAtK = 0.0,
                NdcgAtK = 0.0,
                ExampleCount = exampleCount
            });
        const int maxHistory = 10;
        if (_metricsHistory.Count > maxHistory)
        {
            _metricsHistory.RemoveRange(0, _metricsHistory.Count - maxHistory);
        }
    }

    /// <summary>
    ///     Decays the neural blending factor β when learned training fails this round. Caller must hold _syncRoot.
    /// </summary>
    private void DecayNeuralBetaOnFailure()
    {
        if (_neuralBeta > 0)
        {
            // Decay neuralBeta to prevent a stale high value from persisting when the neural strategy may have outdated weights.
            _neuralBeta *= 0.5;
            if (_neuralBeta < NeuralBetaMinFloor)
            {
                _neuralBeta = 0.0;
            }
        }
    }

    /// <summary>
    ///     Applies cohort-based feedback to adapt the sigmoid midpoint. Compares watch-rates across exploration cohorts: if explore-high users watch more recommended items than control, the midpoint shifts down (ML trusted sooner).
    /// </summary>
    /// <param name="previousResults">The recommendation results from the previous run (with Cohort tags).</param>
    /// <param name="watchedItemLookup">
    ///     Per-user lookup of item IDs that were watched since the recommendations were generated.
    ///     Key = userId, Value = set of watched item IDs.
    /// </param>
    internal void ApplyCohortFeedback(
        IReadOnlyList<RecommendationResult> previousResults,
        Dictionary<Guid, HashSet<Guid>> watchedItemLookup)
    {
        if (_independentAdmissionEnabled)
        {
            return;
        }

        // Minimum recommendations per cohort to consider the signal statistically meaningful
        const int minRecsPerCohort = 5;

        var tallies = TallyCohortOutcomes(previousResults, watchedItemLookup);

        // Need sufficient data in control AND at least one exploration cohort
        if (tallies.ControlTotal < minRecsPerCohort)
        {
            return;
        }

        var controlRate = (double)tallies.ControlWatched / tallies.ControlTotal;

        // Check explore-high: if it outperforms control, shift midpoint down (trust ML sooner)
        if (tallies.HighTotal >= minRecsPerCohort
            && TryAdaptMidpoint(
                tallies.HighWatched,
                tallies.HighTotal,
                controlRate,
                -MidpointAdaptationStep,
                "explore-high",
                minRecsPerCohort))
        {
            return;
        }

        // Check explore-low: if it outperforms control, shift midpoint up (more conservative)
        if (tallies.LowTotal >= minRecsPerCohort
            && TryAdaptMidpoint(
                tallies.LowWatched,
                tallies.LowTotal,
                controlRate,
                MidpointAdaptationStep,
                "explore-low",
                minRecsPerCohort))
        {
            return;
        }

        // Reaching this point means either: (a) at least one exploration cohort had enough samples AND lost to control, OR (b) neither exploration cohort had enough samples to be evaluated at all.
        if (tallies.HighTotal < minRecsPerCohort && tallies.LowTotal < minRecsPerCohort)
        {
            return;
        }

        DecayMidpointOffset(controlRate);
    }

    /// <summary>
    ///     Accumulates per-cohort watched/total counters over the previous recommendation results.
    /// </summary>
    /// <param name="previousResults">The previous-run recommendation results.</param>
    /// <param name="watchedItemLookup">Per-user set of item ids watched since generation.</param>
    /// <returns>The per-cohort tallies.</returns>
    private static CohortTallies TallyCohortOutcomes(
        IReadOnlyList<RecommendationResult> previousResults,
        Dictionary<Guid, HashSet<Guid>> watchedItemLookup)
    {
        var tallies = default(CohortTallies);

        foreach (var result in previousResults)
        {
            if (result.Recommendations.Count == 0)
            {
                continue;
            }

            var cohort = result.Cohort ?? "control";
            watchedItemLookup.TryGetValue(result.UserId, out var userWatched);

            foreach (var rec in result.Recommendations)
            {
                var wasWatched = userWatched is not null && userWatched.Contains(rec.ItemId);
                TallyRecommendation(ref tallies, cohort, wasWatched);
            }
        }

        return tallies;
    }

    /// <summary>
    ///     Applies a single recommendation's outcome to the per-cohort counters. Extracted verbatim from the switch body in TallyCohortOutcomes.
    /// </summary>
    /// <param name="tallies">The running per-cohort tallies, mutated in place.</param>
    /// <param name="cohort">The cohort the recommendation belongs to.</param>
    /// <param name="wasWatched">Whether the recommended item was subsequently watched.</param>
    private static void TallyRecommendation(ref CohortTallies tallies, string cohort, bool wasWatched)
    {
        switch (cohort)
        {
            case "explore-high":
                tallies.HighTotal++;
                if (wasWatched)
                {
                    tallies.HighWatched++;
                }

                break;
            case "explore-low":
                tallies.LowTotal++;
                if (wasWatched)
                {
                    tallies.LowWatched++;
                }

                break;
            default:
                tallies.ControlTotal++;
                if (wasWatched)
                {
                    tallies.ControlWatched++;
                }

                break;
        }
    }

    /// <summary>
    ///     Applies a midpoint offset shift when an exploration cohort outperforms control. Extracted verbatim from the explore-high / explore-low branches of ApplyCohortFeedback.
    /// </summary>
    /// <param name="cohortWatched">Watched count for the exploration cohort.</param>
    /// <param name="cohortTotal">Total recommendations for the exploration cohort.</param>
    /// <param name="controlRate">The control cohort's watch rate.</param>
    /// <param name="step">The signed midpoint adaptation step to apply.</param>
    /// <param name="cohortName">The cohort name (for logging).</param>
    /// <param name="minRecsPerCohort">Minimum samples for a meaningful signal.</param>
    /// <returns><c>true</c> when the cohort won and the midpoint was adjusted.</returns>
    private bool TryAdaptMidpoint(
        int cohortWatched,
        int cohortTotal,
        double controlRate,
        double step,
        string cohortName,
        int minRecsPerCohort)
    {
        if (cohortTotal < minRecsPerCohort)
        {
            return false;
        }

        var cohortRate = (double)cohortWatched / cohortTotal;
        if (cohortRate <= controlRate)
        {
            return false;
        }

        lock (_syncRoot)
        {
            _sigmoidMidpointOffset = Math.Clamp(
                _sigmoidMidpointOffset + step,
                -MaxMidpointShift,
                MaxMidpointShift);
        }

        if (_logger is not null && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Cohort feedback: {Cohort} ({CohortRate:P1}) > control ({ControlRate:P1}) → midpoint offset adjusted to {Offset:F1}",
                cohortName,
                cohortRate,
                controlRate,
                _sigmoidMidpointOffset);
        }

        TrySaveState();
        return true;
    }

    /// <summary>
    ///     Applies the mild anti-drift decay to the sigmoid midpoint offset when control is optimal.
    /// </summary>
    /// <param name="controlRate">The control cohort's watch rate (for logging).</param>
    private void DecayMidpointOffset(double controlRate)
    {
        // Control is optimal - no cohort-driven adaptation, but apply a mild decay so a saturated offset from earlier runs drifts back toward the default midpoint over time.
        var decayed = false;
        double decayedOffset;
        lock (_syncRoot)
        {
            if (Math.Abs(_sigmoidMidpointOffset) > 1e-6)
            {
                _sigmoidMidpointOffset *= MidpointDecayFactor;
                decayed = true;
            }

            decayedOffset = _sigmoidMidpointOffset;
        }

        if (decayed)
        {
            TrySaveState();
        }

        if (_logger is not null && _logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Cohort feedback: control ({ControlRate:P1}) is optimal, midpoint offset decayed to {Offset:F2}",
                controlRate,
                decayedOffset);
        }
    }

    /// <summary>
    ///     Computes a soft genre-mismatch penalty that ramps linearly from penaltyFloor (at GenreSimilarity = 0) to 1.0 (at GenreSimilarity >= GenrePenaltyThreshold).
    /// </summary>
    /// <param name="genreSimilarity">The candidate's genre similarity score (0-1).</param>
    /// <param name="penaltyFloor">
    ///     Minimum penalty multiplier (default: <see cref="DefaultGenrePenaltyFloor"/>).
    /// </param>
    /// <returns>A penalty multiplier between <paramref name="penaltyFloor"/> and 1.0.</returns>
    internal static double ComputeSoftGenrePenalty(
        double genreSimilarity,
        double penaltyFloor = DefaultGenrePenaltyFloor)
    {
        return ScoringHelper.ComputeSoftGenrePenalty(genreSimilarity, penaltyFloor);
    }

    /// <summary>
    ///     Computes the blending factor α using a sigmoid function for smooth transitions. Formula: α = αMin + (αMax - αMin) / (1 + e^(-k × (n - midpoint))).
    /// </summary>
    /// <param name="trainingExampleCount">The cumulative number of training examples.</param>
    /// <param name="alphaMin">
    ///     Minimum alpha value (default: <see cref="DefaultAlphaMin"/>).
    /// </param>
    /// <param name="alphaMax">
    ///     Maximum alpha value (default: <see cref="DefaultAlphaMax"/>).
    /// </param>
    /// <returns>A blending factor between <paramref name="alphaMin"/> and <paramref name="alphaMax"/>.</returns>
    internal static double ComputeSigmoidAlpha(
        int trainingExampleCount,
        double alphaMin = DefaultAlphaMin,
        double alphaMax = DefaultAlphaMax)
    {
        return ComputeSigmoidAlpha(trainingExampleCount, DefaultSigmoidMidpoint, alphaMin, alphaMax);
    }

    /// <summary>
    ///     Computes the blending factor α using a sigmoid function with an explicit midpoint.
    ///     Used internally when the adaptive midpoint offset is applied.
    /// </summary>
    /// <param name="trainingExampleCount">The cumulative number of training examples.</param>
    /// <param name="midpoint">The sigmoid midpoint (number of examples for α = midpoint value).</param>
    /// <param name="alphaMin">Minimum alpha value.</param>
    /// <param name="alphaMax">Maximum alpha value.</param>
    /// <returns>A blending factor between <paramref name="alphaMin"/> and <paramref name="alphaMax"/>.</returns>
    internal static double ComputeSigmoidAlpha(
        int trainingExampleCount,
        double midpoint,
        double alphaMin,
        double alphaMax)
    {
        return OperatingMixturePolicy.Maturity(trainingExampleCount, midpoint, alphaMin, alphaMax);
    }

    /// <summary>
    ///     Derives the ensemble state file path from the learned weights path.
    /// </summary>
    private static string? DeriveStatePath(string? weightsPath)
    {
        if (string.IsNullOrEmpty(weightsPath))
        {
            return null;
        }

        var directory = Path.GetDirectoryName(weightsPath);
        if (string.IsNullOrEmpty(directory))
        {
            directory = ".";
        }

        return Path.Join(directory, "ensemble_state.json");
    }

    /// <summary>
    ///     Tries to load persisted ensemble state (alpha, training count, quality gate) from disk.
    /// </summary>
    private void TryLoadState()
    {
        if (string.IsNullOrEmpty(_statePath) || !File.Exists(_statePath))
        {
            return;
        }

        // Guard against corrupted/replaced oversized files before reading into memory.
        // Ensemble state JSON is small (~50 KB with history); a 10 MB ceiling gives ample headroom.
        const long MaxStateFileSizeBytes = 10 * 1024 * 1024;
        if (new FileInfo(_statePath).Length > MaxStateFileSizeBytes)
        {
            _logger?.LogWarning(
                "EnsembleScoringStrategy: State file exceeds {LimitMB}MB. Skipping load.",
                MaxStateFileSizeBytes / (1024 * 1024));
            return;
        }

        try
        {
            var json = File.ReadAllText(_statePath);
            // Use the same SerializerOptions as TrySaveState so a MetricsSnapshot row that was persisted with ValidationLoss = NaN (cold-start placeholder) round-trips cleanly.
            var data = JsonSerializer.Deserialize<EnsembleStateData>(json, SerializerOptions);
            if (data is null)
            {
                return;
            }

            // Schema version guard: if the persisted file was written by an older (or newer) incompatible schema, discard it and start from defaults rather than applying potentially mis-mapped fields that could corrupt runtime state.
            if (data.SchemaVersion != EnsembleStateData.CurrentSchemaVersion)
            {
                _logger?.LogWarning(
                    "EnsembleScoringStrategy: State schema version mismatch (file={FileVersion}, expected={Expected}). Resetting to defaults.",
                    data.SchemaVersion,
                    EnsembleStateData.CurrentSchemaVersion);
                return;
            }

            // Reject only when the state is entirely empty.
            if (data.TrainingExampleCount <= 0 && (data.MetricsHistory is null || data.MetricsHistory.Count == 0))
            {
                return;
            }

            ApplyLoadedState(data);
        }
        catch (IOException ex)
        {
            // Graceful fallback to defaults on I/O error - log for diagnostics
            LogStateFailure("load state", "I/O", ex.HResult);
        }
        catch (UnauthorizedAccessException ex)
        {
            // Graceful fallback to defaults on access denied - log for diagnostics
            LogStateFailure("load state", "access denied", ex.HResult);
        }
        catch (JsonException ex)
        {
            // Graceful fallback to defaults on parse error - log for diagnostics
            LogStateFailure("parse state", "JSON", ex.HResult);
        }
    }

    private void LogStateFailure(string operation, string category, int errorCode)
    {
        // Exceptions can contain personal state paths or JSON field names; log only fixed categories and numeric error codes.
        _logger?.LogWarning("EnsembleScoringStrategy: Failed to {Operation} ({Category}, error {ErrorCode})", operation, category, errorCode);
    }

    /// <summary>
    ///     Applies validated persisted state to the live fields under lock. Extracted verbatim from TryLoadState; the restore rules are unchanged.
    /// </summary>
    /// <param name="data">The validated persisted ensemble state.</param>
    private void ApplyLoadedState(EnsembleStateData data)
    {
        lock (_syncRoot)
        {
            _observedTrainingIds.UnionWith((data.ObservedTrainingIds ?? []).Where(id => id != Guid.Empty).Take(MaxTrackedObservations));
            _trainingExampleCount = _observedTrainingIds.Count;
            _qualityGateFrozen = data.QualityGateFrozen;

            // Restore persisted alpha directly instead of recomputing via sigmoid, so that the quality-gate freeze state is preserved across restarts.
            _alpha = (data.Alpha >= _alphaMin && data.Alpha <= _alphaMax)
                ? data.Alpha
                : ComputeSigmoidAlpha(_trainingExampleCount, _alphaMin, _alphaMax);

            // Restore neural beta only when enough training data exists.
            // Cap to the current ramp ceiling so that a state persisted under an older
            // (lower) NeuralActivationThreshold cannot overshoot the beta value the live
            // ramp would produce at the same example count after a threshold increase.
            if (RestoreNeuralBeta(data) is { } restoredBeta)
            {
                _neuralBeta = restoredBeta;
            }

            // Restore adaptive sigmoid midpoint offset (clamped to valid range).
            if (Math.Abs(data.SigmoidMidpointOffset) <= MaxMidpointShift)
            {
                _sigmoidMidpointOffset = data.SigmoidMidpointOffset;
            }

            if (data.MetricsHistory is { Count: > 0 })
            {
                _metricsHistory = new List<MetricsSnapshot>(data.MetricsHistory);
            }
        }
    }

    /// <summary>
    ///     Resolves the neural beta to restore from persisted state, or null to leave the current value
    ///     untouched. A persisted beta above the current ceiling is discarded (and logged) so the ramp
    ///     restarts from zero rather than overshooting after the ceiling was lowered in an update.
    /// </summary>
    /// <param name="data">The validated persisted ensemble state.</param>
    /// <returns>The beta to assign, or null to keep the current beta.</returns>
    private double? RestoreNeuralBeta(EnsembleStateData data)
    {
        // Persisted blend state cannot make a missing, corrupt or rejected MLP usable. This applies
        // equally to the global owner and per-user ensembles borrowing the shared neural strategy.
        if (_neural?.HasTrainedWeights != true)
        {
            return 0.0;
        }

        if (!_ownsNeural)
        {
            // A per-user model's persisted TrainingExampleCount is the accumulated total, not this user's
            // per-run count, so it cannot gate the restore. Accept any in-range persisted beta as-is; the
            // next training run recomputes it from the real per-user example count via UpdatePerUserNeuralBeta.
            return data.NeuralBeta is >= 0 and <= NeuralMaxBetaFraction ? data.NeuralBeta : 0.0;
        }

        if (_trainingExampleCount >= NeuralActivationThreshold
            && data.NeuralBeta is >= 0 and <= NeuralMaxBetaFraction)
        {
            var rampCeiling = NeuralMaxBetaFraction * Math.Clamp(
                (_trainingExampleCount - NeuralActivationThreshold) / 100.0,
                0.0,
                1.0);
            return Math.Min(data.NeuralBeta, rampCeiling);
        }

        if (data.NeuralBeta is >= 0 and <= NeuralMaxBetaFraction)
        {
            return 0.0;
        }

        if (data.NeuralBeta > NeuralMaxBetaFraction &&
            _logger is not null && _logger.IsEnabled(LogLevel.Information))
        {
            // A persisted NeuralBeta above the current ceiling usually means the ceiling was lowered in an update.
            _logger.LogInformation(
                "EnsembleScoringStrategy: discarded persisted NeuralBeta={PersistedBeta:F3} (exceeds NeuralMaxBetaFraction={Ceiling:F3}). Ramp will restart from 0.",
                data.NeuralBeta,
                NeuralMaxBetaFraction);
        }

        return null;
    }

    /// <summary>
    ///     Tries to persist current ensemble state to disk. Snapshot and serialization are performed under lock to ensure consistency with concurrent Train(IReadOnlyList{TrainingExample}) calls (analogous to LearnedScoringStrategy.TrySaveWeights).
    /// </summary>
    private void TrySaveState()
    {
        if (_independentAdmissionEnabled || string.IsNullOrEmpty(_statePath))
        {
            return;
        }

        try
        {
            using var mutation = Plugin.Instance?.EnterDataMutation(_statePath);
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir) && dir != ".")
            {
                Directory.CreateDirectory(dir);
            }

            // Snapshot and serialize under lock to ensure consistency with concurrent Train() calls
            string json;
            lock (_syncRoot)
            {
                var data = new EnsembleStateData
                {
                    TrainingExampleCount = _trainingExampleCount,
                    ObservedTrainingIds = _observedTrainingIds.ToArray(),
                    Alpha = _alpha,
                    NeuralBeta = _neuralBeta,
                    QualityGateFrozen = _qualityGateFrozen,
                    SigmoidMidpointOffset = _sigmoidMidpointOffset,
                    MetricsHistory = [.. _metricsHistory],
                    UpdatedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                };

                json = JsonSerializer.Serialize(data, SerializerOptions);
            }

            // Use AtomicFile so a transient Windows AV/indexer sharing violation on the
            // final File.Move gets a bounded retry instead of silently dropping the save.
            AtomicFile.WriteAllText(_statePath, json);
        }
        catch (IOException ex)
        {
            // Non-critical - log for diagnostics but don't fail
            LogStateFailure("save state", "I/O", ex.HResult);
        }
        catch (UnauthorizedAccessException ex)
        {
            // Non-critical - log for diagnostics but don't fail
            LogStateFailure("save state", "access denied", ex.HResult);
        }
        catch (JsonException ex)
        {
            // Non-critical - log for diagnostics but don't fail
            LogStateFailure("serialize state", "JSON", ex.HResult);
        }
    }

    /// <summary>
    ///     Analyzes the rolling metrics history to detect training quality trends. Uses linear slope over the last TrendMinSnapshots snapshots.
    /// </summary>
    /// <param name="history">The metrics history snapshots (most recent last).</param>
    /// <returns>The detected trend direction.</returns>
    internal static MetricsTrend AnalyzeTrend(IReadOnlyList<MetricsSnapshot> history)
    {
        // Filter out cold-start placeholder rows (ValidationLoss = NaN) BEFORE selecting the trailing window. A mixed history (e.g.
        var realRows = history.Where(snapshot => snapshot is not null && double.IsFinite(snapshot.ValidationLoss) && double.IsFinite(snapshot.NdcgAtK)).ToList();

        if (realRows.Count < TrendMinSnapshots)
        {
            return MetricsTrend.InsufficientData;
        }

        var startIdx = realRows.Count - TrendMinSnapshots;
        var n = TrendMinSnapshots;
        var meanI = (n - 1) / 2.0;

        double sumLoss = 0, sumNdcg = 0;
        for (var i = 0; i < n; i++)
        {
            sumLoss += realRows[startIdx + i].ValidationLoss;
            sumNdcg += realRows[startIdx + i].NdcgAtK;
        }

        var meanLoss = sumLoss / n;
        var meanNdcg = sumNdcg / n;

        double numLoss = 0, numNdcg = 0, denominator = 0;
        for (var i = 0; i < n; i++)
        {
            var di = i - meanI;
            numLoss += di * (realRows[startIdx + i].ValidationLoss - meanLoss);
            numNdcg += di * (realRows[startIdx + i].NdcgAtK - meanNdcg);
            denominator += di * di;
        }

        if (denominator < 1e-12)
        {
            return MetricsTrend.Stable;
        }

        var slopeLoss = numLoss / denominator;
        var slopeNdcg = numNdcg / denominator;

        const double slopeThreshold = 0.005;

        var lossDegrading = slopeLoss > slopeThreshold;
        var ndcgDegrading = slopeNdcg < -slopeThreshold;
        var lossImproving = slopeLoss < -slopeThreshold;
        var ndcgImproving = slopeNdcg > slopeThreshold;

        if ((lossDegrading && !ndcgImproving) || (ndcgDegrading && !lossImproving))
        {
            return MetricsTrend.Degrading;
        }

        if ((lossImproving && !ndcgDegrading) || (ndcgImproving && !lossDegrading))
        {
            return MetricsTrend.Improving;
        }

        return MetricsTrend.Stable;
    }

    /// <summary>
    ///     Disposes the composed neural strategy (which owns a ReaderWriterLockSlim) only when this instance
    ///     owns it. Per-user ensembles share one global neural instance and are constructed with
    ///     <c>ownsNeural: false</c>, so disposing a per-user ensemble must not tear down the shared neural.
    /// </summary>
    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_independentAdmissionDisposed)
            {
                return;
            }

            _independentAdmissionDisposed = true;
            if (_acceptedNeuralTrainer is not null && !ReferenceEquals(_acceptedNeuralTrainer, _neural))
            {
                _acceptedNeuralTrainer.Dispose();
            }

            if (_ownsNeural)
            {
                _neural?.Dispose();
            }
        }
    }

    /// <summary>
    ///     Per-cohort watched/total counters used by <see cref="ApplyCohortFeedback"/>.
    /// </summary>
    private struct CohortTallies
    {
        public int ControlWatched;
        public int ControlTotal;
        public int HighWatched;
        public int HighTotal;
        public int LowWatched;
        public int LowTotal;
    }

    /// <summary>Detached scalar input provenance for one positive-share component of the pinned scorer.</summary>
    internal readonly record struct ServingComponent(int ModelInputPolicyVersion, int FeatureDerivationVersion, int InputFeatureCount)
    {
        /// <summary>Checks the same input-cohort contract and supported coordinates as pinned inference.</summary>
        /// <param name="inputDerivationVersion">The original candidate's input provenance.</param>
        /// <param name="featureIndex">The coordinate being reported.</param>
        /// <returns>Whether this component can participate in that candidate coordinate.</returns>
        internal bool ParticipatesIn(int inputDerivationVersion, int featureIndex)
            => FeatureDerivationContract.IsCompatible(inputDerivationVersion, FeatureDerivationVersion) && featureIndex >= 0 && featureIndex < InputFeatureCount;
    }

    /// <summary>
    ///     Serializable container for persisted ensemble state.
    /// </summary>
    internal sealed class EnsembleStateData
    {
        /// <summary>Increment this constant whenever the persisted schema changes.</summary>
        internal const int CurrentSchemaVersion = 3;

        private List<MetricsSnapshot> _metricsHistory = [];

        /// <summary>Gets or sets the schema version written when this state was last saved.</summary>
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        /// <summary>Gets or sets the bounded set of unique observed user/title identities.</summary>
        public Guid[]? ObservedTrainingIds { get; set; }

        /// <summary>Gets or sets the cumulative number of training examples seen.</summary>
        public int TrainingExampleCount { get; set; }

        /// <summary>Gets or sets the current blending factor alpha.</summary>
        public double Alpha { get; set; }

        /// <summary>Gets or sets the current neural blending factor beta.</summary>
        public double NeuralBeta { get; set; }

        /// <summary>Gets or sets a value indicating whether the quality gate has frozen alpha progression.</summary>
        public bool QualityGateFrozen { get; set; }

        /// <summary>Gets or sets the adaptive sigmoid midpoint offset.
        /// Negative = ML trusted sooner, positive = more conservative.</summary>
        public double SigmoidMidpointOffset { get; set; }

        /// <summary>Gets or sets the ISO 8601 timestamp of the last update.</summary>
        public string UpdatedAt { get; set; } = string.Empty;

        /// <summary>Gets or sets the rolling history of training metrics (last 10 runs).
        /// Setter coalesces null to empty to prevent NRE from deserialized state data.</summary>
        public List<MetricsSnapshot> MetricsHistory
        {
            get => _metricsHistory;
            set => _metricsHistory = value ?? [];
        }
    }

    internal sealed record ServingSnapshot(IScoringStrategy Strategy, IReadOnlyList<double>? FeatureMeans)
    {
        /// <summary>Gets the pinned Learned preprocessing policy, or null when that component has no positive serving share.</summary>
        internal int? LearnedModelInputPolicyVersion => (Strategy as ServingScorer)?.LearnedModelInputPolicyVersion;

        /// <summary>Gets the pinned Neural preprocessing policy, or null when that component is absent or has no positive serving share.</summary>
        internal int? NeuralModelInputPolicyVersion => (Strategy as ServingScorer)?.NeuralModelInputPolicyVersion;

        /// <summary>Gets the captured Learned input provenance, or null for an inactive component.</summary>
        internal int? LearnedFeatureDerivationVersion => (Strategy as ServingScorer)?.LearnedFeatureDerivationVersion;

        /// <summary>Gets the captured Neural input provenance, or null for an inactive component.</summary>
        internal int? NeuralFeatureDerivationVersion => (Strategy as ServingScorer)?.NeuralFeatureDerivationVersion;

        /// <summary>Gets the captured Learned input dimensions, or null for an inactive component.</summary>
        internal int? LearnedInputFeatureCount => (Strategy as ServingScorer)?.LearnedInputFeatureCount;

        /// <summary>Gets the captured Neural input dimensions, or null for an inactive component.</summary>
        internal int? NeuralInputFeatureCount => (Strategy as ServingScorer)?.NeuralInputFeatureCount;

        /// <summary>Gets shared active-component input provenance, or null when absent or heterogeneous.</summary>
        internal int? ModelFeatureDerivationVersion => (Strategy as ServingScorer)?.ModelFeatureDerivationVersion;

        /// <summary>Gets shared active-component input dimensions, or null when absent or heterogeneous.</summary>
        internal int? InputFeatureCount => (Strategy as ServingScorer)?.InputFeatureCount;

        /// <summary>Checks actual Learned input participation without querying a mutable training owner.</summary>
        /// <param name="inputDerivationVersion">The original candidate's input provenance.</param>
        /// <param name="featureIndex">The coordinate being reported.</param>
        /// <returns>Whether the captured Learned component participates.</returns>
        internal bool LearnedParticipatesIn(int inputDerivationVersion, int featureIndex)
            => (Strategy as ServingScorer)?.LearnedParticipatesIn(inputDerivationVersion, featureIndex) == true;

        /// <summary>Checks actual Neural input participation without querying a mutable training owner.</summary>
        /// <param name="inputDerivationVersion">The original candidate's input provenance.</param>
        /// <param name="featureIndex">The coordinate being reported.</param>
        /// <returns>Whether the captured Neural component participates.</returns>
        internal bool NeuralParticipatesIn(int inputDerivationVersion, int featureIndex)
            => (Strategy as ServingScorer)?.NeuralParticipatesIn(inputDerivationVersion, featureIndex) == true;
    }

    internal sealed class ServingScorer(Func<CandidateFeatures, double> score, string name, string nameKey, double floor, ServingComponent? learned = null, ServingComponent? neural = null) : IScoringStrategy
    {
        public string Name => name;

        public string NameKey => nameKey;

        /// <summary>Gets the pinned Learned preprocessing policy for its positive serving share.</summary>
        internal int? LearnedModelInputPolicyVersion => learned?.ModelInputPolicyVersion;

        /// <summary>Gets the pinned Neural preprocessing policy for its positive serving share.</summary>
        internal int? NeuralModelInputPolicyVersion => neural?.ModelInputPolicyVersion;

        /// <summary>Gets the pinned Learned input provenance for its positive serving share.</summary>
        internal int? LearnedFeatureDerivationVersion => learned?.FeatureDerivationVersion;

        /// <summary>Gets the pinned Neural input provenance for its positive serving share.</summary>
        internal int? NeuralFeatureDerivationVersion => neural?.FeatureDerivationVersion;

        /// <summary>Gets the pinned Learned supported input dimensions.</summary>
        internal int? LearnedInputFeatureCount => learned?.InputFeatureCount;

        /// <summary>Gets the pinned Neural supported input dimensions.</summary>
        internal int? NeuralInputFeatureCount => neural?.InputFeatureCount;

        /// <summary>Gets a common input derivation only when every active component agrees.</summary>
        internal int? ModelFeatureDerivationVersion => CommonValue(LearnedFeatureDerivationVersion, NeuralFeatureDerivationVersion);

        /// <summary>Gets a common input dimension only when every active component agrees.</summary>
        internal int? InputFeatureCount => CommonValue(LearnedInputFeatureCount, NeuralInputFeatureCount);

        /// <summary>Checks actual Learned input participation using only captured scalar provenance.</summary>
        /// <param name="inputDerivationVersion">The original candidate's input provenance.</param>
        /// <param name="featureIndex">The coordinate being reported.</param>
        /// <returns>Whether the captured Learned component participates.</returns>
        internal bool LearnedParticipatesIn(int inputDerivationVersion, int featureIndex)
            => learned?.ParticipatesIn(inputDerivationVersion, featureIndex) == true;

        /// <summary>Checks actual Neural input participation using only captured scalar provenance.</summary>
        /// <param name="inputDerivationVersion">The original candidate's input provenance.</param>
        /// <param name="featureIndex">The coordinate being reported.</param>
        /// <returns>Whether the captured Neural component participates.</returns>
        internal bool NeuralParticipatesIn(int inputDerivationVersion, int featureIndex)
            => neural?.ParticipatesIn(inputDerivationVersion, featureIndex) == true;

        private static int? CommonValue(int? learnedValue, int? neuralValue)
            => learnedValue.HasValue && neuralValue.HasValue && learnedValue != neuralValue ? null : learnedValue ?? neuralValue;

        public double Score(CandidateFeatures features) => score(features);

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features)
        {
            var explanation = ScoringHelper.BuildMarginalExplanation(features, Score, Name);
            explanation.GenrePenaltyMultiplier = ScoringHelper.ComputeGenrePenalty(features, floor);
            return explanation;
        }
    }

    /// <summary>
    ///     A single point-in-time snapshot of training quality metrics.
    /// </summary>
    internal sealed class MetricsSnapshot
    {
        /// <summary>Gets or sets the ISO 8601 timestamp.</summary>
        public string Timestamp { get; set; } = string.Empty;

        /// <summary>Gets or sets the validation loss (MSE).</summary>
        public double ValidationLoss { get; set; }

        /// <summary>Gets or sets the Precision at K.</summary>
        public double PrecisionAtK { get; set; }

        /// <summary>Gets or sets the Recall at K.</summary>
        public double RecallAtK { get; set; }

        /// <summary>Gets or sets the NDCG at K.</summary>
        public double NdcgAtK { get; set; }

        /// <summary>Gets or sets the number of training examples used.</summary>
        public int ExampleCount { get; set; }
    }
}
