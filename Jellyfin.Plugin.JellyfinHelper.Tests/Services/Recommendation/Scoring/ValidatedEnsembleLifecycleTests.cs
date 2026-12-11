using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Real detached fits prove atomic promotion, restart, retained incumbents and immutable Neural borrowing.</summary>
public sealed class ValidatedEnsembleLifecycleTests : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "jfh-validated-lifecycle-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public ValidatedEnsembleLifecycleTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* temporary artifact cleanup */ }
        catch (UnauthorizedAccessException) { /* temporary artifact cleanup */ }
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(true, 0, 0, true)]
    [InlineData(true, 1, 1, true)]
    [InlineData(true, 0, 1, true)]
    [InlineData(true, 1, 0, true)]
    [InlineData(true, 1, 1, false)]
    [InlineData(false, 0, 0, true)]
    [InlineData(false, 1, 1, true)]
    [InlineData(false, 0, 1, true)]
    [InlineData(false, 1, 0, true)]
    [InlineData(false, 1, 1, false)]
    public void ServingSnapshotPinsEachActiveComponentsActualPreprocessingPolicyWithoutChangingScores(bool accepted, int learnedPolicy, int neuralPolicy, bool active)
    {
        var learnedParameters = new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters();
        learnedParameters.ModelInputPolicyVersion = learnedPolicy;
        learnedParameters.Weights = new double[CandidateFeatures.FeatureCount];
        learnedParameters.Bias = 0;
        learnedParameters.Weights[16] = .8;
        learnedParameters.ImputationMeans = new double[CandidateFeatures.FeatureCount];
        learnedParameters.ImputationMeans[16] = .7;
        var learned = LearnedScoringStrategy.FromAcceptedParameters(learnedParameters);
        using var seed = new NeuralScoringStrategy();
        var neuralParameters = seed.CaptureTrainingCheckpoint();
        neuralParameters.ModelInputPolicyVersion = neuralPolicy;
        neuralParameters.TrainingGeneration = 1;
        using var neural = NeuralScoringStrategy.FromParameters(neuralParameters)!;
        using var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(1), neural, blendBounds: new(0, .75, 1), ownsNeural: false);
        ConfigurePolicyServing(ensemble, learned, neural, accepted, active);

        var features = new CandidateFeatures { FeatureDerivationVersion = accepted ? 4 : 0, IsExternalCandidate = true, PopularityScore = .9, HasPopularityMetadata = true, GenreSimilarity = .6 };
        Assert.Equal(.8 * (learnedPolicy == 0 ? .9 : .7), learned.Score(features));
        var snapshot = ensemble.CaptureServingSnapshot();
        var score = ensemble.Score(features);
        Assert.Equal(score, snapshot.Strategy.Score(features));
        AssertCapturedPolicy(snapshot, features, accepted, active, learnedPolicy, neuralPolicy);
        learnedParameters.ModelInputPolicyVersion = 1 - learnedPolicy;
        neuralParameters.ModelInputPolicyVersion = 1 - neuralPolicy;
        ensemble.Reconfigure(0, 0, 1);
        ensemble.Dispose();
        Assert.Equal(score, snapshot.Strategy.Score(features));
        AssertCapturedPolicy(snapshot, features, accepted, active, learnedPolicy, neuralPolicy);
    }

    private static void ConfigurePolicyServing(EnsembleScoringStrategy ensemble, LearnedScoringStrategy learned, NeuralScoringStrategy neural, bool accepted, bool active)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        if (accepted)
        {
            var prediction = new AcceptedPrediction(ensemble.HeuristicStrategy, learned.CapturePredictionSnapshot(), neural.CapturePredictionSnapshot(4), new AdmissionMixture(.4, .2), .3, 4);
            typeof(EnsembleScoringStrategy).GetField("_acceptedPrediction", flags)!.SetValue(ensemble, prediction);
            if (!active) ensemble.Reconfigure(0, 0, 1);
        }
        else
        {
            typeof(EnsembleScoringStrategy).GetField("_alpha", flags)!.SetValue(ensemble, active ? .6 : 0);
            typeof(EnsembleScoringStrategy).GetField("_neuralBeta", flags)!.SetValue(ensemble, .25);
        }
    }

    private static int? ReadCapturedPolicy(object owner, string property)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var member = owner.GetType().GetProperty(property, flags);
        Assert.NotNull(member);
        return (int?)member.GetValue(owner);
    }

    private static void AssertCapturedPolicy(EnsembleScoringStrategy.ServingSnapshot snapshot, CandidateFeatures features, bool accepted, bool active, int learnedPolicy, int neuralPolicy)
    {
        var expectedDerivation = accepted ? 4 : 0;
        Assert.Equal(active ? (int?)learnedPolicy : null, ReadCapturedPolicy(snapshot, "LearnedModelInputPolicyVersion"));
        Assert.Equal(active ? (int?)neuralPolicy : null, ReadCapturedPolicy(snapshot, "NeuralModelInputPolicyVersion"));
        Assert.Equal(active ? (int?)expectedDerivation : null, snapshot.ModelFeatureDerivationVersion);
        Assert.Equal(active ? (int?)CandidateFeatures.FeatureCount : null, snapshot.InputFeatureCount);
        Assert.Equal(snapshot.ModelFeatureDerivationVersion, snapshot.LearnedFeatureDerivationVersion);
        Assert.Equal(snapshot.ModelFeatureDerivationVersion, snapshot.NeuralFeatureDerivationVersion);
        Assert.Equal(snapshot.InputFeatureCount, snapshot.LearnedInputFeatureCount);
        Assert.Equal(snapshot.InputFeatureCount, snapshot.NeuralInputFeatureCount);
        Assert.Equal(active, snapshot.LearnedParticipatesIn(features.FeatureDerivationVersion, 16));
        Assert.Equal(active, snapshot.NeuralParticipatesIn(features.FeatureDerivationVersion, 16));
        Assert.False(snapshot.LearnedParticipatesIn(accepted ? 0 : 4, 16));
        Assert.False(snapshot.NeuralParticipatesIn(accepted ? 0 : 4, 16));
        Assert.False(snapshot.LearnedParticipatesIn(features.FeatureDerivationVersion, -1));
        Assert.False(snapshot.NeuralParticipatesIn(features.FeatureDerivationVersion, CandidateFeatures.FeatureCount));
        Assert.Equal(ReadCapturedPolicy(snapshot, "LearnedModelInputPolicyVersion"), ReadCapturedPolicy(snapshot.Strategy, "LearnedModelInputPolicyVersion"));
        Assert.Equal(ReadCapturedPolicy(snapshot, "NeuralModelInputPolicyVersion"), ReadCapturedPolicy(snapshot.Strategy, "NeuralModelInputPolicyVersion"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ServingSnapshotReportsOnlyThePresentPositiveShareComponentsPolicy(bool neuralOnly)
    {
        var learned = new LearnedScoringStrategy();
        using var neural = new NeuralScoringStrategy();
        using var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(1), blendBounds: new(0, .75, 1));
        var parameters = neural.CaptureTrainingCheckpoint();
        parameters.ModelInputPolicyVersion = 1;
        var prediction = new AcceptedPrediction(ensemble.HeuristicStrategy, learned.CapturePredictionSnapshot(), neuralOnly ? new NeuralScoringStrategy.PredictionSnapshot(parameters, 4) : null,
            neuralOnly ? new AdmissionMixture(0, .2) : new AdmissionMixture(.4, 0), .3, 4);
        typeof(EnsembleScoringStrategy).GetField("_acceptedPrediction", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(ensemble, prediction);
        var snapshot = ensemble.CaptureServingSnapshot();
        Assert.Equal(neuralOnly ? null : (int?)0, snapshot.LearnedModelInputPolicyVersion);
        Assert.Equal(neuralOnly ? (int?)1 : null, snapshot.NeuralModelInputPolicyVersion);
        Assert.Equal(4, snapshot.ModelFeatureDerivationVersion);
        Assert.Equal(CandidateFeatures.FeatureCount, snapshot.InputFeatureCount);
        Assert.Equal(!neuralOnly, snapshot.LearnedParticipatesIn(4, 16));
        Assert.Equal(neuralOnly, snapshot.NeuralParticipatesIn(4, 16));
        var features = new CandidateFeatures { FeatureDerivationVersion = 4, GenreSimilarity = .6 };
        Assert.Equal(ensemble.Score(features), snapshot.Strategy.Score(features));
        features.FeatureDerivationVersion = 0;
        Assert.Equal(ensemble.Score(features), snapshot.Strategy.Score(features));
        Assert.Equal(new HeuristicScoringStrategy(1).Score(features), snapshot.Strategy.Score(features));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void ServingSnapshotExcludesMismatchedNeuralPriorFromCapturedFeatureParticipation(int neuralDerivation)
    {
        var learned = new LearnedScoringStrategy();
        using var neural = new NeuralScoringStrategy();
        using var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(1), blendBounds: new(0, .75, 1));
        var parameters = neural.CaptureTrainingCheckpoint();
        parameters.ModelInputPolicyVersion = 1;
        var prediction = new AcceptedPrediction(ensemble.HeuristicStrategy, learned.CapturePredictionSnapshot(), new NeuralScoringStrategy.PredictionSnapshot(parameters, neuralDerivation), new AdmissionMixture(.4, .2), .3, 4);
        typeof(EnsembleScoringStrategy).GetField("_acceptedPrediction", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(ensemble, prediction);
        var snapshot = ensemble.CaptureServingSnapshot();
        var scorer = Assert.IsType<EnsembleScoringStrategy.ServingScorer>(snapshot.Strategy);
        Assert.Equal(4, snapshot.ModelFeatureDerivationVersion);
        Assert.Equal(4, scorer.ModelFeatureDerivationVersion);
        Assert.Equal(0, snapshot.LearnedModelInputPolicyVersion);
        Assert.Equal(neuralDerivation == 4 ? (int?)1 : null, snapshot.NeuralModelInputPolicyVersion);
        Assert.Equal(neuralDerivation == 4 ? (int?)4 : null, snapshot.NeuralFeatureDerivationVersion);
        Assert.Equal(neuralDerivation == 4 ? (int?)CandidateFeatures.FeatureCount : null, snapshot.NeuralInputFeatureCount);
        Assert.True(snapshot.LearnedParticipatesIn(4, 16));
        Assert.Equal(neuralDerivation == 4, snapshot.NeuralParticipatesIn(4, 16));
        Assert.False(scorer.LearnedParticipatesIn(0, 16));
        Assert.False(scorer.NeuralParticipatesIn(0, 16));
        var features = new CandidateFeatures { FeatureDerivationVersion = 4, GenreSimilarity = .6 };
        var score = ensemble.Score(features);
        Assert.Equal(score, snapshot.Strategy.Score(features));
        ensemble.Reconfigure(0, 0, 1);
        ensemble.Dispose();
        Assert.Equal(score, snapshot.Strategy.Score(features));
        Assert.Equal(neuralDerivation == 4, snapshot.NeuralParticipatesIn(4, 16));
    }

    [Fact]
    public void HeuristicOnlyServingSnapshotCannotClaimAnyModelFeatureParticipation()
    {
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), blendBounds: new(0, .75, 1));
        var snapshot = ensemble.CaptureServingSnapshot();
        Assert.Null(snapshot.ModelFeatureDerivationVersion);
        Assert.Null(snapshot.InputFeatureCount);
        Assert.Null(snapshot.LearnedFeatureDerivationVersion);
        Assert.Null(snapshot.NeuralFeatureDerivationVersion);
        Assert.Null(snapshot.LearnedInputFeatureCount);
        Assert.Null(snapshot.NeuralInputFeatureCount);
        Assert.False(snapshot.LearnedParticipatesIn(4, 16));
        Assert.False(snapshot.NeuralParticipatesIn(0, 16));
    }

    [Fact]
    public void NonlinearCandidatePromotesCompleteVersionAndRestartsWithTheSameScores()
    {
        using var ensemble = Create("global");
        Assert.True(ensemble.TrainValidated(Examples(600, 11), Examples(400, 12), true, TestContext.Current.CancellationToken));
        Assert.True(ensemble.LastAdmission!.Accepted);
        var diagnostics = ensemble.GetDiagnosticsSnapshot();
        Assert.True(diagnostics.NeuralShare > 0);
        Assert.InRange(diagnostics.EffectiveAlpha, 0, .75);
        Assert.InRange(diagnostics.NeuralShare, 0, .3);
        Assert.False(diagnostics.AllowsExploration);
        var features = Examples(24, 13).Select(row => row.Features).ToArray();
        var before = features.Select(ensemble.Score).ToArray();
        using var restarted = Create("global");
        Assert.Equal(before, features.Select(restarted.Score).ToArray());
        Assert.Equal(diagnostics.EffectiveAlpha, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(diagnostics.NeuralShare, restarted.GetDiagnosticsSnapshot().NeuralShare);
        Assert.False(File.Exists(Path.Join(_directory, "global-ml.json")));
        Assert.False(File.Exists(Path.Join(_directory, "global-state.json")));
    }

    [Fact]
    public void RejectedOrUninformativeRefreshLeavesIncumbentPredictionsAndCheckpointBitIdentical()
    {
        using var ensemble = Create("retention");
        Assert.True(ensemble.TrainValidated(Examples(600, 21), Examples(400, 22), true, TestContext.Current.CancellationToken));
        Assert.True(ensemble.LastAdmission!.Accepted);
        var path = AcceptedModelStore.GetBundlePath(Path.Join(_directory, "retention-state.json"))!;
        var beforeFile = File.ReadAllBytes(path);
        var probes = Examples(24, 23).Select(row => row.Features).ToArray();
        var before = probes.Select(ensemble.Score).ToArray();
        var badFit = Examples(600, 24);
        foreach (var row in badFit) row.Label = .85 - row.Label;
        Assert.True(ensemble.TrainValidated(badFit, Examples(400, 25), true, TestContext.Current.CancellationToken));
        Assert.False(ensemble.LastAdmission.Accepted);
        Assert.Equal(before, probes.Select(ensemble.Score).ToArray());
        Assert.Equal(beforeFile, File.ReadAllBytes(path));

        var homogeneous = Examples(400, 26);
        foreach (var row in homogeneous) row.Label = .85;
        Assert.True(ensemble.TrainValidated(Examples(600, 27), homogeneous, true, TestContext.Current.CancellationToken));
        Assert.False(ensemble.LastAdmission.Accepted);
        Assert.Equal(before, probes.Select(ensemble.Score).ToArray());
        Assert.Equal(beforeFile, File.ReadAllBytes(path));
    }

    [Fact]
    public void UnchangedAcceptanceTitlesCannotPromoteAnotherTrainingGeneration()
    {
        using var ensemble = Create("replay");
        var fit = Examples(600, 31);
        var holdout = Examples(400, 32);
        Assert.True(ensemble.TrainValidated(fit, holdout, true, TestContext.Current.CancellationToken));
        Assert.True(ensemble.LastAdmission!.Accepted);
        var path = AcceptedModelStore.GetBundlePath(Path.Join(_directory, "replay-state.json"))!;
        var before = File.ReadAllBytes(path);
        Assert.False(ensemble.TrainValidated(fit, holdout, true, TestContext.Current.CancellationToken));
        Assert.False(ensemble.LastAdmission.Accepted);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void PositiveOnlyInitialFitMayServeProvisionallyWithoutClaimingVerifiedRankingAndRestartsCoherently()
    {
        using var ensemble = Create("rejected-restart");
        var holdout = Examples(80, 141);
        foreach (var row in holdout) row.Label = .85;
        Assert.True(ensemble.TrainValidated(Examples(200, 142), holdout, false, TestContext.Current.CancellationToken));
        Assert.False(ensemble.LastAdmission!.Accepted);
        var probes = Examples(24, 143).Select(row => row.Features).ToArray();
        var before = probes.Select(ensemble.Score).ToArray();
        Assert.InRange(ensemble.GetDiagnosticsSnapshot().EffectiveAlpha, .3, .75);
        var bundle = new AcceptedModelStore(Path.Join(_directory, "rejected-restart-state.json")).Read()!;
        Assert.True(bundle.IsProvisional);
        Assert.Null(bundle.Utility);
        using var restarted = Create("rejected-restart");
        Assert.Equal(before, probes.Select(restarted.Score).ToArray());
        Assert.Equal(ensemble.GetDiagnosticsSnapshot().EffectiveAlpha, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.False(restarted.GetDiagnosticsSnapshot().AllowsExploration);
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
    }

    [Fact]
    public void InsufficientFittingStillPersistsValidatedModeWithoutInventingRankingMetrics()
    {
        using var ensemble = Create("insufficient-fit");
        Assert.False(ensemble.TrainValidated(Examples(2, 201), [], false, TestContext.Current.CancellationToken));
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        using var restarted = Create("insufficient-fit");
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(EnsembleScoringStrategy.MetricsTrend.InsufficientData, restarted.LastTrend);
        Assert.Equal(0, restarted.MetricsHistoryCount);
        Assert.False(restarted.GetDiagnosticsSnapshot().AllowsExploration);
    }

    [Fact]
    public void HomogeneousAssessmentsRemainUnknownAcrossRestartInsteadOfFabricatingAWarmedTrend()
    {
        using var ensemble = Create("unknown-trend");
        var holdout = Examples(100, 211);
        foreach (var row in holdout) row.Label = .85;
        for (var iteration = 0; iteration < EnsembleScoringStrategy.TrendMinSnapshots; iteration++)
        {
            Assert.True(ensemble.TrainValidated(Examples(40, 212 + iteration), holdout, false, TestContext.Current.CancellationToken));
        }

        using var restarted = Create("unknown-trend");
        Assert.Equal(ensemble.MetricsHistoryCount, restarted.MetricsHistoryCount);
        Assert.Equal(EnsembleScoringStrategy.MetricsTrend.InsufficientData, restarted.LastTrend);
        Assert.Null(restarted.LastAdmission!.Utility.CandidateNdcgAtK);
        Assert.InRange(restarted.GetDiagnosticsSnapshot().EffectiveAlpha, .3, .75);
    }

    [Fact]
    public void LargeInitialAcceptanceBlockCanPromoteAndStillRejectReplayAfterRestart()
    {
        using var ensemble = Create("large-evidence");
        var fit = Examples(600, 151);
        var holdout = Examples(2600, 152);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.True(ensemble.LastAdmission!.Accepted);
        Assert.True(ensemble.GetDiagnosticsSnapshot().ModelRevision > 0);
        using var restarted = Create("large-evidence");
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.False(restarted.LastAdmission!.Accepted);
        Assert.Equal(1, restarted.GetDiagnosticsSnapshot().ModelRevision);
    }

    [Fact]
    public void ValidatedTrainingTrendsUseTheEvaluatedMixtureInsteadOfUntouchedLegacyMetrics()
    {
        using var ensemble = Create("mixture-trend");
        for (var index = 0; index < EnsembleScoringStrategy.TrendMinSnapshots; index++)
        {
            var fit = Examples(200, 160 + index * 2);
            var holdout = Examples(100, 161 + index * 2);
            foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
            Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.NotNull(ensemble.LastAdmission!.Utility.CandidateNdcg);
        }

        Assert.NotEqual(EnsembleScoringStrategy.MetricsTrend.InsufficientData, ensemble.LastTrend);
        using var restarted = Create("mixture-trend");
        Assert.Equal(ensemble.LastTrend, restarted.LastTrend);
        Assert.Equal(ensemble.MetricsHistoryCount, restarted.MetricsHistoryCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    public void MissingOrCorruptRequiredLedgerBlocksAdmissionWithoutChangingAcceptedScores(string damage)
    {
        using var ensemble = Create("ledger-guard");
        var fit = Examples(600, 171);
        var holdout = Examples(100, 172);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.True(ensemble.LastAdmission!.Accepted);
        var probes = Examples(24, 173).Select(row => row.Features).ToArray();
        var scores = probes.Select(ensemble.Score).ToArray();
        var ledgerPath = AcceptedModelStore.GetLedgerPath(Path.Join(_directory, "ledger-guard-state.json"))!;
        if (damage == "missing") File.Delete(ledgerPath);
        else File.WriteAllText(ledgerPath, "broken-ledger");
        using var restarted = Create("ledger-guard");
        Assert.Equal(scores, probes.Select(restarted.Score).ToArray());
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("AcceptanceLedgerUnavailable", restarted.LastAdmission!.Reason);
        Assert.Equal(scores, probes.Select(restarted.Score).ToArray());
        Assert.Equal(1, restarted.GetDiagnosticsSnapshot().ModelRevision);
    }

    [Fact]
    public void FreshPromotionPastTheOldLifetimeLimitPreservesAllPreviouslySpentTitles()
    {
        var statePath = Path.Join(_directory, "past-limit-state.json");
        var previous = LinearBundle(inverted: true, revision: 1, DateTime.UtcNow.AddHours(-1));
        previous.AcceptanceObservationIds = Enumerable.Range(1, 1000).Select(value => new Guid(value, 12, 0, new byte[8])).ToArray();
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(previous));
        using var ensemble = Create("past-limit");
        var fit = Examples(600, 181);
        var holdout = Examples(200, 182);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.True(ensemble.LastAdmission!.Accepted);
        Assert.Equal(2, store.Read()!.Revision);
        Assert.True(store.ReadSpentAcceptanceIds(store.Read()).Count > 1000);
        Assert.True(previous.AcceptanceObservationIds.All(store.ReadSpentAcceptanceIds(store.Read()).Contains));
        Assert.True(store.Read()!.AcceptanceObservationIds.Length < 1000);
    }

    [Fact]
    public void FreshWithdrawalPastTheOldLifetimeLimitPersistsAndRestartsHeuristicOnly()
    {
        var statePath = Path.Join(_directory, "withdraw-limit-state.json");
        var previous = LinearBundle(inverted: true, revision: 1, DateTime.UtcNow.AddHours(-1));
        previous.AcceptanceObservationIds = Enumerable.Range(1, 1000).Select(value => new Guid(value, 12, 0, new byte[8])).ToArray();
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(previous));
        using var ensemble = Create("withdraw-limit");
        var fit = Examples(600, 191);
        var holdout = Examples(200, 192);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("IncumbentWithdrawnOnNewEvidence", ensemble.LastAdmission!.Reason);
        Assert.True(store.Read()!.Retired);
        Assert.True(store.ReadSpentAcceptanceIds(store.Read()).Count > 1000);
        using var restarted = Create("withdraw-limit");
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
    }

    [Fact]
    public void HistoricalNeuralCannotRegainInfluenceUsingItsOldIncrementalEvidence()
    {
        var statePath = Path.Join(_directory, "historical-neural-state.json");
        var store = new AcceptedModelStore(statePath);
        var older = LinearBundle(inverted: false, revision: 1, DateTime.UtcNow.AddHours(-2));
        using var neural = new NeuralScoringStrategy();
        older.Neural = neural.CapturePredictionSnapshot()!.ExportParameters();
        older.Mixture = new AdmissionMixture(.5, .1);
        older.NeuralCap = .3;
        older.State.NeuralBeta = older.Mixture.Beta;
        older.Utility = older.Utility! with { LowerNeuralImprovement = .01 };
        Assert.True(store.Commit(older));
        Assert.True(store.Commit(LinearBundle(inverted: true, revision: 2, DateTime.UtcNow.AddHours(-1))));
        using var ensemble = Create("historical-neural");
        var fit = Examples(600, 221);
        var holdout = Examples(200, 222);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.NotEqual("HistoricalModelRestoredOnNewEvidence", ensemble.LastAdmission!.Reason);
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().NeuralShare);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UsefulHistoricalNeuralRestoresItsExactParametersOnlyWithFreshIncrementalEvidence(bool retiredAfterFitting)
    {
        var statePath = Path.Join(_directory, "useful-neural-history-state.json");
        var store = new AcceptedModelStore(statePath);
        using (var trained = Create("useful-neural-history"))
        {
            Assert.True(trained.TrainValidated(Examples(600, 241), Examples(400, 242), true, TestContext.Current.CancellationToken));
            Assert.True(trained.GetDiagnosticsSnapshot().NeuralShare > 0);
        }

        var older = store.Read()!;
        Assert.True(store.Commit(LinearBundle(inverted: true, revision: 2, DateTime.UtcNow.AddSeconds(1))));
        if (retiredAfterFitting)
        {
            var assessmentPath = statePath + ".assessment.json";
            var assessment = EnsembleScoringStrategy.ReadAssessment(assessmentPath, false)!;
            assessment.ModelRetired = true;
            assessment.RetiredAtUtc = older.TrainedAtUtc.AddTicks(1);
            assessment.AcceptedModelRevision = 0;
            File.WriteAllText(assessmentPath, System.Text.Json.JsonSerializer.Serialize(assessment));
        }

        using var ensemble = Create("useful-neural-history");
        Assert.True(ensemble.TrainValidated(Examples(600, 243), Examples(400, 244), false, TestContext.Current.CancellationToken));
        Assert.Equal("HistoricalModelRestoredOnNewEvidence", ensemble.LastAdmission!.Reason);
        var restored = store.Read()!;
        Assert.True(restored.Utility!.LowerNeuralImprovement > 0);
        Assert.Equal(older.Neural!.WeightsIH, restored.Neural!.WeightsIH);
        Assert.Equal(older.TrainedAtUtc, restored.TrainedAtUtc);
        Assert.True(restored.PublishedAtUtc > older.TrainedAtUtc);
        Assert.True(ensemble.GetDiagnosticsSnapshot().NeuralShare > 0);
        using var restarted = Create("useful-neural-history");
        Assert.Equal(restored.Revision, restarted.GetDiagnosticsSnapshot().ModelRevision);
        Assert.True(restarted.GetDiagnosticsSnapshot().NeuralShare > 0);
    }

    [Fact]
    public void RejectedHistoricalCandidateCannotPreventWithdrawalOfAHarmfulIncumbent()
    {
        var statePath = Path.Join(_directory, "historical-rejected-state.json");
        var store = new AcceptedModelStore(statePath);
        var older = LinearBundle(inverted: false, revision: 1, DateTime.UtcNow.AddHours(-2));
        older.Learned.Weights[(int)FeatureIndex.CombinedCriticScore] = 0;
        older.Learned.Weights[(int)FeatureIndex.RecencyScore] = 1;
        Assert.True(store.Commit(older));
        Assert.True(store.Commit(LinearBundle(inverted: true, revision: 2, DateTime.UtcNow.AddHours(-1))));
        using var ensemble = Create("historical-rejected");
        var fit = Examples(600, 231);
        var holdout = Examples(200, 232);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        foreach (var row in holdout)
        {
            row.Features.CombinedCriticScore = row.Label;
            var calibration = (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0;
            row.Features.RecencyScore = calibration ? row.Label : .85 - row.Label;
        }

        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("IncumbentWithdrawnOnNewEvidence", ensemble.LastAdmission!.Reason);
        Assert.True(store.Read()!.Retired);
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOrdinaryArchiveCannotVetoAcceptedChoicesUsingAnUnrelatedAcceptanceUser(bool unrelatedMixedUser)
    {
        var scope = "choice-compatible-history";
        var store = new AcceptedModelStore(Path.Join(_directory, scope + "-state.json"));
        var old = LinearBundle(inverted: false, revision: 1, DateTime.UtcNow.AddHours(-2));
        old.Learned.Weights[(int)FeatureIndex.CombinedCriticScore] = 0;
        old.Learned.Weights[(int)FeatureIndex.RecencyScore] = 1;
        Assert.True(store.Commit(old));
        var incumbent = LinearBundle(inverted: true, revision: 2, DateTime.UtcNow.AddHours(-1));
        incumbent.Learned.Weights[(int)FeatureIndex.CombinedCriticScore] = 0;
        incumbent.Learned.Weights[(int)FeatureIndex.RecencyScore] = -1;
        Assert.True(store.Commit(incumbent));
        var user = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var fit = Enumerable.Range(0, 160).Select(index => new TrainingExample
        {
            UserId = user, ObservationId = Guid.NewGuid(), HasStableObservationId = true,
            IsObserved = index % 2 == 0, IsContrastSample = index % 2 != 0, Features = ArchiveChoiceFeatures(index % 2 == 0),
            GeneratedAtUtc = now.AddDays(-3), Label = index % 2 == 0 ? .85 : .05, SampleWeight = index % 2 == 0 ? 1 : .25
        }).ToArray();
        var cal = Enumerable.Range(0, 24).Select(_ => ArchivedHeldChoice(user, now, false, true)).ToArray();
        var acceptance = Enumerable.Range(0, 24).Select(_ => ArchivedHeldChoice(user, now, true, true)).ToList();
        if (unrelatedMixedUser)
        {
            var unrelated = Guid.NewGuid();
            for (var index = 0; index < 48; index++)
            {
                var row = ArchivedHeldChoice(user, now, true, index % 2 == 0);
                row.UserId = unrelated;
                row.Choice = null;
                acceptance.Add(row);
            }
        }

        Assert.False(EnsembleAdmissionEvaluator.HasOrdinaryRankingSupport(cal, now));
        Assert.Equal(unrelatedMixedUser, EnsembleAdmissionEvaluator.HasOrdinaryRankingSupport(acceptance, now));
        Assert.NotEmpty(store.ReadHistory());
        using var ensemble = Create(scope);
        Assert.True(ensemble.TrainValidated(fit, cal.Concat(acceptance).ToArray(), false, TestContext.Current.CancellationToken));
        Assert.True(ensemble.LastAdmission!.Accepted);
        Assert.Equal("AcceptedChoiceRanking", ensemble.LastAdmission.Reason);
        Assert.Equal("ChoiceRanking", ensemble.GetDiagnosticsSnapshot().ValidationLevel);
    }

    [Fact]
    public void ExplanationCapturePinsOnePredictionAndBoundsAcrossAConcurrentPublication()
    {
        var statePath = Path.Join(_directory, "explanation-version-state.json");
        var first = LinearBundle(inverted: false, revision: 1, DateTime.UtcNow.AddHours(-1));
        Assert.True(new AcceptedModelStore(statePath).Commit(first));
        using var ensemble = Create("explanation-version");
        var features = new CandidateFeatures { GenreSimilarity = .2, CombinedCriticScore = .85, RecencyScore = .8 };
        var captured = Assert.IsType<Func<CandidateFeatures, double>>(ensemble.CaptureAcceptedExplanationScore());
        var before = ScoringHelper.BuildMarginalExplanation(features, captured, ensemble.Name);
        ensemble.Reconfigure(0, .2, .7);
        var next = LinearBundle(inverted: true, revision: 2, DateTime.UtcNow);
        var prediction = new AcceptedPrediction(ensemble.HeuristicStrategy, new LearnedScoringStrategy.PredictionSnapshot(next.Learned), null, next.Mixture, next.NeuralCap);
        typeof(EnsembleScoringStrategy).GetField("_acceptedPrediction", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(ensemble, prediction);
        var after = ScoringHelper.BuildMarginalExplanation(features, captured, ensemble.Name);
        Assert.Equal(before.FinalScore, after.FinalScore);
        Assert.Equal(before.GenreContribution, after.GenreContribution);
        Assert.Equal(before.RatingContribution, after.RatingContribution);
        Assert.Equal(before.RecencyContribution, after.RecencyContribution);
        Assert.Equal(before.DominantSignal, after.DominantSignal);
        Assert.NotEqual(before.FinalScore, ensemble.ScoreWithExplanation(features).FinalScore);
        Assert.Equal(ensemble.ScoreWithExplanation(features).FinalScore, ensemble.ScoreWithExplanationAndOffset(features, .1).FinalScore);
    }

    [Fact]
    public void HarmfulUnverifiedV6ModelIsPersistentlySuppressedWithoutFabricatingAnAcceptedBundleOrDeletingWeights()
    {
        var statePath = Path.Join(_directory, "legacy-withdraw-state.json");
        var weightsPath = Path.Join(_directory, "legacy-withdraw-ml.json");
        var legacy = LinearBundle(inverted: true, revision: 1, DateTime.UtcNow.AddHours(-1));
        File.WriteAllText(weightsPath, System.Text.Json.JsonSerializer.Serialize(legacy.Learned));
        File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(legacy.State));
        var beforeWeights = File.ReadAllBytes(weightsPath);
        var beforeState = File.ReadAllBytes(statePath);
        using var ensemble = Create("legacy-withdraw");
        var fit = Examples(600, 251);
        var holdout = Examples(200, 252);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("LegacyModelWithdrawnOnNewEvidence", ensemble.LastAdmission!.Reason);
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
        Assert.Equal(beforeWeights, File.ReadAllBytes(weightsPath));
        Assert.Equal(beforeState, File.ReadAllBytes(statePath));
        using var restarted = Create("legacy-withdraw");
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
        var goodFit = Examples(600, 253);
        var fresh = Examples(200, 254);
        foreach (var row in goodFit.Concat(fresh)) row.Features.CombinedCriticScore = row.Label;
        Assert.True(restarted.TrainValidated(goodFit, fresh, false, TestContext.Current.CancellationToken));
        Assert.True(restarted.LastAdmission!.Accepted);
        Assert.True(restarted.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
        using var promotedRestart = Create("legacy-withdraw");
        Assert.Equal(restarted.GetDiagnosticsSnapshot().EffectiveAlpha, promotedRestart.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("malformed", false)]
    [InlineData("invalid-parameters", true)]
    public void LostAcceptedBundleAfterLegacyReplacementCannotReactivateWithdrawnWeights(string damage, bool removeLegacyState)
    {
        var scope = "lost-promoted-" + damage + "-" + removeLegacyState;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var weightsPath = Path.Join(_directory, scope + "-ml.json");
        var legacy = LinearBundle(inverted: true, revision: 1, DateTime.UtcNow);
        File.WriteAllText(weightsPath, System.Text.Json.JsonSerializer.Serialize(legacy.Learned));
        File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(legacy.State));
        var originalWeights = File.ReadAllBytes(weightsPath);
        using (var ensemble = Create(scope))
        {
            var badFit = Examples(600, 301);
            var holdout = Examples(200, 302);
            foreach (var row in badFit)
            {
                row.Features.CombinedCriticScore = row.Label;
                row.Label = .85 - row.Label;
            }

            foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
            Assert.True(ensemble.TrainValidated(badFit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
            var goodFit = Examples(600, 303);
            var fresh = Examples(200, 304);
            foreach (var row in goodFit.Concat(fresh)) row.Features.CombinedCriticScore = row.Label;
            Assert.True(ensemble.TrainValidated(goodFit, fresh, false, TestContext.Current.CancellationToken));
            Assert.True(ensemble.LastAdmission!.Accepted);
        }

        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        if (damage == "missing")
        {
            File.Delete(bundlePath);
        }
        else if (damage == "malformed")
        {
            File.WriteAllText(bundlePath, "{broken}");
        }
        else
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(bundlePath))!;
            node["Learned"]!["Weights"] = new System.Text.Json.Nodes.JsonArray(1);
            File.WriteAllText(bundlePath, node.ToJsonString());
        }

        if (removeLegacyState) File.Delete(statePath);
        using var restarted = Create(scope);
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        var heuristic = new HeuristicScoringStrategy(genrePenaltyFloor: 1);
        var probes = Examples(24, 305).Select(row => row.Features).ToArray();
        Assert.Equal(probes.Select(heuristic.Score), probes.Select(restarted.Score));
        Assert.False(restarted.GetDiagnosticsSnapshot().AllowsExploration);
        Assert.Equal(originalWeights, File.ReadAllBytes(weightsPath));
    }

    [Theory]
    [InlineData("ledger")]
    [InlineData("assessment")]
    public void FailedLegacySuppressionCommitCannotPublishSuppressionOrModifyV6Weights(string blocked)
    {
        var statePath = Path.Join(_directory, "legacy-write-failure-state.json");
        var weightsPath = Path.Join(_directory, "legacy-write-failure-ml.json");
        var legacy = LinearBundle(inverted: true, revision: 1, DateTime.UtcNow);
        File.WriteAllText(weightsPath, System.Text.Json.JsonSerializer.Serialize(legacy.Learned));
        File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(legacy.State));
        using var ensemble = Create("legacy-write-failure");
        var probes = Examples(24, 261).Select(row => row.Features).ToArray();
        var before = probes.Select(ensemble.Score).ToArray();
        var weights = File.ReadAllBytes(weightsPath);
        Directory.CreateDirectory(blocked == "ledger" ? AcceptedModelStore.GetLedgerPath(statePath)! : statePath + ".assessment.json");
        var fit = Examples(600, 262);
        var holdout = Examples(200, 263);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
        Assert.Equal(before, probes.Select(ensemble.Score));
        Assert.Equal(weights, File.ReadAllBytes(weightsPath));
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("invalid-proof")]
    public void DamagedLegacySuppressionMetadataCannotReactivateTheOldModel(string damage)
    {
        var statePath = Path.Join(_directory, "legacy-damaged-state.json");
        var weightsPath = Path.Join(_directory, "legacy-damaged-ml.json");
        var legacy = LinearBundle(inverted: true, revision: 1, DateTime.UtcNow);
        File.WriteAllText(weightsPath, System.Text.Json.JsonSerializer.Serialize(legacy.Learned));
        File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(legacy.State));
        using (var ensemble = Create("legacy-damaged"))
        {
            var fit = Examples(600, 271);
            var holdout = Examples(200, 272);
            foreach (var row in fit)
            {
                row.Features.CombinedCriticScore = row.Label;
                row.Label = .85 - row.Label;
            }

            foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
            Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        }

        var path = statePath + ".assessment.json";
        if (damage == "missing")
        {
            File.Delete(path);
        }
        else if (damage == "corrupt")
        {
            File.WriteAllText(path, "{broken}");
        }
        else
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            node["LegacyWithdrawalUtility"] = null;
            File.WriteAllText(path, node.ToJsonString());
        }

        using var restarted = Create("legacy-damaged");
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.True(File.Exists(weightsPath));
        Assert.False(restarted.GetDiagnosticsSnapshot().AllowsExploration);
    }

    [Theory]
    [InlineData(false, "minimum")]
    [InlineData(false, "maximum")]
    [InlineData(false, "floor")]
    [InlineData(true, "minimum")]
    [InlineData(true, "maximum")]
    [InlineData(true, "floor")]
    public void ConfigurationChangeCannotCommitWithdrawalUnderStaleEvidence(bool legacyModel, string changed)
    {
        var scope = "configuration-" + legacyModel + "-" + changed;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var original = LinearBundle(inverted: true, revision: 1, DateTime.UtcNow);
        if (legacyModel)
        {
            File.WriteAllText(Path.Join(_directory, scope + "-ml.json"), System.Text.Json.JsonSerializer.Serialize(original.Learned));
            File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(original.State));
        }
        else
        {
            Assert.True(new AcceptedModelStore(statePath).Commit(original));
        }

        using var ensemble = Create(scope);
        Assert.False(ensemble.TrainValidated(Examples(2, 281), [], false, TestContext.Current.CancellationToken));
        var configuration = ensemble.CaptureEvaluationConfiguration();
        var rows = Examples(200, 282);
        foreach (var row in rows) row.Features.CombinedCriticScore = row.Label;
        var evidence = EnsembleAdmissionEvaluator.EvaluateWithdrawal(rows, ensemble.HeuristicStrategy, ensemble, DateTime.UtcNow)!;
        Assert.NotNull(evidence);
        typeof(EnsembleScoringStrategy).GetField("_lastAdmission", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(ensemble, AdmissionDecision.Unknown("MeasuredBeforeConfigurationChange", 100, 100));
        if (changed == "minimum") ensemble.Reconfigure(.1, .75, 1);
        else if (changed == "maximum") ensemble.Reconfigure(0, .2, 1);
        else ensemble.Reconfigure(.3, .75, .2);
        var before = rows.Select(row => ensemble.Score(row.Features)).ToArray();
        var commit = typeof(EnsembleScoringStrategy).GetMethod("CommitWithdrawal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var incumbent = typeof(EnsembleScoringStrategy).GetField("_acceptedPrediction", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ensemble)!;
        commit.Invoke(ensemble, [incumbent, evidence, rows.Select(row => row.ObservationId).ToArray(), configuration, TestContext.Current.CancellationToken]);
        Assert.Equal(before, rows.Select(row => ensemble.Score(row.Features)));
        Assert.Equal("EvaluationConfigurationChanged", ensemble.LastAdmission!.Reason);
        if (!legacyModel) Assert.Equal(1, new AcceptedModelStore(statePath).Read()!.Revision);
    }

    [Fact]
    public void ChangedConfigurationCannotPromoteAChallengerOrSpendItsAcceptanceBlock()
    {
        using var ensemble = Create("stale-promotion");
        var fit = Examples(600, 311);
        var holdout = Examples(200, 312);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        ensemble.SetSharedPredictionProvider(() => { ensemble.Reconfigure(.1, .75, 1); return null; });
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("EvaluationConfigurationChanged", ensemble.LastAdmission!.Reason);
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().ModelRevision);
        Assert.Empty(ensemble.GetAcceptedObservationIds()!);
        ensemble.SetSharedPredictionProvider(() => null);
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.True(ensemble.LastAdmission.Accepted);
    }

    [Fact]
    public void InformativeRejectedRefreshSpendsItsAcceptanceAndCannotTryAnotherGenerationAgainstIt()
    {
        var statePath = Path.Join(_directory, "rejected-evidence-state.json");
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(LinearBundle(false, 1, DateTime.UtcNow)));
        using var ensemble = Create("rejected-evidence");
        var fit = Examples(600, 411);
        var holdout = Examples(200, 412);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("RejectedIndependentUtility", ensemble.LastAdmission!.Reason);
        Assert.NotNull(ensemble.LastAdmission.Utility.CandidateLoss);
        var used = ensemble.GetAcceptedObservationIds()!;
        Assert.True(used.Intersect(holdout.Select(row => row.ObservationId)).Any());
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        using var restarted = Create("rejected-evidence");
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Null(restarted.LastAdmission!.Utility.CandidateLoss);
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
    }

    [Fact]
    public void HomogeneousUnknownAssessmentDoesNotSpendUnusedAcceptance()
    {
        using var ensemble = Create("unknown-evidence-reservation");
        var fit = Examples(200, 421);
        var holdout = Examples(100, 422);
        foreach (var row in holdout) row.Label = .85;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("ProvisionalMaturityMix", ensemble.LastAdmission!.Reason);
        Assert.Empty(ensemble.GetAcceptedObservationIds()!);
    }

    [Fact]
    public void IndependentlyRejectedInitialCandidateCannotEnterProvisionallyByReplayingItsSpentAcceptance()
    {
        using var ensemble = Create("rejected-provisional-replay");
        var fit = Examples(200, 471);
        var holdout = Examples(400, 472);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        foreach (var row in holdout.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0)) row.Label = .85 - row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("RejectedIndependentUtility", ensemble.LastAdmission!.Reason);
        Assert.NotNull(ensemble.LastAdmission.Utility.CandidateLoss);
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        var assessmentPath = Path.Join(_directory, "rejected-provisional-replay-state.json.assessment.json");
        var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(assessmentPath))!.AsObject();
        Assert.NotEmpty(journal["ReservedOperatingInputDigests"]!.AsArray());
        // Simulate interruption before a decision was recorded: the durable reservation still prevents entry.
        journal["Decision"] = null;
        File.WriteAllText(assessmentPath, journal.ToJsonString());
        using var restarted = Create("rejected-provisional-replay");
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(Path.Join(_directory, "rejected-provisional-replay-state.json"))));
    }

    [Fact]
    public void ReservationJournalFailureDoesNotInspectUtilityOrPermitProvisionalEntryAfterRestart()
    {
        using var ensemble = Create("reservation-journal-failure");
        var fit = Examples(200, 491);
        var holdout = Examples(400, 492);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        var assessmentPath = Path.Join(_directory, "reservation-journal-failure-state.json.assessment.json");
        ensemble.SetSharedPredictionProvider(() =>
        {
            File.Delete(assessmentPath);
            Directory.CreateDirectory(assessmentPath);
            return null;
        });
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
        Assert.Null(ensemble.LastAdmission.Utility.CandidateLoss);
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.NotEmpty(ensemble.GetAcceptedObservationIds()!);
        using var restarted = Create("reservation-journal-failure");
        Assert.True(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(Path.Join(_directory, "reservation-journal-failure-state.json"))));
    }

    [Fact]
    public void FailedReservationJournalCannotAuthorizeTheSameIdsForAnotherEvaluator()
    {
        using var ensemble = Create("sticky-reservation");
        var path = Path.Join(_directory, "sticky-reservation-state.json.assessment.json");
        Directory.CreateDirectory(path);
        var ids = Examples(20, 622).Select(row => row.ObservationId).ToArray();
        var cycle = new HashSet<Guid>();
        var reserve = typeof(EnsembleScoringStrategy).GetMethod("ReserveAcceptanceEvidence", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        object[] args = [ids, ensemble.CaptureEvaluationConfiguration(), cycle, new string('A', 64)];
        Assert.Equal("CheckpointCommitFailed", reserve.Invoke(ensemble, args));
        Assert.Equal("CheckpointCommitFailed", reserve.Invoke(ensemble, args));
        Assert.True(new AcceptedModelStore(Path.Join(_directory, "sticky-reservation-state.json")).ReadSpentAcceptanceIds(null, true).IsSupersetOf(ids));
        Assert.Empty(cycle);
    }

    [Fact]
    public void FailedReservationJournalCannotWithdrawAnAcceptedIncumbentOrRestoreItsArchive()
    {
        const string scope = "failed-reservation-incumbent";
        var statePath = Path.Join(_directory, scope + "-state.json");
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(LinearBundle(false, 1, DateTime.UtcNow.AddHours(-2))));
        Assert.True(store.Commit(LinearBundle(true, 2, DateTime.UtcNow.AddHours(-1))));
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var before = File.ReadAllBytes(bundlePath);
        var archivePath = bundlePath + ".history.0.json";
        var archive = File.ReadAllBytes(archivePath);
        using var ensemble = Create(scope);
        var holdout = Examples(400, 954);
        var fitting = Examples(200, 953);
        foreach (var row in fitting.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        var assessmentPath = statePath + ".assessment.json";
        ensemble.SetSharedPredictionProvider(() =>
        {
            File.Delete(assessmentPath);
            Directory.CreateDirectory(assessmentPath);
            return null;
        });
        Assert.True(ensemble.TrainValidated(fitting, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
        Assert.Null(ensemble.LastAdmission.Utility.CandidateLoss);
        Assert.Equal(before, File.ReadAllBytes(bundlePath));
        Assert.Equal(archive, File.ReadAllBytes(archivePath));
        Assert.False(store.Read()!.Retired);
        Assert.NotEmpty(ensemble.GetAcceptedObservationIds()!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedReservationStaysSpentAndStickyForAnArchiveWithSixPositiveExternalTitles(bool failFirstAssessment)
    {
        const string scope = "external-archive-reservation";
        var statePath = Path.Join(_directory, scope + "-state.json");
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(LinearBundle(false, 1, DateTime.UtcNow.AddHours(-2))));
        Assert.True(store.Commit(LinearBundle(true, 2, DateTime.UtcNow.AddHours(-1))));
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var before = File.ReadAllBytes(bundlePath);
        var archivePath = bundlePath + ".history.0.json";
        var archive = File.ReadAllBytes(archivePath);
        var failures = 0;
        var successfulReservedWrites = 0;
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1),
            new NeuralScoringStrategy(), statePath, EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 })
        {
            AssessmentWriter = (path, json) =>
            {
                var reserved = System.Text.Json.Nodes.JsonNode.Parse(json)!["ReservedOperatingInputDigests"]!.AsArray().Count > 0;
                if (failFirstAssessment && failures == 0 && reserved)
                {
                    failures++;
                    throw new IOException("Injected assessment failure after successful ledger spending.");
                }

                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, json);
                if (reserved) successfulReservedWrites++;
            }
        };
        var fitting = Examples(600, 71);
        foreach (var row in fitting)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        var holdout = Examples(400, 72);
        foreach (var row in holdout)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.PredictionOrigin = PredictionOrigin.Library;
        }

        var external = Examples(100, 958).Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0).Take(6).ToArray();
        Assert.Equal(6, external.Length);
        foreach (var row in external)
        {
            row.UserId = new Guid(958, 1, 1, new byte[8]);
            row.Label = .85;
            row.PredictionOrigin = PredictionOrigin.SeerrPersonal;
            row.Features.IsExternalCandidate = true;
            row.Features.CombinedCriticScore = row.Label;
        }

        var calibration = holdout.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var acceptance = holdout.Except(calibration).Concat(external).ToArray();
        var archiveEvidence = EnsembleAdmissionEvaluator.SelectOrdinaryAcceptanceEvidence(calibration, acceptance, DateTime.UtcNow);
        Assert.All(external, row => Assert.Contains(row, archiveEvidence));
        Assert.True(EnsembleScoringStrategy.ShouldAssessOrdinaryArchive(AdmissionDecision.Unknown("CheckpointCommitFailed", calibration.Length, acceptance.Length), archiveEvidence, DateTime.UtcNow));
        Assert.True(ensemble.TrainValidated(fitting, holdout.Concat(external).ToArray(), false, TestContext.Current.CancellationToken));
        Assert.Equal(failFirstAssessment ? 1 : 0, failures);
        Assert.True(successfulReservedWrites > 0);
        var spent = store.ReadSpentAcceptanceIds(null, true);
        Assert.All(external, row => Assert.Contains(row.ObservationId, spent));
        if (failFirstAssessment)
        {
            Assert.Equal("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
            Assert.Null(ensemble.LastAdmission.Utility.CandidateLoss);
            Assert.Empty(ensemble.LastAdmission.ExaminedObservationIds);
            Assert.Equal(before, File.ReadAllBytes(bundlePath));
            Assert.Equal(archive, File.ReadAllBytes(archivePath));
            Assert.Equal(2, store.Read()!.Revision);
        }
        else
        {
            Assert.Equal("HistoricalModelRestoredOnNewEvidence", ensemble.LastAdmission!.Reason);
            Assert.Equal(3, store.Read()!.Revision);
            Assert.All(external, row => Assert.Contains(row.ObservationId, ensemble.LastAdmission.ExaminedObservationIds));
        }

        using var restarted = Create(scope);
        Assert.All(external, row => Assert.Contains(row.ObservationId, restarted.GetAcceptedObservationIds()!));
        Assert.Equal(failFirstAssessment ? 2 : 3, store.Read()!.Revision);
    }

    [Fact]
    public void UnknownAgeCalibrationPrefixCannotConsumeTheDatedCalibrationBlock()
    {
        using var ensemble = Create("eligible-calibration-block");
        var user = Guid.NewGuid();
        var now = DateTime.UtcNow;
        TrainingExample Row(Guid id, bool unknown) => new()
        {
            UserId = user, ObservationId = id, HasStableObservationId = true, IsObserved = true,
            HasUnknownOutcomeAge = unknown, GeneratedAtUtc = now.AddDays(-1), Label = .85,
            Features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, CombinedCriticScore = .8 }
        };
        var unknown = Enumerable.Range(1, 100000).Select(index => new Guid(index * 10, 0, 0, new byte[8]))
            .Where(id => (SHA256.HashData(id.ToByteArray())[0] & 1) == 0).Take(4200).Select(id => Row(id, true)).ToArray();
        var dated = Enumerable.Range(200000, 1000).Select(index => new Guid(index * 10, 0, 0, new byte[8]))
            .Where(id => (SHA256.HashData(id.ToByteArray())[0] & 1) == 0).Take(60).Select(id => Row(id, false)).ToArray();
        Assert.All(unknown.Concat(dated), row => Assert.True(row.IsPermanentHoldout));
        var fitting = Examples(520, 944);
        foreach (var row in fitting)
        {
            row.Label = .85;
            row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
            row.Features.CombinedCriticScore = .8;
        }
        Assert.True(ensemble.TrainValidated(fitting, unknown.Concat(dated).ToArray(), false, TestContext.Current.CancellationToken));
        Assert.Equal("Provisional", ensemble.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.Equal(dated.Length, ensemble.LastAdmission!.ProvisionalServing!.SelectedCalibration.Titles);
        Assert.Empty(ensemble.GetAcceptedObservationIds()!);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("missing-receipts")]
    [InlineData("missing-recovery-flag")]
    public void LostProvisionalJournalRetainsTheIncumbentButCannotForgetRejectedReplacementReceipts(string damage)
    {
        var scope = "provisional-journal-" + damage;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var fitA = Examples(200, 531);
        var holdoutA = Examples(100, 532);
        foreach (var row in fitA.Concat(holdoutA)) row.Label = .85;
        var fitB = Examples(200, 533);
        var holdoutB = Examples(400, 534);
        foreach (var row in fitB.Concat(holdoutB)) row.Features.CombinedCriticScore = row.Label;
        foreach (var row in holdoutB.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0))
        {
            row.Label = row.Features.CombinedCriticScore > 0 && row.ObservationId.ToByteArray()[1] % 5 == 0 ? 0 : .85;
        }

        byte[] incumbentBytes;
        double[] incumbentScores;
        using (var initial = Create(scope))
        {
            Assert.True(initial.TrainValidated(fitA, holdoutA, false, TestContext.Current.CancellationToken));
            Assert.Equal("Provisional", initial.GetDiagnosticsSnapshot().ValidationLevel);
            incumbentBytes = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
            incumbentScores = holdoutB.Select(row => initial.Score(row.Features)).ToArray();
            Assert.True(initial.TrainValidated(fitB, holdoutB, false, TestContext.Current.CancellationToken));
            Assert.Equal("RejectedIndependentUtility", initial.LastAdmission!.Reason);
            Assert.NotNull(initial.LastAdmission.Utility.CandidateLoss);
            Assert.Equal(incumbentBytes, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
            Assert.False(new AcceptedModelStore(statePath).Read()!.Retired);
            Assert.NotEmpty(initial.GetAcceptedObservationIds()!);
        }

        var assessmentPath = statePath + ".assessment.json";
        if (damage == "missing")
        {
            File.Delete(assessmentPath);
        }
        else if (damage == "corrupt")
        {
            File.WriteAllText(assessmentPath, "{ damaged journal");
        }
        else
        {
            var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(assessmentPath))!.AsObject();
            journal.Remove(damage == "missing-receipts" ? "ReservedOperatingInputDigests" : "IndependentRecoveryRequired");
            File.WriteAllText(assessmentPath, journal.ToJsonString());
        }
        using (var restarted = Create(scope))
        {
            Assert.Equal(incumbentScores, holdoutB.Select(row => restarted.Score(row.Features)).ToArray());
            Assert.True(restarted.TrainValidated(fitB, holdoutB, false, TestContext.Current.CancellationToken));
            Assert.Equal(incumbentBytes, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
            Assert.Equal(incumbentScores, holdoutB.Select(row => restarted.Score(row.Features)).ToArray());
            Assert.False(restarted.IsQualityGateFrozen);
        }

        using var restartedAgain = Create(scope);
        Assert.True(restartedAgain.TrainValidated(fitB, holdoutB, false, TestContext.Current.CancellationToken));
        Assert.Equal(incumbentBytes, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        var recoveryFit = Examples(200, 535);
        var recoveryHoldout = Examples(400, 536);
        foreach (var row in recoveryFit.Concat(recoveryHoldout)) row.Features.CombinedCriticScore = row.Label;
        Assert.True(restartedAgain.TrainValidated(recoveryFit, recoveryHoldout, false, TestContext.Current.CancellationToken));
        Assert.True(restartedAgain.LastAdmission!.Accepted);
        Assert.Equal("Verified", restartedAgain.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.NotNull(new AcceptedModelStore(statePath).Read()!.Utility);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OlderAssessmentRetainsRejectedInputReceiptsAfterANewerProvisionalBundleCommit(bool legacyReceipt)
    {
        var scope = "older-provisional-rejection-" + legacyReceipt;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var assessmentPath = statePath + ".assessment.json";
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var fitA = Examples(200, 531);
        var holdoutA = Examples(100, 532);
        foreach (var row in fitA.Concat(holdoutA)) row.Label = .85;
        var fitB = Examples(200, 533);
        var holdoutB = Examples(400, 534);
        foreach (var row in fitB.Concat(holdoutB)) row.Features.CombinedCriticScore = row.Label;
        foreach (var row in holdoutB.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0))
        {
            row.Label = row.Features.CombinedCriticScore > 0 && row.ObservationId.ToByteArray()[1] % 5 == 0 ? 0 : .85;
        }

        byte[] rejectionJournal;
        byte[] latestBundle;
        double[] latestScores;
        using (var initial = Create(scope))
        {
            Assert.True(initial.TrainValidated(fitA, holdoutA, false, TestContext.Current.CancellationToken));
            Assert.True(initial.TrainValidated(fitB, holdoutB, false, TestContext.Current.CancellationToken));
            Assert.Equal("RejectedIndependentUtility", initial.LastAdmission!.Reason);
            Assert.NotNull(initial.LastAdmission.Utility.CandidateLoss);
            rejectionJournal = File.ReadAllBytes(assessmentPath);
            var holdoutC = Examples(100, 537);
            foreach (var row in holdoutC) row.Label = .85;
            Assert.True(initial.TrainValidated(fitA, holdoutC, false, TestContext.Current.CancellationToken));
            Assert.Equal(2, initial.GetDiagnosticsSnapshot().ModelRevision);
            Assert.Equal("Provisional", initial.GetDiagnosticsSnapshot().ValidationLevel);
            latestBundle = File.ReadAllBytes(bundlePath);
            latestScores = holdoutB.Select(row => initial.Score(row.Features)).ToArray();
        }

        // Model publication survived; the interrupted assessment write left revision 1's rejection receipt.
        File.WriteAllBytes(assessmentPath, rejectionJournal);
        if (legacyReceipt)
        {
            var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(assessmentPath))!.AsObject();
            journal["ReservedOperatingInputDigests"] = new System.Text.Json.Nodes.JsonArray();
            File.WriteAllText(assessmentPath, journal.ToJsonString());
        }

        for (var restart = 0; restart < 2; restart++)
        {
            using var restarted = Create(scope);
            Assert.NotEqual("RejectedIndependentUtility", restarted.LastAdmission?.Reason);
            Assert.Equal(latestScores, holdoutB.Select(row => restarted.Score(row.Features)).ToArray());
            if (!legacyReceipt)
            {
                Assert.False(restarted.TrainValidated(fitB, holdoutB, false, TestContext.Current.CancellationToken));
                Assert.Equal("UnchangedOperatingInputs", restarted.LastAdmission!.Reason);
            }

            restarted.SetSharedPredictionProvider(() => null);
            Assert.True(restarted.TrainValidated(fitB, holdoutB, false, TestContext.Current.CancellationToken));
            Assert.Equal(latestBundle, File.ReadAllBytes(bundlePath));
            Assert.Equal(latestScores, holdoutB.Select(row => restarted.Score(row.Features)).ToArray());
            Assert.False(restarted.IsQualityGateFrozen);
            var currentJournal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(assessmentPath))!.AsObject();
            Assert.Equal(2, currentJournal["AcceptedModelRevision"]!.GetValue<long>());
            Assert.NotEmpty(currentJournal["ReservedOperatingInputDigests"]!.AsArray());
            if (legacyReceipt) Assert.Equal("*", currentJournal["ReservedOperatingInputDigests"]![0]!.GetValue<string>());
        }
    }

    [Fact]
    public void OlderAssessmentRetainsIndependentRecoveryWithoutOverridingCurrentServingState()
    {
        const string scope = "older-provisional-recovery";
        var statePath = Path.Join(_directory, scope + "-state.json");
        var assessmentPath = statePath + ".assessment.json";
        var fit = Examples(200, 541);
        var holdout = Examples(100, 542);
        foreach (var row in fit.Concat(holdout)) row.Label = .85;
        byte[] incumbentBytes;
        double[] incumbentScores;
        using (var initial = Create(scope))
        {
            Assert.True(initial.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            incumbentBytes = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
            incumbentScores = holdout.Select(row => initial.Score(row.Features)).ToArray();
        }

        var assessment = new ModelTrainingAssessment
        {
            AcceptedModelRevision = 0,
            IndependentRecoveryRequired = true,
            HeuristicFallbackRequired = true,
            LegacyModelSuppressed = true,
            Decision = AdmissionDecision.Unknown("StaleDecisionMustNotReplaceCurrentDiagnostics", 0, 0)
        };
        File.WriteAllText(assessmentPath, System.Text.Json.JsonSerializer.Serialize(assessment));
        for (var restart = 0; restart < 2; restart++)
        {
            using var restarted = Create(scope);
            Assert.NotEqual(assessment.Decision.Reason, restarted.LastAdmission?.Reason);
            Assert.Equal(incumbentScores, holdout.Select(row => restarted.Score(row.Features)).ToArray());
            var freshHoldout = Examples(100, 543 + restart);
            foreach (var row in freshHoldout) row.Label = .85;
            Assert.True(restarted.TrainValidated(fit, freshHoldout, false, TestContext.Current.CancellationToken));
            Assert.Equal(incumbentBytes, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
            Assert.Equal(incumbentScores, holdout.Select(row => restarted.Score(row.Features)).ToArray());
            Assert.False(restarted.IsQualityGateFrozen);
            var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(assessmentPath))!.AsObject();
            Assert.True(journal["IndependentRecoveryRequired"]!.GetValue<bool>());
        }

        using var recovered = Create(scope);
        var recoveryFit = Examples(200, 535);
        var recoveryHoldout = Examples(400, 536);
        foreach (var row in recoveryFit.Concat(recoveryHoldout)) row.Features.CombinedCriticScore = row.Label;
        Assert.True(recovered.TrainValidated(recoveryFit, recoveryHoldout, false, TestContext.Current.CancellationToken));
        Assert.True(recovered.LastAdmission!.Accepted);
        Assert.Equal("Verified", recovered.GetDiagnosticsSnapshot().ValidationLevel);
        var recoveredJournal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(assessmentPath))!.AsObject();
        Assert.False(recoveredJournal["IndependentRecoveryRequired"]!.GetValue<bool>());
    }

    [Fact]
    public void ProvisionalMixtureRebalancesOnGrowingPersonalEvidenceWithoutClaimingVerifiedUtility()
    {
        using var ensemble = Create("provisional-growth");
        var holdout = Examples(100, 431);
        var firstFit = Examples(40, 432);
        foreach (var row in firstFit.Concat(holdout)) row.Label = .85;
        Assert.True(ensemble.TrainValidated(firstFit, holdout, false, TestContext.Current.CancellationToken));
        var first = ensemble.GetDiagnosticsSnapshot();
        var laterFit = firstFit.Concat(Examples(160, 433)).ToArray();
        foreach (var row in laterFit) row.Label = .85;
        Assert.True(ensemble.TrainValidated(laterFit, holdout, false, TestContext.Current.CancellationToken));
        var later = ensemble.GetDiagnosticsSnapshot();
        Assert.True(later.ModelRevision > first.ModelRevision);
        Assert.True(later.EffectiveAlpha > first.EffectiveAlpha);
        Assert.Equal("Provisional", later.ValidationLevel);
        Assert.Null(ensemble.LastAdmission!.Utility.CandidateLoss);
        Assert.Empty(ensemble.GetAcceptedObservationIds()!);
        Assert.Empty(new AcceptedModelStore(Path.Join(_directory, "provisional-growth-state.json")).ReadHistory());
    }

    [Fact]
    public void ProvisionalReplayIsBitIdenticalIncludingRestartAndInputOrderChanges()
    {
        using var ensemble = Create("provisional-replay");
        var fit = Examples(100, 441);
        var holdout = Examples(80, 442);
        foreach (var row in fit.Concat(holdout)) row.Label = .85;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var path = AcceptedModelStore.GetBundlePath(Path.Join(_directory, "provisional-replay-state.json"))!;
        var before = File.ReadAllBytes(path);
        Assert.NotEmpty(new AcceptedModelStore(Path.Join(_directory, "provisional-replay-state.json")).Read()!.OperatingInputDigest!);
        var scores = holdout.Select(row => ensemble.Score(row.Features)).ToArray();
        var generation = ensemble.LearnedStrategy.CapturePredictionSnapshot().ExportParameters().TrainingGeneration;
        var metrics = ensemble.MetricsHistoryCount;
        Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("UnchangedOperatingInputs", ensemble.LastAdmission!.Reason);
        Assert.Equal(generation, ensemble.LearnedStrategy.CapturePredictionSnapshot().ExportParameters().TrainingGeneration);
        Assert.Equal(metrics, ensemble.MetricsHistoryCount);
        Assert.Equal(before, File.ReadAllBytes(path));
        using var restarted = Create("provisional-replay");
        Assert.False(restarted.TrainValidated(fit.Reverse().ToArray(), holdout.Reverse().ToArray(), false, TestContext.Current.CancellationToken));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(scores, holdout.Select(row => restarted.Score(row.Features)).ToArray());
    }

    [Fact]
    public void FreshMixedAcceptancePreventsReplaySkippingEvenWhenFittingAndCalibrationAreUnchanged()
    {
        using var ensemble = Create("fresh-acceptance-replay");
        var fit = Examples(300, 571);
        var holdout = Examples(100, 572);
        foreach (var row in fit.Concat(holdout)) row.Label = .85;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var acceptance = holdout.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0).ToArray();
        foreach (var row in acceptance) row.Label = row.ObservationId.ToByteArray()[1] % 2 == 0 ? 0 : .85;
        Assert.True(EnsembleAdmissionEvaluator.HasIndependentAcceptanceSupport(acceptance, DateTime.UtcNow));
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.All(acceptance, row => Assert.Contains(row.ObservationId, ensemble.GetAcceptedObservationIds()!));
    }

    [Fact]
    public void PersonalPinnedNeuralReplaySkipsFittingWithoutChangingItsOwnCoefficients()
    {
        using var global = Create("personal-replay-global");
        Assert.True(global.TrainValidated(Examples(600, 581), Examples(400, 582), true, TestContext.Current.CancellationToken));
        using var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), global.NeuralStrategy, ownsNeural: false);
        personal.SetPinnedNeuralTrainingPrior(global.GetAcceptedNeuralPrediction());
        var fit = Examples(300, 583);
        var holdout = Examples(100, 584);
        foreach (var row in fit.Concat(holdout)) row.Label = .85;
        Assert.True(personal.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var before = personal.GetDiagnosticsSnapshot();
        var scores = holdout.Select(row => personal.Score(row.Features)).ToArray();
        Assert.False(personal.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(before.EffectiveAlpha, personal.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(before.EffectiveNeuralBeta, personal.GetDiagnosticsSnapshot().EffectiveNeuralBeta);
        Assert.Equal(scores, holdout.Select(row => personal.Score(row.Features)).ToArray());
    }

    [Fact]
    [Trait("Category", "Profiling")]
    public void ProfileUnchangedNeuralReplaysAgainstTheOrdinaryFittingPath()
    {
        var fit = Examples(300, 591);
        var holdout = Examples(100, 592);
        foreach (var row in fit.Concat(holdout)) row.Label = .85;
        foreach (var ordinaryPath in new[] { true, false })
        {
            using var ensemble = Create(ordinaryPath ? "profile-ordinary" : "profile-skip");
            Assert.True(ensemble.TrainValidated(fit, holdout, true, TestContext.Current.CancellationToken));
            if (ordinaryPath) ensemble.SetSharedPredictionProvider(() => null); // Dynamic preparation uses the ordinary path.
            var before = holdout.Select(row => ensemble.Score(row.Features)).ToArray();
            var allocation = GC.GetAllocatedBytesForCurrentThread();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (var replay = 0; replay < 3; replay++)
            {
                Assert.Equal(ordinaryPath, ensemble.TrainValidated(fit, holdout, true, TestContext.Current.CancellationToken));
            }

            timer.Stop();
            _output.WriteLine($"Replay profile ({(ordinaryPath ? "ordinary fit" : "early skip")}): {timer.Elapsed.TotalMilliseconds:F2} ms, {GC.GetAllocatedBytesForCurrentThread() - allocation:N0} allocated bytes, three replays.");
            Assert.Equal(before, holdout.Select(row => ensemble.Score(row.Features)).ToArray());
        }
    }

    [Fact]
    public void WorseProvisionalFitRetainsGoodCoordinatesAndHonestTrainingTime()
    {
        using var ensemble = Create("provisional-retention");
        var fit = Examples(100, 451);
        var holdout = Examples(80, 452);
        foreach (var row in fit.Concat(holdout)) row.Label = .85;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var store = new AcceptedModelStore(Path.Join(_directory, "provisional-retention-state.json"));
        var first = store.Read()!;
        var badFit = Examples(100, 453);
        foreach (var row in badFit) row.Label = .05;
        Assert.True(ensemble.TrainValidated(badFit, holdout, false, TestContext.Current.CancellationToken));
        var retained = store.Read()!;
        Assert.True(retained.Revision > first.Revision);
        Assert.NotEqual(first.OperatingInputDigest, retained.OperatingInputDigest);
        Assert.Equal(first.Learned.Weights, retained.Learned.Weights);
        Assert.Equal(first.Learned.Bias, retained.Learned.Bias);
        Assert.Equal(first.Learned.FeatureMeans, retained.Learned.FeatureMeans);
        Assert.Equal(first.Learned.ImputationMeans, retained.Learned.ImputationMeans);
        Assert.Equal(first.Learned.TrainingGeneration, retained.Learned.TrainingGeneration);
        Assert.Equal(first.TrainedAtUtc, retained.TrainedAtUtc);
        Assert.True(retained.Mixture.Alpha <= first.Mixture.Alpha);
        Assert.False(retained.Retired);
        Assert.Null(retained.Utility);
    }

    [Fact]
    public void InsufficientNeuralRefreshRetainsThePreviouslyTrainedPredictorInsteadOfPublishingRandomWeights()
    {
        using var ensemble = Create("provisional-neural-failure");
        var fit = Examples(300, 461);
        var holdout = Examples(100, 462);
        foreach (var row in fit.Concat(holdout)) row.Label = .85;
        Assert.True(ensemble.TrainValidated(fit, holdout, true, TestContext.Current.CancellationToken));
        Assert.True(ensemble.GetDiagnosticsSnapshot().NeuralShare > 0);
        var before = ensemble.GetAcceptedNeuralPrediction()!.ExportParameters();
        var sparseFit = Examples(12, 463);
        foreach (var row in sparseFit) row.Label = .85;
        Assert.True(ensemble.TrainValidated(sparseFit, holdout, true, TestContext.Current.CancellationToken));
        var after = ensemble.GetAcceptedNeuralPrediction()!.ExportParameters();
        Assert.Equal(before.WeightsIH, after.WeightsIH);
        Assert.Equal(before.WeightsH4O, after.WeightsH4O);
        Assert.Equal(before.TrainingGeneration, after.TrainingGeneration);
        Assert.True(ensemble.GetDiagnosticsSnapshot().NeuralShare > 0);
    }

    [Fact]
    public void ProvisionalReconfigurationRetainsGoodParametersWithinTheNewMaturityAndConfigurationCeilings()
    {
        using var ensemble = Create("provisional-reconfigure");
        var fit = Examples(100, 481);
        var holdout = Examples(80, 482);
        foreach (var row in fit.Concat(holdout)) row.Label = .85;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        ensemble.Reconfigure(.2, .4, 1);
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.NotEqual("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
        var stored = new AcceptedModelStore(Path.Join(_directory, "provisional-reconfigure-state.json")).Read()!;
        Assert.InRange(stored.Mixture.Alpha, .2, stored.AlphaCap);
        Assert.InRange(stored.AlphaCap, .2, .4);
        using var restarted = Create("provisional-reconfigure");
        restarted.Reconfigure(.2, .4, 1);
        Assert.Equal(ensemble.GetDiagnosticsSnapshot().EffectiveAlpha, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Fact]
    public void ChangedConfigurationCannotRestoreHistoryAndDoesNotSpendFreshEvidence()
    {
        var statePath = Path.Join(_directory, "stale-history-state.json");
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(LinearBundle(false, 1, DateTime.UtcNow.AddHours(-2))));
        Assert.True(store.Commit(LinearBundle(true, 2, DateTime.UtcNow.AddHours(-1))));
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        using var ensemble = Create("stale-history");
        var fit = Examples(600, 321);
        var holdout = Examples(200, 322);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
        ensemble.SetSharedPredictionProvider(() => { ensemble.Reconfigure(.1, .75, 1); return null; });
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("EvaluationConfigurationChanged", ensemble.LastAdmission!.Reason);
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        ensemble.SetSharedPredictionProvider(() => null);
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("HistoricalModelRestoredOnNewEvidence", ensemble.LastAdmission.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcceptedWithdrawalAndHistoryStorageFailuresKeepTheCurrentPrediction(bool historical)
    {
        var scope = historical ? "history-write-failure" : "withdraw-write-failure";
        var statePath = Path.Join(_directory, scope + "-state.json");
        var store = new AcceptedModelStore(statePath);
        if (historical) Assert.True(store.Commit(LinearBundle(false, 1, DateTime.UtcNow.AddHours(-2))));
        var revision = historical ? 2 : 1;
        Assert.True(store.Commit(LinearBundle(true, revision, DateTime.UtcNow.AddHours(-1))));
        using var ensemble = Create(scope);
        var fit = Examples(600, 351);
        var holdout = Examples(200, 352);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
        var before = holdout.Select(row => ensemble.Score(row.Features)).ToArray();
        ensemble.SetSharedPredictionProvider(() =>
        {
            var path = AcceptedModelStore.GetBundlePath(statePath)!;
            File.Delete(path);
            Directory.CreateDirectory(path);
            return null;
        });
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
        Assert.Equal(before, holdout.Select(row => ensemble.Score(row.Features)));
        Assert.Equal(revision, ensemble.GetDiagnosticsSnapshot().ModelRevision);
        Assert.False(ensemble.IsQualityGateFrozen);
    }

    [Theory]
    [InlineData("promotion")]
    [InlineData("withdrawal")]
    [InlineData("history")]
    public void DisposalDuringEvaluationNeverCommitsAPromotionWithdrawalOrRollback(string operation)
    {
        var scope = "disposed-" + operation;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var store = new AcceptedModelStore(statePath);
        if (operation == "history") Assert.True(store.Commit(LinearBundle(false, 1, DateTime.UtcNow.AddHours(-2))));
        if (operation != "promotion") Assert.True(store.Commit(LinearBundle(true, 2, DateTime.UtcNow.AddHours(-1))));
        using var ensemble = Create(scope);
        var fit = Examples(600, 361);
        var holdout = Examples(200, 362);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        InvertFittingLabelsForWithdrawal(operation, fit);
        var before = store.Read()?.Revision ?? 0;
        ensemble.SetSharedPredictionProvider(() => { ensemble.Dispose(); return null; });
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(before, store.Read()?.Revision ?? 0);
        Assert.False(store.Read()?.Retired ?? false);
    }

    [Fact]
    public void PersonalNeuralBorrowingPinsTheAcceptedGlobalVersionWithoutOwningItsResources()
    {
        using var global = Create("borrow-global");
        Assert.True(global.TrainValidated(Examples(600, 371), Examples(400, 372), true, TestContext.Current.CancellationToken));
        Assert.True(global.GetDiagnosticsSnapshot().NeuralShare > 0);
        var statePath = Path.Join(_directory, "borrow-personal-state.json");
        using var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), global.NeuralStrategy, statePath, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 }, ownsNeural: false);
        personal.SetSharedPredictionProvider(global.GetAcceptedNeuralPrediction);
        Assert.True(personal.TrainValidated(Examples(600, 373), Examples(400, 374), false, TestContext.Current.CancellationToken));
        Assert.True(personal.GetDiagnosticsSnapshot().NeuralShare > 0);
        var probe = Examples(1, 375)[0].Features;
        var score = personal.Score(probe);
        using var restarted = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), global.NeuralStrategy, statePath, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 }, ownsNeural: false);
        Assert.Equal(score, restarted.Score(probe));
        personal.Dispose();
        Assert.NotNull(global.GetAcceptedNeuralPrediction());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PinnedNullNeuralPriorCannotBorrowTheRefreshedInheritedIncumbent(bool replaceProviderAfterPreparation)
    {
        using var global = Create("null-prior-global");
        Assert.True(global.TrainValidated(Examples(600, 501), Examples(400, 502), true, TestContext.Current.CancellationToken));
        Assert.True(global.GetDiagnosticsSnapshot().NeuralShare > 0);
        using var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), global.NeuralStrategy, ownsNeural: false);
        var pinnedCalls = 0;
        personal.SetSharedPredictionProvider(() => { pinnedCalls++; return null; });
        // A cold read happens after this cycle published its globally selected predictor.
        personal.InitializeOperatingPrior(global.GetOperatingPrior()!);
        var fit = Examples(200, 503);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var referenceTime = DateTime.UtcNow;
        var context = typeof(EnsembleScoringStrategy).GetMethod("PrepareChallengers", flags)!.Invoke(personal, [fit, null, referenceTime])!;
        if (replaceProviderAfterPreparation) personal.SetSharedPredictionProvider(global.GetAcceptedNeuralPrediction);
        var candidates = typeof(EnsembleScoringStrategy).GetMethod("CaptureFittedCandidates", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [context, fit, Array.Empty<TrainingExample>(), referenceTime, TestContext.Current.CancellationToken])!;
        Assert.Null(candidates.GetType().GetProperty("Neural")!.GetValue(candidates));
        Assert.Equal(1, pinnedCalls);
    }

    [Fact]
    public void ColdInheritedMixtureStopsNeuralWhenTheGlobalCoefficientStopsEvenIfCoordinatesRemain()
    {
        using var global = Create("dormant-prior-global");
        Assert.True(global.TrainValidated(Examples(600, 511), Examples(400, 512), true, TestContext.Current.CancellationToken));
        var active = global.GetOperatingPrior()!;
        Assert.NotNull(active.Neural);
        using var cold = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), global.NeuralStrategy, ownsNeural: false);
        cold.InitializeOperatingPrior(active);
        var before = cold.GetDiagnosticsSnapshot();
        Assert.True(before.NeuralShare > 0);
        var dormant = new AcceptedPrediction(global.HeuristicStrategy, active.Learned, active.Neural, new AdmissionMixture(active.Mixture.Alpha, 0), active.NeuralCap);
        Assert.NotNull(dormant.Neural);
        cold.InitializeOperatingPrior(dormant);
        var after = cold.GetDiagnosticsSnapshot();
        Assert.Equal(0, after.NeuralShare);
        Assert.Equal(0, after.EffectiveNeuralBeta);
        Assert.Equal(before.EffectiveAlpha, after.EffectiveAlpha);
        Assert.Equal(after.EffectiveAlpha, after.LearnedShare);
        Assert.Equal("GlobalPrior", after.ValidationLevel);
        Assert.Null(cold.GetAcceptedNeuralPrediction());
        cold.InitializeOperatingPrior(active);
        Assert.Equal(before.NeuralShare, cold.GetDiagnosticsSnapshot().NeuralShare);
        Assert.Equal(before.EffectiveAlpha, cold.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Fact]
    public void ColdInheritedMixtureDoesNotUseDormantLearnedCoordinatesFromANeuralOnlyGlobalPrior()
    {
        using var global = Create("neural-only-prior-global");
        Assert.True(global.TrainValidated(Examples(600, 521), Examples(400, 522), true, TestContext.Current.CancellationToken));
        var active = global.GetOperatingPrior()!;
        Assert.True(active.Mixture.Neural > 0);
        using var cold = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), global.NeuralStrategy, ownsNeural: false);
        cold.InitializeOperatingPrior(active);
        var neuralOnly = new AcceptedPrediction(global.HeuristicStrategy, active.Learned, active.Neural, new AdmissionMixture(0, active.Mixture.Neural), active.NeuralCap);
        cold.InitializeOperatingPrior(neuralOnly);
        var diagnostics = cold.GetDiagnosticsSnapshot();
        Assert.Equal(0, diagnostics.LearnedShare);
        Assert.True(diagnostics.NeuralShare > 0);
        Assert.InRange(diagnostics.NeuralShare, 0, .3);
        Assert.Equal(1, diagnostics.HeuristicShare + diagnostics.NeuralShare, 12);
    }

    [Fact]
    public void UsefulProvisionalRefreshWithPinnedAbsentNeuralKeepsCoefficientsAndPredictorsPaired()
    {
        using var ensemble = Create("paired-provisional-refresh");
        var firstFit = Examples(300, 541);
        var firstHoldout = Examples(100, 542);
        foreach (var row in firstFit.Concat(firstHoldout))
        {
            row.Features.GenreSimilarity = .1;
            row.Features.CombinedCriticScore = .1;
            row.Features.RecencyScore = .1;
            row.Features.YearProximityScore = .1;
            row.Label = .2;
        }

        Assert.True(ensemble.TrainValidated(firstFit, firstHoldout, true, TestContext.Current.CancellationToken));
        var store = new AcceptedModelStore(Path.Join(_directory, "paired-provisional-refresh-state.json"));
        var before = store.Read()!;
        Assert.True(ensemble.GetDiagnosticsSnapshot().NeuralShare > 0);
        var fit = Examples(300, 543);
        var holdout = Examples(100, 544);
        foreach (var row in fit.Concat(holdout))
        {
            row.Features.GenreSimilarity = .1;
            row.Features.CombinedCriticScore = .1;
            row.Features.RecencyScore = .1;
            row.Features.YearProximityScore = .1;
            row.Label = .85;
        }

        ensemble.SetSharedPredictionProvider(() => null);
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.NotEqual("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
        var after = store.Read()!;
        Assert.True(after.Revision > before.Revision);
        Assert.True(after.Learned.Bias > before.Learned.Bias);
        Assert.Equal(0, after.Mixture.Neural);
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().NeuralShare);
        Assert.Equal(after.Mixture.Alpha, ensemble.GetDiagnosticsSnapshot().LearnedShare);
        Assert.Null(after.Utility);
    }

    [Theory]
    [InlineData("promotion")]
    [InlineData("withdrawal")]
    [InlineData("legacy-withdrawal")]
    [InlineData("history")]
    [InlineData("history", true)]
    [InlineData("promotion", true)]
    public void PublicationSpendsOnlyTheAcceptanceIdentitiesActuallyExamined(string operation, bool domainLossEvidence = false)
    {
        var scope = "examined-identities-" + operation;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var store = new AcceptedModelStore(statePath);
        var derivationVersion = operation == "legacy-withdrawal" ? 0 : CandidateFeatures.CurrentFeatureDerivationVersion;
        if (operation == "history")
        {
            var historical = LinearBundle(false, 1, DateTime.UtcNow.AddHours(-2));
            historical.FeatureDerivationVersion = derivationVersion;
            Assert.True(store.Commit(historical));
        }

        if (operation is "withdrawal" or "history")
        {
            var incumbent = LinearBundle(true, 2, DateTime.UtcNow.AddHours(-1));
            incumbent.FeatureDerivationVersion = derivationVersion;
            Assert.True(store.Commit(incumbent));
        }

        if (operation == "legacy-withdrawal")
        {
            var legacy = LinearBundle(true, 1, DateTime.UtcNow);
            File.WriteAllText(Path.Join(_directory, scope + "-ml.json"), System.Text.Json.JsonSerializer.Serialize(legacy.Learned));
            File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(legacy.State));
        }

        var mixedUser = new Guid(1, 0, 0, new byte[8]);
        var excludedUser = new Guid(2, 0, 0, new byte[8]);
        var fit = Examples(600, 551);
        var holdout = Examples(400, 552);
        foreach (var row in fit.Concat(holdout))
        {
            row.UserId = mixedUser;
            row.Features.FeatureDerivationVersion = derivationVersion;
            row.Features.CombinedCriticScore = row.Label;
        }

        InvertFittingLabelsForWithdrawal(operation, fit);
        var excluded = Examples(100, 553);
        foreach (var row in excluded)
        {
            row.UserId = excludedUser;
            row.Features.FeatureDerivationVersion = derivationVersion;
            row.Label = .85;
            if (domainLossEvidence)
            {
                row.Features.CombinedCriticScore = .85;
                row.PredictionOrigin = PredictionOrigin.SeerrPersonal;
            }
        }

        using var ensemble = Create(scope);
        Assert.True(ensemble.TrainValidated(fit, holdout.Concat(excluded).ToArray(), false, TestContext.Current.CancellationToken));
        var expectedReason = operation switch
        {
            "promotion" => "Accepted",
            "history" => "HistoricalModelRestoredOnNewEvidence",
            "legacy-withdrawal" => "LegacyModelWithdrawnOnNewEvidence",
            _ => "IncumbentWithdrawnOnNewEvidence"
        };
        Assert.Equal(expectedReason, ensemble.LastAdmission!.Reason);
        var examined = holdout.Concat(domainLossEvidence ? excluded : []).Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0).Select(row => row.ObservationId).ToArray();
        Assert.Equal(examined.Order(), ensemble.LastAdmission.ExaminedObservationIds.Order());
        Assert.Equal(derivationVersion, ensemble.LastAdmission.FeatureDerivationVersion);
        if (operation == "legacy-withdrawal")
        {
            var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(statePath + ".assessment.json"))!.AsObject();
            var ids = journal["LegacyWithdrawalObservationIds"]!.AsArray().Select(node => Guid.Parse(node!.GetValue<string>())).ToArray();
            Assert.Equal(examined.Order(), ids.Order());
        }
        else
        {
            Assert.Equal(examined.Order(), store.Read()!.AcceptanceObservationIds.Order());
        }

        var spent = ensemble.GetAcceptedObservationIds()!;
        Assert.All(examined, id => Assert.Contains(id, spent));
        if (!domainLossEvidence) Assert.Empty(excluded.Select(row => row.ObservationId).Intersect(spent));
        var assessment = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
        Assert.Equal(ensemble.LastAdmission, assessment.Decision);
        using var restarted = Create(scope);
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
    }

    private static void InvertFittingLabelsForWithdrawal(string operation, TrainingExample[] fit)
    {
        if (operation != "promotion")
        {
            foreach (var row in fit)
            {
                row.Label = .85 - row.Label;
            }
        }
    }

    [Fact]
    public async Task SlowLedgerReadDoesNotBlockInference()
    {
        using var ensemble = Create("slow-ledger-read");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reading = Task.Run(() => ensemble.GetAcceptedObservationIds((_, _) =>
        {
            entered.Set();
            release.Wait(TestContext.Current.CancellationToken);
            return [];
        }), TestContext.Current.CancellationToken);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            var scoring = Task.Run(() => ensemble.Score(new CandidateFeatures { GenreSimilarity = .8 }), TestContext.Current.CancellationToken);
            Assert.InRange(await scoring.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), 0, 1);
            Assert.False(release.IsSet);
        }
        finally
        {
            release.Set();
            await reading;
        }
    }

    [Fact]
    public void LedgerReadRetriesRatherThanApplyingResultsFromBeforeAnInterveningPromotion()
    {
        using var ensemble = Create("ledger-read-revision");
        var fit = Examples(200, 561);
        var holdout = Examples(400, 562);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        var staleId = new Guid(999, 0, 0, new byte[8]);
        var calls = 0;
        var ids = ensemble.GetAcceptedObservationIds((bundle, required) =>
        {
            if (++calls == 1)
            {
                Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
                Assert.True(ensemble.LastAdmission!.Accepted);
                return [staleId];
            }

            return new AcceptedModelStore(Path.Join(_directory, "ledger-read-revision-state.json")).ReadSpentAcceptanceIds(bundle, required);
        });
        Assert.Equal(2, calls);
        Assert.NotNull(ids);
        Assert.DoesNotContain(staleId, ids);
        Assert.NotEmpty(ids);
    }

    [Fact]
    public void RestoredNeuralSnapshotRemainsVisibleInDiagnosticsWithoutALiveNeuralTrainer()
    {
        var statePath = Path.Join(_directory, "snapshot-neural-state.json");
        using (var trained = Create("snapshot-neural"))
        {
            Assert.True(trained.TrainValidated(Examples(600, 401), Examples(400, 402), true, TestContext.Current.CancellationToken));
            Assert.True(trained.GetDiagnosticsSnapshot().NeuralShare > 0);
        }

        using var restored = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), neural: null, statePath: statePath, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });
        var diagnostics = restored.GetDiagnosticsSnapshot();
        Assert.True(diagnostics.NeuralEnabled);
        Assert.True(diagnostics.NeuralShare > 0);
        Assert.Equal(1, diagnostics.HeuristicShare + diagnostics.LearnedShare + diagnostics.NeuralShare, 12);
    }

    [Theory]
    [InlineData("empty-object")]
    [InlineData("Version")]
    [InlineData("ObservedTrainingIds")]
    [InlineData("IndependentAdmissionEnabled")]
    [InlineData("HeuristicFallbackRequired")]
    [InlineData("AcceptanceLedgerRequired")]
    [InlineData("AcceptedModelRevision")]
    [InlineData("LegacyModelSuppressed")]
    public void OmittedSafetyMetadataCannotRestoreLegacyInfluence(string omitted)
    {
        var scope = "missing-safety-" + omitted;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var legacy = LinearBundle(true, 1, DateTime.UtcNow);
        File.WriteAllText(Path.Join(_directory, scope + "-ml.json"), System.Text.Json.JsonSerializer.Serialize(legacy.Learned));
        File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(legacy.State));
        var metadata = new ModelTrainingAssessment { IndependentAdmissionEnabled = true, HeuristicFallbackRequired = true };
        var node = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(metadata))!.AsObject();
        if (omitted == "empty-object") node.Clear();
        else node.Remove(omitted);
        File.WriteAllText(statePath + ".assessment.json", node.ToJsonString());
        using var restarted = Create(scope);
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal("UnreadableAdmissionAssessment", restarted.LastAdmission!.Reason);
    }

    [Fact]
    public void DisposedAndConcurrentTrainingCannotStartASecondFitOrPublishAnotherModel()
    {
        using var ensemble = Create("concurrent-fit");
        var fit = Examples(200, 331);
        var holdout = Examples(100, 332);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        var refused = false;
        ensemble.SetSharedPredictionProvider(() =>
        {
            refused = !ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken);
            return null;
        });
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.True(refused);
        Assert.Equal(1, ensemble.GetDiagnosticsSnapshot().ModelRevision);
        ensemble.Dispose();
        Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void IndependentModeIgnoresLegacyOffsetsAndCohortFeedbackAndRedirectsPublicTraining()
    {
        using var ensemble = Create("compatibility-entry");
        var fit = Examples(200, 341);
        var holdout = Examples(100, 342);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var probe = fit[0].Features;
        var score = ensemble.Score(probe);
        Assert.Equal(score, ensemble.ScoreWithOffset(probe, .4));
        Assert.Equal(score, ensemble.ScoreWithOffset(probe, -.4));
        var midpoint = ensemble.SigmoidMidpointOffset;
        ensemble.ApplyCohortFeedback([], []);
        Assert.Equal(midpoint, ensemble.SigmoidMidpointOffset);
        Assert.False(ensemble.Train(fit, holdout, trainNeural: false));
        Assert.False(ensemble.LastAdmission!.Accepted);
        Assert.Equal(1, ensemble.GetDiagnosticsSnapshot().ModelRevision);
        Assert.Equal(score, ensemble.Score(probe));
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("null")]
    [InlineData("version")]
    [InlineData("identities")]
    public void UnreadableAssessmentCannotGrantLegacyInfluence(string damage)
    {
        var scope = "bad-assessment-" + damage;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var parameters = LinearBundle(true, 1, DateTime.UtcNow).Learned;
        File.WriteAllText(Path.Join(_directory, scope + "-ml.json"), System.Text.Json.JsonSerializer.Serialize(parameters));
        var path = statePath + ".assessment.json";
        var assessment = new ModelTrainingAssessment { Version = damage == "version" ? 99 : 1 };
        if (damage == "identities") assessment.ObservedTrainingIds = null!;
        File.WriteAllText(path, damage == "null" ? "null" : System.Text.Json.JsonSerializer.Serialize(assessment));
        if (damage == "oversized")
        {
            using var file = File.OpenWrite(path);
            file.SetLength(1024 * 1024 + 1);
        }

        using var ensemble = Create(scope);
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal("UnreadableAdmissionAssessment", ensemble.LastAdmission!.Reason);
    }

    [Fact]
    public void OlderAssessmentCannotSuppressANewerAcceptedCheckpoint()
    {
        var statePath = Path.Join(_directory, "older-journal-state.json");
        Assert.True(new AcceptedModelStore(statePath).Commit(LinearBundle(false, 2, DateTime.UtcNow)));
        var assessment = new ModelTrainingAssessment { AcceptedModelRevision = 1, HeuristicFallbackRequired = true, LegacyModelSuppressed = true };
        File.WriteAllText(statePath + ".assessment.json", System.Text.Json.JsonSerializer.Serialize(assessment));
        using var ensemble = Create("older-journal");
        Assert.Equal(2, ensemble.GetDiagnosticsSnapshot().ModelRevision);
        Assert.Equal(.75, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.False(ensemble.IsQualityGateFrozen);
    }

    [Fact]
    public void ConfigurationIdentityUsesExactCopiedValuesRatherThanAnEpsilon()
    {
        using var ensemble = Create("exact-configuration");
        var original = ensemble.CaptureEvaluationConfiguration();
        ensemble.Reconfigure(.3, .75, 1);
        Assert.Equal(original.Revision, ensemble.CaptureEvaluationConfiguration().Revision);
        ensemble.Reconfigure(.3, Math.BitIncrement(.75), 1);
        Assert.True(ensemble.CaptureEvaluationConfiguration().Revision > original.Revision);
        Assert.False(ScoringHelper.SameConfigurationValue(.75, Math.BitIncrement(.75)));
    }

    [Theory]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, true)]
    [InlineData(double.NegativeInfinity, false)]
    public void HistoricalCalibrationRejectsNaNReferencesButAllowsTheUnknownChallengerSentinel(double referenceLoss, bool selected)
    {
        using var ensemble = Create("calibration-reference");
        var original = LinearBundle(false, 1, DateTime.UtcNow);
        var bad = LinearBundle(true, 2, DateTime.UtcNow);
        var heuristic = ensemble.HeuristicStrategy;
        var learned = new LearnedScoringStrategy.PredictionSnapshot(bad.Learned);
        var incumbent = new AcceptedPrediction(heuristic, learned, null, bad.Mixture, bad.NeuralCap);
        var calibration = Examples(200, 381);
        foreach (var row in calibration) row.Features.CombinedCriticScore = row.Label;
        var flags = System.Reflection.BindingFlags.NonPublic;
        var contextType = typeof(EnsembleScoringStrategy).GetNestedType("RestorationContext", flags)!;
        var context = Activator.CreateInstance(contextType, [calibration, Array.Empty<TrainingExample>(), incumbent, 1.0, DateTime.UtcNow, referenceLoss, learned, ensemble.CaptureEvaluationConfiguration()])!;
        var heuristicType = typeof(EnsembleScoringStrategy).GetNestedType("PenalizedPredictor", flags)!;
        var penalized = Activator.CreateInstance(heuristicType, [heuristic, 1.0])!;
        var incumbentType = typeof(EnsembleScoringStrategy).GetNestedType("PinnedMixturePredictor", flags)!;
        var current = Activator.CreateInstance(incumbentType, [incumbent, .75, 1.0])!;
        var method = typeof(EnsembleScoringStrategy).GetMethod("CalibrateHistoricalCandidate", flags | System.Reflection.BindingFlags.Instance)!;
        var candidate = method.Invoke(ensemble, [original, context, penalized, current]);
        Assert.Equal(selected, candidate is not null);
        var retainedWeights = (double[])original.Learned.Weights.Clone();
        foreach (var row in calibration) row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        Assert.Null(method.Invoke(ensemble, [original, context, penalized, current]));
        Assert.Equal(0, original.FeatureDerivationVersion);
        Assert.Equal(retainedWeights, original.Learned.Weights);
    }

    [Fact]
    public void ValidationAdaptersExposeConsistentMetadataAndPinnedMarginalExplanations()
    {
        var source = new LearnedScoringStrategy().CapturePredictionSnapshot();
        var feature = new CandidateFeatures { GenreSimilarity = .1, CombinedCriticScore = .8, RecencyScore = .7 };
        var type = typeof(EnsembleScoringStrategy).GetNestedType("PenalizedPredictor", System.Reflection.BindingFlags.NonPublic)!;
        var adapter = (IScoringStrategy)Activator.CreateInstance(type, [source, .2])!;
        Assert.Equal(source.Name, adapter.Name);
        Assert.Equal(source.NameKey, adapter.NameKey);
        Assert.Equal(adapter.Score(feature), adapter.ScoreWithExplanation(feature).FinalScore);
        var prediction = new AcceptedPrediction(new HeuristicScoringStrategy(genrePenaltyFloor: 1), source, null, new AdmissionMixture(.5, 0), 0);
        type = typeof(EnsembleScoringStrategy).GetNestedType("PinnedMixturePredictor", System.Reflection.BindingFlags.NonPublic)!;
        adapter = (IScoringStrategy)Activator.CreateInstance(type, [prediction, .75, .2])!;
        Assert.Equal("Pinned incumbent", adapter.Name);
        Assert.Equal("strategyEnsemble", adapter.NameKey);
        Assert.Equal(prediction.Score(feature, .75, .2), adapter.Score(feature));
        Assert.Equal(adapter.Score(feature), adapter.ScoreWithExplanation(feature).FinalScore);
    }

    [Fact]
    public void CheckpointFailureDoesNotPublishTheApprovedCandidate()
    {
        using var ensemble = Create("write-failure");
        var probes = Examples(24, 43).Select(row => row.Features).ToArray();
        var heuristic = new HeuristicScoringStrategy(genrePenaltyFloor: 1);
        Directory.CreateDirectory(AcceptedModelStore.GetBundlePath(Path.Join(_directory, "write-failure-state.json"))!);
        Assert.True(ensemble.TrainValidated(Examples(600, 41), Examples(400, 42), true, TestContext.Current.CancellationToken));
        Assert.Equal("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
        Assert.Equal(probes.Select(heuristic.Score).ToArray(), probes.Select(ensemble.Score).ToArray());
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Fact]
    public void CallerCancellationAndOverlappingTitlesCannotChangeTheActiveVersion()
    {
        using var ensemble = Create("cancel");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var rows = Examples(80, 51);
        Assert.Throws<OperationCanceledException>(() => ensemble.TrainValidated(rows, [], true, cancellation.Token));
        Assert.Throws<ArgumentException>(() => ensemble.TrainValidated(rows, rows, true, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(Path.Join(_directory, "cancel-state.json"))!));
    }

    [Fact]
    public void AConfigurationCeilingReductionNeverRaisesATinyOrNeuralOnlyMix()
    {
        var learned = new LearnedScoringStrategy();
        using var neural = new NeuralScoringStrategy();
        var h = new HeuristicScoringStrategy(genrePenaltyFloor: 1);
        var tiny = new AcceptedPrediction(h, learned.CapturePredictionSnapshot(), neural.CapturePredictionSnapshot(), new AdmissionMixture(1e-9, 1e-9), .3);
        Assert.Equal(2e-9, tiny.Resolve(.75).Alpha);
        var neuralOnly = new AcceptedPrediction(h, learned.CapturePredictionSnapshot(), neural.CapturePredictionSnapshot(), new AdmissionMixture(0, .3), .3);
        Assert.Equal(.08, neuralOnly.Resolve(.2).Neural, 12);
        Assert.Equal(0, neuralOnly.Resolve(0).Alpha);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(1000)]
    [InlineData(20, "revision")]
    [InlineData(20, "legacy")]
    public void HistoricalModelIsRestoredOnlyAfterFreshIndependentEvidenceAndKeepsOldTrainingDate(int spentTitles, string? rollbackRetirement = null)
    {
        var statePath = Path.Join(_directory, "history-state.json");
        var store = new AcceptedModelStore(statePath);
        var older = LinearBundle(inverted: false, revision: rollbackRetirement is null ? 1 : 40, rollbackRetirement is null ? DateTime.UtcNow.AddHours(-2) : DateTime.UtcNow.AddDays(2));
        var newer = LinearBundle(inverted: true, revision: 2, DateTime.UtcNow.AddHours(-1));
        newer.AcceptanceObservationIds = Enumerable.Range(1, spentTitles).Select(value => new Guid(value, 12, 0, new byte[8])).ToArray();
        Assert.True(store.Commit(older));
        var oldBytes = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        Assert.True(store.Commit(newer));
        if (rollbackRetirement is not null)
        {
            File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath) + ".history.1.json", System.Text.Json.JsonSerializer.Serialize(LinearBundle(true, 60, DateTime.UtcNow.AddDays(3))));
            File.WriteAllText(statePath + ".assessment.json", System.Text.Json.JsonSerializer.Serialize(new ModelTrainingAssessment
            {
                ModelRetired = true, RetiredAtUtc = DateTime.UtcNow.AddDays(4),
                RetiredThroughModelRevision = rollbackRetirement == "revision" ? 60 : null,
                HighestSeenAcceptedModelRevision = 2, IndependentAdmissionEnabled = true, AcceptanceLedgerRequired = true
            }));
        }

        using var ensemble = Create("history");
        var fit = Examples(600, 71);
        var holdout = Examples(400, 72);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }
        foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("HistoricalModelRestoredOnNewEvidence", ensemble.LastAdmission!.Reason);
        var restored = store.Read()!;
        Assert.Equal(rollbackRetirement is null ? 3 : 61, restored.Revision);
        Assert.Equal(older.Revision, restored.RestoredFromRevision);
        Assert.Equal(older.TrainedAtUtc, restored.TrainedAtUtc);
        Assert.Equal(older.Learned.Weights, restored.Learned.Weights);
        Assert.True(restored.Utility!.LowerIncumbentImprovement > 0);
        Assert.True(store.ReadSpentAcceptanceIds(restored).Count > spentTitles);
        Assert.Equal(restored.AcceptanceObservationIds.Order(), ensemble.LastAdmission.ExaminedObservationIds.Order());
        using (var restarted = Create("history"))
        {
            Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
            Assert.True(restarted.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
            Assert.Equal(older.TrainedAtUtc, store.Read()!.TrainedAtUtc);
        }

        if (rollbackRetirement is not null)
        {
            Assert.True(restored.PublishedAtUtc < restored.TrainedAtUtc);
            Assert.Equal(60, EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.RetiredThroughModelRevision);
            File.WriteAllBytes(AcceptedModelStore.GetBundlePath(statePath)!, oldBytes);
            using var copiedBack = Create("history");
            Assert.Equal(0, copiedBack.GetDiagnosticsSnapshot().EffectiveAlpha);
        }
    }

    [Fact]
    public void FreshHistoricalApprovalClearsLegacySuppressionButKeepsSpentWithdrawalEvidence()
    {
        var statePath = Path.Join(_directory, "suppressed-history-state.json");
        var legacy = LinearBundle(true, 1, DateTime.UtcNow.AddHours(-1));
        File.WriteAllText(Path.Join(_directory, "suppressed-history-ml.json"), System.Text.Json.JsonSerializer.Serialize(legacy.Learned));
        File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(legacy.State));
        using var ensemble = Create("suppressed-history");
        var fit = Examples(600, 351);
        var holdout = Examples(200, 352);
        foreach (var row in fit)
        {
            row.Features.CombinedCriticScore = row.Label;
            row.Label = .85 - row.Label;
        }

        foreach (var row in holdout) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("LegacyModelWithdrawnOnNewEvidence", ensemble.LastAdmission!.Reason);
        var suppressed = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
        Assert.True(suppressed.LegacyModelSuppressed);
        var store = new AcceptedModelStore(statePath);
        var historical = LinearBundle(false, 1, DateTime.UtcNow.AddHours(-2));
        File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath) + ".history.0.json", System.Text.Json.JsonSerializer.Serialize(historical));
        var fresh = Examples(400, 354);
        foreach (var row in fresh) row.Features.CombinedCriticScore = row.Label;
        Assert.True(ensemble.TrainValidated(fit, fresh, false, TestContext.Current.CancellationToken));
        Assert.Equal("HistoricalModelRestoredOnNewEvidence", ensemble.LastAdmission!.Reason);
        var restored = store.Read()!;
        var assessment = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
        Assert.False(assessment.LegacyModelSuppressed);
        Assert.Empty(assessment.LegacyWithdrawalObservationIds);
        Assert.Null(assessment.LegacyWithdrawalUtility);
        Assert.True(store.ReadSpentAcceptanceIds(restored).IsSupersetOf(suppressed.LegacyWithdrawalObservationIds));
        using var restarted = Create("suppressed-history");
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
        Assert.True(restarted.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
        Assert.Equal(ensemble.Score(fresh[0].Features), restarted.Score(fresh[0].Features));
    }

    [Theory]
    [InlineData(.95)]
    [InlineData(.55)]
    public void RetainedPersonalLearnedCanAdmitAUsableNeuralPriorWithoutPublishingTheBadLinearFit(double neuralScore)
    {
        var scope = "retained-neural-" + neuralScore.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var statePath = Path.Join(_directory, scope + "-state.json");
        var store = new AcceptedModelStore(statePath);
        var original = ProvisionalConstantBundle();
        Assert.True(store.Commit(original));
        WriteWorkingProvisionalAssessment(statePath, original);
        var calibration = ConstantExamples(100, 611, .85);
        var prior = ConstantNeural(neuralScore);
        using (var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), statePath: statePath, ownsNeural: false, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 }))
        {
            personal.SetPinnedNeuralTrainingPrior(prior);
            Assert.True(personal.TrainValidated(ConstantExamples(300, 612, .05), calibration, false, TestContext.Current.CancellationToken));
            var current = store.Read()!;
            Assert.InRange(current.Mixture.Beta, EnsembleScoringStrategy.NeuralPerUserBetaFloor, EnsembleScoringStrategy.NeuralMaxBetaFraction);
            Assert.True(current.Mixture.Neural > 0);
            Assert.Equal(original.Learned.Weights, current.Learned.Weights);
            Assert.Equal(original.Learned.Bias, current.Learned.Bias);
            Assert.Equal(original.Learned.TrainingGeneration, current.Learned.TrainingGeneration);
            Assert.Equal(original.TrainedAtUtc, current.TrainedAtUtc);
            Assert.Equal(prior.ExportParameters().BiasOutput, current.Neural!.BiasOutput);
            Assert.True(current.IsProvisional);
            Assert.Null(current.Utility);
            Assert.Empty(personal.GetAcceptedObservationIds()!);
            Assert.False(personal.IsQualityGateFrozen);
        }

        using var restarted = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), statePath: statePath, ownsNeural: false, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });
        restarted.SetPinnedNeuralTrainingPrior(prior);
        var bytes = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        Assert.False(restarted.TrainValidated(ConstantExamples(300, 612, .05), calibration, false, TestContext.Current.CancellationToken));
        Assert.Equal(bytes, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        Assert.InRange(restarted.GetDiagnosticsSnapshot().EffectiveNeuralBeta, .12, .4);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("untrained")]
    [InlineData("bad-quality")]
    [InlineData("corrupt")]
    public void NeuralMinimumNeverForcesAnUnavailableOrUnusablePriorIntoRetainedPersonalParameters(string failure)
    {
        var scope = "retained-neural-unusable-" + failure;
        var statePath = Path.Join(_directory, scope + "-state.json");
        var store = new AcceptedModelStore(statePath);
        var original = ProvisionalConstantBundle();
        Assert.True(store.Commit(original));
        WriteWorkingProvisionalAssessment(statePath, original);
        var data = ConstantNeural(failure == "bad-quality" ? .05 : .95).ExportParameters();
        if (failure == "untrained") data.TrainingGeneration = 0;
        if (failure == "corrupt") data.BiasOutput = double.NaN;
        using var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), statePath: statePath, ownsNeural: false, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });
        personal.SetPinnedNeuralTrainingPrior(failure == "missing" ? null : new NeuralScoringStrategy.PredictionSnapshot(data));
        Assert.True(personal.TrainValidated(ConstantExamples(300, 622, .05), ConstantExamples(100, 621, .85), false, TestContext.Current.CancellationToken));
        var retained = store.Read()!;
        Assert.Equal(0, retained.Mixture.Neural);
        Assert.Equal(original.Learned.Weights, retained.Learned.Weights);
        Assert.Equal(original.Learned.Bias, retained.Learned.Bias);
        Assert.Equal(original.TrainedAtUtc, retained.TrainedAtUtc);
        Assert.Empty(personal.GetAcceptedObservationIds()!);
    }

    [Theory]
    [InlineData(false, .08)]
    [InlineData(false, .12)]
    [InlineData(false, .2)]
    [InlineData(false, .4)]
    [InlineData(true, .08)]
    [InlineData(true, .12)]
    [InlineData(true, .2)]
    [InlineData(true, .4)]
    public void HealthyRetainedNeuralCannotDecayBelowItsNormalMinimumOnABadLinearRefresh(bool ownsNeural, double beta)
    {
        var statePath = Path.Join(_directory, "retained-neural-floor-state.json");
        var original = ProvisionalConstantBundle(beta);
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(original));
        WriteWorkingProvisionalAssessment(statePath, original);
        using var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), statePath: statePath, ownsNeural: ownsNeural, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });
        personal.SetPinnedNeuralTrainingPrior(null);
        Assert.True(personal.TrainValidated(ConstantExamples(300, 632, .05), ConstantExamples(100, 631, .85), false, TestContext.Current.CancellationToken));
        var retained = store.Read()!;
        Assert.NotEqual("CheckpointCommitFailed", personal.LastAdmission!.Reason);
        Assert.InRange(retained.Mixture.Beta, .12, .4);
        Assert.Equal(original.Neural!.BiasOutput, retained.Neural!.BiasOutput);
        Assert.Equal(original.Neural.TrainingGeneration, retained.Neural.TrainingGeneration);
        Assert.Equal(original.Learned.Weights, retained.Learned.Weights);
        Assert.Equal(original.TrainedAtUtc, retained.TrainedAtUtc);
    }

    [Fact]
    public void RetentionWithPinnedMissingNeuralCannotReactivateDormantCoordinates()
    {
        var statePath = Path.Join(_directory, "retained-dormant-neural-state.json");
        var original = ProvisionalConstantBundle();
        original.Neural = ConstantNeural(.95).ExportParameters();
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(original));
        WriteWorkingProvisionalAssessment(statePath, original);
        using var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), statePath: statePath, ownsNeural: false, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });
        personal.SetPinnedNeuralTrainingPrior(null);
        Assert.True(personal.TrainValidated(ConstantExamples(300, 642, .05), ConstantExamples(100, 641, .85), false, TestContext.Current.CancellationToken));
        Assert.Equal(0, store.Read()!.Mixture.Neural);
        Assert.Null(personal.GetAcceptedNeuralPrediction());
    }

    [Theory]
    [InlineData(.08)]
    [InlineData(.2)]
    public void WorseNeuralPriorCannotReplaceAlreadyParticipatingGoodNeuralParameters(double beta)
    {
        var statePath = Path.Join(_directory, "retained-good-neural-state.json");
        var original = ProvisionalConstantBundle(beta);
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(original));
        WriteWorkingProvisionalAssessment(statePath, original);
        using var personal = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), statePath: statePath, ownsNeural: false, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });
        personal.SetPinnedNeuralTrainingPrior(ConstantNeural(.55));
        Assert.True(personal.TrainValidated(ConstantExamples(300, 652, .05), ConstantExamples(100, 651, .85), false, TestContext.Current.CancellationToken));
        var retained = store.Read()!;
        Assert.Equal(original.Neural!.BiasOutput, retained.Neural!.BiasOutput);
        Assert.Equal(original.Neural.TrainingGeneration, retained.Neural.TrainingGeneration);
        Assert.Equal(original.Learned.Weights, retained.Learned.Weights);
        Assert.InRange(retained.Mixture.Beta, .12, .4);
        Assert.Equal(original.TrainedAtUtc, retained.TrainedAtUtc);
    }

    [Fact]
    public void RejectedInitialInputsCannotEscapeIntoAGlobalStartingPrior()
    {
        using var global = Create("rejected-starting-prior-global");
        Assert.True(global.TrainValidated(ConstantExamples(300, 681, .85), ConstantExamples(100, 682, .85), true, TestContext.Current.CancellationToken));
        Assert.NotNull(global.GetOperatingPrior());
        using var personal = Create("rejected-starting-prior-personal");
        var fit = Examples(200, 471);
        var holdout = Examples(400, 472);
        foreach (var row in fit.Concat(holdout)) row.Features.CombinedCriticScore = row.Label;
        foreach (var row in holdout.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0)) row.Label = .85 - row.Label;
        Assert.True(personal.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("RejectedIndependentUtility", personal.LastAdmission!.Reason);
        var before = holdout.Select(row => personal.Score(row.Features)).ToArray();
        personal.InitializeOperatingPrior(global.GetOperatingPrior());
        Assert.Equal(0, personal.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(before, holdout.Select(row => personal.Score(row.Features)).ToArray());
    }

    [Fact]
    public void ALocallyTrainedNeuralRefreshRetainingLearnedWeightsHasAnHonestNewComponentTrainingTime()
    {
        var statePath = Path.Join(_directory, "owned-neural-retention-state.json");
        var original = ProvisionalConstantBundle();
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(original));
        WriteWorkingProvisionalAssessment(statePath, original);
        using var owned = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), new NeuralScoringStrategy(), statePath, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });
        var fit = Examples(600, 691);
        var holdout = Examples(100, 692).Where(row => row.Label > .5).ToArray();
        foreach (var row in fit.Concat(holdout))
        {
            row.Features.GenreSimilarity = .1;
            row.Features.CombinedCriticScore = .1;
        }

        Assert.True(owned.TrainValidated(fit, holdout, true, TestContext.Current.CancellationToken));
        var retained = store.Read()!;
        Assert.Equal(original.Learned.Weights, retained.Learned.Weights);
        Assert.Equal(original.Learned.TrainingGeneration, retained.Learned.TrainingGeneration);
        Assert.True(retained.Neural!.TrainingGeneration > 0);
        Assert.True(retained.Mixture.Neural > 0);
        Assert.True(retained.TrainedAtUtc > original.TrainedAtUtc);
        Assert.True(DateTime.Parse(retained.State.UpdatedAt, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime() > original.TrainedAtUtc);
        Assert.False(owned.LastAdmission!.Accepted);
        Assert.Null(retained.Utility);
    }

    [Fact]
    public void AcceptanceBlockProgressSurvivesRestartWithoutSpendingUnsupportedPrefixTitles()
    {
        var scope = "acceptance-prefix-progress";
        var statePath = Path.Join(_directory, scope + "-state.json");
        var fit = Examples(600, 811);
        var calibration = Examples(300, 812).Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var acceptance = Examples(12000, 813).Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0)
            .OrderBy(row => row.ObservationId).Take(5000).ToArray();
        Assert.Equal(5000, acceptance.Length);
        foreach (var row in fit.Concat(calibration)) row.Features.CombinedCriticScore = row.Label;
        for (var i = 0; i < acceptance.Length; i++)
        {
            acceptance[i].Label = i < 4096 || i % 2 == 0 ? .85 : 0;
            acceptance[i].Features.CombinedCriticScore = acceptance[i].Label;
        }

        var holdout = calibration.Concat(acceptance).ToArray();
        using (var first = Create(scope))
        {
            first.SetPinnedNeuralTrainingPrior(null);
            Assert.True(first.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Empty(first.GetAcceptedObservationIds()!);
        }

        using var journal = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statePath + ".assessment.json"));
        Assert.True(journal.RootElement.GetProperty(nameof(ModelTrainingAssessment.AcceptanceBlockCursor)).GetInt64() > 0);
        using var restarted = Create(scope);
        restarted.SetPinnedNeuralTrainingPrior(null);
        Assert.True(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.NotNull(restarted.LastAdmission!.Utility.CandidateLoss);
        Assert.True(restarted.GetAcceptedObservationIds()!.Length > 0);
        Assert.Contains(restarted.GetAcceptedObservationIds()!, id => acceptance.Skip(4096).Any(row => row.ObservationId == id));
    }

    [Fact]
    public async Task DisposalWaitsForTheAtomicPublicationLock()
    {
        using var ensemble = Create("disposal-publication-lock");
        var gate = (System.Threading.Lock)typeof(EnsembleScoringStrategy).GetField("_syncRoot", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ensemble)!;
        using var entered = new System.Threading.ManualResetEventSlim();
        using var completed = new System.Threading.ManualResetEventSlim();
        Task disposal;
        lock (gate)
        {
            disposal = Task.Run(() => { entered.Set(); ensemble.Dispose(); completed.Set(); }, TestContext.Current.CancellationToken);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.False(completed.Wait(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        }

        await disposal.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(ensemble.TrainValidated(Examples(300, 825), Examples(100, 826), false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DisposalDuringCandidatePreparationCannotRecreateAnAssessmentOrModel()
    {
        var scope = "disposed-before-admission";
        var statePath = Path.Join(_directory, scope + "-state.json");
        using var ensemble = Create(scope);
        ensemble.SetSharedPredictionProvider(() => { ensemble.Dispose(); return null; });
        ensemble.TrainValidated(Examples(300, 821), Examples(100, 822), false, TestContext.Current.CancellationToken);

        Assert.False(File.Exists(statePath + ".assessment.json"));
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
        Assert.False(ensemble.TrainValidated(Examples(300, 823), Examples(100, 824), false, TestContext.Current.CancellationToken));
    }

    private static void WriteWorkingProvisionalAssessment(string statePath, AcceptedModelBundle bundle)
        => File.WriteAllText(statePath + ".assessment.json", System.Text.Json.JsonSerializer.Serialize(new ModelTrainingAssessment
        {
            AcceptedModelRevision = bundle.Revision,
            IndependentAdmissionEnabled = true,
            AcceptanceLedgerRequired = true,
            ObservedTrainingIds = bundle.State.ObservedTrainingIds ?? throw new InvalidOperationException("A working fixture requires observed training identities."),
            TrainingExampleCount = bundle.State.TrainingExampleCount
        }));

    private static CandidateFeatures ConstantFeatures() => new()
    {
        GenreSimilarity = .1, CombinedCriticScore = .1, RecencyScore = .1, YearProximityScore = .1
    };

    private static TrainingExample[] ConstantExamples(int count, int seed, double label)
        => Examples(count, seed).Select(row => { row.Features = ConstantFeatures(); row.Label = label; return row; }).ToArray();

    private static NeuralScoringStrategy.PredictionSnapshot ConstantNeural(double score) => new(new NeuralScoringStrategy.NeuralWeightsData
    {
        Version = 6, TrainingGeneration = 6, BiasOutput = Math.Log(score / (1 - score)),
        WeightsIH = new double[NeuralScoringStrategy.Hidden1Size * CandidateFeatures.FeatureCount],
        BiasH1 = new double[NeuralScoringStrategy.Hidden1Size],
        WeightsH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size],
        BiasH2 = new double[NeuralScoringStrategy.Hidden2Size],
        WeightsH2H3 = new double[NeuralScoringStrategy.Hidden3Size * NeuralScoringStrategy.Hidden2Size],
        BiasH3 = new double[NeuralScoringStrategy.Hidden3Size],
        WeightsH3H4 = new double[NeuralScoringStrategy.Hidden4Size * NeuralScoringStrategy.Hidden3Size],
        BiasH4 = new double[NeuralScoringStrategy.Hidden4Size],
        WeightsH4O = new double[NeuralScoringStrategy.Hidden4Size]
    });

    private static AcceptedModelBundle ProvisionalConstantBundle(double beta = 0)
    {
        var neural = Math.Min(.3, .75 * beta);
        var learned = .75 - neural;
        if (learned + neural > .75) learned = Math.BitDecrement(learned);
        var mixture = new AdmissionMixture(learned, neural);
        var heuristic = new HeuristicScoringStrategy(genrePenaltyFloor: 1).Score(ConstantFeatures());
        var score = (1 - mixture.Alpha) * heuristic + mixture.Learned * .85 + mixture.Neural * .95;
        var trainedAt = new DateTime(2026, 11, 12, 0, 0, 0, DateTimeKind.Utc);
        return new AcceptedModelBundle
        {
            Version = 2, IsProvisional = true, Revision = 1, TrainedAtUtc = trainedAt,
            AlphaCap = .75, NeuralCap = .3, Mixture = mixture,
            CalibrationLoss = Math.Pow(score - .85, 2), CalibrationTitleCount = 20,
            OperatingInputDigest = new string('A', 64),
            Learned = new LearnedScoringStrategy.WeightsData { Version = 6, TrainingGeneration = 5, Weights = new double[CandidateFeatures.FeatureCount], Bias = .85 },
            Neural = beta > 0 ? ConstantNeural(.95).ExportParameters() : null,
            State = new EnsembleScoringStrategy.EnsembleStateData
            {
                Alpha = .75, NeuralBeta = beta, TrainingExampleCount = 300,
                ObservedTrainingIds = Examples(300, 610).Select(row => row.ObservationId).ToArray(),
                UpdatedAt = trainedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            }
        };
    }

    private static AcceptedModelBundle LinearBundle(bool inverted, long revision, DateTime trainedAt)
    {
        var weights = new double[CandidateFeatures.FeatureCount];
        weights[(int)FeatureIndex.CombinedCriticScore] = inverted ? -1 : 1;
        return new AcceptedModelBundle
        {
            Learned = new LearnedScoringStrategy.WeightsData { Version = 6, Weights = weights, Bias = inverted ? .85 : 0, TrainingGeneration = 1 },
            Mixture = new AdmissionMixture(.75, 0),
            AlphaCap = .75,
            NeuralCap = .3,
            Revision = revision,
            TrainedAtUtc = trainedAt,
            AcceptanceObservationIds = Enumerable.Range(1, 20).Select(value => new Guid(value, 12, 0, new byte[8])).ToArray(),
            Utility = new AdmissionUtility(.02, 1, .02, null, null),
            State = new EnsembleScoringStrategy.EnsembleStateData { Alpha = .75, NeuralBeta = 0, QualityGateFrozen = false }
        };
    }

    private static CandidateFeatures ArchiveChoiceFeatures(bool chosen)
        => new() { GenreSimilarity = chosen ? .1 : .9, TagSimilarity = chosen ? 1 : 0, HasGenreEvidence = true, CombinedCriticScore = .8, RecencyScore = .5 };

    private static TrainingExample ArchivedHeldChoice(Guid user, DateTime now, bool acceptance, bool positive)
    {
        Guid id;
        do { id = Guid.NewGuid(); } while (((SHA256.HashData(id.ToByteArray())[0] & 1) != 0) != acceptance);
        var features = ArchiveChoiceFeatures(true);
        if (!acceptance) features.RecencyScore = positive ? .85 : 0;
        var row = new TrainingExample
        {
            UserId = user, ObservationId = id, HasStableObservationId = true, IsObserved = true,
            Features = features, GeneratedAtUtc = now.AddDays(-3), Label = positive ? .85 : 0,
            PredictionAtUtc = now.AddDays(-3), OutcomeAtUtc = now.AddDays(-2),
            CompletionProofVersion = positive ? 1 : 0,
            HasRecommendationUtilityProof = positive, ChoiceProofVersion = positive ? 1 : 0
        };
        if (positive)
        {
            row.Choice = new RecommendationChoiceEvidence
            {
                ChosenObservationId = id, ChosenFeatures = features.Copy(), RecommendedAtUtc = now.AddDays(-3),
                AvailableAtUtc = now.AddDays(-10), ChosenAtUtc = now.AddDays(-2),
                Alternatives = [new(Guid.NewGuid(), ArchiveChoiceFeatures(false))]
            };
        }

        return row;
    }

    private EnsembleScoringStrategy Create(string scope)
        => new(new LearnedScoringStrategy(Path.Join(_directory, scope + "-ml.json")),
            new HeuristicScoringStrategy(genrePenaltyFloor: 1), new NeuralScoringStrategy(),
            statePath: Path.Join(_directory, scope + "-state.json"), blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });

    private static TrainingExample[] Examples(int count, int seed)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, count).Select(index =>
        {
            var a = random.Next(2) == 0;
            var b = random.Next(2) == 0;
            return new TrainingExample
            {
                Features = new CandidateFeatures
                {
                    GenreSimilarity = .8,
                    CombinedCriticScore = .8,
                    RecencyScore = a ? .9 : .1,
                    YearProximityScore = b ? .9 : .1,
                    GenreCount = 2
                },
                Label = a != b ? .85 : 0,
                ObservationId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(seed + ":" + index)).AsSpan(0, 16)),
                HasStableObservationId = true,
                GeneratedAtUtc = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            };
        }).ToArray();
    }
}
