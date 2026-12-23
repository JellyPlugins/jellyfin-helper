using Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.ScheduledTasks;

/// <summary>Dependency-group admission fails before service access, preserving optional Discovery services.</summary>
public sealed class ServiceDependencyGroupTests
{
    [Fact]
    public void RuntimeGroupPreservesTheConsumersOriginalLoggerAndCategory()
    {
        var logger = Mock.Of<ILogger<SeerrDiscoveryService>>();
        var runtime = new SeerrDiscoveryRuntimeServices(null!, null!, null!, logger);
        Assert.Same(logger, runtime.Logger);
        Assert.IsType<ILogger<SeerrDiscoveryService>>(runtime.Logger, exactMatch: false);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("cleanup")]
    [InlineData("activity")]
    [InlineData("recommendations")]
    public void CleanupRejectsMissingServiceGroupsBeforeDereferencingTheirMembers(string missing)
    {
        var host = new HelperCleanupHostServices(null!, null!, null!, null!, null!, null!, null!);
        var cleanup = new HelperCleanupExecutionServices(null!, null!, null!, null!, null!, null!);
        var activity = new HelperCleanupActivityServices(null!, null!);
        var recommendations = new HelperCleanupRecommendationServices(null!, null!, null!, null!, null!, null!);
        var error = Assert.Throws<ArgumentNullException>(() => new HelperCleanupTask(
            missing == "host" ? null! : host,
            missing == "cleanup" ? null! : cleanup,
            missing == "activity" ? null! : activity,
            missing == "recommendations" ? null! : recommendations));
        Assert.Equal(missing, error.ParamName);
    }

    [Theory]
    [InlineData("core")]
    [InlineData("models")]
    [InlineData("runtime")]
    public void DiscoveryRejectsMissingRequiredGroupsBeforeDereferencingTheirMembers(string missing)
    {
        var core = new SeerrDiscoveryCoreServices(null!, null!, null!, null!);
        var models = new SeerrDiscoveryModelServices(null!, null!, null!);
        var runtime = new SeerrDiscoveryRuntimeServices(null!, null!, null!, null!);
        var error = Assert.Throws<ArgumentNullException>(() => new SeerrDiscoveryService(
            missing == "core" ? null! : core,
            missing == "models" ? null! : models,
            missing == "runtime" ? null! : runtime));
        Assert.Equal(missing, error.ParamName);
    }
}
