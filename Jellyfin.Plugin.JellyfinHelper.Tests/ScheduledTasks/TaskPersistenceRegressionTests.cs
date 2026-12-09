using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Activity;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Statistics;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.ScheduledTasks;

public sealed class TaskPersistenceRegressionTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "jfh-persistence-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CacheWritersDistinguishSuccessfulCommitsFromBlockedDestinations(bool blocked)
    {
        Directory.CreateDirectory(_root);
        var paths = TestMockFactory.CreateAppPaths(_root);
        if (blocked)
        {
            Directory.CreateDirectory(Path.Join(_root, "jellyfin-helper-recommendations-latest.json"));
            Directory.CreateDirectory(Path.Join(_root, "jellyfin-helper-useractivity-latest.json"));
            Directory.CreateDirectory(Path.Join(_root, "jellyfin-helper-statistics-latest.json"));
        }
        var recommendations = new RecommendationCacheService(paths.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<RecommendationCacheService>().Object);
        var activity = new UserActivityCacheService(paths.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<UserActivityCacheService>().Object);
        var statistics = new StatisticsCacheService(paths.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<StatisticsCacheService>().Object);

        Assert.Equal(!blocked, recommendations.TrySave([]));
        Assert.Equal(!blocked, activity.TrySave(new UserActivityResult()));
        Assert.Equal(!blocked, statistics.TrySave(new MediaStatisticsResult()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedRecommendationPersistenceOnlyCleansUpPlaylistsWhenSyncIsDisabled(bool syncEnabled)
    {
        var engine = new Mock<IRecommendationEngine>();
        engine.Setup(x => x.GetAllRecommendations(It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns([]);
        var cache = new RejectingRecommendationsCache();
        var playlists = new Mock<IRecommendationPlaylistService>();
        var log = TestMockFactory.CreatePluginLogService();
        var task = new RecommendationsTask(engine.Object, cache, log, playlists.Object, TestMockFactory.CreateLogger<RecommendationsTask>().Object);

        await task.ExecuteAsync(new PluginConfiguration { RecommendationsTaskMode = TaskMode.Activate, SyncRecommendationsToPlaylist = syncEnabled }, new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, cache.Attempts);
        playlists.Verify(x => x.UpdatePlaylistsForAllUsersAsync(It.IsAny<IReadOnlyList<RecommendationResult>>(), It.IsAny<CancellationToken>()), Times.Never);
        playlists.Verify(x => x.RemoveAllRecommendationPlaylistsAsync(It.IsAny<CancellationToken>()), syncEnabled ? Times.Never() : Times.Once());
        Assert.Contains(log.GetEntries("WARN", "Recommendations"), entry => entry.Message.Contains("persistence failed", StringComparison.Ordinal));
        Assert.DoesNotContain(log.GetEntries("INFO", "Recommendations"), entry => entry.Message.Contains("Saved to cache", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedActivityPersistenceNeverClaimsTheReportWasSaved()
    {
        var insights = new Mock<IUserActivityInsightsService>();
        insights.Setup(x => x.BuildActivityReport()).Returns(new UserActivityResult());
        var cache = new RejectingActivityCache();
        var log = TestMockFactory.CreatePluginLogService();
        var task = new UserActivityUpdateTask(insights.Object, cache, log, TestMockFactory.CreateLogger().Object);

        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, cache.Attempts);
        Assert.Contains(log.GetEntries("WARN", "UserActivity"), entry => entry.Message.Contains("not saved", StringComparison.Ordinal));
        Assert.DoesNotContain(log.GetEntries("INFO", "UserActivity"), entry => entry.Message.Contains("Saved to cache", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class RejectingRecommendationsCache : IRecommendationCacheService, ICachePersistence<IReadOnlyList<RecommendationResult>>
    {
        public int Attempts { get; private set; }
        public bool TrySave(IReadOnlyList<RecommendationResult> snapshot) { Attempts++; return false; }
        public void SaveResults(IReadOnlyList<RecommendationResult> results) => throw new InvalidOperationException("unconfirmed legacy call");
        public IReadOnlyList<RecommendationResult>? LoadResults() => [];
    }

    private sealed class RejectingActivityCache : IUserActivityCacheService, ICachePersistence<UserActivityResult>
    {
        public int Attempts { get; private set; }
        public bool TrySave(UserActivityResult snapshot) { Attempts++; return false; }
        public void SaveResult(UserActivityResult result) => throw new InvalidOperationException("unconfirmed legacy call");
        public UserActivityResult? LoadResult() => null;
    }
}
