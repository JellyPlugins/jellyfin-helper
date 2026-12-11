using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>
///     Load/save robustness for LearnedScoringStrategy: oversized-file guard, corrupt/NaN weights, mismatched or versioned standardization stats, and I/O failures on both the read and the write path.
/// </summary>
public sealed class LearnedScoringStrategyRobustnessTests : IDisposable
{
    private readonly string _tempDir;

    public LearnedScoringStrategyRobustnessTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), $"learned_robust_{Guid.NewGuid():N}");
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
    }

    [Fact]
    public void TryLoadWeights_OversizedFile_SkipsLoadAndKeepsDefaults()
    {
        // A weights file over the 5 MB ceiling must not be read into memory at all - the guard exists to stop a corrupted/replaced huge file from becoming a DoS.
        var weightsPath = Path.Join(_tempDir, "PRIVATE_OVERSIZE_SENTINEL_ml_weights_11111111222233334444555555555555.json");
        using (var fs = new FileStream(weightsPath, FileMode.CreateNew))
        {
            fs.SetLength((5 * 1024 * 1024) + 1);
        }

        var logger = TestMockFactory.CreateLogger();
        var strategy = new LearnedScoringStrategy(weightsPath, logger.Object);

        Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
        VerifyWarning(logger, "Skipping load");
        Assert.Equal((5 * 1024 * 1024) + 1, new FileInfo(weightsPath).Length);
        Assert.All(logger.Invocations.Where(call => call.Method.Name == nameof(ILogger.Log)), call =>
        {
            Assert.Null(call.Arguments[3]);
            Assert.DoesNotContain("PRIVATE_OVERSIZE_SENTINEL", Assert.IsType<string>(Assert.IsType<object>(call.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
            Assert.DoesNotContain(_tempDir, Assert.IsType<string>(Assert.IsType<object>(call.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("""{"Version":6,"Weights":null,"Bias":0.9}""")]
    [InlineData("""{"Version":6,"Bias":0.9}""")]
    [InlineData("""{"Version":6,"Weights":[],"Bias":0.9}""")]
    [InlineData("""{"Version":6,"Weights":[1],"Bias":0.9}""")]
    public void MissingOrMalformedWeightArraysFailClosedWithoutRewritingTheParameterFile(string json)
    {
        var path = Path.Join(_tempDir, "missing-weights.json");
        File.WriteAllText(path, json);
        var before = File.ReadAllBytes(path);
        var strategy = new LearnedScoringStrategy(path);
        Assert.False(strategy.HasOwnWeights);
        Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.True(double.IsFinite(strategy.Score(new CandidateFeatures { GenreSimilarity = .7 })));
    }

    [Fact]
    public void ValidLegacyClampFallbackPreservesEveryLoadedWeightInsteadOfProjectingLargeCoordinates()
    {
        var path = Path.Join(_tempDir, "large-weights.json");
        var weights = new double[CandidateFeatures.FeatureCount];
        weights[0] = 4.5;
        weights[1] = -7;
        File.WriteAllText(path, JsonSerializer.Serialize(new LearnedScoringStrategy.WeightsData
        {
            Version = 6, TrainingGeneration = 6, Weights = weights, Bias = .75
        }));
        var before = File.ReadAllBytes(path);
        var strategy = new LearnedScoringStrategy(path);
        Assert.True(strategy.HasOwnWeights);
        Assert.Equal(weights, strategy.GetCurrentWeights());
        var limits = (double[])typeof(LearnedScoringStrategy).GetField("_weightLimits", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(strategy)!;
        Assert.Equal(weights.Select(weight => Math.Max(2, Math.Abs(weight))), limits);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void TryLoadWeights_NaNInWeights_DiscardsAndResetsToDefaults()
    {
        // A structurally-valid file whose first weight is corrupted to NaN must never load into the model - a NaN weight would silently poison every score.
        var weightsPath = Path.Join(_tempDir, "nan_weight.json");
        var seed = new LearnedScoringStrategy(weightsPath);
        Assert.True(seed.Train(GenerateExamples(25)));

        var json = File.ReadAllText(weightsPath);
        var corrupted = System.Text.RegularExpressions.Regex.Replace(
            json,
            @"""Weights""\s*:\s*\[([^,\]]+)",
            m => m.Value.Replace(m.Groups[1].Value, "NaN"),
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(2));
        File.WriteAllText(weightsPath, corrupted);

        var logger = TestMockFactory.CreateLogger();
        var strategy = new LearnedScoringStrategy(weightsPath, logger.Object);

        Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
        var score = strategy.Score(new CandidateFeatures { GenreSimilarity = 0.7 });
        Assert.True(double.IsFinite(score));
        Assert.InRange(score, 0.0, 1.0);
        VerifyWarning(logger, "LearnedScoringStrategy");
    }

    [Fact]
    public void TryLoadWeights_MeansPresentButStdDevsNull_DiscardsWeightsAndStats()
    {
        // Standardization stats must be all-or-nothing: means present but stddevs null means the persisted weights (trained in standardized space) cannot be safely reused.
        var weightsPath = Path.Join(_tempDir, "half_stats.json");
        var data = new LearnedScoringStrategy.WeightsData
        {
            Weights = DefaultWeights.CreateWeightArray(),
            Bias = DefaultWeights.Bias,
            FeatureMeans = new double[CandidateFeatures.FeatureCount],
            FeatureStdDevs = null,
            TrainingGeneration = 7,
            Version = LearnedScoringStrategy.CurrentWeightsVersion
        };
        File.WriteAllText(weightsPath, JsonSerializer.Serialize(data));

        var logger = TestMockFactory.CreateLogger();
        var strategy = new LearnedScoringStrategy(weightsPath, logger.Object);

        Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
        VerifyWarning(logger, "mismatched standardization stats");
    }

    [Fact]
    public void TryLoadWeights_VersionMismatch_DiscardsPersistedWeights()
    {
        // A file from an older schema version must be discarded even if its weight array is the
        // right length - the version bump signals incompatible weight semantics.
        var weightsPath = Path.Join(_tempDir, "old_version.json");
        var data = new LearnedScoringStrategy.WeightsData
        {
            Weights = DefaultWeights.CreateWeightArray(),
            Bias = 0.99,
            TrainingGeneration = 3,
            Version = LearnedScoringStrategy.CurrentWeightsVersion - 1
        };
        File.WriteAllText(weightsPath, JsonSerializer.Serialize(data));

        var logger = TestMockFactory.CreateLogger();
        var strategy = new LearnedScoringStrategy(weightsPath, logger.Object);

        Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
        VerifyWarning(logger, "Discarding persisted weights");
    }

    [Fact]
    public void CurrentWeightsVersion_IsV6()
    {
        // V6 requires the complete shared feature schema and title-isolated fitting.
        // The feature slots and default weights remain unchanged; shape validation is insufficient.
        Assert.Equal(6, LearnedScoringStrategy.CurrentWeightsVersion);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void IntactV5WeightsReportExpectedReplacementWithoutWarningsOrFileChanges(bool normalized, bool limits)
    {
        var data = LegacyWeights();
        if (normalized)
        {
            data.FeatureMeans = new double[38];
            data.FeatureStdDevs = Enumerable.Repeat(1.0, 38).ToArray();
        }

        if (limits)
        {
            data.WeightLimits = Enumerable.Repeat(2.0, 38).ToArray();
            data.BiasLimit = 1.0;
        }

        var logger = TestMockFactory.CreateLogger();
        AssertLegacyFileIsRetained(JsonSerializer.Serialize(data), logger);
        VerifyLogLevel(logger, LogLevel.Information, "Expected schema replacement", Times.Once());
        VerifyLogLevel(logger, LogLevel.Warning, string.Empty, Times.Never());
    }

    [Fact]
    public void OmittedLegacyInputPolicyStillReportsExpectedReplacement()
    {
        var node = Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(LegacyWeights()));
        node.Remove("ModelInputPolicyVersion");
        var logger = TestMockFactory.CreateLogger();
        AssertLegacyFileIsRetained(node.ToJsonString(), logger);
        VerifyLogLevel(logger, LogLevel.Information, "Expected schema replacement", Times.Once());
        VerifyLogLevel(logger, LogLevel.Warning, string.Empty, Times.Never());
    }

    [Theory]
    [InlineData("Version", "7")]
    [InlineData("Version", "4")]
    [InlineData("ModelInputPolicyVersion", "99")]
    [InlineData("ModelInputPolicyVersion", "1")]
    [InlineData("Weights", "null")]
    [InlineData("Weights", "[0.1]")]
    [InlineData("Bias", "1e400")]
    [InlineData("TrainingGeneration", "0")]
    [InlineData("TrainingGeneration", "-1")]
    [InlineData("FeatureMeans", "[0]")]
    [InlineData("FeatureStdDevs", "[1]")]
    [InlineData("ImputationMeans", "[0]")]
    [InlineData("WeightLimits", "[2]")]
    [InlineData("BiasLimit", "1")]
    public void UnknownOrDamagedLegacyParametersStillWarn(string field, string replacement)
    {
        var node = Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(LegacyWeights()));
        node[field] = JsonNode.Parse(replacement);
        var logger = TestMockFactory.CreateLogger();
        AssertLegacyFileIsRetained(node.ToJsonString(), logger);
        VerifyWarning(logger, "Discarding persisted weights");
        VerifyLogLevel(logger, LogLevel.Information, "Expected schema replacement", Times.Never());
    }

    [Theory]
    [InlineData("WeightLimits")]
    [InlineData("BiasLimit")]
    public void LegacyClampPairsCannotBePartiallyRemoved(string missing)
    {
        var other = missing == "WeightLimits" ? "BiasLimit" : "WeightLimits";
        var weights = LegacyWeights();
        weights.WeightLimits = Enumerable.Repeat(2.0, 38).ToArray();
        weights.BiasLimit = 1.0;
        var node = Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(weights));
        Assert.True(node.Remove(missing));
        Assert.NotNull(node[other]);
        var logger = TestMockFactory.CreateLogger();
        AssertLegacyFileIsRetained(node.ToJsonString(), logger);
        VerifyWarning(logger, "Discarding persisted weights");
        VerifyLogLevel(logger, LogLevel.Information, "Expected schema replacement", Times.Never());
    }

    [Theory]
    [InlineData("Version")]
    [InlineData("Weights")]
    [InlineData("Bias")]
    [InlineData("TrainingGeneration")]
    public void MissingOrDuplicateRequiredLegacyFieldsAreNotReportedAsAnIntactSchema(string field)
    {
        var node = Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(LegacyWeights()));
        var duplicate = node.ToJsonString().Insert(1, $"\"{field}\":{node[field]!.ToJsonString()},");
        var logger = TestMockFactory.CreateLogger();
        AssertLegacyFileIsRetained(duplicate, logger);
        Assert.True(node.Remove(field));
        AssertLegacyFileIsRetained(node.ToJsonString(), logger);
        VerifyLogLevel(logger, LogLevel.Warning, "Discarding persisted weights", Times.Exactly(2));
        VerifyLogLevel(logger, LogLevel.Information, "Expected schema replacement", Times.Never());
    }

    [Theory]
    [InlineData("Weights", "1e400")]
    [InlineData("FeatureMeans", "1e400")]
    [InlineData("FeatureStdDevs", "1e400")]
    [InlineData("FeatureStdDevs", "-1")]
    [InlineData("ImputationMeans", "1e400")]
    [InlineData("WeightLimits", "1e400")]
    [InlineData("WeightLimits", "0")]
    [InlineData("WeightLimits", "-1")]
    [InlineData("WeightLimits", "0.05")]
    [InlineData("BiasLimit", "1e400")]
    [InlineData("BiasLimit", "0.1")]
    public void DamagedLegacyNormalizationAndClampEnvelopesStillWarn(string field, string replacement)
    {
        var data = LegacyWeights();
        data.FeatureMeans = new double[38];
        data.FeatureStdDevs = Enumerable.Repeat(1.0, 38).ToArray();
        data.WeightLimits = Enumerable.Repeat(2.0, 38).ToArray();
        data.BiasLimit = 1.0;
        var node = Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(data));
        if (field == "BiasLimit")
        {
            node[field] = JsonNode.Parse(replacement);
        }
        else
        {
            node[field]!.AsArray()[0] = JsonNode.Parse(replacement);
        }

        var logger = TestMockFactory.CreateLogger();
        AssertLegacyFileIsRetained(node.ToJsonString(), logger);
        VerifyWarning(logger, "Discarding persisted weights");
        VerifyLogLevel(logger, LogLevel.Information, "Expected schema replacement", Times.Never());
    }

    [Fact]
    public void IntactLegacyWeightsStayUnloadedWithoutALoggerAndOnRepeatedLoads()
    {
        var path = AssertLegacyFileIsRetained(JsonSerializer.Serialize(LegacyWeights()), TestMockFactory.CreateLogger());
        var before = File.ReadAllBytes(path);
        for (var i = 0; i < 3; i++)
        {
            var strategy = new LearnedScoringStrategy(path);
            Assert.False(strategy.HasOwnWeights);
            Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
            Assert.Equal(before, File.ReadAllBytes(path));
        }
    }

    [Fact]
    public void DisablingInformationLogsDoesNotTurnAnExpectedSchemaReplacementIntoAWarning()
    {
        var logger = TestMockFactory.CreateLogger();
        logger.Setup(log => log.IsEnabled(LogLevel.Information)).Returns(false);
        AssertLegacyFileIsRetained(JsonSerializer.Serialize(LegacyWeights()), logger);
        VerifyLogLevel(logger, LogLevel.Information, string.Empty, Times.Never());
        VerifyLogLevel(logger, LogLevel.Warning, string.Empty, Times.Never());

        var unknown = LegacyWeights();
        unknown.Version = 7;
        AssertLegacyFileIsRetained(JsonSerializer.Serialize(unknown), logger);
        VerifyWarning(logger, "Discarding persisted weights");
    }

    private static LearnedScoringStrategy.WeightsData LegacyWeights() => new()
    {
        Version = 5,
        TrainingGeneration = 3,
        Weights = Enumerable.Repeat(0.1, 38).ToArray(),
        Bias = 0.2,
        ImputationMeans = new double[38]
    };

    private string AssertLegacyFileIsRetained(string json, Mock<ILogger> logger)
    {
        var path = Path.Join(_tempDir, "legacy-weights.json");
        File.WriteAllText(path, json);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var before = File.ReadAllBytes(path);
        var modifiedAt = File.GetLastWriteTimeUtc(path);
        var strategy = new LearnedScoringStrategy(path, logger.Object);
        Assert.False(strategy.HasOwnWeights);
        Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(modifiedAt, File.GetLastWriteTimeUtc(path));
        Assert.Equal(new LearnedScoringStrategy().Score(new CandidateFeatures { GenreSimilarity = 0.7 }), strategy.Score(new CandidateFeatures { GenreSimilarity = 0.7 }));
        return path;
    }

    private static void VerifyLogLevel(Mock<ILogger> logger, LogLevel level, string messagePart, Times times)
    {
        logger.Verify(log => log.Log(level, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, type) => state!.ToString()!.Contains(messagePart)),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);
    }

    [Fact]
    public void TryLoadWeights_IoErrorReadingFile_FallsBackToDefaultsAndLogs()
    {
        // The file exists but is held with an exclusive lock, so File.ReadAllText throws inside
        // the try. Construction must swallow it, log a warning, and keep default weights.
        var weightsPath = Path.Join(_tempDir, "locked.json");
        File.WriteAllText(weightsPath, "{}");

        var logger = TestMockFactory.CreateLogger();
        using (new FileStream(weightsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var strategy = new LearnedScoringStrategy(weightsPath, logger.Object);

            Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
            var score = strategy.Score(new CandidateFeatures { GenreSimilarity = 0.5 });
            Assert.InRange(score, 0.0, 1.0);
        }

        VerifyWarning(logger, "Failed to load weights");
    }

    [Fact]
    public void TrySaveWeights_ParentPathIsAFile_LogsIoErrorWithoutThrowing()
    {
        // Point the weights path under an existing regular file so Directory.CreateDirectory(dir) faults (cannot create a directory beneath a file).
        var blockingFile = Path.Join(_tempDir, "blocker");
        File.WriteAllText(blockingFile, "x");
        var weightsPath = Path.Join(blockingFile, "weights.json");

        var logger = TestMockFactory.CreateLogger();
        var strategy = new LearnedScoringStrategy(weightsPath, logger.Object);

        Assert.True(strategy.Train(GenerateExamples(25)));
        VerifyWarning(logger, "Failed to save weights");
    }

    [Fact]
    public void TryLoadWeights_InfinityInWeights_DiscardsAndResetsToDefaults()
    {
        // A structurally valid file (right length + version) whose first weight is an out-of-range magnitude deserializes to +Infinity rather than throwing a parse error.
        var weightsPath = Path.Join(_tempDir, "inf_weight.json");
        var seed = new LearnedScoringStrategy(weightsPath);
        Assert.True(seed.Train(GenerateExamples(25)));

        var json = File.ReadAllText(weightsPath);
        var corrupted = System.Text.RegularExpressions.Regex.Replace(
            json,
            @"""Weights""\s*:\s*\[([^,\]]+)",
            m => m.Value.Replace(m.Groups[1].Value, "1e400"),
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(2));
        File.WriteAllText(weightsPath, corrupted);

        var logger = TestMockFactory.CreateLogger();
        var strategy = new LearnedScoringStrategy(weightsPath, logger.Object);

        Assert.Equal(DefaultWeights.CreateWeightArray(), strategy.GetCurrentWeights());
        var score = strategy.Score(new CandidateFeatures { GenreSimilarity = 0.7 });
        Assert.True(double.IsFinite(score));
        Assert.InRange(score, 0.0, 1.0);
        VerifyWarning(logger, "NaN/Infinity");
    }

    [Fact]
    public void TrySaveWeights_InvalidPathCharacters_LogsWithoutThrowing()
    {
        // A weights path with a NUL in a directory component survives Path.GetDirectoryName but makes Directory.CreateDirectory throw ArgumentException.
        var weightsPath = Path.Join(_tempDir, "ab\0cd", "weights.json");

        var logger = TestMockFactory.CreateLogger();
        var strategy = new LearnedScoringStrategy(weightsPath, logger.Object);

        Assert.True(strategy.Train(GenerateExamples(25)));
        VerifyWarning(logger, "invalid path");
    }

    private static void VerifyWarning(Mock<ILogger> logger, string messagePart)
    {
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v!.ToString()!.Contains(messagePart)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce());
    }

    private static List<TrainingExample> GenerateExamples(int count)
    {
        var rng = new Random(42);
        var examples = new List<TrainingExample>(count);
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
                    IsSeries = rng.NextDouble() > 0.5
                },
                Label = genreSim > 0.5 ? 1.0 : 0.0
            });
        }

        return examples;
    }
}
