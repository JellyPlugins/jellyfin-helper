using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>
///     Adaptive ML scoring strategy using a linear model with learned weights. Learns personalized feature weights from user watch history via stochastic gradient descent (SGD).
/// </summary>
/// <remarks>
///     Architecture: 41 input features -> 41 weights + 1 bias -> clamp(0,1) -> score.
/// </remarks>
public sealed class LearnedScoringStrategy : IScoringStrategy, ITrainableStrategy
{
    /// <summary>Default learning rate for gradient descent.</summary>
    internal const double DefaultLearningRate = 0.02;

    /// <summary>L2 regularization strength (weight decay).</summary>
    internal const double L2Lambda = 0.001;

    /// <summary>Maximum number of training epochs per <see cref="Train(IReadOnlyList{TrainingExample})"/> call.</summary>
    internal const int MaxTrainingEpochs = 30;

    /// <summary>Minimum examples to train. Prevents overfitting on tiny libraries.</summary>
    internal const int MinTrainingExamples = 12;

    /// <summary>Number of consecutive epochs without improvement before early stopping triggers.</summary>
    internal const int EarlyStoppingPatience = 3;

    /// <summary>Number of folds for k-fold cross-validation. Set to 1 to disable k-fold (simple split).</summary>
    internal const int KFoldCount = 3;

    /// <summary>Minimum number of examples required per fold for k-fold cross-validation.</summary>
    internal const int MinExamplesPerFold = 3;

    /// <summary>Minimum number of validation examples required for early stopping.</summary>
    internal const int MinValidationExamples = 2;

    /// <summary>Minimum sample weight below which a training example is skipped (temporal decay floor).</summary>
    internal const double MinSampleWeight = 0.01;

    /// <summary>Early stopping improvement threshold (avoids triggering on noise).</summary>
    internal const double EarlyStoppingMinDelta = 1e-6;

    /// <summary>Maximum epochs when early stopping is disabled (fewer epochs to avoid overfitting on small datasets).</summary>
    internal const int MaxEpochsWithoutEarlyStopping = 15;

    /// <summary>Minimum examples before standardization. Avoids unstable stats.</summary>
    internal const int MinExamplesForStandardization = 20;

    /// <summary>
    ///     Current schema version for persisted weights. Increment when the feature set or weight semantics change so that stale weights are discarded on load.
    /// </summary>
    // Stable provider-title holdouts span library and discovery. Unsupported fits may have
    // learned an alias of a now-held-out title; discard weights, never media or watch history.
    internal const int CurrentWeightsVersion = 6;
    private int _modelInputPolicyVersion;
    private FinalCalibrationResult? _lastFinalCalibration;

