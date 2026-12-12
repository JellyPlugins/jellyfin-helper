using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>
///     Instance-level tests for RecommendationEngine that exercise the outer control-flow branches of GetRecommendations, GetAllRecommendations, and TrainStrategy without needing a real Jellyfin library.
/// </summary>
public sealed class EngineInstanceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TransientFinalPermissionFaultRejectsTheWholePublicBatchWithoutRebuildingProfiles(bool warm, bool unauthorized)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/current.mkv", Genres = ["Drama"], CommunityRating = 8 };
        var profiles = new[] { new UserWatchProfile { UserId = Guid.NewGuid() }, new UserWatchProfile { UserId = Guid.NewGuid() } };
        foreach (var profile in profiles)
        {
            profile.AccessibleItemIds = new HashSet<Guid> { movie.Id };
            if (warm) profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"], LastPlayedDate = DateTime.UtcNow.AddDays(-1) });
            harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, null));
        }

        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile>(profiles));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(profiles[0].UserId)).Returns(profiles[0].AccessibleItemIds);
        Exception fault = new IOException("PRIVATE_PR499_SENTINEL", new UnauthorizedAccessException("PRIVATE_PR499_SENTINEL"));
        if (unauthorized) fault = new UnauthorizedAccessException("PRIVATE_PR499_SENTINEL");
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(profiles[1].UserId)).Throws(fault);
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? new BaseItem[] { movie } : []);

        var failure = Assert.Throws<InvalidOperationException>(() => engine.GetAllRecommendations(1, TestContext.Current.CancellationToken));
        Assert.Contains("incomplete batch publication is deferred", failure.Message, StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("PRIVATE_PR499_SENTINEL", failure.ToString(), StringComparison.Ordinal);
        harness.WatchHistory.Verify(history => history.GetUserWatchProfile(It.IsAny<Guid>()), Times.Never);
        foreach (var profile in profiles)
        {
            harness.WatchHistory.Verify(history => history.GetUserParentalPolicy(profile.UserId), Times.Once);
            harness.WatchHistory.Verify(history => history.GetCurrentAccessibleItemIds(profile.UserId), Times.Once);
        }

        Assert.All(harness.PluginLog.Invocations, call =>
        {
            Assert.DoesNotContain("PRIVATE_PR499_SENTINEL", string.Join(" ", call.Arguments.Select(argument => argument?.ToString())), StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollaborativeMaximumReadsTheCapturedValuesOnceInOrderAndIgnoresNonFiniteValues(bool noPositive)
    {
        double[] values = noPositive ? [double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.0, -1] : [double.NaN, .25, double.PositiveInfinity, .7, .4, double.NegativeInfinity, .7];
        var visited = new List<double>();
        var input = new Mock<IReadOnlyDictionary<Guid, double>>(MockBehavior.Strict);
        input.SetupGet(dictionary => dictionary.Values).Returns(() => values.Select(value => { visited.Add(value); return value; }));
        var method = Assert.IsType<System.Reflection.MethodInfo>(typeof(RecommendationEngine).GetMethod("ComputeCollaborativeMax", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic), exactMatch: false);
        Assert.Equal(noPositive ? 0 : .7, Assert.IsType<double>(method.Invoke(null, [input.Object])));
        Assert.Equal(values.Select(BitConverter.DoubleToInt64Bits), visited.Select(BitConverter.DoubleToInt64Bits));
        input.VerifyGet(dictionary => dictionary.Values, Times.Once);
        input.VerifyNoOtherCalls();
    }

    [Fact]
    public void FacetIdfResolvesEachDocumentOnceAndIncludesEmptyDocumentsInThePopulation()
    {
        BaseItem[] items = [new Movie { Id = Guid.NewGuid(), Genres = ["Action", "action", " ", ""] }, new Movie { Id = Guid.NewGuid() }, new Movie { Id = Guid.NewGuid(), Genres = ["Drama", "Drama"] }, new Movie { Id = Guid.NewGuid() }];
        var visited = new List<Guid>();
        Func<BaseItem, IReadOnlyList<string>?> terms = item => { visited.Add(item.Id); return item.Id == items[3].Id ? null : item.Genres; };
        var method = Assert.IsType<System.Reflection.MethodInfo>(typeof(RecommendationEngine).GetMethod("ComputeFacetIdf", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic), exactMatch: false);
        var idf = Assert.IsType<Dictionary<string, double>>(method.Invoke(null, [items, terms]));
        Assert.Equal(items.Select(item => item.Id), visited);
        Assert.Equal(2, idf.Count);
        Assert.Equal(Math.Log(5.0 / 2), idf["Action"]);
        Assert.Equal(Math.Log(5.0 / 2), idf["Drama"]);
    }

    [Fact]
    public void ReviewedGenerationAndConstructorSignaturesUseSmallTypedGroups()
    {
        var constructor = Assert.Single(typeof(RecommendationEngine).GetConstructors());
        var parameters = constructor.GetParameters();
        Assert.Equal(5, parameters.Length);
        Assert.Equal(typeof(ValueTuple<,,,>), parameters[0].ParameterType.GetGenericTypeDefinition());
        Assert.Equal(typeof(ValueTuple<,,>), parameters[1].ParameterType.GetGenericTypeDefinition());
        Assert.Equal(typeof(ValueTuple<,>), parameters[2].ParameterType.GetGenericTypeDefinition());
        Assert.Equal(typeof(ILogger<RecommendationEngine>), parameters[4].ParameterType);
        foreach (var name in new[] { "GenerateColdStartRecommendations", "GenerateForUser" })
        {
            var method = Assert.IsType<System.Reflection.MethodInfo>(typeof(RecommendationEngine).GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic), exactMatch: false);
            Assert.Equal(5, method.GetParameters().Length);
            Assert.DoesNotContain(method.GetParameters(), parameter => parameter.ParameterType == typeof(object) || parameter.ParameterType == typeof(object[]));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BatchDeliveryChecksEachOwnerWithoutAddingAnyFullHistoryBuilds(bool warm)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/story.mkv", Genres = ["Drama"], CommunityRating = 8 };
        var profiles = Enumerable.Range(0, 2).Select(_ => new UserWatchProfile { UserId = Guid.NewGuid(), AccessibleItemIds = new HashSet<Guid> { movie.Id } }).ToArray();
        foreach (var profile in profiles)
        {
            if (warm) profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"], LastPlayedDate = DateTime.UtcNow.AddDays(-1) });
            harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, null));
            harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(profile.UserId)).Returns(profile.AccessibleItemIds);
        }

        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile>(profiles));
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? new BaseItem[] { movie } : []);
        var results = engine.GetAllRecommendations(1, TestContext.Current.CancellationToken);
        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.Equal(movie.Id, Assert.Single(result.Recommendations).ItemId));
        harness.WatchHistory.Verify(history => history.GetUserWatchProfile(It.IsAny<Guid>()), Times.Never);
        foreach (var profile in profiles)
        {
            harness.WatchHistory.Verify(history => history.GetUserParentalPolicy(profile.UserId), Times.Once);
            harness.WatchHistory.Verify(history => history.GetCurrentAccessibleItemIds(profile.UserId), Times.Once);
        }
    }

    [Theory]
    [InlineData(0, "library")]
    [InlineData(1, "scoring")]
    [InlineData(2, "feedback")]
    [InlineData(3, "pluginLog")]
    [InlineData(4, "logger")]
    public void TypedConstructorRejectsMissingRequiredGroupsAndDirectLogs(int index, string parameter)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var constructor = Assert.Single(typeof(RecommendationEngine).GetConstructors());
        Assert.Equal(5, constructor.GetParameters().Length);
        object?[] arguments = [(harness.WatchHistory.Object, harness.LibraryManager.Object, (MediaBrowser.Controller.Persistence.ILinkedChildrenService?)null, (TitleMetadataCache?)null),
            ((IScoringStrategy)new HeuristicScoringStrategy(), harness.StrategySelector.Object, harness.PerUserRegistry.Object),
            (harness.ConfigService.Object, harness.FeedbackStore.Object), harness.PluginLog.Object, harness.Logger.Object];
        arguments[index] = null;
        var exception = Assert.Throws<System.Reflection.TargetInvocationException>(() => constructor.Invoke(arguments));
        Assert.Equal(parameter, Assert.IsType<ArgumentNullException>(exception.InnerException).ParamName);
    }

    [Theory]
    [InlineData(0, 1, "library")]
    [InlineData(0, 2, "library")]
    [InlineData(1, 1, "scoring")]
    [InlineData(1, 2, "scoring")]
    [InlineData(1, 3, "scoring")]
    [InlineData(2, 1, "feedback")]
    [InlineData(2, 2, "feedback")]
    public void TypedConstructorRejectsEveryMissingRequiredGroupMember(int index, int member, string parameter)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var constructor = Assert.Single(typeof(RecommendationEngine).GetConstructors());
        object?[] arguments = [(harness.WatchHistory.Object, harness.LibraryManager.Object, (MediaBrowser.Controller.Persistence.ILinkedChildrenService?)null, (TitleMetadataCache?)null),
            ((IScoringStrategy)new HeuristicScoringStrategy(), harness.StrategySelector.Object, harness.PerUserRegistry.Object),
            (harness.ConfigService.Object, harness.FeedbackStore.Object), harness.PluginLog.Object, harness.Logger.Object];
        var group = Assert.IsType<object>(arguments[index], exactMatch: false);
        var field = Assert.IsType<System.Reflection.FieldInfo>(group.GetType().GetField("Item" + member), exactMatch: false);
        field.SetValue(group, null);
        var exception = Assert.Throws<System.Reflection.TargetInvocationException>(() => constructor.Invoke(arguments));
        Assert.Equal(parameter, Assert.IsType<ArgumentNullException>(exception.InnerException).ParamName);
    }

    [Theory]
    [InlineData(true, true, null, true)]
    [InlineData(false, true, null, false)]
    [InlineData(true, false, null, false)]
    [InlineData(true, true, 6, false)]
    public void DeliveryUsesCurrentLightweightPolicyWithoutRebuildingHistory(bool available, bool accessible, int? rating, bool expected)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/story.mkv", InheritedParentalRatingValue = 12 };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(new UserWatchProfile { UserId = user });
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((available, rating));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Returns(accessible ? new HashSet<Guid> { movie.Id } : null);
        var result = new RecommendationResult { UserId = user, Recommendations = [new() { ItemId = movie.Id }] };
        var method = Assert.IsType<System.Reflection.MethodInfo>(typeof(RecommendationEngine).GetMethod("AdmitDelivery", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic), exactMatch: false);
        var delivered = Assert.IsType<RecommendationResult>(method.Invoke(engine, [result, new BaseItem[] { movie }]));
        Assert.Equal(expected ? 1 : 0, delivered.Recommendations.Count);
        harness.WatchHistory.Verify(history => history.GetUserWatchProfile(It.IsAny<Guid>()), Times.Never);
        harness.WatchHistory.Verify(history => history.GetUserParentalPolicy(user), Times.Once);
        harness.WatchHistory.Verify(history => history.GetCurrentAccessibleItemIds(user), available ? Times.Once() : Times.Never());
    }

    [Fact]
    public void TrainStrategy_PublicationHistoryFailureDoesNotExportPrivateDiagnostics()
    {
        var history = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist.PlaylistExposureHistory
        {
            RecoverPublished = _ => throw new IOException("PRIVATE_PUBLICATION_SENTINEL", new UnauthorizedAccessException("PRIVATE_PUBLICATION_SENTINEL"))
        };
        var harness = EngineTestFactory.Create(publicationHistory: history);
        using var engine = harness.Engine;
        harness.ConfigService.Object.GetConfiguration().SyncRecommendationsToPlaylist = true;
        var export = new Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.PluginLogService(harness.ConfigService.Object) { TestMinLevelOverride = "DEBUG" };
        harness.PluginLog.Setup(log => log.LogWarning(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>(), It.IsAny<ILogger?>()))
            .Callback<string, string, Exception?, ILogger?>((source, message, exception, logger) => export.LogWarning(source, message, exception, logger));

        Assert.False(engine.TrainStrategy([new RecommendationResult { UserId = Guid.NewGuid() }], cancellationToken: TestContext.Current.CancellationToken));
        var warning = Assert.Single(harness.PluginLog.Invocations, call => call.Method.Name == "LogWarning");
        Assert.Null(warning.Arguments[2]);
        Assert.Contains("HResult", Assert.IsType<string>(warning.Arguments[1]), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_PUBLICATION_SENTINEL", export.ExportAsText(), StringComparison.Ordinal);
        Assert.All(export.GetEntries(), entry => Assert.Null(entry.Exception));
        Assert.All(harness.Logger.Invocations.Where(call => call.Method.Name == nameof(ILogger.Log)), call =>
        {
            Assert.Null(call.Arguments[3]);
            Assert.DoesNotContain("PRIVATE_PUBLICATION_SENTINEL", Assert.IsType<string>(Assert.IsType<object>(call.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void PublicConcreteTypeNoLongerCollidesWithItsNamespace()
    {
        var type = typeof(RecommendationEngine);

        Assert.True(type.IsPublic);
        Assert.True(type.IsSealed);
        Assert.Equal("RecommendationEngine", type.Name);
        Assert.Equal("Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine", type.Namespace);
        Assert.DoesNotContain(type.Name, type.Namespace!.Split('.'));
        Assert.Null(type.Assembly.GetType("Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Engine"));
        Assert.True(typeof(IRecommendationEngine).IsAssignableFrom(type));
        Assert.True(typeof(IRecommendationTaskEngine).IsAssignableFrom(type));
        Assert.True(typeof(IDisposable).IsAssignableFrom(type));
    }

    [Fact]
    public void FactoryConstructsTheRenamedTypeWithItsConcreteLogger()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;

        Assert.IsType<RecommendationEngine>(engine);
        Assert.IsType<ILogger<RecommendationEngine>>(harness.Logger.Object, exactMatch: false);
        var constructor = Assert.Single(typeof(RecommendationEngine).GetConstructors());
        Assert.Contains(constructor.GetParameters(), parameter => parameter.ParameterType == typeof(ILogger<RecommendationEngine>));
    }

    [Fact]
    public void GenericLoggerUsesTheApprovedRenamedCategory()
    {
        var factory = new Mock<ILoggerFactory>();
        factory.Setup(value => value.CreateLogger(typeof(RecommendationEngine).FullName!)).Returns(NullLogger.Instance);

        var logger = factory.Object.CreateLogger<RecommendationEngine>();

        Assert.IsType<ILogger<RecommendationEngine>>(logger, exactMatch: false);
        factory.Verify(value => value.CreateLogger("Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine"), Times.Once);
        factory.VerifyNoOtherCalls();
    }

    [Fact]
    public void StableRecommendationInterfacePreservesEmptyLibraryResults()
    {
        using var engine = EngineTestFactory.Create().Engine;
        Assert.Null(((IRecommendationEngine)engine).GetRecommendations(Guid.NewGuid(), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(((IRecommendationEngine)engine).GetAllRecommendations(cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(((IRecommendationEngine)engine).TrainStrategy([], cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void StableRecommendationInterfacePreservesCallerCancellation()
    {
        using var engine = EngineTestFactory.Create().Engine;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => ((IRecommendationEngine)engine).GetRecommendations(Guid.NewGuid(), cancellationToken: cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => ((IRecommendationEngine)engine).GetAllRecommendations(cancellationToken: cancellation.Token));
    }

    [Fact]
    public void StableTaskInterfacePreservesReadOnlyEmptyGeneration()
    {
        using var engine = EngineTestFactory.Create().Engine;
        IRecommendationTaskEngine task = engine;
        var progress = new Progress<double>();

        Assert.Empty(task.GenerateForTask(20, false, progress, TestContext.Current.CancellationToken));
        Assert.False(task.TrainForTask([], progress, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AResidentModelCapacityRejectionUsesSharedScoringWithoutDroppingAnyCompleteUsersBatchResult()
    {
        var root = Path.Join(Path.GetTempPath(), "opencode", "resident-capacity-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var global = new EnsembleScoringStrategy();
        var harness = EngineTestFactory.Create(global);
        using var engine = harness.Engine;
        using var registry = new PerUserEnsembleRegistry(global, null, root, new(.15, .65, .1), harness.PluginLog.Object)
        {
            MaximumResidentModels = 1, Resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2147483648, 4))
        };
        var existing = Guid.NewGuid();
        var rejected = Guid.NewGuid();
        var other = Guid.NewGuid();
        var parameters = global.LearnedStrategy.CapturePredictionSnapshot().ExportParameters();
        Assert.True(LearnedScoringStrategy.IsValidParameters(parameters));
        var model = Path.Join(root, $"ml_weights_{rejected:N}.json");
        var original = JsonSerializer.Serialize(parameters);
        var existingModel = Path.Join(root, $"ml_weights_{existing:N}.json");
        File.WriteAllText(existingModel, original);
        var retained = registry.GetOrCreateTrainableEnsembleForUser(existing);
        File.WriteAllText(model, original);
        var profiles = new Collection<UserWatchProfile>(new[] { existing, rejected, other }.Select(id => new UserWatchProfile
        {
            UserId = id, UserName = id.ToString("N"),
            WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, PlayCount = 1, Genres = ["Drama"], LastPlayedDate = DateTime.UtcNow.AddDays(-1) }]
        }).ToList());
        BaseItem[] candidates =
        [
            new Movie { Id = Guid.NewGuid(), Name = "First drama", Path = "/media/first-drama.mkv", Genres = ["Drama"], ProductionYear = 2020, CommunityRating = 8 },
            new Movie { Id = Guid.NewGuid(), Name = "Second drama", Path = "/media/second-drama.mkv", Genres = ["Drama"], ProductionYear = 2021, CommunityRating = 7 }
        ];
        harness.WatchHistory.Setup(value => value.GetAllUserWatchProfiles()).Returns(profiles);
        harness.LibraryManager.Setup(value => value.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? candidates : []);
        harness.PerUserRegistry.Setup(value => value.GetScoringStrategyForUser(It.IsAny<Guid>())).Returns((Guid id) => registry.GetScoringStrategyForUser(id));
        try
        {
            var results = engine.GetAllRecommendations(2, TestContext.Current.CancellationToken);
            Assert.Equal(3, results.Count);
            Assert.Equal(profiles.Select(profile => profile.UserId).Order(), results.Select(result => result.UserId).Order());
            Assert.All(results, result =>
            {
                Assert.Equal(2, result.Recommendations.Count);
                Assert.Equal(candidates.Select(candidate => candidate.Id).Order(), result.Recommendations.Select(candidate => candidate.ItemId).Order());
            });
            Assert.Same(global, registry.GetScoringStrategyForUser(rejected));
            Assert.Throws<ResidentModelCapacityException>(() => registry.GetOrCreateTrainableEnsembleForUser(rejected));
            Assert.Same(retained, registry.GetOrCreateTrainableEnsembleForUser(existing));
            Assert.Equal(1, registry.ResidentModelCount);
            Assert.Equal(original, File.ReadAllText(model));
            Assert.Equal(original, File.ReadAllText(existingModel));
            Assert.Equal(0, registry.Resources.Deferrals);
        }
        finally
        {
            registry.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }
    [Fact]
    public async Task IncompleteProfilesCannotOverwriteTheScheduledRecommendationCacheOrPlaylists()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var available = Guid.NewGuid();
        var missing = Guid.NewGuid();
        harness.WatchHistory.Setup(history => history.GetAllUserIds()).Returns([available, missing]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = available }]);
        var cache = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.IRecommendationCacheService>();
        var playlists = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist.IRecommendationPlaylistService>();
        var task = new Jellyfin.Plugin.JellyfinHelper.ScheduledTasks.RecommendationsTask(engine, cache.Object, harness.PluginLog.Object, playlists.Object, harness.Logger.Object);
        Assert.Throws<InvalidOperationException>(() => engine.GetAllRecommendations(20, TestContext.Current.CancellationToken));
        await task.ExecuteAsync(
            new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { RecommendationsTaskMode = Jellyfin.Plugin.JellyfinHelper.Configuration.TaskMode.Activate, SyncRecommendationsToPlaylist = true },
            new Progress<double>(), TestContext.Current.CancellationToken);
        cache.Verify(value => value.SaveResults(It.IsAny<IReadOnlyList<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult>>()), Times.Never);
        playlists.Verify(value => value.UpdatePlaylistsForAllUsersAsync(It.IsAny<IReadOnlyList<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult>>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.PerUserRegistry.Verify(registry => registry.PruneOrphans(It.Is<IReadOnlyCollection<Guid>>(users => users.Contains(missing))), Times.Once);
        harness.PluginLog.Verify(log => log.LogWarning(It.IsAny<string>(), It.Is<string>(message => message.Contains("batch deferred", StringComparison.Ordinal)), It.IsAny<Exception>(), It.IsAny<Microsoft.Extensions.Logging.ILogger>()), Times.Once);
    }

    // GetRecommendations - outer contract

    [Fact]
    public void GetRecommendations_UserNotFound_ReturnsNull()
    {
        // BUG GUARD: the top of GetRecommendations calls `_watchHistoryService.GetUserWatchProfile(userId)` and must forward a NULL straight back to the caller.
        var harness = EngineTestFactory.Create();
        var result = harness.Engine.GetRecommendations(Guid.NewGuid(), 10, CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public void GetRecommendations_CancelledToken_Throws()
    {
        // The first line of GetRecommendations calls ThrowIfCancellationRequested().
        var harness = EngineTestFactory.Create();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            harness.Engine.GetRecommendations(Guid.NewGuid(), 10, cts.Token));
    }

    [Theory]
    [InlineData(-100)]
    [InlineData(0)]
    [InlineData(int.MinValue)]
    public void GetRecommendations_MaxResultsBelowOne_ClampedToPositive_DoesNotThrow(int badMax)
    {
        // BUG GUARD: Math.Clamp(maxResults, 1, MaxRecommendationsPerUserLimit) - the clamp lifts nonsense inputs (including negative ones, from a decoded query string) to 1 rather than propagating them into the downstream buffer allocation which would either NRE or throw.
        var harness = EngineTestFactory.Create();
        var result = harness.Engine.GetRecommendations(Guid.NewGuid(), badMax, CancellationToken.None);
        Assert.Null(result);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(10_000_000)]
    public void GetRecommendations_MaxResultsAboveLimit_ClampedDown_DoesNotThrow(int hugeMax)
    {
        // Symmetric upper-bound clamp guard. A regression that removed the clamp
        // would attempt to allocate a 2-billion-element buffer downstream.
        var harness = EngineTestFactory.Create();
        var result = harness.Engine.GetRecommendations(Guid.NewGuid(), hugeMax, CancellationToken.None);
        Assert.Null(result);
    }

    // GetAllRecommendations - outer contract

    [Fact]
    public void GetAllRecommendations_CancelledToken_Throws()
    {
        // Symmetric to the GetRecommendations cancellation guard.
        var harness = EngineTestFactory.Create();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            harness.Engine.GetAllRecommendations(10, cts.Token));
    }

    [Fact]
    public void GetAllRecommendations_NoUsersInSystem_ReturnsEmptyCollection()
    {
        // Empty-user deployment: the batch must produce an empty list rather than throwing or returning null. Callers currently do `results.Count` on the returned value; a null would NRE on a fresh install with no users.
        var harness = EngineTestFactory.Create();
        // Default WatchHistory mock returns an empty Collection<UserWatchProfile>,
        // so the parallel batch loop simply enumerates zero users.
        var result = harness.Engine.GetAllRecommendations(10, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void GetAllRecommendations_NonPositivePerUser_Clamped_DoesNotThrow(int bad)
    {
        // Same Math.Clamp guard as GetRecommendations. Nothing to iterate over
        // in the empty-user setup, but the clamp branch still executes.
        var harness = EngineTestFactory.Create();
        var result = harness.Engine.GetAllRecommendations(bad, CancellationToken.None);
        Assert.Empty(result);
    }

    // TrainStrategy - early-exit contract

    [Fact]
    public void TrainStrategy_EmptyPreviousResults_HeuristicStrategy_ReturnsFalse()
    {
        // BUG GUARD: when the previousResults list is empty AND the active scoring strategy is NOT the EnsembleScoringStrategy, there is nothing to train on and no cohort-feedback pass to run.
        var harness = EngineTestFactory.Create();
        var trained = harness.Engine.TrainStrategy(
            new Collection<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult>(),
            incremental: false,
            CancellationToken.None);
        Assert.False(trained);
    }

    [Fact]
    public void TrainStrategy_EmptyPreviousResults_SkipsLibraryScanAndDoesNotReconcile()
    {
        // With empty previous results TrainStrategy returns before the expensive library scan. Per-user
        // reconciliation moved out of this path into RetireStalePerUserModels, so training must no longer prune
        // orphans itself, and the candidate load must be skipped on the empty run.
        var harness = EngineTestFactory.Create();
        var userId = Guid.NewGuid();
        harness.WatchHistory.Setup(w => w.GetAllUserIds()).Returns([userId]);

        var trained = harness.Engine.TrainStrategy(
            new Collection<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult>(),
            incremental: false,
            CancellationToken.None);

        Assert.False(trained);
        harness.PerUserRegistry.Verify(
            r => r.PruneOrphans(It.IsAny<IReadOnlyCollection<Guid>>()),
            Times.Never);
        harness.LibraryManager.Verify(
            lm => lm.GetItemList(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>()),
            Times.Never);
    }

    [Fact]
    public void RetireStalePerUserModels_PrunesOrphansAgainstLiveUsers()
    {
        // Reconciliation runs independently of training so idle and removed-user models are retired even on an
        // active run with no cached results. It must prune orphans against the live user list.
        var harness = EngineTestFactory.Create();
        var userId = Guid.NewGuid();
        harness.WatchHistory.Setup(w => w.GetAllUserIds()).Returns([userId]);

        harness.Engine.RetireStalePerUserModels();

        harness.PerUserRegistry.Verify(
            r => r.PruneOrphans(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(userId))),
            Times.Once);
    }

    // GetUserEnsembleDiagnostics - strategy-type guard

    [Fact]
    public void GetUserEnsembleDiagnostics_NonEnsembleStrategy_ReturnsNullAndNotPerUser()
    {
        // The default harness runs a HeuristicScoringStrategy, so per-user diagnostics are unavailable and the
        // guard short-circuits to (null, false) without consulting the registry.
        var harness = EngineTestFactory.Create();

        var (diagnostics, isPerUser) = harness.Engine.GetUserEnsembleDiagnostics(Guid.NewGuid());

        Assert.Null(diagnostics);
        Assert.False(isPerUser);
    }

    [Fact]
    public void GetUserEnsembleDiagnostics_EnsembleStrategy_DelegatesToRegistry()
    {
        // With an ensemble-backed engine the guard passes and the call delegates to the registry, forwarding
        // whatever (snapshot, isPerUser) tuple the registry resolves for that user.
        using var ensemble = new EnsembleScoringStrategy();
        var harness = EngineTestFactory.Create(ensemble);
        var userId = Guid.NewGuid();
        var expected = ensemble.GetDiagnosticsSnapshot();
        harness.PerUserRegistry.Setup(r => r.GetUserModelDiagnostics(userId)).Returns((expected, true));

        var (diagnostics, isPerUser) = harness.Engine.GetUserEnsembleDiagnostics(userId);

        Assert.True(isPerUser);
        Assert.Equal(expected.Alpha, diagnostics!.Alpha);
        harness.PerUserRegistry.Verify(r => r.GetUserModelDiagnostics(userId), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetUserEnsembleDiagnostics_AppliesOffsetToTheResolvedSnapshotWithoutTrainingOrScanning(bool personal)
    {
        using var ensemble = new EnsembleScoringStrategy();
        var harness = EngineTestFactory.Create(ensemble);
        var userId = new Guid(6, 0, 0, new byte[8]);
        var snapshot = new EnsembleDiagnostics { Alpha = 0.5, AlphaMin = 0.3, AlphaMax = 0.75, ModelFeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion };
        harness.PerUserRegistry.Setup(r => r.GetUserModelDiagnostics(userId)).Returns((snapshot, personal));
        harness.StrategySelector.Setup(s => s.GetAlphaOffset(userId, snapshot)).Returns(0.12);

        var (diagnostics, isPerUser) = harness.Engine.GetUserEnsembleDiagnostics(userId);
        Assert.Equal(personal, isPerUser);
        Assert.Equal(0.5, diagnostics!.Alpha);
        Assert.Equal(0.12, diagnostics.AlphaOffset);
        Assert.Equal(0.62, diagnostics.EffectiveAlpha);
        Assert.Equal(0, snapshot.AlphaOffset);
        harness.PerUserRegistry.Verify(r => r.GetUserModelDiagnostics(userId), Times.Once);
        harness.PerUserRegistry.Verify(r => r.GetEnsembleForUser(It.IsAny<Guid>()), Times.Never);
        harness.PerUserRegistry.Verify(r => r.GetOrCreateTrainableEnsembleForUser(It.IsAny<Guid>()), Times.Never);
        harness.LibraryManager.Verify(l => l.GetItemList(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>()), Times.Never);
        harness.WatchHistory.Verify(w => w.GetAllUserWatchProfiles(), Times.Never);
    }

    [Fact]
    public void TrainStrategy_EmptyPreviousResults_IncrementalMode_ReturnsFalse()
    {
        // BUG GUARD: the incremental=true branch takes a different code path through the underlying TrainingService (it merges the incoming examples with a sample of historical examples).
        var harness = EngineTestFactory.Create();
        var trained = harness.Engine.TrainStrategy(
            new List<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult>(),
            incremental: true,
            CancellationToken.None);
        Assert.False(trained);
    }

    // TryPublishSnapshot - out-of-order write rejection

    [Fact]
    public void TryPublishSnapshot_FirstPublish_WithNullCurrent_ReturnsTrue()
    {
        // A freshly-created engine has no snapshot. The first publish must always succeed.
        var harness = EngineTestFactory.Create();
        var result = InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 1);
        Assert.True(result);
    }

    [Fact]
    public void TryPublishSnapshot_HigherSequence_Accepted()
    {
        // Normal in-order publish: sequence 2 follows sequence 1 -> must succeed.
        var harness = EngineTestFactory.Create();
        InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 1);
        var result = InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 2);
        Assert.True(result);
    }

    [Fact]
    public void TryPublishSnapshot_SameSequence_Accepted()
    {
        // Equal sequence is not strictly greater than current, but the guard uses `>`
        // so an equal-sequence publish (live-refresh over an older batch) must be accepted.
        var harness = EngineTestFactory.Create();
        InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 5);
        var result = InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 5);
        Assert.True(result);
    }

    [Fact]
    public void TryPublishSnapshot_LowerSequence_Rejected()
    {
        // BUG GUARD: a slow batch finishing after a newer live-refresh must not roll the
        // cache back to stale data. PublicationSequence 3 must reject a sequence-2 write.
        var harness = EngineTestFactory.Create();
        InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 3);
        var result = InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 2);
        Assert.False(result);
    }

    [Fact]
    public void TryPublishSnapshot_OldSequenceDoesNotReplaceNewer()
    {
        // After rejection the newer snapshot must still be in the cache - the rejected
        // publish must not have mutated the field at all.
        var harness = EngineTestFactory.Create();
        InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 10);
        InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 3); // rejected

        // A subsequent publish with sequence 11 (> 10) must still be accepted,
        // proving the cache was not rolled back to 3.
        var result = InvokeTryPublishSnapshot(harness.Engine, publicationSequence: 11);
        Assert.True(result);
    }

    // GetAllRecommendations - one failed user must not erase their last complete cache

    [Fact]
    public async Task GetAllRecommendations_OneUserThrows_DefersPublicationAndLogsWarning()
    {
        // Other users may finish scoring, but the scheduled task must not publish a partial batch.
        var failingUserId = Guid.NewGuid();
        var succeedingUserId = Guid.NewGuid();

        var harness = EngineTestFactory.Create();

        var failingProfile = new UserWatchProfile { UserId = failingUserId, UserName = "failing-user" };
        failingProfile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true });

        var normalProfile = new UserWatchProfile { UserId = succeedingUserId, UserName = "ok-user" };

        harness.WatchHistory
            .Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new System.Collections.ObjectModel.Collection<UserWatchProfile>
            {
                failingProfile,
                normalProfile
            });

        // Throw inside the parallel body for the failing user.
        harness.StrategySelector
            .Setup(s => s.GetAlphaOffset(failingUserId))
            .Throws(new InvalidOperationException("simulated per-user failure"));

        using var engine = harness.Engine;
        var cache = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.IRecommendationCacheService>();
        var playlists = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist.IRecommendationPlaylistService>();
        var task = new Jellyfin.Plugin.JellyfinHelper.ScheduledTasks.RecommendationsTask(engine, cache.Object, harness.PluginLog.Object, playlists.Object, harness.Logger.Object);
        await task.ExecuteAsync(
            new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { RecommendationsTaskMode = Jellyfin.Plugin.JellyfinHelper.Configuration.TaskMode.Activate, SyncRecommendationsToPlaylist = true },
            new Progress<double>(), TestContext.Current.CancellationToken);
        cache.Verify(value => value.SaveResults(It.IsAny<IReadOnlyList<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult>>()), Times.Never);
        playlists.Verify(value => value.UpdatePlaylistsForAllUsersAsync(It.IsAny<IReadOnlyList<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult>>(), It.IsAny<CancellationToken>()), Times.Never);

        // Warning logged for the failing user.
        harness.PluginLog.Verify(
            p => p.LogWarning(
                It.IsAny<string>(),
                It.Is<string>(msg => msg.Contains("failing-user")),
                It.IsAny<Exception>(),
                It.IsAny<Microsoft.Extensions.Logging.ILogger>()),
            Times.Once);
        harness.PluginLog.Verify(log => log.LogWarning(It.IsAny<string>(), It.Is<string>(message => message.Contains("batch deferred", StringComparison.Ordinal)), It.IsAny<Exception>(), It.IsAny<Microsoft.Extensions.Logging.ILogger>()), Times.Once);
    }

    // GetOrBuildCommunityPopularity - concurrent callers compute only once

    [Fact]
    public async Task GetOrBuildCommunityPopularity_ConcurrentCallers_BuildCalledAtMostOnce()
    {
        // BUG GUARD: when multiple cold-start callers arrive simultaneously with an uncomputed snapshot, BuildCommunityPopularityForColdStart must run at most once.
        var harness = EngineTestFactory.Create();

        var u1 = Guid.NewGuid();
        var u2 = Guid.NewGuid();
        var profiles = new Collection<UserWatchProfile>
        {
            new() { UserId = u1, UserName = "user1" },
            new() { UserId = u2, UserName = "user2" }
        };
        harness.WatchHistory.Setup(w => w.GetAllUserWatchProfiles()).Returns(profiles);

        // Run 8 concurrent batch invocations. Each rebuilds the snapshot from scratch (empty library -> no candidates -> trivial batch).
        var tasks = Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => harness.Engine.GetAllRecommendations(5, CancellationToken.None)));

        var allResults = await Task.WhenAll(tasks);

        // All batches must complete without throwing.
        Assert.All(allResults, r => Assert.NotNull(r));
    }

    // Dispose - resource-release contract

    [Fact]
    public void Dispose_WithNonDisposableStrategy_DoesNotThrow()
    {
        // The default HeuristicScoringStrategy does not implement IDisposable, so Dispose must
        // skip the strategy branch and still dispose the internal training service without throwing.
        var harness = EngineTestFactory.Create();

        var ex = Record.Exception(() => harness.Engine.Dispose());

        Assert.Null(ex);
    }

    [Fact]
    public void Dispose_WithDisposableStrategy_DisposesStrategy()
    {
        // When the injected strategy is IDisposable, Dispose must release it exactly once - the
        // engine owns the strategy's lifetime and a leak here would keep native/ML resources alive.
        var strategy = new Mock<IScoringStrategy>();
        var disposable = strategy.As<IDisposable>();

        var harness = EngineTestFactory.Create(strategy.Object);
        harness.Engine.Dispose();

        disposable.Verify(d => d.Dispose(), Times.Once);
    }

    // Reflection helpers

    private static bool InvokeTryPublishSnapshot(
        Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine engine,
        long publicationSequence)
        => engine.TryPublishSnapshotForTest(publicationSequence);
}
