using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.ScheduledTasks;

/// <summary>
///     Unit tests for <see cref="RecommendationsTask" />.
/// </summary>
public class RecommendationsTaskTests
{
    private readonly Mock<IRecommendationEngine> _recsEngineMock = new();
    private readonly Mock<IRecommendationCacheService> _recsCacheMock = new();
    private readonly Mock<IPluginLogService> _pluginLogMock = new();
    private readonly Mock<ILogger> _loggerMock = new();

    [Theory]
    [InlineData("io")]
    [InlineData("unauthorized")]
    [InlineData("allowed")]
    [InlineData("unavailable")]
    [InlineData("denied")]
    public async Task RealEngineFinalPermissionFaultDefersPublicationAndPreservesIncumbents(string boundary)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/current.mkv", Genres = ["Drama"], CommunityRating = 8 };
        var profiles = new[] { new UserWatchProfile { UserId = Guid.NewGuid() }, new UserWatchProfile { UserId = Guid.NewGuid() } };
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile>(profiles));
        foreach (var profile in profiles)
        {
            profile.AccessibleItemIds = new HashSet<Guid> { movie.Id };
            harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, null));
            harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(profile.UserId)).Returns(profile.AccessibleItemIds);
        }

        ConfigureFinalPermissionBoundary(harness, profiles[1].UserId, boundary);
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? new BaseItem[] { movie } : []);
        var original = profiles.Select(profile => new RecommendationResult { UserId = profile.UserId, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Score = .8 }] }).ToArray();
        IReadOnlyList<RecommendationResult> workingCache = original;
        var originalJson = JsonSerializer.Serialize(original);
        var managedPlaylists = profiles.ToDictionary(profile => profile.UserId, _ => Guid.NewGuid());
        var originalIds = managedPlaylists.OrderBy(pair => pair.Key).ToArray();
        var cache = new Mock<IRecommendationCacheService>();
        cache.Setup(service => service.LoadResults()).Returns(() => workingCache);
        cache.Setup(service => service.SaveResults(It.IsAny<IReadOnlyList<RecommendationResult>>())).Callback<IReadOnlyList<RecommendationResult>>(results => workingCache = results);
        var playlists = new Mock<IRecommendationPlaylistService>();
        playlists.Setup(service => service.UpdatePlaylistsForAllUsersAsync(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<RecommendationResult>, CancellationToken>((_, _) => managedPlaylists.Clear()).ReturnsAsync(new PlaylistSyncResult());
        playlists.Setup(service => service.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>())).Callback(() => managedPlaylists.Clear()).ReturnsAsync(2);
        var export = new PluginLogService(harness.ConfigService.Object) { TestMinLevelOverride = "DEBUG" };
        harness.PluginLog.Setup(log => log.LogWarning(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>(), It.IsAny<ILogger?>()))
            .Callback<string, string, Exception?, ILogger?>((category, message, exception, logger) => export.LogWarning(category, message, exception, logger));
        var task = new RecommendationsTask(engine, cache.Object, harness.PluginLog.Object, playlists.Object, harness.Logger.Object);
        await task.ExecuteAsync(new PluginConfiguration { RecommendationsTaskMode = TaskMode.Activate, SyncRecommendationsToPlaylist = true, MaxRecommendationsPerUser = 1 }, new Progress<double>(), TestContext.Current.CancellationToken);

        AssertPublicationOutcome(boundary, cache, playlists, original, workingCache);
        if (boundary is "io" or "unauthorized")
        {
            Assert.Equal(originalJson, JsonSerializer.Serialize(workingCache));
            Assert.Equal(originalIds, managedPlaylists.OrderBy(pair => pair.Key));
            harness.PluginLog.Verify(log => log.LogWarning(It.IsAny<string>(), It.Is<string>(message => message.Contains("batch deferred", StringComparison.Ordinal)), It.IsAny<Exception?>(), It.IsAny<ILogger?>()), Times.Once);
        }
        else
        {
            Assert.Empty(managedPlaylists);
        }
        harness.WatchHistory.Verify(history => history.GetUserWatchProfile(It.IsAny<Guid>()), Times.Never);
        Assert.All(harness.PluginLog.Invocations, call => Assert.DoesNotContain("PRIVATE_PR499_SENTINEL", string.Join(" ", call.Arguments.Select(argument => argument?.ToString())), StringComparison.Ordinal));
        Assert.DoesNotContain("PRIVATE_PR499_SENTINEL", export.ExportAsText(), StringComparison.Ordinal);
        Assert.All(harness.Logger.Invocations.Where(call => call.Method.Name == nameof(ILogger.Log)), call =>
            Assert.DoesNotContain("PRIVATE_PR499_SENTINEL", string.Join(" ", call.Arguments.Select(argument => argument?.ToString())), StringComparison.Ordinal));
    }

    private static void ConfigureFinalPermissionBoundary(EngineTestFactory.EngineHarness harness, Guid user, string boundary)
    {
        switch (boundary)
        {
            case "io":
                harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Throws(new IOException("PRIVATE_PR499_SENTINEL", new UnauthorizedAccessException("PRIVATE_PR499_SENTINEL")));
                break;
            case "unauthorized":
                harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Throws(new UnauthorizedAccessException("PRIVATE_PR499_SENTINEL"));
                break;
            case "unavailable":
                harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((false, null));
                break;
            case "denied":
                harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Returns(new HashSet<Guid>());
                break;
        }
    }

    private static void AssertPublicationOutcome(string boundary, Mock<IRecommendationCacheService> cache, Mock<IRecommendationPlaylistService> playlists, IReadOnlyList<RecommendationResult> original, IReadOnlyList<RecommendationResult> current)
    {
        if (boundary is "io" or "unauthorized")
        {
            cache.Verify(service => service.SaveResults(It.IsAny<IReadOnlyList<RecommendationResult>>()), Times.Never);
            playlists.Verify(service => service.UpdatePlaylistsForAllUsersAsync(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.Same(original, current);
        }
        else
        {
            cache.Verify(service => service.SaveResults(It.IsAny<IReadOnlyList<RecommendationResult>>()), Times.Once);
            playlists.Verify(service => service.UpdatePlaylistsForAllUsersAsync(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal(2, current.Count);
            Assert.Contains(current, result => result.Recommendations.Count == 1);
            Assert.Equal(boundary == "allowed" ? 0 : 1, current.Count(result => result.Recommendations.Count == 0));
        }

        playlists.Verify(service => service.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private RecommendationsTask CreateSut() =>
        new(_recsEngineMock.Object, _recsCacheMock.Object, _pluginLogMock.Object, _loggerMock.Object);

    [Fact]
    public async Task Execute_ActiveMode_TrainsAndSavesResults()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.Activate };
        var progress = new Mock<IProgress<double>>();
        var cached = new List<RecommendationResult>
        {
            new() { UserId = Guid.NewGuid(), Recommendations = new Collection<RecommendedItem> { new() { ItemId = Guid.NewGuid(), Score = 0.8 } } }
        };
        _recsCacheMock.Setup(x => x.LoadResults()).Returns(cached);
        _recsEngineMock.Setup(x => x.TrainStrategy(cached, true, It.IsAny<CancellationToken>())).Returns(true);

        var results = new List<RecommendationResult>
        {
            new() { UserId = Guid.NewGuid(), Recommendations = new Collection<RecommendedItem> { new() { ItemId = Guid.NewGuid(), Score = 0.9 } } }
        };
        _recsEngineMock.Setup(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>())).Returns(results);

        var sut = CreateSut();

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert
        _recsEngineMock.Verify(x => x.TrainStrategy(cached, true, It.IsAny<CancellationToken>()), Times.Once);
        _recsEngineMock.Verify(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>()), Times.Once);
        _recsCacheMock.Verify(x => x.SaveResults(results), Times.Once);
    }

    [Fact]
    public async Task Execute_DeactivateMode_DoesNotTrainOrGenerateOrSave()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.Deactivate };
        var progress = new Mock<IProgress<double>>();

        var sut = CreateSut();

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert - Deactivate is a true no-op: no training, no generation, no cache save
        _recsEngineMock.Verify(
            x => x.TrainStrategy(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _recsEngineMock.Verify(
            x => x.GetAllRecommendations(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _recsCacheMock.Verify(
            x => x.SaveResults(It.IsAny<IReadOnlyList<RecommendationResult>>()), Times.Never);
    }

    [Fact]
    public async Task Execute_DryRunMode_DoesNotSaveResults()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.DryRun };
        var progress = new Mock<IProgress<double>>();

        _recsCacheMock.Setup(x => x.LoadResults()).Returns(new List<RecommendationResult>());
        var results = new List<RecommendationResult>
        {
            new() { UserId = Guid.NewGuid(), Recommendations = new Collection<RecommendedItem> { new() { ItemId = Guid.NewGuid(), Score = 0.5 } } }
        };
        _recsEngineMock.Setup(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>())).Returns(results);

        var sut = CreateSut();

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert - DryRun does NOT persist to disk; the UI caches results in the browser instead
        _recsCacheMock.Verify(x => x.SaveResults(It.IsAny<IReadOnlyList<RecommendationResult>>()), Times.Never);
    }

    [Fact]
    public async Task Execute_TrainingFails_ContinuesWithGeneration()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.Activate };
        var progress = new Mock<IProgress<double>>();

        var cached = new List<RecommendationResult>
        {
            new() { UserId = Guid.NewGuid(), Recommendations = new Collection<RecommendedItem> { new() { ItemId = Guid.NewGuid(), Score = 0.7 } } }
        };
        _recsCacheMock.Setup(x => x.LoadResults()).Returns(cached);
        _recsEngineMock.Setup(x => x.TrainStrategy(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("Training failed"));

        var results = new List<RecommendationResult>();
        _recsEngineMock.Setup(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>())).Returns(results);

        var sut = CreateSut();

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert - generation still happens
        _recsEngineMock.Verify(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>()), Times.Once);

        // Assert - training failure is logged as a warning
        _pluginLogMock.Verify(
            x => x.LogWarning("Recommendations", It.Is<string>(s => s.Contains("training failed", StringComparison.OrdinalIgnoreCase)), It.IsAny<Exception>(), It.IsAny<ILogger>()),
            Times.Once);
    }

    [Fact]
    public async Task Execute_NoCachedResults_SkipsTraining()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.Activate };
        var progress = new Mock<IProgress<double>>();

        _recsCacheMock.Setup(x => x.LoadResults()).Returns(new List<RecommendationResult>());
        _recsEngineMock.Setup(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>()))
            .Returns(new List<RecommendationResult>());

        var sut = CreateSut();

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert
        _recsEngineMock.Verify(x => x.TrainStrategy(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Execute_CancellationRequested_Throws()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.Activate };
        var progress = new Mock<IProgress<double>>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var sut = CreateSut();

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.ExecuteAsync(config, progress.Object, cts.Token));
    }

    [Fact]
    public async Task Execute_ActiveWithPlaylistSync_CallsPlaylistService()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.Activate, SyncRecommendationsToPlaylist = true };
        var progress = new Mock<IProgress<double>>();
        var playlistMock = new Mock<IRecommendationPlaylistService>();
        _recsCacheMock.Setup(x => x.LoadResults()).Returns(new List<RecommendationResult>());
        var results = new List<RecommendationResult>();
        _recsEngineMock.Setup(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>())).Returns(results);
        playlistMock.Setup(x => x.UpdatePlaylistsForAllUsersAsync(results, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlaylistSyncResult());

        var sut = new RecommendationsTask(_recsEngineMock.Object, _recsCacheMock.Object, _pluginLogMock.Object, playlistMock.Object, _loggerMock.Object);

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert
        playlistMock.Verify(x => x.UpdatePlaylistsForAllUsersAsync(results, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_ActiveWithoutPlaylistSync_CleansUpOldPlaylists()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.Activate, SyncRecommendationsToPlaylist = false };
        var progress = new Mock<IProgress<double>>();
        var playlistMock = new Mock<IRecommendationPlaylistService>();
        _recsCacheMock.Setup(x => x.LoadResults()).Returns(new List<RecommendationResult>());
        _recsEngineMock.Setup(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>()))
            .Returns(new List<RecommendationResult>());
        playlistMock.Setup(x => x.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        var sut = new RecommendationsTask(_recsEngineMock.Object, _recsCacheMock.Object, _pluginLogMock.Object, playlistMock.Object, _loggerMock.Object);

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert
        playlistMock.Verify(x => x.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Once);
        playlistMock.Verify(x => x.UpdatePlaylistsForAllUsersAsync(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Execute_DeactivateWithPlaylistService_CleansUpOldPlaylists()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.Deactivate };
        var progress = new Mock<IProgress<double>>();
        var playlistMock = new Mock<IRecommendationPlaylistService>();
        playlistMock.Setup(x => x.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(3);

        var sut = new RecommendationsTask(_recsEngineMock.Object, _recsCacheMock.Object, _pluginLogMock.Object, playlistMock.Object, _loggerMock.Object);

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert - Deactivate should clean up old playlists when playlist service is available
        playlistMock.Verify(x => x.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Once);
        // But should NOT generate or train
        _recsEngineMock.Verify(
            x => x.TrainStrategy(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _recsEngineMock.Verify(
            x => x.GetAllRecommendations(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Execute_DryRun_NeverCallsPlaylistService()
    {
        // Arrange
        var config = new PluginConfiguration { RecommendationsTaskMode = TaskMode.DryRun, SyncRecommendationsToPlaylist = true };
        var progress = new Mock<IProgress<double>>();
        var playlistMock = new Mock<IRecommendationPlaylistService>();
        _recsEngineMock.Setup(x => x.GetAllRecommendations(20, It.IsAny<CancellationToken>()))
            .Returns(new List<RecommendationResult>());

        var sut = new RecommendationsTask(_recsEngineMock.Object, _recsCacheMock.Object, _pluginLogMock.Object, playlistMock.Object, _loggerMock.Object);

        // Act
        await sut.ExecuteAsync(config, progress.Object, CancellationToken.None);

        // Assert
        playlistMock.Verify(x => x.UpdatePlaylistsForAllUsersAsync(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<CancellationToken>()), Times.Never);
        playlistMock.Verify(x => x.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}
