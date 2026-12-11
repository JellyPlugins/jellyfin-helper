using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Atomic complete checkpoint round trips, invalid evidence/coordinates and non-destructive failure.</summary>
public sealed class AcceptedModelStoreTests : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "jfh-accepted-model-" + Guid.NewGuid().ToString("N"));

    public AcceptedModelStoreTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best-effort temporary artifact cleanup */ }
        catch (UnauthorizedAccessException) { /* best-effort temporary artifact cleanup */ }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void AtomicBundleRoundTripPreservesV6ParametersAndDoesNotRewriteOtherFiles()
    {
        var statePath = Path.Join(_directory, "ensemble_state.json");
        var weightsPath = Path.Join(_directory, "ml_weights.json");
        File.WriteAllText(statePath, "legacy-state-canary");
        File.WriteAllText(weightsPath, "legacy-weights-canary");
        var store = new AcceptedModelStore(statePath);
        var bundle = Bundle();
        Assert.True(store.Commit(bundle));
        var restored = Assert.IsType<AcceptedModelBundle>(store.Read());
        Assert.Equal(bundle.Mixture, restored.Mixture);
        Assert.Equal(6, restored.Learned.Version);
        Assert.Equal(6, restored.Neural!.Version);
        Assert.Equal(bundle.Revision, restored.Revision);
        Assert.Equal(bundle.AcceptanceObservationIds, restored.AcceptanceObservationIds);
        Assert.Equal("legacy-state-canary", File.ReadAllText(statePath));
        Assert.Equal("legacy-weights-canary", File.ReadAllText(weightsPath));
        var learned = Assert.IsType<LearnedScoringStrategy>(LearnedScoringStrategy.FromParameters(restored.Learned));
        using var neural = Assert.IsType<NeuralScoringStrategy>(NeuralScoringStrategy.FromParameters(restored.Neural));
        var features = new CandidateFeatures { GenreSimilarity = .7, CombinedCriticScore = .6 };
        var expectedL = learned.Score(features);
        var expectedN = neural.Score(features);
        Array.Fill(restored.Learned.Weights, 99);
        Array.Fill(restored.Neural.WeightsIH, 99);
        Assert.Equal(expectedL, learned.Score(features));
        Assert.Equal(expectedN, neural.Score(features));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("commit")]
    [InlineData("history")]
    public void PersistenceFailuresLogOnlyFixedOperationsAndErrorCodes(string operation)
    {
        const string sentinel = "PRIVATE_MODEL_PAYLOAD";
        var statePath = Path.Join(_directory, sentinel + ".json");
        var logger = new Mock<ILogger>();
        var store = new AcceptedModelStore(statePath, logger.Object, (_, _) => throw new IOException(sentinel));
        if (operation == "read")
        {
            File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, "{" + sentinel);
            Assert.Null(store.Read());
        }
        else if (operation == "history")
        {
            File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath) + ".history.0.json", "{" + sentinel);
            Assert.Empty(store.ReadHistory());
        }
        else
        {
            Assert.False(store.Commit(Bundle()));
        }

        var entry = Assert.Single(logger.Invocations, invocation => invocation.Method.Name == "Log");
        Assert.Null(entry.Arguments[3]);
        var logged = Assert.IsType<string>(Assert.IsType<object>(entry.Arguments[2], exactMatch: false).ToString());
        Assert.DoesNotContain(sentinel, logged, StringComparison.Ordinal);
        Assert.Contains("HResult", logged, StringComparison.Ordinal);
    }

    [Fact]
    public void StorageFailureLeavesTheCompleteIncumbentFileBitIdentical()
    {
        var statePath = Path.Join(_directory, "ensemble_state.json");
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(Bundle()));
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        var failing = new AcceptedModelStore(statePath, write: (_, _) => throw new IOException("injected atomic write failure"));
        var candidate = Bundle();
        candidate.Revision = 2;
        candidate.Mixture = new AdmissionMixture(.5, .1);
        Assert.False(failing.Commit(candidate));
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        Assert.Equal(1, store.Read()!.Revision);
    }

    [Fact]
    public void FailureAfterLedgerWriteKeepsTheIncumbentAndConservativelySpendsTheUnpublishedBlock()
    {
        var statePath = Path.Join(_directory, "ledger-first.json");
        var store = new AcceptedModelStore(statePath);
        var first = Bundle();
        Assert.True(store.Commit(first));
        var modelPath = AcceptedModelStore.GetBundlePath(statePath)!;
        var before = File.ReadAllBytes(modelPath);
        var next = Bundle();
        next.Revision = 2;
        next.AcceptanceObservationIds = Enumerable.Range(21, 20).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray();
        var failing = new AcceptedModelStore(statePath, write: (path, contents) =>
        {
            if (path == modelPath) throw new IOException("failure after the evidence ledger commit");
            File.WriteAllText(path, contents);
        });
        Assert.False(failing.Commit(next));
        Assert.Equal(before, File.ReadAllBytes(modelPath));
        Assert.Equal(40, store.ReadSpentAcceptanceIds(store.Read()).Count);
        Assert.True(next.AcceptanceObservationIds.All(store.ReadSpentAcceptanceIds(store.Read()).Contains));
    }

    [Fact]
    public void LegacyCumulativeEvidenceMigratesWithoutBeingCopiedIntoEveryNewArchive()
    {
        var statePath = Path.Join(_directory, "migration.json");
        var legacy = Bundle();
        legacy.AcceptanceObservationIds = Enumerable.Range(1, 1200).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray();
        File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, JsonSerializer.Serialize(legacy));
        var store = new AcceptedModelStore(statePath);
        Assert.Equal(1200, store.ReadSpentAcceptanceIds(store.Read()).Count);
        for (var revision = 2; revision <= 5; revision++)
        {
            var next = Bundle();
            next.Revision = revision;
            next.TrainedAtUtc = DateTime.UtcNow.AddMinutes(revision);
            next.AcceptanceObservationIds = Enumerable.Range(1200 + revision * 20, 20).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray();
            Assert.True(store.Commit(next));
        }

        Assert.Equal(1280, store.ReadSpentAcceptanceIds(store.Read()).Count);
        Assert.True(legacy.AcceptanceObservationIds.All(store.ReadSpentAcceptanceIds(store.Read()).Contains));
        Assert.All(store.ReadHistory(), bundle => Assert.Equal(20, bundle.AcceptanceObservationIds.Length));
        Assert.Equal(2, store.ReadHistory().Length);
        Assert.Single(Directory.GetFiles(_directory, "*.acceptance-ledger.txt"));
    }

    [Theory]
    [InlineData("dimension")]
    [InlineData("nan")]
    [InlineData("version")]
    [InlineData("cap")]
    [InlineData("duplicate-evidence")]
    [InlineData("missing-utility")]
    [InlineData("frozen")]
    [InlineData("negative-alpha")]
    [InlineData("negative-neural")]
    [InlineData("negative-coefficient")]
    [InlineData("missing-neural")]
    [InlineData("missing-evidence")]
    [InlineData("empty-evidence")]
    [InlineData("negative-loss")]
    [InlineData("invalid-ndcg")]
    [InlineData("zero-improvement")]
    [InlineData("invalid-state")]
    [InlineData("invalid-retirement")]
    [InlineData("non-utc")]
    [InlineData("publication-non-utc")]
    [InlineData("publication-before-fitting")]
    [InlineData("null-history-entry")]
    public void InvalidCandidateCannotOverwriteOrLoadAsAnAcceptedModel(string corruption)
    {
        var statePath = Path.Join(_directory, "ensemble_state.json");
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(Bundle()));
        var before = File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!);
        var candidate = Bundle();
        switch (corruption)
        {
            case "dimension": candidate.Learned.Weights = [1]; break;
            case "nan": candidate.Neural!.WeightsIH[0] = double.NaN; break;
            case "version": candidate.Learned.Version = 4; break;
            case "cap": candidate.NeuralCap = 1; break;
            case "duplicate-evidence": candidate.AcceptanceObservationIds = Enumerable.Repeat(Guid.NewGuid(), 20).ToArray(); break;
            case "missing-utility": candidate.Utility = null; break;
            case "frozen": candidate.State.QualityGateFrozen = true; break;
            case "negative-alpha": candidate.AlphaCap = -.1; break;
            case "negative-neural": candidate.NeuralCap = -.1; break;
            case "negative-coefficient": candidate.Mixture = new AdmissionMixture(-.1, .1); break;
            case "missing-neural": candidate.Neural = null; break;
            case "missing-evidence": candidate.AcceptanceObservationIds = []; break;
            case "empty-evidence": candidate.AcceptanceObservationIds[0] = Guid.Empty; break;
            case "negative-loss": candidate.Utility = candidate.Utility! with { CandidateLoss = -.1 }; break;
            case "invalid-ndcg": candidate.Utility = candidate.Utility! with { CandidateNdcg = 1.1 }; break;
            case "zero-improvement": candidate.Utility = candidate.Utility! with { LowerHeuristicImprovement = 0 }; break;
            case "invalid-state": candidate.State.SchemaVersion = 99; break;
            case "invalid-retirement": candidate.Retired = true; candidate.State.QualityGateFrozen = true; break;
            case "non-utc": candidate.TrainedAtUtc = DateTime.SpecifyKind(candidate.TrainedAtUtc, DateTimeKind.Unspecified); break;
            case "publication-non-utc": candidate.PublishedAtUtc = DateTime.SpecifyKind(candidate.TrainedAtUtc.AddMinutes(1), DateTimeKind.Unspecified); break;
            case "publication-before-fitting": candidate.PublishedAtUtc = candidate.TrainedAtUtc.AddTicks(-1); break;
            case "null-history-entry": candidate.State.MetricsHistory = [null!]; break;
        }

        Assert.False(store.Commit(candidate));
        Assert.Equal(before, File.ReadAllBytes(AcceptedModelStore.GetBundlePath(statePath)!));
        if (corruption == "nan")
        {
            Assert.Null(NeuralScoringStrategy.FromParameters(candidate.Neural!));
        }
        else
        {
            File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, JsonSerializer.Serialize(candidate));
            Assert.Null(store.Read());
        }
    }

    [Theory]
    [InlineData("version")]
    [InlineData("dimension")]
    [InlineData("publication-before-fitting")]
    [InlineData("publication-non-utc")]
    public void RejectedPreLedgerParametersKeepValidatedSpentIdentitiesDuringLoadAndReplacement(string rejection)
    {
        var statePath = Path.Join(_directory, "rejected-pre-ledger.json");
        var legacy = Bundle();
        if (rejection == "version") legacy.Learned.Version = 5;
        else if (rejection == "dimension") legacy.Learned.Weights = [1];
        else if (rejection == "publication-before-fitting") legacy.PublishedAtUtc = legacy.TrainedAtUtc.AddTicks(-1);
        else legacy.PublishedAtUtc = DateTime.SpecifyKind(legacy.TrainedAtUtc.AddTicks(1), DateTimeKind.Unspecified);
        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        File.WriteAllText(path, JsonSerializer.Serialize(legacy));
        var before = File.ReadAllBytes(path);
        var store = new AcceptedModelStore(statePath);

        Assert.Null(store.Read(out var superseded, out var receiptRevision));
        Assert.Null(superseded);
        Assert.Equal(legacy.Revision, receiptRevision);
        Assert.Equal(legacy.AcceptanceObservationIds.Order(), store.ReadSpentAcceptanceIds(null).Order());
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1.0), statePath: statePath);
        Assert.Equal(legacy.AcceptanceObservationIds.Order(), ensemble.GetAcceptedObservationIds()!.Order());
        Assert.Equal(0, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(AcceptedModelStore.GetLedgerPath(statePath)));

        var next = Bundle();
        next.AcceptanceObservationIds = Enumerable.Range(21, 20).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray();
        Assert.True(new AcceptedModelStore(statePath).Commit(next));
        var restarted = new AcceptedModelStore(statePath);
        Assert.Equal(legacy.AcceptanceObservationIds.Concat(next.AcceptanceObservationIds).Order(), restarted.ReadSpentAcceptanceIds(restarted.Read()).Order());
        Assert.Empty(restarted.ReadHistory()); // Rejected prediction parameters never become an accepted archive.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidPublicationNeverGrantsSchemaOnlyRestorationButKeepsItsReceipt(bool requiredLedger)
    {
        var statePath = Path.Join(_directory, "invalid-publication-v5.json");
        var legacy = Bundle();
        legacy.Revision = 8;
        legacy.Learned = new LearnedScoringStrategy.WeightsData { Version = 5, TrainingGeneration = 1, Weights = new double[38], Bias = .7 };
        legacy.Neural = null;
        legacy.Mixture = new AdmissionMixture(.5, 0);
        legacy.State.ObservedTrainingIds = legacy.AcceptanceObservationIds;
        legacy.State.TrainingExampleCount = legacy.AcceptanceObservationIds.Length;
        legacy.AcceptanceLedgerRequired = requiredLedger;
        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        File.WriteAllText(path, JsonSerializer.Serialize(legacy));
        if (requiredLedger) new AcceptanceObservationLedger(AcceptedModelStore.GetLedgerPath(statePath), File.WriteAllText).Spend(legacy.AcceptanceObservationIds, [], false);
        var store = new AcceptedModelStore(statePath);
        Assert.Null(store.Read(out var intact));
        Assert.NotNull(intact);

        legacy.PublishedAtUtc = legacy.TrainedAtUtc.AddTicks(-1);
        File.WriteAllText(path, JsonSerializer.Serialize(legacy));
        Assert.Null(store.Read(out var superseded, out var revision));
        Assert.Null(superseded);
        Assert.Equal(legacy.Revision, revision);
        Assert.Equal(legacy.AcceptanceObservationIds.Order(), store.ReadSpentAcceptanceIds(null).Order());
        Assert.Equal(legacy.Revision, store.ReadReceipt()!.Revision);
        var replacement = Bundle();
        replacement.Revision = revision + 1;
        replacement.AcceptanceObservationIds = Enumerable.Range(21, 20).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray();
        Assert.True(store.Commit(replacement));
        Assert.Equal(40, store.ReadSpentAcceptanceIds(null).Count);
        Assert.Equal(replacement.Revision, store.Read()!.Revision);
        Assert.Empty(store.ReadHistory());
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("absent-lineage")]
    [InlineData("zero-lineage")]
    [InlineData("same-revision")]
    [InlineData("future-lineage")]
    [InlineData("missing-publication")]
    [InlineData("non-utc-publication")]
    [InlineData("missing-incumbent-improvement")]
    [InlineData("missing-fresh-evidence")]
    public void HistoricalLineageRequiresAnOlderOrdinalAndFreshIndependentApproval(string fault)
    {
        var statePath = Path.Join(_directory, "restored-lineage.json");
        var bundle = Bundle();
        bundle.Revision = 10;
        bundle.RestoredFromRevision = 9;
        bundle.TrainedAtUtc = DateTime.UtcNow.AddDays(2);
        bundle.PublishedAtUtc = DateTime.UtcNow;
        bundle.Utility = bundle.Utility! with { LowerIncumbentImprovement = .02 };
        switch (fault)
        {
            case "absent-lineage": bundle.RestoredFromRevision = null; break;
            case "zero-lineage": bundle.RestoredFromRevision = 0; break;
            case "same-revision": bundle.RestoredFromRevision = bundle.Revision; break;
            case "future-lineage": bundle.RestoredFromRevision = bundle.Revision + 1; break;
            case "missing-publication": bundle.PublishedAtUtc = null; break;
            case "non-utc-publication": bundle.PublishedAtUtc = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified); break;
            case "missing-incumbent-improvement": bundle.Utility = bundle.Utility with { LowerIncumbentImprovement = null }; break;
            case "missing-fresh-evidence": bundle.AcceptanceObservationIds = []; break;
        }

        var store = new AcceptedModelStore(statePath);
        Assert.Equal(fault == "valid", store.Commit(bundle));
        if (fault == "valid")
        {
            var loaded = store.Read()!;
            Assert.Equal(bundle.TrainedAtUtc, loaded.TrainedAtUtc);
            Assert.Equal(bundle.PublishedAtUtc, loaded.PublishedAtUtc);
            Assert.Equal(bundle.RestoredFromRevision, loaded.RestoredFromRevision);
        }
        else if (fault != "missing-fresh-evidence")
        {
            File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, JsonSerializer.Serialize(bundle));
            Assert.Null(store.Read());
            Assert.Equal(bundle.AcceptanceObservationIds.Order(), store.ReadSpentAcceptanceIds(null).Order());
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("absent-lineage")]
    [InlineData("wrong-source")]
    [InlineData("changed-weights")]
    [InlineData("changed-neural-weights")]
    [InlineData("changed-input-policy")]
    [InlineData("nonfinite-bias")]
    [InlineData("zero-equivalent")]
    [InlineData("non-utc-publication")]
    [InlineData("retired-source")]
    [InlineData("memory-source")]
    [InlineData("missing-memory-source")]
    [InlineData("changed-fitting-time")]
    [InlineData("missing-calibration")]
    [InlineData("missing-digest")]
    [InlineData("borrowed-valid")]
    [InlineData("borrowed-incompatible")]
    [InlineData("borrowed-loss")]
    [InlineData("borrowed-missing-loss")]
    [InlineData("borrowed-changed-learned")]
    public void ClockRollbackRequiresAnExplicitUnchangedProvisionalParameterLineage(string fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        var statePath = Path.Join(_directory, "retained-lineage.json");
        var original = Bundle();
        original.Version = 2;
        original.IsProvisional = true;
        original.ProvisionalOperatingPolicyVersion = EnsembleScoringStrategy.CurrentProvisionalOperatingPolicyVersion;
        original.Utility = null;
        original.CalibrationLoss = .01;
        original.CalibrationTitleCount = 24;
        original.OperatingInputDigest = new string('a', 64);
        original.State.TrainingExampleCount = 100;
        original.Learned.TrainingGeneration = 1;
        original.Neural!.TrainingGeneration = 1;
        original.Revision = 3;
        original.TrainedAtUtc = DateTime.UtcNow.AddDays(2);
        original.PublishedAtUtc = original.TrainedAtUtc;
        if (fault.StartsWith("borrowed-", StringComparison.Ordinal))
        {
            original.FeatureDerivationVersion = original.NeuralFeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        }

        if (fault == "zero-equivalent") original.Learned.Bias = 0.0;
        if (fault == "retired-source")
        {
            original.Retired = true;
            original.State.QualityGateFrozen = true;
            original.RetirementUtility = new AdmissionUtility(.01, .9, .02, null, .02);
        }

        var memoryOnly = fault is "memory-source" or "missing-memory-source";
        var store = new AcceptedModelStore(memoryOnly ? null : statePath);
        Assert.True(store.Commit(original));
        var retained = memoryOnly ? JsonSerializer.Deserialize<AcceptedModelBundle>(JsonSerializer.Serialize(original))! : store.Read()!;

        retained.Revision++;
        retained.RestoredFromRevision = original.Revision;
        retained.PublishedAtUtc = DateTime.UtcNow;
        retained.Retired = false;
        retained.State.QualityGateFrozen = false;
        if (fault.StartsWith("borrowed-", StringComparison.Ordinal))
        {
            retained.BorrowedNeuralCalibrationLoss = .1;
            retained.Neural!.BiasOutput += .01;
            retained.Neural.TrainingGeneration++;
        }

        switch (fault)
        {
            case "absent-lineage": retained.RestoredFromRevision = null; break;
            case "wrong-source": retained.RestoredFromRevision = original.Revision - 1; break;
            case "changed-weights": retained.Learned.Weights[0] += .01; break;
            case "changed-neural-weights": retained.Neural!.BiasOutput += .01; break;
            case "changed-input-policy": retained.Learned.ModelInputPolicyVersion = 1; break;
            case "nonfinite-bias": retained.Learned.Bias = double.NaN; break;
            case "zero-equivalent": retained.Learned.Bias = BitConverter.Int64BitsToDouble(long.MinValue); break;
            case "non-utc-publication": retained.PublishedAtUtc = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Local); break;
            case "changed-fitting-time": retained.TrainedAtUtc = original.TrainedAtUtc.AddTicks(1); break;
            case "missing-calibration": retained.CalibrationLoss = null; break;
            case "missing-digest": retained.OperatingInputDigest = null; break;
            case "borrowed-incompatible": retained.NeuralFeatureDerivationVersion--; break;
            case "borrowed-loss": retained.BorrowedNeuralCalibrationLoss = .5; break;
            case "borrowed-missing-loss": retained.BorrowedNeuralCalibrationLoss = null; break;
            case "borrowed-changed-learned": retained.Learned.Weights[0] += .01; break;
        }

        if (memoryOnly)
        {
            Assert.Equal(fault == "memory-source", store.Commit(retained, fault == "memory-source" ? original : null));
            return;
        }

        var expectedPublication = fault is "valid" or "zero-equivalent" or "borrowed-valid";
        Assert.Equal(expectedPublication, store.Commit(retained));
        var loaded = store.Read()!;
        Assert.Equal(original.TrainedAtUtc, loaded.TrainedAtUtc);
        Assert.Equal(expectedPublication ? retained.Revision : original.Revision, loaded.Revision);
        Assert.Null(loaded.Utility);
    }

    [Fact]
    public void FailedReplacementOfRejectedPreLedgerModelSpendsLegacyIdsBeforeTheModelWrite()
    {
        var statePath = Path.Join(_directory, "rejected-ledger-first.json");
        var legacy = Bundle();
        legacy.Learned.Version = 5;
        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        File.WriteAllText(path, JsonSerializer.Serialize(legacy));
        var before = File.ReadAllBytes(path);
        var next = Bundle();
        next.AcceptanceObservationIds = Enumerable.Range(21, 20).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray();
        var store = new AcceptedModelStore(statePath, write: (target, json) =>
        {
            if (target == path) throw new IOException("injected replacement failure");
            File.WriteAllText(target, json);
        });

        Assert.False(store.Commit(next));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(40, new AcceptedModelStore(statePath).ReadSpentAcceptanceIds(null).Count);
    }

    [Theory]
    [InlineData("empty-id")]
    [InlineData("duplicate-id")]
    [InlineData("missing-ids")]
    [InlineData("missing-utility")]
    [InlineData("invalid-improvement")]
    [InlineData("malformed")]
    public void RejectedPreLedgerCorruptionCannotBecomeSpentEvidenceOrBeOverwritten(string corruption)
    {
        var statePath = Path.Join(_directory, "corrupt-pre-ledger.json");
        var legacy = Bundle();
        legacy.Learned.Version = 5;
        switch (corruption)
        {
            case "empty-id": legacy.AcceptanceObservationIds[0] = Guid.Empty; break;
            case "duplicate-id": legacy.AcceptanceObservationIds[0] = legacy.AcceptanceObservationIds[1]; break;
            case "missing-ids": legacy.AcceptanceObservationIds = null!; break;
            case "missing-utility": legacy.Utility = null; break;
            case "invalid-improvement": legacy.Utility = legacy.Utility! with { LowerHeuristicImprovement = 0 }; break;
        }

        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        File.WriteAllText(path, corruption == "malformed" ? "{broken" : JsonSerializer.Serialize(legacy));
        var before = File.ReadAllBytes(path);
        var store = new AcceptedModelStore(statePath);
        Assert.Null(store.Read());
        Assert.Throws<InvalidDataException>(() => store.ReadSpentAcceptanceIds(null));
        Assert.Throws<InvalidDataException>(() => store.ReadReceipt());
        Assert.False(store.Commit(Bundle()));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(AcceptedModelStore.GetLedgerPath(statePath)));
    }

    [Fact]
    public void RejectedModelCannotRecreateItsMissingRequiredLedger()
    {
        var statePath = Path.Join(_directory, "rejected-required-ledger.json");
        var legacy = Bundle();
        legacy.Learned.Version = 5;
        legacy.AcceptanceLedgerRequired = true;
        File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, JsonSerializer.Serialize(legacy));
        var store = new AcceptedModelStore(statePath);
        Assert.Null(store.Read());
        Assert.Throws<IOException>(() => store.ReadSpentAcceptanceIds(null));
        Assert.Throws<IOException>(() => store.ReadReceipt());
        Assert.False(store.Commit(Bundle()));
        Assert.False(File.Exists(AcceptedModelStore.GetLedgerPath(statePath)));
    }

    [Fact]
    public void MissingMalformedAndMemoryOnlyStoresDegradeWithoutProducingPerfectMetrics()
    {
        var statePath = Path.Join(_directory, "ensemble_state.json");
        var store = new AcceptedModelStore(statePath);
        Assert.Null(store.Read());
        File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, "{broken");
        Assert.Null(store.Read());
        Assert.True(new AcceptedModelStore(null).Commit(Bundle()));
        Assert.Null(new AcceptedModelStore(null).Read());
        Assert.Null(LearnedScoringStrategy.FromParameters(new LearnedScoringStrategy.WeightsData()));
        Assert.Null(NeuralScoringStrategy.FromParameters(new NeuralScoringStrategy.NeuralWeightsData()));
    }

    [Fact]
    public void ArchivesAreBoundedToTwoPreviousAcceptedVersionsAndExpireWithoutDeletingTheCurrentModel()
    {
        var statePath = Path.Join(_directory, "ensemble_state.json");
        var store = new AcceptedModelStore(statePath);
        for (var version = 1; version <= 5; version++)
        {
            var bundle = Bundle();
            bundle.Revision = version;
            bundle.TrainedAtUtc = DateTime.UtcNow.AddMinutes(version);
            Assert.True(store.Commit(bundle));
        }

        Assert.Equal(5, store.Read()!.Revision);
        Assert.Equal(new long[] { 4, 3 }, store.ReadHistory().Select(bundle => bundle.Revision).ToArray());
        Assert.Equal(2, Directory.GetFiles(_directory, "*.history.*.json").Length);
        var expired = Bundle();
        expired.TrainedAtUtc = DateTime.UtcNow.AddDays(-91);
        File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath) + ".history.0.json", JsonSerializer.Serialize(expired));
        Assert.Single(store.ReadHistory());
        Assert.False(File.Exists(AcceptedModelStore.GetBundlePath(statePath) + ".history.0.json"));
        Assert.Equal(5, store.Read()!.Revision);
    }

    [Fact]
    public void OversizedReadsAndWritesFailClosedBeforeChangingTheIncumbentOrLedger()
    {
        var statePath = Path.Join(_directory, "size-bound.json");
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(Bundle()));
        var path = AcceptedModelStore.GetBundlePath(statePath)!;
        var before = File.ReadAllBytes(path);
        var ledgerPath = AcceptedModelStore.GetLedgerPath(statePath)!;
        var ledger = File.ReadAllBytes(ledgerPath);
        var oversized = Bundle();
        oversized.State.UpdatedAt = new string('x', 11 * 1024 * 1024);
        Assert.False(store.Commit(oversized));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(ledger, File.ReadAllBytes(ledgerPath));
        using (var file = File.OpenWrite(path)) file.SetLength(11 * 1024 * 1024);
        Assert.Null(store.Read());
        Assert.Equal(ledger, File.ReadAllBytes(ledgerPath));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("invalid")]
    [InlineData("malformed")]
    [InlineData("oversized")]
    [InlineData("retired")]
    public void UnusableArchiveSlotsNeverReplaceOrDeleteTheActiveModel(string kind)
    {
        var statePath = Path.Join(_directory, "bad-history.json");
        var store = new AcceptedModelStore(statePath);
        Assert.True(store.Commit(Bundle()));
        var activePath = AcceptedModelStore.GetBundlePath(statePath)!;
        var before = File.ReadAllBytes(activePath);
        var historyPath = activePath + ".history.0.json";
        var historical = Bundle();
        if (kind == "invalid") historical.Version = 99;
        if (kind == "retired")
        {
            historical.Retired = true;
            historical.State.QualityGateFrozen = true;
            historical.RetirementUtility = new AdmissionUtility(.1, .8, null, null, .01);
        }

        File.WriteAllText(historyPath, kind == "null" ? "null" : JsonSerializer.Serialize(historical));
        if (kind == "malformed") File.WriteAllText(historyPath, "{invalid-json}");
        if (kind == "oversized")
        {
            using var file = File.OpenWrite(historyPath);
            file.SetLength(11 * 1024 * 1024);
        }

        Assert.Empty(store.ReadHistory());
        Assert.Equal(before, File.ReadAllBytes(activePath));
        Assert.Equal(1, store.Read()!.Revision);
    }

    [Fact]
    public void ExpiredActiveVersionIsRetainedButNotArchivedDuringAUsefulReplacement()
    {
        var statePath = Path.Join(_directory, "expired-active.json");
        var store = new AcceptedModelStore(statePath);
        var old = Bundle();
        old.TrainedAtUtc = DateTime.UtcNow.AddDays(-91);
        Assert.True(store.Commit(old));
        Assert.Equal(old.TrainedAtUtc, store.Read()!.TrainedAtUtc);
        var next = Bundle();
        next.Revision = 2;
        Assert.True(store.Commit(next));
        Assert.Empty(store.ReadHistory());
        Assert.Equal(2, store.Read()!.Revision);
    }

    [Fact]
    public void MemoryOnlyHistoryAndJsonNullDoNotCreateAClaimedModel()
    {
        Assert.Empty(new AcceptedModelStore(null).ReadHistory());
        var statePath = Path.Join(_directory, "json-null.json");
        File.WriteAllText(AcceptedModelStore.GetBundlePath(statePath)!, "null");
        Assert.Null(new AcceptedModelStore(statePath).Read());
        Assert.Throws<ArgumentNullException>(() => new AcceptedModelStore(null).Commit(null!));
    }

    private static AcceptedModelBundle Bundle()
    {
        var learned = new LearnedScoringStrategy();
        using var neural = new NeuralScoringStrategy();
        return new AcceptedModelBundle
        {
            Learned = learned.CapturePredictionSnapshot().ExportParameters(),
            Neural = neural.CapturePredictionSnapshot()!.ExportParameters(),
            Mixture = new AdmissionMixture(.4, .1),
            AlphaCap = .75,
            NeuralCap = .3,
            Revision = 1,
            TrainedAtUtc = DateTime.UtcNow,
            AcceptanceObservationIds = Enumerable.Range(1, 20).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray(),
            Utility = new AdmissionUtility(.02, .9, .03, .01, null),
            State = new EnsembleScoringStrategy.EnsembleStateData
            {
                SchemaVersion = EnsembleScoringStrategy.EnsembleStateData.CurrentSchemaVersion,
                Alpha = .75,
                NeuralBeta = .2,
                QualityGateFrozen = false
            }
        };
    }
}
