using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>
///     Tests the Trakt read endpoints on UserDiscoveryController: the official-plugin-absent/master-switch 403
///     gates, the linked/not-linked envelope, and the authentication requirement.
/// </summary>
[Collection("ConfigOverride")]
public sealed class UserDiscoveryControllerTraktTests : IDisposable
{
    private readonly Mock<ISeerrDiscoveryService> _discoveryMock = new();
    private readonly Mock<IDiscoveryFeedbackStore> _feedbackStoreMock = new();
    private readonly Mock<ITraktDiscoveryService> _traktDiscovery = new();
    private readonly Mock<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.IOfficialTraktPluginReader> _officialPlugin = new();
    private readonly Mock<IPluginConfigurationService> _configServiceMock = new();
    private readonly DiscoveryCacheService _cache;
    private readonly MemoryCache _memoryCache = new(new MemoryCacheOptions());
    private readonly PluginConfiguration _config = new() { TraktSourcingEnabled = true, DiscoveryUserAccessEnabled = true };
    private readonly string _cacheFile;

    public UserDiscoveryControllerTraktTests()
    {
        var pluginLog = new Mock<JellyfinHelper.Services.PluginLog.IPluginLogService>();
        _cacheFile = Path.GetTempFileName();
        _cache = new DiscoveryCacheService(pluginLog.Object, new Mock<ILogger<DiscoveryCacheService>>().Object, filePath: _cacheFile);
        _configServiceMock.Setup(s => s.GetConfiguration()).Returns(_config);
        // The Trakt endpoints cap their result to the same visible count as the "For you" tab, read from the
        // discovery service; mirror the real MaxVisiblePerUser so the cap tests are deterministic.
        _discoveryMock.SetupGet(d => d.MaxVisiblePerUser).Returns(10);
        _discoveryMock.Setup(d => d.FilterConsumedItems(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>()))
            .Returns((Guid _, DiscoveryResult result) => result);
        // Trakt is sourced only through the official plugin; present by default so the read endpoints are open.
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);

