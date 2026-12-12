using System.Collections.Concurrent;
using System.Reflection;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>
///     Tests for NeuralScoringStrategy: Forward-Pass, Backprop/Training, Adam optimizer, Weight Persistence, Xavier initialization, Sigmoid, Dropout.
/// </summary>
public sealed class NeuralScoringStrategyTests : IDisposable
{
    /// <summary>
    ///     Epsilon for dropout-mask equality checks. Mask entries are assigned via keep ? 1.0 : 0.0 in NeuralScoringStrategy (no arithmetic), so they are literally the double constants 0.0 and 1.0.
    /// </summary>
    private const double MaskEpsilon = 1e-12;

    private readonly string _tempDir;

    public NeuralScoringStrategyTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), "jf-neural-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch (DirectoryNotFoundException)
        {
            // best-effort cleanup - directory may already be gone
        }
        catch (IOException)
        {
            // best-effort cleanup - file may be locked on CI
        }
        catch (UnauthorizedAccessException)
        {
            // best-effort cleanup - permission edge cases on CI
        }

        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InternalValidationReturnsUnknownAgePreferencesToFittingWithoutCheckpointProof(bool knownValidation)
    {
        var features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .7, CombinedCriticScore = .6 };
        TrainingExample[] examples =
        [
            new() { Features = features.Copy(), IsObserved = true },
            new() { Features = features.Copy(), IsObserved = true, HasUnknownOutcomeAge = true },
            new() { Features = features.Copy(), IsObserved = true, HasUnknownOutcomeAge = !knownValidation },
            new() { Features = features.Copy(), IsObserved = true, HasUnknownOutcomeAge = true },
            new() { Features = features.Copy(), IsObserved = true, HasUnknownOutcomeAge = !knownValidation }
        ];
        var method = typeof(NeuralScoringStrategy).GetMethod("RestrictValidationToObservedExamples", BindingFlags.Static | BindingFlags.NonPublic)!;
        object[] arguments = [examples, new[] { 0 }, new[] { 1, 2, 3, 4 }, true];
        method.Invoke(null, arguments);
        var training = Assert.IsType<int[]>(arguments[1]);
        var validation = Assert.IsType<int[]>(arguments[2]);
        Assert.Equal(knownValidation, arguments[3]);
        Assert.Equal(knownValidation ? new[] { 0, 1, 3 } : new[] { 0, 1, 2, 3, 4 }, training);
        Assert.Equal(knownValidation ? new[] { 2, 4 } : [], validation);
        Assert.All(validation, index => Assert.False(examples[index].HasUnknownOutcomeAge));
        Assert.All(new[] { 1, 3 }, index => Assert.Contains(index, training));
    }

    // Name / NameKey

    [Fact]
    public void Name_ReturnsExpected()
    {
        var strategy = new NeuralScoringStrategy();
        Assert.Equal("Neural (Adaptive MLP)", strategy.Name);
        Assert.Equal("strategyNeural", strategy.NameKey);
    }

    // Sigmoid Tests

    [Fact]
    public void Sigmoid_Zero_ReturnsHalf()
    {
        Assert.Equal(0.5, NeuralScoringStrategy.Sigmoid(0.0), 10);
    }

    [Fact]
    public void Sigmoid_LargePositive_ApproachesOne()
    {
        var result = NeuralScoringStrategy.Sigmoid(100.0);
        Assert.True(result > 0.999, $"Sigmoid(100) should be ~1.0, got {result}");
        Assert.True(result <= 1.0);
    }

    [Fact]
    public void Sigmoid_LargeNegative_ApproachesZero()
    {
        var result = NeuralScoringStrategy.Sigmoid(-100.0);
        Assert.True(result < 0.001, $"Sigmoid(-100) should be ~0.0, got {result}");
        Assert.True(result >= 0.0);
    }

    [Fact]
    public void Sigmoid_IsMonotonic()
    {
        var prev = NeuralScoringStrategy.Sigmoid(-10.0);
        for (var x = -9.0; x <= 10.0; x += 1.0)
        {
            var current = NeuralScoringStrategy.Sigmoid(x);
            Assert.True(current >= prev, $"Sigmoid should be monotonically increasing: {prev} -> {current} at x={x}");
            prev = current;
        }
    }

    [Fact]
    public void Sigmoid_IsSymmetric()
    {
        // sigmoid(x) + sigmoid(-x) = 1
        for (var x = 0.1; x <= 5.0; x += 0.5)
        {
            var sum = NeuralScoringStrategy.Sigmoid(x) + NeuralScoringStrategy.Sigmoid(-x);
            Assert.Equal(1.0, sum, 10);
        }
    }

    // ForwardPass Tests

    [Fact]
    public void ForwardPass_AllZeroWeights_ReturnsSigmoidZero()
    {
        var inputSize = CandidateFeatures.FeatureCount;
        var input = new double[inputSize];
        var wIH = new double[NeuralScoringStrategy.Hidden1Size * inputSize];
        var bH1 = new double[NeuralScoringStrategy.Hidden1Size];
        var wH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size];
        var bH2 = new double[NeuralScoringStrategy.Hidden2Size];
        var wH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size];
        var bH3 = new double[NeuralScoringStrategy.Hidden3Size];
        var wH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size];
        var bH4 = new double[NeuralScoringStrategy.Hidden4Size];
        var wH4O = new double[NeuralScoringStrategy.Hidden4Size];
        var bO = 0.0;
        var h1Pre = new double[NeuralScoringStrategy.Hidden1Size];
        var h1Act = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Pre = new double[NeuralScoringStrategy.Hidden2Size];
        var h2Act = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Pre = new double[NeuralScoringStrategy.Hidden3Size];
        var h3Act = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Pre = new double[NeuralScoringStrategy.Hidden4Size];
        var h4Act = new double[NeuralScoringStrategy.Hidden4Size];

        var result = NeuralScoringStrategy.ForwardPass(
            input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, bO,
            h1Pre, h1Act, h2Pre, h2Act, h3Pre, h3Act, h4Pre, h4Act);

        // All zeros -> hidden pre-activation = 0 -> ReLU(0) = 0 -> output = sigmoid(0) = 0.5
        Assert.Equal(0.5, result, 10);
    }

    [Fact]
    public void ForwardPass_PositiveBias_IncreasesOutput()
    {
        var inputSize = CandidateFeatures.FeatureCount;
        var input = new double[inputSize];
        var wIH = new double[NeuralScoringStrategy.Hidden1Size * inputSize];
        var bH1 = new double[NeuralScoringStrategy.Hidden1Size];
        var wH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size];
        var bH2 = new double[NeuralScoringStrategy.Hidden2Size];
        var wH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size];
        var bH3 = new double[NeuralScoringStrategy.Hidden3Size];
        var wH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size];
        var bH4 = new double[NeuralScoringStrategy.Hidden4Size];
        var wH4O = new double[NeuralScoringStrategy.Hidden4Size];
        var bO = 2.0; // positive output bias
        var h1Pre = new double[NeuralScoringStrategy.Hidden1Size];
        var h1Act = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Pre = new double[NeuralScoringStrategy.Hidden2Size];
        var h2Act = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Pre = new double[NeuralScoringStrategy.Hidden3Size];
        var h3Act = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Pre = new double[NeuralScoringStrategy.Hidden4Size];
        var h4Act = new double[NeuralScoringStrategy.Hidden4Size];

        var result = NeuralScoringStrategy.ForwardPass(
            input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, bO,
            h1Pre, h1Act, h2Pre, h2Act, h3Pre, h3Act, h4Pre, h4Act);

        // sigmoid(2.0) ≈ 0.88
        Assert.True(result > 0.5, $"Positive bias should increase output, got {result}");
        Assert.Equal(NeuralScoringStrategy.Sigmoid(2.0), result, 10);
    }

    [Fact]
    public void Score_DefaultFeatures_ReturnsScoreInRange()
    {
        var strategy = new NeuralScoringStrategy();
        var score = strategy.Score(new CandidateFeatures());
        Assert.InRange(score, 0.0, 1.0);
    }

    [Fact]
    public void ForwardPass_OutputInZeroOneRange()
    {
        var inputSize = CandidateFeatures.FeatureCount;
        var rng = new Random(123);

        var input = new double[inputSize];
        var wIH = new double[NeuralScoringStrategy.Hidden1Size * inputSize];
        var bH1 = new double[NeuralScoringStrategy.Hidden1Size];
        var wH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size];
        var bH2 = new double[NeuralScoringStrategy.Hidden2Size];
        var wH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size];
        var bH3 = new double[NeuralScoringStrategy.Hidden3Size];
        var wH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size];
        var bH4 = new double[NeuralScoringStrategy.Hidden4Size];
        var wH4O = new double[NeuralScoringStrategy.Hidden4Size];
        var h1Pre = new double[NeuralScoringStrategy.Hidden1Size];
        var h1Act = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Pre = new double[NeuralScoringStrategy.Hidden2Size];
        var h2Act = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Pre = new double[NeuralScoringStrategy.Hidden3Size];
        var h3Act = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Pre = new double[NeuralScoringStrategy.Hidden4Size];
        var h4Act = new double[NeuralScoringStrategy.Hidden4Size];

        for (var i = 0; i < input.Length; i++)
        {
            input[i] = rng.NextDouble();
        }

        for (var i = 0; i < wIH.Length; i++)
        {
            wIH[i] = (rng.NextDouble() - 0.5) * 2;
        }

        for (var i = 0; i < wH1H2.Length; i++)
        {
            wH1H2[i] = (rng.NextDouble() - 0.5) * 2;
        }

        for (var i = 0; i < wH2H3.Length; i++)
        {
            wH2H3[i] = (rng.NextDouble() - 0.5) * 2;
        }

        for (var i = 0; i < wH3H4.Length; i++)
        {
            wH3H4[i] = (rng.NextDouble() - 0.5) * 2;
        }

        for (var i = 0; i < wH4O.Length; i++)
        {
            wH4O[i] = (rng.NextDouble() - 0.5) * 2;
        }

        var result = NeuralScoringStrategy.ForwardPass(
            input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, 0.0,
            h1Pre, h1Act, h2Pre, h2Act, h3Pre, h3Act, h4Pre, h4Act);
        Assert.InRange(result, 0.0, 1.0);
    }

    // Xavier Initialization Tests

    [Fact]
    public void XavierInit_WeightsAreNotAllZero()
    {
        var strategy = new NeuralScoringStrategy();
        var wH = strategy.GetCurrentWeightsHidden();
        var wO = strategy.GetCurrentWeightsOutput();

        Assert.True(wH.Any(w => Math.Abs(w) > 1e-10), "Hidden weights should not all be zero after Xavier init");
        Assert.True(wO.Any(w => Math.Abs(w) > 1e-10), "Output weights should not all be zero after Xavier init");
    }

    [Fact]
    public void XavierInit_IsDeterministic()
    {
        var s1 = new NeuralScoringStrategy();
        var s2 = new NeuralScoringStrategy();

        var wH1 = s1.GetCurrentWeightsHidden();
        var wH2 = s2.GetCurrentWeightsHidden();

        for (var i = 0; i < wH1.Length; i++)
        {
            Assert.Equal(wH1[i], wH2[i], 10);
        }
    }

    // Score Tests

    [Fact]
    public void Score_ReturnsValueBetweenZeroAndOne()
    {
        var strategy = new NeuralScoringStrategy();
        var features = new CandidateFeatures
        {
            GenreSimilarity = 0.8,
            CollaborativeScore = 0.5,
            CombinedCriticScore = 0.7,
            RecencyScore = 0.3,
            YearProximityScore = 0.9,
            GenreCount = 3,
            IsSeries = true
        };

        var score = strategy.Score(features);
        Assert.InRange(score, 0.0, 1.0);
    }

    [Fact]
    public void Score_AllZeroFeatures_ReturnsSomething()
    {
        var strategy = new NeuralScoringStrategy();
        var features = new CandidateFeatures();

        var score = strategy.Score(features);
        Assert.InRange(score, 0.0, 1.0);
    }

    [Fact]
    public void Score_IsDeterministic()
    {
        var strategy = new NeuralScoringStrategy();
        var features = new CandidateFeatures
        {
            GenreSimilarity = 0.6,
            CombinedCriticScore = 0.7,
            CollaborativeScore = 0.4
        };

        var score1 = strategy.Score(features);
        var score2 = strategy.Score(features);

        Assert.Equal(score1, score2, 10);
    }

    [Fact]
    public void Score_AfterDispose_ReturnsSafeScore()
    {
        var strategy = new NeuralScoringStrategy(null);
        strategy.Dispose();
        var score = strategy.Score(new CandidateFeatures());
        Assert.Equal(0.5, score, 10);
        Assert.False(strategy.HasTrainedWeights);
    }

    // ScoreWithExplanation Tests

    [Fact]
    public void ScoreWithExplanation_ReturnsValidExplanation()
    {
        var strategy = new NeuralScoringStrategy();
        var features = new CandidateFeatures
        {
            GenreSimilarity = 0.7,
            CollaborativeScore = 0.4,
            CombinedCriticScore = 0.6,
            RecencyScore = 0.5,
            YearProximityScore = 0.8,
            GenreCount = 3,
            UserRatingScore = 0.7
        };

        var explanation = strategy.ScoreWithExplanation(features);

        Assert.InRange(explanation.FinalScore, 0.0, 1.0);
        Assert.Equal("Neural (Adaptive MLP)", explanation.StrategyName);
        Assert.Equal(1.0, explanation.GenrePenaltyMultiplier, 10);
        Assert.False(string.IsNullOrEmpty(explanation.DominantSignal));
    }

    [Fact]
    public void ScoreWithExplanation_FinalScore_MatchesScore()
    {
        var strategy = new NeuralScoringStrategy();
        var features = new CandidateFeatures
        {
            GenreSimilarity = 0.5,
            CombinedCriticScore = 0.6,
            CollaborativeScore = 0.3
        };

        var score = strategy.Score(features);
        var explanation = strategy.ScoreWithExplanation(features);

        Assert.Equal(score, explanation.FinalScore, 8);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ScorePaths_ReleaseReadLockOnSuccessAndFailure(bool useRawVector, bool throwDuringForwardPass)
    {
        using var strategy = new NeuralScoringStrategy();
        var lockField = typeof(NeuralScoringStrategy).GetField("_rwLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        var rwLock = Assert.IsType<ReaderWriterLockSlim>(lockField.GetValue(strategy));
        var features = new CandidateFeatures();
        Func<double> score = useRawVector
            ? () => strategy.ScoreVector(features.ToVector())
            : () => strategy.Score(features);

        if (throwDuringForwardPass)
        {
            // Force a failure after acquisition, so the exception path must also release the lock.
            var weightsField = typeof(NeuralScoringStrategy).GetField("_weightsH4O", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(weightsField);
            weightsField.SetValue(strategy, Array.Empty<double>());
            Assert.Throws<IndexOutOfRangeException>(() => score());
        }
        else
        {
            Assert.InRange(score(), 0.0, 1.0);
        }

        Assert.False(rwLock.IsReadLockHeld);
        try
        {
            Assert.True(rwLock.TryEnterWriteLock(0));
        }
        finally
        {
            if (rwLock.IsWriteLockHeld)
            {
                rwLock.ExitWriteLock();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScorePaths_DisposedLockAtAcquisition_ReturnNeutralScore(bool useRawVector)
    {
        using var strategy = new NeuralScoringStrategy();
        var lockField = typeof(NeuralScoringStrategy).GetField("_rwLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        var rwLock = Assert.IsType<ReaderWriterLockSlim>(lockField.GetValue(strategy));

        // Deterministically model disposal between the initial flag check and acquisition.
        rwLock.Dispose();
        var features = new CandidateFeatures();
        var score = useRawVector ? strategy.ScoreVector(features.ToVector()) : strategy.Score(features);

        Assert.Equal(0.5, score);
        Assert.False(rwLock.IsReadLockHeld);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScorePaths_RecursiveAcquisition_DoesNotReleaseCallersLock(bool useRawVector)
    {
        using var strategy = new NeuralScoringStrategy();
        var lockField = typeof(NeuralScoringStrategy).GetField("_rwLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        var rwLock = Assert.IsType<ReaderWriterLockSlim>(lockField.GetValue(strategy));
        var features = new CandidateFeatures();
        Func<double> score = useRawVector
            ? () => strategy.ScoreVector(features.ToVector())
            : () => strategy.Score(features);

        try
        {
            rwLock.EnterReadLock();
            Assert.Throws<LockRecursionException>(() => score());
            Assert.True(rwLock.IsReadLockHeld);
        }
        finally
        {
            if (rwLock.IsReadLockHeld)
            {
                rwLock.ExitReadLock();
            }
        }
    }

    [Fact]
    public void ReadLock_StrategyDisposedOnAnotherThread_CanStillBeReleasedByOwner()
    {
        using var strategy = new NeuralScoringStrategy();
        var lockField = typeof(NeuralScoringStrategy).GetField("_rwLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        var rwLock = Assert.IsType<ReaderWriterLockSlim>(lockField.GetValue(strategy));
        Exception? disposeError = null;
        var disposeThread = new Thread(() => disposeError = Record.Exception(strategy.Dispose));

        try
        {
            rwLock.EnterReadLock();
            disposeThread.Start();
            Assert.True(disposeThread.Join(TimeSpan.FromSeconds(10)));
            Assert.Null(disposeError);
        }
        finally
        {
            // ExitReadLock validates ownership, not disposal; successful acquisition still needs release.
            if (rwLock.IsReadLockHeld)
            {
                rwLock.ExitReadLock();
            }
        }

        Assert.False(rwLock.IsReadLockHeld);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScoreWithExplanation_ReleasesReadLockOnSuccessAndFailure(bool throwDuringForwardPass)
    {
        using var strategy = new NeuralScoringStrategy();
        var lockField = typeof(NeuralScoringStrategy).GetField("_rwLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        var rwLock = Assert.IsType<ReaderWriterLockSlim>(lockField.GetValue(strategy));

        if (throwDuringForwardPass)
        {
            // Inject an invalid tensor to force an exception after the read lock was acquired.
            var weightsField = typeof(NeuralScoringStrategy).GetField("_weightsH4O", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(weightsField);
            weightsField.SetValue(strategy, Array.Empty<double>());
            Assert.Throws<IndexOutOfRangeException>(() => strategy.ScoreWithExplanation(new CandidateFeatures()));
        }
        else
        {
            var explanation = strategy.ScoreWithExplanation(new CandidateFeatures());
            Assert.InRange(explanation.FinalScore, 0.0, 1.0);
        }

        Assert.False(rwLock.IsReadLockHeld);
        try
        {
            Assert.True(rwLock.TryEnterWriteLock(0));
        }
        finally
        {
            if (rwLock.IsWriteLockHeld)
            {
                rwLock.ExitWriteLock();
            }
        }
    }

    [Fact]
    public void ScoreWithExplanation_DisposedLockAtAcquisition_ReturnsNeutralExplanation()
    {
        using var strategy = new NeuralScoringStrategy();
        var lockField = typeof(NeuralScoringStrategy).GetField("_rwLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        var rwLock = Assert.IsType<ReaderWriterLockSlim>(lockField.GetValue(strategy));

        // Model the disposal race after the initial _disposed check without timing or sleeps.
        rwLock.Dispose();
        var explanation = strategy.ScoreWithExplanation(new CandidateFeatures());

        Assert.Equal(0.5, explanation.FinalScore);
        Assert.Equal(strategy.Name, explanation.StrategyName);
        Assert.False(rwLock.IsReadLockHeld);
    }

    [Fact]
    public void ScoreWithExplanation_ZeroValuedNamedFeatures_CarryNoContribution()
    {
        // Regression gate: the MLP attribution is an input gradient, so a zero-valued feature can
        // still carry a nonzero attribution. The build path gates franchise/collection/popularity on
        // their raw value, so an absent signal must surface literal 0.0 and never become dominant.
        using var strategy = new NeuralScoringStrategy();
        var features = new CandidateFeatures
        {
            GenreSimilarity = 0.7,
            CombinedCriticScore = 0.6,
            CollaborativeScore = 0.4,
            FranchiseAffinity = 0.0,
            CollectionProgressionBoost = 0.0,
            PopularityScore = 0.0
        };

        var explanation = strategy.ScoreWithExplanation(features);

        Assert.Equal(0.0, explanation.FranchiseContribution);
        Assert.Equal(0.0, explanation.CollectionProgressionContribution);
        Assert.Equal(0.0, explanation.PopularityContribution);
    }

    // Training Tests

    [Fact]
    public void Train_TooFewExamples_ReturnsFalse()
    {
        var strategy = new NeuralScoringStrategy();
        var examples = new List<TrainingExample>();
        for (var i = 0; i < NeuralScoringStrategy.MinTrainingExamples - 1; i++)
        {
            examples.Add(new TrainingExample
            {
                Features = new CandidateFeatures { GenreSimilarity = 0.5 },
                Label = 1.0
            });
        }

        Assert.False(strategy.Train(examples));
    }

    [Fact]
    public void Train_MinimumExamples_ReturnsTrue()
    {
        var strategy = new NeuralScoringStrategy();
        var examples = GenerateExamples(NeuralScoringStrategy.MinTrainingExamples);

        Assert.True(strategy.Train(examples));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Train_OptionalHeldOutMetrics_UsesOnlySufficientHeldOutSlice(int heldOutCount)
    {
        using var strategy = new NeuralScoringStrategy();
        var examples = GenerateExamples(NeuralScoringStrategy.MinTrainingExamples);
        IReadOnlyList<TrainingExample>? heldOut = heldOutCount < 0
            ? null
            : Enumerable.Range(0, heldOutCount).Select(_ => new TrainingExample
            {
                Features = new CandidateFeatures { GenreSimilarity = 0.9 },
                Label = 0.0
            }).ToArray();

        Assert.True(strategy.Train(examples, heldOut));

        var metricsSource = heldOutCount >= 2 ? heldOut! : examples;
        var (precision, recall, ndcg) = RankingMetrics.ComputeAll(metricsSource, strategy);
        Assert.Equal(precision, strategy.LastPrecisionAtK);
        Assert.Equal(recall, strategy.LastRecallAtK);
        Assert.Equal(ndcg, strategy.LastNdcgAtK);
    }

    [Fact]
    public void Train_UpdatesWeights()
    {
        var strategy = new NeuralScoringStrategy();
        var initialWH = strategy.GetCurrentWeightsHidden();
        var initialWO = strategy.GetCurrentWeightsOutput();

        var examples = GenerateExamples(50);
        strategy.Train(examples);

        var updatedWH = strategy.GetCurrentWeightsHidden();
        var updatedWO = strategy.GetCurrentWeightsOutput();

        var anyHiddenChanged = false;
        for (var i = 0; i < initialWH.Length; i++)
        {
            if (Math.Abs(initialWH[i] - updatedWH[i]) > 1e-10)
            {
                anyHiddenChanged = true;
                break;
            }
        }

        var anyOutputChanged = false;
        for (var i = 0; i < initialWO.Length; i++)
        {
            if (Math.Abs(initialWO[i] - updatedWO[i]) > 1e-10)
            {
                anyOutputChanged = true;
                break;
            }
        }

        Assert.True(anyHiddenChanged, "Training should modify hidden weights");
        Assert.True(anyOutputChanged, "Training should modify output weights");
    }

    [Fact]
    public void Train_IncrementsGeneration()
    {
        var strategy = new NeuralScoringStrategy();
        Assert.Equal(0, strategy.TrainingGeneration);

        var examples = GenerateExamples(50);
        strategy.Train(examples);
        Assert.Equal(1, strategy.TrainingGeneration);

        strategy.Train(examples);
        Assert.Equal(2, strategy.TrainingGeneration);
    }

    [Fact]
    public void Train_AdamTimestepKeepsCountingAcrossRounds()
    {
        // Adam bias correction divides the moments by (1 - β^t): the timestep must
        // keep counting across Train calls because the moments persist. Restarting it
        // would inflate early-round steps ~10x (1 / (1 - β1)) against stale moments.
        // With exactly MinTrainingExamples (30) early stopping is off (no room for a
        // validation split), so each round performs exactly
        // MaxEpochsWithoutEarlyStopping (20) × 30 updates.
        using var strategy = new NeuralScoringStrategy();
        Assert.Equal(0, strategy.AdamTimestep);

        var examples = GenerateExamples(30);
        Assert.True(strategy.Train(examples));
        Assert.Equal(20 * 30, strategy.AdamTimestep);

        Assert.True(strategy.Train(examples));
        Assert.Equal(2 * 20 * 30, strategy.AdamTimestep);
    }

    [Fact]
    public void Train_SetsValidationLoss()
    {
        var strategy = new NeuralScoringStrategy();
        Assert.True(double.IsNaN(strategy.LastValidationLoss));

        var examples = GenerateExamples(50);
        strategy.Train(examples);

        Assert.False(double.IsNaN(strategy.LastValidationLoss));
        Assert.True(strategy.LastValidationLoss >= 0.0, "Validation loss should be non-negative");
    }

    [Fact]
    public void Train_WeightsStayClamped()
    {
        var strategy = new NeuralScoringStrategy();

        var examples = new List<TrainingExample>();
        for (var i = 0; i < 100; i++)
        {
            examples.Add(new TrainingExample
            {
                Features = new CandidateFeatures
                {
                    GenreSimilarity = 1.0,
                    CollaborativeScore = 1.0,
                    CombinedCriticScore = 1.0,
                    RecencyScore = 1.0,
                    YearProximityScore = 1.0,
                    GenreCount = 5,
                    IsSeries = true,
                    UserRatingScore = 1.0
                },
                Label = 1.0
            });
        }

        strategy.Train(examples);

        var wH = strategy.GetCurrentWeightsHidden();
        var wO = strategy.GetCurrentWeightsOutput();

        foreach (var w in wH)
        {
            Assert.InRange(w, -NeuralScoringStrategy.WeightClamp, NeuralScoringStrategy.WeightClamp);
        }

        foreach (var w in wO)
        {
            Assert.InRange(w, -NeuralScoringStrategy.WeightClamp, NeuralScoringStrategy.WeightClamp);
        }
    }

    [Fact]
    public void Train_MultipleTimes_ProducesFiniteLoss()
    {
        var strategy = new NeuralScoringStrategy();
        var examples = GenerateExamples(50);

        var holdout = GenerateExamples(20, seed: 7);
        strategy.Train(examples, holdout);
        var loss1 = strategy.LastValidationLoss;

        strategy.Train(examples, holdout);
        var loss2 = strategy.LastValidationLoss;

        Assert.False(double.IsNaN(loss1));
        Assert.False(double.IsNaN(loss2));
    }

    // Weight Persistence Tests

    [Fact]
    public void PersistsWeights_ToFile()
    {
        var weightsPath = Path.Join(_tempDir, "neural_weights.json");
        var strategy = new NeuralScoringStrategy(weightsPath);

        var examples = GenerateExamples(50);
        strategy.Train(examples);

        Assert.True(File.Exists(weightsPath), "Weights file should be created after training");

        var json = File.ReadAllText(weightsPath);
        Assert.Contains("WeightsIH", json);
        Assert.Contains("BiasH1", json);
        Assert.Contains("WeightsH1H2", json);
        Assert.Contains("BiasH2", json);
        Assert.Contains("WeightsH2H3", json);
        Assert.Contains("BiasH3", json);
        Assert.Contains("WeightsH3H4", json);
        Assert.Contains("BiasH4", json);
        Assert.Contains("WeightsH4O", json);
        Assert.Contains("BiasOutput", json);
        Assert.Contains("Version", json);
        Assert.Contains("TrainingGeneration", json);
        Assert.Contains("FeatureMeans", json);
        Assert.Contains("FeatureStdDevs", json);
    }

    [Fact]
    public void LoadsWeights_FromFile()
    {
        var weightsPath = Path.Join(_tempDir, "neural_weights2.json");

        var strategy1 = new NeuralScoringStrategy(weightsPath);
        var examples = GenerateExamples(50);
        strategy1.Train(examples);

        var savedWH = strategy1.GetCurrentWeightsHidden();
        var savedWH1H2 = strategy1.GetCurrentWeightsH1H2();
        var savedWH2H3 = strategy1.GetCurrentWeightsH2H3();
        var savedWH3H4 = strategy1.GetCurrentWeightsH3H4();
        var savedWO = strategy1.GetCurrentWeightsOutput();
        var savedGen = strategy1.TrainingGeneration;

        var strategy2 = new NeuralScoringStrategy(weightsPath);
        var loadedWH = strategy2.GetCurrentWeightsHidden();
        var loadedWH1H2 = strategy2.GetCurrentWeightsH1H2();
        var loadedWH2H3 = strategy2.GetCurrentWeightsH2H3();
        var loadedWH3H4 = strategy2.GetCurrentWeightsH3H4();
        var loadedWO = strategy2.GetCurrentWeightsOutput();

        for (var i = 0; i < savedWH.Length; i++)
        {
            Assert.Equal(savedWH[i], loadedWH[i], 10);
        }

        for (var i = 0; i < savedWH1H2.Length; i++)
        {
            Assert.Equal(savedWH1H2[i], loadedWH1H2[i], 10);
        }

        for (var i = 0; i < savedWH2H3.Length; i++)
        {
            Assert.Equal(savedWH2H3[i], loadedWH2H3[i], 10);
        }

        for (var i = 0; i < savedWH3H4.Length; i++)
        {
            Assert.Equal(savedWH3H4[i], loadedWH3H4[i], 10);
        }

        for (var i = 0; i < savedWO.Length; i++)
        {
            Assert.Equal(savedWO[i], loadedWO[i], 10);
        }

        Assert.Equal(savedGen, strategy2.TrainingGeneration);
    }

    [Fact]
    public void LoadedWeights_ProduceSameScore()
    {
        var weightsPath = Path.Join(_tempDir, "neural_weights3.json");

        var strategy1 = new NeuralScoringStrategy(weightsPath);
        var examples = GenerateExamples(50);
        strategy1.Train(examples);

        var features = new CandidateFeatures
        {
            GenreSimilarity = 0.7,
            CollaborativeScore = 0.4,
            CombinedCriticScore = 0.6,
            RecencyScore = 0.5,
            YearProximityScore = 0.8
        };

        var score1 = strategy1.Score(features);

        var strategy2 = new NeuralScoringStrategy(weightsPath);
        var score2 = strategy2.Score(features);

        Assert.Equal(score1, score2, 8);
    }

    [Fact]
    public void GracefulFallback_OnCorruptFile()
    {
        var weightsPath = Path.Join(_tempDir, "corrupt_neural.json");
        File.WriteAllText(weightsPath, "not valid json {{{");

        var strategy = new NeuralScoringStrategy(weightsPath);
        var score = strategy.Score(new CandidateFeatures { GenreSimilarity = 0.5 });

        Assert.InRange(score, 0.0, 1.0);
    }

    [Fact]
    public void GracefulFallback_OnNullJsonFile_ReturnsSafeScore()
    {
        var path = Path.Join(_tempDir, "null-weights.json");
        File.WriteAllText(path, "null");
        var strategy = new NeuralScoringStrategy(path);
        var score = strategy.Score(new CandidateFeatures());
        Assert.InRange(score, 0.0, 1.0);
    }

    [Fact]
    public void NullPath_WorksInMemoryOnly()
    {
        var strategy = new NeuralScoringStrategy(null);
        var examples = GenerateExamples(50);

        Assert.True(strategy.Train(examples));
        var score = strategy.Score(new CandidateFeatures { GenreSimilarity = 0.5 });
        Assert.InRange(score, 0.0, 1.0);
    }

    [Fact]
    public void VersionMismatch_DiscardsWeights()
    {
        var weightsPath = Path.Join(_tempDir, "old_version.json");

        var fakeData = new NeuralScoringStrategy.NeuralWeightsData
        {
            WeightsIH = new double[NeuralScoringStrategy.Hidden1Size * CandidateFeatures.FeatureCount],
            BiasH1 = new double[NeuralScoringStrategy.Hidden1Size],
            WeightsH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size],
            BiasH2 = new double[NeuralScoringStrategy.Hidden2Size],
            WeightsH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size],
            BiasH3 = new double[NeuralScoringStrategy.Hidden3Size],
            WeightsH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size],
            BiasH4 = new double[NeuralScoringStrategy.Hidden4Size],
            WeightsH4O = new double[NeuralScoringStrategy.Hidden4Size],
            BiasOutput = 999.0,
            Version = NeuralScoringStrategy.CurrentWeightsVersion - 1
        };

        var json = System.Text.Json.JsonSerializer.Serialize(fakeData);
        File.WriteAllText(weightsPath, json);

        var strategy = new NeuralScoringStrategy(weightsPath);
        var features = new CandidateFeatures();
        var score = strategy.Score(features);
        var expectedFreshScore = new NeuralScoringStrategy(null).Score(features);

        // Old-version weights should be discarded; score must match a freshly initialized strategy
        Assert.Equal(expectedFreshScore, score, 10);
    }

    // Constants Verification

    [Fact]
    public void MinTrainingExamples_Is30()
    {
        Assert.Equal(30, NeuralScoringStrategy.MinTrainingExamples);
    }

    [Fact]
    public void AdamHyperparameters_AreReasonable()
    {
        Assert.Equal(0.005, NeuralScoringStrategy.DefaultLearningRate);
        Assert.Equal(0.9, NeuralScoringStrategy.AdamBeta1);
        Assert.Equal(0.999, NeuralScoringStrategy.AdamBeta2);
        Assert.Equal(1e-8, NeuralScoringStrategy.AdamEpsilon);
    }

    [Fact]
    public void WeightClamp_Is3()
    {
        Assert.Equal(3.0, NeuralScoringStrategy.WeightClamp);
    }

    [Fact]
    public void XavierInit_InputHiddenWeights_CorrectLength()
    {
        var strategy = new NeuralScoringStrategy();
        var wIH = strategy.GetCurrentWeightsHidden();

        Assert.Equal(NeuralScoringStrategy.Hidden1Size * CandidateFeatures.FeatureCount, wIH.Length);
    }

    [Fact]
    public void XavierInit_H1H2Weights_CorrectLength()
    {
        var strategy = new NeuralScoringStrategy();
        var wH1H2 = strategy.GetCurrentWeightsH1H2();

        Assert.Equal(NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size, wH1H2.Length);
    }

    [Fact]
    public void XavierInit_H2H3Weights_CorrectLength()
    {
        var strategy = new NeuralScoringStrategy();
        var wH2H3 = strategy.GetCurrentWeightsH2H3();

        Assert.Equal(NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size, wH2H3.Length);
    }

    [Fact]
    public void XavierInit_OutputWeights_CorrectLength()
    {
        var strategy = new NeuralScoringStrategy();
        var wO = strategy.GetCurrentWeightsOutput();

        Assert.Equal(NeuralScoringStrategy.Hidden4Size, wO.Length);
    }

    [Fact]
    public void HeInit_InputHiddenWeights_WithinExpectedBounds()
    {
        var strategy = new NeuralScoringStrategy();
        var wIH = strategy.GetCurrentWeightsHidden();

        // He/Kaiming uniform for ReLU: limit = sqrt(6 / fan_in)
        var limit = Math.Sqrt(6.0 / CandidateFeatures.FeatureCount);

        foreach (var w in wIH)
        {
            Assert.InRange(w, -limit - 0.001, limit + 0.001);
        }
    }

    [Fact]
    public void XavierInit_OutputWeights_WithinExpectedBounds()
    {
        var strategy = new NeuralScoringStrategy();
        var wO = strategy.GetCurrentWeightsOutput();

        var limit = Math.Sqrt(6.0 / (NeuralScoringStrategy.Hidden4Size + 1));

        foreach (var w in wO)
        {
            Assert.InRange(w, -limit - 0.001, limit + 0.001);
        }
    }

    [Fact]
    public void ImplementsIScoringStrategy()
    {
        var strategy = new NeuralScoringStrategy();
        Assert.IsType<IScoringStrategy>(strategy, exactMatch: false);
    }

    [Fact]
    public void ImplementsITrainableStrategy()
    {
        var strategy = new NeuralScoringStrategy();
        Assert.IsType<ITrainableStrategy>(strategy, exactMatch: false);
    }

    // Four-Hidden-Layer Architecture Tests

    [Fact]
    public void Hidden1Size_MatchesExpansionFactor()
    {
        // 82 = 2× InputSize (41) - expansion factor for tabular MLPs.
        Assert.Equal(82, NeuralScoringStrategy.Hidden1Size);
    }

    [Fact]
    public void Hidden2Size_IsV3Value()
    {
        // 24 -> 96 (widest layer; feature-interaction composition capacity).
        Assert.Equal(96, NeuralScoringStrategy.Hidden2Size);
    }

    [Fact]
    public void Hidden3Size_IsV3Value()
    {
        // 12 -> 48 (half of Hidden2; compression stage).
        Assert.Equal(48, NeuralScoringStrategy.Hidden3Size);
    }

    [Fact]
    public void Hidden4Size_IsV3Value()
    {
        // 6 -> 24 (final layer feeding the sigmoid output).
        Assert.Equal(24, NeuralScoringStrategy.Hidden4Size);
    }

    [Fact]
    public void CurrentWeightsVersion_IsV6()
    {
        // V6 requires the shared 41 inputs and the 82-neuron input representation.
        Assert.Equal(6, NeuralScoringStrategy.CurrentWeightsVersion);
    }

    [Fact]
    public void H1H2Weights_AreNotAllZero()
    {
        var strategy = new NeuralScoringStrategy();
        var wH1H2 = strategy.GetCurrentWeightsH1H2();

        Assert.True(wH1H2.Any(w => Math.Abs(w) > 1e-10), "H1→H2 weights should not all be zero after Xavier init");
    }

    [Fact]
    public void H2H3Weights_AreNotAllZero()
    {
        var strategy = new NeuralScoringStrategy();
        var wH2H3 = strategy.GetCurrentWeightsH2H3();

        Assert.True(wH2H3.Any(w => Math.Abs(w) > 1e-10), "H2→H3 weights should not all be zero after Xavier init");
    }

    [Fact]
    public void L2Lambda_Is0004()
    {
        Assert.Equal(0.004, NeuralScoringStrategy.L2Lambda);
    }

    [Fact]
    public void EarlyStoppingPatience_Is6()
    {
        Assert.Equal(6, NeuralScoringStrategy.EarlyStoppingPatience);
    }

    // Dropout Tests

    [Fact]
    public void Train_WithDropoutActive_ConvergesAndStaysFinite()
    {
        // Dropout-on backprop must be numerically correct AND stable. With inverted dropout the activation is a = mask · relu(pre) · invKeep, so the error propagated into each hidden layer's pre-activation carries exactly one invKeep factor.
        var trainCount = NeuralScoringStrategy.MinExamplesForDropout * 6; // comfortably dropout-active
        Assert.True(trainCount >= NeuralScoringStrategy.MinExamplesForDropout);

        var strategy = new NeuralScoringStrategy();
        var examples = GenerateExamples(trainCount);

        Assert.True(strategy.Train(examples));

        // (a) Finite, non-negative validation loss - no NaN/Inf from mis-scaled gradients.
        Assert.False(double.IsNaN(strategy.LastValidationLoss));
        Assert.False(double.IsInfinity(strategy.LastValidationLoss));
        Assert.True(strategy.LastValidationLoss >= 0.0);

        // (b) The signal was actually learned: a strong-genre-match candidate must score higher
        // than a weak-genre-match one. Divergent or wrongly-signed gradients would break this.
        var strong = strategy.Score(new CandidateFeatures { GenreSimilarity = 1.0 });
        var weak = strategy.Score(new CandidateFeatures { GenreSimilarity = 0.0 });
        Assert.True(double.IsFinite(strong) && double.IsFinite(weak));
        Assert.True(
            strong > weak,
            $"Dropout-active training should learn the genre signal (strong={strong:F4} should exceed weak={weak:F4})");
    }

    [Fact]
    public void DropoutKeepProbability_Is080()
    {
        // Mid-range 20% drop rate for small tabular MLPs.
        Assert.Equal(0.8, NeuralScoringStrategy.DropoutKeepProbability);
    }

    [Fact]
    public void MinExamplesForDropout_ExceedsMinTrainingExamples()
    {
        // Contract: dropout only kicks in when there are enough examples that per-sample gradient starvation is unlikely.
        Assert.True(
            NeuralScoringStrategy.MinExamplesForDropout > NeuralScoringStrategy.MinTrainingExamples,
            $"MinExamplesForDropout ({NeuralScoringStrategy.MinExamplesForDropout}) must be greater than "
            + $"MinTrainingExamples ({NeuralScoringStrategy.MinTrainingExamples}) so the minimum-training case is dropout-free");
    }

    [Fact]
    public void ForwardPassTraining_KeepProbabilityOne_MatchesForwardPass()
    {
        // Contract: with keep-probability >= 1.0 the training-time forward pass must be bit-identical to the deterministic inference-time forward pass.
        var inputSize = CandidateFeatures.FeatureCount;
        var rng = new Random(7);
        var input = new double[inputSize];
        for (var i = 0; i < inputSize; i++)
        {
            input[i] = rng.NextDouble();
        }

        // Realistic non-zero weights so the ReLU path is actually exercised in both directions.
        var wIH = new double[NeuralScoringStrategy.Hidden1Size * inputSize];
        for (var i = 0; i < wIH.Length; i++)
        {
            wIH[i] = (rng.NextDouble() - 0.5) * 2.0;
        }

        var bH1 = new double[NeuralScoringStrategy.Hidden1Size];
        var wH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size];
        for (var i = 0; i < wH1H2.Length; i++)
        {
            wH1H2[i] = (rng.NextDouble() - 0.5) * 2.0;
        }

        var bH2 = new double[NeuralScoringStrategy.Hidden2Size];
        var wH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size];
        for (var i = 0; i < wH2H3.Length; i++)
        {
            wH2H3[i] = (rng.NextDouble() - 0.5) * 2.0;
        }

        var bH3 = new double[NeuralScoringStrategy.Hidden3Size];
        var wH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size];
        for (var i = 0; i < wH3H4.Length; i++)
        {
            wH3H4[i] = (rng.NextDouble() - 0.5) * 2.0;
        }

        var bH4 = new double[NeuralScoringStrategy.Hidden4Size];
        var wH4O = new double[NeuralScoringStrategy.Hidden4Size];
        for (var i = 0; i < wH4O.Length; i++)
        {
            wH4O[i] = (rng.NextDouble() - 0.5) * 2.0;
        }

        var h1PreA = new double[NeuralScoringStrategy.Hidden1Size];
        var h1ActA = new double[NeuralScoringStrategy.Hidden1Size];
        var h2PreA = new double[NeuralScoringStrategy.Hidden2Size];
        var h2ActA = new double[NeuralScoringStrategy.Hidden2Size];
        var h3PreA = new double[NeuralScoringStrategy.Hidden3Size];
        var h3ActA = new double[NeuralScoringStrategy.Hidden3Size];
        var h4PreA = new double[NeuralScoringStrategy.Hidden4Size];
        var h4ActA = new double[NeuralScoringStrategy.Hidden4Size];

        var expected = NeuralScoringStrategy.ForwardPass(
            input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, 0.0,
            h1PreA, h1ActA, h2PreA, h2ActA, h3PreA, h3ActA, h4PreA, h4ActA);

        var h1PreB = new double[NeuralScoringStrategy.Hidden1Size];
        var h1ActB = new double[NeuralScoringStrategy.Hidden1Size];
        var h2PreB = new double[NeuralScoringStrategy.Hidden2Size];
        var h2ActB = new double[NeuralScoringStrategy.Hidden2Size];
        var h3PreB = new double[NeuralScoringStrategy.Hidden3Size];
        var h3ActB = new double[NeuralScoringStrategy.Hidden3Size];
        var h4PreB = new double[NeuralScoringStrategy.Hidden4Size];
        var h4ActB = new double[NeuralScoringStrategy.Hidden4Size];
        var h1Mask = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Mask = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Mask = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Mask = new double[NeuralScoringStrategy.Hidden4Size];

        var actual = NeuralScoringStrategy.ForwardPassTraining(
            input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, 0.0,
            h1PreB, h1ActB, h2PreB, h2ActB, h3PreB, h3ActB, h4PreB, h4ActB,
            h1Mask, h2Mask, h3Mask, h4Mask,
            new Random(0), // seed irrelevant when dropout is off
            keepProbability: 1.0,
            invKeepScale: 1.0);

        // Bit-identical output, and every mask value must be 1.0.
        Assert.Equal(expected, actual, 15);
        Assert.All(h1Mask, m => Assert.True(Math.Abs(m - 1.0) <= MaskEpsilon));
        Assert.All(h2Mask, m => Assert.True(Math.Abs(m - 1.0) <= MaskEpsilon));
        Assert.All(h3Mask, m => Assert.True(Math.Abs(m - 1.0) <= MaskEpsilon));
        Assert.All(h4Mask, m => Assert.True(Math.Abs(m - 1.0) <= MaskEpsilon));

        // And every buffer must match ForwardPass exactly (activations, pre-activations).
        for (var j = 0; j < NeuralScoringStrategy.Hidden1Size; j++)
        {
            Assert.Equal(h1PreA[j], h1PreB[j], 15);
            Assert.Equal(h1ActA[j], h1ActB[j], 15);
        }

        for (var j = 0; j < NeuralScoringStrategy.Hidden2Size; j++)
        {
            Assert.Equal(h2PreA[j], h2PreB[j], 15);
            Assert.Equal(h2ActA[j], h2ActB[j], 15);
        }

        for (var j = 0; j < NeuralScoringStrategy.Hidden3Size; j++)
        {
            Assert.Equal(h3PreA[j], h3PreB[j], 15);
            Assert.Equal(h3ActA[j], h3ActB[j], 15);
        }

        for (var j = 0; j < NeuralScoringStrategy.Hidden4Size; j++)
        {
            Assert.Equal(h4PreA[j], h4PreB[j], 15);
            Assert.Equal(h4ActA[j], h4ActB[j], 15);
        }
    }

    [Fact]
    public void ForwardPassTraining_KeepProbabilityZero_ProducesBiasOnlyOutput()
    {
        // With keepProbability=0.0 every unit is dropped; output = Sigmoid(biasOutput).
        // With all-zero biases biasOutput=0 so Sigmoid(0)=0.5.
        var inputSize = CandidateFeatures.FeatureCount;
        var input = new double[inputSize]; // all zeros
        var wIH = new double[NeuralScoringStrategy.Hidden1Size * inputSize]; // all zeros
        var bH1 = new double[NeuralScoringStrategy.Hidden1Size]; // all zeros
        var wH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size]; // all zeros
        var bH2 = new double[NeuralScoringStrategy.Hidden2Size]; // all zeros
        var wH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size]; // all zeros
        var bH3 = new double[NeuralScoringStrategy.Hidden3Size]; // all zeros
        var wH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size]; // all zeros
        var bH4 = new double[NeuralScoringStrategy.Hidden4Size]; // all zeros
        var wH4O = new double[NeuralScoringStrategy.Hidden4Size]; // all zeros

        var h1Pre = new double[NeuralScoringStrategy.Hidden1Size];
        var h1Act = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Pre = new double[NeuralScoringStrategy.Hidden2Size];
        var h2Act = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Pre = new double[NeuralScoringStrategy.Hidden3Size];
        var h3Act = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Pre = new double[NeuralScoringStrategy.Hidden4Size];
        var h4Act = new double[NeuralScoringStrategy.Hidden4Size];
        var h1Mask = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Mask = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Mask = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Mask = new double[NeuralScoringStrategy.Hidden4Size];

        var result = NeuralScoringStrategy.ForwardPassTraining(
            input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, 0.0,
            h1Pre, h1Act, h2Pre, h2Act, h3Pre, h3Act, h4Pre, h4Act,
            h1Mask, h2Mask, h3Mask, h4Mask,
            new Random(0),
            keepProbability: 0.0,
            invKeepScale: 1.0);

        Assert.Equal(0.5, result, 6);
    }

    [Fact]
    public void ForwardPassTraining_DropoutActive_ProducesZeroMaskEntries()
    {
        // Contract: with keep-p = 0.5 and a fair RNG, over Hidden2Size draws we expect roughly half the neurons to be dropped.
        var inputSize = CandidateFeatures.FeatureCount;
        var input = new double[inputSize];
        for (var i = 0; i < inputSize; i++)
        {
            input[i] = 1.0; // uniform input so every neuron would otherwise fire
        }

        var wIH = new double[NeuralScoringStrategy.Hidden1Size * inputSize];
        // Positive weights so every ReLU pre-activation is positive -> dropout is the only zero source.
        for (var i = 0; i < wIH.Length; i++)
        {
            wIH[i] = 0.1;
        }

        var bH1 = new double[NeuralScoringStrategy.Hidden1Size];
        var wH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size];
        for (var i = 0; i < wH1H2.Length; i++)
        {
            wH1H2[i] = 0.1;
        }

        var bH2 = new double[NeuralScoringStrategy.Hidden2Size];
        var wH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size];
        for (var i = 0; i < wH2H3.Length; i++)
        {
            wH2H3[i] = 0.1;
        }

        var bH3 = new double[NeuralScoringStrategy.Hidden3Size];
        var wH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size];
        for (var i = 0; i < wH3H4.Length; i++)
        {
            wH3H4[i] = 0.1;
        }

        var bH4 = new double[NeuralScoringStrategy.Hidden4Size];
        var wH4O = new double[NeuralScoringStrategy.Hidden4Size];

        var h1Pre = new double[NeuralScoringStrategy.Hidden1Size];
        var h1Act = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Pre = new double[NeuralScoringStrategy.Hidden2Size];
        var h2Act = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Pre = new double[NeuralScoringStrategy.Hidden3Size];
        var h3Act = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Pre = new double[NeuralScoringStrategy.Hidden4Size];
        var h4Act = new double[NeuralScoringStrategy.Hidden4Size];
        var h1Mask = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Mask = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Mask = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Mask = new double[NeuralScoringStrategy.Hidden4Size];

        // Fixed seed so the test is deterministic. Random(0) with keep-p=0.5 produces a well-mixed sequence over Hidden4Size=24 draws; empirically several neurons ARE dropped and several are kept.
        var result = NeuralScoringStrategy.ForwardPassTraining(
            input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, 0.0,
            h1Pre, h1Act, h2Pre, h2Act, h3Pre, h3Act, h4Pre, h4Act,
            h1Mask, h2Mask, h3Mask, h4Mask,
            new Random(0),
            keepProbability: 0.5,
            invKeepScale: 2.0);

        Assert.InRange(result, 0.0, 1.0);

        // With keep-p = 0.5 across 24 + 48 + 96 + 82 = 250 Bernoulli draws, all-ones or all-zeros across every layer has probability 2^-249.
        Assert.Contains(h4Mask, m => Math.Abs(m - 0.0) <= MaskEpsilon);
        Assert.Contains(h4Mask, m => Math.Abs(m - 1.0) <= MaskEpsilon);
        // Each mask entry must be exactly 0.0 or 1.0 - never in between.
        Assert.All(h4Mask, m => Assert.True(
            Math.Abs(m - 0.0) <= MaskEpsilon || Math.Abs(m - 1.0) <= MaskEpsilon,
            $"Mask entry {m} is neither 0 nor 1"));
        Assert.All(h1Mask, m => Assert.True(
            Math.Abs(m - 0.0) <= MaskEpsilon || Math.Abs(m - 1.0) <= MaskEpsilon));
        Assert.All(h2Mask, m => Assert.True(
            Math.Abs(m - 0.0) <= MaskEpsilon || Math.Abs(m - 1.0) <= MaskEpsilon));
        Assert.All(h3Mask, m => Assert.True(
            Math.Abs(m - 0.0) <= MaskEpsilon || Math.Abs(m - 1.0) <= MaskEpsilon));

        // Where a neuron was dropped, its activation must be exactly 0 regardless of pre-activation magnitude.
        static void AssertDropoutApplied(double[] pre, double[] act, double[] mask, double invKeepScale)
        {
            // Mirror of MaskEpsilon (see class-level constant) - kept literal because static locals can't capture instance/class members.
            const double dropMaskEpsilon = 1e-12;
            Assert.Equal(pre.Length, act.Length);
            Assert.Equal(pre.Length, mask.Length);
            for (var k = 0; k < mask.Length; k++)
            {
                if (Math.Abs(mask[k] - 0.0) <= dropMaskEpsilon)
                {
                    Assert.Equal(0.0, act[k]);
                }
                else
                {
                    var expectedRelu = pre[k] > 0 ? pre[k] : 0.0;
                    Assert.Equal(expectedRelu * invKeepScale, act[k], 10);
                }
            }
        }

        AssertDropoutApplied(h1Pre, h1Act, h1Mask, 2.0);
        AssertDropoutApplied(h2Pre, h2Act, h2Mask, 2.0);
        AssertDropoutApplied(h3Pre, h3Act, h3Mask, 2.0);
        AssertDropoutApplied(h4Pre, h4Act, h4Mask, 2.0);
    }

    [Fact]
    public void ForwardPassTraining_ExpectedActivationMagnitudeMatchesForwardPass()
    {
        // Contract (weakened, mathematically correct): inverted dropout preserves E[pre-activation] at each linear layer.
        var inputSize = CandidateFeatures.FeatureCount;
        var input = new double[inputSize];
        var rng = new Random(101);
        for (var i = 0; i < inputSize; i++)
        {
            input[i] = rng.NextDouble();
        }

        var wIH = new double[NeuralScoringStrategy.Hidden1Size * inputSize];
        for (var i = 0; i < wIH.Length; i++)
        {
            wIH[i] = (rng.NextDouble() - 0.5) * 0.5;
        }

        var bH1 = new double[NeuralScoringStrategy.Hidden1Size];
        var wH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size];
        for (var i = 0; i < wH1H2.Length; i++)
        {
            wH1H2[i] = (rng.NextDouble() - 0.5) * 0.5;
        }

        var bH2 = new double[NeuralScoringStrategy.Hidden2Size];
        var wH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size];
        for (var i = 0; i < wH2H3.Length; i++)
        {
            wH2H3[i] = (rng.NextDouble() - 0.5) * 0.5;
        }

        var bH3 = new double[NeuralScoringStrategy.Hidden3Size];
        var wH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size];
        for (var i = 0; i < wH3H4.Length; i++)
        {
            wH3H4[i] = (rng.NextDouble() - 0.5) * 0.5;
        }

        var bH4 = new double[NeuralScoringStrategy.Hidden4Size];
        var wH4O = new double[NeuralScoringStrategy.Hidden4Size];
        for (var i = 0; i < wH4O.Length; i++)
        {
            wH4O[i] = (rng.NextDouble() - 0.5) * 0.5;
        }

        // Deterministic reference (dropout OFF).
        var h1PreRef = new double[NeuralScoringStrategy.Hidden1Size];
        var h1ActRef = new double[NeuralScoringStrategy.Hidden1Size];
        var h2PreRef = new double[NeuralScoringStrategy.Hidden2Size];
        var h2ActRef = new double[NeuralScoringStrategy.Hidden2Size];
        var h3PreRef = new double[NeuralScoringStrategy.Hidden3Size];
        var h3ActRef = new double[NeuralScoringStrategy.Hidden3Size];
        var h4PreRef = new double[NeuralScoringStrategy.Hidden4Size];
        var h4ActRef = new double[NeuralScoringStrategy.Hidden4Size];
        var reference = NeuralScoringStrategy.ForwardPass(
            input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, 0.0,
            h1PreRef, h1ActRef, h2PreRef, h2ActRef, h3PreRef, h3ActRef, h4PreRef, h4ActRef);

        // Now average many dropout-ON runs.
        var dropoutRng = new Random(777);
        var sum = 0.0;
        const int samples = 4000;
        var h1Pre = new double[NeuralScoringStrategy.Hidden1Size];
        var h1Act = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Pre = new double[NeuralScoringStrategy.Hidden2Size];
        var h2Act = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Pre = new double[NeuralScoringStrategy.Hidden3Size];
        var h3Act = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Pre = new double[NeuralScoringStrategy.Hidden4Size];
        var h4Act = new double[NeuralScoringStrategy.Hidden4Size];
        var h1Mask = new double[NeuralScoringStrategy.Hidden1Size];
        var h2Mask = new double[NeuralScoringStrategy.Hidden2Size];
        var h3Mask = new double[NeuralScoringStrategy.Hidden3Size];
        var h4Mask = new double[NeuralScoringStrategy.Hidden4Size];

        for (var s = 0; s < samples; s++)
        {
            sum += NeuralScoringStrategy.ForwardPassTraining(
                input, wIH, bH1, wH1H2, bH2, wH2H3, bH3, wH3H4, bH4, wH4O, 0.0,
                h1Pre, h1Act, h2Pre, h2Act, h3Pre, h3Act, h4Pre, h4Act,
                h1Mask, h2Mask, h3Mask, h4Mask,
                dropoutRng,
                keepProbability: 0.8,
                invKeepScale: 1.25);
        }

        var mean = sum / samples;

        // 0.10 tolerance matches the contract documented above: catches broken 1/p rescaling
        // (which would drift the mean by 20-50%) while surviving the sigmoid's Jensen-gap.
        Assert.InRange(mean, reference - 0.10, reference + 0.10);
    }

    [Fact]
    public void Train_WithDropout_WeightsConvergeWithoutNaN()
    {
        // The validation split does not receive gradients, so it cannot count toward dropout activation.
        var strategy = new NeuralScoringStrategy();
        var initialWH = strategy.GetCurrentWeightsHidden().ToArray();
        var initialWO = strategy.GetCurrentWeightsOutput().ToArray();

        var exampleCount = (int)Math.Ceiling(NeuralScoringStrategy.MinExamplesForDropout /
            (1.0 - NeuralScoringStrategy.ValidationSplitRatio));
        var validationCount = Math.Max(NeuralScoringStrategy.MinValidationExamples,
            (int)(exampleCount * NeuralScoringStrategy.ValidationSplitRatio));
        Assert.True(exampleCount - validationCount >= NeuralScoringStrategy.MinExamplesForDropout);
        var examples = GenerateExamples(exampleCount);
        var trained = strategy.Train(examples);

        Assert.True(trained, "Train should return true with enough examples");

        var updatedWH = strategy.GetCurrentWeightsHidden();
        var updatedWO = strategy.GetCurrentWeightsOutput();

        // No weight must be NaN or Infinity.
        Assert.All(updatedWH, w => Assert.True(
            double.IsFinite(w),
            $"Hidden weight became non-finite ({w}) after training with dropout"));
        Assert.All(updatedWO, w => Assert.True(
            double.IsFinite(w),
            $"Output weight became non-finite ({w}) after training with dropout"));

        // At least some weights must have changed from their initial Xavier values.
        var anyHiddenChanged = false;
        for (var i = 0; i < initialWH.Length; i++)
        {
            if (Math.Abs(initialWH[i] - updatedWH[i]) > 1e-10)
            {
                anyHiddenChanged = true;
                break;
            }
        }

        var anyOutputChanged = false;
        for (var i = 0; i < initialWO.Length; i++)
        {
            if (Math.Abs(initialWO[i] - updatedWO[i]) > 1e-10)
            {
                anyOutputChanged = true;
                break;
            }
        }

        Assert.True(anyHiddenChanged, "Training with dropout should modify hidden weights");
        Assert.True(anyOutputChanged, "Training with dropout should modify output weights");

        // Validation loss must be finite.
        Assert.True(double.IsFinite(strategy.LastValidationLoss),
            $"Validation loss is not finite ({strategy.LastValidationLoss}) after training with dropout");
    }

    // Concurrency Tests

    [Fact]
    public void Score_ConcurrentCalls_DoNotThrow()
    {
        var strategy = new NeuralScoringStrategy();
        var features = new CandidateFeatures
        {
            GenreSimilarity = 0.7,
            CombinedCriticScore = 0.6,
            CollaborativeScore = 0.4
        };

        Parallel.For(0, 100, _ =>
        {
            var score = strategy.Score(features);
            Assert.InRange(score, 0.0, 1.0);
        });
    }

    [Fact]
    public void ScoreAndScoreVector_ConcurrentDistinctInputs_MatchExplanationScores()
    {
        using var strategy = new NeuralScoringStrategy();
        var features = GenerateExamples(12).Select(example => example.Features).ToArray();
        var expected = features.Select(feature => strategy.ScoreWithExplanation(feature).FinalScore).ToArray();

        // Explanation uses fresh buffers; both fast paths share thread-local hidden-layer buffers.
        // Distinct candidates expose cross-thread contamination that range-only checks would miss.
        Parallel.For(0, 240, i =>
        {
            var index = i % features.Length;
            Assert.Equal(expected[index], strategy.Score(features[index]));
            Assert.Equal(expected[index], strategy.ScoreVector(features[index].ToVector()));
        });
    }

    [Fact]
    public void ScoreAndScoreVector_AlternatingStrategiesOnOneThread_MatchFreshBufferScores()
    {
        using var trained = new NeuralScoringStrategy();
        using var untrained = new NeuralScoringStrategy();
        trained.Train(GenerateExamples(60));
        var features = GenerateExamples(12).Select(example => example.Features).ToArray();
        var trainedExpected = features.Select(feature => trained.ScoreWithExplanation(feature).FinalScore).ToArray();
        var untrainedExpected = features.Select(feature => untrained.ScoreWithExplanation(feature).FinalScore).ToArray();
        var trainedParameters = trained.CaptureTrainingCheckpoint();

        // Thread-local buffers outlive a strategy; alternating models must not reuse activations.
        for (var iteration = 0; iteration < 24; iteration++)
        {
            var index = iteration % features.Length;
            Assert.Equal(trainedExpected[index], trained.Score(features[index]));
            Assert.Equal(untrainedExpected[index], untrained.ScoreVector(features[index].ToVector()));
            Assert.Equal(trainedExpected[index], trained.ScoreVector(features[index].ToModelVector(trainedParameters.ImputationMeans, trainedParameters.ModelInputPolicyVersion)));
            Assert.Equal(untrainedExpected[index], untrained.Score(features[index]));
        }
    }

    [Fact]
    public async Task Score_DuringTraining_DoesNotThrow()
    {
        var strategy = new NeuralScoringStrategy();
        var examples = GenerateExamples(50);
        var features = new CandidateFeatures { GenreSimilarity = 0.5, CombinedCriticScore = 0.6 };

        var trainTask = Task.Run(() => strategy.Train(examples));
        var scoreTask = Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                var score = strategy.Score(features);
                Assert.InRange(score, 0.0, 1.0);
            }
        }, TestContext.Current.CancellationToken);

        await Task.WhenAll(trainTask, scoreTask);
    }

    [Fact]
    public async Task Score_ConcurrentWithTrain_NoRaceCondition()
    {
        // Verifies the _featureMeans thread-safety fix: Train() writes _featureMeans while Score() reads it.
        var strategy = new NeuralScoringStrategy();

        // Use enough examples so that _featureMeans is computed (and therefore the
        // read/write interleaving is exercised under real conditions).
        var examples = GenerateExamples(NeuralScoringStrategy.MinExamplesForDropout);
        var features = new CandidateFeatures
        {
            GenreSimilarity = 0.6,
            CombinedCriticScore = 0.5,
            CollaborativeScore = 0.4,
            RecencyScore = 0.7,
            YearProximityScore = 0.8
        };

        var scores = new ConcurrentBag<double>();

        // Run several consecutive Train() calls while hammering Score() in parallel.
        const int trainRounds = 5;
        const int scorersPerRound = 20;

        for (var round = 0; round < trainRounds; round++)
        {
            var trainTask = Task.Run(
                () => Assert.True(strategy.Train(examples)),
                TestContext.Current.CancellationToken);

            var scoreTasks = Enumerable.Range(0, scorersPerRound).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 10; i++)
                {
                    scores.Add(strategy.Score(features));
                }
            }, TestContext.Current.CancellationToken)).ToArray();

            await Task.WhenAll(new[] { trainTask }.Concat(scoreTasks));
        }

        // Task.WhenAll propagates failures with their original stack traces; no exception is swallowed.
        Assert.Equal(trainRounds * scorersPerRound * 10, scores.Count);

        // Every score collected must be a finite value in [0, 1].
        Assert.All(scores, s => Assert.True(
            double.IsFinite(s) && s >= 0.0 && s <= 1.0,
            $"Score {s} is not in the expected finite [0,1] range"));
    }

    // Ranking-metric getters / debug diagnostics / load guards

    [Fact]
    public void Train_PopulatesRankingMetricGetters_WithValuesInUnitRange()
    {
        var strategy = new NeuralScoringStrategy();

        // Contract: the P@K/R@K/NDCG getters default to NaN and are only populated once
        // Train() has run RankingMetrics.ComputeAll on a scored held-out slice.
        Assert.True(double.IsNaN(strategy.LastPrecisionAtK));
        Assert.True(double.IsNaN(strategy.LastRecallAtK));
        Assert.True(double.IsNaN(strategy.LastNdcgAtK));

        strategy.Train(GenerateExamples(50));

        // All three must now be finite ranking scores in [0,1]; a getter wired to the wrong
        // backing field (or never assigned) would still read NaN and fail here.
        Assert.False(double.IsNaN(strategy.LastPrecisionAtK));
        Assert.False(double.IsNaN(strategy.LastRecallAtK));
        Assert.False(double.IsNaN(strategy.LastNdcgAtK));
        Assert.InRange(strategy.LastPrecisionAtK, 0.0, 1.0);
        Assert.InRange(strategy.LastRecallAtK, 0.0, 1.0);
        Assert.InRange(strategy.LastNdcgAtK, 0.0, 1.0);
    }

    [Fact]
    public void Train_WithDebugLogger_EmitsFeatureImportanceAndPermutationLogs()
    {
        // A Debug-enabled logger must trigger both the L2-norm feature-importance log and the
        // expensive permutation-importance block at the tail of Train().
        var loggerMock = TestMockFactory.CreateLogger();
        var weightsPath = Path.Join(_tempDir, "debug_importance.json");
        var strategy = new NeuralScoringStrategy(weightsPath, loggerMock.Object);

        strategy.Train(GenerateExamples(50));

        VerifyDebugLogContains(loggerMock, "feature importance (L2 norm)");
        VerifyDebugLogContains(loggerMock, "permutation importance");
    }

    [Fact]
    public void Train_WithDisabledDebugLogger_SkipsFeatureImportanceLogging()
    {
        // With Debug disabled, LogFeatureImportance must early-return and the permutation
        // block must be skipped entirely - no Debug-level Log call may fire.
        var loggerMock = TestMockFactory.CreateDisabledLogger();
        var weightsPath = Path.Join(_tempDir, "disabled_importance.json");
        var strategy = new NeuralScoringStrategy(weightsPath, loggerMock.Object);

        strategy.Train(GenerateExamples(50));

        loggerMock.Verify(
            l => l.Log(
                LogLevel.Debug,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Fact]
    public void TryLoadWeights_OversizedFile_SkipsLoadAndWarns()
    {
        // A weights file above the 10 MB DoS ceiling must be rejected before any parse so the
        // in-memory defaults are left untouched.
        var weightsPath = Path.Join(_tempDir, "PRIVATE_OVERSIZE_SENTINEL_ml_weights_11111111222233334444555555555555.json");
        File.WriteAllText(weightsPath, new string('a', 11 * 1024 * 1024));

        var loggerMock = TestMockFactory.CreateLogger();
        var strategy = new NeuralScoringStrategy(weightsPath, loggerMock.Object);

        var features = new CandidateFeatures { GenreSimilarity = 0.7 };
        var expectedFreshScore = new NeuralScoringStrategy(null).Score(features);
        Assert.Equal(expectedFreshScore, strategy.Score(features), 10);

        VerifyWarningLogContains(loggerMock, "exceeds");
        VerifyWarningLogContains(loggerMock, "Skipping load");
        Assert.Equal(11 * 1024 * 1024, new FileInfo(weightsPath).Length);
        Assert.All(loggerMock.Invocations.Where(call => call.Method.Name == nameof(ILogger.Log)), call =>
        {
            Assert.Null(call.Arguments[3]);
            Assert.DoesNotContain("PRIVATE_OVERSIZE_SENTINEL", Assert.IsType<string>(Assert.IsType<object>(call.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
            Assert.DoesNotContain(_tempDir, Assert.IsType<string>(Assert.IsType<object>(call.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void TryLoadWeights_NaNWeight_DiscardsWeightsAndFallsBackToDefault()
    {
        // A persisted file carrying a NaN weight must never be applied. The neural loader uses the default JSON reader, which rejects the bare NaN token, so the file is discarded on parse and the strategy falls back to a fresh default score.
        var weightsPath = Path.Join(_tempDir, "nan_discard.json");
        new NeuralScoringStrategy(weightsPath).Train(GenerateExamples(50));

        var json = File.ReadAllText(weightsPath);
        var corrupted = System.Text.RegularExpressions.Regex.Replace(
            json,
            @"""WeightsIH""\s*:\s*\[([^,\]]+)",
            m => m.Value.Replace(m.Groups[1].Value, "NaN"),
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(2));
        File.WriteAllText(weightsPath, corrupted);

        var loggerMock = TestMockFactory.CreateLogger();
        var strategy = new NeuralScoringStrategy(weightsPath, loggerMock.Object);

        VerifyWarningLogContains(loggerMock, "Failed to parse weights");

        // Discarded, not applied: the score must match a fresh default.
        var features = new CandidateFeatures { GenreSimilarity = 0.7 };
        Assert.Equal(new NeuralScoringStrategy(null).Score(features), strategy.Score(features), 10);
    }

    [Fact]
    public void TryLoadWeights_InfinityWeight_DiscardsWeightsAndFallsBackToDefault()
    {
        // Unlike the bare NaN token, 1e400 is valid JSON: the default reader deserializes it to +Infinity, so the file clears the version/length/standardization structural gate but must still be rejected by the AllFinite finiteness check - propagating Infinity would poison every forward.
        var weightsPath = Path.Join(_tempDir, "infinity_discard.json");
        new NeuralScoringStrategy(weightsPath).Train(GenerateExamples(50));

        var json = File.ReadAllText(weightsPath);
        var corrupted = System.Text.RegularExpressions.Regex.Replace(
            json,
            @"""WeightsIH""\s*:\s*\[([^,\]]+)",
            m => m.Value.Replace(m.Groups[1].Value, "1e400"),
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(2));
        File.WriteAllText(weightsPath, corrupted);

        var loggerMock = TestMockFactory.CreateLogger();
        var strategy = new NeuralScoringStrategy(weightsPath, loggerMock.Object);

        VerifyWarningLogContains(loggerMock, "NaN/Infinity");

        // Poisoned weights were not applied: the score matches a fresh default and stays finite in [0,1].
        var features = new CandidateFeatures { GenreSimilarity = 0.7 };
        var score = strategy.Score(features);
        Assert.Equal(new NeuralScoringStrategy(null).Score(features), score, 10);
        Assert.True(double.IsFinite(score));
        Assert.InRange(score, 0.0, 1.0);
    }

    // Dispose guards (ScoreVector / ScoreWithExplanation)

    [Fact]
    public void ScoreVector_AfterDispose_ReturnsNeutralScore()
    {
        var strategy = new NeuralScoringStrategy(null);
        strategy.Dispose();

        // Disposed early-return must fire before EnterReadLock, yielding the neutral 0.5 fallback.
        var score = strategy.ScoreVector(new double[CandidateFeatures.FeatureCount]);
        Assert.Equal(0.5, score, 10);
    }

    [Fact]
    public void ScoreWithExplanation_AfterDispose_ReturnsNeutralExplanation()
    {
        var strategy = new NeuralScoringStrategy(null);
        strategy.Dispose();

        var explanation = strategy.ScoreWithExplanation(new CandidateFeatures());
        Assert.Equal(0.5, explanation.FinalScore, 10);
        Assert.Equal(strategy.Name, explanation.StrategyName);
    }

    private static void VerifyDebugLogContains(Mock<ILogger> loggerMock, string messagePart)
    {
        loggerMock.Verify(
            l => l.Log(
                LogLevel.Debug,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v!.ToString()!.Contains(messagePart)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);
    }

    private static void VerifyWarningLogContains(Mock<ILogger> loggerMock, string messagePart)
    {
        loggerMock.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v!.ToString()!.Contains(messagePart)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);
    }

    // Helpers

    private static List<TrainingExample> GenerateExamples(int count, int seed = 42)
    {
        var rng = new Random(seed);
        var examples = new List<TrainingExample>();
        for (var i = 0; i < count; i++)
        {
            var genreSim = rng.NextDouble();
            examples.Add(new TrainingExample
            {
                Features = new CandidateFeatures
                {
                    GenreSimilarity = genreSim,
                    CollaborativeScore = rng.NextDouble(),
                    CombinedCriticScore = rng.NextDouble(),
                    RecencyScore = rng.NextDouble(),
                    YearProximityScore = rng.NextDouble(),
                    GenreCount = rng.Next(0, 6),
                    IsSeries = rng.NextDouble() > 0.5,
                    UserRatingScore = rng.NextDouble(),
                    CompletionRatio = rng.NextDouble(),
                    PeopleSimilarity = rng.NextDouble(),
                    StudioMatch = rng.NextDouble() > 0.5,
                    PopularityScore = rng.NextDouble(),
                    DayOfWeekAffinity = rng.NextDouble(),
                    LibraryAddedRecency = rng.NextDouble(),
                    LanguageAffinity = rng.NextDouble(),
                    CollectionProgressionBoost = rng.NextDouble(),
                    SubtitleLanguageAffinity = rng.NextDouble()
                },
                Label = genreSim > 0.5 ? 1.0 : 0.0
            });
        }

        return examples;
    }
}

// A structurally valid weights JSON containing NaN or Infinity in a single weight value must be rejected - the strategy must fall back to defaults and still return a finite score rather than silently propagating NaN through forward-pass arithmetic.
public sealed class NeuralScoringStrategyRobustnessTests : IDisposable
{
    private readonly string _tempDir;

    public NeuralScoringStrategyRobustnessTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), $"neural_robust_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    public void TryLoadWeights_NaNInSingleWeight_FallsBackToDefaults()
    {
        // Train a strategy to produce a valid weights file, then corrupt one weight with NaN.
        var weightsPath = Path.Join(_tempDir, "nan_weight.json");
        var strategy1 = new NeuralScoringStrategy(weightsPath);
        var rng = new Random(42);
        var examples = BuildExamples(rng, 50);
        strategy1.Train(examples);

        var json = File.ReadAllText(weightsPath);
        // Replace the first numeric weight value with NaN - structurally valid JSON.
        var corrupted = System.Text.RegularExpressions.Regex.Replace(
            json, @"""WeightsIH""\s*:\s*\[([^,\]]+)", m =>
                m.Value.Replace(m.Groups[1].Value, "NaN"),
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(2));
        File.WriteAllText(weightsPath, corrupted);

        // Load into a fresh strategy - must reject the NaN file and not crash.
        var strategy2 = new NeuralScoringStrategy(weightsPath);
        var score = strategy2.Score(new CandidateFeatures { GenreSimilarity = 0.7 });

        Assert.True(double.IsFinite(score), $"Score must be finite after NaN-weight rejection, got {score}");
        Assert.InRange(score, 0.0, 1.0);
        var freshStrategy = new NeuralScoringStrategy(null);
        Assert.Equal(freshStrategy.Score(new CandidateFeatures { GenreSimilarity = 0.7 }), score, 10);
    }

    [Fact]
    public async Task ScoreVector_ConcurrentWithTrain_AlwaysReturnsFiniteScore()
    {
        var strategy = new NeuralScoringStrategy(null);
        var rng = new Random(1);
        var examples = BuildExamples(rng, 40);

        // Prime the strategy with one train pass so ScoreVector has non-default weights.
        strategy.Train(examples);

        var vector = new double[CandidateFeatures.FeatureCount];
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = rng.NextDouble();
        }

        var scores = new System.Collections.Concurrent.ConcurrentBag<double>();
        var trainTask = Task.Run(() =>
        {
            for (var i = 0; i < 5; i++)
            {
                strategy.Train(examples);
            }
        }, TestContext.Current.CancellationToken);

        var scoreTask = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                var v = (double[])vector.Clone();
                scores.Add(strategy.ScoreVector(v));
            }
        }, TestContext.Current.CancellationToken);

        await Task.WhenAll(trainTask, scoreTask);

        foreach (var s in scores)
        {
            Assert.True(double.IsFinite(s), $"ScoreVector returned non-finite value {s} during concurrent Train");
            Assert.InRange(s, 0.0, 1.0);
        }
    }

    private static List<TrainingExample> BuildExamples(Random rng, int count)
    {
        var examples = new List<TrainingExample>(count);
        for (var i = 0; i < count; i++)
        {
            var g = rng.NextDouble();
            examples.Add(new TrainingExample
            {
                Features = new CandidateFeatures
                {
                    GenreSimilarity = g,
                    CollaborativeScore = rng.NextDouble(),
                    CombinedCriticScore = rng.NextDouble(),
                    RecencyScore = rng.NextDouble(),
                    YearProximityScore = rng.NextDouble(),
                    PopularityScore = rng.NextDouble(),
                    LanguageAffinity = rng.NextDouble(),
                    LibraryAddedRecency = rng.NextDouble()
                },
                Label = g > 0.5 ? 1.0 : 0.0
            });
        }

        return examples;
    }

    // Data race: _featureMeans / _featureStdDevs consistency

    /// <summary>
    ///     Concurrent Train() + Score() must never produce NaN and scores must stay in [0,1].
    /// </summary>
    /// <returns>A task representing the concurrent training and scoring test.</returns>
    [Fact]
    public async Task ConcurrentTrainAndScore_NoNanAndScoresInRange()
    {
        const int exampleCount = 60;
        const int scoreThreads = 8;
        const int scoresPerThread = 200;

        var rng = new Random(77);
        var examples = BuildExamples(rng, exampleCount);
        var strategy = new NeuralScoringStrategy();

        // Prime with one round so _featureMeans is non-null before concurrent access starts.
        strategy.Train(examples);

        var scores = new System.Collections.Concurrent.ConcurrentBag<double>();
        using var cts = new CancellationTokenSource();

        var scoreTasks = Enumerable.Range(0, scoreThreads).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < scoresPerThread && !cts.Token.IsCancellationRequested; i++)
            {
                var features = new CandidateFeatures
                {
                    GenreSimilarity = 0.6,
                    CollaborativeScore = 0.4,
                    CombinedCriticScore = 0.7,
                    RecencyScore = 0.5
                };
                scores.Add(strategy.Score(features));
            }
        })).ToArray();

        var trainTask = Task.Run(() =>
        {
            for (var round = 0; round < 5; round++)
            {
                strategy.Train(examples);
            }

            cts.Cancel();
        }, TestContext.Current.CancellationToken);

        await Task.WhenAll(scoreTasks.Append(trainTask));

        foreach (var s in scores)
        {
            Assert.True(double.IsFinite(s), $"Score() returned non-finite {s} during concurrent Train()");
            Assert.InRange(s, 0.0, 1.0);
        }
    }

    // Backprop: dropout invKeep must not compound across layers

    /// <summary>
    ///     Verifies that removing the spurious * dropoutInvKeep from h3Err/h2Err/h1Err eliminates the (1/keep)^(L-1) compound gradient inflation.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void NeuralScore_5000Candidates_CompletesWithin2Seconds()
    {
        using var neural = new NeuralScoringStrategy();
        var rng = new Random(42);
        var features = new List<CandidateFeatures>(5000);
        for (var i = 0; i < 5000; i++)
        {
            features.Add(new CandidateFeatures
            {
                GenreSimilarity = rng.NextDouble(),
                CombinedCriticScore = rng.NextDouble(),
                RecencyScore = rng.NextDouble(),
                CollaborativeScore = rng.NextDouble(),
                GenreCount = rng.Next(1, 6)
            });
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var sum = 0.0;
        foreach (var f in features)
        {
            sum += neural.Score(f);
        }

        sw.Stop();

        Assert.True(double.IsFinite(sum));
        if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
        {
            Assert.True(sw.ElapsedMilliseconds < 2000, "Score took too long: " + sw.ElapsedMilliseconds + "ms");
        }
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void NeuralTrain_2000Examples_CompletesWithin15Seconds()
    {
        using var neural = new NeuralScoringStrategy();
        var rng = new Random(7);
        var examples = new List<TrainingExample>(2000);
        for (var i = 0; i < 2000; i++)
        {
            var positive = i % 2 == 0;
            examples.Add(new TrainingExample
            {
                Features = new CandidateFeatures
                {
                    GenreSimilarity = positive ? 0.9 : 0.05,
                    CombinedCriticScore = positive ? 0.85 : 0.1,
                    RecencyScore = rng.NextDouble(),
                    CollaborativeScore = rng.NextDouble(),
                    GenreCount = positive ? 4 : 1
                },
                Label = positive ? 1.0 : 0.0
            });
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(neural.Train(examples));
        sw.Stop();

        if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
        {
            Assert.True(sw.ElapsedMilliseconds < 15000, "Train took too long: " + sw.ElapsedMilliseconds + "ms");
        }
    }

    [Fact]
    public void Backprop_DropoutInvKeep_NotCompoundedAcrossLayers()
    {
        var rngOff = new Random(42);
        var examplesOff = BuildExamples(rngOff, NeuralScoringStrategy.MinExamplesForDropout - 1);

        var rngOn = new Random(42);
        var examplesOn = BuildExamples(rngOn, NeuralScoringStrategy.MinExamplesForDropout + 5);

        var strategyOff = new NeuralScoringStrategy();
        var wBefore = (double[])strategyOff.GetCurrentWeightsHidden().Clone();
        strategyOff.Train(examplesOff);
        var wAfterOff = strategyOff.GetCurrentWeightsHidden();

        var deltaOff = 0.0;
        for (var i = 0; i < wBefore.Length; i++)
        {
            deltaOff += Math.Abs(wAfterOff[i] - wBefore[i]);
        }

        var strategyOn = new NeuralScoringStrategy();
        var wBeforeOn = (double[])strategyOn.GetCurrentWeightsHidden().Clone();
        strategyOn.Train(examplesOn);
        var wAfterOn = strategyOn.GetCurrentWeightsHidden();

        var deltaOn = 0.0;
        for (var i = 0; i < wBeforeOn.Length; i++)
        {
            deltaOn += Math.Abs(wAfterOn[i] - wBeforeOn[i]);
        }

        Assert.True(double.IsFinite(deltaOff) && deltaOff > 0,
            $"dropout-off delta should be finite and positive, got {deltaOff}");
        Assert.True(double.IsFinite(deltaOn) && deltaOn > 0,
            $"dropout-on delta should be finite and positive, got {deltaOn}");

        // Normalise by example count so the comparison is per-example gradient magnitude. With the compound-scaling bug the ratio would be ~1.95*(35/29) ≈ 2.35.
        var normOff = deltaOff / examplesOff.Count;
        var normOn = deltaOn / examplesOn.Count;
        var ratio = normOn / normOff;
        Assert.True(ratio < 2.0,
            $"Normalised gradient ratio (dropout-on/dropout-off) = {ratio:F4} exceeds 2.0 - compound dropoutInvKeep scaling bug likely present");
    }
}
