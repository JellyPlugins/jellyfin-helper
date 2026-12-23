using System.Collections.ObjectModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Falsifiable mixture admission, independent coefficient selection and per-user utility protections.</summary>
public sealed class EnsembleAdmissionEvaluatorTests
{
    private static readonly DateTime ReferenceTime = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualPlayedE2eSeedNeedsConfirmedCompletionBeforeSupportingProvisionalCalibration(bool confirmed)
    {
        var now = DateTime.UtcNow;
        var playedAt = now.AddMinutes(-1);
        var profile = new UserWatchProfile { UserId = Id(904), WatchedItems = new Collection<WatchedItemInfo>(Enumerable.Range(1, 160).Select(index => new WatchedItemInfo
        {
            ItemId = Id(904000 + index), ItemType = "Movie", Played = true, PlayCount = 1, LastPlayedDate = playedAt,
            IsFavorite = index == 1, ConfirmedCompletedAtUtc = confirmed ? playedAt : null,
            CompletionEpoch = confirmed ? Id(905) : null, CompletionSequence = confirmed ? index : null
        }).ToList()) };
        var rows = TrainingDataBuilder.BuildExamples([], new Collection<UserWatchProfile> { profile }, now, TestContext.Current.CancellationToken).Examples;
        Assert.Equal(160, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.True(row.IsObserved);
            Assert.True(row.Label > RankingMetrics.DefaultRelevanceThreshold);
            Assert.Equal(!confirmed, row.HasUnknownOutcomeAge);
            if (!confirmed)
            {
                Assert.Null(row.OutcomeAtUtc);
                Assert.InRange(row.ComputeEffectiveWeight(now), .25, .5);
            }
        });
        var fitting = rows.Take(120).ToArray();
        var calibration = rows.Skip(120).ToArray();
        Assert.Equal(confirmed, EnsembleAdmissionEvaluator.HasServingCalibrationSupport(calibration, now));
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1));
        Assert.True(ensemble.TrainValidated(fitting, calibration, false, TestContext.Current.CancellationToken));
        Assert.False(ensemble.LastAdmission!.Accepted);
        Assert.Null(ensemble.LastAdmission.Utility.CandidateLoss);
        Assert.Equal(confirmed, ensemble.LastAdmission.ProvisionalServing is not null);
        Assert.Equal(confirmed, ensemble.GetDiagnosticsSnapshot().EffectiveAlpha > 0);
    }

    [Fact]
    public void UnknownAgePreferencesRemainFittableWithoutEstablishingCalibrationSupport()
    {
        var unknown = UnknownAgePreferences(80, 901);
        Assert.All(unknown, row => Assert.True(row.ComputeEffectiveWeight(ReferenceTime) >= LearnedScoringStrategy.MinSampleWeight));
        Assert.False(EnsembleAdmissionEvaluator.HasServingCalibrationSupport(unknown, ReferenceTime));
        var models = new AdmissionModels(Constant(.5), Scorer(features => features.CombinedCriticScore));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateServingCalibration(unknown, models, new AdmissionMixture(.5, 0), ReferenceTime));
    }

    [Fact]
    public void UnknownAgePreferencesCannotReserveOrApproveFreshIndependentAcceptance()
    {
        var calibration = Examples(80, 902);
        var unknown = UnknownAgePreferences(80, 903);
        var reserved = new HashSet<Guid>();
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, unknown,
            new AdmissionModels(Constant(.5), Scorer(features => features.CombinedCriticScore)), ReferenceTime, .75, 0,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.False(decision.Accepted);
        Assert.Null(decision.Utility.LowerHeuristicImprovement);
        Assert.Empty(reserved);
        Assert.Empty(decision.ExaminedObservationIds);
    }

    private static TrainingExample[] UnknownAgePreferences(int count, int seed)
        => Examples(count, seed).Select(row => new TrainingExample
        {
            Features = row.Features.Copy(), Label = row.Label, UserId = row.UserId, ObservationId = row.ObservationId,
            HasStableObservationId = true, IsObserved = true, GeneratedAtUtc = ReferenceTime, PredictionAtUtc = ReferenceTime,
            HasUnknownOutcomeAge = true
        }).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManagedCalibrationReceiptFiltersUnknownAgeBeforeTheBoundedBlockAndStabilizes(bool includeKnown)
    {
        var now = DateTime.UtcNow;
        var candidates = Examples(10000, 970).Where(row => (SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1) == 0)
            .OrderBy(row => row.ObservationId).Take(EnsembleAdmissionEvaluator.MaximumEvaluationTitles + 80)
            .Select((row, index) => CalibrationReceiptObservation(row, index, includeKnown, now)).ToArray();
        Assert.Equal(EnsembleAdmissionEvaluator.MaximumEvaluationTitles + 80, candidates.Length);
        var fitting = UnknownAgePreferences(160, 990);
        foreach (var row in fitting)
        {
            row.GeneratedAtUtc = now.AddDays(-1);
            row.PredictionAtUtc = now.AddDays(-2);
            row.Label = .85;
            row.Features.CombinedCriticScore = .85;
            row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        }
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1));
        Assert.True(ensemble.TrainValidated(fitting, candidates, false, TestContext.Current.CancellationToken));
        Assert.False(ensemble.LastAdmission!.Accepted);
        Assert.Null(ensemble.LastAdmission.Utility.CandidateLoss);
        Assert.Empty(ensemble.LastAdmission.ExaminedObservationIds);
        Assert.Equal(includeKnown ? 80 : 0, ensemble.LastAdmission.Evidence.CalibrationTitles);
        var selected = ensemble.LastAdmission.Candidate;
        ensemble.TrainValidated(fitting, candidates, false, TestContext.Current.CancellationToken);
        Assert.Equal(includeKnown ? 80 : 0, ensemble.LastAdmission.Evidence.CalibrationTitles);
        Assert.Equal(selected, ensemble.LastAdmission.Candidate);
        Assert.False(ensemble.LastAdmission.Accepted);
        Assert.Empty(ensemble.LastAdmission.ExaminedObservationIds);
        Assert.All(fitting, row => Assert.True(row.HasUnknownOutcomeAge));
        Assert.All(candidates, row => Assert.Equal(.85, row.Label));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedSourceSafetyReceiptRoundTripsWithExactNestedValueEquality(bool incumbentRegression)
    {
        var measured = RefreshCalibration() with
        {
            SupportedDomains = RefreshCalibration().SupportedDomains.Select(row => row with
            {
                CandidateLoss = .2, HeuristicLoss = incumbentRegression ? .3 : .1,
                IncumbentLoss = incumbentRegression ? .1 : .3
            }).ToArray()
        };
        Assert.True(measured.HasValidDomainEvidence());
        Assert.False(measured.RankingSafe);
        var original = RefreshDecision(measured) with { ExaminedObservationIds = [Id(1)], FeatureDerivationVersion = 4 };
        var clone = JsonSerializer.Deserialize<AdmissionDecision>(JsonSerializer.Serialize(original))!;
        Assert.False(clone.Accepted);
        Assert.False(clone.ProvisionalServing!.SelectedCalibration.RankingSafe);
        Assert.Equal(measured.SupportedDomains, clone.ProvisionalServing.SelectedCalibration.SupportedDomains);
        Assert.Equal(original, clone);
        Assert.True(original == clone);
        Assert.Equal(original.GetHashCode(), clone.GetHashCode());
        Assert.Equal(measured, measured with { RankingSafe = false });
        Assert.Equal(measured.GetHashCode(), (measured with { RankingSafe = false }).GetHashCode());
        var changed = measured with { SupportedDomains = measured.SupportedDomains.Select(row => row with { CandidateLoss = Math.BitIncrement(row.CandidateLoss) }).ToArray() };
        Assert.NotEqual(measured, changed);
        Assert.NotEqual(original, RefreshDecision(changed) with { ExaminedObservationIds = [Id(1)], FeatureDerivationVersion = 4 });
    }

    [Theory]
    [InlineData(false, 0, double.NaN)]
    [InlineData(false, 12, double.NaN)]
    [InlineData(true, 0, double.NaN)]
    [InlineData(true, 12, double.NaN)]
    [InlineData(false, 0, double.PositiveInfinity)]
    [InlineData(false, 12, double.PositiveInfinity)]
    [InlineData(true, 0, double.PositiveInfinity)]
    [InlineData(true, 12, double.PositiveInfinity)]
    public void InvalidOrdinaryRankingReceiptExcludesUnscoredReservedSourceTitles(bool baseline, int index, double invalid)
    {
        var calibration = Examples(40, 940, origin: PredictionOrigin.Library);
        var ranking = Examples(40, 941, origin: PredictionOrigin.Library);
        var source = PositiveSourceRows(942, 2).Where(row => row.Features.IsExternalCandidate).ToArray();
        var acceptance = ranking.Concat(source).ToArray();
        foreach (var row in calibration.Concat(acceptance)) row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        foreach (var row in acceptance) row.Features.IsSeries = true;
        ranking.OrderBy(row => row.ObservationId).ElementAt(index).Features.RecencyScore = 1;
        var reserved = new HashSet<Guid>();
        var scored = new HashSet<Guid>();
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance,
            OrdinaryReceiptModels(acceptance, baseline, invalid, reserved, scored), ReferenceTime, .75, 0,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.False(decision.Accepted);
        Assert.Equal("InvalidPrediction", decision.Reason);
        Assert.Null(decision.Utility.CandidateLoss);
        Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), reserved.Order());
        Assert.Equal(ranking.Select(row => row.ObservationId).Order(), scored.Order());
        Assert.Equal(scored.Order(), decision.ExaminedObservationIds.Order());
        Assert.All(source, row => Assert.DoesNotContain(row.ObservationId, decision.ExaminedObservationIds));
    }

    [Theory]
    [InlineData(false, 0, double.NaN)]
    [InlineData(false, 3, double.NaN)]
    [InlineData(true, 0, double.NaN)]
    [InlineData(true, 3, double.NaN)]
    [InlineData(false, 0, double.PositiveInfinity)]
    [InlineData(false, 3, double.PositiveInfinity)]
    [InlineData(true, 0, double.PositiveInfinity)]
    [InlineData(true, 3, double.PositiveInfinity)]
    public void InvalidOrdinarySourceReceiptRetainsOnlyActuallyScoredReservedTitles(bool baseline, int index, double invalid)
    {
        var calibration = Examples(40, 943, origin: PredictionOrigin.Library);
        var ranking = Examples(40, 944, origin: PredictionOrigin.Library);
        var source = PositiveSourceRows(945, 2).Where(row => row.Features.IsExternalCandidate).ToArray();
        var acceptance = ranking.Concat(source).ToArray();
        foreach (var row in calibration.Concat(acceptance)) row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        foreach (var row in acceptance) row.Features.IsSeries = true;
        source.OrderBy(row => row.ObservationId).ElementAt(index).Features.RecencyScore = 1;
        var reserved = new HashSet<Guid>();
        var scored = new HashSet<Guid>();
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance,
            OrdinaryReceiptModels(acceptance, baseline, invalid, reserved, scored), ReferenceTime, .75, 0,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.False(decision.Accepted);
        Assert.Equal("InvalidPrediction", decision.Reason);
        Assert.Null(decision.Utility.CandidateLoss);
        Assert.Equal(reserved.Order(), scored.Order());
        Assert.Equal(scored.Order(), decision.ExaminedObservationIds.Order());
    }

    [Fact]
    public void InvalidOrdinaryRankingReceiptSpendsSourceOnlyTitlesDurablyWithoutExaminingOrReplayingThem()
    {
        var directory = Path.Join(Path.GetTempPath(), "jellyfin-source-receipt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var ledgerPath = Path.Join(directory, "spent.txt");
            var prior = Id(976);
            new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Spend([prior], [], false);
            var calibration = Examples(40, 977, origin: PredictionOrigin.Library);
            var ranking = Examples(40, 978, origin: PredictionOrigin.Library);
            var source = PositiveSourceRows(979, 2).Where(row => row.Features.IsExternalCandidate).ToArray();
            var acceptance = ranking.Concat(source).ToArray();
            foreach (var row in calibration.Concat(acceptance)) row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
            foreach (var row in acceptance) row.Features.IsSeries = true;
            var calls = 0;
            var learned = Scorer(features =>
            {
                if (!features.IsSeries) return features.CombinedCriticScore;
                calls++;
                Assert.False(features.IsExternalCandidate);
                return double.NaN;
            });
            AdmissionDecision Assess() => EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance,
                new(Constant(.5), learned), ReferenceTime, .75, 0, ids => ReserveFailureEvidence(ledgerPath, "nan", ids));
            var decision = Assess();
            Assert.Equal("InvalidPrediction", decision.Reason);
            Assert.Equal(ranking.Select(row => row.ObservationId).Order(), decision.ExaminedObservationIds.Order());
            var spent = new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Read([], true);
            Assert.Equal(acceptance.Select(row => row.ObservationId).Append(prior).Order(), spent.Order());
            var beforeReplay = calls;
            var replay = Assess();
            Assert.Equal("AcceptanceEvidenceAlreadySpent", replay.Reason);
            Assert.Empty(replay.ExaminedObservationIds);
            Assert.Equal(beforeReplay, calls);
            Assert.Equal(spent.Order(), new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Read([], true).Order());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AdmissionDecisionReceiptAndNestedDiagnosticGraphHaveDetachedJsonValueEquality()
    {
        var ids = new[] { Id(3), Id(1), Id(2) };
        var original = RefreshDecision(RefreshCalibration()) with { ExaminedObservationIds = ids, FeatureDerivationVersion = 4 };
        var clone = JsonSerializer.Deserialize<AdmissionDecision>(JsonSerializer.Serialize(original))!;
        Assert.NotSame(original.ExaminedObservationIds, clone.ExaminedObservationIds);
        Assert.NotSame(original.ProvisionalServing, clone.ProvisionalServing);
        Assert.Equal(original, clone);
        Assert.True(original == clone);
        Assert.Equal(original.GetHashCode(), clone.GetHashCode());
        Assert.Equal(ids.Order(), original.ExaminedObservationIds);
        var reordered = original with { ExaminedObservationIds = ids.Reverse().ToList() };
        Assert.Equal(original, reordered);
        Assert.Equal(original.GetHashCode(), reordered.GetHashCode());
        ids[0] = Id(4);
        Assert.DoesNotContain(Id(4), original.ExaminedObservationIds);
        Assert.NotEqual(original, original with { ExaminedObservationIds = ids });
        Assert.Throws<NotSupportedException>(() => ((IList<Guid>)original.ExaminedObservationIds)[0] = Id(4));
    }

    [Fact]
    public void AdmissionDecisionValueEqualityRetainsEveryScalarNestedTraceAndExaminedId()
    {
        var original = RefreshDecision(RefreshCalibration()) with { ExaminedObservationIds = [Id(1)], FeatureDerivationVersion = 4 };
        AdmissionDecision[] changed =
        [
            original with { Accepted = true }, original with { Reason = "Changed" }, original with { Candidate = new AdmissionMixture(.4, 0) },
            original with { Evidence = new AdmissionEvidence(1, 0, 0, 0) }, original with { Utility = original.Utility with { CandidateLoss = .01 } },
            original with { FeatureDerivationVersion = 3 }, original with { ProvisionalServing = null },
            original with { ProvisionalServing = original.ProvisionalServing! with { SelectedCalibration = original.ProvisionalServing.SelectedCalibration with { MixtureLoss = .03 } } },
            original with { ExaminedObservationIds = [] }, original with { ExaminedObservationIds = [Id(2)] }
        ];
        Assert.All(changed, value => Assert.NotEqual(original, value));
    }

    [Fact]
    public void InvalidExaminedReceiptsAreRejectedWithoutSilentlyDeduplicatingOrDroppingIds()
    {
        var original = AdmissionDecision.Unknown("Unknown", 0, 0);
        IReadOnlyList<Guid>[] invalid =
        [
            null!, [Guid.Empty], [Id(1), Id(1)],
            Enumerable.Range(1, EnsembleAdmissionEvaluator.MaximumEvaluationTitles + 1).Select(Id).ToArray()
        ];
        foreach (var ids in invalid)
        {
            Assert.Throws<JsonException>(() => original with { ExaminedObservationIds = ids });
            var document = JsonNode.Parse(JsonSerializer.Serialize(original))!.AsObject();
            document[nameof(AdmissionDecision.ExaminedObservationIds)] = JsonSerializer.SerializeToNode(ids);
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AdmissionDecision>(document.ToJsonString()));
        }

        var maximum = original with { ExaminedObservationIds = Enumerable.Range(1, EnsembleAdmissionEvaluator.MaximumEvaluationTitles).Select(Id).ToArray() };
        Assert.Equal(EnsembleAdmissionEvaluator.MaximumEvaluationTitles, maximum.ExaminedObservationIds.Count);
    }

    [Fact]
    public void MissingLegacyExaminedReceiptRemainsEmptyAndValueEqualAfterReload()
    {
        var original = RefreshDecision(RefreshCalibration());
        var document = JsonNode.Parse(JsonSerializer.Serialize(original))!.AsObject();
        Assert.True(document.Remove(nameof(AdmissionDecision.ExaminedObservationIds)));
        var restored = JsonSerializer.Deserialize<AdmissionDecision>(document.ToJsonString())!;
        Assert.Empty(restored.ExaminedObservationIds);
        Assert.Equal(original, restored);
        Assert.Equal(original.GetHashCode(), restored.GetHashCode());
    }

    [Fact]
    public void ServingCalibrationJsonCloneAndCanonicalSourceOrderHaveCompleteValueEquality()
    {
        var original = RefreshCalibration();
        var serializedDomain = JsonNode.Parse(JsonSerializer.Serialize(original.SupportedDomains[0]))!.AsObject();
        Assert.Equal(original.SupportedDomains[0].SourceDomain, serializedDomain["Domain"]!.GetValue<string>());
        Assert.False(serializedDomain.ContainsKey("SourceDomain"));
        Assert.Equal(original.SupportedDomains[0].EffectiveTitleCount, serializedDomain["EffectiveTitles"]!.GetValue<double>());
        Assert.False(serializedDomain.ContainsKey("EffectiveTitleCount"));
        var clone = JsonSerializer.Deserialize<EnsembleAdmissionEvaluator.ServingCalibration>(JsonSerializer.Serialize(original))!;
        Assert.NotSame(original.SupportedDomains, clone.SupportedDomains);
        Assert.Equal(original, clone);
        Assert.True(original == clone);
        Assert.Equal(original.GetHashCode(), clone.GetHashCode());
        var reversed = original with { SupportedDomains = original.SupportedDomains.Reverse().ToArray() };
        Assert.Equal(original, reversed);
        Assert.Equal(original.GetHashCode(), reversed.GetHashCode());
        var sourceArray = original.SupportedDomains.ToArray();
        var detached = original with { SupportedDomains = sourceArray };
        sourceArray[0] = sourceArray[0] with { CandidateLoss = .03 };
        Assert.Equal(original, detached);
        Assert.NotEqual(original, original with { SupportedDomains = sourceArray });
    }

    [Fact]
    public void ServingCalibrationEqualityIncludesEveryScalarAndSourceField()
    {
        var original = RefreshCalibration();
        EnsembleAdmissionEvaluator.ServingCalibration[] changed =
        [
            original with { Titles = 41 }, original with { MixtureLoss = .03 }, original with { LearnedLoss = .02 },
            original with { NeuralLoss = .01 }, original with { HeuristicLoss = .11 }, original with { IncumbentLoss = .09 },
            original with { MixtureLoss = Math.BitIncrement(original.MixtureLoss) }, original with { LearnedLoss = Math.BitIncrement(original.LearnedLoss) },
            original with { NeuralLoss = double.Epsilon }, original with { HeuristicLoss = Math.BitIncrement(original.HeuristicLoss) },
            original with { IncumbentLoss = Math.BitIncrement(original.IncumbentLoss!.Value) },
            original with { RankingSafe = false }, original with { UnknownOriginTitles = 1 }, original with { RankingPolicyVersion = 0 },
            original with { SupportedDomains = original.SupportedDomains.Select(row => row with { CandidateLoss = .03 }).ToArray() },
            original with { SupportedDomains = original.SupportedDomains.Select(row => row with { RankingEligible = false }).ToArray() }
        ];
        Assert.All(changed, value => Assert.NotEqual(original, value));
        Assert.NotEqual(original with { NeuralLoss = 0 }, original with { NeuralLoss = double.Epsilon });
    }

    [Fact]
    public void FixedRefreshProofSurvivesJsonRoundTripButNotChangedSourceLoss()
    {
        var original = RefreshDecision(RefreshCalibration());
        var restored = JsonSerializer.Deserialize<AdmissionDecision>(JsonSerializer.Serialize(original))!;
        Assert.True(restored.ProvisionalServing!.Valid());
        Assert.True(RefreshProof(restored));
        Assert.Equal(restored.ProvisionalServing.SelectedCalibration, restored.ProvisionalServing.FrozenIncumbentCalibration);
        var changed = restored.ProvisionalServing.SelectedCalibration with
        {
            SupportedDomains = restored.ProvisionalServing.SelectedCalibration.SupportedDomains.Select(row => row with { CandidateLoss = .03 }).ToArray()
        };
        Assert.False(RefreshProof(restored with { ProvisionalServing = restored.ProvisionalServing with { SelectedCalibration = changed } }));
    }

    [Fact]
    public void InvalidSourceTraceShapesCannotSatisfyFixedRefreshSafety()
    {
        var valid = RefreshCalibration();
        var row = valid.SupportedDomains[0];
        IReadOnlyList<EnsembleAdmissionEvaluator.DomainCalibration>[] invalidRows =
        [
            null!, [null!], [row, row], [row with { SourceDomain = "Unknown" }], [row with { Titles = 5 }],
            [row with { EffectiveTitleCount = double.NaN }], [row with { EffectiveTitleCount = 21 }],
            [row with { CandidateLoss = -.01 }], [row with { CandidateLoss = double.PositiveInfinity }],
            [row with { HeuristicLoss = 1.1 }], [row with { IncumbentLoss = double.NaN }], [row with { IncumbentLoss = null }],
            [row with { Titles = 6, EffectiveTitleCount = 6, RankingEligible = true }]
        ];
        foreach (var invalid in invalidRows.Select(rows => valid with { SupportedDomains = rows }))
        {
            Assert.False(invalid.HasValidDomainEvidence());
            Assert.False(invalid.RankingSafe);
            Assert.False(RefreshProof(RefreshDecision(invalid)));
        }

        var nullJson = JsonSerializer.Serialize(valid).Replace("\"SupportedDomains\":" + JsonSerializer.Serialize(valid.SupportedDomains), "\"SupportedDomains\":null", StringComparison.Ordinal);
        var restoredNull = JsonSerializer.Deserialize<EnsembleAdmissionEvaluator.ServingCalibration>(nullJson)!;
        Assert.False(restoredNull.HasValidDomainEvidence());
        Assert.False(RefreshProof(RefreshDecision(restoredNull)));
        Assert.False((valid with { UnknownOriginTitles = 1 }).HasValidDomainEvidence());
        Assert.False((valid with { RankingPolicyVersion = 0 }).HasValidDomainEvidence());
        var contradicted = valid with { SupportedDomains = [row with { CandidateLoss = .2 }] };
        Assert.True(contradicted.HasValidDomainEvidence());
        Assert.False(contradicted.RankingSafe);
        Assert.False(RefreshProof(RefreshDecision(contradicted)));
    }

    private static EnsembleAdmissionEvaluator.ServingCalibration RefreshCalibration()
        => new(40, .02, .01, null)
        {
            HeuristicLoss = .1, IncumbentLoss = .08, RankingSafe = true, RankingPolicyVersion = RankingMetrics.PolicyVersion,
            SupportedDomains =
            [
                new("Library", 20, 20, .02, .1, .08) { RankingEligible = true },
                new("External", 20, 20, .02, .1, .08) { RankingEligible = true }
            ]
        };

    private static AdmissionDecision RefreshDecision(EnsembleAdmissionEvaluator.ServingCalibration measured)
    {
        var mixture = new AdmissionMixture(.5, 0);
        return new AdmissionDecision(false, "ProvisionalFixedMixtureRefresh", mixture, new AdmissionEvidence(0, 0, 0, 0), new AdmissionUtility(null, null, null, null, null))
        {
            ProvisionalServing = new ProvisionalServingAssessment("HomogeneousObservedOutcomes", default, mixture, measured, mixture, measured, measured)
            {
                FrozenIncumbentMixture = mixture, FrozenIncumbentCalibration = measured
            }
        };
    }

    private static bool RefreshProof(AdmissionDecision decision)
        => (bool)typeof(EnsembleScoringStrategy).GetMethod("ValidFixedMixtureRefreshProof", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [decision, "ProvisionalFixedMixtureRefresh"])!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NeuralGateTreatsTiedReferencesAsExpectedRankingsIndependentOfObservationIdentity(bool positiveIdsFirst)
    {
        var cal = Examples(40, 530);
        var test = Examples(40, 531);
        foreach (var rows in new[] { cal, test })
        {
            for (var index = 0; index < rows.Count; index++)
            {
                rows[index].Label = (index < 20) == positiveIdsFirst ? .85 : 0;
                rows[index].Features.CombinedCriticScore = rows[index].Label;
            }
        }

        var oracle = Scorer(features => features.CombinedCriticScore);
        var decision = Evaluate(cal, test, new AdmissionModels(Constant(.5), Constant(.425), oracle));
        Assert.True(decision.Accepted);
        Assert.True(decision.Candidate.Neural > 0);
        Assert.True(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(test, Constant(.5), oracle, Constant(.425), ReferenceTime) > 0);
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(test, Constant(.5), Constant(.425), Constant(.5), ReferenceTime));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(test, Constant(.5), Constant(.425), Scorer(features => .7 + .1 * features.CombinedCriticScore), ReferenceTime));
    }

    [Fact]
    public void ExplicitPinnedMixtureCheckpointDoesNotSilentlyUseItsMemberLoss()
    {
        var rows = Examples(40, 532);
        var member = Scorer(features => features.CombinedCriticScore);
        var pinnedMixture = Scorer(features => .8 * .5 + .2 * member.Score(features));
        var measured = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows, pinnedMixture, Constant(.5), ReferenceTime);
        Assert.Equal(.64 * (.35 * .35 + .5 * .5) / 2, measured.CandidateLoss, 12);
        Assert.True(measured.CandidateLoss > 0);
        Assert.Equal(0, EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows, member, Constant(.5), ReferenceTime).CandidateLoss);
        var serialized = JsonNode.Parse(JsonSerializer.Serialize(measured))!.AsObject();
        Assert.Equal(measured.CandidateLoss, serialized["Loss"]!.GetValue<double>());
        Assert.False(serialized.ContainsKey("CandidateLoss"));
        Assert.Equal(measured, JsonSerializer.Deserialize<EnsembleAdmissionEvaluator.CheckpointCalibration>(serialized.ToJsonString()));
    }

    [Fact]
    public void CheckpointLossIsMacroUserBalancedRatherThanPooledByUnequalExampleCounts()
    {
        var rows = Examples(200, 501).Concat(Examples(20, 502, user: 2)).ToArray();
        foreach (var row in rows) row.Features.IsSeries = row.UserId == Id(2);
        var result = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows, Scorer(features => features.IsSeries ? 1 : features.CombinedCriticScore), Constant(.425), ReferenceTime);
        Assert.Equal(.255625, result.CandidateLoss, 12);
        Assert.Equal(.180625, result.BaselineLoss, 12);
        Assert.True(result.RankingEligible);
        Assert.True(result.RankingSafe);
        Assert.True(result.CandidateLoss > result.BaselineLoss);
        var pooledLoss = rows.Average(row => Math.Pow((row.Features.IsSeries ? 1 : row.Label) - row.Label, 2));
        Assert.True(pooledLoss < result.BaselineLoss);
    }

    [Fact]
    public void CheckpointUsesCapturedTemporalWeightsAndContextualScoresExactlyOnce()
    {
        var rows = Examples(2, 503);
        rows[1].GeneratedAtUtc = ReferenceTime.AddDays(-90);
        rows[1].SampleWeight = .5;
        var candidateCalls = 0;
        var baselineCalls = 0;
        var result = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows,
            Scorer(_ => { candidateCalls++; return .85; }), Scorer(_ => { baselineCalls++; return .425; }), ReferenceTime);
        Assert.Equal(.7225 / 5, result.CandidateLoss, 12);
        Assert.Equal(.180625, result.BaselineLoss, 12);
        Assert.Equal(2, candidateCalls);
        Assert.Equal(2, baselineCalls);

        var rawWinner = Constant(.85);
        var rawLoser = Constant(.425);
        Assert.True(EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows, rawWinner, rawLoser, ReferenceTime).CandidateLoss < result.BaselineLoss);
        var contextualWinner = Constant(.85 * .1);
        var contextualLoser = Constant(.425 * .8);
        var contextual = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows, contextualWinner, contextualLoser, ReferenceTime);
        Assert.True(contextual.CandidateLoss > contextual.BaselineLoss);
    }

    [Fact]
    public void CheckpointRequiresNonRegressionAgainstInitialMixedUserRankingNotOnlyLowerLoss()
    {
        var rows = Examples(40, 504);
        var initial = Scorer(features => .6 + .1 * features.CombinedCriticScore);
        var regressed = Scorer(features => .5 - .01 * features.CombinedCriticScore);
        var result = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows, regressed, initial, ReferenceTime);
        Assert.True(result.CandidateLoss < result.BaselineLoss);
        Assert.True(result.RankingEligible);
        Assert.False(result.RankingSafe);
    }

    [Fact]
    public void CheckpointHomogeneousOrInvalidEvidenceDoesNotInventRankingProof()
    {
        var rows = Examples(20, 505);
        foreach (var row in rows) row.Label = .85;
        var homogeneous = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows, Constant(.85), Constant(.5), ReferenceTime);
        Assert.Equal(0, homogeneous.CandidateLoss);
        Assert.False(homogeneous.RankingEligible);
        Assert.True(homogeneous.RankingSafe);
        foreach (var invalid in new[] { double.NaN, double.PositiveInfinity, -.1, 1.1 })
        {
            var result = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows, Constant(invalid), Constant(.5), ReferenceTime);
            Assert.Equal(double.PositiveInfinity, result.CandidateLoss);
            Assert.False(result.RankingSafe);
        }

        var empty = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration([], Constant(.5), Constant(.5), ReferenceTime);
        Assert.Equal(double.PositiveInfinity, empty.CandidateLoss);
        Assert.False(empty.RankingEligible);
        var contrasts = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(rows.Select(Contrast).ToArray(), Constant(.5), Constant(.5), ReferenceTime);
        Assert.Equal(double.PositiveInfinity, contrasts.CandidateLoss);
    }

    [Fact]
    public void CalibrationLibraryImprovementCannotHideSupportedExternalCalibrationHarm()
    {
        var cal = DomainRows(511);
        var test = DomainRows(512);
        var models = DomainModels();
        var decision = Evaluate(cal, test, models);
        Assert.False(decision.Accepted);
        Assert.Equal("CalibrationDomainRegression", decision.Reason);
        var serving = EnsembleAdmissionEvaluator.EvaluateServingCalibration(cal, models, decision.Candidate, ReferenceTime)!;
        Assert.False(serving.RankingSafe);
        Assert.True(serving.MixtureLoss < serving.HeuristicLoss);
        var external = Assert.Single(serving.SupportedDomains, domain => domain.SourceDomain == "External");
        Assert.True(external.CandidateLoss > external.HeuristicLoss);
        Assert.Equal(40, external.Titles);
        Assert.Equal(0, serving.UnknownOriginTitles);
        Assert.Equal(3, serving.RankingPolicyVersion);
    }

    [Fact]
    public void AcceptanceExternalHarmCannotRetuneCalibrationOrHideBehindAggregateConfidence()
    {
        var cal = DomainRows(513);
        var test = DomainRows(514);
        foreach (var row in cal.Concat(test)) row.Features.RecencyScore = 1;
        var models = new AdmissionModels(DomainModels().Heuristic,
            Scorer(features => features.IsSeries && features.RecencyScore < .5 ? .15 + .6 * features.CombinedCriticScore : features.CombinedCriticScore));
        var good = Evaluate(cal, test, models);
        Assert.True(good.Accepted);
        foreach (var row in test) row.Features.RecencyScore = 0;
        var bad = Evaluate(cal, test, models);
        Assert.Equal(good.Candidate, bad.Candidate);
        Assert.False(bad.Accepted);
        Assert.True(bad.Utility.LowerHeuristicImprovement > 0);
        Assert.Equal(1, bad.Utility.CandidateNdcg);
    }

    [Theory]
    [InlineData(PredictionOrigin.SeerrPersonal)]
    [InlineData(PredictionOrigin.TraktPersonal)]
    [InlineData(PredictionOrigin.TraktTrending)]
    [InlineData(PredictionOrigin.SimklPersonal)]
    [InlineData(PredictionOrigin.SimklTrending)]
    [InlineData(PredictionOrigin.Unknown)]
    public void CoarseExternalGuardDoesNotNeedHistoricalFineRetrievalOrigin(PredictionOrigin externalOrigin)
    {
        var cal = DomainRows(515, externalOrigin: externalOrigin);
        var test = DomainRows(516, externalOrigin: externalOrigin);
        Assert.False(Evaluate(cal, test, DomainModels()).Accepted);
        var serving = EnsembleAdmissionEvaluator.EvaluateServingCalibration(cal, DomainModels(), new AdmissionMixture(.5, 0), ReferenceTime)!;
        Assert.Contains(serving.SupportedDomains, domain => domain.SourceDomain == "External");
    }

    [Fact]
    public void LegacyUnknownOriginsRetainAggregateEvaluationWithoutClaimingLibrarySupport()
    {
        var rows = Examples(80, 517);
        var models = new AdmissionModels(Constant(.5), Scorer(features => features.CombinedCriticScore));
        Assert.True(Evaluate(rows, Examples(80, 518), models).Accepted);
        var serving = EnsembleAdmissionEvaluator.EvaluateServingCalibration(rows, models, new AdmissionMixture(.5, 0), ReferenceTime)!;
        Assert.Empty(serving.SupportedDomains);
        Assert.Equal(rows.Count, serving.UnknownOriginTitles);
    }

    [Theory]
    [InlineData(5, false, false)]
    [InlineData(6, true, false)]
    [InlineData(19, true, false)]
    [InlineData(20, true, true)]
    public void SourceLossSupportIsSeparateFromMixedUserRankingProof(int count, bool lossSupported, bool rankingSupported)
    {
        var rows = DomainRows(519, externalCount: count);
        var serving = EnsembleAdmissionEvaluator.EvaluateServingCalibration(rows, DomainModels(), new AdmissionMixture(.5, 0), ReferenceTime)!;
        var external = serving.SupportedDomains.SingleOrDefault(domain => domain.SourceDomain == "External");
        Assert.Equal(lossSupported, external is not null);
        Assert.Equal(rankingSupported, external?.RankingEligible == true);
        Assert.Equal(!lossSupported, serving.RankingSafe);
    }

    [Fact]
    public void ReplayedOrUnequallyWeightedExternalTitlesDoNotManufactureSourceSupport()
    {
        var rows = DomainRows(521, externalCount: 20);
        var external = rows.Where(row => row.Features.IsSeries).ToArray();
        foreach (var row in external.Skip(2)) row.SampleWeight = .01;
        var replayed = rows.Concat(Enumerable.Repeat(external, 10).SelectMany(copy => copy)).ToArray();
        var serving = EnsembleAdmissionEvaluator.EvaluateServingCalibration(replayed, DomainModels(), new AdmissionMixture(.5, 0), ReferenceTime)!;
        Assert.Equal(rows.Length, serving.Titles);
        Assert.DoesNotContain(serving.SupportedDomains, domain => domain.SourceDomain == "External");
        Assert.True(serving.RankingSafe);
    }

    [Fact]
    public void HomogeneousExternalSourceDoesNotFabricateDiscriminationSupport()
    {
        var rows = DomainRows(520);
        foreach (var row in rows.Where(row => row.Features.IsSeries))
        {
            row.Label = .85;
            row.Features.CombinedCriticScore = .85;
        }
        var serving = EnsembleAdmissionEvaluator.EvaluateServingCalibration(rows, DomainModels(), new AdmissionMixture(.5, 0), ReferenceTime)!;
        var external = Assert.Single(serving.SupportedDomains, domain => domain.SourceDomain == "External");
        Assert.False(external.RankingEligible);
        Assert.True(external.CandidateLoss > external.HeuristicLoss);
        Assert.False(serving.RankingSafe);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void PositiveOnlyExternalCalibrationLossCannotBeHiddenByMixedLibraryUsers(int externalUser)
    {
        var cal = PositiveSourceRows(550, externalUser);
        var test = PositiveSourceRows(551, externalUser);
        var decision = Evaluate(cal, test, DomainModels());
        Assert.False(decision.Accepted);
        Assert.Equal("CalibrationDomainRegression", decision.Reason);
        var external = cal.Where(row => row.Features.IsSeries).ToArray();
        var checkpoint = EnsembleAdmissionEvaluator.EvaluateCheckpointCalibration(external, Constant(.1), Constant(.85), ReferenceTime);
        Assert.False(checkpoint.RankingEligible);
        Assert.False(checkpoint.RankingSafe);
        Assert.True(checkpoint.CandidateLoss > checkpoint.BaselineLoss);
        var noRanking = Evaluate(external, test.Where(row => row.Features.IsSeries).ToArray(), DomainModels());
        Assert.False(noRanking.Accepted);
        Assert.Null(noRanking.Utility.CandidateNdcg);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void PositiveOnlyExternalAcceptanceLossUsesReservedSourceIdsEvenForExcludedUsers(int externalUser)
    {
        var cal = PositiveSourceRows(552, externalUser);
        var test = PositiveSourceRows(553, externalUser);
        foreach (var row in cal.Concat(test)) row.Features.RecencyScore = 1;
        var reserved = new HashSet<Guid>();
        var model = Scorer(features =>
        {
            if (features.RecencyScore < .5)
            {
                if (features.IsSeries && externalUser == 2) Assert.NotEmpty(reserved);
                return features.IsSeries ? .15 + .6 * features.CombinedCriticScore : features.CombinedCriticScore;
            }

            return features.CombinedCriticScore;
        });
        var models = new AdmissionModels(DomainModels().Heuristic, model);
        var good = Evaluate(cal, test, models);
        Assert.True(good.Accepted);
        foreach (var row in test) row.Features.RecencyScore = 0;
        var bad = EnsembleAdmissionEvaluator.Evaluate(cal, test, models, ReferenceTime, .75, 0,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.False(bad.Accepted);
        Assert.True(bad.Utility.LowerHeuristicImprovement > 0);
        Assert.Equal(good.Candidate, bad.Candidate);
        Assert.Equal(test.Select(row => row.ObservationId).Order(), reserved.Order());
        Assert.Equal(reserved.Order(), bad.ExaminedObservationIds.Order());
        Assert.All(test.Where(row => row.Features.IsSeries), row => Assert.Contains(row.ObservationId, reserved));
    }

    [Fact]
    public void SourceLossReservationFailureStopsExtraSourceScoringAndLeavesNoExaminedReceipt()
    {
        var cal = PositiveSourceRows(554, 2);
        var test = PositiveSourceRows(555, 2);
        foreach (var row in test) row.Features.RecencyScore = 1;
        var predictor = Scorer(features =>
        {
            if (features.IsSeries) Assert.Equal(0, features.RecencyScore);
            return features.CombinedCriticScore;
        });
        var requested = new HashSet<Guid>();
        var decision = EnsembleAdmissionEvaluator.Evaluate(cal, test, new AdmissionModels(DomainModels().Heuristic, predictor), ReferenceTime, .75, 0,
            ids => { requested.UnionWith(ids); return "AcceptanceLedgerUnavailable"; });
        Assert.False(decision.Accepted);
        Assert.Equal("AcceptanceLedgerUnavailable", decision.Reason);
        Assert.Null(decision.Utility.CandidateLoss);
        Assert.Empty(decision.ExaminedObservationIds);
        Assert.Equal(test.Select(row => row.ObservationId).Order(), requested.Order());
    }

    [Fact]
    public void AcceptanceOnlyExternalRankingSurvivesUnsupportedWholeDomainLossWithoutChangingCalibration()
    {
        var calibration = Examples(80, 560, origin: PredictionOrigin.Library);
        var matching = Examples(80, 561, origin: PredictionOrigin.Library);
        var external = Examples(20, 562, user: 2, origin: PredictionOrigin.SeerrPersonal);
        var singleton = Examples(1, 563, user: 3, origin: PredictionOrigin.SeerrPersonal);
        foreach (var row in external.Concat(singleton)) row.Features.IsExternalCandidate = true;
        var acceptance = matching.Concat(external).Concat(singleton).ToArray();
        var heuristic = Scorer(features => features.IsExternalCandidate ? .6 + .1 * features.CombinedCriticScore : .5);
        var learned = Scorer(features =>
        {
            if (!features.IsExternalCandidate)
            {
                return features.CombinedCriticScore;
            }

            return features.RecencyScore < .5 ? .5 - .5 * features.CombinedCriticScore : .85 + .1 * features.CombinedCriticScore;
        });
        var models = new AdmissionModels(heuristic, learned);
        var good = Evaluate(calibration, matching, models);
        Assert.True(good.Accepted);
        var labels = external.Select(row => row.Label).ToArray();
        var candidateScores = external.Select(row => good.Candidate.Score(new AdmissionScores(heuristic.Score(row.Features), learned.Score(row.Features), 0, 0))).ToArray();
        Assert.True(RankingMetrics.ComputeNdcgAtK(candidateScores, labels) < RankingMetrics.ComputeNdcgAtK(external.Select(row => heuristic.Score(row.Features)).ToArray(), labels));
        var domain = EnsembleAdmissionEvaluator.EvaluateServingCalibration(acceptance, models, good.Candidate, ReferenceTime)!;
        Assert.DoesNotContain(domain.SupportedDomains, row => row.SourceDomain == "External");
        var externalRows = external.Concat(singleton).ToArray();
        var totals = externalRows.GroupBy(row => row.UserId).ToDictionary(group => group.Key, group => group.Sum(row => row.ComputeEffectiveWeight(ReferenceTime)));
        var weights = externalRows.Select(row => row.ComputeEffectiveWeight(ReferenceTime) / totals[row.UserId] / totals.Count).ToArray();
        var effective = Math.Pow(weights.Sum(), 2) / weights.Sum(weight => weight * weight);
        Assert.Equal(80.0 / 21, effective, 12);
        Assert.True(effective < EnsembleAdmissionEvaluator.MinimumEffectiveSourceLossTitles);
        var reserved = new HashSet<Guid>();
        var bad = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, models, ReferenceTime, .75, 0,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.False(bad.Accepted);
        Assert.Equal("RejectedIndependentUtility", bad.Reason);
        Assert.Equal(good.Candidate, bad.Candidate);
        Assert.True(bad.Utility.LowerHeuristicImprovement > 0);
        Assert.Equal(matching.Count, bad.Evidence.AcceptanceTitles);
        var expected = matching.Concat(external).Select(row => row.ObservationId).Order().ToArray();
        Assert.Equal(expected, reserved.Order());
        Assert.Equal(expected, bad.ExaminedObservationIds.Order());
        Assert.All(singleton, row => Assert.DoesNotContain(row.ObservationId, reserved));
        var selected = EnsembleAdmissionEvaluator.SelectOrdinaryAcceptanceEvidence(calibration, acceptance, ReferenceTime);
        Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), selected.Select(row => row.ObservationId).Order());
        Assert.False(EnsembleAdmissionEvaluator.EvaluateDomainSafety(external.Concat(singleton).ToArray(), models, good.Candidate, ReferenceTime));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedVersion(selected, heuristic, learned, Constant(.5), ReferenceTime));
        foreach (var row in external.Concat(singleton)) row.Features.RecencyScore = 1;
        var safe = Evaluate(calibration, acceptance, models);
        Assert.True(safe.Accepted);
        Assert.Equal(good.Candidate, safe.Candidate);
        Assert.False(EnsembleAdmissionEvaluator.EvaluateDomainSafety(external.ToArray(), models, safe.Candidate, ReferenceTime));
        Assert.True(EnsembleAdmissionEvaluator.EvaluateDomainSafety(external.Concat(singleton).ToArray(), models, safe.Candidate, ReferenceTime));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReservationIncludesRankingOnlyExternalSupportBeforeAnyAcceptancePredictor(bool refuse)
    {
        var calibration = Examples(80, 720, origin: PredictionOrigin.Library);
        var matching = Examples(80, 721, origin: PredictionOrigin.Library);
        var external = Examples(20, 722, user: 2, origin: PredictionOrigin.SeerrPersonal);
        var unsupported = Examples(1, 723, user: 3, origin: PredictionOrigin.SeerrPersonal);
        var acceptance = matching.Concat(external).Concat(unsupported).ToArray();
        foreach (var row in external.Concat(unsupported)) row.Features.IsExternalCandidate = true;
        foreach (var row in acceptance) row.Features.IsSeries = true;
        var expected = matching.Concat(external).Select(row => row.ObservationId).Order().ToArray();
        var reserved = new HashSet<Guid>();
        var calls = 0;
        IScoringStrategy Watch(Func<CandidateFeatures, double> score) => Scorer(features =>
        {
            if (features.IsSeries)
            {
                calls++;
                Assert.Equal(expected, reserved.Order());
            }

            return score(features);
        });
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance,
            new AdmissionModels(Watch(_ => .5), Watch(features => features.CombinedCriticScore)), ReferenceTime, .75, 0,
            ids => { reserved.UnionWith(ids); return refuse ? "AcceptanceLedgerUnavailable" : null; });
        Assert.Equal(expected, reserved.Order());
        Assert.DoesNotContain(unsupported[0].ObservationId, reserved);
        if (refuse)
        {
            Assert.False(decision.Accepted);
            Assert.Equal(0, calls);
            Assert.Empty(decision.ExaminedObservationIds);
        }
        else
        {
            Assert.True(decision.Accepted);
            Assert.True(calls > 0);
            Assert.Equal(expected, decision.ExaminedObservationIds.Order());
        }
    }

    [Fact]
    public void HistoricalFixedVersionSafetyRetainsAndReservesPositiveOnlyExternalUsers()
    {
        var rows = PositiveSourceRows(556, 2);
        var baseline = DomainModels().Heuristic;
        var candidate = DomainModels().Learned;
        var reserved = new HashSet<Guid>();
        var selected = EnsembleAdmissionEvaluator.SelectOrdinaryAcceptanceEvidence(Examples(320, 557), rows, ReferenceTime);
        Assert.Equal(rows.Select(row => row.ObservationId).Order(), selected.Select(row => row.ObservationId).Order());
        var assessment = EnsembleAdmissionEvaluator.EvaluateFixedVersion(selected, baseline, candidate, Constant(.5), ReferenceTime,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.Null(assessment);
        Assert.Equal(rows.Select(row => row.ObservationId).Order(), reserved.Order());
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(rows, baseline, candidate, baseline, ReferenceTime));
    }

    private static TrainingExample[] PositiveSourceRows(int seed, int externalUser)
    {
        var external = Examples(6, seed + 100, user: externalUser, origin: PredictionOrigin.SeerrPersonal);
        foreach (var row in external)
        {
            row.Label = .85;
            row.Features.CombinedCriticScore = .85;
            row.Features.IsSeries = true;
            row.Features.IsExternalCandidate = true;
        }

        return Examples(320, seed, origin: PredictionOrigin.Library).Concat(external).ToArray();
    }

    private static TrainingExample[] DomainRows(int seed, int externalCount = 40, PredictionOrigin externalOrigin = PredictionOrigin.SeerrPersonal)
    {
        var library = Examples(320, seed, origin: PredictionOrigin.Library);
        var external = Examples(externalCount, seed + 100, origin: externalOrigin);
        foreach (var row in external)
        {
            row.Features.IsSeries = true;
            row.Features.IsExternalCandidate = true;
        }

        return library.Concat(external).ToArray();
    }

    private static AdmissionModels DomainModels()
        => new(Scorer(features => features.IsSeries ? .02 + .95 * features.CombinedCriticScore : .5),
            Scorer(features => features.IsSeries ? .15 + .6 * features.CombinedCriticScore : features.CombinedCriticScore));

    [Fact]
    public void OutcomeIndependentRotationReachesMixedEvidenceAfterAHomogeneousBoundedPrefix()
    {
        var rows = Examples(5000, 991).OrderBy(row => row.ObservationId).ToArray();
        for (var i = 0; i < rows.Length; i++) rows[i].Label = i < 4096 || i % 2 == 0 ? .85 : 0;
        var first = EnsembleAdmissionEvaluator.SelectEvaluationBlock(rows, 0, out var cursor);
        Assert.Equal(4096, first.Length);
        Assert.False(EnsembleAdmissionEvaluator.HasIndependentAcceptanceSupport(first, ReferenceTime));
        Assert.True(cursor > 0);
        var later = EnsembleAdmissionEvaluator.SelectEvaluationBlock(rows, cursor, out _);
        Assert.True(EnsembleAdmissionEvaluator.HasIndependentAcceptanceSupport(later, ReferenceTime));
        Assert.Equal(later.Length, later.Select(row => row.ObservationId).Distinct().Count());
        var ids = later.Select(row => row.ObservationId).ToArray();
        foreach (var row in rows) row.Label = .85 - row.Label;
        Assert.Equal(ids, EnsembleAdmissionEvaluator.SelectEvaluationBlock(rows.Reverse(), cursor, out _).Select(row => row.ObservationId));
    }

    [Fact]
    public void RotationDoesNotChangeSmallCompleteBlocksOrDependOnTheGlobalTitleQuotaPerUser()
    {
        var small = Examples(80, 992);
        Assert.Equal(small.Count, EnsembleAdmissionEvaluator.SelectEvaluationBlock(small, 0, out var cursor).Length);
        Assert.Equal(0, cursor);
        var many = Enumerable.Range(1, 64).SelectMany(user => Examples(200, 993 + user, user)).ToArray();
        var first = EnsembleAdmissionEvaluator.SelectEvaluationBlock(many, 0, out cursor);
        var second = EnsembleAdmissionEvaluator.SelectEvaluationBlock(many, cursor, out _);
        Assert.Equal(4096, first.Length);
        Assert.Equal(64, first.GroupBy(row => row.UserId).Count());
        Assert.Empty(first.Select(row => row.ObservationId).Intersect(second.Select(row => row.ObservationId)));
    }

    [Fact]
    public void UsefulNeuralIsAdmittedEvenWhenTheLearnedComponentIsOnlyAConstant()
    {
        var decision = Evaluate(Examples(80, 11), Examples(80, 12), new AdmissionModels(
            Constant(.5), Constant(.425), Scorer(features => features.CombinedCriticScore)));
        Assert.True(decision.Accepted);
        Assert.True(decision.Candidate.Neural > 0);
        Assert.InRange(decision.Candidate.Neural, 0, .3);
        Assert.True(decision.Utility.LowerNeuralImprovement > 0);
        Assert.Equal(1, decision.Utility.CandidateNdcg);
    }

    [Fact]
    public void PerfectLinearRankingDoesNotBuyUnnecessaryNeuralParticipation()
    {
        var decision = Evaluate(Examples(80, 21), Examples(80, 22), new AdmissionModels(
            Constant(.5), Scorer(features => features.CombinedCriticScore), Scorer(features => features.CombinedCriticScore)));
        Assert.True(decision.Accepted);
        Assert.True(decision.Candidate.Learned > 0);
        Assert.Equal(0, decision.Candidate.Neural);
        Assert.Equal(1, decision.Utility.CandidateNdcg);
    }

    [Fact]
    public void AcceptanceFailureCannotRetuneTheCandidateOrSelectANewFallback()
    {
        var cal = Examples(80, 31);
        var valid = Examples(80, 32);
        var bad = Examples(80, 33);
        foreach (var example in bad) example.Features.CombinedCriticScore = .85 - example.Label;
        var models = new AdmissionModels(Constant(.5), Constant(.425), Scorer(features => features.CombinedCriticScore));
        var accepted = Evaluate(cal, valid, models);
        var rejected = Evaluate(cal, bad, models);
        Assert.True(accepted.Accepted);
        Assert.False(rejected.Accepted);
        Assert.Equal(accepted.Candidate, rejected.Candidate);
        Assert.True(rejected.Candidate.Neural > 0);
        Assert.True(rejected.Utility.LowerNeuralImprovement < 0);
    }

    [Fact]
    public void ChangingOnlyAcceptanceUserOutcomesCannotChangeCalibrationCoefficients()
    {
        var cal = Examples(80, 131).Concat(Examples(80, 132, user: 2)).ToArray();
        var test = Examples(80, 133).Concat(Examples(80, 134, user: 2)).ToArray();
        foreach (var row in cal.Concat(test)) row.Features.IsSeries = row.UserId == Id(2);
        var models = new AdmissionModels(Constant(.5), Scorer(features => features.IsSeries ? .425 : features.CombinedCriticScore));
        var mixed = Evaluate(cal, test, models);
        foreach (var row in test.Where(row => row.UserId == Id(2))) row.Label = .85;
        var homogeneousUser = Evaluate(cal, test, models);
        Assert.Equal(mixed.Candidate, homogeneousUser.Candidate);
        Assert.Equal(mixed.Evidence.CalibrationTitles, homogeneousUser.Evidence.CalibrationTitles);
        foreach (var row in test) row.Label = .85;
        var unavailable = Evaluate(cal, test, models);
        Assert.False(unavailable.Accepted);
        Assert.Equal(mixed.Candidate, unavailable.Candidate);
        Assert.Null(unavailable.Utility.CandidateLoss);
    }

    [Fact]
    public void CandidateThatBeatsHeuristicCannotReplaceABetterIncumbent()
    {
        var oracle = Scorer(features => features.CombinedCriticScore);
        var decision = Evaluate(Examples(80, 41), Examples(80, 42), new AdmissionModels(Constant(.5), oracle, Incumbent: oracle));
        Assert.False(decision.Accepted);
        Assert.True(decision.Utility.LowerHeuristicImprovement > 0);
        Assert.True(decision.Utility.LowerIncumbentImprovement < 0);
    }

    [Theory]
    [InlineData(19, false)]
    [InlineData(20, true)]
    [InlineData(40, true)]
    public void EffectiveTitleSupportHasAnExplicitBoundary(int count, bool expected)
    {
        var decision = Evaluate(Examples(count, 51), Examples(count, 52), new AdmissionModels(Constant(.5), Scorer(features => features.CombinedCriticScore)));
        Assert.Equal(expected, decision.Accepted);
    }

    [Fact]
    public void ReplayedTitlesAndLowWeightDoNotInflateSupport()
    {
        var cal = Examples(4, 61);
        var test = Examples(4, 62);
        var models = new AdmissionModels(Constant(.5), Scorer(features => features.CombinedCriticScore));
        var repeated = Evaluate(Enumerable.Repeat(cal, 20).SelectMany(rows => rows).ToArray(), Enumerable.Repeat(test, 20).SelectMany(rows => rows).ToArray(), models);
        Assert.False(repeated.Accepted);
        Assert.Equal(4, repeated.Evidence.CalibrationTitles);
        var calWeighted = Examples(80, 63);
        var testWeighted = Examples(80, 64);
        for (var i = 2; i < 80; i++)
        {
            calWeighted[i].SampleWeight = .01;
            testWeighted[i].SampleWeight = .01;
        }

        Assert.False(Evaluate(calWeighted, testWeighted, models).Accepted);
    }

    [Fact]
    public void WatchingPlusARequestIsNotNegativeEvidenceAndDoesNotRunTheModels()
    {
        var cal = Examples(80, 71);
        var test = Examples(80, 72);
        foreach (var example in cal.Concat(test)) example.Label = .85;
        test[0].Label = .75;
        var calls = 0;
        var model = Scorer(_ => { calls++; return .5; });
        var decision = Evaluate(cal, test, new AdmissionModels(model, model, model));
        Assert.False(decision.Accepted);
        Assert.Equal("HomogeneousObservedOutcomes", decision.Reason);
        Assert.Null(decision.Utility.CandidateLoss);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void UnseenContrastsNeverBecomeObservedAcceptanceEvidence()
    {
        var cal = Examples(80, 81).Select(row => Contrast(row)).ToArray();
        var test = Examples(80, 82).Select(row => Contrast(row)).ToArray();
        var decision = Evaluate(cal, test, new AdmissionModels(Constant(.5), Scorer(features => features.CombinedCriticScore)));
        Assert.False(decision.Accepted);
        Assert.Equal(0, decision.Evidence.CalibrationTitles);
        Assert.Equal(0, decision.Evidence.AcceptanceTitles);
    }

    [Fact]
    public void CalibrationAndAcceptanceMustNotContainTheSameTitle()
    {
        var rows = Examples(80, 91);
        var decision = Evaluate(rows, rows, new AdmissionModels(Constant(.5), Scorer(features => features.CombinedCriticScore)));
        Assert.False(decision.Accepted);
        Assert.Equal("OverlappingEvidence", decision.Reason);
    }

    [Fact]
    public void AnAverageGainDoesNotHideRegressionForAMinorityTaste()
    {
        var cal = Examples(320, 101).Concat(Examples(40, 102, user: 2)).ToArray();
        var test = Examples(320, 103).Concat(Examples(40, 104, user: 2)).ToArray();
        var model = Scorer(features => features.IsSeries ? .85 - features.CombinedCriticScore : features.CombinedCriticScore);
        foreach (var row in cal.Concat(test)) row.Features.IsSeries = row.UserId == Id(2);
        var decision = Evaluate(cal, test, new AdmissionModels(Constant(.5), model));
        Assert.False(decision.Accepted);
    }

    [Fact]
    public void NonfinitePredictionsFailClosedWithoutInventingZeroLoss()
    {
        var decision = Evaluate(Examples(80, 111), Examples(80, 112), new AdmissionModels(Constant(.5), Constant(double.NaN)));
        Assert.False(decision.Accepted);
        Assert.Equal("InvalidPrediction", decision.Reason);
        Assert.Null(decision.Utility.CandidateLoss);
    }

    [Fact]
    public void HistoricalRestorationUsesAFixedPredictorAndRequiresNewUtilityEvidence()
    {
        var rows = Examples(80, 121);
        var oracle = Scorer(features => features.CombinedCriticScore);
        var better = EnsembleAdmissionEvaluator.EvaluateFixedVersion(rows, Constant(.5), oracle, Constant(.7), ReferenceTime);
        Assert.NotNull(better);
        Assert.True(better.LowerHeuristicImprovement > 0);
        Assert.True(better.LowerIncumbentImprovement > 0);
        Assert.Equal(1, better.CandidateNdcg);
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedVersion(rows, oracle, Constant(.5), oracle, ReferenceTime));
    }

    [Fact]
    public void EvaluationBlocksAreBoundedUserBalancedAndNeverSelectedByLabels()
    {
        var rows = Examples(5000, 141).Concat(Examples(5000, 151, user: 2)).ToArray();
        var first = EnsembleAdmissionEvaluator.SelectEvaluationBlock(rows);
        Assert.Equal(EnsembleAdmissionEvaluator.MaximumEvaluationTitles, first.Length);
        Assert.Equal(first.Length / 2, first.Count(row => row.UserId == Id(1)));
        foreach (var row in rows) row.Label = .85 - row.Label;
        var second = EnsembleAdmissionEvaluator.SelectEvaluationBlock(rows.Reverse());
        Assert.Equal(first.Select(row => row.ObservationId), second.Select(row => row.ObservationId));
        Assert.Empty(EnsembleAdmissionEvaluator.SelectEvaluationBlock([]));
        Assert.Single(EnsembleAdmissionEvaluator.SelectEvaluationBlock(Enumerable.Repeat(rows[0], 20)));
    }

    [Theory]
    [InlineData(.85, true)]
    [InlineData(.6, true)]
    [InlineData(.1, false)]
    public void DeduplicationKeepsOriginalReplayChoicesWithoutOverridingFreshNegativeOutcomes(double latestLabel, bool retainsChoice)
    {
        var user = Guid.NewGuid();
        var original = new TrainingExample
        {
            Features = new CandidateFeatures { GenreSimilarity = .2 }, UserId = user, ObservationId = Guid.NewGuid(),
            HasStableObservationId = true, IsObserved = true, Label = .85, GeneratedAtUtc = ReferenceTime.AddDays(-3)
        };
        original.Choice = new RecommendationChoiceEvidence
        {
            ChosenObservationId = original.ObservationId, ChosenFeatures = original.Features.Copy(),
            RecommendedAtUtc = ReferenceTime.AddDays(-3), AvailableAtUtc = ReferenceTime.AddDays(-10), ChosenAtUtc = ReferenceTime.AddDays(-2),
            Alternatives = [new(Guid.NewGuid(), new CandidateFeatures { GenreSimilarity = .9 })]
        };
        var latest = original.Copy();
        latest.Choice = null;
        latest.GeneratedAtUtc = ReferenceTime.AddDays(-1);
        latest.Label = latestLabel;
        var selected = Assert.Single(EnsembleAdmissionEvaluator.SelectEvaluationBlock([latest, original], ReferenceTime));
        Assert.Equal(retainsChoice, selected.Choice is not null);
        Assert.Equal(retainsChoice ? original.GeneratedAtUtc : latest.GeneratedAtUtc, selected.GeneratedAtUtc);
        Assert.Equal(latestLabel, selected.Label);
        Assert.Equal(.85, original.Label);
        Assert.Equal(latestLabel, latest.Label);
        Assert.Null(latest.Choice);
        Assert.NotNull(original.Choice);
    }

    [Theory]
    [InlineData(.85, .6)]
    [InlineData(.85, .7)]
    [InlineData(1, .6)]
    [InlineData(1, .7)]
    public void EvaluationBlockKeepsDatedChoiceLabelAgainstNewerUnknownAgeOpinion(double originalLabel, double currentLabel)
    {
        var predictionAt = ReferenceTime.AddDays(-3);
        var outcomeAt = ReferenceTime.AddDays(-2);
        var original = new TrainingExample
        {
            Features = new CandidateFeatures { GenreSimilarity = .2 }, UserId = Guid.NewGuid(), ObservationId = Guid.NewGuid(),
            HasStableObservationId = true, Label = originalLabel, GeneratedAtUtc = ReferenceTime.AddDays(-3),
            PredictionAtUtc = predictionAt, OutcomeAtUtc = outcomeAt,
            CompletionProofVersion = 1, ChoiceProofVersion = 1, HasRecommendationUtilityProof = true
        };
        original.Choice = new RecommendationChoiceEvidence
        {
            ChosenObservationId = original.ObservationId, ChosenFeatures = original.Features.Copy(),
            RecommendedAtUtc = predictionAt, AvailableAtUtc = ReferenceTime.AddDays(-10), ChosenAtUtc = outcomeAt,
            Alternatives = [new(Guid.NewGuid(), new CandidateFeatures { GenreSimilarity = .9 })]
        };
        var current = new TrainingExample
        {
            Features = original.Features.Copy(), UserId = original.UserId, ObservationId = original.ObservationId,
            HasStableObservationId = true, Label = currentLabel, GeneratedAtUtc = ReferenceTime.AddDays(-1), HasUnknownOutcomeAge = true
        };
        var selected = Assert.Single(EnsembleAdmissionEvaluator.SelectEvaluationBlock([current, original], ReferenceTime));
        Assert.Equal(originalLabel, selected.Label);
        Assert.Equal(original.GeneratedAtUtc, selected.GeneratedAtUtc);
        Assert.Equal(original.PredictionAtUtc, selected.PredictionAtUtc);
        Assert.Equal(original.OutcomeAtUtc, selected.OutcomeAtUtc);
        Assert.Equal(1, selected.CompletionProofVersion);
        Assert.Equal(1, selected.ChoiceProofVersion);
        Assert.True(selected.HasRecommendationUtilityProof);
        Assert.False(selected.HasUnknownOutcomeAge);
        Assert.Equal(originalLabel, original.Label);
        Assert.Equal(currentLabel, current.Label);
        Assert.True(current.HasUnknownOutcomeAge);
        Assert.Null(current.OutcomeAtUtc);
        Assert.Null(current.Choice);
        Assert.InRange(current.ComputeTemporalWeight(ReferenceTime), .25, .5);
    }

    [Theory]
    [InlineData(.6, true)]
    [InlineData(.1, false)]
    public void UnknownAgeOpinionCannotHideSeparatelyEstablishedOutcomeSupersession(double datedLabel, bool retainsChoice)
    {
        var outcomeAt = ReferenceTime.AddDays(-2);
        var original = new TrainingExample
        {
            Features = new CandidateFeatures(), UserId = Guid.NewGuid(), ObservationId = Guid.NewGuid(),
            HasStableObservationId = true, Label = .85, GeneratedAtUtc = ReferenceTime.AddDays(-3), OutcomeAtUtc = outcomeAt
        };
        original.Choice = new RecommendationChoiceEvidence
        {
            ChosenObservationId = original.ObservationId, ChosenFeatures = original.Features.Copy(),
            RecommendedAtUtc = original.GeneratedAtUtc, AvailableAtUtc = ReferenceTime.AddDays(-10), ChosenAtUtc = outcomeAt,
            Alternatives = [new(Guid.NewGuid(), new CandidateFeatures())]
        };
        var dated = new TrainingExample
        {
            Features = original.Features.Copy(), UserId = original.UserId, ObservationId = original.ObservationId,
            HasStableObservationId = true, Label = datedLabel, GeneratedAtUtc = ReferenceTime.AddDays(-1),
            OutcomeAtUtc = ReferenceTime.AddDays(-1)
        };
        var unknown = new TrainingExample
        {
            Features = original.Features.Copy(), UserId = original.UserId, ObservationId = original.ObservationId,
            HasStableObservationId = true, Label = .7, GeneratedAtUtc = ReferenceTime, HasUnknownOutcomeAge = true
        };
        var selected = Assert.Single(EnsembleAdmissionEvaluator.SelectEvaluationBlock([unknown, original, dated], ReferenceTime));
        Assert.Equal(datedLabel, selected.Label);
        Assert.Equal(retainsChoice, selected.Choice is not null);
        Assert.False(selected.HasUnknownOutcomeAge);
        Assert.Equal(.85, original.Label);
        Assert.Equal(.7, unknown.Label);
    }

    [Fact]
    public void AnIneffectiveOldChoiceCannotHideAnEligibleCurrentObservation()
    {
        var original = new TrainingExample
        {
            Features = new CandidateFeatures { GenreSimilarity = .2 }, UserId = Guid.NewGuid(), ObservationId = Guid.NewGuid(),
            HasStableObservationId = true, Label = .85, SampleWeight = .5, GeneratedAtUtc = ReferenceTime.AddDays(-540)
        };
        original.Choice = new RecommendationChoiceEvidence
        {
            ChosenObservationId = original.ObservationId, ChosenFeatures = original.Features.Copy(),
            RecommendedAtUtc = original.GeneratedAtUtc, AvailableAtUtc = original.GeneratedAtUtc.AddDays(-1), ChosenAtUtc = original.GeneratedAtUtc.AddDays(1),
            Alternatives = [new(Guid.NewGuid(), new CandidateFeatures())]
        };
        var current = original.Copy();
        current.GeneratedAtUtc = ReferenceTime;
        current.Choice = null;
        current.Label = .6;
        var selected = Assert.Single(EnsembleAdmissionEvaluator.SelectEvaluationBlock([original, current], ReferenceTime));
        Assert.Same(current, selected);
        Assert.True(selected.ComputeEffectiveWeight(ReferenceTime) >= LearnedScoringStrategy.MinSampleWeight);
        Assert.Null(selected.Choice);
    }

    [Fact]
    public void HistoricalNeuralIncrementNeedsFreshLossAndRankingUtilityNotAnOldApproval()
    {
        var cal = Examples(80, 161);
        var test = Examples(80, 162);
        var h = Constant(.5);
        var oracle = Scorer(features => features.CombinedCriticScore);
        var reference = EnsembleAdmissionEvaluator.CalibrateNoNeuralReference(cal, h, [Constant(.425)], ReferenceTime, .75)!;
        Assert.True(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(cal, h, oracle, reference, ReferenceTime) > 0);
        Assert.True(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(test, h, oracle, reference, ReferenceTime) > 0);
        foreach (var row in test) row.Label = .85 - row.Label;
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(test, h, oracle, reference, ReferenceTime));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(cal, h, oracle, oracle, ReferenceTime));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(cal.Take(19).ToArray(), h, oracle, reference, ReferenceTime));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedNeuralIncrement(cal, h, Constant(double.NaN), reference, ReferenceTime));
    }

    [Fact]
    public void HistoricalNoNeuralReferenceChoosesTheBestPinnedVersionOnCalibrationOnly()
    {
        var cal = Examples(80, 171);
        var oracle = Scorer(features => features.CombinedCriticScore);
        var expected = EnsembleAdmissionEvaluator.CalibrateNoNeuralReference(cal, Constant(.5), [oracle], ReferenceTime, .75)!;
        var actual = EnsembleAdmissionEvaluator.CalibrateNoNeuralReference(cal, Constant(.5), [Constant(double.NaN), Constant(.425), oracle], ReferenceTime, .75)!;
        Assert.Equal(cal.Select(row => expected.Score(row.Features)), cal.Select(row => actual.Score(row.Features)));
        Assert.Null(EnsembleAdmissionEvaluator.CalibrateNoNeuralReference(cal, Constant(.5), [Constant(double.NaN)], ReferenceTime, .75));
        Assert.Null(EnsembleAdmissionEvaluator.CalibrateNoNeuralReference(cal.Take(19).ToArray(), Constant(.5), [oracle], ReferenceTime, .75));
        Assert.Equal("Calibrated no-Neural reference", actual.Name);
        Assert.Equal("strategyEnsemble", actual.NameKey);
        Assert.Equal(actual.Score(cal[0].Features), actual.ScoreWithExplanation(cal[0].Features).FinalScore);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-.01)]
    [InlineData(1.01)]
    public void InvalidAlphaBudgetIsRejectedBeforeScoring(double alpha)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EnsembleAdmissionEvaluator.Evaluate(Examples(20, 181), Examples(20, 182), new AdmissionModels(Constant(.5), Constant(.4)), ReferenceTime, alpha, 0));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-.01)]
    [InlineData(.8)]
    public void InvalidAbsoluteNeuralBudgetIsRejectedBeforeScoring(double neural)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EnsembleAdmissionEvaluator.Evaluate(Examples(20, 183), Examples(20, 184), new AdmissionModels(Constant(.5), Constant(.4)), ReferenceTime, .75, neural));
    }

    [Fact]
    public void AcceptancePredictionFailureKeepsTheCalibrationSelectedCoefficients()
    {
        var cal = Examples(80, 191);
        var test = Examples(80, 192);
        var scorer = Scorer(features => features.IsSeries ? double.NaN : features.CombinedCriticScore);
        var valid = Evaluate(cal, test, new AdmissionModels(Constant(.5), scorer));
        foreach (var row in test) row.Features.IsSeries = true;
        var invalid = Evaluate(cal, test, new AdmissionModels(Constant(.5), scorer));
        Assert.Equal(valid.Candidate, invalid.Candidate);
        Assert.False(invalid.Accepted);
        Assert.Equal("InvalidPrediction", invalid.Reason);
        Assert.Null(invalid.Utility.CandidateLoss);
    }

    [Fact]
    public void CalibrationGainWithoutExtraRankingUsefulnessSelectsNoNeuralBeforeAcceptance()
    {
        var rows = Examples(80, 201);
        var test = Examples(80, 202);
        var learned = Scorer(features => .06 + .8 * features.CombinedCriticScore);
        var neural = Scorer(features => features.CombinedCriticScore);
        var decision = Evaluate(rows, test, new AdmissionModels(Constant(.5), learned, neural));
        Assert.True(decision.Accepted);
        Assert.True(decision.Candidate.Learned > 0);
        Assert.Equal(0, decision.Candidate.Neural);
    }

    [Fact]
    public void GenuineInteriorCoefficientsAreSolvedWithoutAWeightGridAndPreserveWithinMlNeuralFractions()
    {
        var cal = Examples(80, 211);
        var test = Examples(80, 212);
        foreach (var rows in new[] { cal, test })
        {
            for (var index = 0; index < rows.Count; index++)
            {
                rows[index].Features.RecencyScore = (index & 1) == 0 ? .1 : .9;
                rows[index].Features.CombinedCriticScore = (index & 2) == 0 ? .1 : .9;
                rows[index].Label = .5 + .25 * (rows[index].Features.RecencyScore - .5) + .2 * (rows[index].Features.CombinedCriticScore - .5);
            }
        }

        var models = new AdmissionModels(Constant(.5), Scorer(features => features.RecencyScore), Scorer(features => features.CombinedCriticScore));
        var decision = Evaluate(cal, test, models);
        Assert.True(decision.Accepted);
        Assert.Equal(.25, decision.Candidate.Learned, 12);
        Assert.Equal(.2, decision.Candidate.Neural, 12);
        Assert.True(decision.Candidate.Beta > .4);
        Assert.InRange(decision.Candidate.Neural, 0, .3);
        Assert.Equal(1 - decision.Candidate.Alpha, decision.Candidate.Heuristic);
    }

    [Fact]
    public void NonfiniteWithdrawalOrFixedVersionPredictionsCannotManufactureUtility()
    {
        var rows = Examples(80, 221);
        var bad = Constant(double.NaN);
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateWithdrawal(rows, Constant(.5), bad, ReferenceTime));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateWithdrawal(rows, bad, Constant(.5), ReferenceTime));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedVersion(rows, Constant(.5), bad, Constant(.5), ReferenceTime));
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedVersion(rows, bad, Constant(.5), Constant(.5), ReferenceTime));
    }

    [Theory]
    [InlineData(false, "heuristic", "refusal")]
    [InlineData(false, "learned", "refusal")]
    [InlineData(false, "neural", "refusal")]
    [InlineData(false, "incumbent", "refusal")]
    [InlineData(false, "heuristic", "throw")]
    [InlineData(false, "learned", "throw")]
    [InlineData(false, "neural", "throw")]
    [InlineData(false, "incumbent", "throw")]
    [InlineData(false, "heuristic", "nan")]
    [InlineData(false, "learned", "nan")]
    [InlineData(false, "neural", "nan")]
    [InlineData(false, "incumbent", "nan")]
    [InlineData(true, "heuristic", "refusal")]
    [InlineData(true, "incumbent", "refusal")]
    [InlineData(true, "heuristic", "throw")]
    [InlineData(true, "incumbent", "throw")]
    [InlineData(true, "heuristic", "nan")]
    [InlineData(true, "incumbent", "nan")]
    public void AcceptanceReservationPrecedesEveryOrdinaryAndWithdrawalPredictorAndSurvivesFailure(bool withdrawal, string member, string fault)
    {
        var directory = Path.Join(Path.GetTempPath(), "jellyfin-reservation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var ledgerPath = Path.Join(directory, "spent.txt");
            var previouslySpent = Id(987654321);
            new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Spend([previouslySpent], [], false);
            var calibration = Examples(40, 710);
            var observed = Examples(40, 711);
            var excluded = Examples(1, 712, user: 2)[0];
            var acceptance = observed.Append(excluded).ToArray();
            foreach (var row in acceptance) row.Features.IsSeries = true;
            var calls = 0;
            var models = CreateReservationFaultModels((member, fault), () => calls++);
            string? Reserve(IReadOnlyCollection<Guid> ids) => ReserveFailureEvidence(ledgerPath, fault, ids);

            AdmissionDecision? decision = null;
            AdmissionUtility? utility = null;
            void EvaluateAcceptance()
            {
                if (withdrawal) utility = EnsembleAdmissionEvaluator.EvaluateWithdrawal(acceptance, models.Heuristic, models.Incumbent!, ReferenceTime, Reserve);
                else decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, models, ReferenceTime, .75, .3, Reserve);
            }

            var error = Record.Exception(EvaluateAcceptance);
            if (fault == "throw") Assert.IsType<InvalidOperationException>(error);
            else Assert.Null(error);
            Assert.Null(utility);
            Assert.False(decision?.Accepted == true);
            var spent = new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Read([], true);
            Assert.Contains(previouslySpent, spent);
            Assert.DoesNotContain(excluded.ObservationId, spent);
            Assert.All(calibration, row => Assert.DoesNotContain(row.ObservationId, spent));
            if (fault == "refusal")
            {
                Assert.Equal(0, calls);
                Assert.Single(spent);
            }
            else
            {
                Assert.Equal(observed.Select(row => row.ObservationId).Append(previouslySpent).Order(), spent.Order());
                Assert.True(calls > 0);
                var beforeReplay = calls;
                Assert.Null(Record.Exception(EvaluateAcceptance));
                Assert.Equal(beforeReplay, calls);
                Assert.False(decision?.Accepted == true);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static AdmissionModels CreateReservationFaultModels((string Member, string Fault) scenario, Action acceptanceScored)
    {
        IScoringStrategy Watch(string name, Func<CandidateFeatures, double> score) => Scorer(features =>
        {
            if (features.IsSeries)
            {
                acceptanceScored();
                if (name == scenario.Member && scenario.Fault == "throw") throw new InvalidOperationException("Injected acceptance predictor failure.");
                if (name == scenario.Member && scenario.Fault == "nan") return double.NaN;
            }

            return score(features);
        });
        return new AdmissionModels(Watch("heuristic", _ => .5), Watch("learned", features => features.CombinedCriticScore), Watch("neural", _ => .5), Watch("incumbent", _ => .5));
    }

    private static string? ReserveFailureEvidence(string ledgerPath, string fault, IReadOnlyCollection<Guid> ids)
    {
        var ledger = new AcceptanceObservationLedger(ledgerPath, File.WriteAllText);
        if (ids.Any(ledger.Read([], true).Contains)) return "AcceptanceEvidenceAlreadySpent";
        if (fault == "refusal") return "AcceptanceLedgerUnavailable";
        ledger.Spend(ids, [], true);
        return null;
    }

    private static AdmissionDecision Evaluate(IReadOnlyList<TrainingExample> cal, IReadOnlyList<TrainingExample> test, AdmissionModels models)
        => EnsembleAdmissionEvaluator.Evaluate(cal, test, models, ReferenceTime, .75, .3);

    private static AdmissionModels OrdinaryReceiptModels(TrainingExample[] acceptance, bool baseline, double invalid, HashSet<Guid> reserved, HashSet<Guid> scored)
    {
        IScoringStrategy Watch(bool fail, bool heuristic) => Scorer(features =>
        {
            if (features.IsSeries)
            {
                Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), reserved.Order());
                scored.Add(acceptance.Single(row => ReferenceEquals(row.Features, features)).ObservationId);
                if (fail && features.RecencyScore > .5) return invalid;
            }

            return heuristic ? .5 : features.CombinedCriticScore;
        });
        return new AdmissionModels(Watch(baseline, true), Watch(!baseline, false));
    }

    private static TrainingExample CalibrationReceiptObservation(TrainingExample row, int index, bool includeKnown, DateTime now)
    {
        var known = includeKnown && index >= EnsembleAdmissionEvaluator.MaximumEvaluationTitles;
        var features = row.Features.Copy();
        features.CombinedCriticScore = .85;
        features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        return new TrainingExample
        {
            Features = features, Label = .85, UserId = row.UserId, ObservationId = row.ObservationId,
            HasStableObservationId = true, IsObserved = true, GeneratedAtUtc = now.AddDays(-1), PredictionAtUtc = now.AddDays(-2),
            OutcomeAtUtc = known ? now.AddDays(-1) : null, CompletionProofVersion = known ? 1 : 0, HasUnknownOutcomeAge = !known
        };
    }

    [Fact]
    public void OrdinaryArchiveAssessmentAndReservationsExcludeAcceptanceUsersAbsentFromCalibration()
    {
        var calibration = Examples(80, 301);
        var matching = Examples(80, 302);
        var unrelated = Examples(80, 303, user: 2);
        foreach (var row in unrelated) row.Features.CombinedCriticScore = .85 - row.Label;
        var all = matching.Concat(unrelated).ToArray();
        var selected = EnsembleAdmissionEvaluator.SelectOrdinaryAcceptanceEvidence(calibration, all, ReferenceTime);
        Assert.Equal(matching.Select(row => row.ObservationId), selected.Select(row => row.ObservationId));
        var archive = Scorer(features => features.CombinedCriticScore);
        Assert.Null(EnsembleAdmissionEvaluator.EvaluateFixedVersion(all, Constant(.5), archive, Constant(.7), ReferenceTime));
        var reserved = new HashSet<Guid>();
        var assessment = EnsembleAdmissionEvaluator.EvaluateFixedVersion(selected, Constant(.5), archive, Constant(.7), ReferenceTime,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.NotNull(assessment);
        Assert.True(assessment.LowerHeuristicImprovement > 0);
        Assert.True(assessment.LowerIncumbentImprovement > 0);
        Assert.Equal(matching.Select(row => row.ObservationId).Order(), reserved.Order());
        Assert.All(unrelated, row => Assert.DoesNotContain(row.ObservationId, reserved));
    }

    private static List<TrainingExample> Examples(int count, int seed, int user = 1, PredictionOrigin origin = PredictionOrigin.Unknown)
        => Enumerable.Range(0, count).Select(index => new TrainingExample
        {
            Features = new CandidateFeatures { CombinedCriticScore = index % 2 == 0 ? .85 : 0 },
            Label = index % 2 == 0 ? .85 : 0,
            ObservationId = Id(seed * 1000 + index),
            UserId = Id(user),
            HasStableObservationId = true,
            PredictionOrigin = origin,
            GeneratedAtUtc = ReferenceTime
        }).ToList();

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private static TrainingExample Contrast(TrainingExample source) => new()
    {
        Features = source.Features,
        Label = source.Label,
        ObservationId = source.ObservationId,
        UserId = source.UserId,
        HasStableObservationId = true,
        IsObserved = false,
        IsContrastSample = true,
        GeneratedAtUtc = ReferenceTime
    };

    private static FixedScorer Constant(double value) => Scorer(_ => value);

    private static FixedScorer Scorer(Func<CandidateFeatures, double> score) => new FixedScorer(score);

    private sealed class FixedScorer(Func<CandidateFeatures, double> score) : IScoringStrategy
    {
        public string Name => "Immutable fixture";

        public string NameKey => "fixture";

        public double Score(CandidateFeatures features) => score(features);

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => new() { FinalScore = Score(features) };
    }
}
