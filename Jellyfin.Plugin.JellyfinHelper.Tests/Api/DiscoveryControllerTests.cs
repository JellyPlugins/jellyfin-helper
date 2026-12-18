using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>
///     Tests for DiscoveryController (admin-level discovery endpoints). The DiscoveryCacheService is instantiated once per test class.
/// </summary>
public class DiscoveryControllerTests : IDisposable
{
    private readonly Mock<ISeerrDiscoveryService> _discoveryMock;
    private readonly Mock<IDiscoveryFeedbackStore> _feedbackStoreMock;
    private readonly DiscoveryCacheService _cache;
    private readonly string _tempCachePath;

    public DiscoveryControllerTests()
    {
        var pluginLog = new Mock<IPluginLogService>();
        var cacheLogger = new Mock<ILogger<DiscoveryCacheService>>();
        _tempCachePath = Path.GetTempFileName();
        _cache = new DiscoveryCacheService(pluginLog.Object, cacheLogger.Object, filePath: _tempCachePath);
        _discoveryMock = new Mock<ISeerrDiscoveryService>();
        _discoveryMock.Setup(service => service.FilterConsumedItems(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) => result);
        _feedbackStoreMock = new Mock<IDiscoveryFeedbackStore>();
    }

    public void Dispose()
    {
        _cache.Dispose();
        try { File.Delete(_tempCachePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not remove test cache {0}: {1}", _tempCachePath, ex.Message);
        }
        GC.SuppressFinalize(this);
    }

    private DiscoveryController CreateController(Mock<ISeerrDiscoveryService>? discovery = null, Guid? userId = null)
    {
        var disc = discovery ?? _discoveryMock;
        var controller = new DiscoveryController(_cache, disc.Object, _feedbackStoreMock.Object, new Mock<ILogger<DiscoveryController>>().Object);
        var claims = new System.Collections.Generic.List<System.Security.Claims.Claim>();
        var id = userId ?? Guid.NewGuid();
        claims.Add(new System.Security.Claims.Claim("Jellyfin-UserId", id.ToString()));
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(claims, "Test"))
            }
        };
        return controller;
    }

    [Fact]
    public async Task Get_ReturnsOkWithResults()
    {
        var controller = CreateController();
        var result = await controller.GetDiscoveryResults(cancellationToken: TestContext.Current.CancellationToken);
        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Get_PreservesFilteredDeferralWithoutChangingTheCachedPool(bool deferred)
    {
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        var pool = new DiscoveryResult
        {
            UserId = user,
            UserName = "User",
            GeneratedAt = generation,
            Recommendations = [
                new DiscoveryRecommendation { TmdbId = 1, MediaType = "movie", AlreadyRequested = true },
                new DiscoveryRecommendation { TmdbId = 2, MediaType = "movie" },
                new DiscoveryRecommendation { TmdbId = 3, MediaType = "movie" }
            ]
        };
        Assert.True(await _cache.SaveAsync([pool], TestContext.Current.CancellationToken));
        _discoveryMock.Setup(service => service.MaxVisiblePerUser).Returns(10);
        _discoveryMock.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>()))
            .Returns((Guid _, DiscoveryResult original) => new DiscoveryResult
            {
                UserId = user,
                GeneratedAt = original.GeneratedAt,
                RefreshDeferred = deferred,
                Recommendations = deferred ? [] : original.Recommendations
            });

        var action = await CreateController().GetDiscoveryResults(cancellationToken: TestContext.Current.CancellationToken);
        var results = Assert.IsType<IReadOnlyList<DiscoveryResult>>(Assert.IsType<OkObjectResult>(action.Result).Value, exactMatch: false);
        var view = Assert.Single(results);
        Assert.Equal(deferred, view.RefreshDeferred);
        Assert.Equal(generation, view.GeneratedAt);
        Assert.Equal(user, view.UserId);
        Assert.Equal(deferred ? Array.Empty<int>() : new[] { 2, 3 }, view.Recommendations.Select(item => item.TmdbId));
        Assert.Null(view.DeliveryId);
        _discoveryMock.Verify(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>()), Times.Once);
        var cached = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.False(cached.RefreshDeferred);
        Assert.Equal(3, cached.Recommendations.Count);
        Assert.Equal(generation, cached.GeneratedAt);
    }

    [Fact]
    public async Task PostRequest_InvalidTmdbId_ReturnsBadRequest()
    {
        var controller = CreateController();
        var dto = new DiscoveryRequestDto { TmdbId = 0, MediaType = "movie" };
        var result = await controller.SubmitRequest(dto, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task PostRequest_InvalidMediaType_ReturnsBadRequest()
    {
        var controller = CreateController();
        var dto = new DiscoveryRequestDto { TmdbId = 123, MediaType = "invalid" };
        var result = await controller.SubmitRequest(dto, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task PostRequest_NullDto_ReturnsBadRequest()
    {
        var controller = CreateController();
        var result = await controller.SubmitRequest(null!, CancellationToken.None);
        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var body = Assert.IsType<RequestResult>(badRequest.Value);
        Assert.Contains("body", body.Message, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PostRequest_RootFolderTooLong_ReturnsBadRequest()
    {
        var controller = CreateController();
        var dto = new DiscoveryRequestDto
        {
            TmdbId = 100,
            MediaType = "movie",
            RootFolder = new string('a', 600)
        };
        var result = await controller.SubmitRequest(dto, CancellationToken.None);
        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var body = Assert.IsType<RequestResult>(badRequest.Value);
        Assert.Contains("length", body.Message, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PostRequest_RootFolderWithPathTraversal_ReturnsBadRequest()
    {
        var controller = CreateController();
        var dto = new DiscoveryRequestDto
        {
            TmdbId = 100,
            MediaType = "movie",
            RootFolder = "/media/../etc/passwd"
        };
        var result = await controller.SubmitRequest(dto, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task PostRequest_RootFolderWithTilde_ReturnsBadRequest()
    {
        var controller = CreateController();
        var dto = new DiscoveryRequestDto
        {
            TmdbId = 100,
            MediaType = "movie",
            RootFolder = "~/movies"
        };
        var result = await controller.SubmitRequest(dto, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task PostRequest_RootFolderWithControlChars_ReturnsBadRequest()
    {
        var controller = CreateController();
        var dto = new DiscoveryRequestDto
        {
            TmdbId = 100,
            MediaType = "movie",
            RootFolder = "/media/\0movies"
        };
        var result = await controller.SubmitRequest(dto, CancellationToken.None);
        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var body = Assert.IsType<RequestResult>(badRequest.Value);
        Assert.Contains("invalid characters", body.Message, System.StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostRequest_CaseInsensitiveMediaType_Accepted(bool duplicate)
    {
        var discovery = new Mock<ISeerrDiscoveryService>();
        discovery.Setup(d => d.SubmitRequestAsync(
            It.IsAny<int>(), "movie", It.IsAny<int?>(),
            It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "OK") { AlreadyRequested = duplicate });

        var controller = CreateController(discovery);
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "Movie" };
        var result = await controller.SubmitRequest(dto, CancellationToken.None);

        // The controller normalizes "Movie" to "movie" so validation passes,
        // then delegates to the mocked Seerr service which returns success -> 200 OK.
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<RequestResult>(okResult.Value);
        Assert.True(body.Success);
        Assert.Equal(duplicate, body.AlreadyRequested);

        // Verify the normalized value "movie" (not "Movie") was forwarded to the service
        discovery.Verify(d => d.SubmitRequestAsync(
            100, "movie", It.IsAny<int?>(),
            It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PostRequest_SubmissionFailure_Returns502()
    {
        var discovery = new Mock<ISeerrDiscoveryService>();
        discovery.Setup(d => d.SubmitRequestAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(),
            It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(false, "Seerr returned HTTP 409: Already requested"));

        var controller = CreateController(discovery);
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await controller.SubmitRequest(dto, CancellationToken.None);

        var statusResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(502, statusResult.StatusCode);
        var body = Assert.IsType<RequestResult>(statusResult.Value);
        Assert.False(body.Success);
        Assert.Contains("409", body.Message);
    }
}