        // Fresh generation per test so throttle keys from a prior test cannot leak across the shared cache.
        UserDiscoveryController.ClearRateLimitState();
    }

    public void Dispose()
    {
        _memoryCache.Dispose();
        try
        {
            if (File.Exists(_cacheFile))
            {
                File.Delete(_cacheFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of the throwaway cache file.
        }
    }

    private UserDiscoveryController CreateController(Guid? userId = null)
    {
        var controller = new UserDiscoveryController(
            _cache, _discoveryMock.Object, _feedbackStoreMock.Object, _configServiceMock.Object,
            _memoryCache, _traktDiscovery.Object, _officialPlugin.Object,
            Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklDiscoveryService>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklHistorySyncService>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External.IOfficialSimklPluginReader>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklHistoryStore>(), new Mock<ILogger<UserDiscoveryController>>().Object);

        var claims = new List<Claim>();
        if (userId.HasValue)
        {
            claims.Add(new Claim("Jellyfin-UserId", userId.Value.ToString()));
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) }
        };
        return controller;
    }

    private static int Status(ActionResult result) => Assert.IsType<ObjectResult>(result, exactMatch: false).StatusCode ?? 0;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetMyTrakt_StatusOnlyReturnsLinkWithoutFetchingFilteringOrDelivery(bool linked)
    {
        var user = Guid.NewGuid();
        var originalCache = await File.ReadAllTextAsync(_cacheFile, TestContext.Current.CancellationToken);
        _traktDiscovery.Setup(value => value.GetLinkStatusAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync((bool?)linked);

        var result = await CreateController(user).GetMyTrakt(TestContext.Current.CancellationToken, statusOnly: true);

        var envelope = Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(linked, envelope.Linked);
        Assert.Null(envelope.Result);
        Assert.Equal(0, _memoryCache.Count);
        Assert.Equal(originalCache, await File.ReadAllTextAsync(_cacheFile, TestContext.Current.CancellationToken));
        _traktDiscovery.Verify(value => value.GetLinkStatusAsync(user, TestContext.Current.CancellationToken), Times.Once);
        _traktDiscovery.VerifyNoOtherCalls();
        _discoveryMock.VerifyNoOtherCalls();
        _feedbackStoreMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetMyTrakt_StatusOnlyUnknownReturnsRetryable503WithoutInventingLinkState()
    {
        var user = Guid.NewGuid();
        _traktDiscovery.Setup(value => value.GetLinkStatusAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync((bool?)null);

        var result = await CreateController(user).GetMyTrakt(TestContext.Current.CancellationToken, statusOnly: true);

        var unavailable = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unavailable.StatusCode);
        var error = Assert.IsType<RequestResult>(unavailable.Value);
        Assert.False(error.Success);
        Assert.Contains("retry", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, _memoryCache.Count);
        _traktDiscovery.Verify(value => value.GetLinkStatusAsync(user, TestContext.Current.CancellationToken), Times.Once);
        _traktDiscovery.VerifyNoOtherCalls();
        _discoveryMock.VerifyNoOtherCalls();
        _feedbackStoreMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("global-disabled")]
    [InlineData("official-unavailable")]
    [InlineData("discovery-access-disabled")]
    public async Task GetMyTrakt_StatusOnlyHonorsEveryAccessGate(string gate)
    {
        if (gate == "global-disabled") _config.TraktSourcingEnabled = false;
        if (gate == "official-unavailable") _officialPlugin.Setup(value => value.IsPresent()).Returns(false);
        if (gate == "discovery-access-disabled") _config.DiscoveryUserAccessEnabled = false;

        var result = await CreateController(Guid.NewGuid()).GetMyTrakt(TestContext.Current.CancellationToken, statusOnly: true);

        Assert.Equal(403, Status(result.Result!));
        _traktDiscovery.VerifyNoOtherCalls();
        _discoveryMock.VerifyNoOtherCalls();
        _feedbackStoreMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid-user-id")]
    public async Task GetMyTrakt_StatusOnlyRequiresAValidCurrentUser(string? userId)
    {
        var controller = CreateController();
        if (userId is not null)
        {
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", userId) }, "Test"));
        }

        var result = await controller.GetMyTrakt(TestContext.Current.CancellationToken, statusOnly: true);

        Assert.IsType<UnauthorizedResult>(result.Result);
        _traktDiscovery.VerifyNoOtherCalls();
        _discoveryMock.VerifyNoOtherCalls();
        _feedbackStoreMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetMyTrakt_NormalRouteStillFetchesAndDeliversWithoutStatusProbe(bool omitStatusOnly)
    {
        var user = Guid.NewGuid();
        var scored = ResultWith(user, 1);
        _traktDiscovery.Setup(value => value.IsLinkedForAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(value => value.GetPersonalAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(scored);
        var controller = CreateController(user);

        var result = omitStatusOnly
            ? await controller.GetMyTrakt(TestContext.Current.CancellationToken)
            : await controller.GetMyTrakt(TestContext.Current.CancellationToken, statusOnly: false);

        var envelope = Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.True(envelope.Linked);
        AssertDetachedDelivery(scored, envelope.Result);
        _traktDiscovery.Verify(value => value.IsLinkedForAsync(user, TestContext.Current.CancellationToken), Times.Once);
        _traktDiscovery.Verify(value => value.GetPersonalAsync(user, TestContext.Current.CancellationToken), Times.Once);
        _traktDiscovery.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task DeferredTraktResponsesPreserveAvailabilityWithoutInventingEmptyDeliveries(bool personal, bool hasResults)
    {
        var user = Guid.NewGuid();
        var original = ResultWith(user, hasResults ? 1 : 0);
        original.GeneratedAt = DateTime.UtcNow.AddDays(-1);
        original.RefreshDeferred = true;
        original.DeliveryId = Guid.NewGuid();
        original.DeliveryExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        if (hasResults) original.Recommendations[0].ScoringFeatures = new CandidateFeatures { GenreSimilarity = .3 };
        _traktDiscovery.Setup(service => service.IsLinkedForAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(service => service.GetPersonalAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(original);
        _traktDiscovery.Setup(service => service.GetTrendingAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(original);
        // Current filtering produces its own projection, so source availability must survive that handoff.
        _discoveryMock.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>()))
            .Returns((Guid _, DiscoveryResult result) => new DiscoveryResult
            {
                UserId = user, GeneratedAt = result.GeneratedAt, Recommendations = result.Recommendations.ToList()
            });
        var controller = CreateController(user);
        DiscoveryResult response;
        if (personal)
        {
            var result = await controller.GetMyTrakt(TestContext.Current.CancellationToken);
            response = Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(result.Result).Value).Result!;
        }
        else
        {
            var result = await controller.GetMyTraktTrending(TestContext.Current.CancellationToken);
            response = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(result.Result).Value);
        }

        Assert.True(response.RefreshDeferred);
        Assert.Equal(original.GeneratedAt, response.GeneratedAt);
        Assert.Equal(hasResults ? 1 : 0, response.Recommendations.Count);
        if (hasResults)
        {
            Assert.NotNull(response.DeliveryId);
            Assert.NotEqual(original.DeliveryId, response.DeliveryId);
            Assert.True(response.DeliveryExpiresAtUtc > DateTime.UtcNow);
            Assert.Null(response.Recommendations[0].ScoringFeatures);
            Assert.NotNull(original.Recommendations[0].ScoringFeatures);
        }
        else
        {
            Assert.Null(response.DeliveryId);
            Assert.Null(response.DeliveryExpiresAtUtc);
            Assert.Equal(0, _memoryCache.Count);
        }
        Assert.NotNull(original.DeliveryId);
        Assert.True(original.DeliveryExpiresAtUtc < DateTime.UtcNow);
    }

    [Fact]
    public async Task UnlinkedAuthenticatedRecipientGetsTrendingWithoutAPersonalGateAndKeepsOwnPoolFiltering()
    {
        var recipient = Guid.NewGuid();
        var controller = CreateController(recipient);
        _traktDiscovery.Setup(value => value.IsLinkedForAsync(recipient, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var personal = await controller.GetMyTrakt(TestContext.Current.CancellationToken);
        var envelope = Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(personal.Result).Value);
        Assert.False(envelope.Linked);
        Assert.Null(envelope.Result);
        _traktDiscovery.Verify(value => value.GetPersonalAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _traktDiscovery.Invocations.Clear();
        var scored = ResultWith(recipient, 2);
        _cache.Save([new DiscoveryResult { UserId = recipient, Recommendations = [new DiscoveryRecommendation { TmdbId = 1000, MediaType = "movie" }] }]);
        _traktDiscovery.Setup(value => value.GetTrendingAsync(recipient, It.IsAny<CancellationToken>())).ReturnsAsync(scored);
        var trending = await controller.GetMyTraktTrending(TestContext.Current.CancellationToken);
        var visible = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(trending.Result).Value);
        Assert.Equal(recipient, visible.UserId);
        Assert.Equal(1001, Assert.Single(visible.Recommendations).TmdbId);
        Assert.Equal(2, scored.Recommendations.Count);
        Assert.NotNull(visible.DeliveryId);
        _traktDiscovery.Verify(value => value.GetTrendingAsync(recipient, It.IsAny<CancellationToken>()), Times.Once);
        _traktDiscovery.Verify(value => value.IsLinkedForAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _traktDiscovery.Verify(value => value.GetPersonalAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _officialPlugin.Verify(value => value.TryGetToken(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Never);
    }

    [Theory]
    [InlineData("global-disabled")]
    [InlineData("official-unavailable")]
    [InlineData("discovery-access-disabled")]
    public async Task UnlinkedTrendingStillHonorsEveryGlobalAccessGate(string gate)
    {
        if (gate == "global-disabled") _config.TraktSourcingEnabled = false;
        if (gate == "official-unavailable") _officialPlugin.Setup(value => value.IsPresent()).Returns(false);
        if (gate == "discovery-access-disabled") _config.DiscoveryUserAccessEnabled = false;
        var result = await CreateController(Guid.NewGuid()).GetMyTraktTrending(TestContext.Current.CancellationToken);
        Assert.Equal(403, Status(result.Result!));
        _traktDiscovery.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GlobalTrendingStillRequiresAnAuthenticatedJellyfinUser()
    {
        var result = await CreateController().GetMyTraktTrending(TestContext.Current.CancellationToken);
        Assert.IsType<UnauthorizedResult>(result.Result);
        _traktDiscovery.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetMyTrakt_WhenOfficialPluginAbsent_Returns403()
    {
        // The official plugin is the only Trakt source; absent means Trakt is genuinely unavailable.
        _officialPlugin.Setup(p => p.IsPresent()).Returns(false);
        var result = await CreateController(Guid.NewGuid()).GetMyTrakt(CancellationToken.None);
        Assert.Equal(403, Status(result.Result!));
    }

    [Fact]
    public async Task GetMyTrakt_WhenOfficialPluginPresentButNotLinked_NotForbidden()
    {
        // The official Trakt plugin can source per-user tokens, so Trakt access is allowed (not 403'd). Not
        // linked for this user, so the body reports linked=false with a 200 - the point being it is NOT the gate.
        var userId = Guid.NewGuid();
        _traktDiscovery.Setup(d => d.GetPersonalAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync((DiscoveryResult?)null);

        var result = await CreateController(userId).GetMyTrakt(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<TraktDiscoveryResponse>(ok.Value);
        Assert.False(payload.Linked);
    }

    [Fact]
    public async Task GetMyTrakt_WhenDiscoveryAccessDisabled_Returns403()
    {
        // Trakt tabs are a feature of the Discovery sidebar, so the user-level discovery-access gate
        // applies even when Trakt itself is configured.
        _config.DiscoveryUserAccessEnabled = false;
        var result = await CreateController(Guid.NewGuid()).GetMyTrakt(CancellationToken.None);
        Assert.Equal(403, Status(result.Result!));
    }

    [Fact]
    public async Task GetMyTrakt_WhenNotLinked_ReturnsLinkedFalse()
    {
        var userId = Guid.NewGuid();
        _traktDiscovery.Setup(d => d.GetPersonalAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync((DiscoveryResult?)null);

        var result = await CreateController(userId).GetMyTrakt(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<TraktDiscoveryResponse>(ok.Value);
        Assert.False(payload.Linked);
        Assert.Null(payload.Result);
    }

    [Fact]
    public async Task GetMyTrakt_WhenLinkedButEmpty_ReturnsLinkedTrueWithNullResult()
    {
        var userId = Guid.NewGuid();
        _traktDiscovery.Setup(d => d.IsLinkedForAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(d => d.GetPersonalAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync((DiscoveryResult?)null);

        var result = await CreateController(userId).GetMyTrakt(CancellationToken.None);

        // Link state is resolved by the discovery service, not the result: a linked user with an
        // empty pool sees the (empty) grid, not the not-linked message.
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<TraktDiscoveryResponse>(ok.Value);
        Assert.True(payload.Linked);
        Assert.Null(payload.Result);
    }

    [Fact]
    public async Task GetMyTrakt_WhenLinkedOnlyViaOfficialPlugin_ReturnsLinkedTrueWithResult()
    {
        // The target scenario of this feature: a user linked through the official Trakt plugin. The discovery
        // service resolves the official source, so the envelope must report linked=true and surface the
        // fetched result instead of the not-linked message.
        var userId = Guid.NewGuid();
        var scored = new DiscoveryResult { UserId = userId };
        _traktDiscovery.Setup(d => d.IsLinkedForAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(d => d.GetPersonalAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(scored);

        var result = await CreateController(userId).GetMyTrakt(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<TraktDiscoveryResponse>(ok.Value);
        Assert.True(payload.Linked);
        AssertDetachedDelivery(scored, payload.Result);
    }

    [Fact]
    public async Task GetMyTrakt_WhenLinkLapsesMidFetch_ReturnsLinkedFalse()
    {
        var userId = Guid.NewGuid();
        var linked = true;
        _traktDiscovery.Setup(d => d.IsLinkedForAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(() => linked);
        _traktDiscovery.Setup(d => d.GetPersonalAsync(userId, It.IsAny<CancellationToken>()))
            .Callback(() => linked = false)
            .ReturnsAsync((DiscoveryResult?)null);

        var result = await CreateController(userId).GetMyTrakt(CancellationToken.None);

        // The link lapsed mid-fetch: the endpoint re-resolves link state so the UI shows the
        // not-linked message instead of an empty grid.
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<TraktDiscoveryResponse>(ok.Value);
        Assert.False(payload.Linked);
        Assert.Null(payload.Result);
    }

    [Fact]
    public async Task GetMyTrakt_WhenLinked_ReturnsResult()
    {
        var userId = Guid.NewGuid();
        var scored = new DiscoveryResult { UserId = userId };
        _traktDiscovery.Setup(d => d.IsLinkedForAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(d => d.GetPersonalAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(scored);

        var result = await CreateController(userId).GetMyTrakt(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<TraktDiscoveryResponse>(ok.Value);
        Assert.True(payload.Linked);
        AssertDetachedDelivery(scored, payload.Result);
    }

    [Fact]
    public async Task GetMyTraktTrending_ReturnsResult()
    {
        var userId = Guid.NewGuid();
        var scored = new DiscoveryResult { UserId = userId };
        _traktDiscovery.Setup(d => d.GetTrendingAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(scored);

        var result = await CreateController(userId).GetMyTraktTrending(CancellationToken.None);

        AssertDetachedDelivery(scored, Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(result.Result).Value));
    }

    private static DiscoveryResult ResultWith(Guid userId, int count)
    {
        var r = new DiscoveryResult { UserId = userId };
        for (var i = 0; i < count; i++)
        {
            r.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 1000 + i, MediaType = "movie", Title = $"m{i}" });
        }

        return r;
    }

    [Fact]
    public async Task GetMyTrakt_WhenPoolExceedsVisibleCap_ReturnsOnlyFirstN()
    {
        // The Trakt services return the full scored pool (two lists at the Trakt limit each), but the tab must
        // show the same visible count as "For you" so one tab never looks richer than the other. The cap keeps
        // the pool's ranking order (first N), so the extra items stay available as backfill after a request/dismiss.
        var userId = Guid.NewGuid();
        _traktDiscovery.Setup(d => d.IsLinkedForAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(d => d.GetPersonalAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(ResultWith(userId, 25));

        var result = await CreateController(userId).GetMyTrakt(CancellationToken.None);

        var payload = Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.True(payload.Linked);
        Assert.Equal(10, payload.Result!.Recommendations.Count);
        // Ranking is preserved: the first N of the pool, in order.
        Assert.Equal(1000, payload.Result.Recommendations[0].TmdbId);
        Assert.Equal(1009, payload.Result.Recommendations[9].TmdbId);
    }

    [Fact]
    public async Task GetMyTraktTrending_WhenPoolExceedsVisibleCap_ReturnsOnlyFirstN()
    {
        var userId = Guid.NewGuid();
        _traktDiscovery.Setup(d => d.GetTrendingAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(ResultWith(userId, 25));

        var result = await CreateController(userId).GetMyTraktTrending(CancellationToken.None);

        var payload = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(10, payload.Recommendations.Count);
        Assert.Equal(1000, payload.Recommendations[0].TmdbId);
    }

    [Fact]
    public async Task GetMyTrakt_WhenPoolWithinCap_ReturnsDetachedDeliveryWithoutChangingThePool()
    {
        // Delivery identity belongs to the response, never to the shared scored pool.
        var userId = Guid.NewGuid();
        var scored = ResultWith(userId, 10);
        _traktDiscovery.Setup(d => d.IsLinkedForAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(d => d.GetPersonalAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(scored);

        var result = await CreateController(userId).GetMyTrakt(CancellationToken.None);

        var payload = Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        AssertDetachedDelivery(scored, payload.Result);
        Assert.NotSame(scored.Recommendations[0], payload.Result!.Recommendations[0]);
        payload.Result.Recommendations[0].Title = "client mutation";
        Assert.Equal("m0", scored.Recommendations[0].Title);
    }

    private static void AssertDetachedDelivery(DiscoveryResult source, DiscoveryResult? delivered)
    {
        Assert.NotNull(delivered);
        Assert.NotSame(source, delivered);
        Assert.Equal(source.UserId, delivered.UserId);
        Assert.Equal(source.GeneratedAt, delivered.GeneratedAt);
        Assert.Equal(source.Recommendations.Select(item => item.TmdbId), delivered.Recommendations.Select(item => item.TmdbId));
        Assert.NotNull(delivered.DeliveryId);
        Assert.Null(source.DeliveryId);
    }

    [Fact]
    public async Task PersonalAndTrendingDeliveries_WithEqualGenerationTimes_KeepSeparateFeatureSnapshots()
    {
        var user = Guid.NewGuid();
        _config.RecommendationsTaskMode = TaskMode.Activate;
        var pool = ResultWith(user, 1);
        pool.Recommendations[0].ScoringFeatures = new CandidateFeatures { GenreSimilarity = 0.3 };
        _traktDiscovery.Setup(service => service.IsLinkedForAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(service => service.GetPersonalAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        _traktDiscovery.Setup(service => service.GetTrendingAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        var controller = CreateController(user);
        var personalResult = await controller.GetMyTrakt(CancellationToken.None);
        var personal = Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(personalResult.Result).Value).Result!;
        pool.Recommendations[0].ScoringFeatures!.GenreSimilarity = 0.8;
        var trendingResult = await controller.GetMyTraktTrending(CancellationToken.None);
        var trending = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(trendingResult.Result).Value);
        Assert.NotEqual(personal.DeliveryId, trending.DeliveryId);
        Assert.Null(pool.DeliveryId);

        Assert.IsType<NoContentResult>(controller.RecordImpressions(new DiscoveryImpressionsDto { DeliveryId = personal.DeliveryId, Items = [new DiscoveryDismissDto { TmdbId = 1000 }] }));

        _feedbackStoreMock.Verify(store => store.RecordImpressions(user, It.Is<IReadOnlyList<DiscoveryRecommendation>>(items => BitConverter.DoubleToInt64Bits(items.Single().ScoringFeatures!.GenreSimilarity) == BitConverter.DoubleToInt64Bits(0.3)), pool.GeneratedAt), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmTraktDeliveryRechecksCurrentOwnPoolBeforeCappingWithoutChangingScoresOrTheCachedPool(bool trending)
    {
        var user = Guid.NewGuid();
        var otherUser = Guid.NewGuid();
        var pool = ResultWith(user, 20);
        pool.Recommendations[0].Title = "Disclosure Day";
        pool.Recommendations[0].Score = .43;
        var unrelated = ResultWith(otherUser, 1);
        _cache.Save([unrelated]);
        _traktDiscovery.Setup(service => service.IsLinkedForAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(service => service.GetPersonalAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        _traktDiscovery.Setup(service => service.GetTrendingAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        var controller = CreateController(user);
        async Task<DiscoveryResult> Read()
        {
            if (trending)
            {
                var result = await controller.GetMyTraktTrending(TestContext.Current.CancellationToken);
                return Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(result.Result).Value);
            }

            var personal = await controller.GetMyTrakt(TestContext.Current.CancellationToken);
            return Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(personal.Result).Value).Result!;
        }

        Assert.Equal(1000, (await Read()).Recommendations[0].TmdbId);
        var own = new DiscoveryResult
        {
            UserId = user,
            Recommendations = [new DiscoveryRecommendation { TmdbId = 1000, MediaType = " Movie ", Title = "Disclosure Day", Score = .55 }]
        };
        _cache.Save([own, unrelated]);
        var filtered = await Read();
        Assert.Equal(Enumerable.Range(1001, 10), filtered.Recommendations.Select(item => item.TmdbId));
        Assert.Equal(20, pool.Recommendations.Count);
        Assert.Equal(.43, pool.Recommendations[0].Score);
        Assert.Equal(.55, (await _cache.LoadAsync(TestContext.Current.CancellationToken)).Single(result => result.UserId == user).Recommendations[0].Score);
        Assert.Null(pool.DeliveryId);
        _cache.Save([unrelated]);
        Assert.Equal(1000, (await Read()).Recommendations[0].TmdbId);
        _feedbackStoreMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraktFeedbackCheckRunsAfterTheOwnPoolCacheWaitBeforeRegisteringTheVisibleDelivery(bool trending)
    {
        var user = Guid.NewGuid();
        _config.RecommendationsTaskMode = TaskMode.Activate;
        var pool = ResultWith(user, 20);
        var dismissed = false;
        _discoveryMock.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) => new DiscoveryResult
        {
            UserId = user, GeneratedAt = result.GeneratedAt,
            Recommendations = result.Recommendations.Where(item => !dismissed || item.TmdbId != 1000).ToList()
        });
        _traktDiscovery.Setup(service => service.IsLinkedForAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(service => service.GetPersonalAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        _traktDiscovery.Setup(service => service.GetTrendingAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        var controller = CreateController(user);
        async Task<DiscoveryResult> Read()
        {
            if (trending)
            {
                var response = await controller.GetMyTraktTrending(TestContext.Current.CancellationToken);
                return Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(response.Result).Value);
            }

            var personal = await controller.GetMyTrakt(TestContext.Current.CancellationToken);
            return Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(personal.Result).Value).Result!;
        }

        var gate = (SemaphoreSlim)typeof(DiscoveryCacheService).GetField("_fileLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_cache)!;
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        var read = Read();
        try
        {
            Assert.False(read.IsCompleted);
            _discoveryMock.Verify(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>()), Times.Never);
            dismissed = true;
        }
        finally
        {
            gate.Release();
            await read.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        var delivered = await read;
        Assert.Equal(Enumerable.Range(1001, 10), delivered.Recommendations.Select(item => item.TmdbId));
        Assert.Equal(20, pool.Recommendations.Count);
        Assert.IsType<NoContentResult>(controller.RecordImpressions(new DiscoveryImpressionsDto { DeliveryId = delivered.DeliveryId, Items = [new() { TmdbId = 1001, MediaType = "movie" }] }));
        Assert.IsType<BadRequestObjectResult>(controller.RecordImpressions(new DiscoveryImpressionsDto { DeliveryId = delivered.DeliveryId, Items = [new() { TmdbId = 1000, MediaType = "movie" }] }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnTraktExclusionsAreTypedAndOnlySurvivingItemsBelongToTheNewDelivery(bool trending)
    {
        var user = Guid.NewGuid();
        _config.RecommendationsTaskMode = TaskMode.Activate;
        var pool = ResultWith(user, 1);
        pool.Recommendations.Add(new DiscoveryRecommendation
        {
            TmdbId = 1000, MediaType = "tv", Score = .43, ScoringFeatures = new CandidateFeatures { GenreSimilarity = .43 }
        });
        _cache.Save([new DiscoveryResult
        {
            UserId = user,
            Recommendations = [new DiscoveryRecommendation { TmdbId = 1000, MediaType = "", Score = .55 }]
        }]);
        _traktDiscovery.Setup(service => service.IsLinkedForAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _traktDiscovery.Setup(service => service.GetPersonalAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        _traktDiscovery.Setup(service => service.GetTrendingAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        var controller = CreateController(user);
        DiscoveryResult delivery;
        if (trending)
        {
            var result = await controller.GetMyTraktTrending(TestContext.Current.CancellationToken);
            delivery = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(result.Result).Value);
        }
        else
        {
            var result = await controller.GetMyTrakt(TestContext.Current.CancellationToken);
            delivery = Assert.IsType<TraktDiscoveryResponse>(Assert.IsType<OkObjectResult>(result.Result).Value).Result!;
        }

        Assert.Equal("tv", Assert.Single(delivery.Recommendations).MediaType);
        Assert.Equal(.43, delivery.Recommendations[0].Score);
        Assert.IsType<BadRequestObjectResult>(controller.RecordImpressions(new DiscoveryImpressionsDto
        {
            DeliveryId = delivery.DeliveryId, Items = [new DiscoveryDismissDto { TmdbId = 1000, MediaType = "movie" }]
        }));
        Assert.IsType<NoContentResult>(controller.RecordImpressions(new DiscoveryImpressionsDto
        {
            DeliveryId = delivery.DeliveryId, Items = [new DiscoveryDismissDto { TmdbId = 1000, MediaType = "tv" }]
        }));
        // Feedback must retain the exact server snapshot, not merely a score within a tolerance.
        _feedbackStoreMock.Verify(store => store.RecordImpressions(user,
            It.Is<IReadOnlyList<DiscoveryRecommendation>>(items => items.Count == 1 && items[0].MediaType == "tv"
                && BitConverter.DoubleToInt64Bits(items[0].Score) == BitConverter.DoubleToInt64Bits(.43)), pool.GeneratedAt), Times.Once);
    }

    [Fact]
    public async Task OwnDeliveryIncludesHiddenPoolMembershipWithoutDeliveringItsCardsOrFeedbackEvidence()
    {
        var user = Guid.NewGuid();
        _config.RecommendationsTaskMode = TaskMode.Activate;
        var pool = ResultWith(user, 20);
        await _cache.SaveAsync([pool], TestContext.Current.CancellationToken);
        _discoveryMock.Setup(service => service.ReconcileRequestedItemsAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        var controller = CreateController(user);
        var response = await controller.GetMyDiscoveryResults(TestContext.Current.CancellationToken);
        var delivered = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(response.Result).Value);

        Assert.Equal(10, delivered.Recommendations.Count);
        Assert.Equal(20, delivered.OwnPoolItemKeys!.Count);
        Assert.Contains("movie-1010", delivered.OwnPoolItemKeys);
        Assert.DoesNotContain(delivered.Recommendations, item => item.TmdbId == 1010);
        Assert.Null(pool.OwnPoolItemKeys);
        Assert.IsType<BadRequestObjectResult>(controller.RecordImpressions(new DiscoveryImpressionsDto
        {
            DeliveryId = delivered.DeliveryId, Items = [new DiscoveryDismissDto { TmdbId = 1010, MediaType = "movie" }]
        }));
        _feedbackStoreMock.Verify(store => store.RecordImpressions(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task GetMyTrakt_MasterSwitchOff_Returns403()
    {
        // The master switch suppresses Trakt entirely, even with the official plugin present.
        _config.TraktSourcingEnabled = false;
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);

        var result = await CreateController(Guid.NewGuid()).GetMyTrakt(CancellationToken.None);

        Assert.Equal(403, Status(result.Result!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraktEndpoints_RequireAuthentication(bool trending)
    {
        // No user claim -> Unauthorized from the Caller-ID guard.
        var controller = CreateController(userId: null);
        if (trending)
        {
            var result = await controller.GetMyTraktTrending(TestContext.Current.CancellationToken);
            Assert.IsType<UnauthorizedResult>(result.Result);
        }
        else
        {
            var result = await controller.GetMyTrakt(TestContext.Current.CancellationToken);
            Assert.IsType<UnauthorizedResult>(result.Result);
        }

        _traktDiscovery.VerifyNoOtherCalls();
        _discoveryMock.VerifyNoOtherCalls();
        _feedbackStoreMock.VerifyNoOtherCalls();
    }
}
