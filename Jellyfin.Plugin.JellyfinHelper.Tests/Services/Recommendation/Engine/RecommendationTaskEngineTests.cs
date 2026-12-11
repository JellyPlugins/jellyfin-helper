using System.Collections.ObjectModel;
using System.Reflection;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

public sealed class RecommendationTaskEngineTests
{
    [Fact]
    public async Task RecommendationTaskUsesReadOnlyNativeGenerationWithoutSavingOrTraining()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var cache = new Mock<IRecommendationCacheService>();
        var task = new RecommendationsTask(engine, cache.Object, harness.PluginLog.Object, harness.Logger.Object);
        var before = BatchCounter(engine);
        var values = new List<double>();
        await task.ExecuteAsync(new PluginConfiguration { RecommendationsTaskMode = TaskMode.DryRun }, new InlineProgress(values.Add), TestContext.Current.CancellationToken);
        Assert.Equal(before, BatchCounter(engine));
        cache.Verify(x => x.SaveResults(It.IsAny<IReadOnlyList<RecommendationResult>>()), Times.Never);
        Assert.Equal(100, values[^1]);
        Assert.False(((IRecommendationTaskEngine)engine).TrainForTask([], new InlineProgress(values.Add), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ReadOnlyTaskGenerationDoesNotAdvanceTheBatchCounter()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var taskEngine = Assert.IsType<IRecommendationTaskEngine>(engine, exactMatch: false);
        var values = new List<double>();
        var before = BatchCounter(engine);

        var first = taskEngine.GenerateForTask(20, false, new InlineProgress(values.Add), TestContext.Current.CancellationToken);
        var second = taskEngine.GenerateForTask(20, false, new InlineProgress(_ => throw new IOException("observer")), TestContext.Current.CancellationToken);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(before, BatchCounter(engine));
        Assert.Contains(35, values);
        taskEngine.GenerateForTask(20, true, new InlineProgress(values.Add), TestContext.Current.CancellationToken);
        Assert.Equal(before + 1, BatchCounter(engine));
    }

    [Fact]
    public void CompletedUsersProduceIntermediateGenerationObservations()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        harness.WatchHistory.Setup(x => x.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile>
        {
            new() { UserId = Guid.NewGuid(), UserName = "First" },
            new() { UserId = Guid.NewGuid(), UserName = "Second" },
        });
        var values = new List<double>();
        var observer = new InlineProgress(value => { lock (values) values.Add(value); });

        var results = ((IRecommendationTaskEngine)engine).GenerateForTask(20, false, observer, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Contains(values, value => value > 35 && value < 100);
        Assert.Contains(100, values);
    }

    private static int BatchCounter(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine engine)
        => (int)(typeof(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine).GetField("_batchGeneration", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(engine) ?? throw new InvalidOperationException("counter unavailable"));

    private sealed class InlineProgress(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }
}
