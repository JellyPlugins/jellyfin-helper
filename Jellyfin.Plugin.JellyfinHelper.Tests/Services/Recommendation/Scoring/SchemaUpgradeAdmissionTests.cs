using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Schema-only refits never load old predictors or discard independent evidence and recovery receipts.</summary>
public sealed class SchemaUpgradeAdmissionTests : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "jfh-schema-upgrade-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime ReferenceTime = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid User = new(123, 4, 5, new byte[8]);

    public SchemaUpgradeAdmissionTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void IntactProvisionalSchemaChangeRequiresFreshV6FittingButNotCorruptionRecovery()
    {
        var statePath = Path.Join(_directory, "ensemble.json");
        var fit = Rows(520, 1);
        var holdout = Holdout();
        var old = PreviousBundle(fit);
        WritePreviousSnapshot(statePath, old);
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var ledgerPath = AcceptedModelStore.GetLedgerPath(statePath)!;
        var before = File.ReadAllBytes(bundlePath);
        var ledger = File.ReadAllBytes(ledgerPath);
        var assessmentBytes = File.ReadAllBytes(statePath + ".assessment.json");
        using (var loaded = Create(statePath))
        {
            Assert.Equal(0, loaded.GetDiagnosticsSnapshot().EffectiveAlpha);
            Assert.Equal(520, loaded.TrainingExampleCount);
            Assert.False(loaded.LearnedStrategy.HasOwnWeights);
            Assert.Equal(before, File.ReadAllBytes(bundlePath));
            Assert.Equal(ledger, File.ReadAllBytes(ledgerPath));
            Assert.Equal(assessmentBytes, File.ReadAllBytes(statePath + ".assessment.json"));
            Assert.Null(loaded.GetAcceptedNeuralPrediction());
            Assert.Equal(new HeuristicScoringStrategy(1).Score(fit[0].Features), loaded.Score(fit[0].Features));
            Assert.True(loaded.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Equal("Provisional", loaded.GetDiagnosticsSnapshot().ValidationLevel);
            Assert.False(loaded.LastAdmission!.Accepted);
            var fresh = Assert.IsType<AcceptedModelBundle>(new AcceptedModelStore(statePath).Read());
            Assert.Equal(6, fresh.Learned.Version);
            Assert.Equal(41, fresh.Learned.Weights.Length);
            Assert.Equal(9, fresh.Revision);
            Assert.Null(fresh.Neural); // An incompatible old shared network cannot be borrowed.
            Assert.Equal(old.AcceptanceObservationIds.Order(), loaded.GetAcceptedObservationIds()!.Order());
        }

        using var restarted = Create(statePath);
        Assert.Equal("Provisional", restarted.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.Equal(9, restarted.GetDiagnosticsSnapshot().ModelRevision);
        Assert.Equal(old.AcceptanceObservationIds.Order(), restarted.GetAcceptedObservationIds()!.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void V5PublicationBeforeFittingIsWarnedAndNeverReportedAsExpectedReplacement(bool invalid)
    {
        var path = Path.Join(_directory, "publication-warning.json");
        var bundle = PreviousBundle(Rows(520, 1));
        bundle.PublishedAtUtc = invalid ? bundle.TrainedAtUtc.AddSeconds(-1) : bundle.TrainedAtUtc;
        WritePreviousSnapshot(path, bundle);
        var bytes = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(path)!);
        var logger = new Mock<ILogger>();
        logger.Setup(log => log.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        Assert.Null(new AcceptedModelStore(path, logger.Object).Read(out var superseded));
        Assert.Equal(!invalid, superseded is not null);
        logger.Verify(log => log.Log(invalid ? LogLevel.Warning : LogLevel.Information, It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(), It.Is<Exception?>(exception => exception == null),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        Assert.Equal(bytes, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(path)!));
    }

    [Fact]
    public void AssessmentWriteFailuresDoNotExportTheirStructuredExceptions()
    {
        const string sentinel = "PRIVATE_ASSESSMENT_PAYLOAD";
        var logger = new Mock<ILogger>();
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), statePath: Path.Join(_directory, "privacy.json"), logger: logger.Object)
        {
            AssessmentWriter = (_, _) => throw new IOException(sentinel)
        };
        typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(ensemble, [DateTime.UtcNow]);
        var entry = Assert.Single(logger.Invocations, invocation => invocation.Method.Name == "Log");
        Assert.Null(entry.Arguments[3]);
        var logged = Assert.IsType<string>(Assert.IsType<object>(entry.Arguments[2], exactMatch: false).ToString());
        Assert.DoesNotContain(sentinel, logged, StringComparison.Ordinal);
        Assert.Contains("HResult", logged, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ParameterPersistenceFailuresDoNotExportPrivatePathsOrExceptions(bool neural, bool save)
    {
        const string sentinel = "PRIVATE_PARAMETER_PAYLOAD";
        var path = Path.Join(_directory, sentinel + ".json");
        if (save) Directory.CreateDirectory(path);
        else File.WriteAllText(path, "{" + sentinel);
        var logger = new Mock<ILogger>();
        if (neural)
        {
            using var strategy = new NeuralScoringStrategy(path, logger.Object);
            if (save) Assert.True(strategy.Train(CurrentRows(30, 4)));
        }
        else
        {
            var strategy = new LearnedScoringStrategy(path, logger.Object);
            if (save) Assert.True(strategy.Train(CurrentRows(12, 4)));
        }
        var entry = Assert.Single(logger.Invocations, invocation => invocation.Method.Name == "Log");
        Assert.Null(entry.Arguments[3]);
        var logged = Assert.IsType<string>(Assert.IsType<object>(entry.Arguments[2], exactMatch: false).ToString());
        Assert.DoesNotContain(sentinel, logged, StringComparison.Ordinal);
        Assert.Contains("HResult", logged, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssessmentReadAndReservationFailuresKeepExceptionPayloadsPrivate(bool reserve)
    {
        const string sentinel = "PRIVATE_RESERVATION_PAYLOAD";
        var statePath = Path.Join(_directory, sentinel + ".json");
        if (reserve) Directory.CreateDirectory(statePath + ".assessment.json");
        else File.WriteAllText(statePath + ".assessment.json", "{" + sentinel);
        var logger = new Mock<ILogger>();
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), statePath: statePath, logger: logger.Object);
        if (reserve)
        {
            var reservation = typeof(EnsembleScoringStrategy).GetMethod("ReserveAcceptanceEvidence", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.Equal("CheckpointCommitFailed", reservation.Invoke(ensemble, [new[] { Guid.NewGuid() }, ensemble.CaptureEvaluationConfiguration(), new HashSet<Guid>(), new string('A', 64)]));
        }
        var entries = logger.Invocations.Where(invocation => invocation.Method.Name == "Log").ToArray();
        Assert.NotEmpty(entries);
        Assert.All(entries, entry =>
        {
            Assert.Null(entry.Arguments[3]);
            var logged = Assert.IsType<string>(Assert.IsType<object>(entry.Arguments[2], exactMatch: false).ToString());
            Assert.DoesNotContain(sentinel, logged, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ProvisionalServingDoesNotEraseAvailableIndependentAcceptanceTitles()
    {
        var statePath = Path.Join(_directory, "diagnostics.json");
        using var ensemble = Create(statePath);
        Assert.True(ensemble.TrainValidated(Rows(520, 1), Holdout(), false, TestContext.Current.CancellationToken));
        Assert.Equal("Provisional", ensemble.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.Equal(24, ensemble.LastAdmission!.Evidence.CalibrationTitles);
        Assert.Equal(33, ensemble.LastAdmission.Evidence.AcceptanceTitles);
        Assert.Equal(33, ensemble.GetDiagnosticsSnapshot().AcceptanceTitleCount);
        var trace = Assert.IsType<ProvisionalServingAssessment>(ensemble.LastAdmission.ProvisionalServing);
        Assert.Equal("HomogeneousObservedOutcomes", trace.IndependentReason);
        Assert.Equal(ensemble.LastAdmission.Candidate, trace.AttemptedMixture);
        Assert.Equal(trace.AttemptedCalibration, trace.SelectedCalibration);
        Assert.True(trace.SelectedCalibration.HeuristicLoss > 0);
        Assert.True(trace.SelectedCalibration.RankingSafe);
        Assert.Null(trace.SelectedCalibration.NeuralLoss);
        Assert.Null(trace.SelectedCalibration.IncumbentLoss);
        Assert.True(trace.Valid());
        var response = EnsembleDiagnosticsResponse.FromDiagnostics(ensemble.GetDiagnosticsSnapshot());
        Assert.Equal(trace.IndependentReason, response.IndependentAdmissionReason);
        Assert.Equal(trace.SelectedCalibration.MixtureLoss, response.ProvisionalCalibrationLoss);
        Assert.Equal(trace.SelectedCalibration.LearnedLoss, response.ProvisionalLearnedCalibrationLoss);
        Assert.Equal(trace.SelectedCalibration.HeuristicLoss, response.ProvisionalHeuristicCalibrationLoss);
        Assert.Null(response.ProvisionalNeuralCalibrationLoss);
        Assert.Null(response.ProvisionalIncumbentCalibrationLoss);
        Assert.Null(response.CandidateValidationLoss);
        Assert.Null(ensemble.LastAdmission.Utility.CandidateLoss);
        Assert.Empty(ensemble.GetAcceptedObservationIds()!); // Positive-only labels are not independently spent.
        using var restarted = Create(statePath);
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
        Assert.Equal(33, restarted.GetDiagnosticsSnapshot().AcceptanceTitleCount);
    }

    [Theory]
    [InlineData("missing-model")]
    [InlineData("malformed-model")]
    [InlineData("oversized-model")]
    [InlineData("unknown-version")]
    [InlineData("learned-shape")]
    [InlineData("learned-bias")]
    [InlineData("learned-normalization")]
    [InlineData("unknown-learned-field")]
    [InlineData("unknown-neural-field")]
    [InlineData("invalid-publication")]
    [InlineData("learned-imputation")]
    [InlineData("learned-limits")]
    [InlineData("learned-unfitted")]
    [InlineData("neural-shape")]
    [InlineData("neural-bias")]
    [InlineData("neural-normalization")]
    [InlineData("neural-imputation")]
    [InlineData("neural-unfitted")]
    [InlineData("mixed-versions")]
    [InlineData("optimizer-shape")]
    [InlineData("missing-bias-field")]
    [InlineData("missing-retired-field")]
    [InlineData("duplicate-version")]
    [InlineData("duplicate-neural-field")]
    [InlineData("invalid-receipt")]
    [InlineData("invalid-maturity")]
    [InlineData("invalid-digest")]
    [InlineData("retired")]
    [InlineData("missing-ledger")]
    [InlineData("corrupt-ledger")]
    [InlineData("missing-assessment")]
    [InlineData("malformed-assessment")]
    [InlineData("oversized-assessment")]
    [InlineData("missing-recovery-field")]
    [InlineData("missing-reservations")]
    [InlineData("duplicate-recovery-field")]
    [InlineData("older-assessment")]
    [InlineData("newer-assessment")]
    [InlineData("zero-assessment-revision")]
    [InlineData("empty-training-receipt")]
    [InlineData("duplicate-training-id")]
    [InlineData("empty-training-id")]
    [InlineData("mismatching-training-count")]
    [InlineData("forgotten-checkpoint-id")]
    [InlineData("recovery-required")]
    [InlineData("withdrawn")]
    public void SchemaReplacementCannotBypassDamagedOrSuppressedTrustReceipts(string fault)
    {
        var statePath = Path.Join(_directory, "damaged.json");
        var fit = Rows(520, 1);
        WritePreviousSnapshot(statePath, PreviousBundle(fit));
        DamageSnapshot(statePath, fault);
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var bundle = File.Exists(bundlePath) ? File.ReadAllBytes(bundlePath) : null;
        var ledgerPath = AcceptedModelStore.GetLedgerPath(statePath)!;
        var ledger = File.Exists(ledgerPath) ? File.ReadAllBytes(ledgerPath) : null;
        using (var loaded = Create(statePath))
        {
            Assert.Equal(0, loaded.GetDiagnosticsSnapshot().EffectiveAlpha);
            if (fault is "malformed-assessment" or "oversized-assessment" or "missing-recovery-field" or "missing-reservations" or "duplicate-recovery-field")
            {
                Assert.Equal("UnreadableAdmissionAssessment", loaded.LastAdmission!.Reason);
            }
            var readableLedger = loaded.GetAcceptedObservationIds() is not null;
            Assert.Equal(readableLedger, loaded.TrainValidated(fit, Holdout(), false, TestContext.Current.CancellationToken));
            Assert.Equal(0, loaded.GetDiagnosticsSnapshot().EffectiveAlpha);
            Assert.NotEqual("Provisional", loaded.GetDiagnosticsSnapshot().ValidationLevel);
            Assert.NotNull(loaded.LastAdmission);
            Assert.False(loaded.LastAdmission.Accepted);
            Assert.Equal(readableLedger ? "HomogeneousObservedOutcomes" : "AcceptanceLedgerUnavailable", loaded.LastAdmission.Reason);
            Assert.Equal(bundle, File.Exists(bundlePath) ? File.ReadAllBytes(bundlePath) : null);
            Assert.Equal(ledger, File.Exists(ledgerPath) ? File.ReadAllBytes(ledgerPath) : null);
        }

        using var restarted = Create(statePath);
        restarted.TrainValidated(Rows(520, 4), Holdout(), false, TestContext.Current.CancellationToken);
        Assert.Equal(0, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.NotEqual("Provisional", restarted.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.Equal(bundle, File.Exists(bundlePath) ? File.ReadAllBytes(bundlePath) : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadOnlySchemaRecognitionPreservesPreLedgerReceiptsAndAcceptsAbsentOptionalNormalization(bool neuralPresent)
    {
        var statePath = Path.Join(_directory, "pre-ledger.json");
        var old = PreviousBundle(Rows(520, 1));
        old.AcceptanceLedgerRequired = false;
        old.Learned.FeatureMeans = old.Learned.FeatureStdDevs = old.Learned.ImputationMeans = null;
        if (neuralPresent) { old.Neural!.FeatureMeans = old.Neural.FeatureStdDevs = old.Neural.ImputationMeans = null; }
        else { old.Neural = null; old.Mixture = new AdmissionMixture(.75, 0); old.State.NeuralBeta = 0; }
        WritePreviousSnapshot(statePath, old);
        var modelPath = AcceptedModelStore.GetBundlePath(statePath)!;
        var model = JsonNode.Parse(File.ReadAllText(modelPath))!;
        foreach (var field in new[] { "FeatureMeans", "FeatureStdDevs", "ImputationMeans", "WeightLimits", "BiasLimit", "UpdatedAt", "ModelInputPolicyVersion" }) model["Learned"]!.AsObject().Remove(field);
        if (neuralPresent)
        {
            foreach (var field in new[] { "FeatureMeans", "FeatureStdDevs", "ImputationMeans", "TrainingState", "UpdatedAt", "ModelInputPolicyVersion" }) model["Neural"]!.AsObject().Remove(field);
        }
        File.WriteAllText(modelPath, model.ToJsonString());
        File.Delete(AcceptedModelStore.GetLedgerPath(statePath)!);
        var assessment = JsonNode.Parse(File.ReadAllText(statePath + ".assessment.json"))!;
        assessment["AcceptanceLedgerRequired"] = false;
        File.WriteAllText(statePath + ".assessment.json", assessment.ToJsonString());
        var store = new AcceptedModelStore(statePath);
        Assert.Null(store.Read(out var superseded));
        Assert.Equal(8, Assert.IsType<AcceptedModelStore.SupersededCheckpoint>(superseded).Revision);
        Assert.False(File.Exists(AcceptedModelStore.GetLedgerPath(statePath)));
        using var loaded = Create(statePath);
        Assert.Equal(old.AcceptanceObservationIds.Order(), loaded.GetAcceptedObservationIds()!.Order());
        Assert.True(loaded.TrainValidated(Rows(520, 1), Holdout(), false, TestContext.Current.CancellationToken));
        Assert.Equal("Provisional", loaded.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.Equal(old.AcceptanceObservationIds.Order(), loaded.GetAcceptedObservationIds()!.Order());
        Assert.Empty(store.ReadHistory());
    }

    [Fact]
    public void AnInsufficientFirstRefitPersistsTheDiscardedRevisionAcrossRestartWithoutLoadingOldWeights()
    {
        var statePath = Path.Join(_directory, "interrupted-upgrade.json");
        WritePreviousSnapshot(statePath, PreviousBundle(Rows(520, 1)));
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        using (var first = Create(statePath))
        {
            Assert.False(first.TrainValidated(Rows(2, 4), Holdout(), false, TestContext.Current.CancellationToken));
            Assert.Equal(0, first.GetDiagnosticsSnapshot().ModelRevision);
            Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
            var saved = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
            Assert.Equal(0, saved.AcceptedModelRevision);
            Assert.Equal(8, saved.HighestSeenAcceptedModelRevision);
        }

        using var restarted = Create(statePath);
        Assert.True(restarted.TrainValidated(Rows(520, 1), Holdout(), false, TestContext.Current.CancellationToken));
        Assert.Equal("Provisional", restarted.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.Equal(9, restarted.GetDiagnosticsSnapshot().ModelRevision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchemaRefitRetainsRejectionReservationsAndOutcomeIndependentCursor(bool wildcard)
    {
        var statePath = Path.Join(_directory, "reserved-upgrade.json");
        WritePreviousSnapshot(statePath, PreviousBundle(Rows(520, 1)));
        var assessment = JsonNode.Parse(File.ReadAllText(statePath + ".assessment.json"))!;
        var digest = wildcard ? "*" : new string('B', 64);
        assessment["ReservedOperatingInputDigests"] = new JsonArray(JsonValue.Create(digest));
        assessment["AcceptanceBlockCursor"] = 123;
        File.WriteAllText(statePath + ".assessment.json", assessment.ToJsonString());
        using var loaded = Create(statePath);
        loaded.TrainValidated(Rows(520, 1), Holdout(), false, TestContext.Current.CancellationToken);
        var journal = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
        Assert.Contains(digest, journal.ReservedOperatingInputDigests);
        Assert.Equal(123, journal.AcceptanceBlockCursor);
        Assert.Equal(wildcard ? "Heuristic" : "Provisional", loaded.GetDiagnosticsSnapshot().ValidationLevel);
    }

    [Fact]
    public void CalibrationCheckpointProtectsAgainstHarmfulFittingWithoutBecomingAcceptanceUtility()
    {
        var statePath = Path.Join(_directory, "retained-trace.json");
        using var ensemble = Create(statePath);
        var fit = Rows(520, 1);
        Assert.True(ensemble.TrainValidated(fit, Holdout(), false, TestContext.Current.CancellationToken));
        var before = new AcceptedModelStore(statePath).Read()!;
        var worse = Rows(520, 4);
        foreach (var row in worse) row.Label = 0;
        Assert.True(ensemble.TrainValidated(worse, Holdout(), false, TestContext.Current.CancellationToken));
        Assert.Equal("ProvisionalMaturityMix", ensemble.LastAdmission!.Reason);
        var trace = Assert.IsType<ProvisionalServingAssessment>(ensemble.LastAdmission.ProvisionalServing);
        Assert.True(trace.AttemptedCalibration.MixtureLoss <= trace.AttemptedCalibration.IncumbentLoss);
        Assert.Equal("HomogeneousObservedOutcomes", trace.IndependentReason);
        Assert.Equal(33, ensemble.LastAdmission.Evidence.AcceptanceTitles);
        var retained = new AcceptedModelStore(statePath).Read()!;
        Assert.Equal(before.Learned.Weights, retained.Learned.Weights);
        Assert.Equal(before.Learned.Bias, retained.Learned.Bias);
        Assert.Null(retained.Utility);
        using var restarted = Create(statePath);
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
        restarted.SetPinnedNeuralTrainingPrior(null);
        Assert.False(restarted.TrainValidated(worse, Holdout(), false, TestContext.Current.CancellationToken));
        Assert.Equal("UnchangedOperatingInputs", restarted.LastAdmission!.Reason);
        Assert.Equal(trace, restarted.LastAdmission.ProvisionalServing);
        Assert.Null(restarted.LastAdmission.Utility.CandidateLoss);
        Assert.Empty(restarted.GetAcceptedObservationIds()!);
    }

    [Theory]
    [InlineData(.85, true)]
    [InlineData(.70, false)]
    [InlineData(.84, false)]
    public void ProvisionalFixedMixtureRefreshAdoptsOnlyHelpfulRefitsWithoutIndependentPromotion(double fittingLabel, bool helpfulRefit)
    {
        var statePath = Path.Join(_directory, "frozen-mixture.json");
        using var ensemble = CreateFixedMixtureEnsemble(statePath);
        var incumbent = new AcceptedModelStore(statePath).Read()!;
        var neural = new NeuralScoringStrategy.PredictionSnapshot(incumbent.Neural!, incumbent.NeuralFeatureDerivationVersion);
        ensemble.SetPinnedNeuralTrainingPrior(neural);
        var frozenIncumbent = ensemble.CaptureAcceptedExplanationScore()!;
        var fit = Rows(520, 4);
        foreach (var row in fit)
        {
            row.Label = fittingLabel;
            row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        }
        var holdout = Holdout();
        foreach (var row in holdout) row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        var calibration = holdout.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var challenger = ensemble.LearnedStrategy.CreateChallenger();
        Assert.True(challenger.TrainWithCalibration(fit, calibration));
        var learned = challenger.CapturePredictionSnapshot();
        var models = new AdmissionModels(new HeuristicScoringStrategy(1), learned, neural, new FrozenScorer(frozenIncumbent));

        // The diagnostic measures the same fitted predictors at the old coefficients;
        // it neither uses acceptance labels nor publishes a different serving policy.
        var frozenMix = EnsembleAdmissionEvaluator.EvaluateServingCalibration(calibration, models, incumbent.Mixture, ReferenceTime)!;
        Assert.Equal(helpfulRefit, frozenMix.MixtureLoss < frozenMix.IncumbentLoss - 1e-12);
        Assert.True(frozenMix.RankingSafe);
        Assert.True(frozenMix.MixtureLoss < frozenMix.HeuristicLoss);
        Assert.True(frozenMix.MixtureLoss < EnsembleScoringStrategy.ValidationLossCeiling);

        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(helpfulRefit ? "ProvisionalFixedMixtureRefresh" : "ProvisionalParametersRetained", ensemble.LastAdmission!.Reason);
        var trace = Assert.IsType<ProvisionalServingAssessment>(ensemble.LastAdmission.ProvisionalServing);
        var attempted = EnsembleAdmissionEvaluator.EvaluateServingCalibration(calibration, models, trace.AttemptedMixture, ReferenceTime)!;
        Assert.Equal(trace.AttemptedCalibration.MixtureLoss, attempted.MixtureLoss, precision: 12);
        Assert.Equal(trace.AttemptedCalibration.LearnedLoss, frozenMix.LearnedLoss, precision: 12);
        Assert.True(attempted.MixtureLoss > attempted.IncumbentLoss);
        Assert.True(trace.AttemptedMixture.Neural > incumbent.Mixture.Neural);
        Assert.Equal(incumbent.Mixture.Learned, (2 * trace.AttemptedMixture.Learned) - trace.MaturityTarget.Learned, precision: 12);
        Assert.Equal(incumbent.Mixture.Neural, (2 * trace.AttemptedMixture.Neural) - trace.MaturityTarget.Neural, precision: 12);
        var convexLowerBound = (2 * attempted.MixtureLoss) - trace.MaturityTargetCalibration.MixtureLoss;
        Assert.True(frozenMix.MixtureLoss + 1e-12 >= convexLowerBound);
        var step = trace.AttemptedMixture.Neural - incumbent.Mixture.Neural;
        var componentDifference = neural.Score(calibration[0].Features) - learned.Score(calibration[0].Features);
        Assert.Equal(frozenMix.MixtureLoss, convexLowerBound + (2 * step * step * componentDifference * componentDifference), precision: 12);
        if (helpfulRefit)
        {
            Assert.Equal(frozenMix, trace.SelectedCalibration);
            Assert.Equal(incumbent.Mixture, ensemble.LastAdmission.Candidate);
        }
        Assert.Equal(incumbent.Mixture, trace.FrozenIncumbentMixture);
        Assert.Equal(frozenMix, trace.FrozenIncumbentCalibration);
        var response = EnsembleDiagnosticsResponse.FromDiagnostics(ensemble.GetDiagnosticsSnapshot());
        Assert.Equal(attempted.MixtureLoss, response.ProvisionalAttemptedCalibrationLoss);
        Assert.Equal(trace.AttemptedMixture.Learned, response.ProvisionalAttemptedLearnedShare);
        Assert.Equal(trace.AttemptedMixture.Neural, response.ProvisionalAttemptedNeuralShare);
        Assert.Equal(frozenMix.MixtureLoss, response.ProvisionalFrozenMixtureCalibrationLoss);
        Assert.Equal(incumbent.Mixture.Learned, response.ProvisionalFrozenMixtureLearnedShare);
        Assert.Equal(incumbent.Mixture.Neural, response.ProvisionalFrozenMixtureNeuralShare);
        Assert.Equal(trace.SelectedCalibration.MixtureLoss, response.ProvisionalCalibrationLoss);
        Assert.Equal("Provisional", response.ValidationLevel);

        var retained = new AcceptedModelStore(statePath).Read()!;
        var expected = helpfulRefit ? learned.ExportParameters() : incumbent.Learned;
        Assert.Equal(expected.Weights, retained.Learned.Weights);
        Assert.Equal(expected.Bias, retained.Learned.Bias);
        Assert.Equal(expected.TrainingGeneration, retained.Learned.TrainingGeneration);
        Assert.Equal(helpfulRefit, retained.TrainedAtUtc != incumbent.TrainedAtUtc);
        Assert.False(ensemble.LastAdmission.Accepted);
        Assert.Null(retained.Utility);
        Assert.Equal(incumbent.AcceptanceObservationIds.Order(), ensemble.GetAcceptedObservationIds()!.Order());
        using var restarted = Create(statePath);
        Assert.Equal(ensemble.Score(calibration[0].Features), restarted.Score(calibration[0].Features));
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
        restarted.SetPinnedNeuralTrainingPrior(neural);
        var persisted = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("UnchangedOperatingInputs", restarted.LastAdmission!.Reason);
        Assert.Equal(trace, restarted.LastAdmission.ProvisionalServing);
        Assert.Equal(persisted, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(restarted, [DateTime.UtcNow]);
        using var replayRestart = Create(statePath);
        Assert.Equal("UnchangedOperatingInputs", replayRestart.LastAdmission!.Reason);
        Assert.Equal(trace, replayRestart.LastAdmission.ProvisionalServing);
        TestContext.Current.TestOutputHelper!.WriteLine($"Helpful={helpfulRefit}; incumbent={frozenMix.IncumbentLoss:R}; refreshed-at-old-mixture={frozenMix.MixtureLoss:R}; joint-attempt={attempted.MixtureLoss:R}");
    }

    [Fact]
    public void LegacyRetainedAssessmentWithoutFrozenMixtureDiagnosticsStillLoads()
    {
        var statePath = Path.Join(_directory, "optional-frozen-diagnostics.json");
        double before;
        using (var ensemble = CreateFixedMixtureEnsemble(statePath))
        {
            var fit = CurrentRows(520, 4);
            foreach (var row in fit) row.Label = .70;
            Assert.True(ensemble.TrainValidated(fit, CurrentHoldout(), false, TestContext.Current.CancellationToken));
            Assert.Equal("ProvisionalParametersRetained", ensemble.LastAdmission!.Reason);
            Assert.NotNull(ensemble.LastAdmission.ProvisionalServing!.FrozenIncumbentCalibration);
            before = ensemble.Score(fit[0].Features);
        }

        var path = statePath + ".assessment.json";
        var assessment = JsonNode.Parse(File.ReadAllText(path))!;
        var trace = assessment["Decision"]!["ProvisionalServing"]!.AsObject();
        trace.Remove("FrozenIncumbentMixture");
        trace.Remove("FrozenIncumbentCalibration");
        File.WriteAllText(path, assessment.ToJsonString());
        Assert.NotNull(EnsembleScoringStrategy.ReadAssessment(path, true));
        using var restarted = Create(statePath);
        Assert.Equal(before, restarted.Score(CurrentRows(1, 4)[0].Features));
        Assert.Equal("ProvisionalParametersRetained", restarted.LastAdmission!.Reason);
        Assert.Null(restarted.LastAdmission.ProvisionalServing!.FrozenIncumbentMixture);
        Assert.Null(restarted.GetDiagnosticsSnapshot().ProvisionalFrozenMixtureCalibrationLoss);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(.1, false)]
    public void FrozenPositiveNeuralShareRequiresItsComponentMeasurement(double share, bool valid)
    {
        using var ensemble = CreateFixedMixtureEnsemble(Path.Join(_directory, "frozen-component.json"));
        Assert.True(ensemble.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
        var original = ensemble.LastAdmission!.ProvisionalServing!;
        var measured = original.AttemptedCalibration with { NeuralLoss = null };
        var trace = original with
        {
            AttemptedCalibration = measured,
            FrozenIncumbentMixture = new AdmissionMixture(.6, share),
            FrozenIncumbentCalibration = measured
        };
        Assert.Equal(valid, trace.Valid());
    }

    [Theory]
    [InlineData("missing-both")]
    [InlineData("missing-mixture")]
    [InlineData("missing-calibration")]
    [InlineData("non-improvement")]
    [InlineData("mismatching-candidate")]
    [InlineData("mismatching-selected")]
    [InlineData("unsafe-ranking")]
    [InlineData("verified")]
    [InlineData("fabricated-utility")]
    [InlineData("mismatching-titles")]
    [InlineData("mismatching-incumbent")]
    [InlineData("mismatching-learned")]
    [InlineData("mismatching-neural")]
    [InlineData("mismatching-heuristic")]
    [InlineData("missing-neural-component")]
    public void FixedMixtureRefreshAssessmentRequiresCoherentImprovingProvisionalProof(string fault)
    {
        var statePath = Path.Join(_directory, "damaged-frozen-proof.json");
        using (var ensemble = CreateFixedMixtureEnsemble(statePath))
        {
            Assert.True(ensemble.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
            Assert.Equal("ProvisionalFixedMixtureRefresh", ensemble.LastAdmission!.Reason);
        }

        var path = statePath + ".assessment.json";
        var assessment = JsonNode.Parse(File.ReadAllText(path))!;
        var decision = assessment["Decision"]!;
        var trace = decision["ProvisionalServing"]!;
        switch (fault)
        {
            case "missing-both": trace.AsObject().Remove("FrozenIncumbentMixture"); trace.AsObject().Remove("FrozenIncumbentCalibration"); break;
            case "missing-mixture": trace.AsObject().Remove("FrozenIncumbentMixture"); break;
            case "missing-calibration": trace.AsObject().Remove("FrozenIncumbentCalibration"); break;
            case "non-improvement":
                var incumbentLoss = trace["FrozenIncumbentCalibration"]!["IncumbentLoss"]!.GetValue<double>();
                trace["FrozenIncumbentCalibration"]!["MixtureLoss"] = incumbentLoss;
                trace["SelectedCalibration"]!["MixtureLoss"] = incumbentLoss;
                break;
            case "mismatching-candidate": decision["Candidate"]!["Learned"] = .65; break;
            case "mismatching-selected": trace["SelectedCalibration"]!["MixtureLoss"] = .5; break;
            case "unsafe-ranking": trace["FrozenIncumbentCalibration"]!["RankingSafe"] = false; trace["SelectedCalibration"]!["RankingSafe"] = false; break;
            case "verified": decision["Accepted"] = true; break;
            case "fabricated-utility": decision["Utility"]!["CandidateLoss"] = .01; break;
            case "mismatching-titles":
                trace["FrozenIncumbentCalibration"]!["Titles"] = 23;
                trace["SelectedCalibration"]!["Titles"] = 23;
                trace["FrozenIncumbentCalibration"]!["UnknownOriginTitles"] = 23;
                trace["SelectedCalibration"]!["UnknownOriginTitles"] = 23;
                break;
            case "mismatching-incumbent": trace["FrozenIncumbentCalibration"]!["IncumbentLoss"] = .5; trace["SelectedCalibration"]!["IncumbentLoss"] = .5; break;
            case "mismatching-learned": trace["FrozenIncumbentCalibration"]!["LearnedLoss"] = .2; trace["SelectedCalibration"]!["LearnedLoss"] = .2; break;
            case "mismatching-neural": trace["FrozenIncumbentCalibration"]!["NeuralLoss"] = .4; trace["SelectedCalibration"]!["NeuralLoss"] = .4; break;
            case "mismatching-heuristic": trace["FrozenIncumbentCalibration"]!["HeuristicLoss"] = .5; trace["SelectedCalibration"]!["HeuristicLoss"] = .5; break;
            case "missing-neural-component": trace["FrozenIncumbentCalibration"]!["NeuralLoss"] = null; trace["SelectedCalibration"]!["NeuralLoss"] = null; break;
            default: throw new ArgumentException("Unknown injected fault.", nameof(fault));
        }

        if (fault is "mismatching-titles" or "mismatching-incumbent" or "mismatching-learned" or "mismatching-neural" or "mismatching-heuristic" or "missing-neural-component")
        {
            Assert.True(JsonNode.DeepEquals(trace["FrozenIncumbentCalibration"], trace["SelectedCalibration"]));
            var measured = trace["FrozenIncumbentCalibration"]!.Deserialize<EnsembleAdmissionEvaluator.ServingCalibration>()!;
            Assert.True(measured.RankingSafe);
            Assert.True(measured.MixtureLoss < measured.IncumbentLoss - 1e-12);
            Assert.True(measured.MixtureLoss <= measured.HeuristicLoss);
            Assert.True(measured.LearnedLoss <= EnsembleScoringStrategy.ValidationLossCeiling);
        }

        if (fault == "non-improvement")
        {
            var measured = trace["FrozenIncumbentCalibration"]!.Deserialize<EnsembleAdmissionEvaluator.ServingCalibration>()!;
            Assert.True(JsonNode.DeepEquals(trace["FrozenIncumbentCalibration"], trace["SelectedCalibration"]));
            Assert.True(measured.RankingSafe);
            Assert.Equal(measured.IncumbentLoss, measured.MixtureLoss);
            Assert.True(measured.MixtureLoss <= measured.HeuristicLoss);
            Assert.True(measured.LearnedLoss <= EnsembleScoringStrategy.ValidationLossCeiling);
            Assert.True(measured.MixtureLoss <= EnsembleScoringStrategy.ValidationLossCeiling);
        }

        File.WriteAllText(path, assessment.ToJsonString());
        Assert.Null(EnsembleScoringStrategy.ReadAssessment(path, true));
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        using var restarted = Create(statePath);
        restarted.TrainValidated(CurrentRows(520, 5), CurrentHoldout(), false, TestContext.Current.CancellationToken);
        Assert.NotEqual("ProvisionalFixedMixtureRefresh", restarted.LastAdmission?.Reason);
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
    }

    [Theory]
    [InlineData(2, 24)]
    [InlineData(520, 2)]
    public void InsufficientFittingOrCalibrationCannotPublishFixedMixtureRefresh(int fittingCount, int calibrationCount)
    {
        var statePath = Path.Join(_directory, "insufficient-frozen-support.json");
        using var ensemble = CreateFixedMixtureEnsemble(statePath);
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).Take(calibrationCount).ToArray();
        Assert.Equal(fittingCount >= LearnedScoringStrategy.MinTrainingExamples, ensemble.TrainValidated(CurrentRows(fittingCount, 4), calibration, false, TestContext.Current.CancellationToken));
        Assert.Null(ensemble.LastAdmission?.ProvisionalServing?.FrozenIncumbentCalibration);
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
    }

    [Theory]
    [InlineData("recovery-required")]
    [InlineData("withdrawn")]
    [InlineData("retired")]
    [InlineData("missing-ledger")]
    [InlineData("unknown-policy")]
    public void FixedMixtureRefreshCannotBypassSuppressedOrDamagedTrustReceipts(string fault)
    {
        var statePath = Path.Join(_directory, "untrusted-frozen-refresh.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath))
        {
            Assert.Equal("Provisional", seed.GetDiagnosticsSnapshot().ValidationLevel);
        }

        DamageSnapshot(statePath, fault);
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        using var ensemble = Create(statePath);
        ensemble.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken);
        Assert.NotEqual("ProvisionalFixedMixtureRefresh", ensemble.LastAdmission?.Reason);
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
    }

    [Fact]
    public void MissingFreshNeuralPredictorCannotTestOrPublishAnIncumbentNeuralMixture()
    {
        var statePath = Path.Join(_directory, "missing-frozen-neural.json");
        using var ensemble = CreateFixedMixtureEnsemble(statePath);
        var before = new AcceptedModelStore(statePath).Read()!;
        ensemble.SetPinnedNeuralTrainingPrior(null);
        var fit = CurrentRows(520, 4);
        foreach (var row in fit) row.Label = .70;
        var holdout = CurrentHoldout();
        foreach (var row in holdout) row.Label = .60;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("ProvisionalParametersRetained", ensemble.LastAdmission!.Reason);
        Assert.Null(ensemble.LastAdmission.ProvisionalServing!.FrozenIncumbentCalibration);
        var after = new AcceptedModelStore(statePath).Read()!;
        Assert.Equal(before.Learned.Weights, after.Learned.Weights);
        Assert.Equal(before.Learned.TrainingGeneration, after.Learned.TrainingGeneration);
    }

    [Fact]
    public void LearnedOnlyIncumbentCanRefreshAtFrozenCoefficientsWithoutForcingNeuralParticipation()
    {
        var statePath = Path.Join(_directory, "learned-only-frozen-refresh.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath))
        {
            Assert.Equal("Provisional", seed.GetDiagnosticsSnapshot().ValidationLevel);
        }

        var incumbent = new AcceptedModelStore(statePath).Read()!;
        incumbent.Neural = null;
        incumbent.Mixture = new AdmissionMixture(.66, 0);
        incumbent.State.NeuralBeta = 0;
        WritePreviousSnapshot(statePath, incumbent);
        using var ensemble = Create(statePath);
        ensemble.SetPinnedNeuralTrainingPrior(null);
        var fit = CurrentRows(520, 4);
        foreach (var row in fit) row.Label = .80;
        var holdout = CurrentHoldout();
        foreach (var row in holdout) row.Label = .55;
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("ProvisionalFixedMixtureRefresh", ensemble.LastAdmission!.Reason);
        Assert.Equal(incumbent.Mixture, ensemble.LastAdmission.Candidate);
        Assert.Null(ensemble.LastAdmission.ProvisionalServing!.FrozenIncumbentCalibration!.NeuralLoss);
        var after = new AcceptedModelStore(statePath).Read()!;
        Assert.Null(after.Neural);
        Assert.Equal(0, after.Mixture.Neural);
        Assert.Equal(incumbent.Learned.TrainingGeneration + 1, after.Learned.TrainingGeneration);
        Assert.False(ensemble.LastAdmission.Accepted);
    }

    [Fact]
    public void PermanentCalibrationRestoresBestFinalEpochWithoutChangingMetricOnlyTraining()
    {
        var fit = CurrentRows(LearnedScoringStrategy.MinTrainingExamples, 4);
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        foreach (var row in calibration) row.Label = .80;
        Assert.Empty(fit.Select(row => row.ObservationId).Intersect(calibration.Select(row => row.ObservationId)));
        Assert.True(fit.Length < LearnedScoringStrategy.MinExamplesForStandardization);
        var indices = Enumerable.Range(0, fit.Length).ToArray();
        var imputation = ModelInputFeatures.FitImputation(fit, indices, null);
        var vectors = fit.Select(row => row.Features.ToModelVector(imputation)).ToArray();
        ModelInputFeatures.ApplyMissing(fit, vectors, imputation);
        foreach (var vector in vectors) Assert.Equal(vectors[0], vector);
        var weights = fit.Select(row => row.ComputeEffectiveWeight(ReferenceTime)).ToArray();
        var initial = new LearnedScoringStrategy.WeightsData
        {
            Version = LearnedScoringStrategy.CurrentWeightsVersion, TrainingGeneration = 1,
            Weights = new double[CandidateFeatures.FeatureCount], Bias = .70, ImputationMeans = imputation
        };
        var tracked = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var actual = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var update = typeof(LearnedScoringStrategy).GetMethod("ApplySgdUpdate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var measurements = new List<(int Epoch, double FitLoss, double CalibrationLoss)>();
        var checkpoints = new List<LearnedScoringStrategy.PredictionSnapshot> { tracked.CapturePredictionSnapshot() };
        double Loss(IReadOnlyList<TrainingExample> rows) => TrainingMath.ValidationLoss(rows, tracked, ReferenceTime, LearnedScoringStrategy.MinSampleWeight, double.NaN);
        measurements.Add((0, Loss(fit), Loss(calibration)));

        // Identical rows make every shuffle order equivalent. The unchanged optimizer
        // and its final-pass schedule can therefore be sampled without modifying production.
        for (var epoch = 0; epoch < LearnedScoringStrategy.MaxEpochsWithoutEarlyStopping; epoch++)
        {
            var rate = LearnedScoringStrategy.DefaultLearningRate * .5 * (1 + Math.Cos(Math.PI * epoch / LearnedScoringStrategy.MaxEpochsWithoutEarlyStopping));
            foreach (var index in indices) update.Invoke(tracked, [fit, vectors, weights, index, rate]);
            measurements.Add((epoch + 1, Loss(fit), Loss(calibration)));
            checkpoints.Add(tracked.CapturePredictionSnapshot());
        }

        Assert.True(actual.Train(fit, calibration));
        var trackedParameters = tracked.CapturePredictionSnapshot().ExportParameters();
        var actualParameters = actual.CapturePredictionSnapshot().ExportParameters();
        Assert.Equal(trackedParameters.Weights, actualParameters.Weights);
        Assert.Equal(trackedParameters.Bias, actualParameters.Bias);
        Assert.Equal(initial.TrainingGeneration + 1, actualParameters.TrainingGeneration);
        var earlier = measurements.Skip(1).SkipLast(1).MinBy(row => row.CalibrationLoss);
        var final = measurements[^1];
        Assert.True(final.FitLoss < measurements[0].FitLoss);
        Assert.True(earlier.CalibrationLoss + 1e-12 < final.CalibrationLoss);
        Assert.Equal(final.CalibrationLoss, actual.LastValidationLoss, precision: 12);
        var selected = LearnedScoringStrategy.FromAcceptedParameters(initial);
        Assert.True(selected.TrainWithCalibration(fit, calibration));
        var evidence = selected.GetFinalCalibrationResult()!;
        Assert.Equal(2, evidence.SelectedEpoch);
        Assert.Equal(earlier.Epoch, evidence.SelectedEpoch);
        Assert.Equal(measurements[0].CalibrationLoss, evidence.InitialLoss, precision: 12);
        Assert.Equal(earlier.CalibrationLoss, evidence.BestLoss, precision: 12);
        Assert.Equal(final.CalibrationLoss, evidence.FinalLoss, precision: 12);
        var best = checkpoints[earlier.Epoch].ExportParameters();
        var selectedParameters = selected.CapturePredictionSnapshot().ExportParameters();
        Assert.Equal(best.Weights, selectedParameters.Weights);
        Assert.Equal(best.Bias, selectedParameters.Bias);
        Assert.Equal(evidence.BestLoss, selected.LastValidationLoss, precision: 12);
        var relabelled = calibration.Select(row => row.Copy()).ToArray();
        foreach (var row in relabelled) row.Label = .85;
        var changedLabels = LearnedScoringStrategy.FromAcceptedParameters(initial);
        Assert.True(changedLabels.TrainWithCalibration(fit, relabelled, ReferenceTime));
        var changedEvidence = changedLabels.GetFinalCalibrationResult()!;
        Assert.True(changedEvidence.SelectedEpoch > evidence.SelectedEpoch);
        var changedParameters = changedLabels.CapturePredictionSnapshot().ExportParameters();
        Assert.Equal(checkpoints[changedEvidence.SelectedEpoch].ExportParameters().Weights, changedParameters.Weights);
        Assert.Equal(checkpoints[changedEvidence.SelectedEpoch].ExportParameters().Bias, changedParameters.Bias);
        Assert.Equal(selectedParameters.FeatureMeans, changedParameters.FeatureMeans);
        Assert.Equal(selectedParameters.FeatureStdDevs, changedParameters.FeatureStdDevs);
        Assert.Equal(selectedParameters.ImputationMeans, changedParameters.ImputationMeans);
        foreach (var measurement in new[] { measurements[0], measurements[1], earlier, final })
        {
            TestContext.Current.TestOutputHelper!.WriteLine($"Epoch={measurement.Epoch}; fitting-MSE={measurement.FitLoss:R}; calibration-MSE={measurement.CalibrationLoss:R}");
        }
    }

    [Fact]
    public void IneligibleLegacyFittingRowCannotDisableOtherwiseEligibleCalibrationCheckpoints()
    {
        var fit = CurrentRows(12, 4);
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var legacy = new TrainingExample { Features = new CandidateFeatures(), SampleWeight = 0 };
        var initial = new LearnedScoringStrategy.WeightsData { Version = 6, TrainingGeneration = 1, Weights = new double[CandidateFeatures.FeatureCount], Bias = .7 };
        var clean = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var withIneligible = LearnedScoringStrategy.FromAcceptedParameters(initial);
        Assert.True(clean.TrainWithCalibration(fit, calibration, ReferenceTime));
        Assert.True(withIneligible.TrainWithCalibration(fit.Append(legacy).ToArray(), calibration, ReferenceTime));
        Assert.NotNull(clean.GetFinalCalibrationResult());
        Assert.Equal(clean.GetFinalCalibrationResult(), withIneligible.GetFinalCalibrationResult());
        Assert.Equal(clean.CapturePredictionSnapshot().ExportParameters().Weights, withIneligible.CapturePredictionSnapshot().ExportParameters().Weights);
        Assert.Equal(clean.CapturePredictionSnapshot().ExportParameters().Bias, withIneligible.CapturePredictionSnapshot().ExportParameters().Bias);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownAgePreferencesCanFitButCannotSelectPermanentCalibrationCheckpoints(bool neural)
    {
        var fit = CurrentRows(60, 4).Select(UnknownAgePreference).ToArray();
        var unknown = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0)
            .Select(UnknownAgePreference).ToArray();
        var changedLabels = unknown.Select(row => row.Copy()).ToArray();
        foreach (var row in unknown) row.Label = 0;
        foreach (var row in changedLabels) row.Label = 1;
        Assert.All(fit, row => Assert.True(row.ComputeEffectiveWeight(ReferenceTime) >= LearnedScoringStrategy.MinSampleWeight));
        Assert.Null(LearnedScoringStrategy.CapturePermanentCalibration(fit, unknown, ReferenceTime));
        if (neural)
        {
            using var seed = new NeuralScoringStrategy();
            var frozen = seed.CapturePredictionSnapshot()!;
            var before = JsonSerializer.Serialize(seed.CaptureTrainingCheckpoint());
            var score = frozen.Score(fit[0].Features);
            using var ordinary = seed.CreateChallenger()!;
            using var calibrated = seed.CreateChallenger()!;
            using var relabelled = seed.CreateChallenger()!;
            Assert.True(ordinary.TrainWithCalibration(fit, null, ReferenceTime));
            Assert.True(calibrated.TrainWithCalibration(fit, unknown, ReferenceTime));
            Assert.True(relabelled.TrainWithCalibration(fit, changedLabels, ReferenceTime));
            Assert.Null(calibrated.GetFinalCalibrationResult());
            Assert.Null(relabelled.GetFinalCalibrationResult());
            var expected = JsonSerializer.Serialize(ordinary.CaptureTrainingCheckpoint());
            Assert.Equal(expected, JsonSerializer.Serialize(calibrated.CaptureTrainingCheckpoint()));
            Assert.Equal(expected, JsonSerializer.Serialize(relabelled.CaptureTrainingCheckpoint()));
            Assert.Equal(before, JsonSerializer.Serialize(seed.CaptureTrainingCheckpoint()));
            Assert.Equal(score, frozen.Score(fit[0].Features));
        }
        else
        {
            var seed = new LearnedScoringStrategy();
            var frozen = seed.CapturePredictionSnapshot();
            var before = JsonSerializer.Serialize(frozen.ExportParameters());
            var score = frozen.Score(fit[0].Features);
            var ordinary = seed.CreateChallenger();
            var calibrated = seed.CreateChallenger();
            var relabelled = seed.CreateChallenger();
            Assert.True(ordinary.TrainWithCalibration(fit, null, ReferenceTime));
            Assert.True(calibrated.TrainWithCalibration(fit, unknown, ReferenceTime));
            Assert.True(relabelled.TrainWithCalibration(fit, changedLabels, ReferenceTime));
            Assert.Null(calibrated.GetFinalCalibrationResult());
            Assert.Null(relabelled.GetFinalCalibrationResult());
            var expected = JsonSerializer.Serialize(ordinary.CapturePredictionSnapshot().ExportParameters());
            Assert.Equal(expected, JsonSerializer.Serialize(calibrated.CapturePredictionSnapshot().ExportParameters()));
            Assert.Equal(expected, JsonSerializer.Serialize(relabelled.CapturePredictionSnapshot().ExportParameters()));
            Assert.Equal(before, JsonSerializer.Serialize(seed.CapturePredictionSnapshot().ExportParameters()));
            Assert.Equal(score, frozen.Score(fit[0].Features));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownAgeCalibrationDuplicatesCannotReplaceKnownCheckpointEvidenceOrChangeSelection(bool neural)
    {
        var fit = CurrentRows(neural ? 30 : 12, 4);
        var known = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var unknown = known.Select(UnknownAgePreference).ToArray();
        foreach (var row in unknown) { row.GeneratedAtUtc = ReferenceTime.AddDays(1); row.Label = 0; }
        var mixed = known.Concat(unknown).ToArray();
        var captured = LearnedScoringStrategy.CapturePermanentCalibration(fit, mixed, ReferenceTime)!;
        Assert.Equal(known.Length, captured.Length);
        Assert.All(captured, row => Assert.False(row.HasUnknownOutcomeAge));
        Assert.Equal(known.Select(row => row.Label), captured.Select(row => row.Label));
        if (neural)
        {
            using var seed = new NeuralScoringStrategy();
            using var ordinary = seed.CreateChallenger()!;
            using var calibrated = seed.CreateChallenger()!;
            Assert.True(ordinary.TrainWithCalibration(fit, known, ReferenceTime, .5));
            Assert.True(calibrated.TrainWithCalibration(fit, mixed, ReferenceTime, .5));
            Assert.NotNull(ordinary.GetFinalCalibrationResult());
            Assert.Equal(ordinary.GetFinalCalibrationResult(), calibrated.GetFinalCalibrationResult());
            Assert.True(double.IsFinite(calibrated.GetFinalCalibrationResult()!.BestLoss));
            Assert.Equal(JsonSerializer.Serialize(ordinary.CaptureTrainingCheckpoint()), JsonSerializer.Serialize(calibrated.CaptureTrainingCheckpoint()));
        }
        else
        {
            var seed = new LearnedScoringStrategy();
            var ordinary = seed.CreateChallenger();
            var calibrated = seed.CreateChallenger();
            Assert.True(ordinary.TrainWithCalibration(fit, known, ReferenceTime, .5));
            Assert.True(calibrated.TrainWithCalibration(fit, mixed, ReferenceTime, .5));
            Assert.NotNull(ordinary.GetFinalCalibrationResult());
            Assert.Equal(ordinary.GetFinalCalibrationResult(), calibrated.GetFinalCalibrationResult());
            Assert.True(double.IsFinite(calibrated.GetFinalCalibrationResult()!.BestLoss));
            Assert.Equal(JsonSerializer.Serialize(ordinary.CapturePredictionSnapshot().ExportParameters()), JsonSerializer.Serialize(calibrated.CapturePredictionSnapshot().ExportParameters()));
        }
    }

    [Fact]
    public void LearnedCheckpointUsesCapturedContextAndMacroUsersRatherThanRawTitleWeightedLoss()
    {
        var fit = CurrentRows(12, 4);
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var smallUser = Guid.Parse("22222222-2222-2222-2222-222222222222");
        for (var index = 0; index < calibration.Length; index++)
        {
            calibration[index].Features.GenreSimilarity = .1;
            calibration[index].Label = index == 0 ? .20 : .44;
            if (index == 0) calibration[index].UserId = smallUser;
        }

        var initial = new LearnedScoringStrategy.WeightsData { Version = 6, TrainingGeneration = 1, Weights = new double[CandidateFeatures.FeatureCount], Bias = .70 };
        var tracked = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var actual = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var indices = Enumerable.Range(0, fit.Length).ToArray();
        var imputation = ModelInputFeatures.FitImputation(fit, indices, null);
        var vectors = fit.Select(row => row.Features.ToModelVector(imputation)).ToArray();
        var weights = fit.Select(row => row.ComputeEffectiveWeight(ReferenceTime)).ToArray();
        var update = typeof(LearnedScoringStrategy).GetMethod("ApplySgdUpdate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var baseline = new LearnedScoringStrategy.ContextualMemberPredictor(tracked.CapturePredictionSnapshot(), .1);
        var measurements = new List<(int Epoch, double Loss, double RawLoss, LearnedScoringStrategy.PredictionSnapshot Snapshot)>();
        void Measure(int epoch)
        {
            var snapshot = tracked.CapturePredictionSnapshot();
            var measured = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(calibration, new LearnedScoringStrategy.ContextualMemberPredictor(snapshot, .1), baseline, ReferenceTime);
            Assert.True(measured.RankingSafe);
            measurements.Add((epoch, measured.CandidateLoss, TrainingMath.ValidationLoss(calibration, tracked, ReferenceTime, .01, double.NaN), snapshot));
        }

        Measure(0);
        for (var epoch = 0; epoch < LearnedScoringStrategy.MaxEpochsWithoutEarlyStopping; epoch++)
        {
            var rate = LearnedScoringStrategy.DefaultLearningRate * .5 * (1 + Math.Cos(Math.PI * epoch / LearnedScoringStrategy.MaxEpochsWithoutEarlyStopping));
            foreach (var index in indices) update.Invoke(tracked, [fit, vectors, weights, index, rate]);
            Measure(epoch + 1);
        }

        var best = measurements.MinBy(row => row.Loss);
        Assert.NotEqual(measurements.MinBy(row => row.RawLoss).Epoch, best.Epoch);
        Assert.True(actual.TrainWithCalibration(fit, calibration, ReferenceTime, .1));
        var selected = actual.GetFinalCalibrationResult()!;
        Assert.Equal(best.Epoch, selected.SelectedEpoch);
        Assert.Equal(best.Loss, selected.BestLoss, precision: 12);
        Assert.Equal(best.Snapshot.ExportParameters().Weights, actual.GetCurrentWeights());
        Assert.Equal(best.Snapshot.ExportParameters().Bias, actual.CapturePredictionSnapshot().ExportParameters().Bias);
    }

    [Fact]
    public void NeuralCalibrationLabelsSelectCheckpointsWithoutEnteringGradientsOrNormalizationAndRestoreContinuingAdam()
    {
        var fit = CurrentRows(30, 4);
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        foreach (var row in calibration) row.Label = .5;
        using var seed = new NeuralScoringStrategy();
        var initial = seed.CaptureTrainingCheckpoint();
        initial.ModelInputPolicyVersion = ModelInputFeatures.CurrentPolicyVersion;
        initial.ImputationMeans = ModelInputFeatures.FitImputation(fit, Enumerable.Range(0, fit.Length).ToArray(), null, initial.ModelInputPolicyVersion);
        var fittingVectors = fit.Select(row => row.Features.ToModelVector(initial.ImputationMeans, initial.ModelInputPolicyVersion)).ToArray();
        (initial.FeatureMeans, initial.FeatureStdDevs) = LearnedScoringStrategy.ComputeFeatureStatistics(fittingVectors);
        foreach (var values in new[] { initial.WeightsIH, initial.BiasH1, initial.WeightsH1H2, initial.BiasH2, initial.WeightsH2H3, initial.BiasH3, initial.WeightsH3H4, initial.BiasH4, initial.WeightsH4O }) Array.Clear(values);
        initial.BiasOutput = 0;
        using var startSelected = NeuralScoringStrategy.FromParameters(initial)!;
        using var fittedSelected = NeuralScoringStrategy.FromParameters(initial)!;
        Assert.True(startSelected.TrainWithCalibration(fit, calibration, ReferenceTime));
        foreach (var row in calibration)
        {
            row.Label = .8;
            row.Features.CombinedCriticScore = .999;
        }

        Assert.True(fittedSelected.TrainWithCalibration(fit, calibration, ReferenceTime));
        Assert.Equal(0, startSelected.GetFinalCalibrationResult()!.SelectedEpoch);
        var selectedEpoch = fittedSelected.GetFinalCalibrationResult()!.SelectedEpoch;
        Assert.True(selectedEpoch > 0);
        Assert.Equal(0, startSelected.AdamTimestep);
        Assert.Equal((long)selectedEpoch * fit.Length, fittedSelected.AdamTimestep);
        var start = startSelected.CaptureTrainingCheckpoint();
        var selected = fittedSelected.CaptureTrainingCheckpoint();
        Assert.Equal(start.FeatureMeans, selected.FeatureMeans);
        Assert.Equal(start.FeatureStdDevs, selected.FeatureStdDevs);
        Assert.Equal(start.ImputationMeans, selected.ImputationMeans);
        Assert.Equal(start.WeightsIH, selected.WeightsIH);
        Assert.Equal(start.WeightsH4O, selected.WeightsH4O);
        Assert.NotEqual(start.BiasOutput, selected.BiasOutput);
        using var restarted = NeuralScoringStrategy.FromParameters(selected)!;
        Assert.True(fittedSelected.TrainWithCalibration(fit, calibration, ReferenceTime));
        Assert.True(restarted.TrainWithCalibration(fit, calibration, ReferenceTime));
        Assert.Equal(JsonSerializer.Serialize(fittedSelected.CaptureTrainingCheckpoint()), JsonSerializer.Serialize(restarted.CaptureTrainingCheckpoint()));
    }

    [Fact]
    public void LearnedCheckpointRejectsLowerLossWhenItRegressesInitialWithinUserRanking()
    {
        var fit = CurrentRows(12, 4);
        foreach (var row in fit)
        {
            row.Features.GenreSimilarity = 1;
            row.Label = .1;
        }

        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        for (var index = 0; index < calibration.Length; index++)
        {
            calibration[index].Features.GenreSimilarity = index % 2 == 0 ? .1 : .9;
            calibration[index].Label = index % 2 == 0 ? .1 : .6;
        }

        var weights = new double[CandidateFeatures.FeatureCount];
        weights[(int)FeatureIndex.GenreSimilarity] = .001;
        var initial = new LearnedScoringStrategy.WeightsData { Version = 6, TrainingGeneration = 1, Weights = weights, Bias = .7 };
        var strategy = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var ungated = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var baseline = strategy.CapturePredictionSnapshot();
        Assert.True(ungated.Train(fit));
        var measured = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(calibration, ungated, baseline, ReferenceTime);
        Assert.True(measured.CandidateLoss < measured.BaselineLoss);
        Assert.True(measured.RankingEligible);
        Assert.False(measured.RankingSafe);
        Assert.True(strategy.TrainWithCalibration(fit, calibration, ReferenceTime));
        Assert.Equal(0, strategy.GetFinalCalibrationResult()!.SelectedEpoch);
        Assert.Equal(initial.Weights, strategy.GetCurrentWeights());
        Assert.Equal(initial.Bias, strategy.CapturePredictionSnapshot().ExportParameters().Bias);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void UnsupportedModelInputPoliciesRejectPredictorsWithoutRewritingLegacyFiles(int policy)
    {
        var learned = new LearnedScoringStrategy.WeightsData { Version = 6, Weights = new double[CandidateFeatures.FeatureCount], Bias = .7, ModelInputPolicyVersion = policy };
        Assert.False(LearnedScoringStrategy.IsValidParameters(learned));
        Assert.Null(LearnedScoringStrategy.FromParameters(learned));
        var path = Path.Join(_directory, "unknown-input-policy.json");
        File.WriteAllText(path, JsonSerializer.Serialize(learned));
        var before = File.ReadAllBytes(path);
        Assert.False(new LearnedScoringStrategy(path).HasOwnWeights);
        Assert.Equal(before, File.ReadAllBytes(path));
        using var seed = new NeuralScoringStrategy();
        var neural = seed.CaptureTrainingCheckpoint();
        neural.ModelInputPolicyVersion = policy;
        Assert.False(NeuralScoringStrategy.IsValidParameters(neural));
        Assert.Null(NeuralScoringStrategy.FromParameters(neural));
    }

    [Fact]
    public void LegacyInputPolicyRemainsPinnedAcrossCopiesWhileNewFittingSelectsCurrentPolicy()
    {
        var weights = new double[CandidateFeatures.FeatureCount];
        weights[(int)FeatureIndex.PopularityScore] = .4;
        var initial = new LearnedScoringStrategy.WeightsData { Version = 6, Weights = weights, Bias = .3 };
        var legacy = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var probe = new CandidateFeatures { IsExternalCandidate = true, HasPopularityMetadata = true, PopularityScore = .9 };
        var score = legacy.Score(probe);
        Assert.Equal(.66, score, precision: 12);
        var snapshot = legacy.CapturePredictionSnapshot();
        var challenger = legacy.CreateChallenger();
        Assert.Equal(score, challenger.Score(probe));
        Assert.Equal(0, snapshot.ExportParameters().ModelInputPolicyVersion);
        Assert.True(challenger.Train(CurrentRows(12, 4)));
        Assert.Equal(ModelInputFeatures.CurrentPolicyVersion, challenger.CapturePredictionSnapshot().ExportParameters().ModelInputPolicyVersion);
        Assert.Equal(score, legacy.Score(probe));
        Assert.Equal(score, snapshot.Score(probe));
        var current = LearnedScoringStrategy.FromAcceptedParameters(snapshot.ExportParameters());
        var currentData = current.CapturePredictionSnapshot().ExportParameters();
        currentData.ModelInputPolicyVersion = ModelInputFeatures.CurrentPolicyVersion;
        currentData.ImputationMeans = new double[CandidateFeatures.FeatureCount];
        current = LearnedScoringStrategy.FromAcceptedParameters(currentData);
        Assert.Equal(.3, current.Score(probe), precision: 12);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CalibrationClockAtEligibilityThresholdIsCapturedWithoutSleeping(bool neural)
    {
        var clock = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fit = CurrentRows(neural ? 30 : 12, 4);
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        foreach (var row in fit.Concat(calibration))
        {
            row.GeneratedAtUtc = clock;
            row.SampleWeight = .01;
            Assert.Equal(.01, row.ComputeEffectiveWeight(clock));
            Assert.True(row.ComputeEffectiveWeight(clock.AddSeconds(1)) < .01);
        }

        if (neural)
        {
            using var strategy = new NeuralScoringStrategy();
            Assert.True(strategy.TrainWithCalibration(fit, calibration, clock));
            Assert.NotNull(strategy.GetFinalCalibrationResult());
            Assert.False(strategy.TrainWithCalibration(fit, calibration, clock.AddSeconds(1)));
            Assert.Null(strategy.GetFinalCalibrationResult());
        }
        else
        {
            var strategy = new LearnedScoringStrategy();
            Assert.True(strategy.TrainWithCalibration(fit, calibration, clock));
            Assert.NotNull(strategy.GetFinalCalibrationResult());
            Assert.False(strategy.TrainWithCalibration(fit, calibration, clock.AddSeconds(1)));
        }
    }

    [Theory]
    [InlineData(false, 0, false, 0)]
    [InlineData(false, 1, false, .8)]
    [InlineData(false, 0, true, .2)]
    [InlineData(true, 0, false, 0)]
    [InlineData(true, 1, false, .8)]
    [InlineData(true, 0, true, .2)]
    public void PublicRefitUsesCompatiblePopularityPriorAndMatchingCurrentNormalization(bool neural, int priorPolicy, bool localFitting, double expected)
    {
        var fitting = CurrentRows(30, 4);
        foreach (var (row, index) in fitting.Select((row, index) => (row, index)))
        {
            var measuredSupport = index % 2 == 0 ? 0 : .4;
            row.Features.IsExternalCandidate = !localFitting;
            row.Features.HasPopularityMetadata = true;
            row.Features.PopularityScore = localFitting ? measuredSupport : .9;
            row.Features.MarkExternalFeatureKnown(FeatureIndex.PopularityScore);
        }

        var originals = fitting.Select(row => JsonSerializer.Serialize(row.Features)).ToArray();
        var heldOut = CurrentRows(30, 4);
        foreach (var row in heldOut) { row.Features.HasPopularityMetadata = true; row.Features.PopularityScore = 1; }
        if (neural)
        {
            using var seed = new NeuralScoringStrategy();
            var initial = seed.CaptureTrainingCheckpoint();
            initial.ModelInputPolicyVersion = priorPolicy;
            initial.ImputationMeans = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
            using var incumbent = NeuralScoringStrategy.FromParameters(initial)!;
            using var challenger = incumbent.CreateChallenger()!;
            var frozen = incumbent.CapturePredictionSnapshot()!;
            var before = JsonSerializer.Serialize(incumbent.CaptureTrainingCheckpoint());
            var score = frozen.Score(fitting[0].Features);
            Assert.True(challenger.Train(fitting, heldOut));
            var fitted = challenger.CaptureTrainingCheckpoint();
            Assert.Equal(1, fitted.ModelInputPolicyVersion);
            Assert.Equal(expected, fitted.ImputationMeans![16], 12);
            var vectors = fitting.Select(row => row.Features.ToModelVector(fitted.ImputationMeans, 1)).ToArray();
            var (means, deviations) = LearnedScoringStrategy.ComputeFeatureStatistics(vectors);
            Assert.Equal(means, fitted.FeatureMeans);
            Assert.Equal(deviations, fitted.FeatureStdDevs);
            Assert.Equal(before, JsonSerializer.Serialize(incumbent.CaptureTrainingCheckpoint()));
            Assert.Equal(score, frozen.Score(fitting[0].Features));
        }
        else
        {
            var initial = new LearnedScoringStrategy.WeightsData
            {
                Version = 6, TrainingGeneration = 1, Weights = new double[CandidateFeatures.FeatureCount], Bias = .3,
                ModelInputPolicyVersion = priorPolicy, ImputationMeans = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray()
            };
            var incumbent = LearnedScoringStrategy.FromAcceptedParameters(initial);
            var frozen = incumbent.CapturePredictionSnapshot();
            var challenger = incumbent.CreateChallenger();
            var before = JsonSerializer.Serialize(frozen.ExportParameters());
            var score = frozen.Score(fitting[0].Features);
            Assert.True(challenger.Train(fitting, heldOut));
            var fitted = challenger.CapturePredictionSnapshot().ExportParameters();
            Assert.Equal(1, fitted.ModelInputPolicyVersion);
            Assert.Equal(expected, fitted.ImputationMeans![16], 12);
            var vectors = fitting.Select(row => row.Features.ToModelVector(fitted.ImputationMeans, 1)).ToArray();
            var (means, deviations) = LearnedScoringStrategy.ComputeFeatureStatistics(vectors);
            Assert.Equal(means, fitted.FeatureMeans);
            Assert.Equal(deviations, fitted.FeatureStdDevs);
            Assert.Equal(before, JsonSerializer.Serialize(incumbent.CapturePredictionSnapshot().ExportParameters()));
            Assert.Equal(score, frozen.Score(fitting[0].Features));
            if (priorPolicy == 0 && !localFitting)
            {
                var migrated = LearnedScoringStrategy.FromAcceptedParameters(initial);
                initial.ModelInputPolicyVersion = 1;
                initial.ImputationMeans[16] = 0;
                var compatible = LearnedScoringStrategy.FromAcceptedParameters(initial);
                Assert.True(migrated.Train(fitting));
                Assert.True(compatible.Train(fitting));
                Assert.Equal(migrated.LastValidationLoss, compatible.LastValidationLoss);
                Assert.Equal(migrated.LastBaselineValidationLoss, compatible.LastBaselineValidationLoss);
                Assert.Equal(JsonSerializer.Serialize(migrated.CapturePredictionSnapshot().ExportParameters()), JsonSerializer.Serialize(compatible.CapturePredictionSnapshot().ExportParameters()));
            }
        }

        Assert.Equal(originals, fitting.Select(row => JsonSerializer.Serialize(row.Features)));
    }

    [Theory]
    [InlineData(0, .9)]
    [InlineData(1, .2)]
    public void NeuralInputPolicyPersistsThroughLiveSnapshotChallengerAndReloadScoring(int policy, double expectedInput)
    {
        using var seed = new NeuralScoringStrategy();
        var parameters = seed.CaptureTrainingCheckpoint();
        foreach (var values in new[] { parameters.WeightsIH, parameters.BiasH1, parameters.WeightsH1H2, parameters.BiasH2, parameters.WeightsH2H3, parameters.BiasH3, parameters.WeightsH3H4, parameters.BiasH4, parameters.WeightsH4O }) Array.Clear(values);
        parameters.WeightsIH[(int)FeatureIndex.PopularityScore] = 1;
        parameters.WeightsH1H2[0] = 1;
        parameters.WeightsH2H3[0] = 1;
        parameters.WeightsH3H4[0] = 1;
        parameters.WeightsH4O[0] = 1;
        parameters.BiasOutput = 0;
        parameters.TrainingGeneration = 1;
        parameters.ModelInputPolicyVersion = policy;
        parameters.ImputationMeans = Enumerable.Repeat(.2, CandidateFeatures.FeatureCount).ToArray();
        using var live = NeuralScoringStrategy.FromParameters(parameters)!;
        using var challenger = live.CreateChallenger()!;
        var snapshot = live.CapturePredictionSnapshot()!;
        var path = Path.Join(_directory, "neural-input-policy.json");
        File.WriteAllText(path, JsonSerializer.Serialize(live.CaptureTrainingCheckpoint()));
        using var reloaded = new NeuralScoringStrategy(path);
        var probe = new CandidateFeatures { IsExternalCandidate = true, HasPopularityMetadata = true, PopularityScore = .9 };
        var expected = 1 / (1 + Math.Exp(-expectedInput));
        foreach (var predictor in new IScoringStrategy[] { live, challenger, snapshot, reloaded }) Assert.Equal(expected, predictor.Score(probe), precision: 12);
        Assert.Equal(policy, snapshot.ModelInputPolicyVersion);
        Assert.Equal(policy, challenger.CaptureTrainingCheckpoint().ModelInputPolicyVersion);
        Assert.Equal(policy, reloaded.CaptureTrainingCheckpoint().ModelInputPolicyVersion);
    }

    [Fact]
    public void EpochZeroRetainsLegacyNeuralPolicyNormalizationAndEveryAdamMomentAfterAttemptedMigration()
    {
        var fit = CurrentRows(30, 4);
        using var seed = new NeuralScoringStrategy();
        Assert.True(seed.Train(fit));
        var original = seed.CaptureTrainingCheckpoint();
        original.ModelInputPolicyVersion = 0;
        original.FeatureMeans = Enumerable.Repeat(.2, CandidateFeatures.FeatureCount).ToArray();
        original.FeatureStdDevs = Enumerable.Repeat(.4, CandidateFeatures.FeatureCount).ToArray();
        using var strategy = NeuralScoringStrategy.FromParameters(original)!;
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        foreach (var row in calibration) row.Label = strategy.Score(row.Features);
        Assert.True(strategy.TrainWithCalibration(fit, calibration, ReferenceTime));
        Assert.Equal(0, strategy.GetFinalCalibrationResult()!.SelectedEpoch);
        Assert.Equal(0, strategy.GetFinalCalibrationResult()!.InitialLoss);
        original.TrainingGeneration++;
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(strategy.CaptureTrainingCheckpoint()));
        using var restarted = NeuralScoringStrategy.FromParameters(strategy.CaptureTrainingCheckpoint())!;
        Assert.True(strategy.Train(fit));
        Assert.True(restarted.Train(fit));
        Assert.Equal(JsonSerializer.Serialize(strategy.CaptureTrainingCheckpoint()), JsonSerializer.Serialize(restarted.CaptureTrainingCheckpoint()));
    }

    [Fact]
    public void EpochZeroRetainsLegacyLearnedPolicyNormalizationAndClampCoordinatesAfterAttemptedMigration()
    {
        var initial = new LearnedScoringStrategy.WeightsData
        {
            Version = 6, TrainingGeneration = 1, Weights = DefaultWeights.CreateWeightArray(), Bias = .3,
            FeatureMeans = Enumerable.Repeat(.2, CandidateFeatures.FeatureCount).ToArray(),
            FeatureStdDevs = Enumerable.Repeat(.4, CandidateFeatures.FeatureCount).ToArray(),
            ImputationMeans = Enumerable.Repeat(.1, CandidateFeatures.FeatureCount).ToArray()
        };
        var strategy = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var original = strategy.CapturePredictionSnapshot().ExportParameters();
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        foreach (var row in calibration) row.Label = strategy.Score(row.Features);
        Assert.True(strategy.TrainWithCalibration(CurrentRows(12, 4), calibration, ReferenceTime));
        Assert.Equal(0, strategy.GetFinalCalibrationResult()!.SelectedEpoch);
        Assert.Equal(0, strategy.GetFinalCalibrationResult()!.InitialLoss);
        original.TrainingGeneration++;
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(strategy.CapturePredictionSnapshot().ExportParameters()));
    }

    [Fact]
    public void RetirementReceiptSurvivesNoPublicationTrainingBeforeAnOldBundleIsRestored()
    {
        var statePath = Path.Join(_directory, "retirement-before-attempt.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath))
        {
            Assert.Equal("Provisional", seed.GetDiagnosticsSnapshot().ValidationLevel);
        }
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var original = File.ReadAllBytes(bundlePath);
        var bundle = new AcceptedModelStore(statePath).Read()!;
        var retiredAt = bundle.TrainedAtUtc.AddDays(1);
        var assessmentPath = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(assessmentPath))!;
        journal["ModelRetired"] = true;
        journal["RetiredAtUtc"] = retiredAt;
        journal["AcceptedModelRevision"] = 0;
        journal["Decision"] = null;
        File.WriteAllText(assessmentPath, journal.ToJsonString());
        File.Delete(bundlePath);
        using (var retired = Create(statePath))
        {
            retired.TrainValidated(CurrentRows(12, 4), [], false, TestContext.Current.CancellationToken);
        }

        var rewritten = EnsembleScoringStrategy.ReadAssessment(assessmentPath, true)!;
        Assert.True(rewritten.ModelRetired);
        Assert.Equal(retiredAt, rewritten.RetiredAtUtc);
        Assert.Equal(0, rewritten.AcceptedModelRevision);
        Assert.False(File.Exists(bundlePath));
        File.WriteAllBytes(bundlePath, original);
        using var restored = Create(statePath);
        var probe = CurrentRows(1, 4)[0].Features;
        Assert.Equal(new HeuristicScoringStrategy(1).Score(probe), restored.Score(probe));
        Assert.Equal(0, restored.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(original, File.ReadAllBytes(bundlePath));
    }

    [Fact]
    public void FixedMixtureRefreshCommitFailureDoesNotPublishFittedParameters()
    {
        var statePath = Path.Join(_directory, "failed-frozen-refresh.json");
        using var ensemble = CreateFixedMixtureEnsemble(statePath);
        var probe = CurrentRows(1, 4)[0].Features;
        var score = ensemble.Score(probe);
        var generation = ensemble.LearnedStrategy.CapturePredictionSnapshot().ExportParameters().TrainingGeneration;
        var spent = ensemble.GetAcceptedObservationIds()!.Order().ToArray();
        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        var backup = path + ".before";
        File.Move(path, backup);
        Directory.CreateDirectory(path);
        var before = File.ReadAllBytes(backup);
        Assert.True(ensemble.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
        Assert.Equal("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
        Assert.False(ensemble.LastAdmission.Accepted);
        Assert.Null(ensemble.LastAdmission.ProvisionalServing);
        var assessment = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
        Assert.Equal("CheckpointCommitFailed", assessment.Decision!.Reason);
        Assert.Null(assessment.Decision.ProvisionalServing);
        Assert.Equal(8, assessment.AcceptedModelRevision);
        Assert.Equal(score, ensemble.Score(probe));
        Assert.Equal(generation, ensemble.LearnedStrategy.CapturePredictionSnapshot().ExportParameters().TrainingGeneration);
        Assert.Equal(before, File.ReadAllBytes(backup));
        Assert.True(Directory.Exists(path));
        Directory.Delete(path);
        File.Move(backup, path);
        Assert.True(ensemble.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
        Assert.Equal("ProvisionalFixedMixtureRefresh", ensemble.LastAdmission.Reason);
        Assert.Equal(generation + 1, new AcceptedModelStore(statePath).Read()!.Learned.TrainingGeneration);
        Assert.Equal(spent, ensemble.GetAcceptedObservationIds()!.Order());
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("empty")]
    [InlineData("sparse")]
    [InlineData("acceptance")]
    [InlineData("mixed-acceptance")]
    [InlineData("fitting-overlap")]
    [InlineData("alias-overlap")]
    [InlineData("nonfinite")]
    [InlineData("duplicates")]
    [InlineData("different-derivation")]
    public void IneligibleCalibrationRetainsTheEstablishedFinalPassWithoutClaimingCheckpointEvidence(string fault)
    {
        var fit = CurrentRows(12, 4);
        TrainingExample[]? calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        switch (fault)
        {
            case "absent": calibration = null; break;
            case "empty": calibration = []; break;
            case "sparse": calibration = calibration.Take(2).ToArray(); break;
            case "acceptance": calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0).ToArray(); break;
            case "mixed-acceptance": calibration = calibration.Append(CurrentHoldout().First(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0)).ToArray(); break;
            case "fitting-overlap": calibration = calibration.Append(fit[0].Copy()).ToArray(); break;
            case "alias-overlap": calibration[0] = calibration[0].WithObservationBinding(calibration[0].ObservationId, [fit[0].ObservationId], false); break;
            case "nonfinite": typeof(CandidateFeatures).GetField("_genreSimilarity", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(calibration[0].Features, double.NaN); break;
            case "duplicates": calibration = [calibration[0], calibration[0].Copy(), calibration[0].Copy()]; break;
            case "different-derivation":
                foreach (var row in calibration)
                {
                    row.Features.FeatureDerivationVersion--;
                }

                break;
            default: throw new ArgumentException("Unknown calibration fault.", nameof(fault));
        }

        var initial = new LearnedScoringStrategy.WeightsData { Version = 6, TrainingGeneration = 1, Weights = new double[CandidateFeatures.FeatureCount], Bias = .70 };
        var ordinary = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var calibrated = LearnedScoringStrategy.FromAcceptedParameters(initial);
        Assert.True(ordinary.Train(fit));
        Assert.True(calibrated.TrainWithCalibration(fit, calibration));
        var expected = ordinary.CapturePredictionSnapshot().ExportParameters();
        var actual = calibrated.CapturePredictionSnapshot().ExportParameters();
        Assert.Equal(expected.Weights, actual.Weights);
        Assert.Equal(expected.Bias, actual.Bias);
        Assert.Equal(expected.FeatureMeans, actual.FeatureMeans);
        Assert.Equal(expected.FeatureStdDevs, actual.FeatureStdDevs);
        Assert.Equal(expected.ImputationMeans, actual.ImputationMeans);
        Assert.Equal(expected.TrainingGeneration, actual.TrainingGeneration);
        Assert.Null(calibrated.GetFinalCalibrationResult());
        if (calibration is not null) Assert.True(double.IsNaN(calibrated.LastValidationLoss));
    }

    [Theory]
    [InlineData(.70)]
    [InlineData(.80)]
    public void CalibrationCanRetainTheStartCheckpointWithoutChangingGradientsOrGenerationBudget(double calibrationLabel)
    {
        var fit = CurrentRows(12, 4);
        foreach (var row in fit) row.Label = .70;
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        foreach (var row in calibration) row.Label = calibrationLabel;
        var initial = new LearnedScoringStrategy.WeightsData { Version = 6, TrainingGeneration = 1, Weights = new double[CandidateFeatures.FeatureCount], Bias = .70 };
        var strategy = LearnedScoringStrategy.FromAcceptedParameters(initial);
        Assert.True(strategy.TrainWithCalibration(fit, calibration));
        var evidence = strategy.GetFinalCalibrationResult()!;
        Assert.Equal(0, evidence.SelectedEpoch);
        Assert.Equal(evidence.InitialLoss, evidence.BestLoss);
        Assert.Equal(evidence.BestLoss, evidence.FinalLoss);
        var parameters = strategy.CapturePredictionSnapshot().ExportParameters();
        Assert.Equal(initial.Weights, parameters.Weights);
        Assert.Equal(initial.Bias, parameters.Bias);
        Assert.Equal(2, parameters.TrainingGeneration);
        Assert.False(strategy.TrainWithCalibration(CurrentRows(2, 5), calibration));
        Assert.Null(strategy.GetFinalCalibrationResult());
        Assert.Equal(parameters.Weights, strategy.GetCurrentWeights());
    }

    [Fact]
    public void SelectedCalibrationCheckpointPersistsWithFittingOnlyNormalizationAndImputation()
    {
        var fit = CurrentRows(40, 4);
        for (var index = 0; index < fit.Length; index++)
        {
            fit[index].Features.GenreSimilarity = index % 10 / 10d;
            fit[index].Features.CombinedCriticScore = index % 7 / 7d;
            fit[index].Features.HasRatingMetadata = true;
        }

        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        foreach (var row in calibration)
        {
            row.Label = .80;
            row.Features.HasRatingMetadata = false;
            row.Features.CombinedCriticScore = .999;
        }

        var weights = new double[CandidateFeatures.FeatureCount];
        weights[(int)FeatureIndex.GenreSimilarity] = .1;
        var initial = new LearnedScoringStrategy.WeightsData { Version = 6, TrainingGeneration = 1, Weights = weights, Bias = .70 };
        var path = Path.Join(_directory, "selected-epoch-weights.json");
        File.WriteAllText(path, JsonSerializer.Serialize(initial));
        var strategy = new LearnedScoringStrategy(path);
        Assert.True(strategy.TrainWithCalibration(fit, calibration));
        var parameters = strategy.CapturePredictionSnapshot().ExportParameters();
        var fittingImputation = ModelInputFeatures.FitImputation(fit, Enumerable.Range(0, fit.Length).ToArray(), null);
        var fittingVectors = fit.Select(row => row.Features.ToModelVector(fittingImputation)).ToArray();
        var (means, deviations) = LearnedScoringStrategy.ComputeFeatureStatistics(fittingVectors);
        Assert.Equal(fittingImputation, parameters.ImputationMeans);
        Assert.Equal(means, parameters.FeatureMeans);
        Assert.Equal(deviations, parameters.FeatureStdDevs);
        var limits = TrainingMath.RebaseLimits((Enumerable.Repeat(2d, CandidateFeatures.FeatureCount).ToArray(), new[] { 1d }), null, null, means, deviations);
        Assert.Equal(limits.Weights, parameters.WeightLimits);
        Assert.Equal(limits.Biases[0], parameters.BiasLimit);
        Assert.Equal(LearnedScoringStrategy.CurrentWeightsVersion, parameters.Version);
        Assert.Equal(initial.TrainingGeneration + 1, parameters.TrainingGeneration);
        var evidence = strategy.GetFinalCalibrationResult()!;
        Assert.Equal(evidence.BestLoss, TrainingMath.ValidationLoss(calibration, strategy, ReferenceTime, LearnedScoringStrategy.MinSampleWeight, double.NaN), precision: 12);
        var restarted = new LearnedScoringStrategy(path);
        Assert.Equal(parameters.Weights, restarted.GetCurrentWeights());
        Assert.Equal(parameters.Bias, restarted.CapturePredictionSnapshot().ExportParameters().Bias);
        Assert.Equal(parameters.TrainingGeneration, restarted.CapturePredictionSnapshot().ExportParameters().TrainingGeneration);
        Assert.Equal(calibration.Select(row => strategy.Score(row.Features)), calibration.Select(row => restarted.Score(row.Features)));
        Assert.Null(restarted.GetFinalCalibrationResult());
    }

    [Theory]
    [InlineData("upgrade", 0)]
    [InlineData("upgrade", 1)]
    [InlineData("reserved-digest", 0)]
    [InlineData("reserved-digest", 1)]
    [InlineData("reserved-wildcard", 0)]
    [InlineData("reserved-wildcard", 1)]
    [InlineData("reserved-budget", 0)]
    [InlineData("reserved-budget", 1)]
    public void UnchangedProvisionalInputsUpgradePolicyOnceWithoutBypassingAcceptanceReservations(string scenario, int previousPolicyVersion)
    {
        var statePath = Path.Join(_directory, "provisional-policy-upgrade.json");
        var fit = CurrentRows(520, 4);
        var holdout = CurrentHoldout();
        using (var original = CreateFixedMixtureEnsemble(statePath))
        {
            Assert.True(original.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        }

        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var old = new AcceptedModelStore(statePath).Read()!;
        var oldSpent = new AcceptedModelStore(statePath).ReadSpentAcceptanceIds(old);
        var json = JsonNode.Parse(File.ReadAllText(bundlePath))!.AsObject();
        if (previousPolicyVersion == 0) json.Remove("ProvisionalOperatingPolicyVersion");
        else json["ProvisionalOperatingPolicyVersion"] = previousPolicyVersion;
        File.WriteAllText(bundlePath, json.ToJsonString());
        var assessmentPath = statePath + ".assessment.json";
        var assessment = JsonNode.Parse(File.ReadAllText(assessmentPath))!;
        var reservations = new JsonArray();
        if (scenario == "reserved-digest") reservations.Add(old.OperatingInputDigest);
        if (scenario == "reserved-wildcard") reservations.Add("*");
        if (scenario == "reserved-budget")
        {
            for (var index = 0; index < 256; index++) reservations.Add(index.ToString("X64", System.Globalization.CultureInfo.InvariantCulture));
        }
        assessment["ReservedOperatingInputDigests"] = reservations;
        File.WriteAllText(assessmentPath, assessment.ToJsonString());
        var before = File.ReadAllBytes(bundlePath);
        var ledger = File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!);
        using var upgraded = Create(statePath);
        upgraded.SetPinnedNeuralTrainingPrior(new NeuralScoringStrategy.PredictionSnapshot(old.Neural!, old.NeuralFeatureDerivationVersion));
        Assert.Equal(scenario == "upgrade", upgraded.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var after = new AcceptedModelStore(statePath).Read()!;
        Assert.Equal(old.OperatingInputDigest, after.OperatingInputDigest);
        Assert.Equal(ledger, File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!));
        Assert.Equal(oldSpent.Order(), upgraded.GetAcceptedObservationIds()!.Order());
        Assert.Equal(scenario == "upgrade" ? EnsembleScoringStrategy.CurrentProvisionalOperatingPolicyVersion : previousPolicyVersion, after.ProvisionalOperatingPolicyVersion);
        if (scenario != "upgrade") Assert.Equal(before, File.ReadAllBytes(bundlePath));
        var published = File.ReadAllBytes(bundlePath);
        Assert.False(upgraded.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(published, File.ReadAllBytes(bundlePath));
        Assert.False(upgraded.LastAdmission!.Accepted);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void UnknownPolicyPreservesSpentReceiptsButRequiresFreshIndependentRecovery(bool previousParameterSchema, bool damagedLedger, bool missingAssessment)
    {
        var statePath = Path.Join(_directory, "unknown-policy-recovery.json");
        if (previousParameterSchema)
        {
            WritePreviousSnapshot(statePath, PreviousBundle(Rows(520, 1)));
        }
        else
        {
            using var seed = CreateFixedMixtureEnsemble(statePath);
        }

        var store = new AcceptedModelStore(statePath);
        var previous = store.Read() ?? JsonSerializer.Deserialize<AcceptedModelBundle>(File.ReadAllText(AcceptedModelStore.GetBundlePath(statePath)!))!;
        var spent = store.ReadSpentAcceptanceIds(previous);
        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["ProvisionalOperatingPolicyVersion"] = 99;
        if (missingAssessment)
        {
            previous.Revision = 8;
            json["Revision"] = 8;
            File.Delete(statePath + ".assessment.json");
        }

        File.WriteAllText(path, json.ToJsonString());
        Assert.Null(store.Read(out var superseded, out var knownRevision));
        Assert.Equal(previous.Revision, knownRevision);
        Assert.Null(superseded);
        if (damagedLedger)
        {
            File.AppendAllText(AcceptedModelStore.GetLedgerPath(statePath)!, "corrupt receipt\n");
            Assert.Throws<InvalidDataException>(() => store.ReadSpentAcceptanceIds(null, true));
        }
        else
        {
            Assert.Equal(spent.Order(), store.ReadSpentAcceptanceIds(null, true).Order());
        }

        var before = File.ReadAllBytes(path);
        using var recovering = Create(statePath);
        recovering.SetPinnedNeuralTrainingPrior(null);
        recovering.TrainValidated(CurrentRows(240, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.NotEqual("Provisional", recovering.GetDiagnosticsSnapshot().ValidationLevel);
        var fit = MixedCurrentRows(240, 7);
        var holdout = MixedCurrentHoldout(8);
        Assert.Equal(!damagedLedger, recovering.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        if (damagedLedger)
        {
            Assert.Equal(before, File.ReadAllBytes(path));
            return;
        }

        Assert.True(recovering.LastAdmission!.Accepted);
        var replacement = Assert.IsType<AcceptedModelBundle>(store.Read());
        Assert.False(replacement.IsProvisional);
        Assert.True(replacement.Revision > previous.Revision);
        Assert.True(spent.IsSubsetOf(store.ReadSpentAcceptanceIds(replacement)));
        Assert.NotEmpty(replacement.AcceptanceObservationIds);
    }

    [Theory]
    [InlineData("mixture")]
    [InlineData("loss")]
    [InlineData("titles")]
    [InlineData("mixture", "UnchangedOperatingInputs")]
    [InlineData("loss", "UnchangedOperatingInputs")]
    [InlineData("titles", "UnchangedOperatingInputs")]
    [InlineData("mixture", "RejectedIndependentUtility")]
    [InlineData("loss", "RejectedIndependentUtility")]
    [InlineData("titles", "ProvisionalParametersRetained")]
    public void SameRevisionJournalCannotReplaceTheBundlesActualFixedRefreshDiagnostics(string mismatch, string? cycleReason = null)
    {
        var statePath = Path.Join(_directory, "same-revision-mismatched-diagnostics.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath))
        {
            Assert.True(seed.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
        }

        var bundle = new AcceptedModelStore(statePath).Read()!;
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        var journalPath = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(journalPath))!;
        var decision = journal["Decision"]!;
        if (cycleReason is not null) decision["Reason"] = cycleReason;
        if (mismatch == "mixture")
        {
            decision["Candidate"]!["Learned"] = bundle.Mixture.Learned - .01;
            decision["ProvisionalServing"]!["FrozenIncumbentMixture"]!["Learned"] = bundle.Mixture.Learned - .01;
        }
        else
        {
            var property = mismatch == "loss" ? "MixtureLoss" : "Titles";
            decision["ProvisionalServing"]!["SelectedCalibration"]![property] = mismatch == "loss"
                ? JsonValue.Create(bundle.CalibrationLoss / 2)
                : JsonValue.Create(bundle.CalibrationTitleCount + 1);
            decision["ProvisionalServing"]!["FrozenIncumbentCalibration"]![property] = decision["ProvisionalServing"]!["SelectedCalibration"]![property]!.DeepClone();
            if (mismatch == "titles")
            {
                decision["ProvisionalServing"]!["AttemptedCalibration"]![property] = bundle.CalibrationTitleCount + 1;
                decision["ProvisionalServing"]!["MaturityTargetCalibration"]![property] = bundle.CalibrationTitleCount + 1;
            }
        }

        File.WriteAllText(journalPath, journal.ToJsonString());
        Assert.NotNull(EnsembleScoringStrategy.ReadAssessment(journalPath, true));
        using var restarted = Create(statePath);
        Assert.Null(restarted.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
        Assert.Equal(bundle.Mixture.Alpha, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
    }

    [Fact]
    public void RetirementJournalWithAnOldCompletedDecisionCannotAdvertiseRemovedModelCalibration()
    {
        var statePath = Path.Join(_directory, "retirement-stale-diag.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath))
        {
            Assert.True(seed.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
        }

        var bundle = new AcceptedModelStore(statePath).Read()!;
        var journalPath = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(journalPath))!;
        journal["ModelRetired"] = true;
        journal["RetiredAtUtc"] = bundle.TrainedAtUtc.AddDays(1);
        journal["AcceptedModelRevision"] = 0;
        File.WriteAllText(journalPath, journal.ToJsonString());
        File.Delete(AcceptedModelStore.GetBundlePath(statePath)!);
        using var retired = Create(statePath);
        Assert.Null(retired.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
        Assert.NotEqual("ProvisionalFixedMixtureRefresh", retired.LastAdmission?.Reason);
    }

    [Fact]
    public void ACompletedMetricOnlyPassClearsEarlierCalibrationCheckpointEvidence()
    {
        var fit = CurrentRows(12, 4);
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var strategy = new LearnedScoringStrategy();
        Assert.True(strategy.TrainWithCalibration(fit, calibration, ReferenceTime));
        Assert.NotNull(strategy.GetFinalCalibrationResult());
        Assert.True(strategy.Train(fit));
        Assert.Null(strategy.GetFinalCalibrationResult());
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("duplicate")]
    [InlineData("ambiguous")]
    public void UnknownPolicyCannotRecoverMalformedAcceptanceIdentities(string fault)
    {
        var statePath = Path.Join(_directory, "bad-policy-identities.json");
        using var seed = CreateFixedMixtureEnsemble(statePath);
        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["ProvisionalOperatingPolicyVersion"] = 99;
        if (fault == "empty") json["AcceptanceObservationIds"]![0] = Guid.Empty;
        if (fault == "duplicate") json["AcceptanceObservationIds"]![1] = json["AcceptanceObservationIds"]![0]!.DeepClone();
        var text = json.ToJsonString();
        if (fault == "ambiguous") text = text.Replace("\"AcceptanceObservationIds\":", "\"AcceptanceObservationIds\":[],\"AcceptanceObservationIds\":", StringComparison.Ordinal);
        File.WriteAllText(path, text);
        var store = new AcceptedModelStore(statePath);
        Assert.Throws<InvalidDataException>(() => store.ReadSpentAcceptanceIds(null, true));
        using var recovering = Create(statePath);
        recovering.TrainValidated(MixedCurrentRows(240, 7), MixedCurrentHoldout(8), false, TestContext.Current.CancellationToken);
        Assert.Equal(text, File.ReadAllText(path));
        Assert.False(recovering.LastAdmission?.Accepted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void UnsupportedOldPolicyCalibrationDoesNotRepeatTrainingOrReleaseReceipts(int previousPolicyVersion)
    {
        var statePath = Path.Join(_directory, "expired-policy-calibration.json");
        var fit = CurrentRows(520, 4);
        var holdout = CurrentHoldout();
        foreach (var row in holdout) row.GeneratedAtUtc = DateTime.UtcNow.AddDays(-8000);
        var now = DateTime.UtcNow;
        Assert.False(EnsembleAdmissionEvaluator.HasServingCalibrationSupport(holdout, now));
        using var ensemble = CreateFixedMixtureEnsemble(statePath);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var calibration = holdout.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var prepare = typeof(EnsembleScoringStrategy).GetMethod("PrepareChallengers", flags)!;
        var context = prepare.Invoke(ensemble, [fit, null, now])!;
        var bounds = context.GetType().GetProperty("Bounds")!.GetValue(context)!;
        var prior = ensemble.GetAcceptedNeuralPrediction();
        var digest = (string)typeof(EnsembleScoringStrategy).GetMethod("ComputeOperatingInputDigest", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [fit, calibration, bounds, prior])!;
        var bundle = new AcceptedModelStore(statePath).Read()!;
        bundle.ProvisionalOperatingPolicyVersion = previousPolicyVersion;
        bundle.OperatingInputDigest = digest;
        bundle.State.ObservedTrainingIds = bundle.State.ObservedTrainingIds!.Concat(fit.Select(row => row.ObservationId)).Distinct().ToArray();
        bundle.State.TrainingExampleCount = bundle.State.ObservedTrainingIds.Length;
        WritePreviousSnapshot(statePath, bundle);
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        var ledger = File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!);
        using var restarted = Create(statePath);
        restarted.SetPinnedNeuralTrainingPrior(prior);
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("UnchangedOperatingInputs", restarted.LastAdmission!.Reason);
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        Assert.Equal(ledger, File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!));
        Assert.Equal(previousPolicyVersion, new AcceptedModelStore(statePath).Read()!.ProvisionalOperatingPolicyVersion);
    }

    [Fact]
    public void CalibrationUsesCapturedTimeAcrossTheEffectiveWeightBoundary()
    {
        var captured = DateTime.UtcNow.AddMinutes(-2);
        var fit = CurrentRows(12, 4);
        var calibration = CurrentHoldout().Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).Take(3).ToArray();
        foreach (var row in calibration)
        {
            row.GeneratedAtUtc = captured.AddDays(-1);
            row.SampleWeight = (LearnedScoringStrategy.MinSampleWeight + 1e-10) * Math.Exp(TrainingExample.TemporalDecayConstant);
            row.Label = .80;
        }

        Assert.True(EnsembleAdmissionEvaluator.HasServingCalibrationSupport(calibration, captured));
        Assert.False(EnsembleAdmissionEvaluator.HasServingCalibrationSupport(calibration, DateTime.UtcNow));
        var initial = new LearnedScoringStrategy.WeightsData { Version = 6, TrainingGeneration = 1, Weights = new double[CandidateFeatures.FeatureCount], Bias = .70 };
        var coordinated = LearnedScoringStrategy.FromAcceptedParameters(initial);
        var standalone = LearnedScoringStrategy.FromAcceptedParameters(initial);
        Assert.True(coordinated.TrainWithCalibration(fit, calibration, captured));
        Assert.NotNull(coordinated.GetFinalCalibrationResult());
        Assert.True(standalone.TrainWithCalibration(fit, calibration));
        Assert.Null(standalone.GetFinalCalibrationResult());
        Assert.Equal(coordinated.GetFinalCalibrationResult()!.BestLoss, TrainingMath.ValidationLoss(calibration, coordinated, captured, LearnedScoringStrategy.MinSampleWeight, double.NaN), precision: 12);
    }

    [Theory]
    [InlineData("before-commit")]
    [InlineData("cancelled")]
    [InlineData("after-bundle-commit")]
    public void InterruptedProvisionalRefreshCannotExposeUncommittedSelectedDiagnostics(string boundary)
    {
        var referencePath = Path.Join(_directory, "reference-completed-refresh.json");
        using var reference = CreateFixedMixtureEnsemble(referencePath);
        Assert.True(reference.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
        var completed = reference.LastAdmission!;
        Assert.Equal("ProvisionalFixedMixtureRefresh", completed.Reason);
        var replacement = new AcceptedModelStore(referencePath).Read()!;
        var statePath = Path.Join(_directory, "interrupted-refresh.json");
        using var original = CreateFixedMixtureEnsemble(statePath);
        var incumbent = new AcceptedModelStore(statePath).Read()!;
        var probe = CurrentRows(1, 4)[0].Features;
        var oldScore = original.Score(probe);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(EnsembleScoringStrategy).GetMethod("RecordAdmissionAttempt", flags)!.Invoke(original, [completed, 520, ReferenceTime]);
        var pending = EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!;
        Assert.Equal(incumbent.Revision, pending.AcceptedModelRevision);
        Assert.Equal("ProvisionalServingPending", pending.Decision!.Reason);
        Assert.Null(pending.Decision.ProvisionalServing);
        Assert.Null(original.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
        if (boundary == "cancelled")
        {
            var commit = typeof(EnsembleScoringStrategy).GetMethod("CommitAcceptedChallenger", flags)!;
            var parameters = commit.GetParameters();
            var error = Assert.Throws<System.Reflection.TargetInvocationException>(() => commit.Invoke(original,
                [Activator.CreateInstance(parameters[0].ParameterType), completed, Array.Empty<Guid>(), Activator.CreateInstance(parameters[3].ParameterType), new CancellationToken(true), null]));
            Assert.IsType<OperationCanceledException>(error.InnerException);
        }
        if (boundary == "after-bundle-commit")
        {
            Assert.True(new AcceptedModelStore(statePath).Commit(replacement));
        }

        using var restarted = Create(statePath);
        var active = new AcceptedModelStore(statePath).Read()!;
        Assert.Equal(boundary == "after-bundle-commit" ? replacement.Revision : incumbent.Revision, active.Revision);
        Assert.Equal(boundary == "after-bundle-commit" ? replacement.Learned.TrainingGeneration : incumbent.Learned.TrainingGeneration, active.Learned.TrainingGeneration);
        Assert.Equal(active.Revision, restarted.GetDiagnosticsSnapshot().ModelRevision);
        Assert.Equal("Provisional", restarted.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.Null(restarted.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
        Assert.Null(restarted.GetDiagnosticsSnapshot().ProvisionalFrozenMixtureCalibrationLoss);
        Assert.NotEqual("ProvisionalFixedMixtureRefresh", restarted.LastAdmission?.Reason);
        if (boundary == "after-bundle-commit")
        {
            Assert.Null(restarted.LastAdmission);
            Assert.Equal(reference.Score(probe), restarted.Score(probe));
        }
        else
        {
            Assert.Equal("ProvisionalServingPending", restarted.LastAdmission!.Reason);
            Assert.Equal(oldScore, restarted.Score(probe));
        }
        var committed = EnsembleScoringStrategy.ReadAssessment(referencePath + ".assessment.json", true)!;
        Assert.Equal(replacement.Revision, committed.AcceptedModelRevision);
        Assert.Equal(completed, committed.Decision);
    }

    [Theory]
    [InlineData("newer-journal", false)]
    [InlineData("newer-journal", true)]
    [InlineData("older-journal", true)]
    [InlineData("no-model", true)]
    public void RevisionMismatchedAssessmentMergesProtectionWithoutOverlayingModelDiagnostics(string layout, bool recoveryRequired)
    {
        var statePath = Path.Join(_directory, "revision-overlay.json");
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var assessmentPath = statePath + ".assessment.json";
        byte[] oldBundle;
        string oldJournal;
        double oldScore;
        double newScore;
        var probe = CurrentRows(1, 4)[0].Features;
        using (var original = CreateFixedMixtureEnsemble(statePath))
        {
            oldBundle = File.ReadAllBytes(bundlePath);
            oldJournal = File.ReadAllText(assessmentPath);
            oldScore = original.Score(probe);
            Assert.True(original.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
            Assert.Equal("ProvisionalFixedMixtureRefresh", original.LastAdmission!.Reason);
            newScore = original.Score(probe);
        }

        var newBundle = new AcceptedModelStore(statePath).Read()!;
        var journal = JsonNode.Parse(layout == "older-journal" ? oldJournal : File.ReadAllText(assessmentPath))!;
        var seenRevision = journal["AcceptedModelRevision"]!.GetValue<long>();
        if (layout == "newer-journal") File.WriteAllBytes(bundlePath, oldBundle);
        if (layout == "no-model") File.Delete(bundlePath);
        var reservations = Enumerable.Range(0, 255).Select(index => index.ToString("X64", System.Globalization.CultureInfo.InvariantCulture)).Append("*").ToArray();
        journal["ReservedOperatingInputDigests"] = JsonSerializer.SerializeToNode(reservations);
        journal["IndependentRecoveryRequired"] = recoveryRequired;
        journal["AcceptanceBlockCursor"] = 42;
        File.WriteAllText(assessmentPath, journal.ToJsonString());
        var extraSpent = Rows(20, 77, permanentHoldout: true).Select(row => row.ObservationId).ToArray();
        new AcceptanceObservationLedger(AcceptedModelStore.GetLedgerPath(statePath), File.WriteAllText).Spend(extraSpent, [], true);
        var ledger = File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!);
        var before = File.Exists(bundlePath) ? File.ReadAllBytes(bundlePath) : null;
        using var restored = Create(statePath);
        var diagnostics = restored.GetDiagnosticsSnapshot();
        var activeRevision = layout switch { "no-model" => 0, "newer-journal" => 8, _ => newBundle.Revision };
        Assert.Equal(activeRevision, diagnostics.ModelRevision);
        Assert.Null(restored.LastAdmission);
        Assert.Null(diagnostics.ProvisionalCalibrationLoss);
        Assert.Null(diagnostics.ProvisionalFrozenMixtureCalibrationLoss);
        Assert.False(diagnostics.HasCurrentFeatureDerivationRankingValidation);
        var expectedScore = layout switch { "no-model" => new HeuristicScoringStrategy(1).Score(probe), "newer-journal" => oldScore, _ => newScore };
        Assert.Equal(expectedScore, restored.Score(probe));
        Assert.All(extraSpent, id => Assert.Contains(id, restored.GetAcceptedObservationIds()!));
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var reserved = (HashSet<string>)typeof(EnsembleScoringStrategy).GetField("_reservedOperatingInputs", flags)!.GetValue(restored)!;
        Assert.Equal(reservations.Order(), reserved.Order());
        Assert.Equal(42L, typeof(EnsembleScoringStrategy).GetField("_acceptanceBlockCursor", flags)!.GetValue(restored));
        Assert.Equal(recoveryRequired || layout == "no-model", typeof(EnsembleScoringStrategy).GetField("_requiresIndependentRecovery", flags)!.GetValue(restored));
        typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", flags)!.Invoke(restored, [ReferenceTime]);
        var saved = EnsembleScoringStrategy.ReadAssessment(assessmentPath, true)!;
        Assert.Equal(activeRevision, saved.AcceptedModelRevision);
        Assert.Equal(Math.Max(activeRevision, seenRevision), saved.HighestSeenAcceptedModelRevision);
        Assert.Null(saved.Decision);
        Assert.Equal(reservations.Order(), saved.ReservedOperatingInputDigests.Order());
        Assert.Equal(recoveryRequired || layout == "no-model", saved.IndependentRecoveryRequired);
        Assert.Equal(ledger, File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!));
        if (before is not null) Assert.Equal(before, File.ReadAllBytes(bundlePath));
    }

    [Theory]
    [InlineData("legacy", false)]
    [InlineData("ordinary", false)]
    [InlineData("retirement", false)]
    [InlineData("legacy", true)]
    [InlineData("ordinary", true)]
    [InlineData("retirement", true)]
    public void RollbackCannotReviveAWithdrawnModelOrLoseSuppressionOnJournalRewrite(string withdrawal, bool failedRewrite)
    {
        var statePath = Path.Join(_directory, "rollback-withdrawal.json");
        using var seed = CreateFixedMixtureEnsemble(statePath);
        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        var before = File.ReadAllBytes(path);
        var bundle = new AcceptedModelStore(statePath).Read()!;
        var assessmentPath = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(assessmentPath))!;
        var ids = Rows(20, 78, permanentHoldout: true).Select(row => row.ObservationId).ToArray();
        var evidence = new AdmissionUtility(.1, .8, null, null, .01);
        journal["AcceptedModelRevision"] = bundle.Revision + 1;
        if (withdrawal == "legacy")
        {
            journal["LegacyModelSuppressed"] = true;
            journal["LegacyWithdrawalUtility"] = JsonSerializer.SerializeToNode(evidence);
            journal["LegacyWithdrawalObservationIds"] = JsonSerializer.SerializeToNode(ids);
        }
        if (withdrawal == "ordinary")
        {
            journal["Decision"] = JsonSerializer.SerializeToNode(new AdmissionDecision(false, "IncumbentWithdrawnOnNewEvidence", default, new AdmissionEvidence(20, 20, 20, 20), evidence));
        }
        if (withdrawal == "retirement")
        {
            journal["AcceptedModelRevision"] = 0;
            journal["ModelRetired"] = true;
            journal["RetiredAtUtc"] = bundle.TrainedAtUtc.AddDays(1);
        }

        File.WriteAllText(assessmentPath, journal.ToJsonString());
        new AcceptanceObservationLedger(AcceptedModelStore.GetLedgerPath(statePath), File.WriteAllText).Spend(ids, [], true);
        var probe = CurrentRows(1, 4)[0].Features;
        var heuristic = new HeuristicScoringStrategy(1).Score(probe);
        using (var rolledBack = Create(statePath))
        {
            Assert.Equal(heuristic, rolledBack.Score(probe));
            Assert.Equal(0, rolledBack.GetDiagnosticsSnapshot().EffectiveAlpha);
            Assert.Null(rolledBack.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            if (failedRewrite)
            {
                File.Delete(assessmentPath);
                Directory.CreateDirectory(assessmentPath);
                typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", flags)!.Invoke(rolledBack, [ReferenceTime]);
                Directory.Delete(assessmentPath);
            }

            typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", flags)!.Invoke(rolledBack, [ReferenceTime]);
        }

        using var rewritten = Create(statePath);
        Assert.Equal(heuristic, rewritten.Score(probe));
        Assert.Equal(0, rewritten.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.False(rewritten.GetDiagnosticsSnapshot().HasCurrentFeatureDerivationRankingValidation);
        Assert.All(ids, id => Assert.Contains(id, rewritten.GetAcceptedObservationIds()!));
        Assert.True(EnsembleScoringStrategy.ReadAssessment(assessmentPath, true)!.IndependentRecoveryRequired);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("missing-selected")]
    [InlineData("null-selected")]
    [InlineData("missing-heuristic")]
    [InlineData("invalid-loss")]
    [InlineData("invalid-title-count")]
    [InlineData("invalid-independent-reason")]
    [InlineData("duplicate-loss")]
    [InlineData("null-independent-utility")]
    public void MalformedServingDiagnosticsCannotInventMetricsOrEraseRecoveryRestrictions(string fault)
    {
        var statePath = Path.Join(_directory, "trace-corruption.json");
        var holdout = Holdout();
        double[] scores;
        using (var first = Create(statePath))
        {
            Assert.True(first.TrainValidated(Rows(520, 1), holdout, false, TestContext.Current.CancellationToken));
            scores = holdout.Select(row => first.Score(row.Features)).ToArray();
        }

        var path = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(path))!;
        var trace = journal["Decision"]!["ProvisionalServing"]!;
        switch (fault)
        {
            case "missing-selected": trace.AsObject().Remove("SelectedCalibration"); break;
            case "null-selected": trace["SelectedCalibration"] = null; break;
            case "missing-heuristic": trace["SelectedCalibration"]!.AsObject().Remove("HeuristicLoss"); break;
            case "invalid-loss": trace["SelectedCalibration"]!["MixtureLoss"] = -1; break;
            case "invalid-title-count": trace["SelectedCalibration"]!["Titles"] = 0; break;
            case "invalid-independent-reason": trace["IndependentReason"] = "Accepted"; break;
            case "null-independent-utility": journal["Decision"]!["Utility"] = null; break;
            case "duplicate-loss":
                File.WriteAllText(path, journal.ToJsonString().Replace("\"LearnedLoss\":", "\"LearnedLoss\":0,\"LearnedLoss\":", StringComparison.Ordinal));
                break;
            default: throw new ArgumentException("Unknown trace fault.", nameof(fault));
        }

        if (fault != "duplicate-loss") File.WriteAllText(path, journal.ToJsonString());
        var bytes = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        using var loaded = Create(statePath);
        Assert.Equal("UnreadableAdmissionAssessment", loaded.LastAdmission!.Reason);
        Assert.Null(loaded.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
        Assert.Equal(scores, holdout.Select(row => loaded.Score(row.Features)).ToArray());
        loaded.TrainValidated(Rows(520, 4), holdout, false, TestContext.Current.CancellationToken);
        Assert.Equal(bytes, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        Assert.True(EnsembleScoringStrategy.ReadAssessment(path, true)!.IndependentRecoveryRequired);
    }

    [Fact]
    public void IntactDiscardedOptimizerIsValidatedButNeverLoadedOrBorrowed()
    {
        var statePath = Path.Join(_directory, "old-optimizer.json");
        var old = PreviousBundle(Rows(520, 1));
        int[] lengths = [38 * 76, 76 * 96, 96 * 48, 48 * 24, 24, 76, 96, 48, 24];
        old.Neural!.TrainingState = new NeuralTrainingState
        {
            Timestep = 1, FirstMoments = lengths.Select(length => new double[length]).ToArray(), SecondMoments = lengths.Select(length => new double[length]).ToArray(),
            InputWeightLimits = Enumerable.Repeat(2d, 38).ToArray(), InputBiasLimits = Enumerable.Repeat(2d, 76).ToArray()
        };
        WritePreviousSnapshot(statePath, old);
        Assert.Null(new AcceptedModelStore(statePath).Read(out var superseded));
        Assert.NotNull(superseded);
        Assert.Null(NeuralScoringStrategy.FromParameters(old.Neural));
        using var loaded = Create(statePath);
        Assert.True(loaded.TrainValidated(Rows(520, 1), Holdout(), false, TestContext.Current.CancellationToken));
        Assert.Equal("Provisional", loaded.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.Null(new AcceptedModelStore(statePath).Read()!.Neural);
    }

    [Fact]
    public void DamagedParametersCanRecoverOnFreshIndependentEvidenceWithoutRecyclingSpentTitles()
    {
        var statePath = Path.Join(_directory, "real-recovery.json");
        var old = PreviousBundle(Rows(520, 1));
        WritePreviousSnapshot(statePath, old);
        DamageSnapshot(statePath, "neural-bias");
        using (var recovering = Create(statePath))
        {
            recovering.TrainValidated(Rows(520, 1), Holdout(), false, TestContext.Current.CancellationToken);
            Assert.Equal(0, recovering.GetDiagnosticsSnapshot().EffectiveAlpha);
            Assert.True(EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.IndependentRecoveryRequired);
            var fit = MixedRows(520, 5);
            var independent = MixedRows(500, 6, permanentHoldout: true);
            Assert.True(recovering.TrainValidated(fit, independent, false, TestContext.Current.CancellationToken));
            Assert.True(recovering.LastAdmission!.Accepted);
            Assert.Equal("Verified", recovering.GetDiagnosticsSnapshot().ValidationLevel);
            Assert.True(recovering.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
            Assert.All(old.AcceptanceObservationIds, id => Assert.Contains(id, recovering.GetAcceptedObservationIds()!));
            Assert.False(EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.IndependentRecoveryRequired);
            var fresh = Assert.IsType<AcceptedModelBundle>(new AcceptedModelStore(statePath).Read());
            Assert.Equal(6, fresh.Learned.Version);
            Assert.NotNull(fresh.Utility);
            Assert.Null(fresh.Neural);
            Assert.Equal(9, fresh.Revision);
        }

        using var restarted = Create(statePath);
        Assert.Equal("Verified", restarted.GetDiagnosticsSnapshot().ValidationLevel);
        Assert.All(old.AcceptanceObservationIds, id => Assert.Contains(id, restarted.GetAcceptedObservationIds()!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnsupportedAcceptanceStillReportsAvailableObservedTitlesWithoutScoringOrSpendingThem(bool unrelatedUser)
    {
        var calibration = MixedRows(24, 7, permanentHoldout: true);
        var acceptance = unrelatedUser ? MixedRows(33, 8, permanentHoldout: true) : Rows(33, 8, permanentHoldout: true);
        if (unrelatedUser) foreach (var row in acceptance) row.UserId = new Guid(456, 0, 0, new byte[8]);
        var reserved = false;
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, new AdmissionModels(new HeuristicScoringStrategy(1), new LearnedScoringStrategy()), ReferenceTime, .75, 0, _ => { reserved = true; return null; });
        Assert.False(decision.Accepted);
        Assert.Equal(unrelatedUser ? "InsufficientIndependentRankingEvidence" : "HomogeneousObservedOutcomes", decision.Reason);
        Assert.Equal(24, decision.Evidence.CalibrationTitles);
        Assert.Equal(33, decision.Evidence.AcceptanceTitles);
        Assert.Equal(0, decision.Evidence.AcceptanceEffectiveTitles);
        Assert.False(reserved);
        Assert.Null(decision.Utility.CandidateLoss);
    }

    [Fact]
    public void SchemaRefitMayUseOnlyAFreshCompatibleSharedNeuralPredictorWithinUnchangedCaps()
    {
        var statePath = Path.Join(_directory, "compatible-prior.json");
        var old = PreviousBundle(Rows(520, 1));
        WritePreviousSnapshot(statePath, old);
        var prior = new NeuralScoringStrategy.NeuralWeightsData
        {
            Version = 6, TrainingGeneration = 1, BiasOutput = Math.Log(.85 / .15),
            WeightsIH = new double[41 * 82], BiasH1 = new double[82], WeightsH1H2 = new double[82 * 96], BiasH2 = new double[96],
            WeightsH2H3 = new double[96 * 48], BiasH3 = new double[48], WeightsH3H4 = new double[48 * 24], BiasH4 = new double[24], WeightsH4O = new double[24]
        };
        using var loaded = Create(statePath);
        loaded.SetPinnedNeuralTrainingPrior(new NeuralScoringStrategy.PredictionSnapshot(prior));
        Assert.True(loaded.TrainValidated(Rows(520, 1), Holdout(), false, TestContext.Current.CancellationToken));
        var diagnostics = loaded.GetDiagnosticsSnapshot();
        Assert.Equal("Provisional", diagnostics.ValidationLevel);
        Assert.InRange(diagnostics.NeuralShare, double.Epsilon, .3);
        Assert.InRange(diagnostics.EffectiveAlpha, 0, .75);
        Assert.Equal(6, diagnostics.NeuralModelVersion);
        Assert.Equal(41, diagnostics.NeuralInputFeatureCount);
        Assert.False(loaded.LastAdmission!.Accepted);
        Assert.Null(loaded.LastAdmission.Utility.LowerNeuralImprovement);
        Assert.Equal(33, loaded.LastAdmission.Evidence.AcceptanceTitles);
        Assert.Equal(prior.BiasOutput, new AcceptedModelStore(statePath).Read()!.Neural!.BiasOutput);
    }

    [Fact]
    public void GlobalSchemaRefitTrainsFreshNetworkAndOptimizerCoordinatesInsteadOfRevivingTheDiscardedPredictor()
    {
        var statePath = Path.Join(_directory, "global-upgrade.json");
        WritePreviousSnapshot(statePath, PreviousBundle(Rows(520, 1)));
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), new NeuralScoringStrategy(), statePath: statePath, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 });
        Assert.Null(ensemble.GetAcceptedNeuralPrediction());
        Assert.True(ensemble.TrainValidated(Rows(520, 1), Holdout(), true, TestContext.Current.CancellationToken));
        var fresh = Assert.IsType<AcceptedModelBundle>(new AcceptedModelStore(statePath).Read());
        Assert.True(fresh.IsProvisional);
        Assert.Equal(9, fresh.Revision);
        Assert.Equal(6, fresh.Learned.Version);
        var neural = Assert.IsType<NeuralScoringStrategy.NeuralWeightsData>(fresh.Neural);
        Assert.Equal(6, neural.Version);
        Assert.Equal(41 * 82, neural.WeightsIH.Length);
        Assert.Equal(82, neural.BiasH1.Length);
        Assert.Equal(1, neural.TrainingGeneration);
        Assert.True(Assert.IsType<NeuralTrainingState>(neural.TrainingState).Valid(41));
        Assert.False(ensemble.LastAdmission!.Accepted);
        Assert.InRange(ensemble.GetDiagnosticsSnapshot().NeuralShare, double.Epsilon, .3);
        Assert.Equal(33, ensemble.LastAdmission.Evidence.AcceptanceTitles);
    }

    [Fact]
    public void DuplicatePreLedgerReceiptFieldsCannotReleaseHiddenSpentIdentitiesOrBeOverwritten()
    {
        var statePath = Path.Join(_directory, "ambiguous-spent.json");
        var old = PreviousBundle(Rows(520, 1));
        old.AcceptanceLedgerRequired = false;
        WritePreviousSnapshot(statePath, old);
        File.Delete(AcceptedModelStore.GetLedgerPath(statePath)!);
        var modelPath = AcceptedModelStore.GetBundlePath(statePath)!;
        var model = File.ReadAllText(modelPath).Replace("\"AcceptanceObservationIds\":[", "\"AcceptanceObservationIds\":[],\"AcceptanceObservationIds\":[", StringComparison.Ordinal);
        File.WriteAllText(modelPath, model);
        var before = File.ReadAllBytes(modelPath);
        var store = new AcceptedModelStore(statePath);
        Assert.Null(store.Read(out var superseded));
        Assert.Null(superseded);
        Assert.Throws<InvalidDataException>(() => store.ReadSpentAcceptanceIds(null));
        using var loaded = Create(statePath);
        Assert.False(loaded.TrainValidated(Rows(520, 1), Holdout(), false, TestContext.Current.CancellationToken));
        Assert.Equal(before, File.ReadAllBytes(modelPath));
        Assert.False(File.Exists(AcceptedModelStore.GetLedgerPath(statePath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldPolicyNoSelectionIsDurableWithoutPublishingAndFailedReceiptWritesRemainRetryable(bool failWrite)
    {
        var statePath = Path.Join(_directory, "no-selection-policy.json");
        var fit = CurrentRows(520, 4);
        var holdout = CurrentHoldout();
        foreach (var row in fit) row.Label = 0;
        foreach (var row in holdout) row.Label = 1;
        using var seed = CreateFixedMixtureEnsemble(statePath);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var now = DateTime.UtcNow;
        var calibration = EnsembleAdmissionEvaluator.SelectEvaluationBlock(holdout.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0), now);
        var context = typeof(EnsembleScoringStrategy).GetMethod("PrepareChallengers", flags)!.Invoke(seed, [fit, null, now])!;
        var bounds = context.GetType().GetProperty("Bounds")!.GetValue(context)!;
        var bundle = new AcceptedModelStore(statePath).Read()!;
        bundle.Learned.Bias = -10;
        bundle.Neural!.BiasOutput = -10;
        var prior = new NeuralScoringStrategy.PredictionSnapshot(bundle.Neural, bundle.NeuralFeatureDerivationVersion);
        var digest = (string)typeof(EnsembleScoringStrategy).GetMethod("ComputeOperatingInputDigest", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [fit, calibration, bounds, prior])!;
        bundle.ProvisionalOperatingPolicyVersion = 1;
        bundle.OperatingInputDigest = digest;
        bundle.State.ObservedTrainingIds = bundle.State.ObservedTrainingIds!.Concat(fit.Select(row => row.ObservationId)).Distinct().ToArray();
        bundle.State.TrainingExampleCount = bundle.State.ObservedTrainingIds.Length;
        WritePreviousSnapshot(statePath, bundle);
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var assessmentPath = statePath + ".assessment.json";
        var before = File.ReadAllBytes(bundlePath);
        var ledger = File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!);
        using (var attempting = Create(statePath))
        {
            attempting.SetPinnedNeuralTrainingPrior(prior);
            if (failWrite)
            {
                File.Delete(assessmentPath);
                Directory.CreateDirectory(assessmentPath);
            }

            Assert.True(attempting.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Equal(before, File.ReadAllBytes(bundlePath));
            if (failWrite)
            {
                Assert.True(attempting.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
                Directory.Delete(assessmentPath);
                Assert.True(attempting.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            }

            var receipt = Assert.Single(EnsembleScoringStrategy.ReadAssessment(assessmentPath, true)!.OperatingNoSelections);
            Assert.Equal(digest, receipt.InputDigest);
            Assert.Equal(EnsembleScoringStrategy.CurrentProvisionalOperatingPolicyVersion, receipt.PolicyVersion);
            Assert.False(attempting.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Equal("UnchangedOperatingInputs", attempting.LastAdmission!.Reason);
            var hasReceipt = typeof(EnsembleScoringStrategy).GetMethod("HasOperatingNoSelection", flags)!;
            Assert.True((bool)hasReceipt.Invoke(attempting, [digest, calibration, receipt.EvaluatedAtUtc, fit, false])!);
            Assert.True((bool)hasReceipt.Invoke(attempting, [digest, calibration, receipt.EvaluatedAtUtc.AddDays(30), fit, false])!);
            Assert.False((bool)hasReceipt.Invoke(attempting, [digest, calibration, receipt.EvaluatedAtUtc.AddTicks(-1), fit, false])!);
            Assert.False((bool)hasReceipt.Invoke(attempting, [new string('A', 64), calibration, receipt.EvaluatedAtUtc, fit, false])!);
            var changed = calibration.Select(row => row.Copy()).ToArray();
            changed[0].SampleWeight = 0;
            Assert.False((bool)hasReceipt.Invoke(attempting, [digest, changed, receipt.EvaluatedAtUtc, fit, false])!);
            changed[0].GeneratedAtUtc = receipt.EvaluatedAtUtc.AddDays(-1);
            changed[0].SampleWeight = (LearnedScoringStrategy.MinSampleWeight + 1e-10) * Math.Exp(TrainingExample.TemporalDecayConstant);
            var effectiveDigest = (string)typeof(EnsembleScoringStrategy).GetMethod("ComputeEffectiveOperatingEvidenceDigest", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [changed, receipt.EvaluatedAtUtc])!;
            var receipts = (List<ModelTrainingAssessment.OperatingNoSelection>)typeof(EnsembleScoringStrategy).GetField("_operatingNoSelections", flags)!.GetValue(attempting)!;
            receipts.Add(receipt with { EffectiveEvidenceDigest = effectiveDigest });
            Assert.True((bool)hasReceipt.Invoke(attempting, [digest, changed, receipt.EvaluatedAtUtc, fit, false])!);
            Assert.False((bool)hasReceipt.Invoke(attempting, [digest, changed, receipt.EvaluatedAtUtc.AddHours(1), fit, false])!);
            var uniformlyDecaying = calibration.Select(row => row.Copy()).ToArray();
            for (var index = 0; index < uniformlyDecaying.Length; index++)
            {
                uniformlyDecaying[index].GeneratedAtUtc = receipt.EvaluatedAtUtc.AddDays(-10 - index);
                uniformlyDecaying[index].SampleWeight = 1 + (index % 3);
            }

            effectiveDigest = (string)typeof(EnsembleScoringStrategy).GetMethod("ComputeEffectiveOperatingEvidenceDigest", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [uniformlyDecaying, receipt.EvaluatedAtUtc])!;
            receipts.Add(receipt with { EffectiveEvidenceDigest = effectiveDigest });
            Assert.True(uniformlyDecaying[0].ComputeEffectiveWeight(receipt.EvaluatedAtUtc.AddDays(30)) < uniformlyDecaying[0].ComputeEffectiveWeight(receipt.EvaluatedAtUtc));
            Assert.True((bool)hasReceipt.Invoke(attempting, [digest, uniformlyDecaying, receipt.EvaluatedAtUtc.AddDays(30), fit, false])!);
        }

        using var restarted = Create(statePath);
        restarted.SetPinnedNeuralTrainingPrior(prior);
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(before, File.ReadAllBytes(bundlePath));
        Assert.Equal(ledger, File.ReadAllBytes(AcceptedModelStore.GetLedgerPath(statePath)!));
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("model")]
    [InlineData("incumbent")]
    [InlineData("pinned-prior")]
    [InlineData("provider")]
    [InlineData("disposed")]
    [InlineData("cancelled")]
    public void NoSelectionPersistenceCannotAttachEvidenceToAChangedOrCancelledContext(string change)
    {
        var statePath = Path.Join(_directory, "stale-no-selection-context.json");
        using var ensemble = CreateFixedMixtureEnsemble(statePath);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var now = DateTime.UtcNow;
        var context = typeof(EnsembleScoringStrategy).GetMethod("PrepareChallengers", flags)!.Invoke(ensemble, [CurrentRows(520, 4), null, now])!;
        var before = File.ReadAllBytes(statePath + ".assessment.json");
        switch (change)
        {
            case "configuration":
                var revision = typeof(EnsembleScoringStrategy).GetField("_configurationRevision", flags)!;
                revision.SetValue(ensemble, (long)revision.GetValue(ensemble)! + 1);
                break;
            case "model":
                var bundle = new AcceptedModelStore(statePath).Read()!;
                bundle.Revision++;
                typeof(EnsembleScoringStrategy).GetField("_acceptedBundle", flags)!.SetValue(ensemble, bundle);
                break;
            case "incumbent": typeof(EnsembleScoringStrategy).GetField("_acceptedPrediction", flags)!.SetValue(ensemble, null); break;
            case "pinned-prior": ensemble.SetPinnedNeuralTrainingPrior(ensemble.GetAcceptedNeuralPrediction()); break;
            case "provider": ensemble.SetSharedPredictionProvider(() => null); break;
            case "disposed": typeof(EnsembleScoringStrategy).GetField("_independentAdmissionDisposed", flags)!.SetValue(ensemble, true); break;
        }

        var persist = typeof(EnsembleScoringStrategy).GetMethod("PersistOperatingNoSelection", flags)!;
        var arguments = new object[] { context, new string('B', 64), CurrentHoldout(), now, CurrentRows(520, 4), false, new CancellationToken(change == "cancelled") };
        if (change == "cancelled")
        {
            var error = Assert.Throws<System.Reflection.TargetInvocationException>(() => persist.Invoke(ensemble, arguments));
            Assert.IsType<OperationCanceledException>(error.InnerException);
        }
        else
        {
            persist.Invoke(ensemble, arguments);
        }

        Assert.Equal(before, File.ReadAllBytes(statePath + ".assessment.json"));
        Assert.Empty((List<ModelTrainingAssessment.OperatingNoSelection>)typeof(EnsembleScoringStrategy).GetField("_operatingNoSelections", flags)!.GetValue(ensemble)!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RestoredPublicationOutlivesRetirementEvenWhenFittingPredatesIt(bool staleJournal, bool rollbackClock = false)
    {
        var statePath = Path.Join(_directory, "restoration-publication.json");
        using var seed = CreateFixedMixtureEnsemble(statePath);
        var bundle = new AcceptedModelStore(statePath).Read()!;
        var retiredAt = DateTime.UtcNow.AddMinutes(-1);
        bundle.TrainedAtUtc = retiredAt.AddDays(-1);
        var preRetirement = JsonSerializer.SerializeToUtf8Bytes(bundle);
        var retiredRevision = bundle.Revision;
        bundle.PublishedAtUtc = rollbackClock ? retiredAt.AddHours(-1) : DateTime.UtcNow;
        bundle.Revision++;
        Assert.True(new AcceptedModelStore(statePath).Commit(bundle));
        var assessmentPath = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(assessmentPath))!;
        journal["ModelRetired"] = true;
        journal["RetiredAtUtc"] = retiredAt;
        if (rollbackClock) journal["RetiredThroughModelRevision"] = retiredRevision;
        journal["AcceptedModelRevision"] = 0;
        journal["HeuristicFallbackRequired"] = true;
        File.WriteAllText(assessmentPath, journal.ToJsonString());
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        using (var restored = Create(statePath))
        {
            Assert.True(restored.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
            if (!staleJournal) typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", flags)!.Invoke(restored, [DateTime.UtcNow]);
        }

        using (var restarted = Create(statePath)) Assert.True(restarted.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
        File.WriteAllBytes(AcceptedModelStore.GetBundlePath(statePath)!, preRetirement);
        using var copiedBack = Create(statePath);
        Assert.Equal(0, copiedBack.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Fact]
    public void IncompatiblePinnedNeuralReplayUsesTheSameAbsentPriorAsFitting()
    {
        var statePath = Path.Join(_directory, "incompatible-pinned-replay.json");
        using var source = CreateFixedMixtureEnsemble(Path.Join(_directory, "source-prior.json"));
        var prior = source.GetAcceptedNeuralPrediction()!;
        var fit = CurrentRows(520, 4);
        var holdout = CurrentHoldout();
        foreach (var row in fit.Concat(holdout)) row.Features.FeatureDerivationVersion = 3;
        using (var ensemble = Create(statePath))
        {
            ensemble.SetPinnedNeuralTrainingPrior(prior);
            Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            var bundle = new AcceptedModelStore(statePath).Read()!;
            Assert.Null(bundle.Neural);
            var bytes = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
            Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Equal("UnchangedOperatingInputs", ensemble.LastAdmission!.Reason);
            Assert.Equal(bytes, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        }

        using var restarted = Create(statePath);
        restarted.SetPinnedNeuralTrainingPrior(prior);
        Assert.False(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void FreshTrainingAfterRetirementSurvivesRestartDespiteClockRollback()
    {
        var statePath = Path.Join(_directory, "retired-clock-rollback.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath)) Assert.True(seed.HasOwnOperatingModel);
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var oldBytes = File.ReadAllBytes(bundlePath);
        var old = new AcceptedModelStore(statePath).Read()!;
        var path = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(path))!;
        var retiredAt = DateTime.UtcNow.AddDays(1);
        journal["ModelRetired"] = true;
        journal["RetiredAtUtc"] = retiredAt;
        journal["RetiredThroughModelRevision"] = old.Revision;
        journal["AcceptedModelRevision"] = 0;
        journal["HeuristicFallbackRequired"] = true;
        journal["Decision"] = null;
        File.WriteAllText(path, journal.ToJsonString());
        File.Delete(bundlePath);
        using (var retired = Create(statePath))
        {
            retired.SetPinnedNeuralTrainingPrior(null);
            Assert.True(retired.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
            Assert.True(retired.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
            var fresh = new AcceptedModelStore(statePath).Read()!;
            Assert.True(fresh.Revision > old.Revision);
            Assert.True(fresh.PublishedAtUtc < retiredAt);
            var assessment = EnsembleScoringStrategy.ReadAssessment(path, true)!;
            Assert.False(assessment.ModelRetired);
            Assert.Equal(old.Revision, assessment.RetiredThroughModelRevision);
            Assert.Equal(retiredAt, assessment.RetiredAtUtc);
            Assert.NotNull(assessment.Decision);
        }

        using (var restarted = Create(statePath)) Assert.True(restarted.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
        File.WriteAllBytes(bundlePath, oldBytes);
        using var copiedBack = Create(statePath);
        Assert.Equal(0, copiedBack.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TimestampRetirementMigrationIsDurableBeforeCheckpointReplacement(bool failAfterReplacement)
    {
        var statePath = Path.Join(_directory, "timestamp-migration.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath)) Assert.True(seed.HasOwnOperatingModel);
        var store = new AcceptedModelStore(statePath);
        var old = store.Read()!;
        old.Revision = 9;
        Assert.True(store.Commit(old));
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var oldBytes = File.ReadAllBytes(bundlePath);
        var assessmentPath = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(assessmentPath))!;
        journal["RetiredAtUtc"] = DateTime.UtcNow.AddDays(1);
        journal["RetiredThroughModelRevision"] = null;
        journal["ModelRetired"] = true;
        journal["AcceptedModelRevision"] = 0;
        journal["HighestSeenAcceptedModelRevision"] = 0;
        journal["Decision"] = null;
        File.WriteAllText(assessmentPath, journal.ToJsonString());
        File.Delete(bundlePath);
        using (var ensemble = Create(statePath, (path, text) =>
        {
            var replaced = File.Exists(bundlePath);
            var migration = JsonNode.Parse(text)!["RetiredThroughModelRevision"] is not null;
            if ((failAfterReplacement && replaced) || (!failAfterReplacement && migration)) throw new IOException("Injected migration crash boundary.");
            File.WriteAllText(path, text);
        }))
        {
            Assert.True(ensemble.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
            Assert.Equal(failAfterReplacement, File.Exists(bundlePath));
        }
        if (failAfterReplacement)
        {
            using var restarted = Create(statePath);
            Assert.True(restarted.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
            Assert.Equal(1, store.Read()!.Revision);
        }
        File.WriteAllBytes(bundlePath, oldBytes);
        using var copiedBack = Create(statePath);
        Assert.Equal(0, copiedBack.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Fact]
    public void PreparingRetirementMigrationPreservesTheLiveIncumbentUntilReplacementActuallyCommits()
    {
        var statePath = Path.Join(_directory, "migration-incumbent.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath)) Assert.True(seed.HasOwnOperatingModel);
        var store = new AcceptedModelStore(statePath);
        var incumbent = store.Read()!;
        var retiredAt = DateTime.UtcNow.AddDays(-1);
        incumbent.TrainedAtUtc = retiredAt.AddDays(-1);
        incumbent.PublishedAtUtc = incumbent.TrainedAtUtc;
        Assert.True(store.Commit(incumbent));
        var path = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(path))!;
        journal["RetiredAtUtc"] = retiredAt;
        journal["RetiredThroughModelRevision"] = incumbent.Revision - 1;
        File.WriteAllText(path, journal.ToJsonString());
        using (var ensemble = Create(statePath))
        {
            Assert.True(ensemble.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
            var candidate = JsonSerializer.Deserialize<AcceptedModelBundle>(JsonSerializer.Serialize(incumbent))!;
            candidate.Revision++;
            candidate.PublishedAtUtc = DateTime.UtcNow;
            var migrate = typeof(EnsembleScoringStrategy).GetMethod("PersistRetirementBoundaryBeforeReplacement", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.True((bool)migrate.Invoke(ensemble, [candidate])!);
        }
        using var restarted = Create(statePath);
        Assert.True(restarted.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
        Assert.Equal(incumbent.Revision, store.Read()!.Revision);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void FailedReplacementOfPostRetirementLegacyIncumbentRetainsExactServingLineage(long dormantRevision)
    {
        var statePath = Path.Join(_directory, "failed-legacy-retirement.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath)) Assert.True(seed.HasOwnOperatingModel);
        var store = new AcceptedModelStore(statePath);
        var incumbent = store.Read()!;
        Assert.Equal(8, incumbent.Revision);
        var retiredAt = (incumbent.PublishedAtUtc ?? incumbent.TrainedAtUtc).AddDays(-1);
        var assessmentPath = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(assessmentPath))!;
        journal["RetiredAtUtc"] = retiredAt;
        journal["RetiredThroughModelRevision"] = null;
        File.WriteAllText(assessmentPath, journal.ToJsonString());
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var backup = bundlePath + ".before";
        var originalBytes = File.ReadAllBytes(bundlePath);
        var probe = CurrentRows(1, 4)[0].Features;
        double score;
        string approval;
        using (var ensemble = Create(statePath))
        {
            score = ensemble.Score(probe);
            Assert.True(ensemble.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
            File.Move(bundlePath, backup);
            Directory.CreateDirectory(bundlePath);
            Assert.True(ensemble.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
            Assert.Equal("CheckpointCommitFailed", ensemble.LastAdmission!.Reason);
            Assert.Equal(score, ensemble.Score(probe));
            Assert.Equal(incumbent.Learned.Weights, ensemble.LearnedStrategy.CapturePredictionSnapshot().ExportParameters().Weights);
            var failed = EnsembleScoringStrategy.ReadAssessment(assessmentPath, true)!;
            Assert.Equal(8, failed.AcceptedModelRevision);
            Assert.Equal(retiredAt, failed.RetiredAtUtc);
            Assert.Equal(8, failed.RetiredThroughModelRevision);
            Assert.Equal(2, failed.RetirementApprovalDigests.Length);
            approval = failed.RetirementApprovalDigests[0];
            var digest = typeof(EnsembleScoringStrategy).GetMethod("RetirementPublicationDigest", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            Assert.Equal(approval, digest.Invoke(null, [incumbent]));
            Assert.False(failed.ModelRetired);
            Assert.Equal(originalBytes, File.ReadAllBytes(backup));
            Directory.Delete(bundlePath);
            File.Move(backup, bundlePath);
        }

        using var restarted = Create(statePath);
        Assert.True(restarted.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
        Assert.Equal(score, restarted.Score(probe));
        Assert.Equal(8, store.Read()!.Revision);
        Assert.Equal(originalBytes, File.ReadAllBytes(bundlePath));
        Assert.Equal(incumbent.Learned.Weights, restarted.LearnedStrategy.CapturePredictionSnapshot().ExportParameters().Weights);
        var durable = EnsembleScoringStrategy.ReadAssessment(assessmentPath, true)!;
        Assert.Contains(approval, durable.RetirementApprovalDigests);
        Assert.Equal(retiredAt, durable.RetiredAtUtc);
        Assert.Equal(8, durable.RetiredThroughModelRevision);
        var dormant = JsonSerializer.Deserialize<AcceptedModelBundle>(JsonSerializer.Serialize(incumbent))!;
        dormant.Revision = dormantRevision;
        dormant.TrainedAtUtc = retiredAt.AddDays(-1);
        dormant.PublishedAtUtc = dormant.TrainedAtUtc;
        var dormantBytes = JsonSerializer.SerializeToUtf8Bytes(dormant);
        File.WriteAllBytes(bundlePath, dormantBytes);
        using var copiedBack = Create(statePath);
        Assert.Equal(0, copiedBack.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(dormantBytes, File.ReadAllBytes(bundlePath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RetainedProvisionalParametersSurviveClockRollbackWithoutInventingAFittingTime(bool legacyRetirement, bool refreshBorrowedNeural)
    {
        var statePath = Path.Join(_directory, "retained-clock-rollback.json");
        using (var seed = CreateFixedMixtureEnsemble(statePath)) Assert.True(seed.HasOwnOperatingModel);
        var store = new AcceptedModelStore(statePath);
        var original = store.Read()!;
        original.TrainedAtUtc = DateTime.UtcNow.AddDays(2);
        original.PublishedAtUtc = original.TrainedAtUtc;
        original.State.UpdatedAt = original.TrainedAtUtc.ToString("O");
        original.Learned.UpdatedAt = original.State.UpdatedAt;
        Assert.True(store.Commit(original));
        if (legacyRetirement)
        {
            var path = statePath + ".assessment.json";
            var journal = JsonNode.Parse(File.ReadAllText(path))!;
            journal["RetiredAtUtc"] = DateTime.UtcNow.AddDays(-1);
            journal["RetiredThroughModelRevision"] = null;
            File.WriteAllText(path, journal.ToJsonString());
        }

        using var ensemble = Create(statePath);
        var incoming = new NeuralScoringStrategy.PredictionSnapshot(original.Neural!, original.NeuralFeatureDerivationVersion).ExportParameters();
        if (refreshBorrowedNeural)
        {
            incoming.BiasOutput += .1;
            incoming.TrainingGeneration++;
        }
        ensemble.SetPinnedNeuralTrainingPrior(new NeuralScoringStrategy.PredictionSnapshot(incoming, original.NeuralFeatureDerivationVersion));
        var fit = CurrentRows(520, 4);
        foreach (var row in fit) row.Label = .70;
        Assert.True(ensemble.TrainValidated(fit, CurrentHoldout(), false, TestContext.Current.CancellationToken));
        Assert.Equal(refreshBorrowedNeural ? "ProvisionalFixedMixtureRefresh" : "ProvisionalParametersRetained", ensemble.LastAdmission!.Reason);
        var retained = store.Read()!;
        Assert.Equal(original.TrainedAtUtc, retained.TrainedAtUtc);
        Assert.Equal(original.State.UpdatedAt, retained.State.UpdatedAt);
        Assert.Equal(original.Learned.Weights, retained.Learned.Weights);
        Assert.Equal(original.Learned.TrainingGeneration, retained.Learned.TrainingGeneration);
        Assert.Equal(incoming.TrainingGeneration, retained.Neural!.TrainingGeneration);
        Assert.Equal(incoming.BiasOutput, retained.Neural.BiasOutput);
        Assert.True(ensemble.LastAdmission.ProvisionalServing!.SelectedCalibration.NeuralLoss <= EnsembleScoringStrategy.ValidationLossThreshold);
        Assert.True(retained.PublishedAtUtc < retained.TrainedAtUtc);
        Assert.True(retained.Revision > original.Revision);
        using var restarted = Create(statePath);
        Assert.Equal(ensemble.LastAdmission, restarted.LastAdmission);
        Assert.Equal(ensemble.Score(fit[0].Features), restarted.Score(fit[0].Features));
        if (legacyRetirement)
        {
            Assert.Equal(original.Revision, EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.RetiredThroughModelRevision);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RevisionZeroNoSelectionIsBoundToTheActualLearnedSeed(bool reseed, bool restart)
    {
        var statePath = Path.Join(_directory, "seed-no-selection.json");
        var fit = CurrentRows(520, 4);
        var holdout = CurrentHoldout();
        foreach (var row in fit) row.Label = 0;
        foreach (var row in holdout) row.Label = 1;
        var initialSeed = LearnedScoringStrategy.FromAcceptedParameters(new LearnedScoringStrategy.WeightsData
        {
            Version = 6, TrainingGeneration = 1, Weights = new double[CandidateFeatures.FeatureCount], Bias = -10
        });
        var changedSeed = LearnedScoringStrategy.FromAcceptedParameters(new LearnedScoringStrategy.WeightsData
        {
            Version = 6, TrainingGeneration = 1, Weights = new double[CandidateFeatures.FeatureCount], Bias = .9
        });
        var ensemble = Create(statePath);
        try
        {
            ensemble.SetPinnedNeuralTrainingPrior(null);
            ensemble.InitializeTrainingPrior(initialSeed, CandidateFeatures.CurrentFeatureDerivationVersion);
            Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            var receipt = Assert.Single(EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.OperatingNoSelections);
            Assert.Equal(0, receipt.ModelRevision);
            Assert.NotNull(receipt.LearnedSeedDigest);
            Assert.Empty(ensemble.GetAcceptedObservationIds()!);
            Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            if (restart)
            {
                ensemble.Dispose();
                ensemble = Create(statePath);
                ensemble.SetPinnedNeuralTrainingPrior(null);
            }

            ensemble.InitializeTrainingPrior(reseed ? changedSeed : initialSeed, CandidateFeatures.CurrentFeatureDerivationVersion);
            Assert.Equal(reseed, ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Empty(ensemble.GetAcceptedObservationIds()!);
            Assert.Empty(EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.ReservedOperatingInputDigests);
        }
        finally
        {
            ensemble.Dispose();
        }
    }

    [Fact]
    public void NoSelectionCannotSkipUniformlyAgedAbsoluteFittingWeightsUsedBySgd()
    {
        var statePath = Path.Join(_directory, "absolute-fitting-replay.json");
        var cycle = DateTime.UtcNow;
        var originalCycle = cycle;
        var fit = CurrentRows(520, 881);
        var holdout = CurrentHoldout();
        foreach (var row in fit)
        {
            row.Label = .2;
            row.SampleWeight = .8;
            row.GeneratedAtUtc = cycle.AddDays(-TrainingExample.TemporalDecayHalfLifeDays);
        }

        foreach (var row in holdout)
        {
            row.Label = 1;
            row.GeneratedAtUtc = cycle.AddDays(-1);
        }

        var seed = NoSelectionSeed();
        using var ensemble = Create(statePath, validationClock: () => cycle);
        ensemble.SetPinnedNeuralTrainingPrior(null);
        ensemble.InitializeTrainingPrior(seed, CandidateFeatures.CurrentFeatureDerivationVersion);
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Single(EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.OperatingNoSelections);
        Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var originalInputs = JsonSerializer.Serialize(fit);
        var calibration = holdout.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).ToArray();
        var initial = seed.CreateChallenger();
        var aged = seed.CreateChallenger();
        Assert.True(initial.TrainWithCalibration(fit, calibration, cycle, 1));
        cycle = cycle.AddDays(TrainingExample.TemporalDecayHalfLifeDays);
        Assert.True(aged.TrainWithCalibration(fit, calibration, cycle, 1));
        var initialParameters = initial.CapturePredictionSnapshot().ExportParameters();
        var agedParameters = aged.CapturePredictionSnapshot().ExportParameters();
        static long CanonicalBiasBits(double value)
        {
            var bits = BitConverter.DoubleToInt64Bits(value);
            return bits == long.MinValue ? 0 : bits;
        }

        // The NaN guard keeps the original == predicate exact, including signed zero, without a tolerance.
        Assert.False(initialParameters.Weights.SequenceEqual(agedParameters.Weights) && CanonicalBiasBits(initialParameters.Bias) == CanonicalBiasBits(agedParameters.Bias) && !double.IsNaN(initialParameters.Bias));
        Assert.NotEqual(initial.GetFinalCalibrationResult()!.BestLoss, aged.GetFinalCalibrationResult()!.BestLoss);
        Assert.True(fit[0].ComputeEffectiveWeight(cycle) >= LearnedScoringStrategy.MinSampleWeight);
        Assert.True(fit[0].ComputeEffectiveWeight(cycle) < fit[0].ComputeEffectiveWeight(originalCycle));
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.NotEqual("UnchangedOperatingInputs", ensemble.LastAdmission!.Reason);
        Assert.Equal(originalInputs, JsonSerializer.Serialize(fit));
        Assert.Empty(ensemble.GetAcceptedObservationIds()!);
        Assert.Empty(EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.ReservedOperatingInputDigests);
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
    }

    [Fact]
    public void LearnedOnlyNoSelectionCannotSkipRequestedOwnedNeuralTraining()
    {
        var statePath = Path.Join(_directory, "neural-mode-replay.json");
        var cycle = DateTime.UtcNow;
        var fit = CurrentRows(520, 882);
        var holdout = CurrentHoldout();
        foreach (var row in fit) row.Label = 0;
        foreach (var row in holdout) row.Label = 1;
        using var neural = new NeuralScoringStrategy();
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), neural,
            statePath, EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 }, ownsNeural: true)
        {
            ValidationClock = () => cycle
        };
        ensemble.InitializeTrainingPrior(NoSelectionSeed(), CandidateFeatures.CurrentFeatureDerivationVersion);
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Single(EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.OperatingNoSelections);
        Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.True(ensemble.TrainValidated(fit, holdout, true, TestContext.Current.CancellationToken));
        Assert.NotEqual("UnchangedOperatingInputs", ensemble.LastAdmission!.Reason);
        Assert.False(ensemble.TrainValidated(fit, holdout, true, TestContext.Current.CancellationToken));
        Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal(2, EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.OperatingNoSelections.Length);
        Assert.Empty(ensemble.GetAcceptedObservationIds()!);
        Assert.Empty(EnsembleScoringStrategy.ReadAssessment(statePath + ".assessment.json", true)!.ReservedOperatingInputDigests);
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
        Assert.False(neural.HasTrainedWeights);
    }

    private static LearnedScoringStrategy NoSelectionSeed()
        => LearnedScoringStrategy.FromAcceptedParameters(new LearnedScoringStrategy.WeightsData
        {
            Version = LearnedScoringStrategy.CurrentWeightsVersion, TrainingGeneration = 1,
            ModelInputPolicyVersion = ModelInputFeatures.CurrentPolicyVersion,
            Weights = new double[CandidateFeatures.FeatureCount], Bias = -10
        });

    [Fact]
    public void NoSelectionReplayRemainsValidWhenAbsoluteFittingWeightsReallyStayConstant()
    {
        var statePath = Path.Join(_directory, "constant-fitting-replay.json");
        var cycle = DateTime.UtcNow;
        var fit = CurrentRows(72, 884).Select(UnknownAgePreference).ToArray();
        var holdout = CurrentHoldout();
        foreach (var row in fit)
        {
            row.Label = 0;
            row.SampleWeight = .8;
            row.GeneratedAtUtc = cycle.AddDays(-180);
        }

        foreach (var row in holdout)
        {
            row.Label = 1;
            row.GeneratedAtUtc = cycle.AddDays(-1);
        }

        using var ensemble = Create(statePath, validationClock: () => cycle);
        ensemble.SetPinnedNeuralTrainingPrior(null);
        ensemble.InitializeTrainingPrior(NoSelectionSeed(), CandidateFeatures.CurrentFeatureDerivationVersion);
        Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        var weight = fit[0].ComputeEffectiveWeight(cycle);
        cycle = cycle.AddDays(TrainingExample.TemporalDecayHalfLifeDays);
        Assert.Equal(weight, fit[0].ComputeEffectiveWeight(cycle));
        Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Equal("UnchangedOperatingInputs", ensemble.LastAdmission!.Reason);
        Assert.Empty(ensemble.GetAcceptedObservationIds()!);
    }

    [Theory]
    [InlineData("OptimizerInputVersion")]
    [InlineData("EffectiveFittingWeightDigest")]
    [InlineData("TrainNeural")]
    public void LegacyNoSelectionWithoutOptimizerInputProofCannotSuppressARetry(string missingField)
    {
        var statePath = Path.Join(_directory, "unknown-optimizer-inputs.json");
        var cycle = DateTime.UtcNow;
        var fit = CurrentRows(520, 883);
        var holdout = CurrentHoldout();
        foreach (var row in fit) row.Label = 0;
        foreach (var row in holdout) row.Label = 1;
        using (var ensemble = Create(statePath, validationClock: () => cycle))
        {
            ensemble.SetPinnedNeuralTrainingPrior(null);
            ensemble.InitializeTrainingPrior(NoSelectionSeed(), CandidateFeatures.CurrentFeatureDerivationVersion);
            Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        }

        var path = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(path))!;
        journal["OperatingNoSelections"]![0]!.AsObject().Remove(missingField);
        File.WriteAllText(path, journal.ToJsonString());
        using var restarted = Create(statePath, validationClock: () => cycle);
        restarted.SetPinnedNeuralTrainingPrior(null);
        restarted.InitializeTrainingPrior(NoSelectionSeed(), CandidateFeatures.CurrentFeatureDerivationVersion);
        Assert.True(restarted.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        Assert.Empty(restarted.GetAcceptedObservationIds()!);
        Assert.Empty(EnsembleScoringStrategy.ReadAssessment(path, true)!.ReservedOperatingInputDigests);
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownNoSelectionProofOrNeuralModeChangeCannotReleaseAcceptanceReservations(bool trainNeural)
    {
        var statePath = Path.Join(_directory, "reserved-optimizer-inputs.json");
        var cycle = DateTime.UtcNow;
        var fit = CurrentRows(72, 885);
        var holdout = CurrentHoldout();
        foreach (var row in fit) row.Label = 0;
        foreach (var row in holdout) row.Label = 1;
        using (var ensemble = Create(statePath, validationClock: () => cycle))
        {
            ensemble.SetPinnedNeuralTrainingPrior(null);
            ensemble.InitializeTrainingPrior(NoSelectionSeed(), CandidateFeatures.CurrentFeatureDerivationVersion);
            Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
        }

        var path = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(path))!;
        var receipt = journal["OperatingNoSelections"]![0]!;
        var digest = receipt["InputDigest"]!.GetValue<string>();
        receipt.AsObject().Remove("TrainNeural");
        journal["ReservedOperatingInputDigests"] = new JsonArray(digest);
        journal["AcceptanceLedgerRequired"] = true;
        File.WriteAllText(path, journal.ToJsonString());
        var spent = new Guid(885, 1, 1, new byte[8]);
        var ledgerPath = AcceptedModelStore.GetLedgerPath(statePath)!;
        new AcceptanceObservationLedger(ledgerPath, (file, text) => AtomicFile.WriteAllText(file, text)).Spend([spent], [], false);
        var before = File.ReadAllBytes(path);
        var ledger = File.ReadAllBytes(ledgerPath);
        using var restarted = Create(statePath, validationClock: () => cycle);
        restarted.SetPinnedNeuralTrainingPrior(null);
        restarted.InitializeTrainingPrior(NoSelectionSeed(), CandidateFeatures.CurrentFeatureDerivationVersion);
        Assert.False(restarted.TrainValidated(fit, holdout, trainNeural, TestContext.Current.CancellationToken));
        Assert.Equal(new[] { spent }, restarted.GetAcceptedObservationIds()!);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(ledger, File.ReadAllBytes(ledgerPath));
        Assert.Contains(digest, EnsembleScoringStrategy.ReadAssessment(path, true)!.ReservedOperatingInputDigests);
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath)));
    }

    [Theory]
    [InlineData("UnchangedOperatingInputs", false)]
    [InlineData("UnchangedOperatingInputs", true)]
    [InlineData("RejectedIndependentUtility", false)]
    [InlineData("ProvisionalParametersRetained", true)]
    public void FixedRefreshProvenanceSurvivesCycleReasonChangesAndRejectsTamperedProof(string reason, bool tamper)
    {
        var statePath = Path.Join(_directory, "changed-cycle-proof.json");
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        using (var ensemble = CreateFixedMixtureEnsemble(statePath))
        {
            var fit = CurrentRows(520, 4);
            var holdout = CurrentHoldout();
            Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Equal("ProvisionalFixedMixtureRefresh", ensemble.LastAdmission!.Reason);
            Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", flags)!.Invoke(ensemble, [DateTime.UtcNow]);
        }

        var path = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("ProvisionalFixedMixtureRefresh", journal["ProvisionalServingReason"]!.GetValue<string>());
        journal["Decision"]!["Reason"] = reason;
        if (tamper)
        {
            var trace = journal["Decision"]!["ProvisionalServing"]!;
            trace["FrozenIncumbentCalibration"]!["MixtureLoss"] = trace["FrozenIncumbentCalibration"]!["IncumbentLoss"]!.DeepClone();
            trace["SelectedCalibration"]!["MixtureLoss"] = trace["FrozenIncumbentCalibration"]!["IncumbentLoss"]!.DeepClone();
        }

        File.WriteAllText(path, journal.ToJsonString());
        using var restarted = Create(statePath);
        if (tamper)
        {
            Assert.Null(EnsembleScoringStrategy.ReadAssessment(path, true));
            Assert.Null(restarted.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
        }
        else
        {
            Assert.Equal(reason, restarted.LastAdmission!.Reason);
            Assert.NotNull(restarted.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
        }
    }

    [Theory]
    [InlineData("ProvisionalMaturityMix", "loss")]
    [InlineData("ProvisionalMaturityMix", "mixture")]
    [InlineData("ProvisionalMaturityMix", "titles")]
    [InlineData("ProvisionalParametersRetained", "loss")]
    [InlineData("ProvisionalParametersRetained", "mixture")]
    [InlineData("ProvisionalParametersRetained", "titles")]
    public void OtherPublishedServingTracesRemainBundleBoundAfterReplay(string servingReason, string mismatch)
    {
        var statePath = Path.Join(_directory, "other-serving-trace.json");
        using (var ensemble = servingReason == "ProvisionalMaturityMix" ? Create(statePath) : CreateFixedMixtureEnsemble(statePath))
        {
            var fit = CurrentRows(520, 4);
            var holdout = CurrentHoldout();
            if (servingReason == "ProvisionalParametersRetained") foreach (var row in fit) row.Label = .7;
            Assert.True(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            Assert.Equal(servingReason, ensemble.LastAdmission!.Reason);
            ensemble.SetPinnedNeuralTrainingPrior(ensemble.GetAcceptedNeuralPrediction());
            Assert.False(ensemble.TrainValidated(fit, holdout, false, TestContext.Current.CancellationToken));
            typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(ensemble, [DateTime.UtcNow]);
        }

        var bundle = new AcceptedModelStore(statePath).Read()!;
        var path = statePath + ".assessment.json";
        var journal = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("UnchangedOperatingInputs", journal["Decision"]!["Reason"]!.GetValue<string>());
        if (mismatch == "mixture") journal["Decision"]!["Candidate"]!["Learned"] = bundle.Mixture.Learned - .01;
        else if (mismatch == "loss") journal["Decision"]!["ProvisionalServing"]!["SelectedCalibration"]!["MixtureLoss"] = bundle.CalibrationLoss / 2;
        else journal["Decision"]!["ProvisionalServing"]!["SelectedCalibration"]!["Titles"] = bundle.CalibrationTitleCount + 1;
        File.WriteAllText(path, journal.ToJsonString());
        Assert.NotNull(EnsembleScoringStrategy.ReadAssessment(path, true));
        using var restarted = Create(statePath);
        Assert.Null(restarted.GetDiagnosticsSnapshot().ProvisionalCalibrationLoss);
        Assert.Equal(bundle.Mixture.Alpha, restarted.GetDiagnosticsSnapshot().EffectiveAlpha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FrozenOlderBundleRewriteDoesNotWithdrawNewerGoodPublication(bool failedRewrite)
    {
        var statePath = Path.Join(_directory, "frozen-old-revision.json");
        using var seed = CreateFixedMixtureEnsemble(statePath);
        var bundlePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var old = File.ReadAllBytes(bundlePath);
        Assert.True(seed.TrainValidated(CurrentRows(520, 4), CurrentHoldout(), false, TestContext.Current.CancellationToken));
        var newer = File.ReadAllBytes(bundlePath);
        var newerRevision = new AcceptedModelStore(statePath).Read()!.Revision;
        File.WriteAllBytes(bundlePath, old);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var assessmentPath = statePath + ".assessment.json";
        using (var frozen = Create(statePath))
        {
            typeof(EnsembleScoringStrategy).GetField("_qualityGateFrozen", flags)!.SetValue(frozen, true);
            if (failedRewrite)
            {
                File.Delete(assessmentPath);
                Directory.CreateDirectory(assessmentPath);
                typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", flags)!.Invoke(frozen, [DateTime.UtcNow]);
                Directory.Delete(assessmentPath);
            }

            typeof(EnsembleScoringStrategy).GetMethod("SaveAssessment", flags)!.Invoke(frozen, [DateTime.UtcNow]);
            var saved = EnsembleScoringStrategy.ReadAssessment(assessmentPath, true)!;
            Assert.Equal(newerRevision - 1, saved.AcceptedModelRevision);
            Assert.Equal(newerRevision, saved.HighestSeenAcceptedModelRevision);
        }

        File.WriteAllBytes(bundlePath, newer);
        using var restored = Create(statePath);
        Assert.True(restored.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
        Assert.Equal(newerRevision, restored.GetDiagnosticsSnapshot().ModelRevision);
    }

    private static TrainingExample[] MixedRows(int count, int seed, bool permanentHoldout = false)
    {
        var rows = Rows(count, seed, permanentHoldout);
        for (var index = 0; index < rows.Length; index++)
        {
            rows[index].Label = index % 2 == 0 ? .85 : 0;
            rows[index].Features.CombinedCriticScore = rows[index].Label;
        }

        return rows;
    }

    private static void DamageSnapshot(string statePath, string fault)
    {
        var modelPath = AcceptedModelStore.GetBundlePath(statePath)!;
        var assessmentPath = statePath + ".assessment.json";
        var model = JsonNode.Parse(File.ReadAllText(modelPath))!;
        var assessment = JsonNode.Parse(File.ReadAllText(assessmentPath))!;
        switch (fault)
        {
            case "missing-model": File.Delete(modelPath); return;
            case "malformed-model": File.WriteAllText(modelPath, "{broken"); return;
            case "oversized-model": using (var stream = File.OpenWrite(modelPath)) stream.SetLength(11 * 1024 * 1024); return;
            case "unknown-version": model["Learned"]!["Version"] = 99; break;
            case "learned-shape": model["Learned"]!["Weights"] = new JsonArray(1); break;
            case "learned-bias": model["Learned"]!["Bias"] = "NaN"; break;
            case "learned-normalization": model["Learned"]!["FeatureStdDevs"] = null; break;
            case "unknown-learned-field": model["Learned"]!["FeatureMean"] = new JsonArray(JsonValue.Create(1)); break;
            case "unknown-neural-field": model["Neural"]!["FeatureStdDev"] = new JsonArray(JsonValue.Create(1)); break;
            case "invalid-publication": model["PublishedAtUtc"] = new DateTime(2026, 11, 13, 0, 0, 0, DateTimeKind.Utc); break;
            case "learned-imputation": model["Learned"]!["ImputationMeans"] = new JsonArray(1); break;
            case "learned-limits": model["Learned"]!["WeightLimits"] = new JsonArray(1); break;
            case "learned-unfitted": model["Learned"]!["TrainingGeneration"] = 0; break;
            case "neural-shape": model["Neural"]!["WeightsH1H2"] = new JsonArray(1); break;
            case "neural-bias": model["Neural"]!["BiasOutput"] = "Infinity"; break;
            case "neural-normalization": model["Neural"]!["FeatureStdDevs"]![0] = -1; break;
            case "neural-imputation": model["Neural"]!["ImputationMeans"]![0] = "NaN"; break;
            case "neural-unfitted": model["Neural"]!["TrainingGeneration"] = 0; break;
            case "mixed-versions": model["Neural"]!["Version"] = 6; break;
            case "optimizer-shape": model["Neural"]!["TrainingState"] = JsonSerializer.SerializeToNode(new NeuralTrainingState()); break;
            case "missing-bias-field": model["Neural"]!.AsObject().Remove("BiasOutput"); break;
            case "missing-retired-field": model.AsObject().Remove("Retired"); break;
            case "duplicate-version": File.WriteAllText(modelPath, model.ToJsonString().Replace("\"Version\":5", "\"Version\":99,\"Version\":5", StringComparison.Ordinal)); return;
            case "duplicate-neural-field": File.WriteAllText(modelPath, model.ToJsonString().Replace("\"BiasOutput\":0", "\"BiasOutput\":1,\"BiasOutput\":0", StringComparison.Ordinal)); return;
            case "invalid-receipt": model["AcceptanceObservationIds"]![0] = Guid.Empty; break;
            case "invalid-maturity": model["State"]!["TrainingExampleCount"] = 519; break;
            case "invalid-digest": model["OperatingInputDigest"] = "bad"; break;
            case "retired": model["Retired"] = true; model["State"]!["QualityGateFrozen"] = true; model["RetirementUtility"] = JsonSerializer.SerializeToNode(new AdmissionUtility(.1, 1, .01, null, .01)); break;
            case "missing-ledger": File.Delete(AcceptedModelStore.GetLedgerPath(statePath)!); return;
            case "unknown-policy": model["ProvisionalOperatingPolicyVersion"] = 99; break;
            case "corrupt-ledger": File.AppendAllText(AcceptedModelStore.GetLedgerPath(statePath)!, "corrupted\n"); return;
            case "missing-assessment": File.Delete(assessmentPath); return;
            case "malformed-assessment": File.WriteAllText(assessmentPath, "{broken"); return;
            case "oversized-assessment": using (var stream = File.OpenWrite(assessmentPath)) stream.SetLength(2 * 1024 * 1024); return;
            case "missing-recovery-field": assessment.AsObject().Remove("IndependentRecoveryRequired"); break;
            case "missing-reservations": assessment.AsObject().Remove("ReservedOperatingInputDigests"); break;
            case "duplicate-recovery-field": File.WriteAllText(assessmentPath, assessment.ToJsonString().Replace("\"IndependentRecoveryRequired\":false", "\"IndependentRecoveryRequired\":true,\"IndependentRecoveryRequired\":false", StringComparison.Ordinal)); return;
            case "older-assessment": assessment["AcceptedModelRevision"] = 7; break;
            case "newer-assessment": assessment["AcceptedModelRevision"] = 9; break;
            case "zero-assessment-revision": assessment["AcceptedModelRevision"] = 0; break;
            case "empty-training-receipt": assessment["ObservedTrainingIds"] = new JsonArray(); assessment["TrainingExampleCount"] = 0; break;
            case "duplicate-training-id": assessment["ObservedTrainingIds"]![0] = assessment["ObservedTrainingIds"]![1]!.DeepClone(); break;
            case "empty-training-id": assessment["ObservedTrainingIds"]![0] = Guid.Empty; break;
            case "mismatching-training-count": assessment["TrainingExampleCount"] = 519; break;
            case "forgotten-checkpoint-id": assessment["ObservedTrainingIds"]![0] = new Guid(999999, 0, 0, new byte[8]); break;
            case "recovery-required": assessment["IndependentRecoveryRequired"] = true; break;
            case "withdrawn": assessment["LegacyModelSuppressed"] = true; break;
            default: throw new ArgumentException("Unknown injected fault.", nameof(fault));
        }

        File.WriteAllText(modelPath, model.ToJsonString());
        File.WriteAllText(assessmentPath, assessment.ToJsonString());
    }

    private static EnsembleScoringStrategy Create(string statePath, Action<string, string>? assessmentWriter = null, Func<DateTime>? validationClock = null)
    {
        var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), statePath: statePath, blendBounds: EnsembleBlendBounds.FromConfiguration(null) with { GenrePenaltyFloor = 1 }, ownsNeural: false)
        {
            AssessmentWriter = assessmentWriter ?? ((path, json) => AtomicFile.WriteAllText(path, json)),
            ValidationClock = validationClock ?? (() => DateTime.UtcNow)
        };
        ensemble.SetSharedPredictionProvider(() => null);
        return ensemble;
    }

    private static EnsembleScoringStrategy CreateFixedMixtureEnsemble(string statePath)
    {
        var incumbent = PreviousBundle(Rows(520, 1));
        incumbent.FeatureDerivationVersion = incumbent.NeuralFeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        incumbent.Learned = new LearnedScoringStrategy.WeightsData
        {
            Version = LearnedScoringStrategy.CurrentWeightsVersion, TrainingGeneration = 1,
            Weights = new double[CandidateFeatures.FeatureCount], Bias = .84
        };
        incumbent.Neural!.Version = NeuralScoringStrategy.CurrentWeightsVersion;
        incumbent.Neural.WeightsIH = new double[CandidateFeatures.FeatureCount * NeuralScoringStrategy.Hidden1Size];
        incumbent.Neural.BiasH1 = new double[NeuralScoringStrategy.Hidden1Size];
        incumbent.Neural.WeightsH1H2 = new double[NeuralScoringStrategy.Hidden2Size * NeuralScoringStrategy.Hidden1Size];
        incumbent.Neural.FeatureMeans = incumbent.Neural.FeatureStdDevs = incumbent.Neural.ImputationMeans = null;
        Assert.True(NeuralScoringStrategy.IsValidParameters(incumbent.Neural));
        WritePreviousSnapshot(statePath, incumbent);
        Assert.NotNull(new AcceptedModelStore(statePath).Read());
        var ensemble = Create(statePath);
        ensemble.SetPinnedNeuralTrainingPrior(new NeuralScoringStrategy.PredictionSnapshot(incumbent.Neural, incumbent.NeuralFeatureDerivationVersion));
        return ensemble;
    }

    private static TrainingExample[] CurrentRows(int count, int seed)
    {
        var rows = Rows(count, seed);
        foreach (var row in rows) row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        return rows;
    }

    private static TrainingExample UnknownAgePreference(TrainingExample row) => new()
    {
        Features = row.Features.Copy(), Label = row.Label, SampleWeight = row.SampleWeight,
        UserId = row.UserId, ObservationId = row.ObservationId, ObservationAliases = row.ObservationAliases,
        HasStableObservationId = row.HasStableObservationId, GeneratedAtUtc = row.GeneratedAtUtc,
        PredictionAtUtc = row.PredictionAtUtc, HasUnknownOutcomeAge = true, IsObserved = row.IsObserved
    };

    private static TrainingExample[] CurrentHoldout()
    {
        var rows = Holdout();
        foreach (var row in rows) row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        return rows;
    }

    private static TrainingExample[] MixedCurrentRows(int count, int seed)
    {
        var rows = CurrentRows(count, seed);
        SetMixedOutcomes(rows);
        return rows;
    }

    private static TrainingExample[] MixedCurrentHoldout(int seed)
    {
        var candidates = Rows(2000, seed, permanentHoldout: true);
        var calibration = candidates.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).Take(60).ToArray();
        var acceptance = candidates.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0).Take(60).ToArray();
        SetMixedOutcomes(calibration);
        SetMixedOutcomes(acceptance);
        return calibration.Concat(acceptance).ToArray();
    }

    private static void SetMixedOutcomes(TrainingExample[] rows)
    {
        for (var index = 0; index < rows.Length; index++)
        {
            rows[index].Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
            rows[index].Label = index % 2 == 0 ? .85 : .05;
            rows[index].Features.CombinedCriticScore = rows[index].Label;
        }
    }

    private static TrainingExample[] Rows(int count, int seed, bool permanentHoldout = false)
        => Enumerable.Range(1, checked(count * 10)).Where(index => (index % 10 == 0) == permanentHoldout).Take(count).Select(index => new TrainingExample
        {
            Features = new CandidateFeatures { GenreSimilarity = .1, CombinedCriticScore = .1 },
            Label = .85, UserId = User, GeneratedAtUtc = ReferenceTime,
            ObservationId = new Guid(index, (short)seed, 0, new byte[8]), HasStableObservationId = true
        }).ToArray();

    private static TrainingExample[] Holdout()
    {
        var candidates = Rows(1000, 2, permanentHoldout: true);
        return candidates.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0).Take(24)
            .Concat(candidates.Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0).Take(33)).ToArray();
    }

    private static AcceptedModelBundle PreviousBundle(TrainingExample[] fit) => new()
    {
        Version = 2, IsProvisional = true, Revision = 8, TrainedAtUtc = new DateTime(2026, 11, 14, 2, 32, 40, DateTimeKind.Utc),
        AlphaCap = .75, NeuralCap = .3, Mixture = new AdmissionMixture(.66, .09),
        CalibrationLoss = .0329, CalibrationTitleCount = 24, OperatingInputDigest = new string('A', 64),
        AcceptanceLedgerRequired = true, AcceptanceObservationIds = Rows(20, 3, permanentHoldout: true).Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) != 0).Take(2).Select(row => row.ObservationId).ToArray(),
        Learned = new LearnedScoringStrategy.WeightsData
        {
            Version = 5, TrainingGeneration = 6, Weights = new double[38], Bias = .85,
            FeatureMeans = new double[38], FeatureStdDevs = Enumerable.Repeat(1d, 38).ToArray(), ImputationMeans = new double[38]
        },
        Neural = new NeuralScoringStrategy.NeuralWeightsData
        {
            Version = 5, TrainingGeneration = 6, WeightsIH = new double[38 * 76], BiasH1 = new double[76],
            WeightsH1H2 = new double[76 * 96], BiasH2 = new double[96], WeightsH2H3 = new double[96 * 48], BiasH3 = new double[48],
            WeightsH3H4 = new double[48 * 24], BiasH4 = new double[24], WeightsH4O = new double[24],
            FeatureMeans = new double[38], FeatureStdDevs = Enumerable.Repeat(1d, 38).ToArray(), ImputationMeans = new double[38]
        },
        State = new EnsembleScoringStrategy.EnsembleStateData
        {
            Alpha = .75, NeuralBeta = .12, ObservedTrainingIds = fit.Select(row => row.ObservationId).ToArray(), TrainingExampleCount = fit.Length
        }
    };

    private static void WritePreviousSnapshot(string statePath, AcceptedModelBundle bundle)
    {
        File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, JsonSerializer.Serialize(bundle));
        new AcceptanceObservationLedger(AcceptedModelStore.GetLedgerPath(statePath), File.WriteAllText).Spend(bundle.AcceptanceObservationIds, [], false);
        File.WriteAllText(statePath + ".assessment.json", JsonSerializer.Serialize(new ModelTrainingAssessment
        {
            AcceptedModelRevision = bundle.Revision, IndependentAdmissionEnabled = true, AcceptanceLedgerRequired = true,
            ObservedTrainingIds = bundle.State.ObservedTrainingIds!, TrainingExampleCount = bundle.State.TrainingExampleCount,
            Decision = AdmissionDecision.Unknown("ProvisionalParametersRetained", 24, 0)
        }));
    }

    private sealed class FrozenScorer(Func<CandidateFeatures, double> score) : IScoringStrategy
    {
        public string Name => "Frozen incumbent";

        public string NameKey => "strategyEnsemble";

        public double Score(CandidateFeatures features) => score(features);

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => ScoringHelper.BuildMarginalExplanation(features, Score, Name);
    }
}
