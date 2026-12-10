using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>
///     Tests for TrainingExample: ComputeEffectiveWeight(), ComputeTemporalWeight(), Label/SampleWeight clamping, and temporal decay constants.
/// </summary>
public sealed class TrainingExampleTests
{
    [Fact]
    public void OutcomeDecayDoesNotRewriteOriginalPredictionOrUncertifiedFeatureClock()
    {
        var now = DateTime.UtcNow;
        var prediction = now.AddDays(-180);
        var original = new TrainingExample
        {
            Features = new CandidateFeatures { GenreSimilarity = .7 }, Label = .9,
            GeneratedAtUtc = prediction, PredictionAtUtc = prediction, OutcomeAtUtc = now.AddDays(-90)
        };
        Assert.Equal(.5, original.ComputeTemporalWeight(now), 12);
        var uncertified = original.WithUncertifiedCompletion();
        Assert.Equal(prediction, original.GeneratedAtUtc);
        Assert.Equal(prediction, uncertified.GeneratedAtUtc);
        Assert.Equal(prediction, uncertified.PredictionAtUtc);
        Assert.Null(uncertified.OutcomeAtUtc);
        Assert.True(uncertified.HasUnknownOutcomeAge);
        Assert.Equal(.25, uncertified.ComputeTemporalWeight(now.AddYears(10)));
        Assert.Equal(original.Features.ToVector(), uncertified.Features.ToVector());
        Assert.False(uncertified.HasRecommendationUtilityProof);
        Assert.Null(uncertified.Choice);
        Assert.Null(uncertified.FittingOpportunity);
    }

