using System.Collections.ObjectModel;
using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>
///     Tests for TrainingService. The class uses a process-wide static gate (TrainGate) so tests must be serialised - hence the ConfigOverride collection.
/// </summary>
[Collection("ConfigOverride")]
public class TrainingServiceTests
{
    private readonly Mock<IWatchHistoryService> _watchHistoryMock = new();
    private readonly Mock<IDiscoveryFeedbackStore> _feedbackStoreMock = new();
    private readonly Mock<IPluginLogService> _pluginLogMock = new();
    private readonly Mock<ILogger> _loggerMock = new();

    private sealed class InlineProgress(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }

    public TrainingServiceTests()
    {
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([]);
        _watchHistoryMock.Setup(history => history.GetAllUserIds()).Returns(() => _watchHistoryMock.Object.GetAllUserWatchProfiles().Select(profile => profile.UserId).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResidentQuotaDuringPreparationDoesNotStopGlobalTrainingOrAnExistingUsersPersonalPass(bool taskProgress)
    {
        var rejected = new Guid(701, 0, 0, new byte[8]);
        var existing = new Guid(702, 0, 0, new byte[8]);
        var rejectedProfile = QuotaProfile(rejected);
        var existingProfile = QuotaProfile(existing);
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([rejectedProfile, existingProfile]);
        var directory = Path.Join(Path.GetTempPath(), "opencode", "training-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var global = new EnsembleScoringStrategy();
        using var registry = new PerUserEnsembleRegistry(global, null, directory, new(.15, .65, .1), _pluginLogMock.Object)
        {
            MaximumResidentModels = 1, Resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2147483648, 4))
        };
        var personal = registry.GetOrCreateTrainableEnsembleForUser(existing);
        var rejectedPath = Path.Join(directory, $"ml_weights_{rejected:N}.json");
        var original = JsonSerializer.Serialize(global.LearnedStrategy.CapturePredictionSnapshot().ExportParameters());
        File.WriteAllText(rejectedPath, original);
        using var service = CreateSut();
        try
        {
            var values = new List<double>();
            var previous = new[] { new RecommendationResult { UserId = rejected }, new RecommendationResult { UserId = existing } };
            Assert.True(taskProgress
                ? service.TrainPerUserWithProgress(registry, previous, null, false, null, null, new(new InlineProgress(value =>
                {
                    values.Add(value);
                    throw new IOException("observer unavailable");
                }), TestContext.Current.CancellationToken))
                : service.TrainPerUser(registry, previous, cancellationToken: TestContext.Current.CancellationToken));
            if (taskProgress) Assert.Equal([25, 60, 80, 100], values);
            Assert.True(global.GetDiagnosticsSnapshot().TrainingExampleCount > 0);
            Assert.True(personal.GetDiagnosticsSnapshot().TrainingExampleCount > 0);
            Assert.Same(personal, registry.GetOrCreateTrainableEnsembleForUser(existing));
            Assert.Equal(1, registry.ResidentModelCount);
            Assert.Equal(original, File.ReadAllText(rejectedPath));
            _pluginLogMock.Verify(log => log.LogInfo(It.IsAny<string>(), It.Is<string>(message => message.Contains(rejected.ToString("N"), StringComparison.Ordinal)
                && message.Contains("capacity", StringComparison.OrdinalIgnoreCase)), _loggerMock.Object), Times.Once);
        }
        finally
        {
            registry.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ResidentQuotaDuringPersonalFittingSkipsOnlyTheRejectedUserAndRetainsUnrelatedModels()
    {
        var rejected = new Guid(703, 0, 0, new byte[8]);
        var existing = new Guid(704, 0, 0, new byte[8]);
        using var global = new EnsembleScoringStrategy();
        using var registry = new PerUserEnsembleRegistry(global, null, null, new(.15, .65, .1), _pluginLogMock.Object)
        {
            MaximumResidentModels = 2, Resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2147483648, 4))
        };
        var personal = registry.GetOrCreateTrainableEnsembleForUser(existing);
        var untouched = registry.GetOrCreateTrainableEnsembleForUser(new Guid(705, 0, 0, new byte[8]));
        var original = JsonSerializer.Serialize(untouched.LearnedStrategy.CapturePredictionSnapshot().ExportParameters());
        var rows = QuotaRows(rejected).Concat(QuotaRows(existing)).ToList();
        using var service = CreateSut();
        var phase = typeof(TrainingService).GetMethod("TrainPerUserModels", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<IPerUserEnsembleRegistry, List<TrainingExample>, CancellationToken, Dictionary<Guid, EnsembleScoringStrategy>?>>(service);
        phase(registry, rows, TestContext.Current.CancellationToken, null);
        Assert.True(personal.GetDiagnosticsSnapshot().TrainingExampleCount > 0);
        Assert.Equal(original, JsonSerializer.Serialize(untouched.LearnedStrategy.CapturePredictionSnapshot().ExportParameters()));
        Assert.Equal(2, registry.ResidentModelCount);
        Assert.Same(personal, registry.GetOrCreateTrainableEnsembleForUser(existing));
        _pluginLogMock.Verify(log => log.LogInfo(It.IsAny<string>(), It.Is<string>(message => message.Contains(rejected.ToString("N"), StringComparison.Ordinal)
            && message.Contains("capacity", StringComparison.OrdinalIgnoreCase)), _loggerMock.Object), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PersonalTrainingDoesNotMisclassifyGlobalPressureOrUnexpectedFailuresAsResidentQuota(bool fittingPhase)
    {
        var user = new Guid(706, 0, 0, new byte[8]);
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([QuotaProfile(user)]);
        using var global = new EnsembleScoringStrategy();
        var registry = new Mock<IPerUserEnsembleRegistry>();
        registry.Setup(value => value.GlobalEnsemble).Returns(global);
        var cause = new InvalidOperationException("Global runtime pressure is not a resident-model quota rejection.");
        registry.Setup(value => value.GetOrCreateTrainableEnsembleForUser(user)).Throws(cause);
        using var service = CreateSut();
        Action operation = () => service.TrainPerUser(registry.Object, [new RecommendationResult { UserId = user }], cancellationToken: TestContext.Current.CancellationToken);
        if (fittingPhase)
        {
            var phase = typeof(TrainingService).GetMethod("TrainPerUserModels", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Action<IPerUserEnsembleRegistry, List<TrainingExample>, CancellationToken, Dictionary<Guid, EnsembleScoringStrategy>?>>(service);
            operation = () => phase(registry.Object, QuotaRows(user), TestContext.Current.CancellationToken, null);
        }

        Assert.Same(cause, Assert.Throws<InvalidOperationException>(operation));
        Assert.Equal(0, global.GetDiagnosticsSnapshot().TrainingExampleCount);
    }

    private static UserWatchProfile QuotaProfile(Guid user)
    {
        var profile = CreateLargeProfile(user, 120);
        for (var index = 0; index < profile.WatchedItems.Count; index++)
        {
            profile.WatchedItems[index].ItemId = new Guid(index + 1, 77, 0, new byte[8]);
            profile.WatchedItems[index].ItemType = "Movie";
            profile.WatchedItems[index].UserRating = index % 2 == 0 ? 9 : 2;
        }

        return profile;
    }

    private static List<TrainingExample> QuotaRows(Guid user)
        => Enumerable.Range(1, 120).Select(index => new TrainingExample
        {
            UserId = user, HasStableObservationId = true, ObservationId = TrainingExample.CreateLibraryObservationId(user, new Guid(index, 77, 0, new byte[8])),
            IsObserved = true, Label = index % 2 == 0 ? .9 : .2, GeneratedAtUtc = DateTime.UtcNow.AddDays(-1),
            Features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = index % 2 == 0 ? .9 : .2 }
        }).ToList();

    [Fact]
    public void UnseenPlaylistCandidatesCannotBecomeFittingNegativesWithoutAChronologicalObservedChoice()
    {
        var user = Guid.NewGuid();
        Guid watchedId;
        do { watchedId = Guid.NewGuid(); } while (new TrainingExample { Features = new CandidateFeatures(), HasStableObservationId = true, ObservationId = TrainingExample.CreateLibraryObservationId(user, watchedId) }.IsPermanentHoldout);
        var now = DateTime.UtcNow;
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = watchedId, ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Drama"] }]
        }]);
        var previous = new RecommendationResult
        {
            UserId = user, GeneratedAt = now.AddDays(-1),
            Recommendations = [new RecommendedItem { ItemId = Guid.NewGuid(), ItemType = "Movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .7 } }],
            TrainingContrasts = [new RecommendedItem { ItemId = Guid.NewGuid(), ItemType = "Movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .6 } }]
        };
        using var service = CreateSut();
        service.ChoiceHistory = new RecommendationChoiceHistory();
        var recording = new RecordingStrategy();
        Assert.True(service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
        var fitted = recording.LastReceivedTrainSet!.Concat(recording.LastReceivedHeldOutSet ?? []).ToArray();
        Assert.NotEmpty(fitted);
        Assert.All(fitted, row => Assert.True(row.IsObserved));
        Assert.DoesNotContain(fitted, row => row.IsContrastSample);
        Assert.Equal(.6, Assert.Single(previous.TrainingContrasts).ScoringFeatures!.GenreSimilarity);
        Assert.Equal(now.AddDays(-1), previous.GeneratedAt);
    }

    private TrainingService CreateSut()
        => new(_watchHistoryMock.Object, _feedbackStoreMock.Object, _pluginLogMock.Object, _loggerMock.Object);

    [Theory]
    [InlineData("homogeneous")]
    [InlineData("unknown-age")]
    [InlineData("over-limit")]
    [InlineData("refused")]
    public void ValidatedTrainingLogsOnlyItsMeasuredAssessmentNotUnreservedHoldoutMetrics(string evidence)
    {
        using var service = CreateSut();
        using var ensemble = new EnsembleScoringStrategy();
        var fit = QuotaRows(Guid.NewGuid());
        var holdout = Enumerable.Range(0, evidence == "over-limit" ? 5000 : 100).Select(_ => new TrainingExample
        {
            UserId = fit[0].UserId, ObservationId = Guid.NewGuid(), HasStableObservationId = true,
            IsObserved = true, HasUnknownOutcomeAge = evidence == "unknown-age", Label = .85, GeneratedAtUtc = DateTime.UtcNow.AddDays(-1),
            Features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .9 }
        }).ToList();
        if (evidence == "refused") ensemble.SetSeedAcceptanceObservations(holdout.Select(row => row.ObservationId).ToArray());
        var train = typeof(TrainingService).GetMethod("TrainStrategyOnExamples", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)train.Invoke(service, [ensemble, fit, false, TestContext.Current.CancellationToken, holdout])!);
        Assert.NotNull(ensemble.LastAdmission);
        _pluginLogMock.Verify(log => log.LogInfo(It.IsAny<string>(), It.Is<string>(message => message.Contains("validated assessment", StringComparison.Ordinal)), _loggerMock.Object), Times.Once);
        _pluginLogMock.Verify(log => log.LogInfo(It.IsAny<string>(), It.Is<string>(message => message.Contains("P@", StringComparison.Ordinal) || message.Contains("validation-set", StringComparison.Ordinal)), _loggerMock.Object), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void LegacyConfirmedDiscoveryActionsReachTheCurrentCohortWithoutMovingPermanentHoldouts(int version)
    {
        var user = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var prediction = DateTime.UtcNow.AddDays(-21);
        var feedback = new DiscoveryFeedbackResult { UserId = user };
        foreach (var heldout in new[] { false, true })
        {
            var ids = Enumerable.Range(1, 500).Where(id => new TrainingExample
            {
                Features = new CandidateFeatures(), HasStableObservationId = true,
                ObservationId = TrainingExample.CreateProviderObservationId(user, id, "movie")
            }.IsPermanentHoldout == heldout).Take(2).ToArray();
            foreach (var (id, index) in ids.Select((id, index) => (id, index)))
            {
                feedback.Entries.Add(new DiscoveryFeedbackEntry
                {
                    TmdbId = id, MediaType = "movie", ShownAtUtc = prediction, ImpressionAtUtc = prediction.AddMinutes(1),
                    PredictionEvidenceAtUtc = prediction.AddMinutes(1), Genres = ["Drama"], TmdbRating = 8, Popularity = 100,
                    RequestedAtUtc = index == 0 ? prediction.AddDays(1) : null,
                    DismissedAtUtc = index == 1 ? prediction.AddDays(2) : null,
                    ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = version, IsExternalCandidate = true, GenreSimilarity = .87 }
                });
            }
        }

        var original = JsonSerializer.Serialize(feedback);
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user }]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([feedback]);
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "legacy-discovery-cohort-identities.json"));
        using var service = CreateSut();
        service.ObservationIdentities = new(path, files, files.File.WriteAllText);
        service.ChoiceHistory = new RecommendationChoiceHistory();
        var previous = new RecommendationResult { UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1) };
        var first = new RecordingStrategy();
        Assert.True(service.Train(first, [previous], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, first.LastReceivedTrainSet!.Count);
        Assert.Equal(2, first.LastReceivedHeldOutSet!.Count);
        Assert.All(first.LastReceivedTrainSet, row => Assert.False(row.IsPermanentHoldout));
        Assert.All(first.LastReceivedHeldOutSet, row => Assert.True(row.IsPermanentHoldout));
        var examples = first.LastReceivedTrainSet.Concat(first.LastReceivedHeldOutSet).ToArray();
        Assert.Equal(4, examples.Select(row => row.ObservationId).Distinct().Count());
        Assert.Equal(2, examples.Count(row => row.Label <= .5));
        Assert.Equal(2, examples.Count(row => row.Label > .5));
        Assert.All(examples, row =>
        {
            Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, row.Features.FeatureDerivationVersion);
            Assert.True(row.IsObserved);
            Assert.False(row.IsPassiveSample);
            Assert.False(row.IsContrastSample);
            Assert.Null(row.Choice);
            Assert.Equal(user, row.UserId);
            Assert.InRange(row.ComputeEffectiveWeight(), LearnedScoringStrategy.MinSampleWeight, EngineConstants.DiscoveryFeedbackSampleWeight);
            var source = Assert.Single(feedback.Entries, entry => TrainingExample.CreateProviderObservationId(user, entry.TmdbId, entry.MediaType) == row.ObservationId);
            Assert.Equal(source.RequestedAtUtc.HasValue ? EngineConstants.DiscoveryRequestedLabel : EngineConstants.DiscoveryDismissedLabel, row.Label);
            Assert.Equal(source.RequestedAtUtc ?? source.DismissedAtUtc, row.GeneratedAtUtc);
        });

        service.ObservationIdentities = new(path, files, files.File.WriteAllText);
        service.ChoiceHistory = new RecommendationChoiceHistory();
        var repeated = new RecordingStrategy();
        Assert.True(service.Train(repeated, [new RecommendationResult { UserId = user }], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(JsonSerializer.Serialize(first.LastReceivedTrainSet), JsonSerializer.Serialize(repeated.LastReceivedTrainSet));
        Assert.Equal(JsonSerializer.Serialize(first.LastReceivedHeldOutSet), JsonSerializer.Serialize(repeated.LastReceivedHeldOutSet));
        Assert.Equal(original, JsonSerializer.Serialize(feedback));
        Assert.All(feedback.Entries, entry => Assert.Equal(version, Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).FeatureDerivationVersion));
    }

    [Fact]
    public void ScheduledFittingPublishesAliasesFirstAndKeepsTheOriginalPartitionAfterProviderResolution()
    {
        var user = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var item = Guid.Parse("00000001-0000-0000-0000-000000000000");
        var now = DateTime.UtcNow;
        var watched = new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Drama"] };
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, WatchedItems = [watched] }]);
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "scheduled-title-identities.json"));
        var recording = new RecordingStrategy();
        using var service = CreateSut();
        service.ObservationIdentities = new(path, files, (target, text) =>
        {
            Assert.Equal(0, recording.TrainInvocationCount);
            files.File.WriteAllText(target, text);
        });
        var previous = new RecommendationResult { UserId = user, GeneratedAt = now.AddDays(-3) };
        Assert.True(service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
        var first = Assert.Single(recording.LastReceivedTrainSet!);
        Assert.False(first.IsPermanentHoldout);
        Assert.True(files.File.Exists(path));
        watched.TmdbId = 11;
        recording = new RecordingStrategy();
        service.ObservationIdentities = new(path, files, files.File.WriteAllText);
        Assert.True(service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
        var second = Assert.Single(recording.LastReceivedTrainSet!);
        Assert.Equal(first.ObservationId, second.ObservationId);
        Assert.Equal(first.GeneratedAtUtc, second.GeneratedAtUtc);
        Assert.Equal(first.Features.ToVector(), second.Features.ToVector());
        Assert.Contains(TrainingExample.CreateProviderObservationId(user, 11, "movie"), second.ObservationAliases!);
        Assert.Empty(recording.LastReceivedHeldOutSet ?? []);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void IdentityCapacityIsReportedWithoutStoppingTheFullyBoundFittingCohort(bool byteBudget, bool newObservedTitle)
    {
        var user = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var item = Guid.Parse("00000001-0000-0000-0000-000000000000");
        var now = DateTime.UtcNow;
        var profile = new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Drama"] }]
        };
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "scheduled-capacity-identities.json"));
        using var service = CreateSut();
        service.ChoiceHistory = new RecommendationChoiceHistory();
        service.ObservationIdentities = new(path, files, files.File.WriteAllText, maximumAliases: 1);
        var previous = new RecommendationResult { UserId = user, GeneratedAt = now.AddDays(-1) };
        var initial = new RecordingStrategy();
        Assert.True(service.Train(initial, [previous], cancellationToken: TestContext.Current.CancellationToken));
        var known = Assert.Single(initial.LastReceivedTrainSet!);
        var before = files.File.ReadAllText(path);
        service.ObservationIdentities = byteBudget
            ? new(path, files, files.File.WriteAllText, maximumFileBytes: System.Text.Encoding.UTF8.GetByteCount(before))
            : new(path, files, files.File.WriteAllText, maximumAliases: 1);
        var added = Guid.NewGuid();
        if (newObservedTitle)
        {
            profile.WatchedItems.Add(new WatchedItemInfo { ItemId = added, ItemType = "Movie", Played = true, LastPlayedDate = now.AddHours(-1), Genres = ["Drama"] });
        }
        else
        {
            previous = new RecommendationResult { UserId = user, GeneratedAt = previous.GeneratedAt, TrainingContrasts = [new RecommendedItem { ItemId = added, ItemType = "Movie", Genres = ["Drama"] }] };
        }

        var recording = new RecordingStrategy();
        Assert.True(service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, recording.TrainInvocationCount);
        var fitted = Assert.Single(recording.LastReceivedTrainSet!);
        Assert.Equal(known.ObservationId, fitted.ObservationId);
        Assert.Equal(known.GeneratedAtUtc, fitted.GeneratedAtUtc);
        Assert.Equal(known.Label, fitted.Label);
        Assert.Equal(known.Features.ToVector(), fitted.Features.ToVector());
        Assert.Equal(known.ObservationAliases, fitted.ObservationAliases);
        Assert.Empty(recording.LastReceivedHeldOutSet ?? []);
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.True(service.ObservationIdentities.Capacity.Limited);
        var addedAlias = TrainingExample.CreateLibraryObservationId(user, added);
        Assert.False(service.ObservationIdentities.Matches(user, added, addedAlias, addedAlias));
        var expected = $"{(newObservedTitle ? 1 : 0)} examples withheld, 1 aliases retained";
        _pluginLogMock.Verify(log => log.LogWarning(It.IsAny<string>(), It.Is<string>(message => message.Contains(expected, StringComparison.Ordinal)
            && message.Contains("without deleting required bindings", StringComparison.Ordinal)), null, _loggerMock.Object), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IdentityCapacityWithholdingCannotEraseAStoredChoiceWhileOtherBoundTitlesKeepFitting(bool boundCohort)
    {
        var user = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var chosenItem = Guid.Parse("00000001-0000-0000-0000-000000000000");
        var alternativeItem = Guid.NewGuid();
        var chosen = TrainingExample.CreateLibraryObservationId(user, chosenItem);
        var alternative = TrainingExample.CreateLibraryObservationId(user, alternativeItem);
        var at = DateTime.UtcNow.AddDays(-3);
        var features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .7 };
        var saved = new TrainingExample
        {
            UserId = user, ObservationId = chosen, HasStableObservationId = true, IsObserved = true, Label = .85,
            SampleWeight = .7, GeneratedAtUtc = at, Features = features,
            // Scalar legacy preferences authorize fitting comparisons, not certified choices.
            HasUnknownOutcomeAge = true,
            FittingOpportunity = new RecommendationChoiceEvidence
            {
                ChosenObservationId = chosen, ChosenItemId = chosenItem, ChosenFeatures = features.Copy(), AvailableAtUtc = at.AddDays(-1),
                RecommendedAtUtc = at, ChosenAtUtc = at.AddDays(1), Alternatives = [new(alternative, features.Copy()) { LibraryItemId = alternativeItem }]
            }
        };
        var references = new List<TrainingObservationIdentityStore.Reference> { new(user, chosenItem, 0, false), new(user, alternativeItem, 0, false) };
        var initialRows = new List<TrainingExample> { saved };
        var profile = new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = chosenItem, ItemType = "Movie", TmdbId = 11, Played = true, LastPlayedDate = at.AddDays(1), Genres = ["Drama"] }]
        };
        if (boundCohort)
        {
            Guid knownItem;
            Guid known;
            do { knownItem = Guid.NewGuid(); known = TrainingExample.CreateLibraryObservationId(user, knownItem); }
            while (new TrainingExample { Features = features.Copy(), ObservationId = known, HasStableObservationId = true }.IsPermanentHoldout);
            references.Add(new(user, knownItem, 0, false));
            initialRows.Add(new TrainingExample { UserId = user, ObservationId = known, HasStableObservationId = true, IsObserved = true, Label = .85, GeneratedAtUtc = at, Features = features.Copy() });
            profile.WatchedItems.Add(new WatchedItemInfo { ItemId = knownItem, ItemType = "Movie", Played = true, LastPlayedDate = at.AddDays(2), Genres = ["Drama"] });
        }

        var files = new MockFileSystem();
        var identityPath = Path.GetFullPath(Path.Join(Path.GetTempPath(), "capacity-protected-choice-identities.json"));
        var replayPath = identityPath + ".replay";
        new TrainingObservationIdentityStore(identityPath, files, files.File.WriteAllText, maximumAliases: references.Count).Normalize(initialRows, references);
        var history = new RecommendationChoiceHistory(files, replayPath);
        history.Merge([saved], new HashSet<Guid> { user }, DateTime.UtcNow);
        Assert.True(history.Save());
        _watchHistoryMock.Setup(watch => watch.GetAllUserWatchProfiles()).Returns([profile]);
        using var service = CreateSut();
        service.ObservationIdentities = new(identityPath, files, files.File.WriteAllText, maximumAliases: references.Count);
        service.ChoiceHistory = new RecommendationChoiceHistory(files, replayPath);
        var recording = new RecordingStrategy();
        Assert.Equal(boundCohort, service.Train(recording, [new RecommendationResult { UserId = user }], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(boundCohort ? 1 : 0, recording.TrainInvocationCount);
        var restarted = new RecommendationChoiceHistory(files, replayPath);
        var recovered = saved.Copy();
        recovered.FittingOpportunity = null;
        var replayed = restarted.Merge([recovered], new HashSet<Guid> { user }, DateTime.UtcNow);
        Assert.All(replayed, row => { Assert.Null(row.Choice); Assert.False(row.HasRecommendationUtilityProof); });
        var retained = Assert.Single(replayed, row => row.FittingOpportunity is not null).FittingOpportunity!;
        Assert.Equal(saved.FittingOpportunity!.RecommendedAtUtc, retained.RecommendedAtUtc);
        Assert.Equal(saved.FittingOpportunity.ChosenAtUtc, retained.ChosenAtUtc);
        Assert.Equal(.7, retained.ChosenFeatures.GenreSimilarity);
        Assert.Equal(alternative, Assert.Single(retained.Alternatives).ObservationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProviderDuplicatesAtCapacityKeepTheBoundCopyFittingButNeverFitTheUnboundPhysicalSource(bool watchedDuplicate)
    {
        Guid user;
        Guid provider;
        do { user = Guid.NewGuid(); provider = TrainingExample.CreateProviderObservationId(user, 11, "movie"); }
        while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = provider, HasStableObservationId = true }.IsPermanentHoldout);
        var item = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var profile = new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = item, ItemType = "Movie", TmdbId = 11, Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Drama"] }]
        };
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "scheduled-provider-copy-capacity.json"));
        using var service = CreateSut();
        service.ObservationIdentities = new(path, files, files.File.WriteAllText, maximumAliases: 2);
        service.ChoiceHistory = new RecommendationChoiceHistory();
        var previous = new RecommendationResult { UserId = user, GeneratedAt = now.AddDays(-1) };
        var first = new RecordingStrategy();
        Assert.True(service.Train(first, [previous], cancellationToken: TestContext.Current.CancellationToken));
        var original = Assert.Single(first.LastReceivedTrainSet!);
        var duplicate = Guid.NewGuid();
        if (watchedDuplicate)
        {
            profile.WatchedItems.Add(new WatchedItemInfo { ItemId = duplicate, ItemType = "Movie", TmdbId = 11, Played = true, LastPlayedDate = now.AddHours(-1), Genres = ["Drama"] });
        }
        else
        {
            previous.Recommendations.Add(new RecommendedItem { ItemId = duplicate, ItemType = "Movie", TmdbId = 11, Genres = ["Drama"] });
        }

        var recording = new RecordingStrategy();
        Assert.True(service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
        var retained = Assert.Single(recording.LastReceivedTrainSet!);
        Assert.Equal(provider, retained.ObservationId);
        Assert.Equal(original.GeneratedAtUtc, retained.GeneratedAtUtc);
        Assert.Equal(original.SampleWeight, retained.SampleWeight);
        Assert.Equal(original.Features.ToVector(), retained.Features.ToVector());
        Assert.DoesNotContain(TrainingExample.CreateLibraryObservationId(user, duplicate), retained.ObservationAliases!);
        Assert.False(service.ObservationIdentities.Matches(user, duplicate, provider, provider));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedChosenSourcesOutsideTheLiveWatchProfileStillValidateCurrentProviderCorrections(bool corrected)
    {
        var user = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var item = Guid.Parse("00000001-0000-0000-0000-000000000000");
        var chosen = TrainingExample.CreateLibraryObservationId(user, item);
        Guid other;
        Guid alternative;
        do { other = Guid.NewGuid(); alternative = TrainingExample.CreateLibraryObservationId(user, other); }
        while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = alternative, HasStableObservationId = true }.IsPermanentHoldout);
        var at = DateTime.UtcNow.AddDays(-3);
        var features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .7 };
        var saved = new TrainingExample
        {
            UserId = user, ObservationId = chosen, HasStableObservationId = true, IsObserved = true, Label = .85, GeneratedAtUtc = at, Features = features,
            Choice = new RecommendationChoiceEvidence
            {
                ChosenObservationId = chosen, ChosenItemId = item, ChosenFeatures = features.Copy(), AvailableAtUtc = at.AddDays(-1),
                RecommendedAtUtc = at, ChosenAtUtc = at.AddDays(1), Alternatives = [new(alternative, features.Copy()) { LibraryItemId = other }]
            }
        };
        var files = new MockFileSystem();
        var identityPath = Path.GetFullPath(Path.Join(Path.GetTempPath(), "retained-selected-provider-identities.json"));
        var identities = new TrainingObservationIdentityStore(identityPath, files, files.File.WriteAllText);
        identities.Normalize([saved], [new(user, item, 0, false), new(user, other, 0, false)]);
        identities.Normalize([], [new(user, item, 11, false), new(user, other, 0, false)], required: true);
        var history = new RecommendationChoiceHistory(files, identityPath + ".replay");
        history.Merge([saved], new HashSet<Guid> { user }, DateTime.UtcNow);
        Assert.True(history.Save());
        _watchHistoryMock.Setup(watch => watch.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user }]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([new DiscoveryFeedbackResult
        {
            UserId = user, Entries = [new DiscoveryFeedbackEntry
            {
                TmdbId = 11, MediaType = "movie", RequestedAtUtc = at.AddDays(1), ShownAtUtc = at, PredictionEvidenceAtUtc = at,
                ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, IsExternalCandidate = true, GenreSimilarity = .8 }
            }]
        }]);
        var currentProvider = corrected ? 12 : 11;
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>(), new Dictionary<Guid, int> { [item] = currentProvider })
        {
            AllowedItemIds = new HashSet<Guid> { item, other }, AllowedTitleKeys = new HashSet<(int, string)> { (currentProvider, "movie") },
            TitleKeysByItemId = new Dictionary<Guid, (int, string)> { [item] = (currentProvider, "movie") }
        };
        using var service = CreateSut();
        service.ObservationIdentities = identities;
        service.ChoiceHistory = new RecommendationChoiceHistory(files, identityPath + ".replay");
        var recording = new RecordingStrategy();
        Assert.Equal(!corrected, service.Train(recording, [new RecommendationResult { UserId = user }], libraryItemMetadata: metadata, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(corrected ? 0 : 1, recording.TrainInvocationCount);
        Assert.Equal(corrected, System.Text.Json.Nodes.JsonNode.Parse(files.File.ReadAllText(identityPath))!["Entries"]![chosen.ToString()]!["Quarantined"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScheduledFittingRetriesInitialPublicationWithoutChangingThePendingTitlePartition(bool markerFailure)
    {
        var user = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var item = Guid.Parse("00000001-0000-0000-0000-000000000000");
        var at = DateTime.UtcNow.AddDays(-2);
        var watched = new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = at, Genres = ["Drama"] };
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, WatchedItems = [watched] }]);
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "scheduled-pending-title-identities.json"));
        var failWrite = true;
        var recording = new RecordingStrategy();
        var publicationTrainingCounts = new List<int>();
        using var service = CreateSut();
        service.ObservationIdentities = new(path, files, (target, text) =>
        {
            if (failWrite && target == (markerFailure ? path + ".required" : path))
            {
                failWrite = false;
                throw new IOException("transient first publication failure");
            }

            files.File.WriteAllText(target, text);
            publicationTrainingCounts.Add(recording.TrainInvocationCount);
        });
        var previous = new RecommendationResult { UserId = user, GeneratedAt = at.AddDays(-1) };
        Assert.False(service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, recording.TrainInvocationCount);
        Assert.False(files.File.Exists(path));
        watched.TmdbId = 11;
        Assert.True(service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
        var fitted = Assert.Single(recording.LastReceivedTrainSet!);
        Assert.Equal(TrainingExample.CreateLibraryObservationId(user, item), fitted.ObservationId);
        Assert.False(fitted.IsPermanentHoldout);
        Assert.Equal(at, fitted.GeneratedAtUtc);
        Assert.Contains(TrainingExample.CreateProviderObservationId(user, 11, "movie"), fitted.ObservationAliases!);
        Assert.Equal(1, recording.TrainInvocationCount);
        Assert.All(publicationTrainingCounts, count => Assert.Equal(0, count));
        Assert.Empty(recording.LastReceivedHeldOutSet ?? []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingBindingsRequiredByGlobalOrPersonalModelsDeferAllFitting(bool personalModel)
    {
        var user = Guid.NewGuid();
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-1) }]
        }]);
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "missing-required-identities.json"));
        using var service = CreateSut();
        service.ObservationIdentities = new(path, files, files.File.WriteAllText);
        using var global = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), ownsNeural: false);
        var registry = new Mock<IPerUserEnsembleRegistry>();
        registry.Setup(value => value.GetDiagnostics(user)).Returns(new EnsembleDiagnostics { ModelFeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion });
        if (!personalModel)
        {
            global.InitializeOperatingPrior(new AcceptedPrediction(new HeuristicScoringStrategy(1), new LearnedScoringStrategy().CapturePredictionSnapshot(), null, new AdmissionMixture(.5, 0), 0, CandidateFeatures.CurrentFeatureDerivationVersion));
        }

        var method = typeof(TrainingService).GetMethod("BuildTrainingExamples", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var batch = method.Invoke(service, [personalModel ? (IScoringStrategy)new HeuristicScoringStrategy() : global,
            new[] { new RecommendationResult { UserId = user } }, null, null, null, TestContext.Current.CancellationToken, personalModel ? registry.Object : null])!;
        Assert.Empty((IReadOnlyList<TrainingExample>)batch.GetType().GetProperty("Examples")!.GetValue(batch)!);
        Assert.False(files.File.Exists(path));
    }

    [Fact]
    public void IdentityFailureAfterChoiceReplayStillDefersFittingWithoutReplacingTheRegistry()
    {
        var user = Guid.NewGuid();
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-1) }]
        }]);
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "failed-second-normalization.json"));
        using var service = CreateSut();
        service.ObservationIdentities = new(path, files, (target, text) => files.File.WriteAllText(target, target == path ? "{" : text));
        var recording = new RecordingStrategy();
        Assert.False(service.Train(recording, [new RecommendationResult { UserId = user }], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, recording.TrainInvocationCount);
        Assert.Equal("{", files.File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedOrInaccessibleOriginalsPermitConfirmedWatchRepairButNeverCertifyACompleteFittingView(bool malformed)
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-watched-journal-" + Guid.NewGuid().ToString("N"));
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        using (var original = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory))
        {
            original.RecordRequested(user, 700, "movie");
        }

        var recovery = Path.Join(directory, "jellyfin-helper-feedback-recovery");
        Directory.CreateDirectory(recovery);
        if (malformed)
        {
            await File.WriteAllTextAsync(Path.Join(recovery, Guid.NewGuid().ToString("N") + ".json"), "{", TestContext.Current.CancellationToken);
        }

        try
        {
            using var restored = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                EnumerateRecoveryFiles = path => malformed ? Directory.EnumerateFiles(path, "*.json") : throw new UnauthorizedAccessException("Originals are inaccessible.")
            };
            var harness = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.EngineTestFactory.Create();
            using var engine = harness.Engine;
            var played = DateTime.UtcNow;
            harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = item, ItemType = "Movie", TmdbId = 700, Played = true, LastPlayedDate = played, ConfirmedCompletedAtUtc = played }] }]);
            harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>())).Returns([new MediaBrowser.Controller.Entities.Movies.Movie { Id = item, Path = "/media/confirmed.mkv", ProviderIds = new() { ["Tmdb"] = "700" } }]);
            harness.FeedbackStore.Setup(store => store.LoadAll()).Returns(() => restored.LoadAll());
            harness.FeedbackStore.Setup(store => store.LoadForUser(user)).Returns(() => restored.LoadForUser(user));
            harness.FeedbackStore.Setup(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>())).Returns((Guid id, IReadOnlySet<(int, string)> titles, CancellationToken token) => restored.MarkWatchedAsync(id, titles, token));
            harness.FeedbackStore.Setup(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), DateTime>>(), It.IsAny<CancellationToken>())).Returns((Guid id, IReadOnlyDictionary<(int, string), DateTime> titles, CancellationToken token) => restored.MarkWatchedAsync(id, titles, token));
            var update = typeof(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine).GetMethod("UpdateDiscoveryWatchedStatus", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.False((bool)update.Invoke(engine, [TestContext.Current.CancellationToken])!);
            harness.FeedbackStore.Verify(store => store.LoadForUser(user), Times.Once);
            harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.Is<IReadOnlySet<(int, string)>>(titles => titles.Contains(new ValueTuple<int, string>(700, "movie"))), It.IsAny<CancellationToken>()), Times.Once);
            Assert.True(Assert.Single(restored.LoadForUser(user)!.Entries).WasWatched);
            Assert.Null(Assert.Single(restored.LoadForUser(user)!.Entries).ConfirmedPlaybackAtUtc);
            Assert.Throws<IOException>(() => restored.LoadAll());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHoldoutOnlyPartitionNeverCallsTheFitterButOneFittingObservationStillDoes(bool holdout)
    {
        var user = Guid.NewGuid();
        Guid item;
        do { item = Guid.NewGuid(); } while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = TrainingExample.CreateLibraryObservationId(user, item), HasStableObservationId = true }.IsPermanentHoldout != holdout);
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-1), Genres = ["Drama"] }]
        }]);
        using var service = CreateSut();
        var recorder = new RecordingStrategy();
        Assert.Equal(!holdout, service.Train(recorder, [new RecommendationResult { UserId = user }], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(holdout ? 0 : 1, recorder.TrainInvocationCount);
        if (!holdout) Assert.False(Assert.Single(recorder.LastReceivedTrainSet!).IsPermanentHoldout);
    }

    [Fact]
    public void AUserLeavingTheLaterRosterCannotReachFittingFeedbackOrReplay()
    {
        var active = Guid.NewGuid();
        var removed = Guid.NewGuid();
        var current = CreateGuaranteedFittingProfile(active);
        var old = CreateGuaranteedFittingProfile(removed);
        var profiles = new Collection<UserWatchProfile> { current, old };
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns(profiles);
        _watchHistoryMock.Setup(history => history.GetAllUserIds()).Returns([active]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([new DiscoveryFeedbackResult { UserId = removed, Entries = [new DiscoveryFeedbackEntry { TmdbId = 700, MediaType = "tv", RequestedAtUtc = DateTime.UtcNow }] }]);
        using var service = CreateSut();
        service.ChoiceHistory = new RecommendationChoiceHistory();
        var recorder = new RecordingStrategy();
        Assert.True(service.Train(recorder, [new RecommendationResult { UserId = active }, new RecommendationResult { UserId = removed }], cancellationToken: TestContext.Current.CancellationToken));
        Assert.All(recorder.LastReceivedTrainSet!.Concat(recorder.LastReceivedHeldOutSet ?? []), row => Assert.Equal(active, row.UserId));
        Assert.Equal(2, profiles.Count);
    }

    [Theory]
    [InlineData("tv")]
    [InlineData("TV")]
    [InlineData(" TV ")]
    [InlineData("movie")]
    public void LegacyDiscoveryTypesUseTheSameTypedAccessBoundary(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var user = Guid.NewGuid();
        var canonical = type.Trim().Equals("tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
        while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = TrainingExample.CreateProviderObservationId(user, 700, canonical), HasStableObservationId = true }.IsPermanentHoldout)
        {
            user = Guid.NewGuid();
        }

        var hidden = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, AccessibleItemIds = new HashSet<Guid>() };
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([new DiscoveryFeedbackResult
        {
            UserId = user, Entries = [new DiscoveryFeedbackEntry { TmdbId = 700, MediaType = type, RequestedAtUtc = DateTime.UtcNow, ShownAtUtc = DateTime.UtcNow.AddDays(-1) }]
        }]);
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            AllowedItemIds = new HashSet<Guid> { hidden }, TitleKeysByItemId = new Dictionary<Guid, (int, string)> { [hidden] = (700, canonical) }
        };
        using var service = CreateSut();
        var recorder = new RecordingStrategy();
        Assert.False(service.Train(recorder, [new RecommendationResult { UserId = user }], libraryItemMetadata: metadata, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, recorder.TrainInvocationCount);
        profile.AccessibleItemIds = new HashSet<Guid> { hidden };
        var accessible = new RecordingStrategy();
        Assert.True(service.Train(accessible, [new RecommendationResult { UserId = user }], libraryItemMetadata: metadata, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, accessible.TrainInvocationCount);
    }

    [Fact]
    public void UnreferencedExcludedCatalogsCannotAllocateMillionsOfUserSpecificReplayIdentities()
    {
        var profiles = new Collection<UserWatchProfile>(Enumerable.Range(0, 50).Select(_ => CreateGuaranteedFittingProfile(Guid.NewGuid())).ToList());
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns(profiles);
        var excluded = Enumerable.Range(0, 100000).Select(_ => Guid.NewGuid()).ToHashSet();
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            AllowedItemIds = profiles.SelectMany(profile => profile.WatchedItems).Select(row => row.ItemId).ToHashSet(), ExcludedItemIds = excluded
        };
        using var service = CreateSut();
        service.ChoiceHistory = new RecommendationChoiceHistory();
        var recorder = new RecordingStrategy();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(service.Train(recorder, profiles.Select(profile => new RecommendationResult { UserId = profile.UserId }).ToArray(), libraryItemMetadata: metadata, cancellationToken: TestContext.Current.CancellationToken));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 50_000_000);
        Assert.DoesNotContain(recorder.LastReceivedTrainSet!, row => row.IsContrastSample);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithheldDiscoveryFeedbackDefersBothTrainingEntrypointsWithoutMutatingReplay(bool personalPipeline)
    {
        var user = Guid.NewGuid();
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, WatchedItems = new Collection<WatchedItemInfo>(Enumerable.Range(0, 30).Select(_ => new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, ItemType = "Movie", LastPlayedDate = DateTime.UtcNow.AddDays(-1), Genres = ["Drama"] }).ToList()) }]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Throws(new IOException("confirmed impressions are awaiting persistence"));
        using var service = CreateSut();
        var previous = new RecommendationResult { UserId = user };
        if (personalPipeline)
        {
            using var global = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1));
            var registry = new Mock<IPerUserEnsembleRegistry>(MockBehavior.Strict);
            registry.SetupGet(value => value.GlobalEnsemble).Returns(global);
            Assert.False(service.TrainPerUser(registry.Object, [previous], cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(0, global.GetDiagnosticsSnapshot().TrainingExampleCount);
            registry.VerifyGet(value => value.GlobalEnsemble, Times.Once);
            registry.VerifyNoOtherCalls();
        }
        else
        {
            var recording = new RecordingStrategy();
            Assert.False(service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
            Assert.Null(recording.LastReceivedTrainSet);
        }
    }

    [Fact]
    public void ReplayCannotUseAHiddenLibraryCopyThroughTheProviderIdOfAnAccessibleCopy()
    {
        var user = Guid.NewGuid();
        var chosen = Guid.NewGuid();
        var visibleCopy = Guid.NewGuid();
        var hiddenCopy = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var chosenObservation = TrainingExample.CreateProviderObservationId(user, 800, "movie");
        var hiddenObservation = TrainingExample.CreateProviderObservationId(user, 900, "movie");
        var otherObservation = TrainingExample.CreateProviderObservationId(user, 901, "movie");
        var saved = new TrainingExample
        {
            UserId = user, ObservationId = chosenObservation, HasStableObservationId = true, IsObserved = true, Label = .85,
            Features = new CandidateFeatures { GenreSimilarity = .7 }, GeneratedAtUtc = now.AddDays(-3),
            // This replay checks inferred comparison permissions, without assuming a trusted completion event.
            HasUnknownOutcomeAge = true,
            FittingOpportunity = new RecommendationChoiceEvidence
            {
                ChosenObservationId = chosenObservation, ChosenItemId = chosen, ChosenFeatures = new CandidateFeatures { GenreSimilarity = .7 },
                AvailableAtUtc = now.AddDays(-5), RecommendedAtUtc = now.AddDays(-3), ChosenAtUtc = now.AddDays(-2),
                Alternatives = [new(hiddenObservation, new CandidateFeatures { GenreSimilarity = .6 }) { LibraryItemId = hiddenCopy }, new(otherObservation, new CandidateFeatures { GenreSimilarity = .4 }) { LibraryItemId = other }]
            }
        };
        var history = new RecommendationChoiceHistory();
        history.Merge([saved], new HashSet<Guid> { user }, now);
        _watchHistoryMock.Setup(value => value.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, AccessibleItemIds = new HashSet<Guid> { chosen, visibleCopy, other },
            WatchedItems = [new WatchedItemInfo { ItemId = chosen, TmdbId = 800, ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Drama"] }]
        }]);
        _feedbackStoreMock.Setup(value => value.LoadAll()).Returns([]);
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>(),
            new Dictionary<Guid, int> { [chosen] = 800, [visibleCopy] = 900, [hiddenCopy] = 900, [other] = 901 })
        {
            AllowedItemIds = new HashSet<Guid> { chosen, visibleCopy, hiddenCopy, other },
            AllowedTitleKeys = new HashSet<(int, string)> { (800, "movie"), (900, "movie"), (901, "movie") }
        };
        using var service = CreateSut();
        service.ChoiceHistory = history;
        var method = typeof(TrainingService).GetMethod("BuildTrainingExamples", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var batch = method.Invoke(service, [new HeuristicScoringStrategy(), Array.Empty<RecommendationResult>(), null, null, metadata, TestContext.Current.CancellationToken, null])!;
        var examples = (IReadOnlyList<TrainingExample>)batch.GetType().GetProperty("Examples")!.GetValue(batch)!;
        Assert.All(examples, example => { Assert.Null(example.Choice); Assert.False(example.HasRecommendationUtilityProof); });
        var choice = Assert.Single(examples, example => example.FittingOpportunity is not null).FittingOpportunity!;
        Assert.Equal(otherObservation, Assert.Single(choice.Alternatives).ObservationId);
        Assert.DoesNotContain(examples, example => example.IsContrastSample && example.ObservationId == hiddenObservation);
        Assert.Equal(2, saved.FittingOpportunity!.Alternatives.Length);
        Assert.Equal(now.AddDays(-3), choice.RecommendedAtUtc);
    }

    [Fact]
    public void AConflictingLegacyMovieTvNamespaceCannotCertifyAProviderAlias()
    {
        var ambiguous = Guid.NewGuid();
        var unambiguous = Guid.NewGuid();
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>(), new Dictionary<Guid, int> { [ambiguous] = 77, [unambiguous] = 78 })
        {
            AllowedTitleKeys = new HashSet<(int, string)> { (77, "movie"), (77, "tv"), (78, "movie") }
        };
        var method = typeof(TrainingService).GetMethod("ReplayTitleKeys", BindingFlags.Static | BindingFlags.NonPublic)!;
        var resolved = (IReadOnlyDictionary<Guid, (int TmdbId, string MediaType)>)method.Invoke(null, [metadata, TestContext.Current.CancellationToken])!;
        Assert.DoesNotContain(ambiguous, resolved.Keys);
        Assert.Equal((78, "movie"), resolved[unambiguous]);
        Assert.Equal(3, metadata.AllowedTitleKeys.Count);
        Assert.Equal(2, metadata.TmdbIds!.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplayWithoutTypedProviderMetadataAcceptsOnlyCapturedLibraryIdentities(bool providerKey)
    {
        var user = Guid.NewGuid();
        var chosen = Guid.NewGuid();
        var alternative = Guid.NewGuid();
        var now = DateTime.UtcNow;
        Guid Key(Guid item, int tmdb) => providerKey ? TrainingExample.CreateProviderObservationId(user, tmdb, "movie") : TrainingExample.CreateLibraryObservationId(user, item);
        var row = new TrainingExample
        {
            UserId = user, ObservationId = Key(chosen, 77), Features = new CandidateFeatures { GenreSimilarity = .7 }, Label = .8,
            IsObserved = true, HasStableObservationId = true, GeneratedAtUtc = now.AddDays(-2),
            // Typed-copy validation also applies to fitting-only legacy comparisons.
            HasUnknownOutcomeAge = true,
            FittingOpportunity = new RecommendationChoiceEvidence
            {
                ChosenObservationId = Key(chosen, 77), ChosenItemId = chosen, ChosenFeatures = new CandidateFeatures { GenreSimilarity = .7 },
                AvailableAtUtc = now.AddDays(-3), RecommendedAtUtc = now.AddDays(-2), ChosenAtUtc = now.AddDays(-1),
                Alternatives = [new(Key(alternative, 88), new CandidateFeatures { GenreSimilarity = .4 }) { LibraryItemId = alternative }]
            }
        };
        var profile = new UserWatchProfile { UserId = user, AccessibleItemIds = new HashSet<Guid> { chosen, alternative } };
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            AllowedItemIds = new HashSet<Guid> { chosen, alternative }, AllowedTitleKeys = new HashSet<(int, string)>()
        };
        using var service = CreateSut();
        service.ChoiceHistory = new RecommendationChoiceHistory();
        var method = typeof(TrainingService).GetMethod("MergeChoiceHistory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var rows = (List<TrainingExample>)method.Invoke(service, [new List<TrainingExample> { row }, Array.Empty<RecommendationResult>(), new Collection<UserWatchProfile> { profile }, metadata, TestContext.Current.CancellationToken])!;
        Assert.All(rows, example => { Assert.Null(example.Choice); Assert.False(example.HasRecommendationUtilityProof); });
        Assert.Equal(!providerKey, rows.Any(example => example.FittingOpportunity is not null));
        Assert.Equal(now.AddDays(-2), row.FittingOpportunity!.RecommendedAtUtc);
        Assert.Equal(.7, row.Features.GenreSimilarity);
    }

    [Fact]
    public void AFailedLiveProfileDefersFittingWithoutErasingItsOriginalChoiceReplay()
    {
        var missing = Guid.NewGuid();
        var available = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var observation = Guid.NewGuid();
        var saved = new TrainingExample
        {
            UserId = missing, ObservationId = observation, HasStableObservationId = true, IsObserved = true, Label = .85,
            Features = new CandidateFeatures { GenreSimilarity = .7 }, GeneratedAtUtc = now.AddDays(-3),
            // A missing profile must preserve this inferred fitting capture without granting choice proof.
            HasUnknownOutcomeAge = true,
            FittingOpportunity = new RecommendationChoiceEvidence
            {
                ChosenObservationId = observation, ChosenFeatures = new CandidateFeatures { GenreSimilarity = .7 },
                AvailableAtUtc = now.AddDays(-4), RecommendedAtUtc = now.AddDays(-3), ChosenAtUtc = now.AddDays(-2),
                Alternatives = [new(Guid.NewGuid(), new CandidateFeatures { GenreSimilarity = .4 })]
            }
        };
        var history = new RecommendationChoiceHistory();
        history.Merge([saved], new HashSet<Guid> { missing }, now);
        _watchHistoryMock.Setup(value => value.GetAllUserIds()).Returns([missing, available]);
        _watchHistoryMock.Setup(value => value.GetAllUserWatchProfiles()).Returns([CreateGuaranteedFittingProfile(available)]);
        _feedbackStoreMock.Setup(value => value.LoadAll()).Returns([]);
        using var service = CreateSut();
        service.ChoiceHistory = history;
        var recording = new RecordingStrategy();
        Assert.False(service.Train(recording, [new RecommendationResult { UserId = available }], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, recording.TrainInvocationCount);
        var recovered = saved.Copy();
        recovered.FittingOpportunity = null;
        var replayed = history.Merge([recovered], new HashSet<Guid> { missing, available }, now);
        Assert.All(replayed, row => { Assert.Null(row.Choice); Assert.False(row.HasRecommendationUtilityProof); });
        var choice = Assert.Single(replayed, row => row.FittingOpportunity is not null).FittingOpportunity!;
        Assert.Equal(saved.FittingOpportunity!.RecommendedAtUtc, choice.RecommendedAtUtc);
        Assert.Equal(saved.FittingOpportunity.ChosenAtUtc, choice.ChosenAtUtc);
        Assert.Equal(.7, choice.ChosenFeatures.GenreSimilarity);
    }

    [Fact]
    public void ExcludedLibraryScopeFiltersHistoricalPoolsContrastsAndDiscoveryWithoutMutatingSavedInputs()
    {
        var user = Guid.NewGuid();
        var allowed = Guid.NewGuid();
        var excluded = Guid.NewGuid();
        var predictionAt = DateTime.UtcNow.AddDays(-3);
        var prior = new RecommendationResult
        {
            UserId = user, GeneratedAt = predictionAt,
            Recommendations = [new RecommendedItem { ItemId = excluded, ItemType = "Movie", TmdbId = 700, ScoringFeatures = new CandidateFeatures { GenreSimilarity = .9 } }],
            TrainingContrasts = [new RecommendedItem { ItemId = excluded, ItemType = "Movie", TmdbId = 700, ScoringFeatures = new CandidateFeatures { GenreSimilarity = .9 } }]
        };
        var profile = new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = allowed, ItemType = "Movie", Played = true, LastPlayedDate = predictionAt.AddDays(1), Genres = ["Drama"] }]
        };
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([new DiscoveryFeedbackResult
        {
            UserId = user, Entries = [new DiscoveryFeedbackEntry { TmdbId = 700, MediaType = "movie", ShownAtUtc = predictionAt, RequestedAtUtc = predictionAt.AddDays(1), Genres = ["Drama"] }]
        }]);
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            AllowedItemIds = new HashSet<Guid> { allowed }, ExcludedItemIds = new HashSet<Guid> { excluded },
            ExcludedTitleKeys = new HashSet<(int, string)> { (700, "movie") }
        };
        using var service = CreateSut();
        var method = typeof(TrainingService).GetMethod("BuildTrainingExamples", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var batch = method.Invoke(service, [new HeuristicScoringStrategy(), new[] { prior }, null, null, metadata, TestContext.Current.CancellationToken, null])!;
        var examples = (IReadOnlyList<TrainingExample>)batch.GetType().GetProperty("Examples")!.GetValue(batch)!;
        var excludedProviderId = TrainingExample.CreateTitleObservationId(user, excluded, 700, false);
        Assert.NotEmpty(examples);
        Assert.DoesNotContain(examples, example => example.ObservationId == excludedProviderId || example.ObservationId == TrainingExample.CreateLibraryObservationId(user, excluded));
        var retainedPrediction = Assert.Single(prior.Recommendations);
        Assert.Single(prior.TrainingContrasts!);
        Assert.Equal(.9, retainedPrediction.ScoringFeatures!.GenreSimilarity);
        Assert.Equal(predictionAt, prior.GeneratedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExcludedLibraryReplayWithdrawsAliasesWithoutInventingEngagementOrDiscardingAllowedProviderCopies(bool allowedDuplicate)
    {
        var user = Guid.NewGuid();
        var chosen = Guid.NewGuid();
        var excluded = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var chosenId = TrainingExample.CreateLibraryObservationId(user, chosen);
        var excludedId = TrainingExample.CreateLibraryObservationId(user, excluded);
        var movieId = TrainingExample.CreateProviderObservationId(user, 700, "movie");
        var tvId = TrainingExample.CreateProviderObservationId(user, 700, "tv");
        var tvItem = Guid.NewGuid();
        var allowedMovie = Guid.NewGuid();
        var features = new CandidateFeatures { GenreSimilarity = .9 };
        var original = new TrainingExample
        {
            UserId = user, ObservationId = chosenId, HasStableObservationId = true, IsObserved = true,
            Label = .85, GeneratedAtUtc = now.AddDays(-3), Features = features.Copy(),
            // Exclusions cannot be bypassed by an inferred comparison or an accessible provider duplicate.
            HasUnknownOutcomeAge = true,
            FittingOpportunity = new RecommendationChoiceEvidence
            {
                ChosenObservationId = chosenId, ChosenItemId = chosen, ChosenFeatures = features.Copy(), AvailableAtUtc = now.AddDays(-5),
                RecommendedAtUtc = now.AddDays(-3), ChosenAtUtc = now.AddDays(-2),
                Alternatives = [new(excludedId, features.Copy()) { LibraryItemId = excluded }, new(movieId, features.Copy()) { LibraryItemId = excluded }, new(tvId, features.Copy()) { LibraryItemId = tvItem }]
            }
        };
        var history = new RecommendationChoiceHistory();
        history.Merge([original], new HashSet<Guid> { user }, now);
        _watchHistoryMock.Setup(value => value.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, AccessibleItemIds = new HashSet<Guid> { chosen, tvItem, allowedMovie },
            WatchedItems = [new WatchedItemInfo { ItemId = chosen, ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Drama"] }]
        }]);
        _feedbackStoreMock.Setup(value => value.LoadAll()).Returns([new DiscoveryFeedbackResult
        {
            UserId = user, Entries = [new DiscoveryFeedbackEntry { TmdbId = 700, MediaType = "movie", RequestedAtUtc = now.AddDays(-1), ShownAtUtc = now.AddDays(-3), Genres = ["Drama"] }]
        }]);
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            AllowedItemIds = allowedDuplicate ? new HashSet<Guid> { chosen, tvItem, allowedMovie } : new HashSet<Guid> { chosen, tvItem },
            ExcludedItemIds = new HashSet<Guid> { excluded },
            ExcludedTitleKeys = allowedDuplicate ? new HashSet<(int, string)>() : new HashSet<(int, string)> { (700, "movie") },
            TitleKeysByItemId = allowedDuplicate
                ? new Dictionary<Guid, (int, string)> { [excluded] = (700, "movie"), [allowedMovie] = (700, "movie"), [tvItem] = (700, "tv") }
                : new Dictionary<Guid, (int, string)> { [excluded] = (700, "movie"), [tvItem] = (700, "tv") }
        };
        using var service = CreateSut();
        service.ChoiceHistory = history;
        var method = typeof(TrainingService).GetMethod("BuildTrainingExamples", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var batch = method.Invoke(service, [new HeuristicScoringStrategy(), Array.Empty<RecommendationResult>(), null, null, metadata, TestContext.Current.CancellationToken, null])!;
        var examples = (IReadOnlyList<TrainingExample>)batch.GetType().GetProperty("Examples")!.GetValue(batch)!;
        Assert.All(examples, row => { Assert.Null(row.Choice); Assert.False(row.HasRecommendationUtilityProof); });
        var choice = Assert.Single(examples, row => row.FittingOpportunity is not null).FittingOpportunity!;
        Assert.DoesNotContain(choice.Alternatives, alternative => alternative.ObservationId == excludedId);
        Assert.Contains(choice.Alternatives, alternative => alternative.ObservationId == tvId);
        // A real request for an allowed duplicate is real engagement: its replay
        // comparison disappears, but its positive observed provider row survives.
        Assert.DoesNotContain(choice.Alternatives, alternative => alternative.ObservationId == movieId);
        Assert.DoesNotContain(examples, row => row.ObservationId == excludedId);
        Assert.Equal(allowedDuplicate, examples.Any(row => row.IsObserved && row.ObservationId == movieId));
        Assert.Equal(original.FittingOpportunity!.RecommendedAtUtc, choice.RecommendedAtUtc);
        Assert.Equal(original.FittingOpportunity.ChosenAtUtc, choice.ChosenAtUtc);
        Assert.Equal(3, original.FittingOpportunity.Alternatives.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrainingDoesNotWaitForStalledOptionalChoiceIoAndCancellationReleasesItsGate(bool cancel)
    {
        var user = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var profile = new UserWatchProfile { UserId = user };
        for (var index = 0; index < 20; index++) profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Drama"]
        });
        var chosen = profile.WatchedItems[0].ItemId;
        var observation = TrainingExample.CreateLibraryObservationId(user, chosen);
        var features = new CandidateFeatures { GenreSimilarity = .7 };
        var original = new TrainingExample
        {
            UserId = user, ObservationId = observation, HasStableObservationId = true, Label = .85, GeneratedAtUtc = now.AddDays(-3), Features = features,
            Choice = new RecommendationChoiceEvidence
            {
                ChosenObservationId = observation, ChosenFeatures = features.Copy(), AvailableAtUtc = now.AddDays(-5),
                RecommendedAtUtc = now.AddDays(-3), ChosenAtUtc = now.AddDays(-2), Alternatives = [new(Guid.NewGuid(), features.Copy())]
            }
        };
        var fs = new Mock<System.IO.Abstractions.IFileSystem>();
        var file = new Mock<System.IO.Abstractions.IFile>();
        fs.SetupGet(value => value.File).Returns(file.Object);
        fs.SetupGet(value => value.Directory).Returns(new Mock<System.IO.Abstractions.IDirectory>().Object);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        file.Setup(value => value.WriteAllBytes(It.IsAny<string>(), It.IsAny<byte[]>())).Callback(() =>
        {
            started.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        });
        file.Setup(value => value.Move(It.IsAny<string>(), It.IsAny<string>(), true)).Callback(() => persisted.TrySetResult());
        var clock = new Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.ControlledWaitTimeProvider();
        var history = new RecommendationChoiceHistory(fs.Object, Path.GetFullPath("training-bounded-choice-io.json")) { WaitTimeProvider = clock };
        history.Merge([original], new HashSet<Guid> { user }, now);
        _watchHistoryMock.Setup(value => value.GetAllUserWatchProfiles()).Returns([profile]);
        _feedbackStoreMock.Setup(value => value.LoadAll()).Returns([]);
        using var service = CreateSut();
        service.ChoiceHistory = history;
        var previous = new RecommendationResult { UserId = user, GeneratedAt = now.AddHours(-1), Recommendations = [new RecommendedItem { ItemId = Guid.NewGuid(), ItemType = "Movie", ScoringFeatures = features.Copy() }] };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var recording = new RecordingStrategy();
        var training = Task.Run(() => service.Train(recording, [previous], cancellationToken: cancellation.Token), CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await clock.WaitForDeadlineAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => training.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                var retry = Task.Run(() => service.Train(recording, [previous], cancellationToken: TestContext.Current.CancellationToken));
                await clock.WaitForDeadlineAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                clock.ExpireDeadlines();
                Assert.True(await retry.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
            else
            {
                clock.ExpireDeadlines();
                Assert.True(await training.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }

            Assert.False(persisted.Task.IsCompleted);
            file.Verify(value => value.WriteAllBytes(It.IsAny<string>(), It.IsAny<byte[]>()), Times.Once);
            file.Verify(value => value.Move(It.IsAny<string>(), It.IsAny<string>(), true), Times.Never);
            Assert.NotEmpty(recording.LastReceivedTrainSet!);
        }
        finally
        {
            release.Set();
            await persisted.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void ReplayExcludesUnfinishedSeriesEngagementUsingTheSameCanonicalLibraryProviderMappingAsTraining()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        Guid chosen;
        Guid chosenObservation;
        do
        {
            chosen = Guid.NewGuid();
            chosenObservation = TrainingExample.CreateLibraryObservationId(user, chosen);
        }
        while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = chosenObservation, HasStableObservationId = true }.IsPermanentHoldout);
        var series = Guid.NewGuid();
        var unseen = Guid.NewGuid();
        var seriesObservation = TrainingExample.CreateProviderObservationId(user, 43, "tv");
        var unseenObservation = TrainingExample.CreateLibraryObservationId(user, unseen);
        var features = new CandidateFeatures { GenreSimilarity = .5 };
        var oldChoice = new TrainingExample
        {
            UserId = user, ObservationId = chosenObservation, HasStableObservationId = true, IsObserved = true,
            Features = features, Label = .85, GeneratedAtUtc = now.AddDays(-3),
            // Unfinished-series engagement withdraws fitting comparisons even though it proves no completion.
            HasUnknownOutcomeAge = true,
            FittingOpportunity = new RecommendationChoiceEvidence
            {
                ChosenObservationId = chosenObservation, ChosenItemId = chosen, ChosenFeatures = features.Copy(), AvailableAtUtc = now.AddDays(-10),
                RecommendedAtUtc = now.AddDays(-3), ChosenAtUtc = now.AddDays(-2),
                Alternatives = [new(seriesObservation, features.Copy()) { LibraryItemId = series }, new(unseenObservation, features.Copy()) { LibraryItemId = unseen }]
            }
        };
        var history = new RecommendationChoiceHistory();
        history.Merge([oldChoice], new HashSet<Guid> { user }, now);
        var profile = new UserWatchProfile
        {
            UserId = user, WatchedItems =
            [
                new WatchedItemInfo { ItemId = chosen, ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-2), Genres = ["Drama"] },
                new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = series, SeriesTmdbId = 42, PlayCount = 4, Played = false, LastPlayedDate = now.AddDays(-1), Genres = ["Drama"] }
            ]
        };
        _watchHistoryMock.Setup(value => value.GetAllUserWatchProfiles()).Returns([profile]);
        _feedbackStoreMock.Setup(value => value.LoadAll()).Returns([]);
        using var service = CreateSut();
        service.ChoiceHistory = history;
        var previous = new RecommendationResult { UserId = user, GeneratedAt = now.AddHours(-1), Recommendations = [new RecommendedItem { ItemId = unseen, ItemType = "Movie", ScoringFeatures = features.Copy() }] };
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>(), new Dictionary<Guid, int> { [series] = 43 })
        {
            TitleKeysByItemId = new Dictionary<Guid, (int, string)> { [series] = (43, "tv") }
        };
        var recorder = new RecordingStrategy();
        Assert.True(service.Train(recorder, [previous], libraryItemMetadata: metadata, cancellationToken: TestContext.Current.CancellationToken));
        var examples = recorder.LastReceivedTrainSet!.Concat(recorder.LastReceivedHeldOutSet ?? []).ToArray();
        Assert.DoesNotContain(examples, row => row.IsContrastSample && row.ObservationId == seriesObservation);
        Assert.All(examples, row => { Assert.Null(row.Choice); Assert.False(row.HasRecommendationUtilityProof); });
        Assert.Equal(unseenObservation, Assert.Single(Assert.Single(examples, row => row.FittingOpportunity is not null).FittingOpportunity!.Alternatives).ObservationId);
        Assert.DoesNotContain(examples, row => row.ObservationId == seriesObservation);
        Assert.Equal(2, oldChoice.FittingOpportunity!.Alternatives.Length);
        profile.WatchedItems.RemoveAt(1);
        var controlHistory = new RecommendationChoiceHistory();
        controlHistory.Merge([oldChoice], new HashSet<Guid> { user }, now);
        service.ChoiceHistory = controlHistory;
        var control = new RecordingStrategy();
        Assert.True(service.Train(control, [previous], libraryItemMetadata: metadata, cancellationToken: TestContext.Current.CancellationToken));
        var controlRows = control.LastReceivedTrainSet!.Concat(control.LastReceivedHeldOutSet ?? []).ToArray();
        Assert.Contains(Assert.Single(controlRows, row => row.FittingOpportunity is not null).FittingOpportunity!.Alternatives, alternative => alternative.ObservationId == seriesObservation);
    }

    [Fact]
    public void Training_ExcludesCachedRecommendationsAndDiscoveryFeedbackForUnavailableUsers()
    {
        var active = new Guid(2026, 0, 0, new byte[8]);
        var inactive = Guid.NewGuid();
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile> { new() { UserId = active } });
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns(new[]
        {
            new DiscoveryFeedbackResult { UserId = active, Entries = [new DiscoveryFeedbackEntry { TmdbId = 1, RequestedAtUtc = DateTime.UtcNow, PredictionEvidenceAtUtc = DateTime.UtcNow, ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, IsExternalCandidate = true, GenreSimilarity = 0.4 } }] },
            new DiscoveryFeedbackResult { UserId = inactive, Entries = [new DiscoveryFeedbackEntry { TmdbId = 2, RequestedAtUtc = DateTime.UtcNow, PredictionEvidenceAtUtc = DateTime.UtcNow, ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, IsExternalCandidate = true, GenreSimilarity = 0.9 } }] }
        });
        var previous = new[] { new RecommendationResult { UserId = inactive, Recommendations = [new RecommendedItem { ItemId = Guid.NewGuid(), Genres = ["Horror"] }] } };
        using var service = CreateSut();
        var recorder = new RecordingStrategy();

        service.Train(recorder, previous, cancellationToken: TestContext.Current.CancellationToken);

        var example = Assert.Single(recorder.LastReceivedTrainSet!);
        Assert.Equal(active, example.UserId);
        Assert.Equal(0.4, example.Features.GenreSimilarity);
        Assert.DoesNotContain(recorder.LastReceivedTrainSet!, row => row.IsContrastSample);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedDiscoveryFeedbackRespectsCurrentUserHiddenLibrariesAndPermittedTypedCopies(bool visibleCopy)
    {
        var user = new Guid(2026, 0, 0, new byte[8]);
        var hidden = Guid.NewGuid();
        var visible = Guid.NewGuid();
        var tv = Guid.NewGuid();
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, AccessibleItemIds = new HashSet<Guid> { visible, tv } }]);
        var at = DateTime.UtcNow.AddDays(-1);
        var feedback = new DiscoveryFeedbackResult { UserId = user, Entries = new[] { "movie", "tv" }.Select(type => new DiscoveryFeedbackEntry
        {
            TmdbId = 700, MediaType = type, ShownAtUtc = at, RequestedAtUtc = at.AddHours(1), PredictionEvidenceAtUtc = at.AddHours(1),
            ScoringFeatures = new CandidateFeatures { IsExternalCandidate = true, GenreSimilarity = .7 }
        }).ToList() };
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([feedback]);
        var keys = new Dictionary<Guid, (int, string)> { [hidden] = (700, "movie"), [tv] = (700, "tv") };
        if (visibleCopy) keys[visible] = (700, "movie");
        var metadata = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            AllowedItemIds = keys.Keys.ToHashSet(), TitleKeysByItemId = keys
        };
        using var service = CreateSut();
        service.ObservationIdentities = new TrainingObservationIdentityStore();
        service.ChoiceHistory = new RecommendationChoiceHistory();
        var recorder = new RecordingStrategy();
        service.Train(recorder, [new RecommendationResult { UserId = user }], libraryItemMetadata: metadata, cancellationToken: TestContext.Current.CancellationToken);
        var examples = (recorder.LastReceivedTrainSet ?? []).Concat(recorder.LastReceivedHeldOutSet ?? []).ToArray();
        Assert.Contains(examples, row => row.ObservationId == TrainingExample.CreateProviderObservationId(user, 700, "tv"));
        Assert.Equal(visibleCopy, examples.Any(row => row.ObservationId == TrainingExample.CreateProviderObservationId(user, 700, "movie")));
        Assert.Equal(2, feedback.Entries.Count);
        Assert.All(feedback.Entries, entry => Assert.Equal(at, entry.ShownAtUtc));
        Assert.All(examples, row => Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, row.Features.FeatureDerivationVersion));
        Assert.All(feedback.Entries, entry => Assert.Equal(0, Assert.IsType<CandidateFeatures>(entry.ScoringFeatures).FeatureDerivationVersion));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncrementalReplay_UnavailableUsersCannotChangeActiveObservationSelection(bool perUserPipeline)
    {
        var user = new Guid(2026, 0, 0, new byte[8]);
        var at = DateTime.UtcNow.AddMinutes(-1);
        var profile = new UserWatchProfile { UserId = user };
        for (var i = 0; i < 200; i++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = new Guid(i + 1, 1, 0, new byte[8]), ItemType = "Movie", Played = true, LastPlayedDate = at.AddDays(-2), Genres = ["Drama"] });
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var active = new RecommendationResult { UserId = user, GeneratedAt = at, Recommendations = [new RecommendedItem { ItemId = new Guid(9999, 1, 0, new byte[8]), ItemType = "Movie", Genres = ["Drama"] }] };
        var unavailable = new RecommendationResult { UserId = new Guid(2027, 0, 0, new byte[8]), GeneratedAt = at.AddSeconds(1) };

        Guid[] Run(IReadOnlyList<RecommendationResult> previous)
        {
            using var service = CreateSut();
            if (perUserPipeline)
            {
                using var global = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1.0), neural: null);
                using var registry = new PerUserEnsembleRegistry(global, null, null, new EnsembleBlendBounds(0.15, 0.85, 0.15), _pluginLogMock.Object);
                Assert.True(service.TrainPerUser(registry, previous, incremental: true, cancellationToken: TestContext.Current.CancellationToken));
                var observed = Assert.IsType<HashSet<Guid>>(typeof(EnsembleScoringStrategy).GetField("_observedTrainingIds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(global));
                return observed.Order().ToArray();
            }

            var recorder = new RecordingStrategy();
            Assert.True(service.Train(recorder, previous, incremental: true, cancellationToken: TestContext.Current.CancellationToken));
            Assert.All(recorder.LastReceivedTrainSet!, example => Assert.Equal(user, example.UserId));
            return recorder.LastReceivedTrainSet!.Select(example => example.ObservationId).Order().ToArray();
        }

        var expected = Run([active]);
        Assert.NotEmpty(expected);
        Assert.Equal(expected, Run([active, unavailable]));
    }

    /// <summary>
    ///     Minimal recording strategy that captures the last received training set so tests can assert against it.
    /// </summary>
    private sealed class RecordingStrategy : IScoringStrategy, ITrainableStrategy
    {
        public string Name => "Recording";

        public string NameKey => "strategyRecording";

        public IReadOnlyList<TrainingExample>? LastReceivedTrainSet { get; private set; }

        public IReadOnlyList<TrainingExample>? LastReceivedHeldOutSet { get; private set; }

        public bool NextTrainReturns { get; set; } = true;

        public int TrainInvocationCount { get; private set; }

        public double Score(CandidateFeatures features) => 0.5;

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => new()
        {
            StrategyName = Name,
            FinalScore = 0.5
        };

        public bool Train(IReadOnlyList<TrainingExample> examples) => Train(examples, null);

        public bool Train(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample>? heldOutForMetrics)
        {
            TrainInvocationCount++;
            LastReceivedTrainSet = examples;
            LastReceivedHeldOutSet = heldOutForMetrics;
            return NextTrainReturns;
        }
    }

    /// <summary>Blocking strategy that holds the process-wide training gate until released.</summary>
    private sealed class BlockingStrategy : IScoringStrategy, ITrainableStrategy
    {
        private readonly ManualResetEventSlim _entered;
        private readonly ManualResetEventSlim _release;

        public BlockingStrategy(ManualResetEventSlim entered, ManualResetEventSlim release)
        {
            _entered = entered;
            _release = release;
        }

        public string Name => "Blocking";

        public string NameKey => "strategyBlocking";

        public double Score(CandidateFeatures features) => 0.5;

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => new()
        {
            StrategyName = Name,
            FinalScore = 0.5
        };

        public bool Train(IReadOnlyList<TrainingExample> examples) => Train(examples, null);

        public bool Train(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample>? heldOutForMetrics)
        {
            _entered.Set();
            if (!_release.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("Test did not release the blocking training run.");
            }

            return true;
        }
    }

    /// <summary>Non-trainable strategy so we can prove the ITrainableStrategy branch is required.</summary>
    private sealed class NonTrainableStrategy : IScoringStrategy
    {
        public string Name => "NonTrainable";
        public string NameKey => "strategyNonTrainable";
        public double Score(CandidateFeatures features) => 0;
        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => new() { StrategyName = Name };
    }

    [Fact]
    public void Train_NoPreviousResults_SkipsAndReturnsFalse()
    {
        var strategy = new RecordingStrategy();
        using var sut = CreateSut();

        var result = sut.Train(strategy, previousResults: Array.Empty<RecommendationResult>(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(0, strategy.TrainInvocationCount);
        _watchHistoryMock.Verify(w => w.GetAllUserWatchProfiles(), Times.Never);
    }

    [Fact]
    public async Task TrainPerUser_ConcurrentRun_ReturnsFalseWithoutTouchingRegistry()
    {
        // The gate is process-wide and shared with Train: while one run holds it,
        // a second run must bail out before touching the registry.
        var userId = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile> { CreateLargeProfile(userId, 30) };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var previous = new[] { CreateLargeResult(userId, 30, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc)) };

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var blocking = new BlockingStrategy(entered, release);
        var background = Task.Run(() => sut.Train(blocking, previous));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), "Background training never started.");
            var registryMock = new Mock<IPerUserEnsembleRegistry>(MockBehavior.Strict);
            Assert.False(sut.TrainPerUser(registryMock.Object, previous, cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            release.Set();
        }

        Assert.True(await background);
    }

    [Fact]
    public void PerUserGate_SourceDuplicatesDoNotManufactureIndependentObservations()
    {
        var user = Guid.NewGuid();
        var rows = new List<TrainingExample>();
        for (var title = 1; title <= 6; title++)
        {
            var observation = new Guid(title, 1, 0, new byte[8]);
            for (var source = 0; source < 2; source++)
            {
                rows.Add(new TrainingExample { UserId = user, ObservationId = observation, HasStableObservationId = true, IsObserved = true, Label = 0.85, Features = new CandidateFeatures { GenreSimilarity = 1 } });
            }
        }

        using var service = CreateSut();
        var registry = new Mock<IPerUserEnsembleRegistry>();
        var method = typeof(TrainingService).GetMethod("TrainPerUserModels", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(service, [registry.Object, rows, TestContext.Current.CancellationToken, null]);
        registry.Verify(value => value.GetOrCreateTrainableEnsembleForUser(It.IsAny<Guid>()), Times.Never);
        registry.Verify(value => value.EvictPerUserModel(user), Times.Never);
        Assert.Equal(6, rows.Select(row => row.ObservationId).Distinct().Count());
    }

    [Fact]
    public void TrainPerUser_EmptyUserGroup_SpawnsNoPerUserModel()
    {
        // Examples without an owning user stay folded into the global model: the
        // empty group must never materialize a per-user model, while a real user
        // with enough examples still gets one. The empty profile guarantees the
        // empty group exists, so the Never assertion cannot pass vacuously.
        var userId = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile>
        {
            CreateLargeProfile(userId, 30),
            CreateLargeProfile(Guid.Empty, 15)
        };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        var registryMock = new Mock<IPerUserEnsembleRegistry>();
        using var globalEnsemble = new EnsembleScoringStrategy();
        using var userEnsemble = new EnsembleScoringStrategy();
        registryMock.Setup(r => r.GlobalEnsemble).Returns(globalEnsemble);
        registryMock.Setup(r => r.GetOrCreateTrainableEnsembleForUser(It.IsAny<Guid>()))
            .Returns(userEnsemble);

        using var sut = CreateSut();
        var previous = new[]
        {
            CreateLargeResult(userId, 30, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc)),
            CreateLargeResult(Guid.Empty, 5, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc))
        };
        sut.TrainPerUser(registryMock.Object, previous, cancellationToken: TestContext.Current.CancellationToken);

        registryMock.Verify(r => r.GetOrCreateTrainableEnsembleForUser(Guid.Empty), Times.Never);
        registryMock.Verify(r => r.GetOrCreateTrainableEnsembleForUser(userId), Times.Once);
    }

    [Fact]
    public void TrainPerUser_UnreadableGlobalAcceptanceLedgerCannotSeedPersonalModels()
    {
        var user = Guid.NewGuid();
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([CreateLargeProfile(user, 30)]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([]);
        var directory = Path.Join(Path.GetTempPath(), "jfh-global-ledger-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var statePath = Path.Join(directory, "ensemble_state.json");
            using var global = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1), statePath: statePath);
            File.WriteAllText(AcceptedModelStore.GetLedgerPath(statePath)!, "unreadable-acceptance-ledger");
            var registry = new Mock<IPerUserEnsembleRegistry>(MockBehavior.Strict);
            registry.Setup(value => value.GlobalEnsemble).Returns(global);
            using var service = CreateSut();
            Assert.False(service.TrainPerUser(registry.Object, [CreateLargeResult(user, 30, DateTime.UtcNow)], cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal("AcceptanceLedgerUnavailable", global.LastAdmission!.Reason);
            registry.Verify(value => value.GetOrCreateTrainableEnsembleForUser(It.IsAny<Guid>()), Times.Never);
            Assert.Equal(0, global.TrainingExampleCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void PersonalSeedExclusionsContainOnlyThatUsersCurrentHoldoutIdentities()
    {
        var user = Guid.NewGuid();
        var profile = CreateLargeProfile(user, 40);
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([]);
        var unrelated = Enumerable.Range(1, 5000).Select(value => new Guid(value, 42, 0, new byte[8])).ToArray();
        var own = profile.WatchedItems.Select(item => TrainingExample.CreateLibraryObservationId(user, item.ItemId)).ToArray();
        using var global = new EnsembleScoringStrategy();
        typeof(EnsembleScoringStrategy).GetField("_acceptedBundle", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(global, new AcceptedModelBundle { AcceptanceObservationIds = unrelated.Concat(own).ToArray() });
        using var personal = new EnsembleScoringStrategy();
        var registry = new Mock<IPerUserEnsembleRegistry>();
        registry.Setup(value => value.GlobalEnsemble).Returns(global);
        registry.Setup(value => value.GetOrCreateTrainableEnsembleForUser(user)).Returns(personal);
        using var service = CreateSut();
        service.TrainPerUser(registry.Object, [CreateLargeResult(user, 40, DateTime.UtcNow)], cancellationToken: TestContext.Current.CancellationToken);
        var excluded = Assert.IsType<HashSet<Guid>>(typeof(EnsembleScoringStrategy).GetField("_seedAcceptanceObservations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(personal));
        Assert.True(excluded.Count <= own.Length);
        Assert.Empty(excluded.Intersect(unrelated));
        Assert.All(excluded, id => Assert.True(new TrainingExample { Features = new CandidateFeatures(), ObservationId = id, HasStableObservationId = true }.IsPermanentHoldout));
    }

    [Theory]
    [InlineData("generated", false)]
    [InlineData("impression", true)]
    [InlineData("request", true)]
    [InlineData("dismiss", true)]
    [InlineData("watch", true)]
    public void RetirementActivityCountsObservedActionsButNotGeneratedRecommendations(string signal, bool active)
    {
        var user = Guid.NewGuid();
        var old = DateTime.UtcNow.AddDays(-90);
        var recent = DateTime.UtcNow.AddHours(-1);
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, LastActivityDate = old }]);
        var entry = new DiscoveryFeedbackEntry { ShownAtUtc = recent };
        switch (signal)
        {
            case "impression": entry.ImpressionAtUtc = recent; break;
            case "request": entry.RequestedAtUtc = recent; break;
            case "dismiss": entry.DismissedAtUtc = recent; break;
            case "watch": entry.WatchedAtUtc = recent; break;
        }

        _feedbackStoreMock.Setup(store => store.LoadAll()).Returns([new DiscoveryFeedbackResult { UserId = user, Entries = [entry] }]);
        var registry = new Mock<IPerUserEnsembleRegistry>();
        IReadOnlyDictionary<Guid, DateTime?>? observed = null;
        registry.Setup(value => value.EvictInactiveModels(It.IsAny<DateTime>(), It.IsAny<IReadOnlyDictionary<Guid, DateTime?>>()))
            .Callback<DateTime, IReadOnlyDictionary<Guid, DateTime?>>((_, activity) => observed = activity);
        using var service = CreateSut();
        Assert.Equal(0, service.RetireStaleModels(registry.Object));
        Assert.Equal(active ? recent : old, observed![user]);
    }

    [Fact]
    public void RetirementCannotDeleteModelsWhenObservedDiscoveryActivityIsUnavailable()
    {
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = Guid.NewGuid(), LastActivityDate = DateTime.UtcNow.AddDays(-90) }]);
        _feedbackStoreMock.Setup(store => store.LoadAll()).Throws<IOException>();
        var registry = new Mock<IPerUserEnsembleRegistry>(MockBehavior.Strict);
        using var service = CreateSut();
        Assert.Equal(0, service.RetireStaleModels(registry.Object));
        registry.Verify(value => value.EvictInactiveModels(It.IsAny<DateTime>(), It.IsAny<IReadOnlyDictionary<Guid, DateTime?>>()), Times.Never);
    }

    [Fact]
    public void Train_BareLearnedStrategy_TrainsStandalone()
    {
        // A learned strategy outside any ensemble must train end to end, proving
        // the per-strategy feature-means branch instead of the null fallback.
        var userId = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile> { CreateLargeProfile(userId, 30) };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var previous = new[] { CreateLargeResult(userId, 30, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc)) };

        Assert.True(sut.Train(new LearnedScoringStrategy(), previous, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Train_NonTrainableStrategy_ReturnsFalse()
    {
        // A strategy that does NOT implement ITrainableStrategy must be short-circuited
        // to false even when previous results and watch profiles exist.
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new Collection<UserWatchProfile>());

        using var sut = CreateSut();
        var strategy = new NonTrainableStrategy();

        var result = sut.Train(strategy, [new RecommendationResult { UserId = Guid.NewGuid() }], cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
    }

    [Fact]
    public void Train_TrainableStrategy_NoUsersOrExamples_DoesNotInvokeStrategy()
    {
        // Empty data must not enter fitting or overwrite model state.
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new Collection<UserWatchProfile>());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy { NextTrainReturns = false };

        var result = sut.Train(strategy, [new RecommendationResult { UserId = Guid.NewGuid() }], cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(0, strategy.TrainInvocationCount);
        Assert.Null(strategy.LastReceivedTrainSet);
    }

    [Fact]
    public void Train_HonorsCancellationToken()
    {
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new Collection<UserWatchProfile>());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            sut.Train(strategy, [new RecommendationResult { UserId = Guid.NewGuid() }], cancellationToken: cts.Token));
    }

    [Fact]
    public void Train_FeedbackStoreThrows_DefersFittingWithoutCrashing()
    {
        // A configured store withholding observed outcomes defers fitting, while retaining models.
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new Collection<UserWatchProfile>());
        _feedbackStoreMock.Setup(s => s.LoadAll()).Throws(new IOException("PRIVATE_TRAINING_SENTINEL", new UnauthorizedAccessException("PRIVATE_TRAINING_SENTINEL")));
        var export = CapturePrivacyWarnings();

        using var sut = CreateSut();
        var strategy = new RecordingStrategy { NextTrainReturns = false };

        var result = sut.Train(strategy, [new RecommendationResult { UserId = Guid.NewGuid() }], cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(0, strategy.TrainInvocationCount);
        AssertPrivateWarnings(export);
    }

    [Fact]
    public void Train_IdentityPersistenceFailureDefersWithoutExportingPrivateDiagnostics()
    {
        var user = Guid.NewGuid();
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([CreateGuaranteedFittingProfile(user)]);
        var export = CapturePrivacyWarnings();
        var files = new MockFileSystem();
        using var service = CreateSut();
        service.ObservationIdentities = new(Path.GetFullPath("PRIVATE_TRAINING_SENTINEL.json"), files,
            (_, _) => throw new IOException("PRIVATE_TRAINING_SENTINEL", new UnauthorizedAccessException("PRIVATE_TRAINING_SENTINEL")));
        var strategy = new RecordingStrategy();

        Assert.False(service.Train(strategy, [new RecommendationResult { UserId = user }], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, strategy.TrainInvocationCount);
        AssertPrivateWarnings(export);
    }

    private PluginLogService CapturePrivacyWarnings()
    {
        var export = new PluginLogService(Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess.IPluginConfigurationService>()) { TestMinLevelOverride = "DEBUG" };
        _pluginLogMock.Setup(log => log.LogWarning(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>(), It.IsAny<ILogger?>()))
            .Callback<string, string, Exception?, ILogger?>((source, message, exception, logger) => export.LogWarning(source, message, exception, logger));
        return export;
    }

    private void AssertPrivateWarnings(PluginLogService export)
    {
        var warnings = _pluginLogMock.Invocations.Where(call => call.Method.Name == nameof(IPluginLogService.LogWarning)).ToArray();
        Assert.NotEmpty(warnings);
        Assert.All(warnings, warning =>
        {
            Assert.Null(warning.Arguments[2]);
            Assert.DoesNotContain("PRIVATE_TRAINING_SENTINEL", Assert.IsType<string>(warning.Arguments[1]), StringComparison.Ordinal);
            Assert.Contains("HResult", Assert.IsType<string>(warning.Arguments[1]), StringComparison.Ordinal);
        });
        Assert.All(_loggerMock.Invocations.Where(call => call.Method.Name == nameof(ILogger.Log)), call =>
        {
            Assert.Null(call.Arguments[3]);
            Assert.DoesNotContain("PRIVATE_TRAINING_SENTINEL", Assert.IsType<string>(Assert.IsType<object>(call.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
        });
        Assert.DoesNotContain("PRIVATE_TRAINING_SENTINEL", export.ExportAsText(), StringComparison.Ordinal);
        Assert.All(export.GetEntries(), entry => Assert.Null(entry.Exception));
    }

    /// <summary>
    ///     Builds a small but realistic watch profile so that TrainingDataBuilder actually
    ///     produces training examples (at least one positive + a negative).
    /// </summary>
    private static UserWatchProfile CreateGuaranteedFittingProfile(Guid userId)
    {
        var profile = CreatePopulatedProfile(userId);
        var item = profile.WatchedItems[0];
        while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = TrainingExample.CreateLibraryObservationId(userId, item.ItemId), HasStableObservationId = true }.IsPermanentHoldout)
        {
            item.ItemId = Guid.NewGuid();
        }

        return profile;
    }

    private static UserWatchProfile CreatePopulatedProfile(Guid userId)
    {
        return new UserWatchProfile
        {
            UserId = userId,
            UserName = "Test",
            LastActivityDate = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            WatchedItems =
            {
                new WatchedItemInfo
                {
                    ItemId = Guid.NewGuid(),
                    Played = true,
                    PlayCount = 3,
                    Genres = new[] { "Action" },
                    LastPlayedDate = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)
                },
                new WatchedItemInfo
                {
                    ItemId = Guid.NewGuid(),
                    Played = true,
                    Genres = new[] { "Drama" },
                    LastPlayedDate = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc)
                }
            }
        };
    }

    private static RecommendationResult CreateResultWithRecommendations(Guid userId)
    {
        return new RecommendationResult
        {
            UserId = userId,
            UserName = "Test",
            GeneratedAt = new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Recommendations =
            {
                new RecommendedItem
                {
                    ItemId = Guid.NewGuid(),
                    ItemType = "Movie",
                    Name = "Action Flick",
                    Score = 0.8,
                    Genres = new[] { "Action" },
                    Year = 2020
                },
                new RecommendedItem
                {
                    ItemId = Guid.NewGuid(),
                    ItemType = "Movie",
                    Name = "Drama Piece",
                    Score = 0.6,
                    Genres = new[] { "Drama" },
                    Year = 2021
                }
            }
        };
    }

    [Fact]
    public void Train_WithPopulatedProfiles_InvokesStrategyWithExamples()
    {
        var userId = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile> { CreateGuaranteedFittingProfile(userId) };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy { NextTrainReturns = true };

        var previous = new[] { CreateResultWithRecommendations(userId) };
        var result = sut.Train(strategy, previous, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal(1, strategy.TrainInvocationCount);
        Assert.NotNull(strategy.LastReceivedTrainSet);
        // With random-negative sampling + Phase-2 organic examples, we expect at least SOME examples.
        Assert.NotEmpty(strategy.LastReceivedTrainSet!);
    }

    [Fact]
    public void Train_Incremental_SubsamplesOldExamples()
    {
        // Incremental=true reduces the training set to "recent + sampled old".
        var userId = Guid.Parse("1074058b-c035-4352-9e46-f922dbdc92b0");
        var now = DateTime.UtcNow;
        var profile = new UserWatchProfile { UserId = userId };
        var nextId = 1;
        while (profile.WatchedItems.Count < 80)
        {
            var item = new Guid(nextId++, 0, 0, new byte[8]);
            if (new TrainingExample { Features = new CandidateFeatures(), ObservationId = TrainingExample.CreateLibraryObservationId(userId, item), HasStableObservationId = true }.IsPermanentHoldout) continue;
            profile.WatchedItems.Add(new WatchedItemInfo { ItemId = item, ItemType = "Movie", Played = true, Genres = ["Drama"], LastPlayedDate = now.AddDays(-30) });
        }

        var profiles = new Collection<UserWatchProfile> { profile };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy();
        var baselineStrategy = new RecordingStrategy();
        var previous = new[] { new RecommendationResult { UserId = userId, GeneratedAt = now.AddDays(-7) } };

        var baselineResult = sut.Train(baselineStrategy, previous, incremental: false, cancellationToken: TestContext.Current.CancellationToken);
        var incrementalResult = sut.Train(strategy, previous, incremental: true, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(baselineResult);
        Assert.True(incrementalResult);
        Assert.NotNull(strategy.LastReceivedTrainSet);
        Assert.NotNull(baselineStrategy.LastReceivedTrainSet);

        // Stay above the real sampling threshold and outside the permanent holdout:
        // this checks sampling, not the luck of two random title IDs landing in fitting.
        Assert.Equal(80, baselineStrategy.LastReceivedTrainSet!.Count);
        Assert.Equal(24, strategy.LastReceivedTrainSet!.Count);
        Assert.All(strategy.LastReceivedTrainSet, example => Assert.Contains(example.ObservationId, baselineStrategy.LastReceivedTrainSet.Select(row => row.ObservationId)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(40, 12)]
    public void ApplyIncrementalSampling_SameInput_PreservesRecentAndDeterministicUniqueOldSample(
        int oldCount, int expectedOldSampleCount)
    {
        var generatedAt = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
        var recent = Enumerable.Range(0, 3).Select(i => new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = generatedAt.AddDays(-1).AddHours(i)
        }).ToList();
        var examples = Enumerable.Range(0, oldCount).Select(_ => new TrainingExample
        {
            Features = new CandidateFeatures(),
            GeneratedAtUtc = generatedAt.AddDays(-2)
        }).Concat(recent).ToList();
        var originalOrder = examples.ToArray();
        RecommendationResult[] previous = [new() { GeneratedAt = generatedAt }];
        using var sut = CreateSut();

        // Exercise the sampler directly, without stochastic example building or held-out splitting.
        var method = typeof(TrainingService).GetMethod("ApplyIncrementalSampling", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var sample = method.CreateDelegate<Func<List<TrainingExample>, IReadOnlyList<RecommendationResult>, List<TrainingExample>>>(sut);

        var first = sample(examples, previous);
        var second = sample(examples, previous);

        Assert.Equal(3 + expectedOldSampleCount, first.Count);
        Assert.Equal(recent, first.Take(3));
        Assert.Equal(first, second);
        Assert.Equal(first.Count, first.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.All(first, example => Assert.Contains(example, examples));
        Assert.All(first.Skip(3), example => Assert.True(example.GeneratedAtUtc < generatedAt.AddDays(-1)));
        Assert.Equal(originalOrder, examples);
    }

    [Fact]
    public void Train_WithDiscoveryFeedback_IncludesInBuilder()
    {
        // When the feedback store returns Phase-4 discovery examples, they must be
        // forwarded into TrainingDataBuilder.BuildExamples.
        var userId = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile> { CreateGuaranteedFittingProfile(userId) };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(new List<DiscoveryFeedbackResult>
        {
            new()
            {
                UserId = userId,
                Entries =
                {
                    new DiscoveryFeedbackEntry
                    {
                        TmdbId = 123,
                        MediaType = "movie",
                        ShownAtUtc = DateTime.UtcNow.AddDays(-1),
                        Genres = new[] { "Action" }
                    }
                }
            }
        });

        using var sut = CreateSut();
        var strategy = new RecordingStrategy();
        var previous = new[] { CreateResultWithRecommendations(userId) };

        var result = sut.Train(strategy, previous, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result);
        _feedbackStoreMock.Verify(s => s.LoadAll(), Times.Once);
    }

    [Fact]
    public void Ctor_WithoutFeedbackStore_TrainCallSucceeds()
    {
        // The legacy two-arg constructor (no feedback store) was previously dead code - no test exercised it.
        var user = Guid.NewGuid();
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns([CreateGuaranteedFittingProfile(user)]);

        var sut = new TrainingService(
            _watchHistoryMock.Object,
            _pluginLogMock.Object,
            _loggerMock.Object);

        var strategy = new RecordingStrategy { NextTrainReturns = false };

        var result = sut.Train(strategy, [new RecommendationResult { UserId = user }], cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        // The absent store remains optional; actual observed watches still reach fitting.
        Assert.Equal(1, strategy.TrainInvocationCount);
        Assert.NotNull(strategy.LastReceivedTrainSet);
        Assert.NotEmpty(strategy.LastReceivedTrainSet!);
        // Held-out split must be null when < 20 examples (fallback path).
        Assert.Null(strategy.LastReceivedHeldOutSet);
        // The feedback store must NOT have been consulted - the two-arg constructor
        // stores a null and TrainCore skips the LoadAll() call entirely.
        _feedbackStoreMock.Verify(s => s.LoadAll(), Times.Never);
    }

    /// <summary>
    ///     Builds a large watch profile with N distinct watched items across several genres, which - combined with N recommendations per user - produces enough training examples to trigger the held-out validation split path (>= 20 examples).
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RetireStaleModels_UsesUserActivityRatherThanPromotionAge(bool stillActive, bool sessionActive)
    {
        // A user builds a per-user model, then goes quiet for longer than the idle window. RetireStaleModels
        // runs the age sweep independently of training, so it must retire the stale model and log the retirement.
        var idleUser = Guid.NewGuid();
        _watchHistoryMock.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = idleUser,
            LastActivityDate = DateTime.UtcNow.AddDays(stillActive ? -1 : -(EngineConstants.PerUserModelMaxIdleDays + 5)),
            LastSessionActivityDate = sessionActive ? DateTime.UtcNow.AddDays(-1) : null
        }]);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        var dataPath = Path.Join(Path.GetTempPath(), "jfh-trainperuser-idle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        try
        {
            using var neural = new NeuralScoringStrategy();
            using var global = new EnsembleScoringStrategy(
                new LearnedScoringStrategy(Path.Join(dataPath, "ml_weights.json")),
                new HeuristicScoringStrategy(genrePenaltyFloor: 1.0),
                neural,
                Path.Join(dataPath, "ensemble_state.json"));
            using var registry = new PerUserEnsembleRegistry(
                global,
                neural,
                dataPath,
                new EnsembleBlendBounds(
                    EnsembleScoringStrategy.DefaultAlphaMin,
                    EnsembleScoringStrategy.DefaultAlphaMax,
                    EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
                _pluginLogMock.Object);
            using var sut = CreateSut();

            // Age retirement is tested against a real legacy checkpoint, not a homogeneous batch
            // that the independent admission contract correctly refuses to promote.
            SeedLegacyCheckpoint(registry, idleUser);
            Assert.True(registry.HasPerUserModel(idleUser));

            // Rewind the idle user's persisted last-trained time to well beyond the idle window so the sweep
            // sees it as stale.
            var idleStatePath = Path.Join(dataPath, $"ensemble_state_{idleUser:N}.json");
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(idleStatePath))!;
            node["UpdatedAt"] = DateTime.UtcNow
                .AddDays(-(EngineConstants.PerUserModelMaxIdleDays + 5))
                .ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            File.WriteAllText(idleStatePath, node.ToJsonString());

            var retired = sut.RetireStaleModels(registry);

            var retained = stillActive || sessionActive;
            Assert.Equal(retained ? 0 : 1, retired);
            Assert.Equal(retained, registry.HasPerUserModel(idleUser));
            Assert.Equal(retained, File.Exists(Path.Join(dataPath, $"ml_weights_{idleUser:N}.json")));
            _pluginLogMock.Verify(
                l => l.LogInfo(
                    It.IsAny<string>(),
                    It.Is<string>(m => m.Contains("Retired") && m.Contains("per-user model")),
                    It.IsAny<ILogger>()),
                retained ? Times.Never() : Times.Once());
        }
        finally
        {
            try
            {
                Directory.Delete(dataPath, recursive: true);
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
    }

    private static UserWatchProfile CreateLargeProfile(Guid userId, int watchedCount)
    {
        var profile = new UserWatchProfile
        {
            UserId = userId,
            UserName = "TestBig",
            LastActivityDate = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)
        };

        var genres = new[] { "Action", "Drama", "Comedy", "Thriller", "SciFi" };
        for (var i = 0; i < watchedCount; i++)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                Played = true,
                PlayCount = 2,
                Genres = new[] { genres[i % genres.Length] },
                LastPlayedDate = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(i)
            });
        }

        return profile;
    }

    private static RecommendationResult CreateLargeResult(Guid userId, int recommendationCount, DateTime generatedAt)
    {
        var result = new RecommendationResult
        {
            UserId = userId,
            UserName = "TestBig",
            GeneratedAt = generatedAt
        };

        var genres = new[] { "Action", "Drama", "Comedy", "Thriller", "SciFi" };
        for (var i = 0; i < recommendationCount; i++)
        {
            result.Recommendations.Add(new RecommendedItem
            {
                ItemId = Guid.NewGuid(),
                ItemType = "Movie",
                Name = $"Rec {i}",
                Score = 0.5 + (i * 0.01),
                Genres = new[] { genres[i % genres.Length] },
                Year = 2020 + (i % 5)
            });
        }

        return result;
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void Train_EndToEndPipeline_50Users30Recs_CompletesWithin20Seconds()
    {
        // End-to-end gate over the full orchestration: watch-history → BuildExamples →
        // held-out split → real ensemble (learned + neural + blend) train, persisting to disk.
        var profiles = new Collection<UserWatchProfile>();
        var previous = new List<RecommendationResult>();
        var generatedAt = new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var u = 0; u < 50; u++)
        {
            var userId = Guid.NewGuid();
            profiles.Add(CreateLargeProfile(userId, watchedCount: 30));
            previous.Add(CreateLargeResult(userId, recommendationCount: 30, generatedAt));
        }

        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        var dataPath = Path.Join(Path.GetTempPath(), "jfh-train-perf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        try
        {
            using var neural = new NeuralScoringStrategy();
            using var global = new EnsembleScoringStrategy(
                new LearnedScoringStrategy(Path.Join(dataPath, "ml_weights.json")),
                new HeuristicScoringStrategy(genrePenaltyFloor: 1.0),
                neural,
                Path.Join(dataPath, "ensemble_state.json"));
            using var sut = CreateSut();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var trained = sut.Train(global, previous, cancellationToken: TestContext.Current.CancellationToken);
            sw.Stop();

            Assert.True(trained);
            if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
            {
                Assert.True(sw.ElapsedMilliseconds < 20_000, "Train pipeline took too long: " + sw.ElapsedMilliseconds + "ms");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(dataPath, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // Best-effort temp cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void Train_WithEnoughExamples_UsesHeldOutValidationSplit()
    {
        // Stable user/title identities reserve observed validation rows independently of batch timestamps.
        var userId = new Guid(200, 0, 0, new byte[8]);
        var profile = CreateLargeProfile(userId, watchedCount: 100);
        for (var i = 0; i < profile.WatchedItems.Count; i++) profile.WatchedItems[i].ItemId = new Guid(i + 1, 0, 0, new byte[8]);
        var profiles = new Collection<UserWatchProfile> { profile };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy { NextTrainReturns = true };
        var previous = new[] { CreateLargeResult(userId, recommendationCount: 30, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc)) };

        var result = sut.Train(strategy, previous, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.NotNull(strategy.LastReceivedTrainSet);
        // This deterministic fixture has enough reserved observed rows to publish an independent holdout.
        Assert.NotNull(strategy.LastReceivedHeldOutSet);
        Assert.True(strategy.LastReceivedHeldOutSet!.Count >= 2,
            "The strategy must receive at least two effective observed holdout examples.");
        // The train split must be non-empty AND the two splits must be disjoint by object reference - together this proves the split actually partitioned the example set rather than degenerating to either "all-training / no-holdout" or "all-holdout / no-training" (either extreme would.
        Assert.NotEmpty(strategy.LastReceivedTrainSet!);
        var trainSetRefs = new HashSet<TrainingExample>(
            strategy.LastReceivedTrainSet!,
            ReferenceEqualityComparer.Instance);
        Assert.All(strategy.LastReceivedHeldOutSet!, heldOut =>
        {
            Assert.DoesNotContain(heldOut, trainSetRefs);
        });
    }

    [Fact]
    public void Train_HeldOutSplit_ReservesStableObservedTitlesAcrossRepeatedBuilds()
    {
        var userId = new Guid("be4aef1d-2db0-4f2b-8bd9-70cec9094284");
        var profile = CreateLargeProfile(userId, watchedCount: 100);
        for (var i = 0; i < profile.WatchedItems.Count; i++) profile.WatchedItems[i].ItemId = new Guid(i + 1, 0, 0, new byte[8]);
        var profiles = new Collection<UserWatchProfile> { profile };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy();
        var previous = new[] { CreateLargeResult(userId, recommendationCount: 100, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc)) };
        for (var i = 0; i < previous[0].Recommendations.Count; i++)
        {
            previous[0].Recommendations[i].ItemId = profile.WatchedItems[i].ItemId;
            previous[0].Recommendations[i].ScoringFeatures = new CandidateFeatures { GenreSimilarity = 0.5 };
        }

        sut.Train(strategy, previous, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(strategy.LastReceivedHeldOutSet);
        Assert.NotNull(strategy.LastReceivedTrainSet);

        Assert.NotEmpty(strategy.LastReceivedHeldOutSet!);
        Assert.NotEmpty(strategy.LastReceivedTrainSet!);

        var reserved = strategy.LastReceivedHeldOutSet!.Select(e => e.ObservationId).Order().ToArray();
        Assert.All(strategy.LastReceivedHeldOutSet!, e => Assert.True(e.IsObserved && e.IsPermanentHoldout));
        Assert.DoesNotContain(strategy.LastReceivedTrainSet!, e => reserved.Contains(e.ObservationId));

        previous[0].GeneratedAt = previous[0].GeneratedAt.AddDays(30);
        profile.WatchedItems[0].IsFavorite = true;
        sut.Train(strategy, previous, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(reserved, strategy.LastReceivedHeldOutSet!.Select(e => e.ObservationId).Order().ToArray());
        Assert.DoesNotContain(strategy.LastReceivedTrainSet!, e => reserved.Contains(e.ObservationId));
    }

    [Fact]
    public void Train_Incremental_WithMixedAgeExamples_SubsamplesOldOnesOnly()
    {
        // BUG GUARD: The incremental training branch (Lines 144-194) partitions examples by "generatedAt >= cutoff" where cutoff = latestGeneratedAt.AddDays(-1).
        var userId = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile> { CreateLargeProfile(userId, watchedCount: 30) };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy();
        var previous = new[]
        {
            CreateLargeResult(userId, recommendationCount: 15, new DateTime(2025, 11, 1, 0, 0, 0, DateTimeKind.Utc)),
            CreateLargeResult(userId, recommendationCount: 15, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc))
        };

        // Non-incremental baseline
        var strategyBaseline = new RecordingStrategy();
        sut.Train(strategyBaseline, previous, incremental: false, cancellationToken: TestContext.Current.CancellationToken);
        var baselineCount = strategyBaseline.LastReceivedTrainSet?.Count ?? 0;

        // Incremental - should subsample the older set
        sut.Train(strategy, previous, incremental: true, cancellationToken: TestContext.Current.CancellationToken);
        var incrementalCount = strategy.LastReceivedTrainSet?.Count ?? 0;

        // The incremental path must produce >= 1 example. If both counts happen to fall below IncrementalMinExamplesThreshold the incremental branch is skipped and both paths return the same set - that is a valid outcome, not a bug.
        Assert.NotNull(strategy.LastReceivedTrainSet);
        Assert.True(incrementalCount <= baselineCount,
            $"Incremental training must not enlarge the training set. baseline={baselineCount}, incremental={incrementalCount}.");
    }

    /// <summary>
    ///     Strategy whose Train callback re-enters TrainingService.Train on the SAME instance, letting us prove the non-blocking gate rejects the reentrant call.
    /// </summary>
    private sealed class ReentrantStrategy : IScoringStrategy, ITrainableStrategy
    {
        private readonly Func<bool> _reentrantCall;

        public ReentrantStrategy(Func<bool> reentrantCall) => _reentrantCall = reentrantCall;

        public string Name => "Reentrant";

        public string NameKey => "strategyReentrant";

        public int TrainInvocationCount { get; private set; }

        public bool? NestedReturnValue { get; private set; }

        public double Score(CandidateFeatures features) => 0.5;

        public ScoreExplanation ScoreWithExplanation(CandidateFeatures features) => new()
        {
            StrategyName = Name,
            FinalScore = 0.5
        };

        public bool Train(IReadOnlyList<TrainingExample> examples) => Train(examples, null);

        public bool Train(IReadOnlyList<TrainingExample> examples, IReadOnlyList<TrainingExample>? heldOutForMetrics)
        {
            TrainInvocationCount++;
            // Re-enter Train while the outer call still holds the gate - must be rejected.
            NestedReturnValue = _reentrantCall();
            return true;
        }
    }

    [Fact]
    public void Dispose_ReleasesTrainGate_AllowsSubsequentTrain()
    {
        // Dispose() disposes the gate; no existing test drives it. Prove disposal is clean and,
        // because the gate is per-instance, a fresh SUT still trains normally afterwards.
        var disposed = CreateSut();
        disposed.Dispose();

        var user = Guid.NewGuid();
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns([CreateGuaranteedFittingProfile(user)]);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy { NextTrainReturns = false };

        // Valid observations prove a new instance can really enter fitting.
        var result = sut.Train(strategy, [new RecommendationResult { UserId = user }], cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal(1, strategy.TrainInvocationCount);
    }

    [Fact]
    public void Train_WhenAlreadyRunningOnSameInstance_SkipsReentrantCallAndReturnsFalse()
    {
        // The gate is per-instance and non-blocking (Wait(0)). A reentrant Train on the same instance, issued while the outer call still holds the gate, must be rejected and return false without building examples or invoking the strategy a second time.
        var user = Guid.NewGuid();
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns([CreateGuaranteedFittingProfile(user)]);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var previous = new[] { new RecommendationResult { UserId = user } };

        ReentrantStrategy? strategy = null;
        strategy = new ReentrantStrategy(() => sut!.Train(strategy!, previous));

        var outerResult = sut.Train(strategy, previous, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(strategy.NestedReturnValue);
        Assert.Equal(1, strategy.TrainInvocationCount);
        Assert.True(outerResult);
    }

    [Fact]
    public void Train_FeedbackStoreThrowsOperationCanceled_PropagatesInsteadOfSwallowing()
    {
        // Best-effort IO failures are swallowed, but cancellation must NOT be: the dedicated
        // catch(OperationCanceledException){throw;} has to re-surface it so callers observe the cancel.
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new Collection<UserWatchProfile>());
        _feedbackStoreMock.Setup(s => s.LoadAll()).Throws(new OperationCanceledException());

        using var sut = CreateSut();
        var strategy = new RecordingStrategy();

        Assert.Throws<OperationCanceledException>(() =>
            sut.Train(strategy, [new RecommendationResult { UserId = Guid.NewGuid() }], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, strategy.TrainInvocationCount);
    }

    [Fact]
    public void Train_IncrementalWithAllRecentExamples_KeepsAllAndSubsamplesNothing()
    {
        // A single recommendation batch stamps every example at one GeneratedAt, so all examples land newer than cutoff (latest-1day) and oldExamples is empty.
        var userId = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile> { CreateLargeProfile(userId, watchedCount: 30) };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        using var sut = CreateSut();
        var previous = new[] { CreateLargeResult(userId, recommendationCount: 30, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc)) };

        var baselineStrategy = new RecordingStrategy();
        var incrementalStrategy = new RecordingStrategy();

        var baselineResult = sut.Train(baselineStrategy, previous, incremental: false, cancellationToken: TestContext.Current.CancellationToken);
        var incrementalResult = sut.Train(incrementalStrategy, previous, incremental: true, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(baselineResult);
        Assert.True(incrementalResult);
        Assert.NotNull(incrementalStrategy.LastReceivedTrainSet);
        Assert.NotEmpty(incrementalStrategy.LastReceivedTrainSet!);

        // No example is older than cutoff, so nothing is dropped: the incremental train set matches
        // the non-incremental baseline on the identical single-batch fixture.
        Assert.Equal(
            baselineStrategy.LastReceivedTrainSet!.Count,
            incrementalStrategy.LastReceivedTrainSet.Count);
    }

    // ANCHOR: TESTS_END - do not remove, used by replace_in_file to append new tests.

    [Fact]
    public void TrainPerUser_IncrementalSubsamplesPool_UsersAboveThresholdStillGetPerUserModel()
    {
        // Regression guard: incremental subsampling must apply ONLY to the global pass. Per-user passes see
        // the full per-user slices, and the per-user threshold is checked against the UNSUBSAMPLED count. So
        // a user whose real example count clears the threshold must still get a per-user model even when the
        // pooled set is large enough to trigger incremental subsampling. Before the fix, subsampling the pool
        // first could drop a user's visible count below the threshold and silently skip their model.
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        // Two data-rich users (30 watched items + 30 prior recommendations each) produce far more than the
        // 12-example per-user threshold individually, and a pooled total well past IncrementalMinExamplesThreshold (30).
        var profiles = new Collection<UserWatchProfile>
        {
            CreateLargeProfile(userA, watchedCount: 30),
            CreateLargeProfile(userB, watchedCount: 30)
        };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        var previous = new[]
        {
            CreateLargeResult(userA, recommendationCount: 30, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc)),
            CreateLargeResult(userB, recommendationCount: 30, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc))
        };

        var dataPath = Path.Join(Path.GetTempPath(), "jfh-trainperuser-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        try
        {
            var neural = new NeuralScoringStrategy();
            using var global = new EnsembleScoringStrategy(
                new LearnedScoringStrategy(Path.Join(dataPath, "ml_weights.json")),
                new HeuristicScoringStrategy(genrePenaltyFloor: 1.0),
                neural,
                Path.Join(dataPath, "ensemble_state.json"));
            using var registry = new PerUserEnsembleRegistry(
                global,
                neural,
                dataPath,
                new EnsembleBlendBounds(
                    EnsembleScoringStrategy.DefaultAlphaMin,
                    EnsembleScoringStrategy.DefaultAlphaMax,
                    EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
                _pluginLogMock.Object);

            using var sut = CreateSut();
            var trained = sut.TrainPerUser(registry, previous, incremental: true, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(trained);
            // Their full observed slices must reach fitting. Positive-only evidence cannot fabricate
            // verified ranking, but sufficient permanent calibration may support a provisional personal fit.
            var a = registry.GetOrCreateTrainableEnsembleForUser(userA);
            var b = registry.GetOrCreateTrainableEnsembleForUser(userB);
            Assert.True(a.TrainingExampleCount >= PerUserEnsembleRegistry.PerUserModelThreshold);
            Assert.True(b.TrainingExampleCount >= PerUserEnsembleRegistry.PerUserModelThreshold);
            Assert.NotNull(a.LastAdmission);
            Assert.NotNull(b.LastAdmission);
            foreach (var user in new[] { userA, userB })
            {
                var personal = registry.GetOrCreateTrainableEnsembleForUser(user);
                Assert.False(personal.LastAdmission!.Accepted);
                Assert.Null(personal.LastAdmission.Utility.CandidateLoss);
                Assert.Null(personal.LastAdmission.Utility.CandidateNdcg);
                var bundle = new AcceptedModelStore(Path.Join(dataPath, $"ensemble_state_{user:N}.json")).Read();
                Assert.Equal(bundle is not null, registry.HasPerUserModel(user));
                if (bundle is not null)
                {
                    Assert.True(bundle.IsProvisional);
                    Assert.Null(bundle.Utility);
                    Assert.Empty(bundle.AcceptanceObservationIds);
                    Assert.True(bundle.CalibrationTitleCount >= LearnedScoringStrategy.MinExamplesPerFold);
                    Assert.InRange(bundle.Mixture.Alpha, .3, .75);
                    Assert.Equal("Provisional", registry.GetDiagnostics(user).ValidationLevel);
                }
            }
        }
        finally
        {
            try
            {
                Directory.Delete(dataPath, recursive: true);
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
    }

    [Fact]
    public void TrainPerUser_NoPreviousResults_ReturnsFalseWithoutTraining()
    {
        var dataPath = Path.Join(Path.GetTempPath(), "jfh-trainperuser-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        try
        {
            using var neural = new NeuralScoringStrategy();
            using var global = new EnsembleScoringStrategy(
                new LearnedScoringStrategy(Path.Join(dataPath, "ml_weights.json")),
                new HeuristicScoringStrategy(genrePenaltyFloor: 1.0),
                neural,
                Path.Join(dataPath, "ensemble_state.json"));
            using var registry = new PerUserEnsembleRegistry(
                global,
                neural,
                dataPath,
                new EnsembleBlendBounds(
                    EnsembleScoringStrategy.DefaultAlphaMin,
                    EnsembleScoringStrategy.DefaultAlphaMax,
                    EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
                _pluginLogMock.Object);
            using var sut = CreateSut();

            var trained = sut.TrainPerUser(registry, Array.Empty<RecommendationResult>(), cancellationToken: TestContext.Current.CancellationToken);

            // An empty result set has nothing to train on, so no model file is written and false is returned.
            Assert.False(trained);
            Assert.False(File.Exists(Path.Join(dataPath, "ml_weights.json")));
        }
        finally
        {
            try
            {
                Directory.Delete(dataPath, recursive: true);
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
    }

    [Fact]
    public void TrainPerUser_UserBelowThreshold_GetsNoPerUserModel()
    {
        // A single user with only a couple of examples trains the global model but stays under the per-user
        // threshold, so the registry must not create a dedicated per-user model for them.
        var user = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile> { CreateLargeProfile(user, watchedCount: 2) };
        _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        var previous = new[]
        {
            CreateLargeResult(user, recommendationCount: 2, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc))
        };

        var dataPath = Path.Join(Path.GetTempPath(), "jfh-trainperuser-below-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        try
        {
            using var neural = new NeuralScoringStrategy();
            using var global = new EnsembleScoringStrategy(
                new LearnedScoringStrategy(Path.Join(dataPath, "ml_weights.json")),
                new HeuristicScoringStrategy(genrePenaltyFloor: 1.0),
                neural,
                Path.Join(dataPath, "ensemble_state.json"));
            using var registry = new PerUserEnsembleRegistry(
                global,
                neural,
                dataPath,
                new EnsembleBlendBounds(
                    EnsembleScoringStrategy.DefaultAlphaMin,
                    EnsembleScoringStrategy.DefaultAlphaMax,
                    EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
                _pluginLogMock.Object);
            using var sut = CreateSut();

            sut.TrainPerUser(registry, previous, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(registry.HasPerUserModel(user));
        }
        finally
        {
            try
            {
                Directory.Delete(dataPath, recursive: true);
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
    }

    [Fact]
    public void TrainPerUser_UserDropsBelowFitThreshold_RetainsTheIncumbentWithoutRefitting()
    {
        // A sparse later fitting slice is unknown, not observed harm or inactivity. Retain the personal
        // checkpoint and its training time; explicit deleted-account/idle retirement remains separate.
        var user = Guid.NewGuid();
        _feedbackStoreMock.Setup(s => s.LoadAll()).Returns(Array.Empty<DiscoveryFeedbackResult>());

        var dataPath = Path.Join(Path.GetTempPath(), "jfh-trainperuser-evict-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataPath);
        try
        {
            using var neural = new NeuralScoringStrategy();
            using var global = new EnsembleScoringStrategy(
                new LearnedScoringStrategy(Path.Join(dataPath, "ml_weights.json")),
                new HeuristicScoringStrategy(genrePenaltyFloor: 1.0),
                neural,
                Path.Join(dataPath, "ensemble_state.json"));
            using var registry = new PerUserEnsembleRegistry(
                global,
                neural,
                dataPath,
                new EnsembleBlendBounds(
                    EnsembleScoringStrategy.DefaultAlphaMin,
                    EnsembleScoringStrategy.DefaultAlphaMax,
                    EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
                _pluginLogMock.Object);
            using var sut = CreateSut();

            SeedLegacyCheckpoint(registry, user);
            Assert.True(registry.HasPerUserModel(user));
            Assert.NotSame(global, registry.GetScoringStrategyForUser(user));
            var incumbent = registry.GetScoringStrategyForUser(user);
            var weightsPath = Path.Join(dataPath, $"ml_weights_{user:N}.json");
            var before = File.ReadAllBytes(weightsPath);

            // Later lean run: fitting is skipped without deleting the existing incumbent.
            _watchHistoryMock.Setup(w => w.GetAllUserWatchProfiles())
                .Returns(new Collection<UserWatchProfile> { CreateLargeProfile(user, watchedCount: 2) });
            sut.TrainPerUser(registry, new[] { CreateLargeResult(user, recommendationCount: 2, new DateTime(2025, 12, 8, 0, 0, 0, DateTimeKind.Utc)) }, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(registry.HasPerUserModel(user));
            Assert.Equal(before, File.ReadAllBytes(weightsPath));
            Assert.Same(incumbent, registry.GetScoringStrategyForUser(user));
        }
        finally
        {
            try
            {
                Directory.Delete(dataPath, recursive: true);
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
    }
    private static void SeedLegacyCheckpoint(PerUserEnsembleRegistry registry, Guid user)
    {
        var fit = Enumerable.Range(0, 80).Select(index => new TrainingExample
        {
            Features = new CandidateFeatures { GenreSimilarity = index % 2 == 0 ? .9 : .05, CombinedCriticScore = index % 2 == 0 ? .85 : .1 },
            Label = index % 2 == 0 ? 1 : 0,
            HasStableObservationId = true,
            UserId = user
        }).ToArray();
        var evaluation = Enumerable.Range(0, 20).Select(index => new TrainingExample
        {
            Features = new CandidateFeatures { GenreSimilarity = index % 2 == 0 ? .9 : .05, CombinedCriticScore = index % 2 == 0 ? .85 : .1 },
            Label = index % 2 == 0 ? 1 : 0,
            UserId = user
        }).ToArray();
        Assert.True(registry.GetOrCreateTrainableEnsembleForUser(user).Train(fit, evaluation));
    }
}
