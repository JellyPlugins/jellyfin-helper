using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Activity;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Link;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Statistics;
using Jellyfin.Plugin.JellyfinHelper.Services.Timeline;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using System.Collections.ObjectModel;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.ScheduledTasks;

/// <summary>
///     Tests for <see cref="HelperCleanupTask" />, the master orchestration task.
/// </summary>
public class HelperCleanupTaskTests
{
    private readonly Mock<ILogger<HelperCleanupTask>> _loggerMock;
    private readonly Mock<ISeerrIntegrationService> _seerrServiceMock;
    private readonly Mock<ISeerrDiscoveryService> _seerrDiscoveryServiceMock;
    private readonly Mock<IRecommendationPlaylistService> _playlistServiceMock;
    private readonly Mock<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.ITraktDiscoveryService> _traktDiscoveryMock;
    private readonly Mock<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklDiscoveryService> _simklDiscoveryMock;
    private readonly HelperCleanupTask _task;
    private readonly Mock<IMediaStatisticsService> _statistics;
    private readonly Mock<IGrowthTimelineService> _timeline;
    private readonly Mock<IRecommendationEngine> _recommendationEngine;
    private readonly ConfirmedStatisticsCache _statisticsCache;
    private PluginConfiguration _config;

    public HelperCleanupTaskTests()
    {
        var libraryManagerMock = TestMockFactory.CreateLibraryManager();
        var fileSystemMock = TestMockFactory.CreateFileSystem();
        var loggerFactoryMock = new Mock<ILoggerFactory>();
        _loggerMock = TestMockFactory.CreateLogger<HelperCleanupTask>();

        // Setup logger factory to return loggers for all required types. Fallback loggers use TestMockFactory.CreateLogger() so IsEnabled(...) returns true - matching production behavior and ensuring guarded Log(...) calls still execute in tests.
        loggerFactoryMock
            .Setup(f => f.CreateLogger(It.IsAny<string>()))
            .Returns((string categoryName) =>
            {
                if (categoryName.Contains("HelperCleanupTask")) return _loggerMock.Object;

                return TestMockFactory.CreateLogger().Object;
            });

        // Default: empty libraries so sub-tasks finish quickly
        libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);

        var statisticsServiceMock = TestMockFactory.CreateMediaStatisticsService();
        _statisticsCache = new ConfirmedStatisticsCache();
        var growthServiceMock = TestMockFactory.CreateGrowthTimelineService();
        _statistics = statisticsServiceMock;
        _timeline = growthServiceMock;