    [Fact]
    public void UnknownAgePreferenceKeepsConservativeFittingWeightWithoutInventingOutcomeDate()
    {
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(), Label = .8, SampleWeight = .7,
            GeneratedAtUtc = DateTime.UtcNow.AddYears(-10), HasUnknownOutcomeAge = true
        };
        Assert.Equal(.175, example.ComputeEffectiveWeight());
        Assert.Equal(.175, example.Copy().ComputeEffectiveWeight(DateTime.UtcNow.AddYears(10)));
        Assert.Null(example.OutcomeAtUtc);
        Assert.Equal(0, example.CompletionProofVersion);
        Assert.False(example.HasRecommendationUtilityProof);
        Assert.Null(example.Choice);
    }

    [Theory]
    [InlineData(PredictionOrigin.Unknown)]
    [InlineData(PredictionOrigin.Library)]
    [InlineData(PredictionOrigin.SeerrPersonal)]
    [InlineData(PredictionOrigin.TraktPersonal)]
    [InlineData(PredictionOrigin.TraktTrending)]
    public void DetachedCopiesAndIdentityBindingsPreserveOriginAndIndependentClocks(PredictionOrigin origin)
    {
        var outcome = DateTime.UtcNow.AddDays(-30);
        var prediction = outcome.AddDays(-1);
        var original = new TrainingExample { Features = new CandidateFeatures { GenreSimilarity = .7 }, Label = .9,
            GeneratedAtUtc = outcome, PredictionAtUtc = prediction, OutcomeAtUtc = outcome, PredictionOrigin = origin };
        var copy = original.Copy();
        var bound = original.WithObservationBinding(Guid.NewGuid(), [original.ObservationId], false);
        foreach (var detached in new[] { copy, bound })
        {
            Assert.Equal(origin, detached.PredictionOrigin);
            Assert.Equal(prediction, detached.PredictionAtUtc);
            Assert.Equal(outcome, detached.OutcomeAtUtc);
            Assert.Equal(outcome, detached.GeneratedAtUtc);
            Assert.NotSame(original.Features, detached.Features);
        }

        copy.PredictionOrigin = PredictionOrigin.Unknown;
        copy.Features.GenreSimilarity = .1;
        Assert.Equal(origin, original.PredictionOrigin);
        Assert.Equal(.7, original.Features.GenreSimilarity);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<TrainingExample>("{\"Features\":{}}")!;
        Assert.Equal(PredictionOrigin.Unknown, legacy.PredictionOrigin);
        Assert.Null(legacy.OutcomeAtUtc);
        Assert.Null(legacy.PredictionAtUtc);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    [InlineData(-1, true)]
    [InlineData(555, false)]
    [InlineData(555, true)]
    public void TitleObservationIdentity_PreservesMovieTvNamespacesAndUnknownProviderFallback(int tmdbId, bool isSeries)
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();

        var actual = TrainingExample.CreateTitleObservationId(user, item, tmdbId, isSeries);

        if (tmdbId <= 0)
        {
            Assert.Equal(TrainingExample.CreateLibraryObservationId(user, item), actual);
            return;
        }

        var mediaType = isSeries ? "tv" : "movie";
        Assert.Equal(TrainingExample.CreateProviderObservationId(user, tmdbId, mediaType), actual);
        Assert.Equal(actual, TrainingExample.CreateTitleObservationId(user, Guid.NewGuid(), tmdbId, isSeries));
    }

    // Constants Verification

    [Fact]
    public void TemporalDecayHalfLifeDays_Is90()
    {
        Assert.Equal(90.0, TrainingExample.TemporalDecayHalfLifeDays);
    }

    [Fact]
    public void TemporalDecayConstant_IsLn2OverHalfLife()
    {
        var expected = Math.Log(2.0) / 90.0;
        Assert.Equal(expected, TrainingExample.TemporalDecayConstant, 12);
    }

    // Label Clamping Tests

    [Fact]
    public void Label_DefaultIsZero()
    {
        var example = new TrainingExample { Features = new CandidateFeatures() };
        Assert.Equal(0.0, example.Label);
    }

    [Theory]
    [InlineData(-0.5, 0.0)]
    [InlineData(1.5, 1.0)]
    [InlineData(0.75, 0.75)]
    [InlineData(double.NaN, 0.0)]
    [InlineData(double.PositiveInfinity, 0.0)]
    [InlineData(double.NegativeInfinity, 0.0)]
    public void Label_Clamps(double input, double expected)
    {
        var example = new TrainingExample { Features = new CandidateFeatures(), Label = input };
        Assert.Equal(expected, example.Label);
    }

    // SampleWeight Clamping Tests

    [Fact]
    public void SampleWeight_DefaultIsOne()
    {
        var example = new TrainingExample { Features = new CandidateFeatures() };
        Assert.Equal(1.0, example.SampleWeight);
    }

    [Theory]
    [InlineData(-0.5, 0.0)]
    [InlineData(2.0, 1.0)]
    [InlineData(0.6, 0.6)]
    [InlineData(double.NaN, 0.0)]
    [InlineData(double.PositiveInfinity, 0.0)]
    [InlineData(double.NegativeInfinity, 0.0)]
    public void SampleWeight_Clamps(double input, double expected)
    {
        var example = new TrainingExample { Features = new CandidateFeatures(), SampleWeight = input };
        Assert.Equal(expected, example.SampleWeight);
    }

    // ComputeTemporalWeight Tests

    [Fact]
    public void ComputeTemporalWeight_BrandNew_ReturnsOne()
    {
        var now = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = now
        };

        var weight = example.ComputeTemporalWeight(now);
        Assert.Equal(1.0, weight, 10);
    }

    [Fact]
    public void ComputeTemporalWeight_FutureExample_ReturnsOne()
    {
        // Example generated in the future relative to reference -> ageDays <= 0 -> 1.0
        var reference = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = reference.AddDays(10)
        };

        var weight = example.ComputeTemporalWeight(reference);
        Assert.Equal(1.0, weight, 10);
    }

    [Fact]
    public void ComputeTemporalWeight_AtHalfLife_ReturnsHalf()
    {
        var reference = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = reference.AddDays(-90) // exactly one half-life
        };

        var weight = example.ComputeTemporalWeight(reference);
        Assert.Equal(0.5, weight, 4);
    }

    [Fact]
    public void ComputeTemporalWeight_TwoHalfLives_ReturnsQuarter()
    {
        var reference = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = reference.AddDays(-180) // two half-lives
        };

        var weight = example.ComputeTemporalWeight(reference);
        Assert.Equal(0.25, weight, 4);
    }

    [Fact]
    public void ComputeTemporalWeight_VeryOld_ApproachesZero()
    {
        var reference = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = reference.AddDays(-900) // 10 half-lives
        };

        var weight = example.ComputeTemporalWeight(reference);
        Assert.True(weight < 0.001, $"Very old example should have near-zero weight, got {weight}");
        Assert.True(weight > 0.0, "Weight should never be exactly zero");
    }

    [Fact]
    public void ComputeTemporalWeight_WithoutReference_UsesUtcNow()
    {
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = DateTime.UtcNow.AddDays(-1)
        };

        // Should not throw and should return a reasonable value
        var weight = example.ComputeTemporalWeight();
        Assert.InRange(weight, 0.99, 1.0); // 1 day old -> very close to 1.0
    }

    [Fact]
    public void ComputeTemporalWeight_DecaysMonotonically()
    {
        var reference = DateTime.UtcNow;
        var weights = new double[5];

        for (var i = 0; i < 5; i++)
        {
            var example = new TrainingExample
            {
                Features = new CandidateFeatures(),
                GeneratedAtUtc = reference.AddDays(-i * 30.0) // 0, 30, 60, 90, 120 days
            };
            weights[i] = example.ComputeTemporalWeight(reference);
        }

        // Each subsequent weight should be strictly less than the previous
        for (var i = 1; i < weights.Length; i++)
        {
            Assert.True(weights[i] < weights[i - 1],
                $"Weight at {i * 30} days ({weights[i]:F6}) should be less than at {(i - 1) * 30} days ({weights[i - 1]:F6})");
        }
    }

    // ComputeEffectiveWeight Tests

    [Fact]
    public void ComputeEffectiveWeight_FullWeight_BrandNew_ReturnsOne()
    {
        var now = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            SampleWeight = 1.0,
            GeneratedAtUtc = now
        };

        var effective = example.ComputeEffectiveWeight(now);
        Assert.Equal(1.0, effective, 10);
    }

    [Fact]
    public void ComputeEffectiveWeight_HalfSampleWeight_BrandNew_ReturnsHalf()
    {
        var now = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            SampleWeight = 0.5,
            GeneratedAtUtc = now
        };

        var effective = example.ComputeEffectiveWeight(now);
        Assert.Equal(0.5, effective, 10);
    }

    [Fact]
    public void ComputeEffectiveWeight_FullWeight_AtHalfLife_ReturnsHalf()
    {
        var reference = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            SampleWeight = 1.0,
            GeneratedAtUtc = reference.AddDays(-90)
        };

        var effective = example.ComputeEffectiveWeight(reference);
        Assert.Equal(0.5, effective, 4);
    }

    [Fact]
    public void ComputeEffectiveWeight_HalfSampleWeight_AtHalfLife_ReturnsQuarter()
    {
        var reference = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            SampleWeight = 0.5,
            GeneratedAtUtc = reference.AddDays(-90)
        };

        var effective = example.ComputeEffectiveWeight(reference);
        Assert.Equal(0.25, effective, 4);
    }

    [Fact]
    public void ComputeEffectiveWeight_ZeroSampleWeight_ReturnsZero()
    {
        var now = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            SampleWeight = 0.0,
            GeneratedAtUtc = now
        };

        var effective = example.ComputeEffectiveWeight(now);
        Assert.Equal(0.0, effective, 10);
    }

    [Fact]
    public void ComputeEffectiveWeight_WithoutReference_UsesUtcNow()
    {
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            SampleWeight = 0.8,
            GeneratedAtUtc = DateTime.UtcNow
        };

        // Should not throw and should return a reasonable value
        var effective = example.ComputeEffectiveWeight();
        Assert.InRange(effective, 0.79, 0.81);
    }

    [Fact]
    public void ComputeEffectiveWeight_IsSampleWeightTimesTemporalWeight()
    {
        var reference = DateTime.UtcNow;
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            SampleWeight = 0.7,
            GeneratedAtUtc = reference.AddDays(-45)
        };

        var temporal = example.ComputeTemporalWeight(reference);
        var effective = example.ComputeEffectiveWeight(reference);

        Assert.Equal(0.7 * temporal, effective, 10);
    }

    // GeneratedAtUtc Tests

    [Fact]
    public void GeneratedAtUtc_DefaultsToApproximatelyNow()
    {
        var before = DateTime.UtcNow;
        var example = new TrainingExample { Features = new CandidateFeatures() };
        var after = DateTime.UtcNow;

        Assert.InRange(example.GeneratedAtUtc, before, after.AddSeconds(1));
    }

    [Fact]
    public void GeneratedAtUtc_CanBeSetExplicitly()
    {
        var timestamp = new DateTime(2024, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var example = new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = timestamp
        };

        Assert.Equal(timestamp, example.GeneratedAtUtc);
    }
}
