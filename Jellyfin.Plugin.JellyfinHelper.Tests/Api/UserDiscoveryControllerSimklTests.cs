using System.Security.Claims;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>Tests the SIMKL endpoints of UserDiscoveryController: access gates, states, syncing and caps.</summary>
[Collection("ConfigOverride")]
public sealed class UserDiscoveryControllerSimklTests : IDisposable
{
    private readonly Mock<ISeerrDiscoveryService> _discovery = new();
    private readonly Mock<IDiscoveryFeedbackStore> _feedback = new();
    private readonly Mock<ITraktDiscoveryService> _trakt = new();
    private readonly Mock<IOfficialTraktPluginReader> _traktPlugin = new();
    private readonly Mock<ISimklDiscoveryService> _simkl = new();
    private readonly Mock<ISimklHistorySyncService> _sync = new();
    private readonly Mock<IOfficialSimklPluginReader> _simklPlugin = new();
    private readonly Mock<ISimklHistoryStore> _histories = new();
    private readonly Mock<IPluginConfigurationService> _configuration = new();
    private readonly PluginConfiguration _config = new() { SimklSourcingEnabled = true, DiscoveryUserAccessEnabled = true };
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly string _cacheFile = Path.GetTempFileName();
    private readonly DiscoveryCacheService _cache;

    public UserDiscoveryControllerSimklTests()
    {
        _cache = new DiscoveryCacheService(
            Mock.Of<JellyfinHelper.Services.PluginLog.IPluginLogService>(), Mock.Of<ILogger<DiscoveryCacheService>>(), filePath: _cacheFile);
        _configuration.Setup(service => service.GetConfiguration()).Returns(_config);
        _discovery.SetupGet(service => service.MaxVisiblePerUser).Returns(10);
        _discovery.Setup(service => service.FilterConsumedItems(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>()))
            .Returns((Guid _, DiscoveryResult result) => result);
        _simklPlugin.Setup(plugin => plugin.IsPresent()).Returns(true);
        _sync.Setup(sync => sync.GetState(It.IsAny<Guid>())).Returns(SimklUserState.Ready);
        UserDiscoveryController.ClearRateLimitState();
    }

    public void Dispose()
    {
        _memory.Dispose();
        File.Delete(_cacheFile);
    }