        // Setup mock-based config helper
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Activate,
            EmptyMediaFolderTaskMode = TaskMode.Activate,
            OrphanedSubtitleTaskMode = TaskMode.Activate,
            LinkRepairTaskMode = TaskMode.Activate
        };

        var configHelperMock = new Mock<ICleanupConfigHelper>();
        configHelperMock.Setup(c => c.GetConfig()).Returns(() => _config);
        configHelperMock.Setup(c => c.GetTrickplayTaskMode()).Returns(() => _config.TrickplayTaskMode);
        configHelperMock.Setup(c => c.GetEmptyMediaFolderTaskMode()).Returns(() => _config.EmptyMediaFolderTaskMode);
        configHelperMock.Setup(c => c.GetOrphanedSubtitleTaskMode()).Returns(() => _config.OrphanedSubtitleTaskMode);
        configHelperMock.Setup(c => c.GetLinkRepairTaskMode()).Returns(() => _config.LinkRepairTaskMode);
        configHelperMock.Setup(c => c.IsDryRunTrickplay()).Returns(() => _config.TrickplayTaskMode == TaskMode.DryRun);
        configHelperMock.Setup(c => c.IsDryRunEmptyMediaFolders())
            .Returns(() => _config.EmptyMediaFolderTaskMode == TaskMode.DryRun);
        configHelperMock.Setup(c => c.IsDryRunOrphanedSubtitles())
            .Returns(() => _config.OrphanedSubtitleTaskMode == TaskMode.DryRun);
        configHelperMock.Setup(c => c.IsDryRunLinkRepair())
            .Returns(() => _config.LinkRepairTaskMode == TaskMode.DryRun);
        configHelperMock.Setup(c => c.IsOldEnoughForDeletion(It.IsAny<string>())).Returns(true);
        configHelperMock.Setup(c => c.IsFileOldEnoughForDeletion(It.IsAny<string>())).Returns(true);
        configHelperMock.Setup(c => c.GetTrashPath(It.IsAny<string>()))
            .Returns<string>(lib => Path.Join(lib, ".trash"));
        configHelperMock.Setup(c => c.GetFilteredLibraryLocations(It.IsAny<ILibraryManager>()))
            .Returns<ILibraryManager>(_ => new List<string>());

        var trackingServiceMock = new Mock<ICleanupTrackingService>();
        var trashServiceMock = new Mock<ITrashService>();
        var linkRepairServiceMock = new Mock<ILinkRepairService>();
        _seerrServiceMock = new Mock<ISeerrIntegrationService>();
        _seerrServiceMock
            .Setup(s => s.CleanupExpiredRequestsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrCleanupResult());

        var userActivityInsightsMock = new Mock<IUserActivityInsightsService>();
        userActivityInsightsMock
            .Setup(s => s.BuildActivityReport())
            .Returns(new UserActivityResult());
        var userActivityCacheMock = new Mock<IUserActivityCacheService>();
        var recsEngineMock = new Mock<IRecommendationEngine>();
        _recommendationEngine = recsEngineMock;
        recsEngineMock
            .Setup(e => e.GetAllRecommendations(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(new Collection<RecommendationResult>());
        var recsCacheMock = new Mock<IRecommendationCacheService>();
        _playlistServiceMock = new Mock<IRecommendationPlaylistService>();

        _seerrDiscoveryServiceMock = new Mock<ISeerrDiscoveryService>();
        _traktDiscoveryMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.ITraktDiscoveryService>();
        _simklDiscoveryMock = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklDiscoveryService>();

        _task = new HelperCleanupTask(
            new(libraryManagerMock.Object, fileSystemMock.Object, TestMockFactory.CreatePluginLogService(), loggerFactoryMock.Object, statisticsServiceMock.Object, _statisticsCache, growthServiceMock.Object),
            new(configHelperMock.Object, trackingServiceMock.Object, trashServiceMock.Object, linkRepairServiceMock.Object, _seerrServiceMock.Object, TestMockFactory.CreateSecretProtector()),
            new(userActivityInsightsMock.Object, userActivityCacheMock.Object),
            new(recsEngineMock.Object, recsCacheMock.Object, _playlistServiceMock.Object, _seerrDiscoveryServiceMock.Object, _traktDiscoveryMock.Object, _simklDiscoveryMock.Object));
    }

    [Fact]
    public void Name_ReturnsHelperCleanup()
    {
        Assert.Equal("Helper Cleanup", _task.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatisticsPersistenceOutcomeIsHonestAndDoesNotSkipTimeline(bool saved)
    {
        _statisticsCache.SaveSucceeds = saved;
        var result = new MediaStatisticsResult();
        _statistics.Setup(service => service.CalculateStatisticsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(result);
        await _task.ExecuteAsync(new SynchronousProgress<double>(_ => { }), TestContext.Current.CancellationToken);
        Assert.Equal(1, _statisticsCache.Attempts);
        Assert.Same(result, _statisticsCache.LastAttempt);
        _timeline.Verify(service => service.ComputeTimelineAsync(It.IsAny<CancellationToken>()), Times.Once);
        if (saved)
        {
            VerifyLogContains("statistics scan completed and persisted", LogLevel.Information);
        }
        else
        {
            VerifyLogContains("statistics built but not persisted", LogLevel.Warning);
            VerifyLogNeverContains("statistics scan completed and persisted", LogLevel.Information);
        }
    }

    [Theory]
    [InlineData(TaskMode.Activate)]
    [InlineData(TaskMode.DryRun)]
    public async Task MetadataIsWarmedBeforeRecommendationsOnlyInTheBackgroundTask(TaskMode mode)
    {
        _config.RecommendationsTaskMode = mode;
        var warmup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _seerrDiscoveryServiceMock.Setup(service => service.WarmTitleMetadataAsync(It.IsAny<CancellationToken>()))
            .Callback(() => entered.TrySetResult()).Returns(warmup.Task);
        var execution = _task.ExecuteAsync(new Progress<double>(), TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        try
        {
            Assert.False(execution.IsCompleted);
            _recommendationEngine.Verify(engine => engine.GetAllRecommendations(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            warmup.TrySetResult();
            await execution;
        }

        _seerrDiscoveryServiceMock.Verify(service => service.WarmTitleMetadataAsync(It.IsAny<CancellationToken>()), Times.Once);
        _recommendationEngine.Verify(engine => engine.GetAllRecommendations(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OptionalMetadataFailureCannotPreventRecommendationGeneration()
    {
        _config.RecommendationsTaskMode = TaskMode.Activate;
        _seerrDiscoveryServiceMock.Setup(service => service.WarmTitleMetadataAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("optional provider unavailable"));
        await _task.ExecuteAsync(new Progress<double>(), TestContext.Current.CancellationToken);
        _recommendationEngine.Verify(engine => engine.GetAllRecommendations(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancellingMetadataWarmupStopsGenerationRatherThanSwallowingCancellation()
    {
        _config.RecommendationsTaskMode = TaskMode.Activate;
        _seerrDiscoveryServiceMock.Setup(service => service.WarmTitleMetadataAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _task.ExecuteAsync(new Progress<double>(), TestContext.Current.CancellationToken));
        _recommendationEngine.Verify(engine => engine.GetAllRecommendations(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Key_ReturnsHelperCleanup()
    {
        Assert.Equal("HelperCleanup", _task.Key);
    }

    [Fact]
    public void Category_ReturnsJellyfinHelper()
    {
        Assert.Equal("Jellyfin Helper", _task.Category);
    }

    [Fact]
    public void Description_IsNotEmpty()
    {
        Assert.False(string.IsNullOrWhiteSpace(_task.Description));
    }

    [Fact]
    public void GetDefaultTriggers_ReturnsSundayWeeklyTrigger()
    {
        var triggers = _task.GetDefaultTriggers().ToList();
        var trigger = Assert.Single(triggers);
        Assert.Equal(TaskTriggerInfoType.WeeklyTrigger, trigger.Type);
        Assert.Equal(DayOfWeek.Sunday, trigger.DayOfWeek);
    }

    [Fact]
    public async Task ExecuteAsync_AllDeactivated_SkipsAllTasks()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            RecommendationsTaskMode = TaskMode.Deactivate
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Skipping Trickplay Cleanup (deactivated in settings)", LogLevel.Information);
        VerifyLogContains("Skipping Empty Media Folder Cleanup (deactivated in settings)", LogLevel.Information);
        VerifyLogContains("Skipping Orphaned Subtitle Cleanup (deactivated in settings)", LogLevel.Information);
        VerifyLogContains("Skipping Link Repair (deactivated in settings)", LogLevel.Information);
        VerifyLogContains("Skipping Seerr Cleanup (deactivated in settings)", LogLevel.Information);
        VerifyLogContains("Skipping User Watch Activity (deactivated in settings)", LogLevel.Information);
        // Smart Recommendations is NOT skipped on Deactivate - it runs cleanup-only so it can purge previously-created recommendation playlists (switching Activate->Deactivate must not leave stale managed playlists behind).
        VerifyLogNeverContains("Skipping Smart Recommendations (deactivated in settings)", LogLevel.Information);
        VerifyLogContains("Skipping Seerr Discovery (deactivated in settings)", LogLevel.Information);
        VerifyLogContains("Helper Cleanup finished", LogLevel.Information);

        // The playlist purge must have been invoked on Deactivate.
        _playlistServiceMock.Verify(
            s => s.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);

        _seerrDiscoveryServiceMock.Verify(
            s => s.GenerateDiscoveryRecommendationsAsync(It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_AllActivated_RunsAllTasks()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Activate,
            EmptyMediaFolderTaskMode = TaskMode.Activate,
            OrphanedSubtitleTaskMode = TaskMode.Activate,
            LinkRepairTaskMode = TaskMode.Activate,
            SeerrCleanupTaskMode = TaskMode.Activate,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = "test-key",
            RecommendationsTaskMode = TaskMode.Activate,
            DiscoveryUserAccessEnabled = true
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Starting Trickplay Cleanup (Active)", LogLevel.Information);
        VerifyLogContains("Starting Empty Media Folder Cleanup (Active)", LogLevel.Information);
        VerifyLogContains("Starting Orphaned Subtitle Cleanup (Active)", LogLevel.Information);
        VerifyLogContains("Starting Link Repair (Active)", LogLevel.Information);
        VerifyLogContains("Starting Seerr Cleanup (Active)", LogLevel.Information);
        VerifyLogContains("Starting User Watch Activity (Active)", LogLevel.Information);
        VerifyLogContains("Starting Smart Recommendations (Active)", LogLevel.Information);
        VerifyLogContains("Helper Cleanup finished", LogLevel.Information);

        // Verify the Seerr Discovery subtask was invoked
        _seerrDiscoveryServiceMock.Verify(
            s => s.GenerateDiscoveryRecommendationsAsync(It.IsAny<CancellationToken>()),
            Times.Once);
        VerifyLogContains("Generating discovery recommendations...", LogLevel.Information);

        // Trakt sourcing defaults to off, so no refresh happens even with Discovery on.
        _traktDiscoveryMock.Verify(
            d => d.RefreshAllAsync(It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_DryRunMode_LogsDryRunLabel()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.DryRun,
            EmptyMediaFolderTaskMode = TaskMode.DryRun,
            OrphanedSubtitleTaskMode = TaskMode.DryRun,
            LinkRepairTaskMode = TaskMode.DryRun,
            SeerrCleanupTaskMode = TaskMode.DryRun,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = "test-key",
            RecommendationsTaskMode = TaskMode.DryRun
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Starting Trickplay Cleanup (Dry Run)", LogLevel.Information);
        VerifyLogContains("Starting Empty Media Folder Cleanup (Dry Run)", LogLevel.Information);
        VerifyLogContains("Starting Orphaned Subtitle Cleanup (Dry Run)", LogLevel.Information);
        VerifyLogContains("Starting Link Repair (Dry Run)", LogLevel.Information);
        VerifyLogContains("Starting Seerr Cleanup (Dry Run)", LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_MixedModes_HandlesEachCorrectly()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Activate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.DryRun,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Starting Trickplay Cleanup (Active)", LogLevel.Information);
        VerifyLogContains("Skipping Empty Media Folder Cleanup (deactivated in settings)", LogLevel.Information);
        VerifyLogContains("Starting Orphaned Subtitle Cleanup (Dry Run)", LogLevel.Information);
        VerifyLogContains("Skipping Link Repair (deactivated in settings)", LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_CancellationRequested_StopsProcessing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _task.ExecuteAsync(new Progress<double>(), cts.Token));
    }

    [Fact]
    public async Task ExecuteAsync_ProgressReaches100()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate
        };

        var reportedValues = new List<double>();
        var progress = new SynchronousProgress<double>(reportedValues.Add);

        await _task.ExecuteAsync(progress, CancellationToken.None);

        Assert.Contains(100.0, reportedValues);
        Assert.Equal(100.0, reportedValues[^1]);
    }

    [Fact]
    public async Task ProgressCannotReachCompletionWhileTheFinalStatisticsAndTimelineAreStillRunning()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate, EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate, LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate, RecommendationsTaskMode = TaskMode.Deactivate,
        };
        var statistics = new TaskCompletionSource<MediaStatisticsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeline = new TaskCompletionSource<GrowthTimelineResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statisticsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timelineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _statistics.Setup(x => x.CalculateStatisticsAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            statisticsStarted.SetResult();
            return statistics.Task;
        });
        _timeline.Setup(x => x.ComputeTimelineAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            timelineStarted.SetResult();
            return timeline.Task;
        });
        var values = new List<double>();
        var execution = _task.ExecuteAsync(new SynchronousProgress<double>(values.Add), TestContext.Current.CancellationToken);
        await statisticsStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(100, values);
        statistics.SetResult(new MediaStatisticsResult());
        await timelineStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(100, values);
        timeline.SetResult(new GrowthTimelineResult());
        await execution;
        Assert.Equal(100, values[^1]);
    }

    [Fact]
    public async Task ExecuteAsync_ProgressIsReportedForEachSubTask()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            RecommendationsTaskMode = TaskMode.Deactivate
        };

        var reportedValues = new List<double>();
        var progress = new SynchronousProgress<double>(reportedValues.Add);

        await _task.ExecuteAsync(progress, CancellationToken.None);

        // At least 7 reports (one per sub-task boundary, plus internal sub-progress)
        Assert.True(reportedValues.Count >= 7,
            $"Expected at least 7 progress reports, got {reportedValues.Count}");
        // All values should be non-decreasing and end at ~100
        for (var i = 1; i < reportedValues.Count; i++)
        {
            Assert.True(reportedValues[i] >= reportedValues[i - 1],
                $"Progress should be non-decreasing: [{i - 1}]={reportedValues[i - 1]}, [{i}]={reportedValues[i]}");
        }

        Assert.InRange(reportedValues[^1], 100.0 - 0.01, 100.0 + 0.01);
    }

    [Fact]
    public async Task ExecuteAsync_AllActivated_LogsFinishedForEachTask()
    {
        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Finished Trickplay Cleanup", LogLevel.Information);
        VerifyLogContains("Finished Empty Media Folder Cleanup", LogLevel.Information);
        VerifyLogContains("Finished Orphaned Subtitle Cleanup", LogLevel.Information);
        VerifyLogContains("Finished Link Repair", LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_TrashEnabled_RunsTrashPurge()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            UseTrash = true,
            TrashRetentionDays = 30,
            TrashFolderPath = ".jellyfin-trash"
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Running trash purge (retention: 30 days)", LogLevel.Information);
        VerifyLogContains("Trash purge completed", LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_TrashDisabled_SkipsTrashPurge()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            UseTrash = false,
            TrashRetentionDays = 30
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogNeverContains("Running trash purge", LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_SeerrActivated_NotConfigured_LogsSkipped()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Activate,
            SeerrUrl = "",
            SeerrApiKey = ""
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Seerr not configured", LogLevel.Information);
        VerifySeerrNeverCalled();
    }

    [Fact]
    public async Task ExecuteAsync_SeerrActivated_OnlyUrlSet_LogsSkipped()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Activate,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = ""
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Seerr not configured", LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_SeerrDryRun_Configured_LogsDryRunMode()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.DryRun,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = "test-key",
            SeerrCleanupAgeDays = 180
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Starting Seerr Cleanup (Dry Run)", LogLevel.Information);
        VerifyLogContains("Max age: 180 days", LogLevel.Information);
        VerifySeerrCalledWith("http://localhost:5055", "test-key", 180, true);
    }

    [Fact]
    public async Task ExecuteAsync_TraktDryRun_RefreshesCaches()
    {
        // Trakt refresh only warms caches, so dry run refreshes instead of skipping.
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            RecommendationsTaskMode = TaskMode.DryRun,
            DiscoveryUserAccessEnabled = true,
            TraktSourcingEnabled = true
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Refreshing Trakt discovery caches (Dry Run - cache only)...", LogLevel.Information);
        _traktDiscoveryMock.Verify(
            d => d.RefreshAllAsync(It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_TraktActivated_RefreshesCachesOnce()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            RecommendationsTaskMode = TaskMode.Activate,
            DiscoveryUserAccessEnabled = true,
            TraktSourcingEnabled = true
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Refreshing Trakt discovery caches...", LogLevel.Information);
        _traktDiscoveryMock.Verify(
            d => d.RefreshAllAsync(It.IsAny<CancellationToken>()),
            Times.Once);
    }

    public static TheoryData<TaskMode, bool, bool, bool, bool> DiscoverySurfaceGateCases() => new()
    {
        // mode, discoveryAccess, traktSourcing, expectSeerrDiscovery, expectTraktRefresh
        { TaskMode.Deactivate, false, false, false, false },
        { TaskMode.Deactivate, true, false, false, false },
        { TaskMode.Deactivate, false, true, false, false },
        { TaskMode.Deactivate, true, true, false, false },
        { TaskMode.Activate, false, false, false, false },
        { TaskMode.Activate, true, false, true, false },
        { TaskMode.Activate, false, true, false, false },
        { TaskMode.Activate, true, true, true, true },
        { TaskMode.DryRun, false, false, false, false },
        { TaskMode.DryRun, true, false, true, false },
        { TaskMode.DryRun, false, true, false, false },
        { TaskMode.DryRun, true, true, true, true },
    };

    [Theory]
    [MemberData(nameof(DiscoverySurfaceGateCases))]
    public async Task ExecuteAsync_DiscoverySurfaceTasks_OnlyRunWithDiscoveryAccess(
        TaskMode mode, bool discoveryEnabled, bool traktEnabled, bool expectSeerr, bool expectTrakt)
    {
        // Seerr generation needs Discovery access, Trakt refresh additionally needs its flag.
        // Dry run still warms both caches without persisting. Stored flags are never reset here.
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            RecommendationsTaskMode = mode,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = "test-key",
            DiscoveryUserAccessEnabled = discoveryEnabled,
            TraktSourcingEnabled = traktEnabled
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        _seerrDiscoveryServiceMock.Verify(
            s => s.GenerateDiscoveryRecommendationsAsync(It.IsAny<CancellationToken>()),
            expectSeerr ? Times.Once() : Times.Never());
        _traktDiscoveryMock.Verify(
            d => d.RefreshAllAsync(It.IsAny<CancellationToken>()),
            expectTrakt ? Times.Once() : Times.Never());
        Assert.Equal(discoveryEnabled, _config.DiscoveryUserAccessEnabled);
        Assert.Equal(traktEnabled, _config.TraktSourcingEnabled);
    }

    [Theory]
    [InlineData(TaskMode.Activate, true, true, true)]
    [InlineData(TaskMode.DryRun, true, true, true)]
    [InlineData(TaskMode.Deactivate, true, true, false)]
    [InlineData(TaskMode.Activate, false, true, false)]
    [InlineData(TaskMode.Activate, true, false, false)]
    public async Task ExecuteAsync_SimklTrending_NeedsDiscoveryAccessAndSimkl(
        TaskMode mode, bool discoveryEnabled, bool simklEnabled, bool expectRefresh)
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            RecommendationsTaskMode = mode,
            DiscoveryUserAccessEnabled = discoveryEnabled,
            SimklSourcingEnabled = simklEnabled
        };

        await _task.ExecuteAsync(new Progress<double>(), TestContext.Current.CancellationToken);

        _simklDiscoveryMock.Verify(
            d => d.RefreshTrendingAsync(It.IsAny<CancellationToken>()),
            expectRefresh ? Times.Once() : Times.Never());
        // Only public trending files: no user's list, and so no account call, is ever touched.
        _simklDiscoveryMock.VerifyNoOtherCalls();
        _traktDiscoveryMock.Verify(d => d.RefreshAllAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("SIMKL Discovery", _task.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_DiscoveryEnabled_SeerrNotConfigured_StillDelegatesToService()
    {
        // The task gates on the access flag only. The Seerr setup check lives in the
        // service, which skips with its own log when Url or Key are missing.
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            RecommendationsTaskMode = TaskMode.Activate,
            SeerrUrl = string.Empty,
            SeerrApiKey = string.Empty,
            DiscoveryUserAccessEnabled = true,
            TraktSourcingEnabled = false
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        _seerrDiscoveryServiceMock.Verify(
            s => s.GenerateDiscoveryRecommendationsAsync(It.IsAny<CancellationToken>()),
            Times.Once());
        _traktDiscoveryMock.Verify(
            d => d.RefreshAllAsync(It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_SeerrDeactivated_SkipsEvenIfConfigured()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = "test-key"
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Skipping Seerr Cleanup (deactivated in settings)", LogLevel.Information);
        VerifyLogNeverContains("Starting Seerr Cleanup", LogLevel.Information);
        VerifySeerrNeverCalled();
    }

    [Fact]
    public async Task ExecuteAsync_SeerrActivated_LogsFinishedSummary()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Activate,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = "test-key",
            SeerrCleanupAgeDays = 365
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Starting Seerr Cleanup (Active)", LogLevel.Information);
        VerifyLogContains("Task finished.", LogLevel.Information);
        VerifySeerrCalledWith("http://localhost:5055", "test-key", 365, false);
    }

    [Fact]
    public async Task ExecuteAsync_SeerrSkipCertValidation_ForwardsFlag()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Activate,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = "test-key",
            SeerrCleanupAgeDays = 365,
            SeerrSkipCertificateValidation = true
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        _seerrServiceMock.Verify(
            s => s.CleanupExpiredRequestsAsync("http://localhost:5055", "test-key", 365, false, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_TrashEnabledRetentionZero_SkipsTrashPurge()
    {
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Deactivate,
            UseTrash = true,
            TrashRetentionDays = 0,
            TrashFolderPath = ".jellyfin-trash"
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogNeverContains("Running trash purge", LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_SeerrActivated_NonPositiveCleanupAge_SkipsAndDoesNotCallSeerr()
    {
        // Seerr is configured, but a non-positive cleanup age is invalid: the task must reject it
        // and never issue a deletion call that could purge every request under a bad threshold.
        _config = new PluginConfiguration
        {
            TrickplayTaskMode = TaskMode.Deactivate,
            EmptyMediaFolderTaskMode = TaskMode.Deactivate,
            OrphanedSubtitleTaskMode = TaskMode.Deactivate,
            LinkRepairTaskMode = TaskMode.Deactivate,
            SeerrCleanupTaskMode = TaskMode.Activate,
            SeerrUrl = "http://localhost:5055",
            SeerrApiKey = "test-key",
            SeerrCleanupAgeDays = 0
        };

        await _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        VerifyLogContains("Invalid Seerr cleanup age '0'", LogLevel.Warning);
        VerifySeerrNeverCalled();
    }

    private sealed class ConfirmedStatisticsCache : IStatisticsCacheService, ICachePersistence<MediaStatisticsResult>
    {
        public bool SaveSucceeds { get; set; } = true;
        public int Attempts { get; private set; }
        public MediaStatisticsResult? LastAttempt { get; private set; }

        public bool TrySave(MediaStatisticsResult snapshot)
        {
            Attempts++;
            LastAttempt = snapshot;
            return SaveSucceeds;
        }

        public void SaveLatestResult(MediaStatisticsResult result) => throw new InvalidOperationException("Unconfirmed legacy save must not be used.");
        public MediaStatisticsResult? LoadLatestResult() => null;
    }

    private void VerifySeerrCalledWith(string url, string apiKey, int ageDays, bool dryRun)
    {
        _seerrServiceMock.Verify(
            s => s.CleanupExpiredRequestsAsync(url, apiKey, ageDays, dryRun, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private void VerifySeerrNeverCalled()
    {
        _seerrServiceMock.Verify(
            s => s.CleanupExpiredRequestsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private void VerifyLogContains(string messagePart, LogLevel level)
    {
        _loggerMock.Verify(
            x => x.Log(
                level,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v!.ToString()!.Contains(messagePart)),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);
    }

    private void VerifyLogNeverContains(string messagePart, LogLevel level)
    {
        _loggerMock.Verify(
            x => x.Log(
                level,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v!.ToString()!.Contains(messagePart)),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    /// <summary>
    ///     A synchronous implementation of IProgress that invokes the callback immediately.
    /// </summary>
    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value)
        {
            handler(value);
        }
    }
}
