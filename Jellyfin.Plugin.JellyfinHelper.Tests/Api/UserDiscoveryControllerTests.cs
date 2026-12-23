using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>
///     Tests for UserDiscoveryController. Note: These tests exercise the security access gate (DiscoveryUserAccessEnabled) which cannot be bypassed in unit tests because Plugin.Instance is null.
/// </summary>
[Collection("ConfigOverride")]
public class UserDiscoveryControllerTests
{
    private readonly Mock<ISeerrDiscoveryService> _discoveryMock;
    private readonly Mock<IDiscoveryFeedbackStore> _feedbackStoreMock;
    private readonly DiscoveryCacheService _cache;
    private readonly Mock<ILogger<UserDiscoveryController>> _loggerMock;
    private readonly Mock<IPluginConfigurationService> _configServiceMock;
    private readonly MemoryCache _memoryCache;

    public UserDiscoveryControllerTests()
    {
        var pluginLog = new Mock<JellyfinHelper.Services.PluginLog.IPluginLogService>();
        var cacheLogger = new Mock<ILogger<DiscoveryCacheService>>();
        _cache = new DiscoveryCacheService(pluginLog.Object, cacheLogger.Object, filePath: Path.GetTempFileName());
        _discoveryMock = new Mock<ISeerrDiscoveryService>();
        _feedbackStoreMock = new Mock<IDiscoveryFeedbackStore>();
        _loggerMock = new Mock<ILogger<UserDiscoveryController>>();
        _configServiceMock = new Mock<IPluginConfigurationService>();
        _configServiceMock.Setup(s => s.GetConfiguration()).Returns(new PluginConfiguration());
        _memoryCache = new MemoryCache(new MemoryCacheOptions());
    }

    private UserDiscoveryController CreateController(Guid? userId = null)
    {
        var controller = new UserDiscoveryController(
            _cache, _discoveryMock.Object, _feedbackStoreMock.Object, _configServiceMock.Object, _memoryCache, Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.ITraktDiscoveryService>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.IOfficialTraktPluginReader>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklDiscoveryService>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklHistorySyncService>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External.IOfficialSimklPluginReader>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklHistoryStore>(), _loggerMock.Object);

        // Set up HttpContext with user claims
        var claims = new List<Claim>();
        if (userId.HasValue)
        {
            claims.Add(new Claim("Jellyfin-UserId", userId.Value.ToString()));
        }

        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };

        return controller;
    }

    [Fact]
    public async Task GetMyDiscoveryResults_WhenAccessDisabled_Returns403()
    {
        // DiscoveryUserAccessEnabled defaults to false when Plugin.Instance is null (test context)
        var controller = CreateController(Guid.NewGuid());
        var result = await controller.GetMyDiscoveryResults(CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_NullDto_Returns403WhenAccessDisabled()
    {
        var controller = CreateController(Guid.NewGuid());

        // When DiscoveryUserAccessEnabled is false (Plugin.Instance is null in tests),
        // the access gate fires first and returns 403 before null-body validation.
        var result = await controller.SubmitMyRequest(null!, CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_InvalidTmdbId_Returns403WhenAccessDisabled()
    {
        // Note: Validation branches (400) cannot be reached in unit tests because Plugin.Instance is null -> IsDiscoveryUserAccessEnabled() always returns false.
        var controller = CreateController(Guid.NewGuid());
        var dto = new DiscoveryRequestDto { TmdbId = 0, MediaType = "movie" };
        var result = await controller.SubmitMyRequest(dto, CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_InvalidMediaType_Returns403WhenAccessDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "invalid" };
        var result = await controller.SubmitMyRequest(dto, CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_RootFolderPathTraversal_Returns403WhenAccessDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var dto = new DiscoveryRequestDto
        {
            TmdbId = 100,
            MediaType = "movie",
            RootFolder = "/media/../etc/passwd"
        };
        var result = await controller.SubmitMyRequest(dto, CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_RootFolderControlChars_Returns403WhenAccessDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var dto = new DiscoveryRequestDto
        {
            TmdbId = 100,
            MediaType = "movie",
            RootFolder = "/media/\0movies"
        };
        var result = await controller.SubmitMyRequest(dto, CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_RootFolderTilde_Returns403WhenAccessDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var dto = new DiscoveryRequestDto
        {
            TmdbId = 100,
            MediaType = "movie",
            RootFolder = "~/movies"
        };
        var result = await controller.SubmitMyRequest(dto, CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public void DismissItem_NullDto_Returns403WhenDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var result = controller.DismissItem(null!);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public void DismissItem_InvalidTmdbId_Returns403WhenDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var dto = new DiscoveryDismissDto { TmdbId = 0, MediaType = "movie" };
        var result = controller.DismissItem(dto);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task GetMyDiscoveryResults_NoUserClaim_Returns403WhenDisabled()
    {
        // No userId claim
        var controller = CreateController(null);
        var result = await controller.GetMyDiscoveryResults(CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        // 403 because feature is disabled (checked before auth)
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task GetMyRequestPermissions_InvalidServiceType_Returns403WhenDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var result = await controller.GetMyRequestPermissions("invalid", "movie", CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task GetMyRequestPermissions_InvalidMediaType_Returns403WhenDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var result = await controller.GetMyRequestPermissions("radarr", "invalid", CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task GetMyServiceInfo_InvalidServiceType_Returns403WhenDisabled()
    {
        var controller = CreateController(Guid.NewGuid());
        var result = await controller.GetMyServiceInfo("invalid", CancellationToken.None);
        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task GetScript_ReturnsEmbeddedScriptsInDependencyOrder()
    {
        var controller = CreateController(Guid.NewGuid());
        var result = controller.GetScript();
        // The embedded resource must always be present in a correctly built assembly.
        // Accepting NotFound here would mask broken resource embedding in CI.
        var fileResult = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("text/javascript", fileResult.ContentType);
        using var reader = new StreamReader(fileResult.FileStream);
        var script = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        var registry = script.IndexOf("window.JellyfinHelperTabs =", StringComparison.Ordinal);
        var lifecycle = script.IndexOf("window.JellyfinHelperLifecycle =", StringComparison.Ordinal);
        var primitives = script.IndexOf("window.JellyfinHelperUi =", StringComparison.Ordinal);
        var discovery = script.IndexOf("window.__jfhDiscoverySidebarInitialized", StringComparison.Ordinal);
        Assert.True(primitives >= 0);
        Assert.True(lifecycle > primitives);
        Assert.True(registry > lifecycle);
        Assert.True(discovery > registry);
        Assert.Contains("initDiscoveryLifecycle();", script, StringComparison.Ordinal);
        Assert.Equal("no-cache", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public void GetExternalLinksConfig_WhenAccessDisabled_Returns403()
    {
        // The ExternalLinks endpoint must honour the same admin gate as every other user endpoint.
        var controller = CreateController(Guid.NewGuid());
        var result = controller.GetExternalLinksConfig();
        var statusResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, statusResult.StatusCode);
    }
}
