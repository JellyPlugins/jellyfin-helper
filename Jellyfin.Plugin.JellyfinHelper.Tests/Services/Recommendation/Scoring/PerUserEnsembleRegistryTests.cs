using System;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>
///     Tests for <see cref="PerUserEnsembleRegistry"/>: cold-start fallback to the global instance, lazy
///     per-user materialization, warm-start, the shared-neural-not-disposed invariant, orphan pruning, and
///     schema-version invalidation of per-user files. Uses a real temp directory so the persistence paths
///     exercised match production exactly.
/// </summary>
public sealed class PerUserEnsembleRegistryTests : IDisposable
{
    private static readonly JsonSerializerOptions AssessmentOptions = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private readonly string _dataPath;
    private readonly Mock<IPluginLogService> _pluginLog = new();

    public PerUserEnsembleRegistryTests()
    {
        _dataPath = Path.Join(Path.GetTempPath(), "jfh-peruser-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataPath);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataPath, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void GetScoringStrategyForUser_ColdStartUser_ReturnsExactGlobalInstance()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        // No per-user weights file exists, so a fresh user must fall back to the SAME global instance
        // (reference identity) - that is what guarantees byte-identical cold-start scores.
        var resolved = registry.GetScoringStrategyForUser(Guid.NewGuid());

        Assert.Same(global, resolved);
    }

    [Fact]
    public void ReconfigurationInFactoryPublicationGapAppliesToTheFirstReturnedOwner()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        PerUserEnsembleRegistry? registry = null;
        registry = new PerUserEnsembleRegistry(global, neural, _dataPath, new EnsembleBlendBounds(.3, .75, .15), _pluginLog.Object)
        {
            BeforeModelPublication = () => registry!.Reconfigure(new EnsembleBlendBounds(0, 0, .15))
        };
        using (registry)
        {
            var personal = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());
            Assert.Equal(0, personal.CaptureEvaluationConfiguration().Maximum);
        }
    }

    [Fact]
    public void ClosedRegistryRejectsBothTrainingAndScoringAdmissionWithoutConstructingModels()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        registry.Dispose();
        Assert.Throws<ObjectDisposedException>(() => registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid()));
        Assert.Throws<ObjectDisposedException>(() => registry.GetEnsembleForUser(Guid.NewGuid()));
        Assert.Throws<ObjectDisposedException>(() => registry.GetOrCreateTrainableEnsembleForUser(Guid.Empty));
        Assert.Equal(0, registry.ResidentModelCount);
        Assert.NotNull(neural.CapturePredictionSnapshot());
    }

    [Fact]
    public void EvictionDuringFactoryHandoffDoesNotReturnADisposedTrainableOwner()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        PerUserEnsembleRegistry? registry = null;
        registry = new PerUserEnsembleRegistry(global, neural, _dataPath, new EnsembleBlendBounds(.3, .75, .15), _pluginLog.Object)
        {
            BeforeModelPublication = () => registry!.EvictPerUserModel(id)
        };
        using (registry)
        {
            Assert.Throws<ResidentModelCapacityException>(() => registry.GetOrCreateTrainableEnsembleForUser(id));
            Assert.Equal(0, registry.ResidentModelCount);
        }
    }

    [Fact]
    public async Task DisposalClosesAdmissionWhileAnInFlightFactoryOwnsItsHandoff()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var registry = new PerUserEnsembleRegistry(global, neural, _dataPath, new(.3, .75, .15), _pluginLog.Object)
        {
            BeforeModelPublication = () =>
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            }
        };
        var materializing = Task.Run(() => registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid()), TestContext.Current.CancellationToken);
        Task? closing = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            closing = Task.Run(registry.Dispose, TestContext.Current.CancellationToken);
            Assert.True(SpinWait.SpinUntil(() => (int)typeof(PerUserEnsembleRegistry).GetField("_disposed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(registry)! != 0, TimeSpan.FromSeconds(5)));
            Assert.Throws<ObjectDisposedException>(() => registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid()));
        }
        finally
        {
            release.Set();
            if (closing is not null) await closing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await materializing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(0, registry.ResidentModelCount);
        Assert.NotNull(neural.CapturePredictionSnapshot());
    }

    [Fact]
    public void GetScoringStrategyForUser_EmptyUserId_ReturnsGlobal()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        Assert.Same(global, registry.GetScoringStrategyForUser(Guid.Empty));
    }

    [Fact]
    public void TrainedGlobalPriorGivesEachColdUserADistinctBoundedMixtureWithoutPersonalFiles()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var filesBefore = Directory.GetFiles(_dataPath);
        using var registry = BuildRegistry(global, neural);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var first = registry.GetEnsembleForUser(firstId);
        var second = registry.GetEnsembleForUser(secondId);
        Assert.NotSame(global, first);
        Assert.NotSame(first, second);
        Assert.Same(first, registry.GetEnsembleForUser(firstId));
        var (diagnostics, personal) = registry.GetUserModelDiagnostics(firstId);
        Assert.False(personal);
        Assert.Equal("GlobalPrior", diagnostics.ValidationLevel);
        Assert.Equal(.3, diagnostics.EffectiveAlpha, 12);
        Assert.True(diagnostics.NeuralShare > 0);
        Assert.Equal(0, diagnostics.TrainingExampleCount);
        Assert.Equal(1, diagnostics.HeuristicShare + diagnostics.LearnedShare + diagnostics.NeuralShare, 12);
        Assert.False(registry.HasPerUserModel(firstId));
        Assert.Equal(filesBefore, Directory.GetFiles(_dataPath));
    }

    [Theory]
    [InlineData("unknown", true)]
    [InlineData("missing-journal", false)]
    [InlineData("corrupt-journal", false)]
    [InlineData("recovery-required", false)]
    [InlineData("reserved-input", false)]
    [InlineData("unknown-no-prior", false)]
    public void FrozenLegacyWithoutAnAcceptedModelUsesHealthyStartingPriorsOnlyWhenItsJournalPermitsIt(string state, bool allowPrior)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var id = Guid.NewGuid();
        var weightsPath = Path.Join(_dataPath, "ml_weights_" + id.ToString("N") + ".json");
        var statePath = Path.Join(_dataPath, "ensemble_state_" + id.ToString("N") + ".json");
        File.WriteAllText(weightsPath, JsonSerializer.Serialize(global.LearnedStrategy.CapturePredictionSnapshot().ExportParameters()));
        var observed = StableExamples(73, 71).Select(row => row.ObservationId).ToArray();
        File.WriteAllText(statePath, JsonSerializer.Serialize(new EnsembleScoringStrategy.EnsembleStateData
        {
            Alpha = .3, QualityGateFrozen = true, TrainingExampleCount = 73, ObservedTrainingIds = observed
        }));
        var assessment = new ModelTrainingAssessment
        {
            IndependentAdmissionEnabled = true, HeuristicFallbackRequired = true,
            TrainingExampleCount = 73, ObservedTrainingIds = observed,
            Decision = AdmissionDecision.Unknown("HomogeneousObservedOutcomes", 5, 4),
            IndependentRecoveryRequired = state == "recovery-required",
            ReservedOperatingInputDigests = state == "reserved-input" ? [new string('A', 64)] : []
        };
        if (state != "missing-journal") File.WriteAllText(statePath + ".assessment.json", state == "corrupt-journal" ? "{ broken" : JsonSerializer.Serialize(assessment));
        var before = File.ReadAllBytes(weightsPath);
        if (state == "unknown-no-prior") global.Reconfigure(0, 0, EnsembleScoringStrategy.DefaultGenrePenaltyFloor);
        using var registry = BuildRegistry(global, neural);
        var (diagnostics, personal) = registry.GetUserModelDiagnostics(id);
        var unavailableLevel = state == "missing-journal" ? "Legacy" : "Heuristic";
        Assert.Equal(allowPrior ? "GlobalPrior" : unavailableLevel, diagnostics.ValidationLevel);
        Assert.Equal(allowPrior, diagnostics.NeuralShare > 0);
        Assert.Equal(!allowPrior, diagnostics.QualityGateFrozen);
        Assert.Equal(73, diagnostics.TrainingExampleCount);
        if (allowPrior) Assert.False(personal);
        Assert.Equal(registry.HasPerUserModel(id), personal);
        if (state == "unknown-no-prior") Assert.False(personal);
        Assert.Equal(before, File.ReadAllBytes(weightsPath));
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
    }

    [Fact]
    public void ColdPriorRestartsWithoutInventingPersonalTrainingOrWritingWeights()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var filesBefore = Directory.GetFiles(_dataPath);
        var id = Guid.NewGuid();
        var feature = new CandidateFeatures { GenreSimilarity = .8, CombinedCriticScore = .7 };
        double before;
        using (var registry = BuildRegistry(global, neural)) before = registry.GetScoringStrategyForUser(id).Score(feature);
        using var restarted = BuildRegistry(global, neural);
        Assert.Equal(before, restarted.GetScoringStrategyForUser(id).Score(feature));
        Assert.Equal("GlobalPrior", restarted.GetDiagnostics(id).ValidationLevel);
        Assert.Equal(filesBefore, Directory.GetFiles(_dataPath));
    }

    [Fact]
    public void PersonalWarmStartRebalancesIndependentlyAndGlobalRefreshCannotOverwriteIt()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        using var registry = BuildRegistry(global, neural);
        var id = Guid.NewGuid();
        var coldId = Guid.NewGuid();
        var personal = registry.GetEnsembleForUser(id);
        var cold = registry.GetEnsembleForUser(coldId);
        var fit = StableExamples(72, 20);
        var holdout = StableExamples(60, 21);
        foreach (var row in fit.Concat(holdout)) row.UserId = id;
        Assert.True(personal.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var before = personal.GetDiagnosticsSnapshot();
        Assert.Equal("Provisional", before.ValidationLevel);
        Assert.True(before.EffectiveAlpha > cold.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.True(registry.HasPerUserModel(id));
        var coordinates = personal.LearnedStrategy.GetCurrentWeights();
        var probe = fit[0].Features;
        var score = personal.Score(probe);
        TrainOperatingGlobal(global, 30);
        Assert.Same(personal, registry.GetEnsembleForUser(id));
        Assert.Equal(before.EffectiveAlpha, registry.GetDiagnostics(id).EffectiveAlpha);
        Assert.Equal(before.EffectiveNeuralBeta, registry.GetDiagnostics(id).EffectiveNeuralBeta);
        Assert.Equal(coordinates, personal.LearnedStrategy.GetCurrentWeights());
        Assert.Equal(score, personal.Score(probe));
        Assert.Equal(.3, registry.GetDiagnostics(coldId).EffectiveAlpha, 12);
        Assert.Single(Directory.GetFiles(_dataPath, "ensemble_state_*.json.accepted-model.json"));
    }

    [Fact]
    public void WithdrawalOfGlobalPriorRemovesItsInfluenceFromExistingColdUsers()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        using var registry = BuildRegistry(global, neural);
        var id = Guid.NewGuid();
        var personal = registry.GetEnsembleForUser(id);
        Assert.True(personal.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
        // Configuration disabling all ML is a deterministic stand-in for an unavailable serving prior.
        global.Reconfigure(0, 0, 1);
        Assert.Null(global.GetOperatingPrior());
        Assert.Same(personal, registry.GetEnsembleForUser(id));
        Assert.Equal(0, registry.GetDiagnostics(id).EffectiveAlpha);
        Assert.Equal(0, registry.GetDiagnostics(id).NeuralShare);
    }

    [Fact]
    public void ServingPriorRefreshCannotOverwriteTheCoordinatorsPreCycleTrainingSeed()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        using var registry = BuildRegistry(global, neural);
        var id = Guid.NewGuid();
        var personal = registry.GetEnsembleForUser(id);
        var seed = global.LearnedStrategy.CreateChallenger();
        personal.InitializeTrainingPrior(seed);
        var coordinates = personal.LearnedStrategy.CapturePredictionSnapshot().ExportParameters();
        TrainOperatingGlobal(global, 40);
        Assert.Same(personal, registry.GetEnsembleForUser(id));
        var retained = personal.LearnedStrategy.CapturePredictionSnapshot().ExportParameters();
        Assert.Equal(coordinates.Weights, retained.Weights);
        Assert.Equal(coordinates.Bias, retained.Bias);
        Assert.Equal(coordinates.FeatureMeans, retained.FeatureMeans);
        Assert.Equal(coordinates.FeatureStdDevs, retained.FeatureStdDevs);
        Assert.Equal(coordinates.ImputationMeans, retained.ImputationMeans);
        Assert.Equal(0, retained.TrainingGeneration);
        Assert.False(personal.LearnedStrategy.HasOwnWeights);
        Assert.Equal("GlobalPrior", personal.GetDiagnosticsSnapshot().ValidationLevel);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("missing-directory")]
    [InlineData("fileless")]
    public void PruningRemovesFilelessCachedDeletedOrDisabledUsersAndRetainsLiveUsers(string storage)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var path = storage switch { "memory" => null, "missing-directory" => Path.Join(_dataPath, "absent"), _ => _dataPath };
        using var registry = new PerUserEnsembleRegistry(global, neural, path, new EnsembleBlendBounds(.3, .75, .1), _pluginLog.Object);
        var liveId = Guid.NewGuid();
        var deletedId = Guid.NewGuid();
        var disabledId = Guid.NewGuid();
        var live = registry.GetEnsembleForUser(liveId);
        var deleted = registry.GetEnsembleForUser(deletedId);
        var disabled = registry.GetEnsembleForUser(disabledId);
        Assert.NotSame(global, deleted);
        Assert.NotSame(global, disabled);
        // GetAllUserIds supplies only active accounts: both removed and disabled IDs are absent.
        registry.PruneOrphans([liveId]);
        Assert.Same(live, registry.GetEnsembleForUser(liveId));
        Assert.NotSame(deleted, registry.GetOrCreateTrainableEnsembleForUser(deletedId));
        Assert.NotSame(disabled, registry.GetOrCreateTrainableEnsembleForUser(disabledId));
        var probe = StableExamples(12, 70);
        Assert.False(deleted.TrainValidated(probe, [], false, TestContext.Current.CancellationToken));
        Assert.False(disabled.TrainValidated(probe, [], false, TestContext.Current.CancellationToken));
        Assert.NotNull(global.GetAcceptedNeuralPrediction());
    }

    [Fact]
    public void PruningRemovesUnevaluatedOrphansWithoutRunningEitherLazyFactory()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = new PerUserEnsembleRegistry(global, neural, null, new EnsembleBlendBounds(.3, .75, .1), _pluginLog.Object);
        var cached = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<Guid, Lazy<EnsembleScoringStrategy>>>(
            typeof(PerUserEnsembleRegistry).GetField("_perUser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(registry));
        var orphanId = Guid.NewGuid();
        var liveId = Guid.NewGuid();
        var factoryCalls = 0;
        EnsembleScoringStrategy UnexpectedFactory()
        {
            factoryCalls++;
            throw new InvalidOperationException("Pruning must not materialize an unused ensemble.");
        }

        var orphan = new Lazy<EnsembleScoringStrategy>(UnexpectedFactory);
        var live = new Lazy<EnsembleScoringStrategy>(UnexpectedFactory);
        cached[orphanId] = orphan;
        cached[liveId] = live;
        registry.PruneOrphans([liveId]);
        Assert.False(cached.ContainsKey(orphanId));
        Assert.Same(live, cached[liveId]);
        Assert.False(orphan.IsValueCreated);
        Assert.False(live.IsValueCreated);
        Assert.Equal(0, factoryCalls);
    }

    private static void TrainOperatingGlobal(EnsembleScoringStrategy global, int seed = 10)
    {
        Assert.True(global.TrainValidated(StableExamples(300, seed), StableExamples(100, seed + 1), true, TestContext.Current.CancellationToken));
        Assert.Equal("Provisional", global.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.True(global.GetDiagnosticsSnapshot().NeuralShare > 0);
    }

    private static TrainingExample[] StableExamples(int count, int seed)
        => GenerateExamples(count).Select((row, index) => new TrainingExample
        {
            Features = row.Features,
            ObservationId = new Guid(index + 1, (short)seed, 0, new byte[8]),
            HasStableObservationId = true,
            Label = .85,
            GeneratedAtUtc = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }).ToArray();

    [Fact]
    public void GetOrCreateTrainableEnsembleForUser_CreatesDistinctPerUserInstance()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);

        Assert.NotSame(global, perUser);
        // Same user resolves to the same cached instance.
        Assert.Same(perUser, registry.GetOrCreateTrainableEnsembleForUser(userId));
        // The per-user heuristic keeps the genre-penalty-disabled invariant (ctor would have thrown otherwise).
        Assert.Equal(1.0, perUser.HeuristicStrategy.GenrePenaltyFloor);
    }

    [Fact]
    public void GetOrCreateTrainableEnsembleForUser_WarmStartsFromGlobalWeights()
    {
        using var neural = new NeuralScoringStrategy();
        // Train the global learned model so it has non-default weights + standardization stats to seed from.
        using var global = BuildGlobal(neural);
        Assert.True(global.LearnedStrategy.Train(GenerateExamples(60)));

        using var registry = BuildRegistry(global, neural);
        var perUser = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());

        // Freshly created per-user learned weights equal the global fit (warm start), not cold defaults.
        Assert.Equal(global.LearnedStrategy.GetCurrentWeights(), perUser.LearnedStrategy.GetCurrentWeights());
        Assert.Equal(global.LearnedStrategy.GetFeatureMeans(), perUser.LearnedStrategy.GetFeatureMeans());
    }

    [Fact]
    public void PerUserEnsemble_SharesGlobalNeuralByReference()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());

        Assert.Same(neural, perUser.NeuralStrategy);
    }

    [Fact]
    public void Dispose_DoesNotDisposeSharedNeural()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var personal = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());
        var snapshot = personal.CaptureServingSnapshot(0);
        var features = new CandidateFeatures { GenreSimilarity = .5 };
        var pinnedScore = snapshot.Strategy.Score(features);

        registry.Dispose();

        // The shared neural must survive the registry disposing its per-user ensembles - scoring still works
        // (a disposed ReaderWriterLockSlim would throw ObjectDisposedException here).
        var score = neural.Score(new CandidateFeatures { GenreSimilarity = 0.5 });
        Assert.InRange(score, 0.0, 1.0);
        Assert.Equal(pinnedScore, snapshot.Strategy.Score(features));
    }

    [Fact]
    public void HasPerUserModel_TrueOnlyAfterFileExists()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        Assert.False(registry.HasPerUserModel(userId));

        // Creating + training a per-user ensemble persists ml_weights_{id}.json.
        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.LearnedStrategy.Train(GenerateExamples(30)));

        Assert.True(registry.HasPerUserModel(userId));
        Assert.False(registry.HasPerUserModel(Guid.Empty));
    }

    [Fact]
    public void PruneOrphans_DeletesFilesForRemovedUsersOnly()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        var keep = Guid.NewGuid();
        var remove = Guid.NewGuid();
        foreach (var ensemble in new[] { keep, remove }.Select(registry.GetOrCreateTrainableEnsembleForUser))
        {
            Assert.True(ensemble.LearnedStrategy.Train(GenerateExamples(30)));
        }

        Assert.True(File.Exists(Path.Join(_dataPath, $"ml_weights_{remove:N}.json")));
        var keptLedger = AcceptedModelStore.GetLedgerPath(Path.Join(_dataPath, $"ensemble_state_{keep:N}.json"))!;
        var removedLedger = AcceptedModelStore.GetLedgerPath(Path.Join(_dataPath, $"ensemble_state_{remove:N}.json"))!;
        File.WriteAllText(keptLedger, "kept-ledger-canary");
        File.WriteAllText(removedLedger, "removed-ledger-canary");

        registry.PruneOrphans([keep]);

        Assert.True(File.Exists(Path.Join(_dataPath, $"ml_weights_{keep:N}.json")));
        Assert.False(File.Exists(Path.Join(_dataPath, $"ml_weights_{remove:N}.json")));
        Assert.False(File.Exists(Path.Join(_dataPath, $"ensemble_state_{remove:N}.json")));
        Assert.Equal("kept-ledger-canary", File.ReadAllText(keptLedger));
        Assert.False(File.Exists(removedLedger));
    }

    [Fact]
    public void PruneOrphans_LeavesGlobalFilesUntouched()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        // Plant the unsuffixed global files - the per-user globs must never match these.
        var globalWeights = Path.Join(_dataPath, "ml_weights.json");
        var globalState = Path.Join(_dataPath, "ensemble_state.json");
        File.WriteAllText(globalWeights, "{}");
        File.WriteAllText(globalState, "{}");

        registry.PruneOrphans([Guid.NewGuid()]);

        Assert.True(File.Exists(globalWeights));
        Assert.True(File.Exists(globalState));
    }

    [Fact]
    public void PruneOrphans_MalformedPerUserFilename_LeftUntouched()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        // A file that matches the per-user glob but whose embedded id is not a hex GUID must fail the id parse
        // and be skipped rather than throwing or being deleted.
        var malformed = Path.Join(_dataPath, "ml_weights_notahexid.json");
        File.WriteAllText(malformed, "{}");

        var ex = Record.Exception(() => registry.PruneOrphans([Guid.NewGuid()]));

        Assert.Null(ex);
        Assert.True(File.Exists(malformed));
    }

    [Fact]
    public void GetScoringStrategyForUser_WeightsFileDeletedAfterExistsCheck_FallsBackToGlobalAndDoesNotCache()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        // Materialize + train a per-user model so its weights file exists on disk and the user resolves to a
        // distinct per-user instance.
        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.LearnedStrategy.Train(GenerateExamples(30)));
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");
        Assert.True(File.Exists(weightsFile));

        // Simulate the eviction race: the weights file is deleted directly on disk, and the session-cached entry
        // is dropped so the read path re-checks the file. With the file gone the stray entry must be discarded and
        // the user falls back to the exact global instance rather than lingering on a per-user model.
        File.Delete(weightsFile);
        Assert.True(registry.EvictPerUserModel(userId));

        var resolved = registry.GetScoringStrategyForUser(userId);

        Assert.Same(global, resolved);
        // The fallback must not have re-cached a per-user model for this user.
        Assert.False(registry.HasPerUserModel(userId));
    }

    [Fact]
    public void GetDiagnostics_ColdStartUser_ReturnsGlobalSnapshot()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        var diag = registry.GetDiagnostics(Guid.NewGuid());
        var globalDiag = global.GetDiagnosticsSnapshot();

        Assert.Equal(globalDiag.Alpha, diag.Alpha);
        Assert.Equal(globalDiag.TrainingExampleCount, diag.TrainingExampleCount);
    }

    [Fact]
    public void GetOrCreateTrainableEnsembleForUser_ConcurrentSameUser_BuildsExactlyOneInstance()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        // Fire many concurrent GetOrCreate calls for one user. The registry stores a Lazy per user, so the
        // ensemble must be built exactly once and every caller must observe the same reference. Before the
        // Lazy guard, a racing GetOrAdd could build several throw-away ensembles and hand different ones out.
        const int concurrency = 16;
        var results = new EnsembleScoringStrategy[concurrency];
        Parallel.For(0, concurrency, i => results[i] = registry.GetOrCreateTrainableEnsembleForUser(userId));

        var first = results[0];
        Assert.NotSame(global, first);
        foreach (var resolved in results)
        {
            Assert.Same(first, resolved);
        }
    }

    [Fact]
    public void PerUserEnsembles_ShareSingleHeuristicInstance()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        var a = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());
        var b = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());

        // One stateless genre-penalty-disabled heuristic is shared across every per-user ensemble rather than
        // each ensemble constructing its own copy - distinct ensembles must reference the same instance.
        Assert.Same(a.HeuristicStrategy, b.HeuristicStrategy);
    }

    [Fact]
    public void GetUserModelDiagnostics_ColdStartThenTrained_FlipsIsPerUserAtomically()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        // Cold-start: no per-user file, so the snapshot must be the global fallback flagged IsPerUser=false.
        var (coldDiag, coldIsPerUser) = registry.GetUserModelDiagnostics(userId);
        Assert.False(coldIsPerUser);
        Assert.Equal(global.GetDiagnosticsSnapshot().Alpha, coldDiag.Alpha);

        // Creating + training a per-user model persists ml_weights_{id}.json.
        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.LearnedStrategy.Train(GenerateExamples(30)));

        // The snapshot and the per-user flag are resolved together, so once the model exists the flag flips.
        var (warmDiag, warmIsPerUser) = registry.GetUserModelDiagnostics(userId);
        Assert.True(warmIsPerUser);
        Assert.Equal(perUser.GetDiagnosticsSnapshot().Alpha, warmDiag.Alpha);
    }

    [Fact]
    public void Reconfigure_UpdatesAlreadyMaterializedPerUserEnsembleBounds()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        // Materialize a per-user ensemble, which is built from the registry's current blend bounds
        // (AlphaMax defaults to EnsembleScoringStrategy.DefaultAlphaMax).
        var perUser = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());
        Assert.Equal(EnsembleScoringStrategy.DefaultAlphaMax, perUser.GetDiagnosticsSnapshot().AlphaMax);

        // A configuration change reconfigures the registry, which must push the new bounds onto the already
        // built per-user ensemble rather than leaving it on its construction-time bounds until a restart.
        registry.Reconfigure(new EnsembleBlendBounds(0.2, 0.6, 0.25));

        Assert.Equal(0.6, perUser.GetDiagnosticsSnapshot().AlphaMax);
        Assert.Equal(0.2, perUser.GetDiagnosticsSnapshot().AlphaMin);
    }

    [Fact]
    public void PerUserEnsemble_WarmStartedFromGlobal_ComputesAlphaFromOwnExampleCount()
    {
        using var neural = new NeuralScoringStrategy();
        // Train the global on a large set so it carries a high example count and a high blend alpha.
        using var global = BuildGlobal(neural);
        Assert.True(global.Train(GenerateExamples(60)));
        var globalDiag = global.GetDiagnosticsSnapshot();

        using var registry = BuildRegistry(global, neural);
        var perUser = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());

        // Warm-start seeds the learned weights but NOT the blend state. Training the per-user ensemble on a
        // small set must compute its own alpha from ITS example count (15), not inherit the global's higher
        // blend confidence from 60 examples.
        Assert.True(perUser.Train(GenerateExamples(15)));
        var perUserDiag = perUser.GetDiagnosticsSnapshot();

        Assert.Equal(15, perUserDiag.TrainingExampleCount);
        Assert.NotEqual(globalDiag.TrainingExampleCount, perUserDiag.TrainingExampleCount);

        // Alpha grows monotonically with the example count via the sigmoid, so the data-poor user's alpha must
        // not exceed the data-rich global's alpha. This is the invariant the SeedFrom-does-not-copy-blend fix protects.
        Assert.True(
            perUserDiag.Alpha <= globalDiag.Alpha,
            $"per-user alpha ({perUserDiag.Alpha}) must not exceed global alpha ({globalDiag.Alpha})");
    }

    [Fact]
    public void InvalidExistingWeights_FallBackWithoutDeletingUserFilesAndWarmStartTraining()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        Assert.True(global.LearnedStrategy.Train(GenerateExamples(60)));
        using var registry = BuildRegistry(global, neural);
        var user = Guid.NewGuid();
        var path = Path.Join(_dataPath, $"ml_weights_{user:N}.json");
        var invalid = JsonSerializer.Serialize(new { Version = 3, Weights = DefaultWeights.CreateWeightArray(), Bias = 0.0 });
        File.WriteAllText(path, invalid);
        Assert.Same(global, registry.GetScoringStrategyForUser(user));
        Assert.False(registry.HasPerUserModel(user));
        Assert.False(registry.GetUserModelDiagnostics(user).IsPerUser);
        Assert.Equal(invalid, File.ReadAllText(path));
        var trainable = registry.GetOrCreateTrainableEnsembleForUser(user);
        Assert.Equal(global.LearnedStrategy.GetCurrentWeights(), trainable.LearnedStrategy.GetCurrentWeights());
        Assert.False(trainable.LearnedStrategy.HasOwnWeights);
    }

    [Fact]
    public void ValidV6Weights_AreRetainedIncludingFilesWithGenerationZero()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var user = Guid.NewGuid();
        var path = Path.Join(_dataPath, $"ml_weights_{user:N}.json");
        var valid = JsonSerializer.Serialize(new { Version = 6, Weights = DefaultWeights.CreateWeightArray(), Bias = 0.1, TrainingGeneration = 0 });
        File.WriteAllText(path, valid);
        Assert.NotSame(global, registry.GetScoringStrategyForUser(user));
        Assert.True(registry.HasPerUserModel(user));
        Assert.Equal(valid, File.ReadAllText(path));
        Assert.Equal(6, LearnedScoringStrategy.CurrentWeightsVersion);
        Assert.Equal(6, NeuralScoringStrategy.CurrentWeightsVersion);
    }

    [Fact]
    public void GlobalSeedAlone_IsNotMislabelledAsAPersonalFit()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var user = Guid.NewGuid();
        registry.GetOrCreateTrainableEnsembleForUser(user);
        Assert.Same(global, registry.GetEnsembleForUser(user));
        Assert.False(registry.HasPerUserModel(user));
    }

    [Fact]
    public void EvictPerUserModel_ExistingModel_DeletesFilesAndFallsBackToGlobal()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.LearnedStrategy.Train(GenerateExamples(30)));
        Assert.True(File.Exists(Path.Join(_dataPath, $"ml_weights_{userId:N}.json")));
        Assert.NotSame(global, registry.GetScoringStrategyForUser(userId));

        var evicted = registry.EvictPerUserModel(userId);

        Assert.True(evicted);
        Assert.False(File.Exists(Path.Join(_dataPath, $"ml_weights_{userId:N}.json")));
        Assert.False(File.Exists(Path.Join(_dataPath, $"ensemble_state_{userId:N}.json")));
        Assert.False(registry.HasPerUserModel(userId));
        // After eviction the user scores on the shared global instance again (reference identity).
        Assert.Same(global, registry.GetScoringStrategyForUser(userId));
    }

    [Fact]
    public void EvictPerUserModel_NoModel_ReturnsFalseAndLeavesGlobalUntouched()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        Assert.False(registry.EvictPerUserModel(Guid.NewGuid()));
        Assert.False(registry.EvictPerUserModel(Guid.Empty));
    }

    [Fact]
    public void EvictStaleModels_ModelOlderThanCutoff_IsEvictedAndFallsBackToGlobal()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.Train(GenerateExamples(30)));
        Assert.True(File.Exists(Path.Join(_dataPath, $"ml_weights_{userId:N}.json")));

        // Pin the last-trained time to a fixed point in the past so the sweep is deterministic and does not
        // depend on the wall clock at test time.
        PinLastTrained(userId, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var ledgerPath = AcceptedModelStore.GetLedgerPath(Path.Join(_dataPath, $"ensemble_state_{userId:N}.json"))!;
        File.WriteAllText(ledgerPath, "spent-titles-must-not-be-recycled");

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(1, evicted);
        Assert.False(File.Exists(Path.Join(_dataPath, $"ml_weights_{userId:N}.json")));
        Assert.False(File.Exists(Path.Join(_dataPath, $"ensemble_state_{userId:N}.json")));
        Assert.Same(global, registry.GetScoringStrategyForUser(userId));
        Assert.Equal("spent-titles-must-not-be-recycled", File.ReadAllText(ledgerPath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RegularRetirementRetainsSpentTitlesAndHealthyGlobalFallbackAcrossRestart(bool inactiveSweep, bool restartBeforeRetirement)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var store = new AcceptedModelStore(statePath);
        var registry = BuildRegistry(global, neural);
        try
        {
            var personal = registry.GetOrCreateTrainableEnsembleForUser(id);
            Assert.True(personal.TrainValidated(StableExamples(72, 80), StableExamples(60, 81), false, TestContext.Current.CancellationToken));
            var spent = StableExamples(20, 82).Select(row => row.ObservationId).ToArray();
            new AcceptanceObservationLedger(AcceptedModelStore.GetLedgerPath(statePath), File.WriteAllText).Spend(spent, [], true);
            var ledgerBefore = File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!);
            var assessmentBefore = JsonSerializer.Deserialize<ModelTrainingAssessment>(File.ReadAllText(statePath + ".assessment.json"), AssessmentOptions)!;
            if (restartBeforeRetirement)
            {
                registry.Dispose();
                registry = BuildRegistry(global, neural);
            }

            if (inactiveSweep)
            {
                var cutoff = new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc);
                Assert.Equal(1, registry.EvictInactiveModels(cutoff, new Dictionary<Guid, DateTime?> { [id] = cutoff.AddDays(-1) }));
            }
            else
            {
                Assert.True(registry.EvictPerUserModel(id));
            }

            Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
            Assert.False(File.Exists(Path.Join(_dataPath, $"ml_weights_{id:N}.json")));
            Assert.Equal(ledgerBefore, File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!));
            Assert.Equal(spent.Order(), store.ReadSpentAcceptanceIds(null, true).Order());
            Assert.Equal("GlobalPrior", registry.GetDiagnostics(id).ValidationLevel);
            registry.Dispose();
            registry = BuildRegistry(global, neural);
            var diagnostics = registry.GetDiagnostics(id);
            Assert.Equal("GlobalPrior", diagnostics.ValidationLevel);
            Assert.True(diagnostics.EffectiveAlpha > 0);
            Assert.True(diagnostics.NeuralShare > 0);
            Assert.False(registry.HasPerUserModel(id));
            var retired = JsonSerializer.Deserialize<ModelTrainingAssessment>(File.ReadAllText(statePath + ".assessment.json"), AssessmentOptions)!;
            Assert.Equal(assessmentBefore.ObservedTrainingIds, retired.ObservedTrainingIds);
            Assert.Equal(assessmentBefore.ReservedOperatingInputDigests, retired.ReservedOperatingInputDigests);
            Assert.Equal(assessmentBefore.AcceptanceBlockCursor, retired.AcceptanceBlockCursor);
            Assert.True(retired.AcceptanceLedgerRequired);
            Assert.Equal(0, retired.AcceptedModelRevision);
            Assert.True(retired.ModelRetired);
            Assert.NotNull(retired.RetiredThroughModelRevision);
            Assert.True(retired.RetiredThroughModelRevision >= assessmentBefore.AcceptedModelRevision);
            Assert.NotNull(retired.RetiredAtUtc);
            Assert.Equal(ledgerBefore, File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!));
        }
        finally
        {
            registry.Dispose();
        }
    }

    [Theory]
    [InlineData("missing-ledger")]
    [InlineData("corrupt-ledger")]
    [InlineData("missing-assessment")]
    [InlineData("corrupt-assessment")]
    [InlineData("recovery")]
    [InlineData("reserved")]
    public void RetirementCannotHideLostTrustDataOrReleaseExistingRecoveryRestrictions(string fault)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var ledger = AcceptedModelStore.GetLedgerPath(statePath)!;
        var assessmentPath = statePath + ".assessment.json";
        using (var registry = BuildRegistry(global, neural))
        {
            Assert.True(registry.GetOrCreateTrainableEnsembleForUser(id).TrainValidated(StableExamples(72, 90), StableExamples(60, 91), false, TestContext.Current.CancellationToken));
            if (fault is "recovery" or "reserved")
            {
                var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(assessmentPath))!;
                journal["IndependentRecoveryRequired"] = fault == "recovery";
                if (fault == "reserved") journal["ReservedOperatingInputDigests"] = new System.Text.Json.Nodes.JsonArray(new string('A', 64));
                File.WriteAllText(assessmentPath, journal.ToJsonString());
            }

            Assert.True(registry.EvictPerUserModel(id));
        }

        if (fault == "missing-ledger") File.Delete(ledger);
        if (fault == "corrupt-ledger") File.WriteAllText(ledger, "damaged ledger");
        if (fault == "missing-assessment") File.Delete(assessmentPath);
        if (fault == "corrupt-assessment") File.WriteAllText(assessmentPath, "{ damaged journal");
        using var restarted = BuildRegistry(global, neural);
        var diagnostics = restarted.GetDiagnostics(id);
        Assert.Equal("Heuristic", diagnostics.ValidationLevel);
        Assert.Equal(0, diagnostics.EffectiveAlpha);
        Assert.Equal(0, diagnostics.NeuralShare);
        Assert.True(global.GetDiagnosticsSnapshot().NeuralShare > 0);
        Assert.False(restarted.HasPerUserModel(id));
        if (fault == "corrupt-ledger") Assert.Equal("damaged ledger", File.ReadAllText(ledger));
    }

    [Fact]
    public void LifecycleRetirementCannotReactivateAnIndependentlyWithdrawnModelThroughGlobalPriors()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var store = new AcceptedModelStore(statePath);
        using (var registry = BuildRegistry(global, neural))
        {
            Assert.True(registry.GetOrCreateTrainableEnsembleForUser(id).TrainValidated(StableExamples(72, 92), StableExamples(60, 93), false, TestContext.Current.CancellationToken));
            var withdrawn = store.Read()!;
            withdrawn.Revision++;
            withdrawn.Retired = true;
            withdrawn.RetirementUtility = new AdmissionUtility(.02, .9, .01, null, .01);
            withdrawn.State.QualityGateFrozen = true;
            withdrawn.AcceptanceObservationIds = StableExamples(20, 94).Select(row => row.ObservationId).ToArray();
            Assert.True(store.Commit(withdrawn));
            Assert.True(registry.EvictPerUserModel(id));
        }

        using var restarted = BuildRegistry(global, neural);
        Assert.Equal("Heuristic", restarted.GetDiagnostics(id).ValidationLevel);
        Assert.Equal(0, restarted.GetDiagnostics(id).EffectiveAlpha);
        Assert.True(global.GetDiagnosticsSnapshot().NeuralShare > 0);
        var assessment = JsonSerializer.Deserialize<ModelTrainingAssessment>(File.ReadAllText(statePath + ".assessment.json"), AssessmentOptions)!;
        Assert.True(assessment.IndependentRecoveryRequired);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("old-schema")]
    [InlineData("invalid-publication")]
    public void RetirementMigratesPreLedgerAcceptanceIdsBeforeRemovingTheirOnlyCheckpoint(string compatibility)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var spent = StableExamples(20, 95).Select(row => row.ObservationId).ToArray();
        var parameters = global.LearnedStrategy.CapturePredictionSnapshot().ExportParameters();
        var legacy = new AcceptedModelBundle
        {
            Version = 1, Revision = 1, Learned = parameters, Mixture = new AdmissionMixture(.5, 0), AlphaCap = .75,
            AcceptanceObservationIds = spent, Utility = new AdmissionUtility(.02, .9, .01, null, null),
            State = new EnsembleScoringStrategy.EnsembleStateData { Alpha = .75 }, TrainedAtUtc = DateTime.UtcNow
        };
        if (compatibility == "old-schema") legacy.Learned.Version = 5;
        if (compatibility == "invalid-publication") legacy.PublishedAtUtc = legacy.TrainedAtUtc.AddTicks(-1);
        File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, JsonSerializer.Serialize(legacy));
        File.WriteAllText(statePath + ".assessment.json", JsonSerializer.Serialize(new ModelTrainingAssessment { AcceptedModelRevision = 1, IndependentAdmissionEnabled = true }));
        Assert.False(File.Exists(AcceptedModelStore.GetLedgerPath(statePath)));
        using (var registry = BuildRegistry(global, neural)) Assert.True(registry.EvictPerUserModel(id));
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
        Assert.Equal(spent.Order(), new AcceptedModelStore(statePath).ReadSpentAcceptanceIds(null, true).Order());
        using var restarted = BuildRegistry(global, neural);
        Assert.Equal("GlobalPrior", restarted.GetDiagnostics(id).ValidationLevel);
    }

    [Theory]
    [InlineData("rejected-checkpoint")]
    [InlineData("ledger-write")]
    [InlineData("corrupt-assessment")]
    public void RetirementFailuresNeverDestroyTheOnlySpentReceiptsOrRepairDamagedTrust(string fault)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var weightsPath = Path.Join(_dataPath, $"ml_weights_{id:N}.json");
        var parameters = new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters();
        var legacy = new AcceptedModelBundle
        {
            Revision = 1, Learned = parameters, Mixture = new AdmissionMixture(.5, 0), AlphaCap = .75,
            AcceptanceObservationIds = StableExamples(20, 96).Select(row => row.ObservationId).ToArray(),
            Utility = new AdmissionUtility(.02, .9, .01, null, null),
            State = new EnsembleScoringStrategy.EnsembleStateData { Alpha = .75 }, TrainedAtUtc = DateTime.UtcNow
        };
        if (fault == "rejected-checkpoint") legacy.AcceptanceObservationIds[0] = Guid.Empty;
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var ledgerPath = AcceptedModelStore.GetLedgerPath(statePath)!;
        File.WriteAllText(bundlePath, JsonSerializer.Serialize(legacy));
        File.WriteAllText(weightsPath, JsonSerializer.Serialize(parameters));
        File.WriteAllText(statePath, JsonSerializer.Serialize(legacy.State));
        const string damagedTrust = "{ damaged trust assessment";
        File.WriteAllText(statePath + ".assessment.json", damagedTrust);
        var before = File.ReadAllBytes(bundlePath);
        if (fault == "ledger-write") Directory.CreateDirectory(ledgerPath);

        using var registry = BuildRegistry(global, neural);
        if (fault == "corrupt-assessment")
        {
            Assert.False(registry.EvictPerUserModel(id));
            Assert.Equal(before, File.ReadAllBytes(bundlePath));
            Assert.True(File.Exists(weightsPath));
            Assert.Equal(legacy.AcceptanceObservationIds.Order(), new AcceptedModelStore(statePath).ReadSpentAcceptanceIds(null, true).Order());
        }
        else
        {
            var cutoff = DateTime.UtcNow;
            Assert.Equal(0, registry.EvictInactiveModels(cutoff, new Dictionary<Guid, DateTime?> { [id] = cutoff.AddDays(-1) }));
            Assert.Equal(before, File.ReadAllBytes(bundlePath));
            Assert.True(File.Exists(weightsPath));
        }
        Assert.Equal(damagedTrust, File.ReadAllText(statePath + ".assessment.json"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedRetirementBoundaryWriteRetainsV5CheckpointUntilRetryAcrossRestart(bool restartBeforeRetry)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var weightsPath = Path.Join(_dataPath, $"ml_weights_{id:N}.json");
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var assessmentPath = statePath + ".assessment.json";
        var legacy = new AcceptedModelBundle
        {
            Revision = 17, Learned = new LearnedScoringStrategy.WeightsData { Version = 5, TrainingGeneration = 1, Weights = new double[38] },
            Mixture = new AdmissionMixture(.5, 0), AlphaCap = .75,
            AcceptanceObservationIds = StableExamples(20, 98).Select(row => row.ObservationId).ToArray(),
            Utility = new AdmissionUtility(.02, .9, .01, null, null),
            State = new EnsembleScoringStrategy.EnsembleStateData { Alpha = .75 }, TrainedAtUtc = DateTime.UtcNow
        };
        File.WriteAllText(bundlePath, JsonSerializer.Serialize(legacy));
        File.WriteAllText(weightsPath, JsonSerializer.Serialize(legacy.Learned));
        File.WriteAllText(statePath, JsonSerializer.Serialize(legacy.State));
        File.WriteAllText(assessmentPath, JsonSerializer.Serialize(new ModelTrainingAssessment
        {
            AcceptedModelRevision = 3, HighestSeenAcceptedModelRevision = 3, IndependentAdmissionEnabled = true,
            ReservedOperatingInputDigests = [new string('a', 64)]
        }));
        var before = File.ReadAllBytes(bundlePath);
        var assessmentBefore = File.ReadAllBytes(assessmentPath);
        var blocked = true;
        PerUserEnsembleRegistry CreateRegistry() => new(global, neural, _dataPath, new EnsembleBlendBounds(.3, .75, .15), _pluginLog.Object)
        {
            RetirementAssessmentWriter = (path, json) =>
            {
                if (blocked) throw new IOException("Injected retirement-boundary write failure.");
                File.WriteAllText(path, json);
            }
        };
        var registry = CreateRegistry();
        try
        {
            Assert.False(registry.EvictPerUserModel(id));
            Assert.Equal(before, File.ReadAllBytes(bundlePath));
            Assert.True(File.Exists(weightsPath));
            Assert.Equal(assessmentBefore, File.ReadAllBytes(assessmentPath));
            if (restartBeforeRetry)
            {
                registry.Dispose();
                registry = CreateRegistry();
            }

            Assert.False(registry.EvictPerUserModel(id));
            Assert.Equal(before, File.ReadAllBytes(bundlePath));
            blocked = false;
            Assert.True(registry.EvictPerUserModel(id));
            var assessment = EnsembleScoringStrategy.ReadAssessment(assessmentPath, true)!;
            Assert.Equal(17, assessment.RetiredThroughModelRevision);
            Assert.Equal(new[] { new string('a', 64) }, assessment.ReservedOperatingInputDigests);
            Assert.True(new AcceptedModelStore(statePath).ReadSpentAcceptanceIds(null, true).IsSupersetOf(legacy.AcceptanceObservationIds));
            Assert.False(File.Exists(bundlePath));
            File.WriteAllBytes(bundlePath, before);
            using (var restarted = BuildRegistry(global, neural)) Assert.Equal(0, restarted.GetDiagnostics(id).EffectiveAlpha);
            var compatible = JsonSerializer.Deserialize<AcceptedModelBundle>(before)!;
            compatible.Learned.Version = LearnedScoringStrategy.CurrentWeightsVersion;
            compatible.Learned.Weights = new double[CandidateFeatures.FeatureCount];
            compatible.Learned.Bias = .85;
            var compatibleBytes = JsonSerializer.SerializeToUtf8Bytes(compatible);
            var control = Guid.NewGuid();
            var controlStatePath = Path.Join(_dataPath, $"ensemble_state_{control:N}.json");
            File.WriteAllBytes(AcceptedModelStore.GetBundlePath(controlStatePath)!, compatibleBytes);
            File.WriteAllBytes(bundlePath, compatibleBytes);
            using var replay = BuildRegistry(global, neural);
            Assert.True(replay.GetDiagnostics(control).EffectiveAlpha > 0);
            Assert.Equal(0, replay.GetDiagnostics(id).EffectiveAlpha);
        }
        finally
        {
            registry.Dispose();
        }
    }

    [Theory]
    [InlineData("pre-ledger", false)]
    [InlineData("valid-ledger", false)]
    [InlineData("valid-ledger", true)]
    [InlineData("missing-ledger", false)]
    [InlineData("corrupt-ledger", false)]
    [InlineData("bad-checksum", false)]
    [InlineData("bad-receipt", false)]
    public void UnknownPolicyRetirementUsesOnlyVerifiedReceiptsAndReportsConfirmedDeletion(string fault, bool inactiveSweep)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var weightsPath = Path.Join(_dataPath, $"ml_weights_{id:N}.json");
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var ledgerPath = AcceptedModelStore.GetLedgerPath(statePath)!;
        var legacy = new AcceptedModelBundle
        {
            Revision = 17, ProvisionalOperatingPolicyVersion = 99,
            Learned = new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters(),
            Mixture = new AdmissionMixture(.5, 0), AlphaCap = .75,
            AcceptanceObservationIds = StableExamples(20, 97).Select(row => row.ObservationId).ToArray(),
            AcceptanceLedgerRequired = fault != "pre-ledger",
            Utility = new AdmissionUtility(.02, .9, .01, null, null),
            State = new EnsembleScoringStrategy.EnsembleStateData { Alpha = .75 }, TrainedAtUtc = DateTime.UtcNow
        };
        if (fault == "bad-receipt") legacy.AcceptanceObservationIds[0] = Guid.Empty;
        if (fault == "valid-ledger") new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Spend(legacy.AcceptanceObservationIds, [], false);
        if (fault == "corrupt-ledger") File.WriteAllText(ledgerPath, "damaged ledger");
        if (fault == "bad-checksum") File.WriteAllText(ledgerPath, "JFH-ACCEPTANCE-1\n" + new string('0', 64) + "\n");
        File.WriteAllText(bundlePath, JsonSerializer.Serialize(legacy));
        File.WriteAllText(weightsPath, JsonSerializer.Serialize(legacy.Learned));
        File.WriteAllText(statePath, JsonSerializer.Serialize(legacy.State));
        var assessmentPath = statePath + ".assessment.json";
        File.WriteAllText(assessmentPath, JsonSerializer.Serialize(new ModelTrainingAssessment { AcceptedModelRevision = 3, HighestSeenAcceptedModelRevision = 3, IndependentAdmissionEnabled = true }));
        var bundleBefore = File.ReadAllBytes(bundlePath);
        var assessmentBefore = File.ReadAllBytes(assessmentPath);
        var ledgerBefore = File.Exists(ledgerPath) ? File.ReadAllBytes(ledgerPath) : null;
        Assert.Null(new AcceptedModelStore(statePath).Read());
        var succeeds = fault is "pre-ledger" or "valid-ledger";
        using var registry = BuildRegistry(global, neural);
        if (inactiveSweep)
        {
            var cutoff = DateTime.UtcNow;
            Assert.Equal(succeeds ? 1 : 0, registry.EvictInactiveModels(cutoff, new Dictionary<Guid, DateTime?> { [id] = cutoff.AddDays(-1) }));
        }
        else
        {
            Assert.Equal(succeeds, registry.EvictPerUserModel(id));
        }

        Assert.Equal(!succeeds, File.Exists(bundlePath));
        Assert.Equal(!succeeds, File.Exists(weightsPath));
        Assert.Equal(!succeeds, File.Exists(statePath));
        if (succeeds)
        {
            Assert.Equal(legacy.AcceptanceObservationIds.Order(), new AcceptedModelStore(statePath).ReadSpentAcceptanceIds(null, true).Order());
            var assessment = JsonSerializer.Deserialize<ModelTrainingAssessment>(File.ReadAllText(assessmentPath), AssessmentOptions)!;
            Assert.True(assessment.ModelRetired);
            Assert.True(assessment.AcceptanceLedgerRequired);
            Assert.Equal(0, assessment.AcceptedModelRevision);
            Assert.Equal(legacy.Revision, assessment.HighestSeenAcceptedModelRevision);
            Assert.Equal(legacy.Revision, assessment.RetiredThroughModelRevision);
            Assert.NotNull(assessment.RetiredAtUtc);
        }
        else
        {
            Assert.Equal(bundleBefore, File.ReadAllBytes(bundlePath));
            Assert.Equal(assessmentBefore, File.ReadAllBytes(assessmentPath));
            if (ledgerBefore is null) Assert.False(File.Exists(ledgerPath));
        }

        if (ledgerBefore is not null) Assert.Equal(ledgerBefore, File.ReadAllBytes(ledgerPath));
    }

    [Theory]
    [InlineData(0L, 0L, null, null)]
    [InlineData(5L, 0L, null, 5L)]
    [InlineData(0L, 12L, 12L, 12L)]
    [InlineData(0L, 12L, 17L, 17L)]
    public void RetirementWithoutAFreshPublicationPreservesTheCumulativeRevisionBoundary(long acceptedRevision, long highestRevision, long? existingBoundary, long? expectedBoundary)
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var weightsPath = Path.Join(_dataPath, $"ml_weights_{id:N}.json");
        File.WriteAllText(weightsPath, JsonSerializer.Serialize(new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters()));
        var assessmentPath = statePath + ".assessment.json";
        File.WriteAllText(assessmentPath, JsonSerializer.Serialize(new ModelTrainingAssessment
        {
            AcceptedModelRevision = acceptedRevision,
            HighestSeenAcceptedModelRevision = highestRevision,
            RetiredThroughModelRevision = existingBoundary,
            ModelRetired = existingBoundary.HasValue,
            RetiredAtUtc = existingBoundary.HasValue ? DateTime.UtcNow.AddDays(-1) : null,
            IndependentAdmissionEnabled = true
        }));

        using var registry = BuildRegistry(global, neural);
        Assert.True(registry.EvictPerUserModel(id));
        var assessment = JsonSerializer.Deserialize<ModelTrainingAssessment>(File.ReadAllText(assessmentPath), AssessmentOptions)!;
        Assert.Equal(expectedBoundary, assessment.RetiredThroughModelRevision);
        Assert.True(assessment.ModelRetired);
        Assert.Equal(0, assessment.AcceptedModelRevision);
        Assert.NotNull(assessment.RetiredAtUtc);
        Assert.False(File.Exists(weightsPath));
    }

    [Fact]
    public void PartialLegacyDeletionRetryPreservesAnUnknownTimestampRetirementBoundary()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var weightsPath = Path.Join(_dataPath, $"ml_weights_{id:N}.json");
        File.WriteAllText(weightsPath, JsonSerializer.Serialize(new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters()));
        var retiredAt = DateTime.UtcNow.AddDays(-1);
        File.WriteAllText(statePath + ".assessment.json", JsonSerializer.Serialize(new ModelTrainingAssessment
        {
            ModelRetired = true, RetiredAtUtc = retiredAt, IndependentAdmissionEnabled = true
        }));
        var blocked = true;
        var files = new Mock<IFile>();
        files.Setup(file => file.Exists(It.IsAny<string>())).Returns((string path) => File.Exists(path));
        files.Setup(file => file.Delete(It.IsAny<string>())).Callback((string path) =>
        {
            if (blocked && path == weightsPath) throw new IOException("Injected partial deletion.");
            File.Delete(path);
        });
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(system => system.File).Returns(files.Object);
        using var registry = new PerUserEnsembleRegistry(global, neural, _dataPath, new(.3, .75, .15), _pluginLog.Object, fileSystem: fileSystem.Object);
        Assert.False(registry.EvictPerUserModel(id));
        var first = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
        Assert.Null(first.RetiredThroughModelRevision);
        Assert.Equal(retiredAt, first.RetiredAtUtc);
        blocked = false;
        Assert.True(registry.EvictPerUserModel(id));
        var second = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
        Assert.Null(second.RetiredThroughModelRevision);
        Assert.Equal(retiredAt, second.RetiredAtUtc);
    }

    [Fact]
    public void UnreadableRetirementReceiptLogsNoPersonalPathOrRawException()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{id:N}.json");
        var weightsPath = Path.Join(_dataPath, $"ml_weights_{id:N}.json");
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        File.WriteAllText(weightsPath, "retained personal weights");
        File.WriteAllText(bundlePath, "{}");
        using var registry = BuildRegistry(global, neural);
        using (var unreadable = new FileStream(bundlePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Unix file-sharing behavior is not a Windows sharing violation. A bounded-read
            // failure exercises the same catch without relying on process privileges or chmod.
            if (!OperatingSystem.IsWindows()) unreadable.SetLength((10 * 1024 * 1024) + 1);
            var failure = Record.Exception(() => new AcceptedModelStore(statePath).ReadReceipt());
            Assert.NotNull(failure);
            if (OperatingSystem.IsWindows())
            {
                Assert.IsType<IOException>(failure);
                Assert.Contains(bundlePath, failure.Message, StringComparison.Ordinal);
            }

            Assert.False(registry.EvictPerUserModel(id));
        }

        Assert.True(File.Exists(weightsPath));
        Assert.True(File.Exists(bundlePath));
        var warning = Assert.Single(_pluginLog.Invocations, invocation => invocation.Method.Name == nameof(IPluginLogService.LogWarning));
        Assert.Null(warning.Arguments[2]);
        var message = Assert.IsType<string>(warning.Arguments[1]);
        Assert.DoesNotContain(_dataPath, message, StringComparison.Ordinal);
        Assert.DoesNotContain(bundlePath, message, StringComparison.Ordinal);
        Assert.DoesNotContain(id.ToString("N"), message, StringComparison.Ordinal);
    }

    [Fact]
    public void EvictStaleModels_MixedAgesAndOrphanState_OnlyCountsRetiredWeights()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var stale = Guid.NewGuid();
        var boundary = Guid.NewGuid();
        var orphan = Guid.NewGuid();
        var cutoff = new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var id in new[] { stale, boundary })
        {
            Assert.True(registry.GetOrCreateTrainableEnsembleForUser(id).Train(GenerateExamples(30)));
        }

        PinLastTrained(stale, cutoff.AddDays(-1));
        PinLastTrained(boundary, cutoff);
        var orphanState = Path.Join(_dataPath, $"ensemble_state_{orphan:N}.json");
        File.WriteAllText(orphanState, "{}");
        var globalWeights = Path.Join(_dataPath, "ml_weights.json");
        File.WriteAllText(globalWeights, "global-sentinel");

        Assert.Equal(1, registry.EvictStaleModels(cutoff));

        Assert.False(registry.HasPerUserModel(stale));
        Assert.True(registry.HasPerUserModel(boundary));
        Assert.True(File.Exists(Path.Join(_dataPath, $"ensemble_state_{boundary:N}.json")));
        Assert.False(File.Exists(orphanState));
        Assert.Equal("global-sentinel", File.ReadAllText(globalWeights));
    }

    [Fact]
    public void EvictStaleModels_ModelNewerThanCutoff_IsKept()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.Train(GenerateExamples(30)));

        // A user trained after the cutoff has an up-to-date model and must survive the sweep untouched, which
        // is what stops a single quiet cycle from evicting a still-active user.
        PinLastTrained(userId, new DateTime(2020, 7, 1, 0, 0, 0, DateTimeKind.Utc));

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(0, evicted);
        Assert.True(File.Exists(Path.Join(_dataPath, $"ml_weights_{userId:N}.json")));
        Assert.True(registry.HasPerUserModel(userId));
    }

    [Fact]
    public void EvictStaleModels_NoModels_ReturnsZero()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        Assert.Equal(0, registry.EvictStaleModels(DateTime.UtcNow));
    }

    [Fact]
    public void EvictStaleModels_MalformedPerUserFilename_LeftUntouchedAndNotCounted()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        // A file matching the weights glob but carrying a non-hex id fails the id parse, so the sweep must skip
        // it rather than throwing or counting it as an eviction.
        var malformed = Path.Join(_dataPath, "ml_weights_notahexid.json");
        File.WriteAllText(malformed, "{}");

        var evicted = registry.EvictStaleModels(DateTime.UtcNow);

        Assert.Equal(0, evicted);
        Assert.True(File.Exists(malformed));
    }

    [Fact]
    public void EvictStaleModels_StateFileWithoutWeights_RemovedButNotCounted()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        // A state file with no companion weights file is leftover metadata: the read path keys on the weights
        // file, so it can never rebuild a model from this alone. The weights walk never sees this id and orphan
        // pruning keeps files for live users, so the sweep must clean it up on its own. It is not a retired
        // model, so it must not be counted.
        var orphanState = Path.Join(_dataPath, $"ensemble_state_{userId:N}.json");
        File.WriteAllText(orphanState, "{}");

        var evicted = registry.EvictStaleModels(DateTime.UtcNow);

        Assert.Equal(0, evicted);
        Assert.False(File.Exists(orphanState));
    }

    [Fact]
    public void EvictStaleModels_StateFileWithWeights_KeptDuringOrphanSweep()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        // The counterpart to the orphan case: a state file whose weights file still exists belongs to a real
        // model that is fresh, so the orphan sweep must leave both in place. Train the user and stamp the state
        // after the cutoff so the age check keeps it, then confirm neither file is removed.
        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.Train(GenerateExamples(30)));
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");
        var stateFile = Path.Join(_dataPath, $"ensemble_state_{userId:N}.json");
        PinLastTrained(userId, new DateTime(2020, 7, 1, 0, 0, 0, DateTimeKind.Utc));

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(0, evicted);
        Assert.True(File.Exists(weightsFile));
        Assert.True(File.Exists(stateFile));
    }

    [Fact]
    public void EvictStaleModels_StateFileMissing_UsesWeightsFileWriteTime()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.Train(GenerateExamples(30)));
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");

        // With no state file the age decision falls back to the weights file's own write time. Delete the state
        // file and stamp the weights file well before the cutoff so the fallback drives an eviction.
        File.Delete(Path.Join(_dataPath, $"ensemble_state_{userId:N}.json"));
        File.SetLastWriteTimeUtc(weightsFile, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(1, evicted);
        Assert.False(File.Exists(weightsFile));
    }

    [Fact]
    public void EvictStaleModels_StateFileWriteTimeAfterCutoff_KeepsModel()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.Train(GenerateExamples(30)));
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");

        // Symmetric to the missing-state eviction: with the weights file stamped after the cutoff the fallback
        // keeps the model, proving the write-time branch drives both outcomes.
        File.Delete(Path.Join(_dataPath, $"ensemble_state_{userId:N}.json"));
        File.SetLastWriteTimeUtc(weightsFile, new DateTime(2020, 7, 1, 0, 0, 0, DateTimeKind.Utc));

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(0, evicted);
        Assert.True(File.Exists(weightsFile));
    }

    [Fact]
    public void EvictStaleModels_UnparseableStateStamp_FallsBackToWeightsFileWriteTime()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.Train(GenerateExamples(30)));
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");

        // A state file whose UpdatedAt cannot be parsed must not be trusted; the sweep falls back to the weights
        // file write time, so an old weights file is still evicted.
        SetStateStamp(userId, "not-a-timestamp");
        File.SetLastWriteTimeUtc(weightsFile, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(1, evicted);
        Assert.False(File.Exists(weightsFile));
    }

    [Fact]
    public void EvictStaleModels_CorruptStateJson_DoesNotThrowAndFallsBackToWeightsFileWriteTime()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);
        var userId = Guid.NewGuid();

        var perUser = registry.GetOrCreateTrainableEnsembleForUser(userId);
        Assert.True(perUser.Train(GenerateExamples(30)));
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");

        // A state file that is not valid JSON must be swallowed and the sweep must still complete off the weights
        // file write time rather than aborting the whole pass.
        File.WriteAllText(Path.Join(_dataPath, $"ensemble_state_{userId:N}.json"), "not json {{{");
        File.SetLastWriteTimeUtc(weightsFile, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var evicted = 0;
        var ex = Record.Exception(() => evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc)));

        Assert.Null(ex);
        Assert.Equal(1, evicted);
    }

    [Fact]
    public void EvictStaleModels_NoDataPath_ReturnsZero()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        // A registry with no data path cannot enumerate weight files, so the sweep is a no-op returning zero.
        using var registry = new PerUserEnsembleRegistry(
            global,
            neural,
            dataPath: null,
            new EnsembleBlendBounds(
                EnsembleScoringStrategy.DefaultAlphaMin,
                EnsembleScoringStrategy.DefaultAlphaMax,
                EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            _pluginLog.Object);

        Assert.Equal(0, registry.EvictStaleModels(DateTime.UtcNow));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void MemoryOnlyEvictionDoesNotProbeOrDeleteRelativeSidecarFiles(string? dataPath)
    {
        using var global = new EnsembleScoringStrategy();
        var files = new Mock<IFile>();
        files.Setup(file => file.Exists(It.IsAny<string>())).Returns(true);
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.Setup(system => system.File).Returns(files.Object);
        using var registry = new PerUserEnsembleRegistry(global, null, dataPath, new EnsembleBlendBounds(.3, .75, .15), _pluginLog.Object, fileSystem: fileSystem.Object);
        var user = Guid.NewGuid();
        registry.GetOrCreateTrainableEnsembleForUser(user);
        Assert.True(registry.EvictPerUserModel(user));
        files.Verify(file => file.Exists(It.IsAny<string>()), Times.Never);
        files.Verify(file => file.Delete(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void ExplicitEvictionFindsABundleOnlyModelBeforeAnyReadMaterializesIt()
    {
        using var global = new EnsembleScoringStrategy();
        using var registry = new PerUserEnsembleRegistry(global, null, _dataPath, new EnsembleBlendBounds(.3, .75, .15), _pluginLog.Object);
        var user = Guid.NewGuid();
        var statePath = Path.Join(_dataPath, $"ensemble_state_{user:N}.json");
        var parameters = new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters();
        parameters.TrainingGeneration = 1;
        var bundle = new AcceptedModelBundle
        {
            Learned = parameters,
            Mixture = new AdmissionMixture(.5, 0),
            AlphaCap = .75,
            NeuralCap = 0,
            Revision = 1,
            TrainedAtUtc = DateTime.UtcNow,
            AcceptanceObservationIds = Enumerable.Range(1, 20).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray(),
            Utility = new AdmissionUtility(.02, .9, .01, null, null),
            State = new EnsembleScoringStrategy.EnsembleStateData { Alpha = .75, QualityGateFrozen = false }
        };
        Assert.True(new AcceptedModelStore(statePath).Commit(bundle));
        Assert.False(File.Exists(statePath));
        Assert.False(File.Exists(Path.Join(_dataPath, $"ml_weights_{user:N}.json")));
        Assert.Equal(0, registry.EvictStaleModels(DateTime.UtcNow.AddDays(1)));
        Assert.True(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
        Assert.True(registry.EvictPerUserModel(user));
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
        Assert.Same(global, registry.GetScoringStrategyForUser(user));
        Assert.True(File.Exists(AcceptedModelStore.GetLedgerPath(statePath)));
    }

    // Rewrites the persisted UpdatedAt stamp so the age sweep reads a fixed last-trained time instead of the
    // now-stamp a real training save would write.
    private void PinLastTrained(Guid userId, DateTime lastTrainedUtc) =>
        SetStateStamp(userId, lastTrainedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    // Writes a raw UpdatedAt value into the persisted state so tests can exercise both valid stamps and the
    // unparseable-stamp fallback path.
    private void SetStateStamp(Guid userId, string rawStamp)
    {
        var statePath = Path.Join(_dataPath, $"ensemble_state_{userId:N}.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(statePath))!;
        node["UpdatedAt"] = rawStamp;
        File.WriteAllText(statePath, node.ToJsonString());
    }

    [Fact]
    public void Reconfigure_ThenBuild_UsesTheNewBoundsForTheFreshEnsemble()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        // Reconfigure before any per-user ensemble is materialized, then build one: it must pick up the new
        // bounds at construction, not the registry's original construction-time bounds.
        registry.Reconfigure(new EnsembleBlendBounds(0.15, 0.55, 0.3));
        var perUser = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());
        var diag = perUser.GetDiagnosticsSnapshot();

        Assert.Equal(0.15, diag.AlphaMin);
        Assert.Equal(0.55, diag.AlphaMax);
    }

    [Fact]
    public void EvictStaleModels_EnumerateThrows_SwallowedAndReturnsZero()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);

        // The eviction sweep enumerates the data folder; an unexpected file-system failure there must be
        // swallowed so a single broken sweep never brings down the training run. Drive that outer catch by
        // making enumeration throw while the folder still reports as existing.
        var directory = new Mock<IDirectory>();
        directory.Setup(d => d.Exists(_dataPath)).Returns(true);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ml_weights_*.json"))
            .Throws(new IOException("enumeration failed"));
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.Directory).Returns(directory.Object);
        fileSystem.SetupGet(fs => fs.File).Returns(new FileSystem().File);

        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);

        Assert.Equal(0, registry.EvictStaleModels(DateTime.UtcNow));
    }

    [Fact]
    public void EvictStaleModels_LastTrainedTimeUnreadable_SkipsWithoutEvicting()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var userId = Guid.NewGuid();
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");

        // With no readable state stamp the sweep falls back to the weights file write time. If even that read
        // fails the model has no trustworthy age, and deleting it would throw away a possibly healthy model on
        // a momentarily unreadable file system. Enumerate the one weights file, report no state file, and make
        // the write-time read throw; the model must be left in place and never deleted.
        var directory = new Mock<IDirectory>();
        directory.Setup(d => d.Exists(_dataPath)).Returns(true);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ml_weights_*.json")).Returns([weightsFile]);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ensemble_state_*.json")).Returns([]);
        var statePath = Path.Join(_dataPath, $"ensemble_state_{userId:N}.json");
        var file = new Mock<IFile>();
        file.Setup(f => f.Exists(weightsFile)).Returns(true);
        file.Setup(f => f.Exists(statePath)).Returns(false);
        file.Setup(f => f.GetLastWriteTimeUtc(weightsFile)).Throws(new IOException("stat failed"));
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.Directory).Returns(directory.Object);
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);

        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(0, evicted);
        file.Verify(f => f.Delete(weightsFile), Times.Never);
    }

    [Fact]
    public void EvictStaleModels_WeightsDeleteFails_NotCountedAsEvicted()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var userId = Guid.NewGuid();
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");
        var statePath = Path.Join(_dataPath, $"ensemble_state_{userId:N}.json");

        // A stale model whose weights file cannot be deleted is not actually retired: the read path can rebuild
        // it. The delete throws and the file stays present, so the sweep must swallow the failure and count zero
        // rather than logging a retirement that did not happen.
        var directory = new Mock<IDirectory>();
        directory.Setup(d => d.Exists(_dataPath)).Returns(true);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ml_weights_*.json")).Returns([weightsFile]);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ensemble_state_*.json")).Returns([]);
        var file = new Mock<IFile>();
        file.Setup(f => f.Exists(weightsFile)).Returns(true);
        file.Setup(f => f.Exists(statePath)).Returns(false);
        file.Setup(f => f.Delete(weightsFile)).Throws(new UnauthorizedAccessException("locked " + weightsFile));
        file.Setup(f => f.GetLastWriteTimeUtc(weightsFile)).Returns(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.Directory).Returns(directory.Object);
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);

        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(0, evicted);
        var warning = Assert.Single(_pluginLog.Invocations, invocation => invocation.Method.Name == nameof(IPluginLogService.LogWarning));
        Assert.Null(warning.Arguments[2]);
        var message = Assert.IsType<string>(warning.Arguments[1]);
        Assert.DoesNotContain(weightsFile, message, StringComparison.Ordinal);
        Assert.DoesNotContain(_dataPath, message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetOrCreateTrainableEnsembleForUser_EmptyUserId_ReturnsGlobal()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        // The empty user owns no model: training callers get the shared global
        // ensemble instead of materializing a per-user instance for Guid.Empty.
        Assert.Same(global, registry.GetOrCreateTrainableEnsembleForUser(Guid.Empty));
    }

    [Fact]
    public void EvictionStopsTheCachedPublisherBeforeDeletingAnyModelFile()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        TrainOperatingGlobal(global);
        var file = new Mock<IFile>();
        file.Setup(f => f.Exists(It.IsAny<string>())).Returns((string path) => File.Exists(path));
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);
        fileSystem.SetupGet(fs => fs.Directory).Returns(new FileSystem().Directory);
        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);
        var id = Guid.NewGuid();
        var personal = registry.GetOrCreateTrainableEnsembleForUser(id);
        Assert.True(personal.TrainValidated(StableExamples(300, 871), StableExamples(100, 872), false, TestContext.Current.CancellationToken));
        var fittingAfterEvictionStarted = false;
        var deletions = 0;
        file.Setup(f => f.Delete(It.IsAny<string>())).Callback((string path) =>
        {
            fittingAfterEvictionStarted |= personal.TrainValidated(StableExamples(300, 873), StableExamples(100, 874), false, TestContext.Current.CancellationToken);
            File.Delete(path);
            deletions++;
        });

        Assert.True(registry.EvictPerUserModel(id));
        Assert.True(deletions > 0);
        Assert.False(fittingAfterEvictionStarted);
        Assert.False(File.Exists(Path.Join(_dataPath, $"ensemble_state_{id:N}.json.accepted-model.json")));
        var retirement = JsonSerializer.Deserialize<ModelTrainingAssessment>(File.ReadAllText(Path.Join(_dataPath, $"ensemble_state_{id:N}.json.assessment.json")), AssessmentOptions)!;
        Assert.True(retirement.ModelRetired);
        Assert.Equal(0, retirement.AcceptedModelRevision);
    }

    [Fact]
    public void GetScoringStrategyForUser_EvictionRaceBetweenChecks_DiscardsStrayAndReturnsGlobal()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var userId = Guid.NewGuid();
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");

        // A concurrent eviction deletes the weights file between the read path's
        // presence check and its post-build re-check: present, then gone.
        var file = new Mock<IFile>();
        file.SetupSequence(f => f.Exists(weightsFile))
            .Returns(true)
            .Returns(false)
            .Returns(false)
            .Returns(false);
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);
        fileSystem.SetupGet(fs => fs.Directory).Returns(new FileSystem().Directory);

        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);

        var resolved = registry.GetScoringStrategyForUser(userId);

        Assert.Same(global, resolved);
        Assert.False(registry.HasPerUserModel(userId));
    }

    [Fact]
    public async Task StalePublicScorerCannotRemoveTheReplacementTrainingPreparationOwner()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        var weights = Path.Join(_dataPath, $"ml_weights_{id:N}.json");
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var factories = 0;
        var file = new Mock<IFile>();
        file.Setup(f => f.Exists(weights)).Returns(() =>
        {
            var check = Interlocked.Increment(ref checks);
            if (check == 1) return true;
            if (check != 2) return false;
            scanned.SetResult();
            releaseScan.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).GetAwaiter().GetResult();
            scanReturned.SetResult();
            return false;
        });
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);
        fileSystem.SetupGet(fs => fs.Directory).Returns(new FileSystem().Directory);
        using var registry = new PerUserEnsembleRegistry(global, neural, _dataPath, new(.3, .75, .15), _pluginLog.Object, fileSystem: fileSystem.Object)
        {
            BeforeModelPublication = () =>
            {
                if (Interlocked.Increment(ref factories) != 2) return;
                preparing.SetResult();
                releasePreparation.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).GetAwaiter().GetResult();
            }
        };
        var scoring = Task.Run(() => registry.GetScoringStrategyForUser(id), TestContext.Current.CancellationToken);
        Task<EnsembleScoringStrategy>? training = null;
        try
        {
            await scanned.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(registry.EvictPerUserModel(id));
            training = Task.Run(() => registry.GetOrCreateTrainableEnsembleForUser(id), TestContext.Current.CancellationToken);
            await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            releaseScan.SetResult();
            await scanReturned.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            releasePreparation.SetResult();
            var replacement = await training.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Same(global, await scoring.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(1, registry.ResidentModelCount);
            Assert.Same(replacement, registry.GetOrCreateTrainableEnsembleForUser(id));
            replacement.SetPinnedNeuralTrainingPrior(null);
            Assert.True(replacement.TrainValidated(StableExamples(300, 891), [], false, TestContext.Current.CancellationToken));
            Assert.NotNull(neural.CapturePredictionSnapshot());
        }
        finally
        {
            releaseScan.TrySetResult();
            releasePreparation.TrySetResult();
            await Task.WhenAll(scoring.ContinueWith(_ => { }, TaskScheduler.Default),
                (training ?? Task.FromResult(global)).ContinueWith(_ => { }, TaskScheduler.Default))
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void SupersededFactoryScorerDefersWithoutRemovingOrDisposingTheReplacement()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var id = Guid.NewGuid();
        var weights = Path.Join(_dataPath, $"ml_weights_{id:N}.json");
        var file = new Mock<IFile>();
        file.SetupSequence(f => f.Exists(weights)).Returns(true).Returns(false);
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);
        fileSystem.SetupGet(fs => fs.Directory).Returns(new FileSystem().Directory);
        PerUserEnsembleRegistry? registry = null;
        EnsembleScoringStrategy? replacement = null;
        var factories = 0;
        registry = new PerUserEnsembleRegistry(global, neural, _dataPath, new(.3, .75, .15), _pluginLog.Object, fileSystem: fileSystem.Object)
        {
            BeforeModelPublication = () =>
            {
                if (++factories != 1) return;
                Assert.True(registry!.EvictPerUserModel(id));
                replacement = registry.GetOrCreateTrainableEnsembleForUser(id);
            }
        };
        using (registry)
        {
            Assert.Same(global, registry.GetScoringStrategyForUser(id));
            Assert.Equal(2, factories);
            Assert.Equal(1, registry.ResidentModelCount);
            Assert.Same(replacement, registry.GetOrCreateTrainableEnsembleForUser(id));
            Assert.NotNull(replacement);
            replacement.SetPinnedNeuralTrainingPrior(null);
            Assert.True(replacement.TrainValidated(StableExamples(300, 892), [], false, TestContext.Current.CancellationToken));
            Assert.NotNull(neural.CapturePredictionSnapshot());
        }
    }

    [Fact]
    public void PruneOrphans_NoDataPath_ReturnsWithoutTouchingFileSystem()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = new PerUserEnsembleRegistry(
            global,
            neural,
            dataPath: null,
            new EnsembleBlendBounds(
                EnsembleScoringStrategy.DefaultAlphaMin,
                EnsembleScoringStrategy.DefaultAlphaMax,
                EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            _pluginLog.Object);

        // In-memory-only mode has no directory to sweep: must return quietly.
        var ex = Record.Exception(() => registry.PruneOrphans([Guid.NewGuid()]));

        Assert.Null(ex);
    }

    [Fact]
    public void PruneOrphans_EnumerateThrows_Swallowed()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);

        // Same swallow contract as the stale-model sweep: a broken enumeration
        // must not take down the caller.
        var directory = new Mock<IDirectory>();
        directory.Setup(d => d.Exists(_dataPath)).Returns(true);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ml_weights_*.json"))
            .Throws(new IOException("enumeration failed"));
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.Directory).Returns(directory.Object);
        fileSystem.SetupGet(fs => fs.File).Returns(new FileSystem().File);

        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);

        var ex = Record.Exception(() => registry.PruneOrphans([Guid.NewGuid()]));

        Assert.Null(ex);
    }

    [Fact]
    public void EvictStaleModels_MalformedStateFilename_LeftUntouchedAndNotCounted()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        // Counterpart to the malformed weights case for the state-file sweep: a
        // non-hex id fails the parse, so the file is skipped, not deleted.
        var malformed = Path.Join(_dataPath, "ensemble_state_notahexid.json");
        File.WriteAllText(malformed, "{}");

        var evicted = registry.EvictStaleModels(DateTime.UtcNow);

        Assert.Equal(0, evicted);
        Assert.True(File.Exists(malformed));
    }

    [Fact]
    public void EvictStaleModels_StateDeleteFails_SwallowedAndNotCounted()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var userId = Guid.NewGuid();
        var stateFile = Path.Join(_dataPath, $"ensemble_state_{userId:N}.json");
        var weightsFile = Path.Join(_dataPath, $"ml_weights_{userId:N}.json");

        // An orphaned state file (no companion weights) whose delete throws is
        // left in place and never counted, mirroring the weights-delete-fails case.
        var directory = new Mock<IDirectory>();
        directory.Setup(d => d.Exists(_dataPath)).Returns(true);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ml_weights_*.json")).Returns([]);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ensemble_state_*.json")).Returns([stateFile]);
        var file = new Mock<IFile>();
        file.Setup(f => f.Exists(weightsFile)).Returns(false);
        file.Setup(f => f.Delete(stateFile)).Throws(new UnauthorizedAccessException("locked"));
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.Directory).Returns(directory.Object);
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);

        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);

        var evicted = registry.EvictStaleModels(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(0, evicted);
        file.Verify(f => f.Delete(stateFile), Times.Once);
    }

    [Fact]
    public void PruneOrphans_DeleteThrows_SwallowedAndContinues()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var liveId = Guid.NewGuid();
        var orphanId = Guid.NewGuid();
        var orphanWeights = Path.Join(_dataPath, $"ml_weights_{orphanId:N}.json");

        // A locked orphan file must not abort the sweep: the failure is logged
        // and swallowed, and the live user's (absent) files are never touched.
        var directory = new Mock<IDirectory>();
        directory.Setup(d => d.Exists(_dataPath)).Returns(true);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ml_weights_*.json")).Returns([orphanWeights]);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ensemble_state_*.json")).Returns([]);
        var file = new Mock<IFile>();
        file.Setup(f => f.Delete(orphanWeights)).Throws(new IOException("locked"));
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.Directory).Returns(directory.Object);
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);

        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);

        var ex = Record.Exception(() => registry.PruneOrphans([liveId]));

        Assert.Null(ex);
        file.Verify(f => f.Delete(orphanWeights), Times.Once);
    }

    [Fact]
    public void GetScoringStrategyForUser_WeightsFilePresentAtBothChecks_ReturnsPerUserInstance()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var userId = Guid.NewGuid();

        // Train through one registry so the weights file exists, then resolve
        // through a FRESH registry (empty session cache): the read path finds the
        // file on both the presence check and the post-build re-check and returns
        // the per-user instance rather than the global one (production restart shape).
        using (var trainer = BuildRegistry(global, neural))
        {
            var perUser = trainer.GetOrCreateTrainableEnsembleForUser(userId);
            Assert.True(perUser.LearnedStrategy.Train(GenerateExamples(30)));
        }

        using var registry = BuildRegistry(global, neural);

        var resolved = registry.GetScoringStrategyForUser(userId);

        Assert.NotSame(global, resolved);
        Assert.True(registry.HasPerUserModel(userId));
    }

    [Fact]
    public void PruneOrphans_OrphanStateFile_IsPruned()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        var liveId = Guid.NewGuid();
        var orphanId = Guid.NewGuid();
        var orphanState = Path.Join(_dataPath, $"ensemble_state_{orphanId:N}.json");
        var orphanWeights = Path.Join(_dataPath, $"ml_weights_{orphanId:N}.json");

        // The second sweep loop covers state files too: an orphaned state file
        // (no companion weights) is deleted for a removed user.
        var directory = new Mock<IDirectory>();
        directory.Setup(d => d.Exists(_dataPath)).Returns(true);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ml_weights_*.json")).Returns([]);
        directory.Setup(d => d.EnumerateFiles(_dataPath, "ensemble_state_*.json")).Returns([orphanState]);
        var file = new Mock<IFile>();
        file.Setup(f => f.Exists(orphanWeights)).Returns(false);
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.Directory).Returns(directory.Object);
        fileSystem.SetupGet(fs => fs.File).Returns(file.Object);

        using var registry = BuildRegistryWithFileSystem(global, neural, fileSystem.Object);

        var ex = Record.Exception(() => registry.PruneOrphans([liveId]));

        Assert.Null(ex);
        file.Verify(f => f.Delete(orphanState), Times.Once);
    }

    private EnsembleScoringStrategy BuildGlobal(NeuralScoringStrategy neural) =>
        new(
            new LearnedScoringStrategy(Path.Join(_dataPath, "ml_weights.json")),
            new HeuristicScoringStrategy(genrePenaltyFloor: 1.0),
            neural,
            Path.Join(_dataPath, "ensemble_state.json"));

    private PerUserEnsembleRegistry BuildRegistry(EnsembleScoringStrategy global, NeuralScoringStrategy neural) =>
        new(
            global,
            neural,
            _dataPath,
            new EnsembleBlendBounds(
                EnsembleScoringStrategy.DefaultAlphaMin,
                EnsembleScoringStrategy.DefaultAlphaMax,
                EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            _pluginLog.Object);

    private PerUserEnsembleRegistry BuildRegistryWithFileSystem(
        EnsembleScoringStrategy global, NeuralScoringStrategy neural, IFileSystem fileSystem) =>
        new(
            global,
            neural,
            _dataPath,
            new EnsembleBlendBounds(
                EnsembleScoringStrategy.DefaultAlphaMin,
                EnsembleScoringStrategy.DefaultAlphaMax,
                EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            _pluginLog.Object,
            fileSystem: fileSystem);

    private static System.Collections.Generic.List<TrainingExample> GenerateExamples(int count)
    {
        var rng = new Random(7);
        var examples = new System.Collections.Generic.List<TrainingExample>(count);
        for (var i = 0; i < count; i++)
        {
            var genreSim = rng.NextDouble();
            examples.Add(new TrainingExample
            {
                HasStableObservationId = true,
                Features = new CandidateFeatures
                {
                    GenreSimilarity = genreSim,
                    CombinedCriticScore = rng.NextDouble(),
                    RecencyScore = rng.NextDouble()
                },
                Label = genreSim > 0.5 ? 1.0 : 0.0
            });
        }

        return examples;
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void GetEnsembleForUser_500Users_CompletesWithin1Second()
    {
        using var neural = new NeuralScoringStrategy();
        using var global = BuildGlobal(neural);
        using var registry = BuildRegistry(global, neural);

        var users = new List<Guid>(500);
        for (var i = 0; i < 500; i++)
        {
            users.Add(Guid.NewGuid());
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var u in users)
        {
            _ = registry.GetEnsembleForUser(u);
        }

        sw.Stop();

        if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
        {
            Assert.True(sw.ElapsedMilliseconds < 1000, "Registry took too long: " + sw.ElapsedMilliseconds + "ms");
        }
    }
}
