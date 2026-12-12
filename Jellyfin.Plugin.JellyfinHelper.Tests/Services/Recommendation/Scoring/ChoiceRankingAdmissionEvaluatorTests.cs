using System.Collections.Immutable;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Independent revealed-choice evaluation never invents binary dislikes or retunes on acceptance outcomes.</summary>
public sealed class ChoiceRankingAdmissionEvaluatorTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    [Theory]
    [InlineData(false, false, 0, double.NaN)]
    [InlineData(false, false, 12, double.NaN)]
    [InlineData(true, false, 0, double.NaN)]
    [InlineData(true, false, 12, double.NaN)]
    [InlineData(false, true, 0, double.NaN)]
    [InlineData(false, true, 12, double.NaN)]
    [InlineData(true, true, 0, double.NaN)]
    [InlineData(true, true, 12, double.NaN)]
    [InlineData(false, false, 0, double.PositiveInfinity)]
    [InlineData(false, false, 12, double.PositiveInfinity)]
    [InlineData(true, false, 0, double.PositiveInfinity)]
    [InlineData(true, false, 12, double.PositiveInfinity)]
    [InlineData(false, true, 0, double.PositiveInfinity)]
    [InlineData(false, true, 12, double.PositiveInfinity)]
    [InlineData(true, true, 0, double.PositiveInfinity)]
    [InlineData(true, true, 12, double.PositiveInfinity)]
    public void InvalidChoiceRankingReceiptExcludesUnscoredReservedSourceTitles(bool baseline, bool alternative, int index, double invalid)
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24);
        var choices = Rows(user, 24);
        var source = ExternalPositiveRows(Guid.NewGuid(), good: true);
        var acceptance = choices.Concat(source).ToArray();
        UseCurrentDerivation(calibration.Concat(acceptance));
        MarkChoiceAcceptance(choices);
        foreach (var row in source) row.Features.IsSeries = true;
        var identityByTag = TagChoiceReceiptIdentities(choices, source);
        var faultFeatures = alternative ? choices[index].Choice!.Alternatives[0].Features : choices[index].Choice!.ChosenFeatures;
        faultFeatures.RecencyScore = 1;
        var reserved = new HashSet<Guid>();
        var scored = new HashSet<Guid>();
        IScoringStrategy Watch(bool fail, bool heuristic) => Predictor(features =>
        {
            if (features.IsSeries)
            {
                Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), reserved.Order());
                scored.Add(identityByTag[features.TagSimilarity]);
                if (fail && features.RecencyScore > .5) return invalid;
            }

            return ChoiceReceiptScore(features, heuristic);
        });
        var decision = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance,
            new(Watch(baseline, true), Watch(!baseline, false)), Now, (.75, 0),
            ids => { reserved.UnionWith(ids); return null; })!;
        Assert.False(decision.Accepted);
        Assert.Equal("InvalidChoicePrediction", decision.Reason);
        Assert.Null(decision.Utility.CandidateLoss);
        Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), reserved.Order());
        Assert.Equal(choices.Select(row => row.ObservationId).Order(), scored.Order());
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
    public void InvalidChoiceSourceReceiptReportsUnknownWithAllActualScoredTitles(bool baseline, int index, double invalid)
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24);
        var choices = Rows(user, 24);
        var source = ExternalPositiveRows(Guid.NewGuid(), good: true);
        var acceptance = choices.Concat(source).ToArray();
        UseCurrentDerivation(calibration.Concat(acceptance));
        MarkChoiceAcceptance(choices);
        foreach (var row in source) row.Features.IsSeries = true;
        source[index].Features.RecencyScore = 1;
        var reserved = new HashSet<Guid>();
        var scoredSourceCount = 0;
        IScoringStrategy Watch(bool fail, bool heuristic) => Predictor(features =>
        {
            if (features.IsSeries)
            {
                Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), reserved.Order());
                if (features.IsExternalCandidate) scoredSourceCount++;
                if (fail && features.RecencyScore > .5) return invalid;
            }

            return ChoiceReceiptScore(features, heuristic);
        });
        var decision = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance,
            new(Watch(baseline, true), Watch(!baseline, false)), Now, (.75, 0),
            ids => { reserved.UnionWith(ids); return null; })!;
        Assert.False(decision.Accepted);
        Assert.Equal("InvalidChoicePrediction", decision.Reason);
        Assert.Null(decision.Utility.CandidateLoss);
        Assert.Equal(12, scoredSourceCount);
        Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), reserved.Order());
        Assert.Equal(reserved.Order(), decision.ExaminedObservationIds.Order());
    }

    [Fact]
    public void InvalidChoiceRankingReceiptSpendsSourceOnlyTitlesDurablyWithoutExaminingOrReplayingThem()
    {
        var directory = Path.Join(Path.GetTempPath(), "jellyfin-choice-source-receipt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var ledgerPath = Path.Join(directory, "spent.txt");
            var prior = Guid.NewGuid();
            new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Spend([prior], [], false);
            var user = Guid.NewGuid();
            var calibration = Rows(user, 24);
            var choices = Rows(user, 24);
            var source = ExternalPositiveRows(Guid.NewGuid(), good: true);
            var acceptance = choices.Concat(source).ToArray();
            UseCurrentDerivation(calibration.Concat(acceptance));
            MarkChoiceAcceptance(choices);
            foreach (var row in source) row.Features.IsSeries = true;
            var calls = 0;
            var learned = Predictor(features =>
            {
                if (!features.IsSeries) return ChoiceReceiptScore(features, heuristic: false);
                calls++;
                Assert.False(features.IsExternalCandidate);
                return double.NaN;
            });
            AdmissionDecision Assess() => ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance,
                new(Predictor(features => ChoiceReceiptScore(features, heuristic: true)), learned), Now, (.75, 0),
                ids => ReserveFailureEvidence(ledgerPath, "nan", ids))!;
            var decision = Assess();
            Assert.Equal("InvalidChoicePrediction", decision.Reason);
            Assert.Equal(choices.Select(row => row.ObservationId).Order(), decision.ExaminedObservationIds.Order());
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FittingOpportunitiesAndUncertifiedChoiceShapesCannotEstablishIndependentRankingSupport(bool useChoiceShape)
    {
        var user = Guid.NewGuid();
        TrainingExample[] Slice() => Rows(user, 24).Select(original => new TrainingExample
        {
            UserId = user, ObservationId = original.ObservationId, HasStableObservationId = true,
            Features = original.Features.Copy(), Label = .85, GeneratedAtUtc = original.GeneratedAtUtc,
            PredictionAtUtc = original.GeneratedAtUtc, HasUnknownOutcomeAge = true,
            Choice = useChoiceShape ? original.Choice!.Copy() : null,
            FittingOpportunity = useChoiceShape ? null : original.Choice!.Copy()
        }).ToArray();
        var calibration = Slice();
        var acceptance = Slice();
        Assert.All(calibration, row => Assert.True(row.ComputeEffectiveWeight(Now) >= LearnedScoringStrategy.MinSampleWeight));
        Assert.False(ChoiceRankingAdmissionEvaluator.HasSupport(calibration, Now));
        var reservations = 0;
        var decision = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance,
            new(Predictor(_ => .4), Predictor(features => features.GenreSimilarity > .5 ? .9 : .1)), Now, (.75, 0),
            _ => { reservations++; return null; });
        Assert.Null(decision);
        Assert.Equal(0, reservations);
        Assert.All(calibration.Concat(acceptance), row => { Assert.True(row.IsObserved); Assert.Equal(.85, row.Label); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChoiceFallbackReservesHomogeneousExternalLossEvidenceOutsideItsChoiceRows(bool differentUser)
    {
        var user = Guid.NewGuid();
        var externalUser = differentUser ? Guid.NewGuid() : user;
        var calibration = Rows(user, 24).Concat(ExternalPositiveRows(externalUser, good: true)).ToArray();
        var acceptance = Rows(user, 24).Concat(ExternalPositiveRows(externalUser, good: true)).ToArray();
        var reserved = new HashSet<Guid>();
        var models = new AdmissionModels(Predictor(features => features.IsExternalCandidate ? .85 : .4), Predictor(features =>
        {
            if (!features.IsExternalCandidate) return features.GenreSimilarity > .5 ? .9 : .1;
            if (features.CombinedCriticScore <= 0) Assert.NotEmpty(reserved);
            return features.CombinedCriticScore <= 0 ? .1 : .85;
        }));
        var good = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, .75, 0);
        Assert.True(good.Accepted);
        foreach (var row in acceptance.Where(row => row.Features.IsExternalCandidate)) row.Features.CombinedCriticScore = 0;
        var bad = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, .75, 0,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.False(bad.Accepted);
        Assert.True(bad.Utility.IsChoiceRanking);
        Assert.True(bad.Utility.LowerHeuristicImprovement > 0);
        Assert.Equal("RejectedChoiceDomainRegression", bad.Reason);
        Assert.Equal(good.Candidate, bad.Candidate);
        Assert.Equal(30, reserved.Count);
        Assert.Equal(reserved.Order(), bad.ExaminedObservationIds.Order());
        Assert.All(acceptance, row => Assert.Contains(row.ObservationId, reserved));
        Assert.All(acceptance.Where(row => row.Choice is not null).SelectMany(row => row.Choice!.Alternatives), alternative => Assert.DoesNotContain(alternative.ObservationId, reserved));
        Assert.All(acceptance, row => Assert.Equal(.85, row.Label));
    }

    [Fact]
    public void ChoiceCalibrationCannotBypassPositiveOnlyExternalLossSafety()
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24).Concat(ExternalPositiveRows(Guid.NewGuid(), good: false)).ToArray();
        var reservations = 0;
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, Rows(user, 24),
            new(Predictor(features => features.IsExternalCandidate ? .85 : .4), Predictor(ChoiceWithExternalRegression)), Now, .75, 0,
            _ => { reservations++; return null; });
        Assert.False(decision.Accepted);
        Assert.Equal("CalibrationDomainRegression", decision.Reason);
        Assert.Equal(0, reservations);
        Assert.Empty(decision.ExaminedObservationIds);
    }

    [Fact]
    public void ChoiceSourceLossUsesActualChosenSnapshotAndNeverAlternativePseudoLabels()
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24);
        var acceptance = Rows(user, 24);
        foreach (var row in calibration.Take(6).Concat(acceptance.Take(6)))
        {
            row.Choice!.ChosenFeatures.IsExternalCandidate = true;
            row.Choice.ChosenFeatures.CombinedCriticScore = 0;
        }

        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance,
            new(Predictor(features => features.IsExternalCandidate ? .85 : .4), Predictor(ChoiceWithExternalRegression)), Now, .75, 0);
        Assert.False(decision.Accepted);
        Assert.Equal("CalibrationDomainRegression", decision.Reason);
        Assert.All(calibration.Concat(acceptance), row => Assert.False(row.Features.IsExternalCandidate));
        Assert.All(calibration.Concat(acceptance), row => Assert.Equal(.85, row.Label));
        Assert.Empty(decision.ExaminedObservationIds);
    }

    private static double ChoiceWithExternalRegression(CandidateFeatures features)
    {
        if (features.IsExternalCandidate)
        {
            return .1;
        }

        return features.GenreSimilarity > .5 ? .9 : .1;
    }

    private static TrainingExample[] ExternalPositiveRows(Guid user, bool good)
        => Enumerable.Range(0, 6).Select(_ => new TrainingExample
        {
            UserId = user, ObservationId = Guid.NewGuid(), HasStableObservationId = true, IsObserved = true,
            PredictionOrigin = PredictionOrigin.SeerrPersonal, Label = .85, GeneratedAtUtc = Now,
            Features = new CandidateFeatures { IsExternalCandidate = true, CombinedCriticScore = good ? 1 : 0 }
        }).ToArray();

    [Theory]
    [InlineData(.6)]
    [InlineData(.1)]
    public void RawReplayAndCurrentViewsCannotCalibrateAgainstAnObsoletePositiveRating(double latestLabel)
    {
        var user = Guid.NewGuid();
        TrainingExample[] Slice()
        {
            return Rows(user, 24).SelectMany(original =>
            {
                var current = original.Copy();
                current.GeneratedAtUtc = Now.AddDays(-1);
                current.Label = latestLabel;
                current.Choice = null;
                return new[] { original, current };
            }).ToArray();
        }

        var calibration = Slice();
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, Slice(),
            new(Predictor(_ => .6), Predictor(features => features.GenreSimilarity > .5 ? .95 : .1)), Now, .75, 0);
        Assert.False(decision.Accepted);
        Assert.All(calibration.Where(row => row.Choice is not null), row => Assert.Equal(.85, row.Label));
        Assert.All(calibration.Where(row => row.Choice is null), row => Assert.Equal(latestLabel, row.Label));
    }

    [Theory]
    [InlineData(.85, .6)]
    [InlineData(.85, .7)]
    [InlineData(1, .6)]
    [InlineData(1, .7)]
    public void UnknownAgeCurrentViewsCannotRelabelCertifiedChoiceLossOrReceipt(double originalLabel, double currentLabel)
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24);
        var acceptance = Rows(user, 24);
        foreach (var row in calibration.Concat(acceptance)) row.Label = originalLabel;
        var current = acceptance.Select(original => new TrainingExample
        {
            Features = original.Features.Copy(), UserId = user, ObservationId = original.ObservationId,
            HasStableObservationId = true, Label = currentLabel, GeneratedAtUtc = Now.AddDays(-1), HasUnknownOutcomeAge = true
        }).ToArray();
        var models = new AdmissionModels(Predictor(_ => .4), Predictor(features => features.GenreSimilarity > .5 ? .9 : .1));
        var baseline = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, (.75, 0), null)!;
        var reserved = new HashSet<Guid>();
        var decision = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, current.Concat(acceptance).ToArray(), models, Now, (.75, 0),
            ids => { reserved.UnionWith(ids); return null; })!;
        Assert.Equal(baseline.Utility.CandidateLoss, decision.Utility.CandidateLoss);
        Assert.Equal(baseline.Utility, decision.Utility);
        Assert.Equal(baseline.Candidate, decision.Candidate);
        Assert.True(decision.Accepted);
        Assert.Equal("AcceptedChoiceRanking", decision.Reason);
        Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), reserved.Order());
        Assert.Equal(reserved.Order(), decision.ExaminedObservationIds.Order());
        Assert.All(acceptance, row => Assert.Equal(originalLabel, row.Label));
        Assert.All(current, row =>
        {
            Assert.Equal(currentLabel, row.Label);
            Assert.True(row.HasUnknownOutcomeAge);
            Assert.Null(row.OutcomeAtUtc);
            Assert.Null(row.Choice);
        });
    }

    [Fact]
    public void RealHeldOutChoicesPermitRankingLearningWithoutExplicitNegativeRatings()
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24);
        var acceptance = Rows(user, 24);
        var heuristic = Predictor(_ => .4);
        var learned = Predictor(features => features.GenreSimilarity > .5 ? .9 : .1);
        var reserved = new HashSet<Guid>();
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, new(heuristic, learned), Now, .75, 0,
            ids => { reserved.UnionWith(ids); return null; });
        Assert.True(decision.Accepted);
        Assert.Equal("AcceptedChoiceRanking", decision.Reason);
        Assert.True(decision.Utility.IsChoiceRanking);
        Assert.Equal(1, decision.Utility.ChoiceRecallAtK);
        Assert.True(decision.Utility.LowerHeuristicImprovement > 0);
        Assert.Null(decision.Utility.CandidatePrecisionAtK);
        Assert.All(acceptance, example => Assert.True(example.IsObserved));
        Assert.Equal(24, reserved.Count);
        Assert.All(acceptance, example => Assert.Contains(example.ObservationId, reserved));
        Assert.All(acceptance.SelectMany(example => example.Choice!.Alternatives), alternative => Assert.DoesNotContain(alternative.ObservationId, reserved));
    }

    [Fact]
    public void UninformativeOrReversedPredictorsCannotBypassTheQualityGate()
    {
        var user = Guid.NewGuid();
        var decision = EnsembleAdmissionEvaluator.Evaluate(Rows(user, 24), Rows(user, 24),
            new(Predictor(_ => .4), Predictor(features => features.GenreSimilarity > .5 ? .1 : .9)), Now, .75, 0);
        Assert.False(decision.Accepted);
        Assert.Equal("RejectedChoiceRanking", decision.Reason);
    }

    [Fact]
    public void AcceptanceCannotReselectACalibrationWinnerWhenItsRankingFails()
    {
        var user = Guid.NewGuid();
        var learned = Predictor(ContextualRanking);
        var decision = EnsembleAdmissionEvaluator.Evaluate(Rows(user, 24), Rows(user, 24, good: false),
            new(Predictor(_ => .4), learned), Now, .75, 0);
        Assert.False(decision.Accepted);
        Assert.True(decision.Candidate.Learned > 0);
        Assert.True(decision.Utility.LowerHeuristicImprovement < 0);
    }

    [Fact]
    public void ABetterIncumbentIsRetainedEvenWhenTheCandidateBeatsTheHeuristic()
    {
        var user = Guid.NewGuid();
        var decision = EnsembleAdmissionEvaluator.Evaluate(Rows(user, 24), Rows(user, 24),
            new(Predictor(_ => .4), Predictor(features => features.GenreSimilarity > .5 ? .9 : .1),
                Incumbent: Predictor(features => features.GenreSimilarity > .5 ? .95 : .05)), Now, .75, 0);
        Assert.False(decision.Accepted);
        Assert.True(decision.Utility.LowerHeuristicImprovement > 0);
        Assert.True(decision.Utility.LowerIncumbentImprovement < 0);
    }

    [Fact]
    public void AMinorityCapturedTasteCannotBeSacrificedForAverageChoiceGain()
    {
        var user = Guid.NewGuid();
        var primary = Guid.NewGuid();
        var secondary = Guid.NewGuid();
        var calibration = Rows(user, 20, lane: primary).Concat(Rows(user, 4, lane: secondary)).ToArray();
        var acceptance = Rows(user, 20, lane: primary).Concat(Rows(user, 4, good: false, lane: secondary)).ToArray();
        var learned = Predictor(ContextualRanking);
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, new(Predictor(_ => .4), learned), Now, .75, 0);
        Assert.False(decision.Accepted);
        Assert.Equal("RejectedChoiceRanking", decision.Reason);
    }

    [Fact]
    public void ImprovedNdcgAtTwentyCannotAdmitAChoiceModelThatLosesAllTopTenChoices()
    {
        var user = Guid.NewGuid();
        var heuristic = Predictor(features =>
        {
            if (features.GenreSimilarity > .5) return .5;
            return features.CollaborativeScore > .5 ? .9 : .1;
        });
        var learned = Predictor(features =>
        {
            if (features.GenreSimilarity > .5) return .8;
            return features.TagSimilarity > .5 ? 1 : 0;
        });
        var decision = ChoiceRankingAdmissionEvaluator.Evaluate(LosingTopTenChoices(user), LosingTopTenChoices(user), new(heuristic, learned), Now, (.75, 0), null)!;
        Assert.False(decision.Accepted);
        Assert.Equal("RejectedChoiceRanking", decision.Reason);
        Assert.True(decision.Utility.LowerHeuristicImprovement > 0);
        Assert.Equal(0, decision.Utility.ChoiceRecallAtK);
    }

    [Fact]
    public void AConstantNeuralPredictionCannotReceiveInfluenceWithoutRankingIncrement()
    {
        var user = Guid.NewGuid();
        var decision = EnsembleAdmissionEvaluator.Evaluate(Rows(user, 24), Rows(user, 24),
            new(Predictor(_ => .1), Predictor(features => features.GenreSimilarity > .5 ? .6 : .3), Predictor(_ => 1)), Now, .75, .3);
        Assert.True(decision.Accepted);
        Assert.Equal(0, decision.Candidate.Neural);
        Assert.Null(decision.Utility.LowerNeuralImprovement);
    }

    [Fact]
    public void InsufficientAndRepeatedTitleChoicesStayUnknownAndUnspent()
    {
        var user = Guid.NewGuid();
        var models = new AdmissionModels(Predictor(_ => .4), Predictor(_ => .8));
        var calls = 0;
        string? Reserve(IReadOnlyCollection<Guid> _) { calls++; return null; }
        var first = EnsembleAdmissionEvaluator.Evaluate(Rows(user, 19), Rows(user, 24), models, Now, .75, 0, Reserve);
        var single = Rows(user, 1)[0];
        var repeated = Enumerable.Repeat(single, 100).ToArray();
        var second = EnsembleAdmissionEvaluator.Evaluate(repeated, Rows(user, 24), models, Now, .75, 0, Reserve);
        Assert.False(first.Accepted);
        Assert.False(second.Accepted);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(19, 1, false)]
    [InlineData(10, 10, true)]
    public void EffectiveChoiceSupportUsesTheSameMacroUserWeightsAsItsUtility(int firstCount, int secondCount, bool supported)
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        TrainingExample[] Slice() => Rows(first, firstCount).Concat(Rows(second, secondCount)).ToArray();
        var calibration = Slice();
        var acceptance = Slice();
        Assert.Equal(supported, ChoiceRankingAdmissionEvaluator.HasSupport(calibration, Now));
        var reservations = 0;
        var decision = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance,
            new(Predictor(_ => .4), Predictor(features => features.GenreSimilarity > .5 ? .9 : .1)), Now, (.75, 0),
            _ => { reservations++; return null; });
        Assert.Equal(supported, decision?.Accepted == true);
        Assert.Equal(supported ? 1 : 0, reservations);
        if (supported) Assert.Equal(20, decision!.Evidence.AcceptanceEffectiveTitles, 10);
    }

    [Fact]
    public void NewMaterialCannotBecomeRelativeAcceptanceEvidence()
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24);
        foreach (var row in calibration) row.Choice = row.Choice! with { AvailableAtUtc = Now.AddDays(-1) };
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, Rows(user, 24), new(Predictor(_ => .4), Predictor(_ => .8)), Now, .75, 0);
        Assert.False(decision.Accepted);
        Assert.Equal("HomogeneousObservedOutcomes", decision.Reason);
    }

    [Fact]
    public void ChoiceReservationFailureCannotPublishAModel()
    {
        var user = Guid.NewGuid();
        var decision = EnsembleAdmissionEvaluator.Evaluate(Rows(user, 24), Rows(user, 24),
            new(Predictor(_ => .4), Predictor(features => features.GenreSimilarity > .5 ? .9 : .1)), Now, .75, 0, _ => "AcceptanceLedgerUnavailable");
        Assert.False(decision.Accepted);
        Assert.Equal("AcceptanceLedgerUnavailable", decision.Reason);
    }

    [Theory]
    [InlineData("chosen", "heuristic", "refusal")]
    [InlineData("chosen", "learned", "refusal")]
    [InlineData("chosen", "neural", "refusal")]
    [InlineData("chosen", "incumbent", "refusal")]
    [InlineData("alternative", "heuristic", "refusal")]
    [InlineData("alternative", "learned", "refusal")]
    [InlineData("alternative", "neural", "refusal")]
    [InlineData("alternative", "incumbent", "refusal")]
    [InlineData("chosen", "heuristic", "throw")]
    [InlineData("chosen", "learned", "throw")]
    [InlineData("chosen", "neural", "throw")]
    [InlineData("chosen", "incumbent", "throw")]
    [InlineData("alternative", "heuristic", "throw")]
    [InlineData("alternative", "learned", "throw")]
    [InlineData("alternative", "neural", "throw")]
    [InlineData("alternative", "incumbent", "throw")]
    [InlineData("chosen", "heuristic", "nan")]
    [InlineData("chosen", "learned", "nan")]
    [InlineData("chosen", "neural", "nan")]
    [InlineData("chosen", "incumbent", "nan")]
    [InlineData("alternative", "heuristic", "nan")]
    [InlineData("alternative", "learned", "nan")]
    [InlineData("alternative", "neural", "nan")]
    [InlineData("alternative", "incumbent", "nan")]
    public void AcceptanceReservationPrecedesEveryChosenAndAlternativePredictorAndSurvivesFailure(string part, string member, string fault)
    {
        var directory = Path.Join(Path.GetTempPath(), "jellyfin-choice-reservation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var ledgerPath = Path.Join(directory, "spent.txt");
            var previouslySpent = Guid.NewGuid();
            new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Spend([previouslySpent], [], false);
            var user = Guid.NewGuid();
            var calibration = Rows(user, 24);
            var acceptance = Rows(user, 24);
            MarkChoiceAcceptance(acceptance);
            var calls = 0;
            var models = CreateChoiceReservationModels((part, member, fault), () => calls++);
            string? Reserve(IReadOnlyCollection<Guid> ids) => ReserveFailureEvidence(ledgerPath, fault, ids);

            AdmissionDecision? decision = null;
            void EvaluateAcceptance() => decision = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, (.75, .3), Reserve);
            var error = Record.Exception(EvaluateAcceptance);
            if (fault == "throw") Assert.IsType<InvalidOperationException>(error);
            else Assert.Null(error);
            Assert.False(decision?.Accepted == true);
            var spent = new AcceptanceObservationLedger(ledgerPath, File.WriteAllText).Read([], true);
            Assert.Contains(previouslySpent, spent);
            Assert.All(calibration, row => Assert.DoesNotContain(row.ObservationId, spent));
            Assert.All(acceptance.SelectMany(row => row.Choice!.Alternatives), alternative => Assert.DoesNotContain(alternative.ObservationId, spent));
            if (fault == "refusal")
            {
                Assert.Equal(0, calls);
                Assert.Single(spent);
            }
            else
            {
                Assert.Equal(acceptance.Select(row => row.ObservationId).Append(previouslySpent).Order(), spent.Order());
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

    private static void MarkChoiceAcceptance(IEnumerable<TrainingExample> acceptance)
    {
        foreach (var row in acceptance)
        {
            row.Features.IsSeries = true;
            row.Choice!.ChosenFeatures.IsSeries = true;
            foreach (var alternative in row.Choice.Alternatives) alternative.Features.IsSeries = true;
        }
    }

    private static void UseCurrentDerivation(IEnumerable<TrainingExample> rows)
    {
        foreach (var row in rows)
        {
            row.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
            if (row.Choice is not { } choice) continue;
            choice.ChosenFeatures.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
            foreach (var alternative in choice.Alternatives) alternative.Features.FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion;
        }
    }

    private static Dictionary<double, Guid> TagChoiceReceiptIdentities(TrainingExample[] choices, TrainingExample[] source)
    {
        var identities = new Dictionary<double, Guid>();
        for (var index = 0; index < choices.Length; index++)
        {
            var tag = (index + 1) / 100.0;
            choices[index].Choice!.ChosenFeatures.TagSimilarity = tag;
            foreach (var alternative in choices[index].Choice!.Alternatives) alternative.Features.TagSimilarity = tag;
            identities.Add(tag, choices[index].ObservationId);
        }

        for (var index = 0; index < source.Length; index++)
        {
            var tag = (choices.Length + index + 1) / 100.0;
            source[index].Features.TagSimilarity = tag;
            identities.Add(tag, source[index].ObservationId);
        }

        return identities;
    }

    private static double ChoiceReceiptScore(CandidateFeatures features, bool heuristic)
    {
        if (features.IsExternalCandidate) return .85;
        if (heuristic) return .4;
        return features.GenreSimilarity > .5 ? .9 : .1;
    }

    private static AdmissionModels CreateChoiceReservationModels((string Part, string Member, string Fault) scenario, Action acceptanceScored)
    {
        IScoringStrategy Watch(string name, Func<CandidateFeatures, double> score) => Predictor(features =>
        {
            if (features.IsSeries)
            {
                acceptanceScored();
                var matchingPart = (features.GenreSimilarity > .5) == (scenario.Part == "chosen");
                if (name == scenario.Member && matchingPart && scenario.Fault == "throw") throw new InvalidOperationException("Injected choice acceptance predictor failure.");
                if (name == scenario.Member && matchingPart && scenario.Fault == "nan") return double.NaN;
            }

            return score(features);
        });
        return new AdmissionModels(Watch("heuristic", _ => .4), Watch("learned", features => features.GenreSimilarity > .5 ? .9 : .1), Watch("neural", _ => .4), Watch("incumbent", _ => .4));
    }

    private static string? ReserveFailureEvidence(string ledgerPath, string fault, IReadOnlyCollection<Guid> ids)
    {
        var ledger = new AcceptanceObservationLedger(ledgerPath, File.WriteAllText);
        if (ids.Any(ledger.Read([], true).Contains)) return "AcceptanceEvidenceAlreadySpent";
        if (fault == "refusal") return "AcceptanceLedgerUnavailable";
        ledger.Spend(ids, [], true);
        return null;
    }

    private static TrainingExample[] LosingTopTenChoices(Guid user)
    {
        var rows = Rows(user, 24);
        for (var index = 0; index < rows.Length; index++)
        {
            var above = index < 12 ? 9 : 19;
            rows[index].Choice = rows[index].Choice! with
            {
                Alternatives = Enumerable.Range(0, 20).Select(alternative => new RecommendationChoiceAlternative(Guid.NewGuid(),
                    new CandidateFeatures { GenreSimilarity = 0, CollaborativeScore = alternative < above ? 1 : 0, TagSimilarity = alternative < 10 ? 1 : 0 })).ToImmutableArray()
            };
        }

        return rows;
    }

    private static TrainingExample[] Rows(Guid user, int count, bool good = true, Guid? lane = null)
        => Enumerable.Range(0, count).Select(_ =>
        {
            var id = Guid.NewGuid();
            var features = new CandidateFeatures { GenreSimilarity = 1, CombinedCriticScore = good ? 1 : 0, ContentTasteKey = lane };
            return new TrainingExample
            {
                UserId = user, ObservationId = id, HasStableObservationId = true, IsObserved = true,
                Label = .85, GeneratedAtUtc = Now.AddDays(-3), Features = features,
                PredictionAtUtc = Now.AddDays(-3), OutcomeAtUtc = Now.AddDays(-2),
                CompletionProofVersion = 1, ChoiceProofVersion = 1, HasRecommendationUtilityProof = true,
                Choice = new RecommendationChoiceEvidence
                {
                    ChosenObservationId = id, AvailableAtUtc = Now.AddDays(-10), RecommendedAtUtc = Now.AddDays(-3), ChosenAtUtc = Now.AddDays(-2),
                    ChosenFeatures = features.Copy(), Alternatives = [new(Guid.NewGuid(), new CandidateFeatures { GenreSimilarity = 0, CombinedCriticScore = good ? 1 : 0 })]
                }
            };
        }).ToArray();

    [Fact]
    public void HomogeneousAcceptanceCannotReplaceTheOrdinaryCalibrationProcedureWithChoiceRecalibration()
    {
        var user = Guid.NewGuid();
        TrainingExample[] Slice()
        {
            var chosen = Rows(user, 24);
            var negatives = Rows(user, 24);
            foreach (var row in negatives)
            {
                row.Label = 0;
                row.Choice = null;
            }

            return chosen.Concat(negatives).ToArray();
        }

        var calibration = Slice();
        var acceptance = Slice();
        var models = new AdmissionModels(Predictor(_ => .425), Predictor(features => features.GenreSimilarity > .5 ? .9 : .1));
        var mixed = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, .75, 0);
        Assert.False(mixed.Accepted);
        Assert.False(mixed.Utility.IsChoiceRanking);
        Assert.Equal(0, mixed.Candidate.Learned);
        foreach (var row in acceptance) row.Label = .85;
        var homogeneous = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, .75, 0);
        Assert.False(homogeneous.Accepted);
        Assert.False(homogeneous.Utility.IsChoiceRanking);
        Assert.Equal("HomogeneousObservedOutcomes", homogeneous.Reason);
        Assert.Equal(mixed.Candidate, homogeneous.Candidate);
        Assert.True(ChoiceRankingAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, (.75, 0), null)!.Accepted);
    }

    [Fact]
    public void AnUnrelatedMixedAcceptanceUserCannotEnableTheOrdinaryArchiveVetoForAnAcceptedChoiceDecision()
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24);
        var acceptance = Rows(user, 24).ToList();
        var unrelated = Rows(Guid.NewGuid(), 48);
        for (var index = 0; index < unrelated.Length; index++)
        {
            unrelated[index].Label = index % 2 == 0 ? .85 : 0;
            unrelated[index].Choice = null;
        }

        acceptance.AddRange(unrelated);
        Assert.True(EnsembleAdmissionEvaluator.HasOrdinaryRankingSupport(acceptance, Now));
        var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance,
            new(Predictor(_ => .4), Predictor(features => features.GenreSimilarity > .5 ? .9 : .1)), Now, .75, 0);
        Assert.True(decision.Accepted);
        Assert.True(decision.Utility.IsChoiceRanking);
        Assert.Equal(24, decision.Evidence.AcceptanceTitles);
        Assert.False(EnsembleScoringStrategy.ShouldAssessOrdinaryArchive(decision, acceptance, Now));
        var ordinary = decision with { Utility = decision.Utility with { IsChoiceRanking = false } };
        Assert.True(EnsembleScoringStrategy.ShouldAssessOrdinaryArchive(ordinary, acceptance, Now));
    }

    [Fact]
    public void ChoiceCalibrationCoefficientsSurviveMissingSupportWhileInvalidAcceptancePredictionsSpendEvidence()
    {
        var user = Guid.NewGuid();
        var calibration = Rows(user, 24);
        var acceptance = Rows(user, 24);
        var models = new AdmissionModels(Predictor(_ => .4), Predictor(features =>
        {
            if (features.IsSeries) return double.NaN;
            return features.GenreSimilarity > .5 ? .9 : .1;
        }));
        var accepted = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, .75, 0);
        Assert.True(accepted.Accepted);
        var reserved = false;
        var unsupported = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance.Take(19).ToArray(), models, Now, .75, 0, _ => { reserved = true; return null; });
        Assert.False(unsupported.Accepted);
        Assert.Equal("InsufficientIndependentRankingEvidence", unsupported.Reason);
        Assert.Equal(accepted.Candidate, unsupported.Candidate);
        Assert.False(reserved);
        foreach (var row in acceptance) row.Choice!.ChosenFeatures.IsSeries = true;
        var invalid = EnsembleAdmissionEvaluator.Evaluate(calibration, acceptance, models, Now, .75, 0, _ => { reserved = true; return null; });
        Assert.False(invalid.Accepted);
        Assert.Equal("InvalidChoicePrediction", invalid.Reason);
        Assert.Equal(accepted.Candidate, invalid.Candidate);
        Assert.True(reserved);
        Assert.Equal(acceptance.Select(row => row.ObservationId).Order(), invalid.ExaminedObservationIds.Order());
    }

    private static IScoringStrategy Predictor(Func<CandidateFeatures, double> score)
    {
        var mock = new Mock<IScoringStrategy>();
        mock.Setup(strategy => strategy.Score(It.IsAny<CandidateFeatures>())).Returns((CandidateFeatures features) => score(features));
        return mock.Object;
    }

    private static double ContextualRanking(CandidateFeatures features)
        => (features.GenreSimilarity > .5) == (features.CombinedCriticScore > .5) ? .9 : .1;
}
