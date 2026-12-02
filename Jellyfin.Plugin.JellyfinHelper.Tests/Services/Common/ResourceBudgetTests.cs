using System.Reflection;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>Capacity deferral is non-destructive: no truncated population, model replacement or discarded history.</summary>
public sealed class ResourceBudgetTests
{
    [Fact]
    public void PressureDefersAFullBatchBeforeInventoryReadsOrGenerationSeedWrites()
    {
        var resources = new ResourceBudget(() => new ResourceUsage(99, 100, 0, 2_147_483_648, 8));
        var harness = EngineTestFactory.Create(resources: resources);
        using var engine = harness.Engine;
        var sequence = engine.GetType().GetField("_batchGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = sequence.GetValue(engine);
        Assert.Throws<InvalidOperationException>(() => engine.GetAllRecommendations(20, TestContext.Current.CancellationToken));
        Assert.Equal(before, sequence.GetValue(engine));
        harness.LibraryManager.Verify(library => library.GetItemList(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>()), Times.Never);
        harness.WatchHistory.Verify(history => history.GetAllUserWatchProfiles(), Times.Never);
        Assert.Equal(1, resources.Deferrals);
    }

    [Fact]
    public void ResidentModelCapacityKeepsExistingModelsAndDefersNewMaterialization()
    {
        using var global = new EnsembleScoringStrategy();
        using var registry = new PerUserEnsembleRegistry(global, null, null, new EnsembleBlendBounds(.15, .65, .1), Mock.Of<IPluginLogService>())
        {
            MaximumResidentModels = 2,
            Resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8))
        };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var one = registry.GetOrCreateTrainableEnsembleForUser(first);
        var two = registry.GetOrCreateTrainableEnsembleForUser(second);
        Assert.Throws<InvalidOperationException>(() => registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid()));
        Assert.Same(one, registry.GetOrCreateTrainableEnsembleForUser(first));
        Assert.Same(two, registry.GetOrCreateTrainableEnsembleForUser(second));
        Assert.Equal(2, registry.ResidentModelCount);
    }

    [Fact]
    public void TraktResultAndBackoffCapacityNeverDiscardAdmittedUsersCooldownsOrGrowWithoutBound()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new TraktCacheService(() => now) { MaximumUserEntries = 2 };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        foreach (var user in new[] { first, second, third })
        {
            now = now.AddSeconds(1);
            cache.SetPersonal(user, new DiscoveryResult { UserId = user });
            cache.SetTrending(user, new DiscoveryResult { UserId = user });
        }

        Assert.Equal(2, cache.CaptureStatistics().PersonalEntries);
        Assert.Equal(2, cache.CaptureStatistics().TrendingEntries);
        Assert.Null(cache.GetPersonal(first, TimeSpan.FromHours(12)));
        cache.MarkPersonalFailed(first, TimeSpan.FromSeconds(90));
        cache.MarkPersonalFailed(second, TimeSpan.FromSeconds(90));
        Assert.Null(cache.ReservePersonal(third));
        Assert.True(cache.IsPersonalBackoffActive(first));
        Assert.True(cache.IsPersonalBackoffActive(second));
        now = now.AddSeconds(91);
        var reservation = Assert.IsType<Guid>(cache.ReservePersonal(third));
        Assert.Equal(1, cache.CaptureStatistics().ActivePersonalReservations);
        cache.ReleasePersonal(reservation);
        Assert.Equal(0, cache.CaptureStatistics().ActivePersonalReservations);
    }

    [Fact]
    public void InvalidZeroCapacitiesCannotEnterUnboundedAdmissionLoops()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TraktCacheService { MaximumUserEntries = 0 });
        using var global = new EnsembleScoringStrategy();
        Assert.Throws<ArgumentOutOfRangeException>(() => new PerUserEnsembleRegistry(global, null, null, new(.15, .65, .1), Mock.Of<IPluginLogService>()) { MaximumResidentModels = 0 });
    }
}