    public static TheoryData<string, string> Gates()
    {
        var data = new TheoryData<string, string>();
        foreach (var endpoint in new[] { "status", "personal", "sync", "trending" })
        {
            data.Add(endpoint, "discovery-access-disabled");
            data.Add(endpoint, "simkl-disabled");
            data.Add(endpoint, "plugin-absent");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Gates))]
    public async Task EveryEndpointIsForbiddenBeforeAnythingIsAsked(string endpoint, string gate)
    {
        if (gate == "discovery-access-disabled") _config.DiscoveryUserAccessEnabled = false;
        if (gate == "simkl-disabled") _config.SimklSourcingEnabled = false;
        if (gate == "plugin-absent") _simklPlugin.Setup(plugin => plugin.IsPresent()).Returns(false);

        var error = Assert.IsType<ObjectResult>(await Call(CreateController(Guid.NewGuid()), endpoint));

        Assert.Equal(StatusCodes.Status403Forbidden, error.StatusCode);
        Assert.Equal(
            gate == "discovery-access-disabled"
                ? "Discovery user access is disabled by the administrator."
                : "SIMKL is not enabled by the administrator.",
            Assert.IsType<RequestResult>(error.Value).Message);
        _sync.VerifyNoOtherCalls();
        _simkl.VerifyNoOtherCalls();
        _histories.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("status")]
    [InlineData("personal")]
    [InlineData("sync")]
    [InlineData("trending")]
    public async Task EveryEndpointRequiresACurrentUser(string endpoint)
    {
        Assert.IsType<UnauthorizedResult>(await Call(CreateController(), endpoint));

        _sync.VerifyNoOtherCalls();
        _simkl.VerifyNoOtherCalls();
        _histories.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(SimklUserState.NotLinked, "notLinked", false)]
    [InlineData(SimklUserState.SignInAgain, "signInAgain", true)]
    [InlineData(SimklUserState.Importing, "importing", true)]
    [InlineData(SimklUserState.Ready, "ready", true)]
    [InlineData(SimklUserState.Unavailable, "unavailable", true)]
    public async Task EveryStateIsReportedAndOnlyReadyBuildsAList(SimklUserState state, string name, bool linked)
    {
        var user = Guid.NewGuid();
        _sync.Setup(sync => sync.GetState(user)).Returns(state);
        _simkl.Setup(service => service.GetPersonalAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(ResultWith(user, 1));

        var response = Envelope(await CreateController(user).GetMySimkl(TestContext.Current.CancellationToken));

        Assert.Equal(name, response.State);
        Assert.Equal(linked, response.Linked);
        Assert.Equal(state == SimklUserState.Ready, response.Result is not null);
        _simkl.Verify(
            service => service.GetPersonalAsync(user, TestContext.Current.CancellationToken),
            state == SimklUserState.Ready ? Times.Once() : Times.Never());
        _sync.Verify(sync => sync.RequestSync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task StatusOnlyNeitherBuildsNorDeliversNorSyncs()
    {
        var user = Guid.NewGuid();
        SavedRevision(user, 42);

        var response = Envelope(await CreateController(user).GetMySimkl(TestContext.Current.CancellationToken, statusOnly: true));

        Assert.True(response.Linked);
        Assert.Equal("ready", response.State);
        Assert.Equal(42, response.Revision);
        Assert.Null(response.Result);
        Assert.Equal(0, _memory.Count);
        _simkl.VerifyNoOtherCalls();
        _sync.Verify(sync => sync.RequestSync(It.IsAny<Guid>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevisionIsZeroWithoutAReadableHistory(bool statusOnly)
    {
        var user = Guid.NewGuid();

        var response = Envelope(await CreateController(user).GetMySimkl(TestContext.Current.CancellationToken, statusOnly));

        Assert.Equal(0, response.Revision);
    }

    [Fact]
    public async Task AListThatVanishesMidBuildReportsTheCurrentState()
    {
        var user = Guid.NewGuid();
        _sync.SetupSequence(sync => sync.GetState(user)).Returns(SimklUserState.Ready).Returns(SimklUserState.SignInAgain);

        var response = Envelope(await CreateController(user).GetMySimkl(TestContext.Current.CancellationToken));

        Assert.Equal("signInAgain", response.State);
        Assert.Null(response.Result);
    }

    [Fact]
    public async Task SyncStartsForTheCurrentUserOnlyAndAnswersWithTheStateAfterwards()
    {
        var user = Guid.NewGuid();
        var requested = false;
        _sync.Setup(sync => sync.RequestSync(user)).Callback(() => requested = true);
        _sync.Setup(sync => sync.GetState(user)).Returns(() => requested ? SimklUserState.Importing : SimklUserState.NotLinked);
        SavedRevision(user, 7);

        var action = CreateController(user).SyncMySimkl();

        var accepted = Assert.IsType<AcceptedResult>(action.Result);
        Assert.Equal(StatusCodes.Status202Accepted, accepted.StatusCode);
        var response = Assert.IsType<SimklDiscoveryResponse>(accepted.Value);
        Assert.Equal("importing", response.State);
        Assert.True(response.Linked);
        Assert.Equal(7, response.Revision);
        Assert.Null(response.Result);
        _sync.Verify(sync => sync.RequestSync(user), Times.Once);
        _sync.Verify(sync => sync.RequestSync(It.IsAny<Guid>()), Times.Once);
        _simkl.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListsAreCappedAndWithoutOwnPoolTitlesLikeTraktOnes(bool personal)
    {
        var user = Guid.NewGuid();
        var pool = ResultWith(user, 20);
        pool.RefreshDeferred = true;
        _cache.Save([new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 1000, MediaType = "movie" }] }]);
        _simkl.Setup(service => service.GetPersonalAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        _simkl.Setup(service => service.GetTrendingAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        _discovery.Setup(service => service.FilterConsumedItems(user, pool)).Returns(new DiscoveryResult
        {
            UserId = user, Recommendations = pool.Recommendations.Where(item => item.TmdbId != 1001).ToList()
        });
        var controller = CreateController(user);

        var visible = personal
            ? Envelope(await controller.GetMySimkl(TestContext.Current.CancellationToken)).Result!
            : Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(
                (await controller.GetMySimklTrending(TestContext.Current.CancellationToken)).Result).Value);

        Assert.Equal(10, visible.Recommendations.Count);
        Assert.Equal(1002, visible.Recommendations[0].TmdbId);
        Assert.True(visible.RefreshDeferred);
        Assert.NotNull(visible.DeliveryId);
        Assert.Equal(20, pool.Recommendations.Count);
        _sync.Verify(sync => sync.RequestSync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task SimklAndTraktWorkWithoutEachOther()
    {
        var user = Guid.NewGuid();
        _simkl.Setup(service => service.GetTrendingAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(ResultWith(user, 1));
        _trakt.Setup(service => service.GetTrendingAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(ResultWith(user, 1));
        _traktPlugin.Setup(plugin => plugin.IsPresent()).Returns(true);
        var controller = CreateController(user);

        Assert.IsType<OkObjectResult>((await controller.GetMySimklTrending(TestContext.Current.CancellationToken)).Result);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.GetMyTraktTrending(TestContext.Current.CancellationToken)).Result).StatusCode);

        _config.SimklSourcingEnabled = false;
        _config.TraktSourcingEnabled = true;

        Assert.IsType<OkObjectResult>((await controller.GetMyTraktTrending(TestContext.Current.CancellationToken)).Result);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.GetMySimklTrending(TestContext.Current.CancellationToken)).Result).StatusCode);
    }

    private static DiscoveryResult ResultWith(Guid user, int count) => new()
    {
        UserId = user,
        GeneratedAt = DateTime.UtcNow,
        Recommendations = Enumerable.Range(0, count).Select(i => new DiscoveryRecommendation { TmdbId = 1000 + i, MediaType = "movie" }).ToList()
    };

    private static SimklDiscoveryResponse Envelope(ActionResult<SimklDiscoveryResponse> action)
        => Assert.IsType<SimklDiscoveryResponse>(Assert.IsType<OkObjectResult>(action.Result).Value);

    private static async Task<ActionResult?> Call(UserDiscoveryController controller, string endpoint) => endpoint switch
    {
        "status" => (await controller.GetMySimkl(TestContext.Current.CancellationToken, statusOnly: true)).Result,
        "personal" => (await controller.GetMySimkl(TestContext.Current.CancellationToken)).Result,
        "sync" => controller.SyncMySimkl().Result,
        _ => (await controller.GetMySimklTrending(TestContext.Current.CancellationToken)).Result,
    };

    private void SavedRevision(Guid user, long revision)
        => _histories.Setup(store => store.Get(user))
            .Returns(new SimklHistory(SimklHistory.CurrentVersion, 1, "fingerprint", "{}", DateTime.UtcNow, null, null, revision, []));

    private UserDiscoveryController CreateController(Guid? user = null)
    {
        var controller = new UserDiscoveryController(
            _cache, _discovery.Object, _feedback.Object, _configuration.Object, _memory, _trakt.Object, _traktPlugin.Object,
            _simkl.Object, _sync.Object, _simklPlugin.Object, _histories.Object, Mock.Of<ILogger<UserDiscoveryController>>());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    user.HasValue ? [new Claim("Jellyfin-UserId", user.Value.ToString())] : [], "Test"))
            }
        };
        return controller;
    }
}