    /// <summary>
    ///     Cached JSON serializer options for weight persistence. Compact (non-indented) output - the file is machine-read only and roughly halves in size (~1.5 KB vs ~3 KB) with no loss of information.
    /// </summary>
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = false };

    private readonly ILogger? _logger;
    private readonly Lock _syncRoot = new();
    private readonly string? _weightsPath;
    private double _bias;
    private double _lastValidationLoss = double.NaN;
    private double _lastBaselineValidationLoss = double.NaN;
    private double[]? _imputationMeans;
    private bool _hasTrainedWeights;
    private bool _hasPersistedWeights;

    private double _lastPrecisionAtK = double.NaN;
    private double _lastRecallAtK = double.NaN;
    private double _lastNdcgAtK = double.NaN;
    private int _trainingGeneration;
    private double[] _weights;
    private bool _lastWeightsSaveSucceeded;

    /// <summary>
    ///     Persisted Z-score standardization statistics. When non-null, scoring applies the same standardization that was used during training to ensure consistency.
    /// </summary>
    private double[]? _featureMeans;

    private double[]? _featureStdDevs;
    private double[] _weightLimits = Enumerable.Repeat(2.0, CandidateFeatures.FeatureCount).ToArray();
    private double _biasLimit = 1.0;

    /// <summary>
    ///     Initializes a new instance of the <see cref="LearnedScoringStrategy" /> class
    ///     with default initial weights optimized for genre-driven recommendations.
    /// </summary>
    /// <param name="weightsPath">
    ///     Optional file path for persisting learned weights.
    ///     If null, weights are kept in memory only.
    /// </param>
    /// <param name="logger">Optional logger for diagnostics.</param>
    public LearnedScoringStrategy(string? weightsPath = null, ILogger? logger = null)
    {
        _weightsPath = weightsPath;
        _logger = logger;

        // Initialize with genre-dominant weights - genre match is the strongest signal
        _weights = DefaultWeights.CreateWeightArray();
        _bias = DefaultWeights
            .Bias; // positive bias; note raw score may exceed 1.0 with all features at max and is clamped

        // Try to load persisted weights
        TryLoadWeights();
    }

    /// <summary>Gets a value indicating whether this instance loaded a valid file or fitted its own data, rather than only receiving a global seed.</summary>
    internal bool HasOwnWeights
    {
        get
        {
            lock (_syncRoot)
            {
                return _hasPersistedWeights || _trainingGeneration > 0;
            }
        }
    }

    /// <inheritdoc />
    public string Name => "Learned (Adaptive ML)";

    /// <summary>Gets the independently evaluated constant-predictor baseline, or NaN without usable evidence.</summary>
    internal double LastBaselineValidationLoss
    {
        get
        {
            lock (_syncRoot)
            {
                return _lastBaselineValidationLoss;
            }
        }
    }

    /// <inheritdoc />
    public string NameKey => "strategyLearned";

    /// <summary>
    ///     Gets the validation loss from the last training run. Used by EnsembleScoringStrategy to gate alpha progression.
    /// </summary>
    internal double LastValidationLoss
    {
        get
        {
            lock (_syncRoot)
            {
                return _lastValidationLoss;
            }
        }
    }

    /// <summary>
    ///     Gets a value indicating whether the most recent training run durably persisted its weights. False when the weights path
    ///     write failed, so a caller can avoid stamping a fresh last-trained time over weights that were not saved.
    /// </summary>
    internal bool LastWeightsSaveSucceeded
    {
        get
        {
            lock (_syncRoot)
            {
                return _lastWeightsSaveSucceeded;
            }
        }
    }

    /// <summary>
    ///     Gets the Precision@K from the last training run. Measures what fraction of top-K predicted items are actually relevant.
    /// </summary>
    internal double LastPrecisionAtK
    {
        get
        {
            lock (_syncRoot)
            {
                return _lastPrecisionAtK;
            }
        }
    }

    /// <summary>
    ///     Gets the Recall@K from the last training run. Measures what fraction of all relevant items appear in the top-K predictions.
    /// </summary>
    internal double LastRecallAtK
    {
        get
        {
            lock (_syncRoot)
            {
                return _lastRecallAtK;
            }
        }
    }

    /// <summary>
    ///     Gets the NDCG@K from the last training run. Measures ranking quality by rewarding relevant items at higher positions.
    /// </summary>
    internal double LastNdcgAtK
    {
        get
        {
            lock (_syncRoot)
            {
                return _lastNdcgAtK;
            }
        }
    }

    /// <summary>
    ///     Gets the current bias value (for testing/debugging).
    /// </summary>
    internal double CurrentBias
    {
        get
        {
            lock (_syncRoot)
            {
                return _bias;
            }
        }
    }

    /// <summary>
    ///     Returns a snapshot of the persisted per-feature training-set means, or null when the model has not
    ///     yet trained under standardization. Exposed as a method (not a property) because it clones the
    ///     backing array on each call. Discovery uses these to impute the features it cannot compute for
    ///     external (TMDb) candidates to their training-set mean, so a placeholder standardizes to ~0
    ///     ("no information") instead of biasing the score with an arbitrary constant.
    /// </summary>
    /// <returns>A cloned copy of the per-feature means, or null if unavailable.</returns>
    internal IReadOnlyList<double>? GetFeatureMeans()
    {
        lock (_syncRoot)
        {
            return _featureMeans is not null ? (double[])_featureMeans.Clone() : null;
        }
    }

    /// <summary>
    ///     Gets a copy of the current weights (for testing/debugging).
    /// </summary>
    /// <returns>A defensive copy of the current weight vector.</returns>
    internal double[] GetCurrentWeights()
    {
        lock (_syncRoot)
        {
            return (double[])_weights.Clone();
        }
    }

    /// <summary>
    ///     Returns a snapshot of the persisted per-feature standardization std-devs, or null when the model
    ///     has not yet trained under standardization. The companion to <see cref="GetFeatureMeans"/>: a
    ///     warm-start must copy both, because scoring only standardizes when both are non-null and
    ///     <see cref="SeedFrom"/> relies on carrying the full standardization state across the seed.
    /// </summary>
    /// <returns>A cloned copy of the per-feature std-devs, or null if unavailable.</returns>
    internal IReadOnlyList<double>? GetFeatureStdDevs()
    {
        lock (_syncRoot)
        {
            return _featureStdDevs is not null ? (double[])_featureStdDevs.Clone() : null;
        }
    }

    /// <summary>
    ///     Seeds this model's weights, bias, and standardization statistics from another (typically the
    ///     global) model, so a new per-user model starts from the global fit instead of cold defaults.
    /// </summary>
    /// <remarks>
    ///     The standardization stats (<c>_featureMeans</c>/<c>_featureStdDevs</c>) MUST be carried over, not
    ///     just weights and bias. The global model is trained standardized; a per-user model with fewer than
    ///     <see cref="MinExamplesForStandardization"/> examples will train unstandardized. Without the seeded
    ///     stats, <c>WarmStartWeightsForModeChange</c> would see no prior standardization, skip the rescale,
    ///     and apply standardized-space weights to raw features - silently wrong scores. The training
    ///     generation is reset to 0 so this model's SGD RNG seed does not inherit the source's progression.
    ///     Only the learned weights carry over as a prior. The owning ensemble's blend factor (alpha) is
    ///     deliberately not seeded: it must grow from the per-user example count so a data-poor user blends
    ///     conservatively rather than inheriting the global model's confidence and being overrun by it.
    /// </remarks>
    /// <param name="source">The model to copy weights and standardization state from.</param>
    internal void SeedFrom(LearnedScoringStrategy source)
    {
        ArgumentNullException.ThrowIfNull(source);

        // Capture weights, bias, and standardization stats under a single source lock. Reading them through
        // the individual accessors would take four separate locks, so a concurrent source.Train could leave
        // the target with weights from one model state and standardization stats from another, and Score would
        // then normalize with mismatched statistics.
        var snapshot = source.CaptureSeedSnapshot();

        lock (_syncRoot)
        {
            _weights = snapshot.Weights;
            _bias = snapshot.Bias;
            _featureMeans = snapshot.FeatureMeans;
            _featureStdDevs = snapshot.FeatureStdDevs;
            _imputationMeans = snapshot.ImputationMeans;
            _modelInputPolicyVersion = snapshot.ModelInputPolicyVersion;
            _weightLimits = snapshot.WeightLimits;
            _biasLimit = snapshot.BiasLimit;
            _hasTrainedWeights = snapshot.HasTrainedWeights;
            _trainingGeneration = 0;
        }
    }

    /// <summary>
    ///     Takes a consistent copy of the weights, bias, and standardization stats under one lock so a warm
    ///     start seeds from a single coherent model state rather than a mix of concurrent training states.
    /// </summary>
    private (double[] Weights, double Bias, double[]? FeatureMeans, double[]? FeatureStdDevs, double[]? ImputationMeans, bool HasTrainedWeights, double[] WeightLimits, double BiasLimit, int ModelInputPolicyVersion) CaptureSeedSnapshot()
    {
        lock (_syncRoot)
        {
            return (
                (double[])_weights.Clone(),
                _bias,
                _featureMeans is not null ? (double[])_featureMeans.Clone() : null,
                _featureStdDevs is not null ? (double[])_featureStdDevs.Clone() : null,
                _imputationMeans is not null ? (double[])_imputationMeans.Clone() : null,
                _hasTrainedWeights,
                (double[])_weightLimits.Clone(), _biasLimit, _modelInputPolicyVersion);
        }
    }

    /// <summary>Creates a detached continuing fit, preserving coordinates and generation without a persistence path.</summary>
    /// <returns>An independently mutable challenger. Unlike a new personal seed, its generation is not reset.</returns>
    internal LearnedScoringStrategy CreateChallenger()
    {
        var challenger = new LearnedScoringStrategy(logger: _logger);
        lock (_syncRoot)
        {
            challenger._weights = (double[])_weights.Clone();
            challenger._bias = _bias;
            challenger._featureMeans = CopyOptional(_featureMeans);
            challenger._featureStdDevs = CopyOptional(_featureStdDevs);
            challenger._imputationMeans = CopyOptional(_imputationMeans);
            challenger._modelInputPolicyVersion = _modelInputPolicyVersion;
            challenger._weightLimits = (double[])_weightLimits.Clone();
            challenger._biasLimit = _biasLimit;
            challenger._trainingGeneration = _trainingGeneration;
            challenger._hasTrainedWeights = _hasTrainedWeights;
            challenger._lastValidationLoss = _lastValidationLoss;
            challenger._lastBaselineValidationLoss = _lastBaselineValidationLoss;
            challenger._lastPrecisionAtK = _lastPrecisionAtK;
            challenger._lastRecallAtK = _lastRecallAtK;
            challenger._lastNdcgAtK = _lastNdcgAtK;
        }

        return challenger;
    }

    /// <summary>Captures immutable prediction coordinates independently of later training or caller-owned exports.</summary>
    /// <returns>A title-independent predictor using the same inference arithmetic as this strategy.</returns>
    internal PredictionSnapshot CapturePredictionSnapshot()
    {
        lock (_syncRoot)
        {
            return new PredictionSnapshot(new WeightsData
            {
                Weights = _weights,
                Bias = _bias,
                FeatureMeans = _featureMeans,
                FeatureStdDevs = _featureStdDevs,
                ImputationMeans = _imputationMeans,
                ModelInputPolicyVersion = _modelInputPolicyVersion,
                WeightLimits = _weightLimits,
                BiasLimit = _biasLimit,
                TrainingGeneration = _trainingGeneration,
                Version = CurrentWeightsVersion
            });
        }
    }

    /// <summary>Reconstructs a detached accepted v6 model from validated compound-model parameters.</summary>
    /// <param name="data">Serialized v6 coordinates, never adopted by reference.</param>
    /// <returns>A detached model, or null for incompatible or nonfinite parameters.</returns>
    internal static LearnedScoringStrategy? FromParameters(WeightsData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsValidParameters(data))
        {
            return null;
        }

        return RestoreParameters(data);
    }

    /// <summary>Restores parameters promised by an accepted bundle, retaining validation but making a broken promise explicit.</summary>
    /// <param name="data">Complete v6 coordinates from the accepted checkpoint.</param>
    /// <returns>A detached model; invalid coordinates cannot silently fall back to legacy weights.</returns>
    internal static LearnedScoringStrategy FromAcceptedParameters(WeightsData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsValidParameters(data))
        {
            throw new ArgumentException("Accepted Learned parameters are invalid.", nameof(data));
        }

        return RestoreParameters(data);
    }

    private static LearnedScoringStrategy RestoreParameters(WeightsData data)
    {
        var copied = new PredictionSnapshot(data).ExportParameters();
        return new LearnedScoringStrategy
        {
            _weights = copied.Weights,
            _bias = copied.Bias,
            _featureMeans = copied.FeatureMeans,
            _featureStdDevs = copied.FeatureStdDevs,
            _imputationMeans = copied.ImputationMeans,
            _modelInputPolicyVersion = copied.ModelInputPolicyVersion,
            _weightLimits = ValidWeightLimits(copied) ? copied.WeightLimits! : copied.Weights.Select(weight => Math.Max(2.0, Math.Abs(weight))).ToArray(),
            _biasLimit = ValidWeightLimits(copied) ? copied.BiasLimit!.Value : Math.Max(1.0, Math.Abs(copied.Bias)),
            _trainingGeneration = copied.TrainingGeneration,
            _hasTrainedWeights = true,
            _hasPersistedWeights = true
        };
    }

    /// <summary>Checks v6 dimensions and finite, nonnegative normalization deviations.</summary>
    /// <param name="data">Parameters to validate before constructing a model.</param>
    /// <returns>Whether the complete model coordinates are usable.</returns>
    internal static bool IsValidParameters(WeightsData data)
        => data.Version == CurrentWeightsVersion && ModelInputFeatures.IsSupportedPolicy(data.ModelInputPolicyVersion) && data.Weights is { Length: CandidateFeatures.FeatureCount }
            && AllFinite(data.Weights) && double.IsFinite(data.Bias)
            && TrainingMath.ValidNormalization(data.FeatureMeans, data.FeatureStdDevs, CandidateFeatures.FeatureCount)
            && ValidOptionalCoordinates(data.ImputationMeans);

    private static bool ValidOptionalCoordinates(double[]? coordinates)
        => coordinates is null || (coordinates.Length == CandidateFeatures.FeatureCount && AllFinite(coordinates));

    private static bool ValidWeightLimits(WeightsData data)
        => data.WeightLimits is { Length: CandidateFeatures.FeatureCount } && data.WeightLimits.All(value => double.IsFinite(value) && value > 0)
            && data.BiasLimit is { } bias && double.IsFinite(bias) && bias >= Math.Abs(data.Bias) && bias > 0
            && data.Weights.Select((weight, index) => Math.Abs(weight) <= data.WeightLimits[index]).All(valid => valid);

    /// <inheritdoc />
    public double Score(CandidateFeatures features)
    {
        ArgumentNullException.ThrowIfNull(features);

        // Rent from ArrayPool to avoid 1000+ allocations per recommendation run.
        // Safe across async continuations because each call gets its own rented buffer.
        var vector = ArrayPool<double>.Shared.Rent(CandidateFeatures.FeatureCount);
        try
        {
            // Clear only the portion we use (Rent may return a larger array)
            Array.Clear(vector, 0, CandidateFeatures.FeatureCount);
            lock (_syncRoot)
            {
                return ComputePrediction(features, vector, _weights, _bias, (_featureMeans, _featureStdDevs), _imputationMeans, _modelInputPolicyVersion);
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(vector);
        }
    }

    private static double[]? CopyOptional(double[]? values) => values is null ? null : (double[])values.Clone();

    private static double ComputePrediction(
        CandidateFeatures features, double[] vector, double[] weights, double bias, (double[]? Means, double[]? StandardDeviations) normalization, double[]? imputationMeans, int modelInputPolicyVersion)
    {
        features.WriteForModel(vector, imputationMeans, modelInputPolicyVersion);
        if (normalization is { Means: not null, StandardDeviations: not null })
        {
            StandardizeSingleVector(vector, normalization.Means, normalization.StandardDeviations);
        }

        return Math.Clamp(ScoringHelper.ComputeRawScore(vector, weights, bias), 0.0, 1.0);
    }

    /// <inheritdoc />
    public ScoreExplanation ScoreWithExplanation(CandidateFeatures features)
    {
        ArgumentNullException.ThrowIfNull(features);
        lock (_syncRoot)
        {
            return ScoringHelper.BuildMarginalExplanation(features, Score, Name);
        }
    }

    /// <summary>
    ///     Trains the model weights from labelled examples using stochastic gradient descent (SGD).
    /// </summary>
    /// <param name="examples">Training examples with features and labels.</param>
    /// <returns>True if training was performed, false if insufficient data.</returns>
    public bool Train(IReadOnlyList<TrainingExample> examples) => Train(examples, heldOutForMetrics: null);

    /// <inheritdoc />
    public bool Train(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample>? heldOutForMetrics)
        => TrainCore(examples, heldOutForMetrics, null, DateTime.UtcNow, 1);

    /// <summary>Selects final checkpoints using permanent calibration only; the public metrics-only contract is unchanged.</summary>
    /// <param name="examples">Fitting observations, never calibration or acceptance gradients.</param>
    /// <param name="calibration">The separately reserved permanent coefficient-calibration slice.</param>
    /// <param name="referenceTimeUtc">The coordinator's fixed evaluation clock, or the current UTC time for standalone training.</param>
    /// <param name="genrePenaltyFloor">The coordinator's captured genre context for the member objective.</param>
    /// <returns>Whether the fitting pass ran.</returns>
    internal bool TrainWithCalibration(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample>? calibration, DateTime? referenceTimeUtc = null, double genrePenaltyFloor = 1)
    {
        ArgumentNullException.ThrowIfNull(examples);
        var referenceTime = DateTimeNormalization.ToUtc(referenceTimeUtc ?? DateTime.UtcNow);
        examples = TrainingMath.FilterEffectiveExamples(examples, referenceTime, MinSampleWeight);
        var captured = CapturePermanentCalibration(examples, calibration, referenceTime);
        return TrainCore(examples, calibration is null ? null : captured ?? [], captured, referenceTime, genrePenaltyFloor);
    }

    /// <summary>Returns this run's immutable calibration checkpoint measurements; parameter files remain unchanged.</summary>
    /// <returns>Selection evidence, or null when no usable permanent calibration was available.</returns>
    internal FinalCalibrationResult? GetFinalCalibrationResult()
    {
        lock (_syncRoot)
        {
            return _lastFinalCalibration;
        }
    }

    private bool TrainCore(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample>? heldOutForMetrics, IReadOnlyList<TrainingExample>? calibration, DateTime referenceTime, double genrePenaltyFloor)
    {
        ArgumentNullException.ThrowIfNull(examples);

        examples = TrainingMath.FilterEffectiveExamples(examples, referenceTime, MinSampleWeight);
        if (examples.Count < MinTrainingExamples)
        {
            lock (_syncRoot)
            {
                _lastFinalCalibration = null;
            }

            return false;
        }

        // Pre-compute all feature vectors ONCE before training. These are the RAW (unstandardized) vectors used as the source of truth.
        var rawVectors = new double[examples.Count][];
        var effectiveWeights = new double[examples.Count];
        double[]? imputationMeans;
        bool wasWarm;
        lock (_syncRoot)
        {
            imputationMeans = ModelInputFeatures.CopyCompatiblePrior(_imputationMeans, _modelInputPolicyVersion, ModelInputFeatures.CurrentPolicyVersion);
            wasWarm = _hasTrainedWeights;
        }

        for (var i = 0; i < examples.Count; i++)
        {
            rawVectors[i] = examples[i].Features.ToModelVector(imputationMeans, ModelInputFeatures.CurrentPolicyVersion);
            effectiveWeights[i] = examples[i].ComputeEffectiveWeight(referenceTime);
        }

        // Determine whether standardization should be applied at all. Thread-safety note: featureMeans/featureStdDevs are computed from local data (no shared state), then assigned to instance fields INSIDE the lock below.
        var useStandardization = examples.Count >= MinExamplesForStandardization;
        var internalBaselineLoss = double.NaN;

        lock (_syncRoot)
        {
            _lastFinalCalibration = null;
            var initialPrediction = CapturePredictionSnapshot();
            _imputationMeans = imputationMeans;
            _modelInputPolicyVersion = ModelInputFeatures.CurrentPolicyVersion;
            // Use a varying seed based on training generation to avoid always placing
            // the same examples in validation. Still deterministic per generation.
            var rng = new Random(42 + _trainingGeneration);
            _trainingGeneration++;

            // Create shuffled index array
            var allIndices = new int[examples.Count];
            for (var j = 0; j < allIndices.Length; j++)
            {
                allIndices[j] = j;
            }

            // Fisher-Yates shuffle for random split
            for (var j = allIndices.Length - 1; j > 0; j--)
            {
                var k = rng.Next(j + 1);
                (allIndices[j], allIndices[k]) = (allIndices[k], allIndices[j]);
            }

            // Determine whether to use k-fold cross-validation or simple split
            var useKFold = examples.Count >= KFoldCount * MinExamplesPerFold;
            var kFoldLoss = (Sum: 0.0, Count: 0);

            if (useKFold)
            {
                kFoldLoss = RunKFoldCrossValidation(
                    examples,
                    rawVectors,
                    effectiveWeights,
                    allIndices,
                    rng,
                    useStandardization,
                    referenceTime);
                internalBaselineLoss = _lastBaselineValidationLoss;
            }

            var calibrated = RunFinalTrainingPass(
                examples,
                rawVectors,
                effectiveWeights,
                allIndices,
                rng,
                useStandardization,
                new FinalValidation(kFoldLoss, calibration, referenceTime, genrePenaltyFloor, initialPrediction));
            if (calibration is not null && !calibrated)
            {
                heldOutForMetrics = [];
            }

            LogFeatureImportance();
            _hasTrainedWeights = true;
        } // release _syncRoot before disk I/O and ranking metrics to avoid blocking concurrent Score() calls

        PublishTrainingMetrics(examples, heldOutForMetrics, referenceTime, wasWarm, internalBaselineLoss);

        // Persist outside the lock - TrySaveWeights() takes its own lock for a brief snapshot, then performs serialization and file I/O without holding the scoring lock.
        var saved = TrySaveWeights();
        lock (_syncRoot)
        {
            _lastWeightsSaveSucceeded = saved;
        }

        return true;
    }

    private void PublishTrainingMetrics(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample>? heldOutForMetrics, DateTime referenceTime, bool wasWarm, double internalBaselineLoss)
    {
        // ComputeAll calls Score internally, so metric evaluation stays outside the training lock.
        var metricsSource = heldOutForMetrics is { Count: >= 2 } ? heldOutForMetrics : examples;
        var (pAtK, rAtK, nAtK) = RankingMetrics.ComputeAll(metricsSource, this);
        var validationLoss = TrainingMath.ValidationLoss(
            heldOutForMetrics, this, referenceTime, MinSampleWeight, LastValidationLoss);
        var baselineLoss = TrainingMath.BaselineValidationLoss(examples, heldOutForMetrics, referenceTime, MinSampleWeight);
        if (heldOutForMetrics is null && !wasWarm)
        {
            baselineLoss = internalBaselineLoss;
        }

        lock (_syncRoot)
        {
            _lastValidationLoss = validationLoss;
            _lastBaselineValidationLoss = baselineLoss;
            _lastPrecisionAtK = pAtK;
            _lastRecallAtK = rAtK;
            _lastNdcgAtK = nAtK;
        }
    }

    internal static TrainingExample[]? CapturePermanentCalibration(IReadOnlyList<TrainingExample> fitting, IReadOnlyList<TrainingExample>? calibration, DateTime referenceTime)
    {
        if (calibration is null)
        {
            return null;
        }

        // Undated preferences can fit conservatively but cannot prove checkpoint quality.
        calibration = calibration.Where(row => !row.HasUnknownOutcomeAge).ToArray();
        var fittingIds = fitting.SelectMany(row => (row.ObservationAliases ?? []).Append(row.ObservationId)).ToHashSet();
        if (calibration.Any(row => !IsReservedCalibration(row, fittingIds)))
        {
            return null;
        }

        var captured = calibration.Where(row => row.ComputeEffectiveWeight(referenceTime) >= MinSampleWeight)
            .GroupBy(row => (row.UserId, row.ObservationId))
            .Select(group => group.OrderByDescending(row => row.GeneratedAtUtc).First().Copy(null)).ToArray();
        return captured.Length >= MinExamplesPerFold && FeatureDerivationContract.TryResolveUniformVersion(fitting.Concat(captured), out _)
            ? captured
            : null;
    }

    private static bool IsReservedCalibration(TrainingExample row, HashSet<Guid> fittingIds)
        => row is { IsObserved: true, IdentityQuarantined: false, Features: not null }
            && row.IsPermanentHoldout && (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0
            && AllFinite(row.Features.ToModelVector(null))
            && !fittingIds.Contains(row.ObservationId) && !(row.ObservationAliases?.Any(fittingIds.Contains) ?? false);

    private static (int[] Training, int[] Validation) PartitionFoldIndices(IReadOnlyList<TrainingExample> examples, int[] indices, int validationStart, int validationEnd)
    {
        var validation = indices[validationStart..validationEnd];
        var training = new int[examples.Count - validation.Length];
        var next = 0;
        for (var index = 0; index < indices.Length; index++)
        {
            if (index < validationStart || index >= validationEnd)
            {
                training[next++] = indices[index];
            }
        }

        return (training.Concat(validation.Where(index => !examples[index].IsObserved || examples[index].HasUnknownOutcomeAge)).ToArray(),
            validation.Where(index => examples[index].IsObserved && !examples[index].HasUnknownOutcomeAge).ToArray());
    }

    /// <summary>
    ///     Runs k-fold cross-validation for reliable loss estimation.
    /// </summary>
    /// <param name="examples">Training examples with features and labels.</param>
    /// <param name="rawVectors">The pristine (unstandardized) feature vectors, never mutated here.</param>
    /// <param name="effectiveWeights">Per-example temporal-decay sample weights.</param>
    /// <param name="allIndices">The shuffled index array spanning all examples.</param>
    /// <param name="rng">The deterministic RNG used for per-epoch shuffling.</param>
    /// <param name="useStandardization">Whether Z-score standardization should be applied.</param>
    /// <param name="referenceTime">The fixed temporal-weight reference for fold baselines.</param>
    /// <returns>The summed per-fold validation loss and the number of contributing folds.</returns>
    private (double Sum, int Count) RunKFoldCrossValidation(
        IReadOnlyList<TrainingExample> examples,
        double[][] rawVectors,
        double[] effectiveWeights,
        int[] allIndices,
        Random rng,
        bool useStandardization,
        DateTime referenceTime)
    {
        // Each fold computes standardization statistics from its TRAINING fold only, preventing validation data from leaking into the feature normalization.
        var foldSize = examples.Count / KFoldCount;
        var savedWeights = (double[])_weights.Clone();
        var savedBias = _bias;
        var savedLimits = (double[])_weightLimits.Clone();
        var savedBiasLimit = _biasLimit;
        var kFoldLossSum = 0.0;
        var kFoldLossCount = 0;
        var baselineSum = 0.0;

        for (var fold = 0; fold < KFoldCount; fold++)
        {
            // Determine fold boundaries
            var valStart = fold * foldSize;
            var valEnd = fold == KFoldCount - 1 ? examples.Count : valStart + foldSize;

            var (foldTrainIndices, foldValIndices) = PartitionFoldIndices(examples, allIndices, valStart, valEnd);
            var foldBaseline = TrainingMath.BaselineValidationLoss(
                foldTrainIndices.Select(index => examples[index]).ToArray(),
                foldValIndices.Select(index => examples[index]).ToArray(),
                referenceTime,
                MinSampleWeight);

            // Clone raw vectors into working copies so per-fold standardization
            // does not mutate the originals (needed for subsequent folds + final pass).
            var foldVectors = CloneVectors(rawVectors);
            var foldImputationMeans = ModelInputFeatures.FitImputation(examples, foldTrainIndices, _imputationMeans, _modelInputPolicyVersion);
            ModelInputFeatures.ApplyMissing(examples, foldVectors, foldImputationMeans, _modelInputPolicyVersion);

            // Per-fold standardization: compute statistics from TRAINING fold only, then apply to BOTH train and validation vectors using the same stats.
            if (useStandardization)
            {
                var trainOnly = new double[foldTrainIndices.Length][];
                for (var j = 0; j < foldTrainIndices.Length; j++)
                {
                    trainOnly[j] = foldVectors[foldTrainIndices[j]];
                }

                var (foldMeans, foldStdDevs) = ComputeFeatureStatistics(trainOnly);
                StandardizeVectors(foldVectors, foldMeans, foldStdDevs);
            }

            // Reset weights to defaults for each fold (fresh start)
            _weights = DefaultWeights.CreateWeightArray();
            _bias = DefaultWeights.Bias;
            _weightLimits = Enumerable.Repeat(2.0, CandidateFeatures.FeatureCount).ToArray();
            _biasLimit = 1.0;

            // Train on this fold's training set with early stopping
            var foldLoss = TrainSingleSplit(
                examples,
                foldVectors,
                effectiveWeights,
                foldTrainIndices,
                foldValIndices,
                rng,
                useEarlyStopping: true);
            AccumulateFoldEvidence(foldLoss, foldBaseline, ref kFoldLossSum, ref baselineSum, ref kFoldLossCount);
        }

        // Restore weights for final training on all data
        _weights = savedWeights;
        _bias = savedBias;
        _weightLimits = savedLimits;
        _biasLimit = savedBiasLimit;
        _lastBaselineValidationLoss = kFoldLossCount > 0 ? baselineSum / kFoldLossCount : double.NaN;
        return (kFoldLossSum, kFoldLossCount);
    }

    private static void AccumulateFoldEvidence(double modelLoss, double baselineLoss, ref double modelSum, ref double baselineSum, ref int count)
    {
        // Evaluate both predictors on exactly the same usable folds, not mismatched averages.
        if (!double.IsFinite(modelLoss) || !double.IsFinite(baselineLoss))
        {
            return;
        }

        modelSum += modelLoss;
        baselineSum += baselineLoss;
        count++;
    }

    /// <summary>
    ///     Refits on all fitting data with fitting-only statistics; eligible disjoint calibration selects the retained checkpoint.
    /// </summary>
    /// <param name="examples">Training examples with features and labels.</param>
    /// <param name="rawVectors">The pristine (unstandardized) feature vectors, never mutated here.</param>
    /// <param name="effectiveWeights">Per-example temporal-decay sample weights.</param>
    /// <param name="allIndices">The shuffled index array spanning all examples.</param>
    /// <param name="rng">The deterministic RNG used for per-epoch shuffling.</param>
    /// <param name="useStandardization">Whether Z-score standardization should be applied.</param>
    /// <param name="validation">Internal fold evidence and optional independently reserved calibration.</param>
    /// <returns>Whether permanent calibration selected the final checkpoint.</returns>
    private bool RunFinalTrainingPass(
        IReadOnlyList<TrainingExample> examples,
        double[][] rawVectors,
        double[] effectiveWeights,
        int[] allIndices,
        Random rng,
        bool useStandardization,
        FinalValidation validation)
    {
        // Clone raw vectors for the final pass so standardization doesn't
        // mutate the originals (rawVectors stays pristine for ranking metrics).
        var finalVectors = CloneVectors(rawVectors);
        var finalImputationMeans = ModelInputFeatures.FitImputation(examples, allIndices, _imputationMeans, _modelInputPolicyVersion);
        ModelInputFeatures.ApplyMissing(examples, finalVectors, finalImputationMeans, _modelInputPolicyVersion);
        double[]? featureMeans = null;
        double[]? featureStdDevs = null;

        if (useStandardization)
        {
            // Intentional trade-off: stats here are computed from the FULL dataset, whereas each k-fold fold used its training-fold subset only (to prevent leakage).
            (featureMeans, featureStdDevs) = ComputeFeatureStatistics(finalVectors);
            StandardizeVectors(finalVectors, featureMeans, featureStdDevs);
        }

        WarmStartWeightsForNormalizationChange(featureMeans, featureStdDevs);
        _featureMeans = featureMeans;
        _featureStdDevs = featureStdDevs;
        _imputationMeans = finalImputationMeans;

        var calibration = PrepareFinalCalibration(validation.Calibration, validation.ReferenceTime, validation.GenrePenaltyFloor);

        // Warm-start final pass: begin from the previously-learned weights (restored above from savedWeights) rather than resetting to defaults.
        var finalLoss = calibration is null
            ? TrainSingleSplit(examples, finalVectors, effectiveWeights, allIndices, valIndices: [], rng, useEarlyStopping: false)
            : TrainCalibratedFinalPass(examples, finalVectors, effectiveWeights, allIndices, rng, calibration, validation.InitialPrediction);

        // Store validation loss for ensemble alpha gating
        // K-fold average loss is more reliable; fall back to training loss if k-fold wasn't used
        _lastValidationLoss = validation.KFoldLoss.Count > 0
            ? validation.KFoldLoss.Sum / validation.KFoldLoss.Count
            : finalLoss;

        return calibration is not null;
    }

    private FinalCalibrationData? PrepareFinalCalibration(IReadOnlyList<TrainingExample>? rows, DateTime referenceTime, double genrePenaltyFloor)
    {
        if (rows is null)
        {
            return null;
        }

        var vectors = rows.Select(row => row.Features.ToModelVector(_imputationMeans, _modelInputPolicyVersion)).ToArray();
        if (_featureMeans is not null && _featureStdDevs is not null)
        {
            StandardizeVectors(vectors, _featureMeans, _featureStdDevs);
        }

        return vectors.All(AllFinite)
            ? new FinalCalibrationData(rows, referenceTime, genrePenaltyFloor)
            : null;
    }

    private double TrainCalibratedFinalPass(IReadOnlyList<TrainingExample> examples, double[][] vectors, double[] weights, int[] fitting, Random rng, FinalCalibrationData calibration, PredictionSnapshot baseline)
    {
        fitting = (int[])fitting.Clone();
        var bestWeights = (double[])_weights.Clone();
        var bestBias = _bias;
        var initial = new ContextualMemberPredictor(baseline, calibration.GenrePenaltyFloor);
        var initialLoss = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(calibration.Rows, initial, initial, calibration.ReferenceTime).CandidateLoss;
        var bestLoss = initialLoss;
        var finalLoss = initialLoss;
        var selectedEpoch = 0;
        for (var epoch = 0; epoch < MaxEpochsWithoutEarlyStopping; epoch++)
        {
            var rate = DefaultLearningRate * .5 * (1 + Math.Cos(Math.PI * epoch / MaxEpochsWithoutEarlyStopping));
            ApplyTrainingEpoch(examples, vectors, weights, fitting, rng, rate);
            var measured = FinalCalibrationMeasurement(calibration, baseline);
            finalLoss = measured.Loss;
            if (measured.RankingSafe && double.IsFinite(finalLoss) && finalLoss < bestLoss)
            {
                bestLoss = finalLoss;
                bestBias = _bias;
                selectedEpoch = epoch + 1;
                Array.Copy(_weights, bestWeights, _weights.Length);
            }
        }

        _weights = bestWeights;
        _bias = bestBias;
        if (selectedEpoch == 0)
        {
            var retained = baseline.ExportParameters();
            _weights = retained.Weights;
            _bias = retained.Bias;
            _featureMeans = retained.FeatureMeans;
            _featureStdDevs = retained.FeatureStdDevs;
            _imputationMeans = retained.ImputationMeans;
            _modelInputPolicyVersion = retained.ModelInputPolicyVersion;
            _weightLimits = ValidWeightLimits(retained) ? retained.WeightLimits! : retained.Weights.Select(weight => Math.Max(2, Math.Abs(weight))).ToArray();
            _biasLimit = ValidWeightLimits(retained) ? retained.BiasLimit!.Value : Math.Max(1, Math.Abs(retained.Bias));
        }

        _lastFinalCalibration = new FinalCalibrationResult(selectedEpoch, initialLoss, bestLoss, finalLoss);
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
        {
            _logger.LogDebug("LearnedScoringStrategy: Selected calibration-only final epoch {Epoch} of {Budget}; initial loss {InitialLoss}, selected loss {BestLoss}, last-epoch loss {FinalLoss}", selectedEpoch, MaxEpochsWithoutEarlyStopping, initialLoss, bestLoss, finalLoss);
        }

        return bestLoss;
    }

    private (double Loss, bool RankingSafe) FinalCalibrationMeasurement(FinalCalibrationData data, IScoringStrategy baseline)
    {
        if (!AllFinite(_weights) || !double.IsFinite(_bias))
        {
            return (double.PositiveInfinity, false);
        }

        var measured = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(data.Rows, new ContextualMemberPredictor(CapturePredictionSnapshot(), data.GenrePenaltyFloor), new ContextualMemberPredictor(baseline, data.GenrePenaltyFloor), data.ReferenceTime);
        return (measured.CandidateLoss, measured.RankingSafe);
    }

    /// <summary>
    ///     Computes Z-score statistics (mean, stddev) for each feature across all training vectors.
    /// </summary>
    /// <param name="vectors">The pre-computed feature vectors.</param>
    /// <param name="featureCount">The shared model input count.</param>
    /// <returns>A tuple of (means, stdDevs) arrays indexed by feature.</returns>
    internal static (double[] Means, double[] StdDevs) ComputeFeatureStatistics(double[][] vectors, int featureCount = CandidateFeatures.FeatureCount)
    {
        var means = new double[featureCount];
        var stdDevs = new double[featureCount];
        var n = vectors.Length;

        if (n == 0)
        {
            return (means, stdDevs);
        }

        // Compute means
        for (var i = 0; i < n; i++)
        {
            if (vectors[i].Length < featureCount)
            {
                throw new ArgumentException($"Vector at index {i} has length {vectors[i].Length}, expected at least {featureCount}.", nameof(vectors));
            }

            for (var f = 0; f < featureCount; f++)
            {
                means[f] += vectors[i][f];
            }
        }

        for (var f = 0; f < featureCount; f++)
        {
            means[f] /= n;
        }

        // Compute standard deviations
        for (var i = 0; i < n; i++)
        {
            for (var f = 0; f < featureCount; f++)
            {
                var diff = vectors[i][f] - means[f];
                stdDevs[f] += diff * diff;
            }
        }

        for (var f = 0; f < featureCount; f++)
        {
            // Use Bessel's correction (n-1) for unbiased sample standard deviation
            stdDevs[f] = n > 1 ? Math.Sqrt(stdDevs[f] / (n - 1)) : 0.0;
        }

        return (means, stdDevs);
    }

    /// <summary>
    ///     Preserves the scoring function when either normalization mode or statistics change.
    /// </summary>
    /// <param name="means">New feature means, or null for raw inputs.</param>
    /// <param name="stdDevs">New standard deviations, or null for raw inputs.</param>
    private void WarmStartWeightsForNormalizationChange(double[]? means, double[]? stdDevs)
    {
        var bias = new[] { _bias };
        var limits = TrainingMath.RebaseLimits((_weightLimits, new[] { _biasLimit }), _featureMeans, _featureStdDevs, means, stdDevs);
        if (!TrainingMath.RebaseInputLayer(_weights, bias, _featureMeans, _featureStdDevs, means, stdDevs))
        {
            return;
        }

        _bias = bias[0];
        _weightLimits = limits.Weights;
        _biasLimit = limits.Biases[0];
        if (_logger is not null && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "LearnedScoringStrategy: Rescaled weights into {Space} feature space (warm start) after normalization change (generation {Gen})",
                means is not null ? "standardized" : "raw",
                _trainingGeneration);
        }
    }

    /// <summary>
    ///     Standardizes feature vectors in-place using Z-score normalization.
    ///     Features with zero or near-zero standard deviation are left unchanged.
    /// </summary>
    /// <param name="vectors">The feature vectors to standardize (modified in-place).</param>
    /// <param name="means">The per-feature means.</param>
    /// <param name="stdDevs">The per-feature standard deviations.</param>
    internal static void StandardizeVectors(double[][] vectors, double[] means, double[] stdDevs)
    {
        foreach (var t in vectors)
        {
            StandardizeSingleVector(t, means, stdDevs);
        }
    }

    /// <summary>
    ///     Standardizes a single feature vector in-place using Z-score normalization.
    ///     Features with zero or near-zero standard deviation are left unchanged.
    /// </summary>
    /// <param name="vector">The feature vector to standardize (modified in-place).</param>
    /// <param name="means">The per-feature means.</param>
    /// <param name="stdDevs">The per-feature standard deviations.</param>
    internal static void StandardizeSingleVector(double[] vector, double[] means, double[] stdDevs)
    {
        var featureCount = Math.Min(vector.Length, means.Length);
        for (var f = 0; f < featureCount; f++)
        {
            if (stdDevs[f] > 1e-8)
            {
                vector[f] = (vector[f] - means[f]) / stdDevs[f];
            }
        }
    }

    /// <summary>
    ///     Creates a deep clone of a jagged vector array. Used to create per-fold/per-split working copies so that in-place standardization does not mutate the raw (unstandardized) source vectors.
    /// </summary>
    /// <param name="source">The source vectors to clone.</param>
    /// <returns>A new array with independently cloned inner arrays.</returns>
    internal static double[][] CloneVectors(double[][] source)
    {
        var clone = new double[source.Length][];
        for (var i = 0; i < source.Length; i++)
        {
            clone[i] = (double[])source[i].Clone();
        }

        return clone;
    }

    /// <summary>
    ///     Computes the weighted mean squared error loss on a subset of examples.
    /// </summary>
    private static double ComputeMseLoss(
        IReadOnlyList<TrainingExample> examples,
        double[][] precomputedVectors,
        double[] effectiveWeights,
        int[] indices,
        double[] weights,
        double bias)
    {
        var totalLoss = 0.0;
        var totalWeight = 0.0;

        foreach (var idx in indices)
        {
            var predicted = Math.Clamp(ScoringHelper.ComputeRawScore(precomputedVectors[idx], weights, bias), 0.0, 1.0);
            var error = predicted - examples[idx].Label;
            var w = effectiveWeights[idx];
            totalLoss += w * error * error;
            totalWeight += w;
        }

        return totalWeight > 0 ? totalLoss / totalWeight : double.NaN;
    }

    /// <summary>
    ///     Trains a single train/validation split with optional early stopping.
    /// </summary>
    private double TrainSingleSplit(
        IReadOnlyList<TrainingExample> examples,
        double[][] precomputedVectors,
        double[] effectiveWeights,
        int[] trainIndices,
        int[] valIndices,
        Random rng,
        bool useEarlyStopping)
    {
        useEarlyStopping = useEarlyStopping && valIndices.Length >= MinValidationExamples;

        trainIndices = (int[])trainIndices.Clone();

        var bestWeights = (double[])_weights.Clone();
        var best = (Loss: double.MaxValue, Bias: _bias, Patience: 0);

        var maxEpochs = useEarlyStopping ? MaxTrainingEpochs : MaxEpochsWithoutEarlyStopping;

        for (var epoch = 0; epoch < maxEpochs; epoch++)
        {
            // Cosine annealing learning rate decay
            var lr = DefaultLearningRate * 0.5 * (1.0 + Math.Cos(Math.PI * epoch / maxEpochs));

            ApplyTrainingEpoch(examples, precomputedVectors, effectiveWeights, trainIndices, rng, lr);

            if (useEarlyStopping && valIndices.Length > 0 && CheckEarlyStopping(
                    examples,
                    precomputedVectors,
                    effectiveWeights,
                    valIndices,
                    bestWeights,
                    ref best))
            {
                break;
            }
        }

        return best.Loss < double.MaxValue
            ? best.Loss
            : ComputeTrainingLoss(examples, precomputedVectors, effectiveWeights, _weights, _bias);
    }

    private void ApplyTrainingEpoch(IReadOnlyList<TrainingExample> examples, double[][] vectors, double[] weights, int[] fitting, Random rng, double rate)
    {
        for (var index = fitting.Length - 1; index > 0; index--)
        {
            var shuffled = rng.Next(index + 1);
            (fitting[index], fitting[shuffled]) = (fitting[shuffled], fitting[index]);
        }

        foreach (var index in fitting)
        {
            ApplySgdUpdate(examples, vectors, weights, index, rate);
        }
    }

    /// <summary>
    ///     Applies a single SGD weight/bias update for one training example.
    /// </summary>
    /// <param name="examples">Training examples with features and labels.</param>
    /// <param name="precomputedVectors">The per-example feature vectors (possibly standardized).</param>
    /// <param name="effectiveWeights">Per-example temporal-decay sample weights.</param>
    /// <param name="idx">Index of the example to update on.</param>
    /// <param name="lr">The current (cosine-annealed) learning rate for this epoch.</param>
    private void ApplySgdUpdate(
        IReadOnlyList<TrainingExample> examples,
        double[][] precomputedVectors,
        double[] effectiveWeights,
        int idx,
        double lr)
    {
        var vector = precomputedVectors[idx];
        var sampleWeight = effectiveWeights[idx];

        if (sampleWeight < MinSampleWeight)
        {
            return;
        }

        var z = ScoringHelper.ComputeRawScore(vector, _weights, _bias);
        var predicted = Math.Clamp(z, 0.0, 1.0);
        var error = (predicted - examples[idx].Label) * sampleWeight;

        // Saturation guard: skip gradient update when the raw score is already clamped AND the gradient would push it further into saturation.
        if ((z <= 0 && error > 0) || (z >= 1 && error < 0))
        {
            return;
        }

        var len = Math.Min(vector.Length, _weights.Length);
        for (var i = 0; i < len; i++)
        {
            var gradient = (error * vector[i]) + (L2Lambda * _weights[i]);
            _weights[i] = Math.Clamp(_weights[i] - (lr * gradient), -_weightLimits[i], _weightLimits[i]);
        }

        _bias = Math.Clamp(_bias - (lr * error), -_biasLimit, _biasLimit);
    }

    /// <summary>
    ///     Evaluates the early-stopping criterion after an epoch, tracking the best-so-far weights.
    /// </summary>
    /// <param name="examples">Training examples with features and labels.</param>
    /// <param name="precomputedVectors">The per-example feature vectors (possibly standardized).</param>
    /// <param name="effectiveWeights">Per-example temporal-decay sample weights.</param>
    /// <param name="valIndices">Indices of the validation subset.</param>
    /// <param name="bestWeights">The best-so-far weight snapshot buffer (updated in-place).</param>
    /// <param name="best">Best validation loss, corresponding bias and consecutive-no-improvement count.</param>
    /// <returns>True if early stopping should break the epoch loop; otherwise false.</returns>
    private bool CheckEarlyStopping(
        IReadOnlyList<TrainingExample> examples,
        double[][] precomputedVectors,
        double[] effectiveWeights,
        int[] valIndices,
        double[] bestWeights,
        ref (double Loss, double Bias, int Patience) best)
    {
        var valLoss = ComputeMseLoss(
            examples,
            precomputedVectors,
            effectiveWeights,
            valIndices,
            _weights,
            _bias);

        if (valLoss < best.Loss - EarlyStoppingMinDelta)
        {
            best.Loss = valLoss;
            best.Patience = 0;
            Array.Copy(_weights, bestWeights, _weights.Length);
            best.Bias = _bias;
        }
        else
        {
            best.Patience++;
            if (best.Patience >= EarlyStoppingPatience)
            {
                Array.Copy(bestWeights, _weights, _weights.Length);
                _bias = best.Bias;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Computes the weighted training loss across all examples (used when no validation split).
    /// </summary>
    private static double ComputeTrainingLoss(
        IReadOnlyList<TrainingExample> examples,
        double[][] precomputedVectors,
        double[] effectiveWeights,
        double[] weights,
        double bias)
    {
        var totalLoss = 0.0;
        var totalWeight = 0.0;

        for (var idx = 0; idx < examples.Count; idx++)
        {
            var predicted = Math.Clamp(ScoringHelper.ComputeRawScore(precomputedVectors[idx], weights, bias), 0.0, 1.0);
            var error = predicted - examples[idx].Label;
            var w = effectiveWeights[idx];
            totalLoss += w * error * error;
            totalWeight += w;
        }

        return totalWeight > 0 ? totalLoss / totalWeight : double.NaN;
    }

    /// <summary>
    ///     Logs per-feature importance based on absolute weight magnitudes. For a linear model, |weight[f]| directly indicates feature f's influence on the score.
    /// </summary>
    private void LogFeatureImportance()
    {
        if (_logger is null || !_logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var inputSize = _weights.Length;

        // Sort by absolute weight descending for readability
        var ranked = new (string Name, double Weight)[inputSize];
        for (var i = 0; i < inputSize; i++)
        {
            ranked[i] = (ScoringHelper.GetFeatureName((FeatureIndex)i), _weights[i]);
        }

        Array.Sort(ranked, (a, b) => Math.Abs(b.Weight).CompareTo(Math.Abs(a.Weight)));

        var parts = new string[ranked.Length];
        for (var i = 0; i < ranked.Length; i++)
        {
            parts[i] = string.Format(CultureInfo.InvariantCulture, "{0}={1:F4}", ranked[i].Name, ranked[i].Weight);
        }

        _logger.LogDebug(
            "LearnedScoringStrategy feature weights (sorted by |w|): {FeatureWeights}",
            string.Join(", ", parts));
    }

    /// <summary>
    ///     Checks whether all elements in the array are finite (not NaN or Infinity).
    /// </summary>
    private static bool AllFinite(double[] values)
    {
        return values.All(double.IsFinite);
    }

    /// <summary>
    ///     Tries to load persisted weights from disk.
    /// </summary>
    private void TryLoadWeights()
    {
        if (string.IsNullOrEmpty(_weightsPath) || !File.Exists(_weightsPath))
        {
            return;
        }

        if (!IsWeightsFileWithinSizeLimit(_weightsPath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_weightsPath);
            var data = JsonSerializer.Deserialize<WeightsData>(json);
            if (TryReportSupersededWeights(data, json))
            {
                return;
            }

            ApplyLoadedWeights(data);
        }
        catch (IOException ex)
        {
            // Graceful fallback to default weights on I/O error - log for diagnostics
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to load weights", ex.HResult);
        }
        catch (UnauthorizedAccessException ex)
        {
            // Graceful fallback to default weights on access denied - log for diagnostics
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to load weights (access denied)", ex.HResult);
        }
        catch (JsonException ex)
        {
            // Graceful fallback to default weights on parse error - log for diagnostics
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to parse weights", ex.HResult);
        }
    }

    private bool TryReportSupersededWeights(WeightsData? data, string json)
    {
        if (data is not { Version: 5 })
        {
            return false;
        }

        using var document = JsonDocument.Parse(json);
        if (!SupersededModelSchema.IsIntactLearnedFile(data, document.RootElement))
        {
            return false;
        }

        if (_logger?.IsEnabled(LogLevel.Information) == true)
        {
            _logger.LogInformation(
                "LearnedScoringStrategy: Ignoring intact legacy weights (file version={FileVersion}, expected={ExpectedVersion}, featureCount={FeatureCount}). "
                + "Expected schema replacement; legacy weights were not loaded or converted, and the file was retained. Fresh fitting is available in Activate mode.",
                data.Version,
                CurrentWeightsVersion,
                data.Weights.Length);
        }

        return true;
    }

    /// <summary>
    ///     Guards against corrupted/replaced oversized weights files before reading into memory.
    /// </summary>
    /// <param name="weightsPath">The path to the persisted weights file.</param>
    /// <returns>True if the file is within the size limit and safe to read; otherwise false.</returns>
    private bool IsWeightsFileWithinSizeLimit(string weightsPath)
    {
        // Guard against corrupted/replaced oversized files before reading into memory.
        // Linear weights JSON is tiny (~10 KB); a 5 MB ceiling gives ample headroom.
        const long MaxWeightsFileSizeBytes = 5 * 1024 * 1024;
        if (new FileInfo(weightsPath).Length > MaxWeightsFileSizeBytes)
        {
            _logger?.LogWarning(
                "LearnedScoringStrategy: Weights file exceeds {LimitMB}MB ({Path}). Skipping load.",
                MaxWeightsFileSizeBytes / (1024 * 1024),
                weightsPath);
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Validates and applies deserialized weights to the instance fields, resetting to defaults on version mismatch, non-finite values, or mismatched standardization statistics.
    /// </summary>
    /// <param name="data">The deserialized weights container, or null if deserialization returned null.</param>
    private void ApplyLoadedWeights(WeightsData? data)
    {
        if (data is null)
        {
            return;
        }

        var weights = data.Weights;
        if (weights is not { Length: CandidateFeatures.FeatureCount } || data.Version != CurrentWeightsVersion || !ModelInputFeatures.IsSupportedPolicy(data.ModelInputPolicyVersion))
        {
            // Unsupported schemas are rejected without rewriting their files.
            _logger?.LogWarning(
                "LearnedScoringStrategy: Discarding persisted weights (file version={FileVersion}, "
                + "expected={ExpectedVersion}, featureCount={FeatureCount}). Resetting to defaults",
                data.Version,
                CurrentWeightsVersion,
                weights?.Length ?? -1);
            return;
        }

        if (!AllFinite(weights) || !double.IsFinite(data.Bias))
        {
            _logger?.LogWarning(
                "LearnedScoringStrategy: Discarding persisted weights containing NaN/Infinity values. Resetting to defaults");
            return;
        }

        // Keep validation and assignments atomic with respect to Score()/Train().
        lock (_syncRoot)
        {
            if (!TrainingMath.ValidNormalization(data.FeatureMeans, data.FeatureStdDevs, CandidateFeatures.FeatureCount)
                || !ValidOptionalCoordinates(data.ImputationMeans))
            {
                // Normalized weights cannot be used safely without their matching statistics.
                _weights = DefaultWeights.CreateWeightArray();
                _bias = DefaultWeights.Bias;
                _trainingGeneration = 0;
                _featureMeans = null;
                _featureStdDevs = null;
                _logger?.LogWarning(
                    "LearnedScoringStrategy: Discarding weights + mismatched standardization stats (means={MeansLen}, stdDevs={StdDevsLen})",
                    data.FeatureMeans?.Length ?? -1,
                    data.FeatureStdDevs?.Length ?? -1);
                return;
            }

            var validLimits = ValidWeightLimits(data);
            _weights = weights;
            _bias = data.Bias;
            _trainingGeneration = data.TrainingGeneration;
            _featureMeans = data.FeatureMeans;
            _featureStdDevs = data.FeatureStdDevs;
            _imputationMeans = data.ImputationMeans;
            _modelInputPolicyVersion = data.ModelInputPolicyVersion;
            _weightLimits = validLimits ? (double[])data.WeightLimits!.Clone() : weights.Select(weight => Math.Max(2.0, Math.Abs(weight))).ToArray();
            _biasLimit = validLimits ? data.BiasLimit!.Value : Math.Max(1.0, Math.Abs(data.Bias));
            _hasTrainedWeights = true;
            _hasPersistedWeights = true;
        }
    }

    /// <summary>
    ///     Persists current weights to disk synchronously.
    /// </summary>
    private bool TrySaveWeights()
    {
        if (string.IsNullOrEmpty(_weightsPath))
        {
            // No path configured means in-memory-only operation; there is no persisted file whose freshness
            // could go out of sync, so treat this as a successful no-op.
            return true;
        }

        try
        {
            using var mutation = Plugin.Instance?.EnterDataMutation(_weightsPath);
            var dir = Path.GetDirectoryName(_weightsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // Snapshot and serialize under lock to ensure consistency with concurrent Train() calls
            string json;
            lock (_syncRoot)
            {
                var data = new WeightsData
                {
                    Weights = (double[])_weights.Clone(),
                    Bias = _bias,
                    FeatureMeans = _featureMeans is not null ? (double[])_featureMeans.Clone() : null,
                    FeatureStdDevs = _featureStdDevs is not null ? (double[])_featureStdDevs.Clone() : null,
                    ImputationMeans = _imputationMeans is not null ? (double[])_imputationMeans.Clone() : null,
                    ModelInputPolicyVersion = _modelInputPolicyVersion,
                    WeightLimits = (double[])_weightLimits.Clone(),
                    BiasLimit = _biasLimit,
                    TrainingGeneration = _trainingGeneration,
                    UpdatedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    Version = CurrentWeightsVersion
                };
                json = JsonSerializer.Serialize(data, SerializerOptions);
            }

            // Use AtomicFile so a transient Windows AV/indexer sharing violation on the final File.Move gets a bounded retry instead of silently dropping the save (it also cleans up temp files).
            AtomicFile.WriteAllText(_weightsPath, json);
            lock (_syncRoot)
            {
                _hasPersistedWeights = true;
            }

            return true;
        }
        catch (IOException ex)
        {
            // Non-critical - log for diagnostics but don't fail
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to save weights", ex.HResult);
        }
        catch (UnauthorizedAccessException ex)
        {
            // Non-critical - log for diagnostics but don't fail
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to save weights (access denied)", ex.HResult);
        }
        catch (System.Security.SecurityException ex)
        {
            // Non-critical - platform security policy denied write; nothing we can do here.
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to save weights (security policy)", ex.HResult);
        }
        catch (NotSupportedException ex)
        {
            // Non-critical - path/filesystem does not support the operation (e.g. reserved names).
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to save weights (unsupported path)", ex.HResult);
        }
        catch (ArgumentException ex)
        {
            // Non-critical - malformed path characters surfaced by the OS layer. Weight path is
            // plugin-configured; this indicates a config error, not a runtime failure to recover from.
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to save weights (invalid path)", ex.HResult);
        }
        catch (JsonException ex)
        {
            // Non-critical - log for diagnostics but don't fail
            ReportPersistenceFailure("LearnedScoringStrategy: Failed to serialize weights", ex.HResult);
        }

        // Any catch above means the weights are not persisted; report that so callers do not treat the
        // in-memory weights as durably saved.
        return false;
    }

    private void ReportPersistenceFailure(string operation, int hResult)
        => _logger?.LogWarning("{Operation}. HResult {HResult}", operation, hResult);

    /// <summary>Calibration-only checkpoint evidence for this fitting run, not independent ranking approval.</summary>
    /// <param name="SelectedEpoch">The earliest minimum-loss checkpoint, including the rebased start at zero.</param>
    /// <param name="InitialLoss">Loss before the first fitting update.</param>
    /// <param name="BestLoss">Loss of the restored checkpoint.</param>
    /// <param name="FinalLoss">Loss after the last budgeted update, before restoration.</param>
    internal sealed record FinalCalibrationResult(int SelectedEpoch, double InitialLoss, double BestLoss, double FinalLoss);

    private sealed record FinalValidation((double Sum, int Count) KFoldLoss, IReadOnlyList<TrainingExample>? Calibration, DateTime ReferenceTime, double GenrePenaltyFloor, PredictionSnapshot InitialPrediction);

    private sealed record FinalCalibrationData(IReadOnlyList<TrainingExample> Rows, DateTime ReferenceTime, double GenrePenaltyFloor);

    internal sealed class ContextualMemberPredictor(IScoringStrategy source, double floor) : IScoringStrategy
    {
        public string Name => source.Name;

        public string NameKey => source.NameKey;

        public double Score(CandidateFeatures features) => ScoringHelper.ComputeContextualScore(source.Score(features), features, floor);

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => ScoringHelper.BuildMarginalExplanation(features, Score, Name);
    }

    /// <summary>Immutable inference state with no mutable optimizer or persistence ownership.</summary>
    internal sealed class PredictionSnapshot : IScoringStrategy
    {
        private readonly WeightsData _data;

        internal PredictionSnapshot(WeightsData capturedData)
        {
            ArgumentNullException.ThrowIfNull(capturedData);
            _data = new WeightsData
            {
                Weights = (double[])capturedData.Weights.Clone(),
                Bias = capturedData.Bias,
                FeatureMeans = CopyOptional(capturedData.FeatureMeans),
                FeatureStdDevs = CopyOptional(capturedData.FeatureStdDevs),
                ImputationMeans = CopyOptional(capturedData.ImputationMeans),
                ModelInputPolicyVersion = capturedData.ModelInputPolicyVersion,
                WeightLimits = CopyOptional(capturedData.WeightLimits),
                BiasLimit = capturedData.BiasLimit,
                TrainingGeneration = capturedData.TrainingGeneration,
                UpdatedAt = capturedData.UpdatedAt,
                Version = capturedData.Version
            };
        }

        /// <inheritdoc />
        public string Name => "Learned (Adaptive ML)";

        /// <inheritdoc />
        public string NameKey => "strategyLearned";

        /// <summary>Gets the preprocessing policy from the same immutable coordinates used by prediction.</summary>
        internal int ModelInputPolicyVersion => _data.ModelInputPolicyVersion;

        /// <summary>Gets the supported input dimensions of these exact immutable predictor coordinates.</summary>
        internal int InputFeatureCount => _data.Weights.Length;

        /// <inheritdoc />
        public double Score(CandidateFeatures features)
        {
            ArgumentNullException.ThrowIfNull(features);
            var vector = ArrayPool<double>.Shared.Rent(CandidateFeatures.FeatureCount);
            try
            {
                Array.Clear(vector, 0, CandidateFeatures.FeatureCount);
                return ComputePrediction(features, vector, _data.Weights, _data.Bias, (_data.FeatureMeans, _data.FeatureStdDevs), _data.ImputationMeans, _data.ModelInputPolicyVersion);
            }
            finally
            {
                ArrayPool<double>.Shared.Return(vector);
            }
        }

        /// <inheritdoc />
        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features)
            => ScoringHelper.BuildMarginalExplanation(features, Score, Name);

        /// <summary>Exports independent v6 parameter arrays, never the predictor's backing arrays.</summary>
        /// <returns>A mutable serialization copy.</returns>
        internal WeightsData ExportParameters() => new()
        {
            Weights = (double[])_data.Weights.Clone(),
            Bias = _data.Bias,
            FeatureMeans = CopyOptional(_data.FeatureMeans),
            FeatureStdDevs = CopyOptional(_data.FeatureStdDevs),
            ImputationMeans = CopyOptional(_data.ImputationMeans),
            ModelInputPolicyVersion = _data.ModelInputPolicyVersion,
            WeightLimits = CopyOptional(_data.WeightLimits),
            BiasLimit = _data.BiasLimit,
            TrainingGeneration = _data.TrainingGeneration,
            UpdatedAt = _data.UpdatedAt,
            Version = _data.Version
        };
    }

    /// <summary>
    ///     Serializable container for persisted weights.
    /// </summary>
    internal sealed class WeightsData
    {
        /// <summary>Gets or sets the model-owned preprocessing policy; absent metadata preserves exact legacy inputs.</summary>
        public int ModelInputPolicyVersion { get; set; }

        /// <summary>Gets or sets the feature weights array.</summary>
        public double[] Weights { get; set; } = [];

        /// <summary>Gets or sets the bias term.</summary>
        public double Bias { get; set; }

        /// <summary>Gets or sets the per-feature means for Z-score standardization.</summary>
        public double[]? FeatureMeans { get; set; }

        /// <summary>Gets or sets the per-feature standard deviations for Z-score standardization.</summary>
        public double[]? FeatureStdDevs { get; set; }

        /// <summary>Gets or sets the raw external imputation means used by the fitted model.</summary>
        public double[]? ImputationMeans { get; set; }

        /// <summary>Gets or sets the clamp envelopes in these exact fitting coordinates.</summary>
        public double[]? WeightLimits { get; set; }

        /// <summary>Gets or sets the matching bias envelope.</summary>
        public double? BiasLimit { get; set; }

        /// <summary>Gets or sets the training generation counter for seed variation.</summary>
        public int TrainingGeneration { get; set; }

        /// <summary>Gets or sets the ISO 8601 timestamp of the last update.</summary>
        public string UpdatedAt { get; set; } = string.Empty;

        /// <summary>Gets or sets the schema version.</summary>
        public int Version { get; set; }
    }
}
