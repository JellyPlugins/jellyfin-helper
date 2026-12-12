using System.Net;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr;

/// <summary>
///     Comprehensive tests for <see cref="SeerrIntegrationService" />.
/// </summary>
public partial class SeerrIntegrationServiceTests : IDisposable
{
    private const string BaseUrl = "http://localhost:5055";
    private const string ApiKey = "test-api-key-123";

    [System.Text.RegularExpressions.GeneratedRegex("skip=(\\d+)")]
    private static partial System.Text.RegularExpressions.Regex SkipQueryRegex();

    private readonly List<HttpResponseMessage> _trackedResponses = [];
    private readonly List<HttpClient> _trackedClients = [];

    [Fact]
    public async Task ResettingAMockRequestListDoesNotResetProviderCooldownButANewScopeCanCleanTheHealthyFixture()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var failedPage = true;
        var ids = Enumerable.Range(101, 8).ToHashSet();
        var requests = new List<string>();
        var terminal = new Mock<HttpMessageHandler>();
        terminal.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                var uri = request.RequestUri!;
                requests.Add(request.Method.Method + " " + uri.PathAndQuery);
                if (request.Method == HttpMethod.Delete)
                {
                    ids.Remove(int.Parse(uri.Segments[^1], System.Globalization.CultureInfo.InvariantCulture));
                    return Task.FromResult(CreateResponse(HttpStatusCode.OK, "{}"));
                }

                if (uri.AbsolutePath == "/api/v1/request")
                {
                    if (failedPage && uri.Query.Contains("skip=50", StringComparison.Ordinal)) return Task.FromResult(CreateResponse(HttpStatusCode.InternalServerError, "{}"));
                    return Task.FromResult(CreateResponse(HttpStatusCode.OK, CleanupMockPage(ids, failedPage)));
                }

                return Task.FromResult(CreateResponse(HttpStatusCode.OK, "{\"title\":\"Fixture title\"}"));
            });
        using var coordinator = new ProviderRequestCoordinator(new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2147483648, 4)), () => now, 4, 8, 8);
        using var resilience = new ProviderResilienceHandler(coordinator, "seerr") { InnerHandler = terminal.Object };
        var service = CreateService(resilience, out _, out _);
        var incomplete = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, incomplete.Failed);
        Assert.Equal(0, incomplete.Deleted);
        Assert.Contains(requests, request => request.Contains("skip=50", StringComparison.Ordinal));

        failedPage = false; // Same healthy mock reset used by the later E2E case.
        var before = requests.Count;
        var stillDeferred = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, stillDeferred.Failed);
        Assert.Equal(0, stillDeferred.Deleted);
        Assert.Equal(before, requests.Count);
        Assert.Equal(8, ids.Count);

        var isolatedDryRun = await service.CleanupExpiredRequestsAsync(BaseUrl, "independent-dry-run-fixture", 30, true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, isolatedDryRun.Failed);
        Assert.Equal(3, isolatedDryRun.ExpiredFound);
        Assert.True(isolatedDryRun.DryRun);
        Assert.Equal(0, isolatedDryRun.Deleted);
        Assert.Equal(8, ids.Count);

        var isolated = await service.CleanupExpiredRequestsAsync(BaseUrl, "independent-success-fixture", 30, false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, isolated.Failed);
        Assert.Equal(3, isolated.Deleted);
        Assert.Equal(new[] { 103, 104, 105, 106, 107 }, ids.Order());
    }

    private static string CleanupMockPage(HashSet<int> ids, bool incomplete)
        => JsonSerializer.Serialize(new
        {
            pageInfo = new { results = incomplete ? 51 : ids.Count, pages = incomplete ? 2 : 1 },
            results = ids.Select(CleanupMockRequest)
        });

    private static object CleanupMockRequest(int id)
        => new
        {
            id,
            createdAt = id switch { 104 => DateTimeOffset.UtcNow, 107 => DateTimeOffset.UtcNow.AddDays(-29), 108 => DateTimeOffset.UtcNow.AddDays(-31), _ => new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero) },
            status = id switch { 102 => 3, 103 => 4, 105 => 5, 106 => 2, _ => 1 },
            media = new { mediaType = "movie", tmdbId = id, status = 3 }
        };

    private SeerrIntegrationService CreateService(
        HttpMessageHandler handler,
        out Mock<ILogger<SeerrIntegrationService>> loggerMock,
        out Mock<IPluginLogService> pluginLogMock,
        string clientName = "SeerrIntegration")
    {
        loggerMock = new Mock<ILogger<SeerrIntegrationService>>();
        pluginLogMock = new Mock<IPluginLogService>();
        var httpClient = new HttpClient(handler, disposeHandler: false);
        _trackedClients.Add(httpClient);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(clientName)).Returns(httpClient);
        return new SeerrIntegrationService(factoryMock.Object, pluginLogMock.Object, loggerMock.Object);
    }

    private HttpResponseMessage CreateResponse(HttpStatusCode statusCode, string content)
    {
        var response = new HttpResponseMessage
        {
            StatusCode = statusCode,
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
        _trackedResponses.Add(response);
        return response;
    }

    private Mock<HttpMessageHandler> CreateMockHandler(
        HttpStatusCode statusCode,
        string content)
    {
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(CreateResponse(statusCode, content));
        return mock;
    }

    private Mock<HttpMessageHandler> CreateSequenceHandler(
        params (HttpStatusCode Code, string Content)[] responses)
    {
        var mock = new Mock<HttpMessageHandler>();
        var seq = mock.Protected()
            .SetupSequence<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>());

        foreach (var (code, content) in responses)
        {
            seq.ReturnsAsync(CreateResponse(code, content));
        }

        return mock;
    }

    private static string MakeRequestPage(
        List<(int Id, DateTimeOffset CreatedAt)> requests,
        int totalResults,
        int page = 1,
        int pages = 1)
    {
        var results = requests.Select(r => new
        {
            id = r.Id,
            createdAt = r.CreatedAt.ToString("O"),
            status = 1,
            media = new { mediaType = "movie", tmdbId = r.Id * 100, status = 1 }
        }).ToList();

        return JsonSerializer.Serialize(new
        {
            pageInfo = new { page, pages, results = totalResults, pageSize = 50 },
            results
        });
    }

    private static string MakeMovieDetails(string title) =>
        JsonSerializer.Serialize(new { title, name = (string?)null });

    private static string MakeRequestPageWithMediaType(
        string mediaType,
        List<(int Id, DateTimeOffset CreatedAt)> requests,
        int totalResults,
        int page = 1,
        int pages = 1)
    {
        var results = requests.Select(r => new
        {
            id = r.Id,
            createdAt = r.CreatedAt.ToString("O"),
            status = 1,
            media = new { mediaType, tmdbId = r.Id * 100, status = 1 }
        }).ToList();

        return JsonSerializer.Serialize(new
        {
            pageInfo = new { page, pages, results = totalResults, pageSize = 50 },
            results
        });
    }

    private static string MakeTvDetails(string name) =>
        JsonSerializer.Serialize(new { title = (string?)null, name });

    [Theory]
    [InlineData(10001, 0, 1)]
    [InlineData(10000, 1, 0)]
    [InlineData(0, 0, 0)]
    public async Task Cleanup_PaginationBudget_OnlyCompleteInventoryCanDelete(int total, int deleted, int failed)
    {
        var calls = new List<string>();
        var remaining = total;
        var handler = CreateCleanupPaginationHandler(calls, skip => MakeCleanupBudgetPage(skip, total), () => remaining--);
        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Math.Min(total, 10000), result.TotalChecked);
        Assert.Equal(total == 0 ? 0 : 1, result.ExpiredFound);
        Assert.Equal(deleted, result.Deleted);
        Assert.Equal(failed, result.Failed);
        Assert.False(result.DryRun);
        Assert.Equal(total - deleted, remaining);
        Assert.Equal(total == 0 ? 1 : 200, calls.Count(call => call.StartsWith("GET /api/v1/request?", StringComparison.Ordinal)));
        Assert.Equal(deleted, calls.Count(call => call.StartsWith("DELETE ", StringComparison.Ordinal)));
        Assert.Equal(deleted, calls.Count(call => call.StartsWith("GET /api/v1/movie/", StringComparison.Ordinal)));
        if (deleted > 0)
        {
            Assert.Contains("DELETE /api/v1/request/1", calls);
        }
    }

    [Theory]
    [InlineData("{\"pageInfo\":{\"results\":51},\"results\":[]}")]
    [InlineData("{\"pageInfo\":{\"results\":51},\"results\":null}")]
    [InlineData("{\"pageInfo\":{\"results\":51}}")]
    [InlineData("{\"pageInfo\":{\"results\":0},\"results\":[]}")]
    [InlineData("{\"results\":[]}")]
    [InlineData("{\"pageInfo\":null,\"results\":[]}")]
    [InlineData("null")]
    public async Task Cleanup_LaterEmptyPageWithKnownRemaining_DefersAllDeletion(string laterPage)
    {
        var calls = new List<string>();
        var remaining = 51;
        var handler = CreateCleanupPaginationHandler(calls, skip => skip == 0 ? MakeCleanupBudgetPage(0, 51) : laterPage, () => remaining--);
        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(50, result.TotalChecked);
        Assert.Equal(1, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);
        Assert.True(result.Failed > 0);
        Assert.False(result.DryRun);
        Assert.Equal(51, remaining);
        Assert.Equal(2, calls.Count);
        Assert.All(calls, call => Assert.StartsWith("GET /api/v1/request?take=50&skip=", call));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cleanup_CancelledIncompletePagination_NeverDeletes(bool preCancelled)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var calls = new List<string>();
        var handler = CreateCleanupPaginationHandler(calls, skip =>
        {
            if (skip == 50)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }

            return MakeCleanupBudgetPage(skip, 51);
        }, () => Assert.Fail("Incomplete pagination must never delete."));
        var service = CreateService(handler.Object, out _, out _);
        if (preCancelled)
        {
            await cancellation.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: cancellation.Token));

        Assert.Equal(preCancelled ? 0 : 2, calls.Count);
        Assert.All(calls, call => Assert.StartsWith("GET /api/v1/request?take=50&skip=", call));
    }

    private Mock<HttpMessageHandler> CreateCleanupPaginationHandler(List<string> calls, Func<int, string> page, Action deleted)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                var uri = request.RequestUri!;
                calls.Add(request.Method.Method + " " + uri.PathAndQuery);
                if (request.Method == HttpMethod.Delete)
                {
                    deleted();
                    return Task.FromResult(CreateResponse(HttpStatusCode.NoContent, string.Empty));
                }

                var body = uri.AbsolutePath == "/api/v1/request"
                    ? page(int.Parse(SkipQueryRegex().Match(uri.Query).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
                    : MakeMovieDetails("Old pending fixture");
                return Task.FromResult(CreateResponse(HttpStatusCode.OK, body));
            });
        return handler;
    }

    private static string MakeCleanupBudgetPage(int skip, int total)
        => MakeRequestPage(Enumerable.Range(skip + 1, Math.Min(50, total - skip))
            .Select(id => (id, id == 1 ? DateTimeOffset.UtcNow.AddDays(-400) : DateTimeOffset.UtcNow.AddDays(-1)))
            .ToList(), total, (skip / 50) + 1, (total + 49) / 50);

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var response in _trackedResponses)
        {
            response.Dispose();
        }

        foreach (var client in _trackedClients)
        {
            client.Dispose();
        }
    }

    [Theory]
    [InlineData("{\"applicationTitle\":\"My Jellyseerr\"}", "My Jellyseerr")]
    [InlineData("{\"applicationTitle\":\"\"}", "Seerr")]
    [InlineData("{}", "Seerr")]
    public async Task TestConnection_Success_ReturnsTrueWithExpectedTitle(string body, string expectedSubstring)
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, body);

        var service = CreateService(handler.Object, out _, out _);
        var (success, message) = await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.True(success);
        Assert.Contains(expectedSubstring, message);
    }

    [Fact]
    public async Task TestConnection_SkipValidation_UsesInsecureClient()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{\"applicationTitle\":\"Seerr\"}");
        using var httpClient = new HttpClient(handler.Object, disposeHandler: false);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("SeerrIntegrationInsecure")).Returns(httpClient);
        var service = new SeerrIntegrationService(
            factoryMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<SeerrIntegrationService>().Object);

        var (success, _) = await service.TestConnectionAsync(BaseUrl, ApiKey, true, CancellationToken.None);

        Assert.True(success);
        factoryMock.Verify(f => f.CreateClient("SeerrIntegrationInsecure"), Times.Once);
        factoryMock.Verify(f => f.CreateClient("SeerrIntegration"), Times.Never);
    }

    [Fact]
    public async Task TestConnection_DefaultValidation_UsesStrictClient()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{\"applicationTitle\":\"Seerr\"}");
        using var httpClient = new HttpClient(handler.Object, disposeHandler: false);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("SeerrIntegration")).Returns(httpClient);
        var service = new SeerrIntegrationService(
            factoryMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<SeerrIntegrationService>().Object);

        var (success, _) = await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.True(success);
        factoryMock.Verify(f => f.CreateClient("SeerrIntegration"), Times.Once);
        factoryMock.Verify(f => f.CreateClient("SeerrIntegrationInsecure"), Times.Never);
    }

    [Fact]
    public async Task TestConnection_CertificateError_ReturnsCertHint()
    {
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException(
                "The SSL connection could not be established.",
                new AuthenticationException("PartialChain")));

        var service = CreateService(mock.Object, out _, out _);
        var (success, message) = await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Skip certificate validation", message);
    }

    [Fact]
    public async Task TestConnection_CertificateError_WhenSkipped_DoesNotSuggestEnabling()
    {
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException(
                "The SSL connection could not be established.",
                new AuthenticationException("PartialChain")));

        var service = CreateService(mock.Object, out _, out _, "SeerrIntegrationInsecure");
        var (success, message) = await service.TestConnectionAsync(BaseUrl, ApiKey, true, CancellationToken.None);

        Assert.False(success);
        Assert.DoesNotContain("enable 'Skip certificate validation'", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestConnection_HttpError_ReturnsFalse()
    {
        var handler = CreateMockHandler(HttpStatusCode.Unauthorized, "");

        var service = CreateService(handler.Object, out _, out _);
        var (success, message) = await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.False(success);
        Assert.Contains("401", message);
    }

    [Fact]
    public async Task TestConnection_OversizedResponse_ReturnsFalseWithTooLargeMessage()
    {
        // A 200 OK whose declared Content-Length exceeds the metadata cap must be rejected by the
        // bounded reader (fast-reject via header) and surfaced as a failed connection, not thrown.
        var response = new HttpResponseMessage
        {
            StatusCode = HttpStatusCode.OK,
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        response.Content.Headers.ContentLength = Jellyfin.Plugin.JellyfinHelper.Services.Common.HttpResponseReader.MetadataMaxBytes + 1L;
        _trackedResponses.Add(response);

        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response);

        var service = CreateService(mock.Object, out _, out _);
        var (success, message) = await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.False(success);
        Assert.Contains("too large", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TestConnection_NetworkError_ReturnsFalse()
    {
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        var service = CreateService(mock.Object, out _, out _);
        var (success, message) = await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Connection refused", message);
    }

    [Fact]
    public async Task TestConnection_SetsApiKeyHeader()
    {
        HttpRequestMessage? capturedRequest = null;
        var response = CreateResponse(
            HttpStatusCode.OK,
            "{\"applicationTitle\":\"Test\"}");
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(response);

        var service = CreateService(mock.Object, out _, out _);
        await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.NotNull(capturedRequest);
        Assert.True(capturedRequest!.Headers.Contains("X-Api-Key"));
        Assert.Contains(ApiKey, capturedRequest.Headers.GetValues("X-Api-Key"));
    }

    [Fact]
    public async Task TestConnection_CallsCorrectEndpoint()
    {
        HttpRequestMessage? capturedRequest = null;
        var response = CreateResponse(
            HttpStatusCode.OK,
            "{}");
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(response);

        var service = CreateService(mock.Object, out _, out _);
        await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.NotNull(capturedRequest);
        Assert.Contains("api/v1/settings/main", capturedRequest!.RequestUri!.ToString());
    }

    [Theory]
    [InlineData("http://localhost:5055", "http://localhost:5055/api/v1/settings/main")]
    [InlineData("http://localhost:5055/", "http://localhost:5055/api/v1/settings/main")]
    [InlineData("http://localhost:5055/seerr", "http://localhost:5055/seerr/api/v1/settings/main")]
    [InlineData("http://localhost:5055/seerr/", "http://localhost:5055/seerr/api/v1/settings/main")]
    public async Task TestConnection_UriSlash_PreservesReverseProxyBasePath(string baseUrl, string expectedUri)
    {
        Uri? capturedUri = null;
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedUri = req.RequestUri)
            .ReturnsAsync(CreateResponse(HttpStatusCode.OK, "{}"));
        var service = CreateService(mock.Object, out _, out _);

        await service.TestConnectionAsync(baseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.NotNull(capturedUri);
        Assert.Equal(expectedUri, capturedUri.AbsoluteUri);
    }

    [Fact]
    public async Task Cleanup_NoRequests_ReturnsZeroCounts()
    {
        var emptyPage = MakeRequestPage([], 0);
        var handler = CreateMockHandler(HttpStatusCode.OK, emptyPage);

        var service = CreateService(handler.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(0, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);
        Assert.Equal(0, result.Failed);
        Assert.False(result.DryRun);
    }

    [Fact]
    public async Task Cleanup_AllRequestsYoung_NoneExpired()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-10)),
            (2, DateTimeOffset.UtcNow.AddDays(-5)),
            (3, DateTimeOffset.UtcNow.AddDays(-1))
        };
        var page = MakeRequestPage(requests, 3);
        var handler = CreateMockHandler(HttpStatusCode.OK, page);

        var service = CreateService(handler.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(3, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);
    }

    [Fact]
    public async Task Cleanup_SomeExpired_DryRun_CountsButNoDeletes()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400)), // expired
            (2, DateTimeOffset.UtcNow.AddDays(-10)),   // young
            (3, DateTimeOffset.UtcNow.AddDays(-500))   // expired
        };
        var page = MakeRequestPage(requests, 3);

        // GET page -> resolve title #1 -> resolve title #3 (no deletes in dry run)
        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page),
            (HttpStatusCode.OK, MakeMovieDetails("Expired Movie 1")),
            (HttpStatusCode.OK, MakeMovieDetails("Expired Movie 3")));

        var service = CreateService(handler.Object, out _, out var pluginLogMock);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, true, cancellationToken: CancellationToken.None);

        Assert.Equal(3, result.TotalChecked);
        Assert.Equal(2, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);
        Assert.True(result.DryRun);

        // Verify dry run logs go to plugin log
        pluginLogMock.Verify(
            x => x.LogInfo(
                "SeerrCleanup",
                It.Is<string>(s => s.Contains("[Dry Run]")),
                It.IsAny<ILogger>()),
            Times.Exactly(2));

        // Verify no DELETE requests were sent during dry run
        handler.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Delete),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Cleanup_ExpiredRequests_ActiveMode_DeletesSuccessfully()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400)),
            (2, DateTimeOffset.UtcNow.AddDays(-10))
        };
        var page = MakeRequestPage(requests, 2);

        // GET requests -> resolve title -> DELETE
        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page),
            (HttpStatusCode.OK, MakeMovieDetails("The Matrix")),
            (HttpStatusCode.NoContent, ""));

        var service = CreateService(handler.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(2, result.TotalChecked);
        Assert.Equal(1, result.ExpiredFound);
        Assert.Equal(1, result.Deleted);
        Assert.Equal(0, result.Failed);
        Assert.False(result.DryRun);
    }

    [Fact]
    public async Task Cleanup_DeleteFails_CountsAsFailure()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400))
        };
        var page = MakeRequestPage(requests, 1);

        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page),
            (HttpStatusCode.OK, MakeMovieDetails("Broken Movie")),
            (HttpStatusCode.InternalServerError, ""));

        var service = CreateService(handler.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.TotalChecked);
        Assert.Equal(1, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);
        Assert.Equal(1, result.Failed);
    }

    [Fact]
    public async Task Cleanup_ExpiredRequestWithInvalidId_IsSkippedAndCountedFailedNoDelete()
    {
        // Guard: a request whose Id deserialized to 0 (or negative) must be skipped, hitting
        // api/v1/request/0 is an unintended endpoint. It is counted as failed and NEVER deleted.
        var requests = new List<(int, DateTimeOffset)>
        {
            (0, DateTimeOffset.UtcNow.AddDays(-400)) // expired, but invalid Id
        };
        var page = MakeRequestPage(requests, 1);

        // Only the page GET is expected, no title resolve, no DELETE.
        var handler = CreateSequenceHandler((HttpStatusCode.OK, page));

        var service = CreateService(handler.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);
        Assert.Equal(1, result.Failed);

        // Assert no DELETE was ever attempted for the invalid request.
        handler.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Delete),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Cleanup_CancellationToken_ThrowsWhenCancelled()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400))
        };
        var page = MakeRequestPage(requests, 1);
        var handler = CreateMockHandler(HttpStatusCode.OK, page);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var service = CreateService(handler.Object, out _, out _);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task Cleanup_JustBeforeCutoff_NotExpired()
    {
        // Request created 364 days ago should NOT be expired (well within the 365-day threshold)
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-364))
        };
        var page = MakeRequestPage(requests, 1);
        var handler = CreateMockHandler(HttpStatusCode.OK, page);

        var service = CreateService(handler.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
    }

    [Fact]
    public async Task Cleanup_OneDayOverCutoff_IsExpired()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-366))
        };
        var page = MakeRequestPage(requests, 1);

        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page),
            (HttpStatusCode.OK, MakeMovieDetails("Old Movie")),
            (HttpStatusCode.NoContent, ""));

        var service = CreateService(handler.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.TotalChecked);
        Assert.Equal(1, result.ExpiredFound);
        Assert.Equal(1, result.Deleted);
    }

    // Fail-CLOSED on unknown creation date. A missing/null/default/
    // future createdAt must NEVER be treated as expired - non-dry-run so a regression would DELETE.

    private static string MakeRawRequestPage(string requestObjectJson, int totalResults = 1) =>
        "{\"pageInfo\":{\"page\":1,\"pages\":1,\"results\":" + totalResults
        + ",\"pageSize\":50},\"results\":[" + requestObjectJson + "]}";

    public static TheoryData<string> FailClosedCreatedAtCases()
    {
        var future = DateTimeOffset.UtcNow.AddDays(5).ToString("O");
        return new TheoryData<string>
        {
            "{\"id\":1,\"status\":1,\"media\":{\"mediaType\":\"movie\",\"tmdbId\":100,\"status\":1}}",
            "{\"id\":1,\"createdAt\":null,\"status\":1,\"media\":{\"mediaType\":\"movie\",\"tmdbId\":100,\"status\":1}}",
            "{\"id\":1,\"createdAt\":\"0001-01-01T00:00:00+00:00\",\"status\":1,\"media\":{\"mediaType\":\"movie\",\"tmdbId\":100,\"status\":1}}",
            $"{{\"id\":1,\"createdAt\":\"{future}\",\"status\":1,\"media\":{{\"mediaType\":\"movie\",\"tmdbId\":100,\"status\":1}}}}",
        };
    }

    [Theory]
    [MemberData(nameof(FailClosedCreatedAtCases))]
    public async Task Cleanup_UnknownOrFutureCreatedAt_IsNotDeleted(string requestObjectJson)
    {
        var page = MakeRawRequestPage(requestObjectJson);
        var handler = CreateMockHandler(HttpStatusCode.OK, page);
        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 90, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);
    }

    [Fact]
    public void SeerrRequest_MissingCreatedAt_DeserializesToNull()
    {
        var request = JsonSerializer.Deserialize<SeerrRequest>("{\"id\":1,\"status\":1}");
        Assert.NotNull(request);
        Assert.Null(request!.CreatedAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Cleanup_MaxAgeDaysNonPositive_ThrowsArgumentOutOfRange(int maxAgeDays)
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{}");
        var service = CreateService(handler.Object, out _, out _);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, maxAgeDays, false, cancellationToken: CancellationToken.None));
    }

    [Fact]
    public async Task Cleanup_EmptyResultsList_HandlesGracefully()
    {
        var json = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 1, pages = 1, results = 0, pageSize = 50 },
            results = Array.Empty<object>()
        });
        var handler = CreateMockHandler(HttpStatusCode.OK, json);

        var service = CreateService(handler.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(0, result.TotalChecked);
    }

    [Fact]
    public async Task Cleanup_RequestWithoutMedia_StillProcessed()
    {
        // Request without media property
        var json = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 1, pages = 1, results = 1, pageSize = 50 },
            results = new[]
            {
                new
                {
                    id = 42,
                    createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"),
                    status = 1,
                    media = (object?)null
                }
            }
        });

        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, json),
            (HttpStatusCode.NoContent, ""));

        var service = CreateService(handler.Object, out _, out var pluginLogMock);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, true, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.TotalChecked);
        Assert.Equal(1, result.ExpiredFound);

        // Verify fallback log message goes to plugin log
        pluginLogMock.Verify(
            x => x.LogInfo(
                "SeerrCleanup",
                It.Is<string>(s => s.Contains("request #42")),
                It.IsAny<ILogger>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public void SeerrCleanupResult_DefaultValues()
    {
        var result = new SeerrCleanupResult();
        Assert.Equal(0, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);
        Assert.Equal(0, result.Failed);
        Assert.False(result.DryRun);
    }

    [Fact]
    public void SeerrRequest_DateTimeOffsetParsesUtc()
    {
        var json = "{\"id\":1,\"createdAt\":\"2024-01-15T10:30:00.000Z\",\"status\":2}";
        var request = JsonSerializer.Deserialize<SeerrRequest>(json);

        Assert.NotNull(request);
        Assert.Equal(1, request!.Id);
        var createdAt = Assert.IsType<DateTimeOffset>(request.CreatedAt);
        Assert.Equal(2024, createdAt.Year);
        Assert.Equal(1, createdAt.Month);
        Assert.Equal(15, createdAt.Day);
        Assert.Equal(TimeSpan.Zero, createdAt.Offset);
    }

    [Fact]
    public void SeerrMedia_DeserializesCorrectly()
    {
        var json = "{\"mediaType\":\"tv\",\"tmdbId\":12345,\"status\":5}";
        var media = JsonSerializer.Deserialize<SeerrMedia>(json);

        Assert.NotNull(media);
        Assert.Equal("tv", media!.MediaType);
        Assert.Equal(12345, media.TmdbId);
        Assert.Equal(5, media.Status);
    }

    [Fact]
    public void SeerrPageInfo_DeserializesCorrectly()
    {
        var json = "{\"page\":2,\"pages\":5,\"results\":250,\"pageSize\":50}";
        var info = JsonSerializer.Deserialize<SeerrPageInfo>(json);

        Assert.NotNull(info);
        Assert.Equal(2, info!.Page);
        Assert.Equal(5, info.Pages);
        Assert.Equal(250, info.Results);
        Assert.Equal(50, info.PageSize);
    }

    [Fact]
    public void SeerrRequestPage_DeserializesCorrectly()
    {
        var json = """
        {
            "pageInfo": {"page":1,"pages":1,"results":1,"pageSize":50},
            "results": [{"id":7,"createdAt":"2024-06-01T00:00:00Z","status":2}]
        }
        """;
        var page = JsonSerializer.Deserialize<SeerrRequestPage>(json);

        Assert.NotNull(page);
        Assert.Single(page!.Results);
        Assert.Equal(7, page.Results[0].Id);
        Assert.Equal(1, page.PageInfo.Page);
    }

    [Fact]
    public void SeerrMainSettings_DeserializesCorrectly()
    {
        var json = "{\"applicationTitle\":\"My Overseerr\"}";
        var settings = JsonSerializer.Deserialize<SeerrMainSettings>(json);

        Assert.NotNull(settings);
        Assert.Equal("My Overseerr", settings!.ApplicationTitle);
    }

    [Fact]
    public void SeerrMainSettings_EmptyJson_DefaultsEmpty()
    {
        var json = "{}";
        var settings = JsonSerializer.Deserialize<SeerrMainSettings>(json);

        Assert.NotNull(settings);
        Assert.Equal(string.Empty, settings!.ApplicationTitle);
    }

    [Fact]
    public void PageSize_Is50()
    {
        Assert.Equal(50, SeerrIntegrationService.PageSize);
    }

    [Fact]
    public async Task Cleanup_DryRun_LogsResolvedTitle()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400))
        };
        var page = MakeRequestPage(requests, 1);

        // GET requests -> resolve title (movie detail)
        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page),
            (HttpStatusCode.OK, MakeMovieDetails("Inception")));

        var service = CreateService(handler.Object, out _, out var pluginLogMock);
        await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, true, cancellationToken: CancellationToken.None);

        pluginLogMock.Verify(
            x => x.LogInfo(
                "SeerrCleanup",
                It.Is<string>(s => s.Contains("\"Inception\"") && s.Contains("[Dry Run]")),
                It.IsAny<ILogger>()),
            Times.Once);
    }

    [Fact]
    public async Task Cleanup_ActiveMode_LogsResolvedTitle()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400))
        };
        var page = MakeRequestPage(requests, 1);

        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page),
            (HttpStatusCode.OK, MakeMovieDetails("Interstellar")),
            (HttpStatusCode.NoContent, ""));

        var service = CreateService(handler.Object, out _, out var pluginLogMock);
        await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        pluginLogMock.Verify(
            x => x.LogInfo(
                "SeerrCleanup",
                It.Is<string>(s => s.Contains("\"Interstellar\"") && s.Contains("Deleted")),
                It.IsAny<ILogger>()),
            Times.Once);
    }

    [Fact]
    public async Task Cleanup_DryRun_TwoPages_ProcessesAllExpired()
    {
        var page1Requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400)),
            (2, DateTimeOffset.UtcNow.AddDays(-500))
        };
        var page2Requests = new List<(int, DateTimeOffset)>
        {
            (3, DateTimeOffset.UtcNow.AddDays(-600))
        };
        // totalResults must exceed PageSize (50) so that skip += PageSize keeps hasMore true
        // after the first page, allowing the second page to be fetched.
        var page1 = MakeRequestPage(page1Requests, 51, page: 1, pages: 2);
        var page2 = MakeRequestPage(page2Requests, 51, page: 2, pages: 2);

        // Phase 1: two pages fetched, Phase 2: three title resolutions
        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page1),
            (HttpStatusCode.OK, page2),
            (HttpStatusCode.OK, MakeMovieDetails("Film A")),
            (HttpStatusCode.OK, MakeMovieDetails("Film B")),
            (HttpStatusCode.OK, MakeMovieDetails("Film C")));

        var service = CreateService(handler.Object, out _, out var pluginLogMock);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, true, cancellationToken: CancellationToken.None);

        Assert.Equal(3, result.TotalChecked);
        Assert.Equal(3, result.ExpiredFound);
        Assert.True(result.DryRun);

        pluginLogMock.Verify(
            x => x.LogInfo(
                "SeerrCleanup",
                It.Is<string>(s => s.Contains("[Dry Run]")),
                It.IsAny<ILogger>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task Cleanup_DryRun_TvMedia_ResolvesTvTitle()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400))
        };
        var page = MakeRequestPageWithMediaType("tv", requests, 1);

        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page),
            (HttpStatusCode.OK, MakeTvDetails("Breaking Bad")));

        var service = CreateService(handler.Object, out _, out var pluginLogMock);
        await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, true, cancellationToken: CancellationToken.None);

        pluginLogMock.Verify(
            x => x.LogInfo(
                "SeerrCleanup",
                It.Is<string>(s => s.Contains("\"Breaking Bad\"") && s.Contains("[Dry Run]")),
                It.IsAny<ILogger>()),
            Times.Once);
    }

    [Fact]
    public async Task Cleanup_TitleResolutionFails_FallsBackToUnknown()
    {
        var requests = new List<(int, DateTimeOffset)>
        {
            (1, DateTimeOffset.UtcNow.AddDays(-400))
        };
        var page = MakeRequestPage(requests, 1);

        // GET requests -> title resolution returns 404
        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page),
            (HttpStatusCode.NotFound, ""));

        var service = CreateService(handler.Object, out _, out var pluginLogMock);
        await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, true, cancellationToken: CancellationToken.None);

        pluginLogMock.Verify(
            x => x.LogInfo(
                "SeerrCleanup",
                It.Is<string>(s => s.Contains("\"Unknown\"") && s.Contains("[Dry Run]")),
                It.IsAny<ILogger>()),
            Times.Once);
    }

    // Error-path & bug-surface coverage

    [Theory]
    [InlineData("not-a-url", ApiKey)]
    [InlineData(BaseUrl, "   ")]
    public async Task Cleanup_InvalidConfig_MarksFailure_DoesNotThrow(string baseUrl, string apiKey)
    {
        // Invalid base URL or empty/whitespace API key must be caught inside CreateClient
        // and mapped to Failed=1 instead of throwing to the caller.
        var handler = new Mock<HttpMessageHandler>();
        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(baseUrl, apiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.TotalChecked);
        Assert.Equal(0, result.Deleted);
    }

    [Fact]
    public async Task Cleanup_HttpErrorOnFirstPage_MarksFailedAndBreaks()
    {
        // HttpRequestException during page fetch must be caught and log-and-break,
        // not propagate up and abort the entire cleanup pipeline.
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("connection reset"));

        var service = CreateService(mock.Object, out _, out _);
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.TotalChecked);
    }

    [Fact]
    public async Task Cleanup_MalformedJsonOnFirstPage_MarksFailedAndBreaks()
    {
        // JsonException must NOT crash; break pagination gracefully with a Failed count.
        var handler = CreateMockHandler(HttpStatusCode.OK, "not-json{");
        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.Failed);
    }

    [Fact]
    public async Task Cleanup_ResponseMissingPageInfo_MarksFailedAndBreaks()
    {
        // BUG SURFACE: a response with results but no pageInfo used to loop forever (skip never advanced because pageInfo.Results was undefined).
        var json = JsonSerializer.Serialize(new
        {
            pageInfo = (object?)null,
            results = new[]
            {
                new
                {
                    id = 1,
                    createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"),
                    status = 2
                }
            }
        });

        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, true, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.Failed);
    }

    public static TheoryData<bool> ResolveMediaShortCircuitCases() => new()
    {
        true,
        false,
    };

    [Theory]
    [MemberData(nameof(ResolveMediaShortCircuitCases))]
    internal async Task ResolveMediaTitleAsync_NoResolvableMedia_ReturnsUnknown_NoHttpCall(bool nullMedia)
    {
        // Both a null media and a media with a non-resolvable TMDB id (0) must short-circuit BEFORE any HTTP
        // call so no Seerr API quota is spent on a request that cannot possibly resolve.
        var media = nullMedia ? null : new SeerrMedia { MediaType = "movie", TmdbId = 0 };

        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Should not be called"));

        var service = CreateService(mock.Object, out _, out _);
        using var httpClient = new HttpClient(mock.Object);
        var baseUri = new Uri(BaseUrl + "/");

        var title = await service.ResolveMediaTitleAsync(httpClient, baseUri, ApiKey, media, CancellationToken.None);

        Assert.Equal("Unknown", title);
        // Sentinel-exception observation alone is insufficient: a future broad catch could swallow it and still return "Unknown".
        mock.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task ResolveMediaTitleAsync_HttpError_ReturnsUnknown_DoesNotThrow()
    {
        // A 500 from the movie-detail endpoint must degrade gracefully to "Unknown",
        // never propagate a stack trace up into the cleanup summary.
        var handler = CreateMockHandler(HttpStatusCode.InternalServerError, string.Empty);
        var service = CreateService(handler.Object, out _, out _);
        using var httpClient = new HttpClient(handler.Object);
        var baseUri = new Uri(BaseUrl + "/");

        var title = await service.ResolveMediaTitleAsync(
            httpClient,
            baseUri,
            ApiKey,
            new SeerrMedia { MediaType = "movie", TmdbId = 42 },
            CancellationToken.None);

        Assert.Equal("Unknown", title);
    }

    [Fact]
    public async Task ResolveMediaTitleAsync_NetworkException_ReturnsUnknown()
    {
        // HttpRequestException must be caught inside the helper and produce "Unknown".
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("timeout"));

        var service = CreateService(mock.Object, out _, out _);
        using var httpClient = new HttpClient(mock.Object);
        var baseUri = new Uri(BaseUrl + "/");

        var title = await service.ResolveMediaTitleAsync(
            httpClient,
            baseUri,
            ApiKey,
            new SeerrMedia { MediaType = "movie", TmdbId = 42 },
            CancellationToken.None);

        Assert.Equal("Unknown", title);
    }

    // TryAddWithoutValidation for X-Api-Key =====

    [Fact]
    public async Task TestConnection_NonAsciiApiKey_DoesNotThrow()
    {
        var handler = CreateMockHandler(HttpStatusCode.Unauthorized, string.Empty);
        var service = CreateService(handler.Object, out _, out _);

        var nonAsciiKey = "キー12345";
        var exception = await Record.ExceptionAsync(
            () => service.TestConnectionAsync(BaseUrl, nonAsciiKey, cancellationToken: CancellationToken.None));

        Assert.Null(exception);
    }

    [Fact]
    public async Task TestConnection_ApiKeyWithInternalSpace_DoesNotThrow()
    {
        // RFC 7230 forbids whitespace inside header values - Add() throws FormatException. TryAddWithoutValidation() must silently pass it through so the server can reject the key with a proper HTTP error instead of crashing the plugin.
        var handler = CreateMockHandler(HttpStatusCode.Unauthorized, string.Empty);
        var service = CreateService(handler.Object, out _, out _);

        var exception = await Record.ExceptionAsync(
            () => service.TestConnectionAsync(BaseUrl, "key with spaces", cancellationToken: CancellationToken.None));

        Assert.Null(exception);
    }

    [Fact]
    public async Task TestConnectionAsync_ApiKeyWithCrlf_ThrowsArgumentException()
    {
        var handler = new Mock<HttpMessageHandler>();
        var service = CreateService(handler.Object, out _, out _);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.TestConnectionAsync("http://seerr.local", "key\r\nX-Injected: evil", cancellationToken: CancellationToken.None));
        Assert.Contains("CR, LF", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CleanupExpiredRequests_PartialPageResponse_UsesPageSizeForOffset()
    {
        // Arrange: first page returns 30 results (< PageSize=50) but pageInfo.Results=80 so hasMore is true after page 1 (skip=0 < 80).

        var page1Requests = Enumerable.Range(1, 30)
            .Select(i => (i, DateTimeOffset.UtcNow.AddDays(-10))) // young - not expired
            .ToList();

        // Build a page JSON with 30 results but totalResults=80 so pagination continues.
        var results1 = page1Requests.Select(r => new
        {
            id = r.i,
            createdAt = r.Item2.ToString("O"),
            status = 2,
            media = new { mediaType = "movie", tmdbId = r.i * 100, status = 5 }
        }).ToList<object>();

        var page1Json = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 1, pages = 2, results = 80, pageSize = 50 },
            results = results1
        });

        // Second page: also young requests; totalResults=80, skip will be 50 after page1.
        var page2Requests = Enumerable.Range(51, 30)
            .Select(i => (i, DateTimeOffset.UtcNow.AddDays(-10)))
            .ToList();

        var results2 = page2Requests.Select(r => new
        {
            id = r.i,
            createdAt = r.Item2.ToString("O"),
            status = 2,
            media = new { mediaType = "movie", tmdbId = r.i * 100, status = 5 }
        }).ToList<object>();

        var page2Json = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 2, pages = 2, results = 80, pageSize = 50 },
            results = results2
        });

        var capturedUrls = new List<string>();
        var mock = new Mock<HttpMessageHandler>();
        // Track every outgoing request URI before returning the canned responses.
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                if (req.RequestUri != null)
                {
                    capturedUrls.Add(req.RequestUri.ToString());
                }
            })
            .ReturnsAsync(() =>
            {
                // Return page1 for the first call, page2 for the second.
                var responseIndex = capturedUrls.Count - 1;
                var (statusCode, content) = responseIndex == 0
                    ? (HttpStatusCode.OK, page1Json)
                    : (HttpStatusCode.OK, page2Json);
                return CreateResponse(statusCode, content);
            });

        var service = CreateService(mock.Object, out _, out _);

        // Act
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, false, cancellationToken: CancellationToken.None);

        // Assert: two page GETs were made (pagination really continued past the partial page)
        var pageGetUrls = capturedUrls.Where(u => u.Contains("api/v1/request")).ToList();
        Assert.Equal(2, pageGetUrls.Count);

        // The first GET must use skip=0
        Assert.Contains("skip=0", pageGetUrls[0]);

        // The second GET must use skip=50 (PageSize), NOT skip=30 (count of results returned)
        Assert.Contains("skip=50", pageGetUrls[1]);
        Assert.DoesNotContain("skip=30", pageGetUrls[1]);

        // Sanity: all 60 requests were young so none should be marked expired
        Assert.Equal(60, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
    }

    [Fact]
    public async Task Cleanup_ApprovedRequest_IsNotDeleted()
    {
        var json = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 1, pages = 1, results = 1, pageSize = 50 },
            results = new[]
            {
                new
                {
                    id = 99,
                    createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"),
                    status = 2, // approved
                    media = new { mediaType = "movie", tmdbId = 9900, status = 2 }
                }
            }
        });

        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: CancellationToken.None);

        // Request is old enough, but status=2 (approved) must prevent deletion
        Assert.Equal(1, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);

        // Verify DELETE was never sent
        handler.Protected().Verify(
            "SendAsync",
            Times.Once(), // only the GET
            ItExpr.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Get),
            ItExpr.IsAny<CancellationToken>());
        handler.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Delete),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Cleanup_MixedStatuses_OnlyDeletesPending()
    {
        var json = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 1, pages = 1, results = 3, pageSize = 50 },
            results = new[]
            {
                new { id = 1, createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"), status = 1, media = new { mediaType = "movie", tmdbId = 100, status = 1 } },
                new { id = 2, createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"), status = 2, media = new { mediaType = "movie", tmdbId = 200, status = 2 } },
                new { id = 3, createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"), status = 3, media = new { mediaType = "movie", tmdbId = 300, status = 3 } }
            }
        });

        // GET page, then GET title for id=1, DELETE id=1, GET title for id=3, DELETE id=3
        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, json),
            (HttpStatusCode.OK, MakeMovieDetails("Movie1")),
            (HttpStatusCode.NoContent, ""),
            (HttpStatusCode.OK, MakeMovieDetails("Movie3")),
            (HttpStatusCode.NoContent, ""));

        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: CancellationToken.None);

        Assert.Equal(3, result.TotalChecked);
        Assert.Equal(2, result.ExpiredFound);  // id=1 (pending) and id=3 (declined), not id=2 (approved)
        Assert.Equal(2, result.Deleted);
    }

    [Theory]
    [InlineData(4)] // available
    [InlineData(5)] // partially available
    public async Task Cleanup_AvailableOrPartiallyAvailableRequest_IsNotDeleted(int status)
    {
        // Requests with status=4 (available) or status=5 (partially available) represent content that has already been downloaded.
        var json = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 1, pages = 1, results = 1, pageSize = 50 },
            results = new[]
            {
                new
                {
                    id = 42,
                    createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"),
                    status,
                    media = new { mediaType = "movie", tmdbId = 4200, status }
                }
            }
        });

        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
        Assert.Equal(0, result.Deleted);

        handler.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Delete),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Cleanup_Page2FetchFails_SkipsDeletion_EvenWhenPage1HadExpiredItems()
    {
        // This test pins the most critical safety guarantee in the service: when Phase 1 pagination does not complete cleanly, Phase 2 must not delete anything - acting on a partial snapshot would permanently remove requests whose expiry status could not be confirmed from the missing.

        var page1 = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 1, pages = 2, results = 100, pageSize = 50 },
            results = new[]
            {
                new
                {
                    id = 1,
                    createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"),
                    status = 1, // pending - would normally be deleted
                    media = new { mediaType = "movie", tmdbId = 100, status = 1 }
                },
                new
                {
                    id = 2,
                    createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"),
                    status = 3, // declined - would normally be deleted
                    media = new { mediaType = "movie", tmdbId = 200, status = 3 }
                }
            }
        });

        using var page1Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(page1, System.Text.Encoding.UTF8, "application/json")
        };
        var callCount = 0;
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((_, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // First call: page 1 succeeds - two expired deletable requests
                    return Task.FromResult(page1Response);
                }

                // Second call: page 2 fetch fails - pagination is incomplete
                throw new HttpRequestException("connection reset by peer");
            });

        var service = CreateService(mock.Object, out _, out var pluginLogMock);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: CancellationToken.None);

        // Phase 1 failed partway through: no deletion must occur regardless of what page 1 found
        Assert.Equal(0, result.Deleted);
        Assert.Equal(1, result.Failed);

        // The phaseOneFailed warning must have been logged
        pluginLogMock.Verify(
            x => x.LogWarning(
                "SeerrCleanup",
                It.Is<string>(s => s.Contains("pagination") || s.Contains("incomplete") || s.Contains("snapshot")),
                null,
                It.IsAny<ILogger>()),
            Times.Once);

        // No DELETE request must ever leave the service
        mock.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.Is<HttpRequestMessage>(r => r.Method == HttpMethod.Delete),
            ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Cleanup_AllPagesSucceed_DeletionProceeds()
    {
        // Counter-test: when all pages fetch successfully, Phase 2 deletion runs normally.
        // This guards against a regression where phaseOneFailed is set too eagerly.
        var page1 = JsonSerializer.Serialize(new
        {
            pageInfo = new { page = 1, pages = 1, results = 1, pageSize = 50 },
            results = new[]
            {
                new
                {
                    id = 7,
                    createdAt = DateTimeOffset.UtcNow.AddDays(-400).ToString("O"),
                    status = 1, // pending - must be deleted
                    media = new { mediaType = "movie", tmdbId = 700, status = 1 }
                }
            }
        });

        var handler = CreateSequenceHandler(
            (HttpStatusCode.OK, page1),
            (HttpStatusCode.OK, MakeMovieDetails("OldMovie")),
            (HttpStatusCode.NoContent, ""));

        var service = CreateService(handler.Object, out _, out _);

        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 30, false, cancellationToken: CancellationToken.None);

        Assert.Equal(1, result.Deleted);
        Assert.Equal(0, result.Failed);
    }

    [Fact]
    [Trait("Category", "Security")]
    public async Task TestConnection_ExplicitOptInUsesInsecureClient()
    {
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(CreateResponse(HttpStatusCode.OK, "{\"applicationTitle\":\"Seerr\"}"));

        var service = CreateService(mock.Object, out _, out _, "SeerrIntegrationInsecure");
        var (success, _) = await service.TestConnectionAsync(BaseUrl, ApiKey, skipCertificateValidation: true, cancellationToken: CancellationToken.None);

        Assert.True(success);
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task Cleanup_5000YoungRequests_CompletesWithin2Seconds()
    {
        var requests = new List<(int Id, DateTimeOffset CreatedAt)>(5000);
        for (var i = 1; i <= 5000; i++)
        {
            requests.Add((i, DateTimeOffset.UtcNow.AddDays(-1)));
        }

        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync<HttpRequestMessage, CancellationToken, HttpMessageHandler, HttpResponseMessage>((req, _) =>
            {
                // Honor the take/skip pagination the service drives so TotalChecked reflects the
                // 5000 real requests once, not a fixed full page returned on every call.
                var query = req.RequestUri?.Query ?? string.Empty;
                var skip = 0;
                var match = SkipQueryRegex().Match(query);
                if (match.Success)
                {
                    skip = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                }

                var slice = requests.Skip(skip).Take(SeerrIntegrationService.PageSize).ToList();
                return CreateResponse(HttpStatusCode.OK, MakeRequestPage(slice, 5000));
            });

        var service = CreateService(handler.Object, out _, out _);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await service.CleanupExpiredRequestsAsync(BaseUrl, ApiKey, 365, dryRun: true, cancellationToken: CancellationToken.None);
        sw.Stop();

        Assert.Equal(5000, result.TotalChecked);
        Assert.Equal(0, result.ExpiredFound);
        if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
        {
            Assert.True(sw.ElapsedMilliseconds < 2000, "Cleanup took too long: " + sw.ElapsedMilliseconds + "ms");
        }
    }

    [Fact]
    public async Task TestConnection_ServerRedirects_ReturnsActionableMessage()
    {
        // A 3xx is never auto-followed (SSRF/MITM hardening); the test must explain the redirect and point
        // at the URL rather than returning a cryptic "HTTP 301".
        var mock = new Mock<HttpMessageHandler>();
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var resp = CreateResponse(HttpStatusCode.MovedPermanently, string.Empty);
                resp.Headers.Location = new Uri("https://seerr.example.com/api/v1/settings/main");
                return resp;
            });

        var service = CreateService(mock.Object, out _, out _);
        var (success, message) = await service.TestConnectionAsync(BaseUrl, ApiKey, cancellationToken: CancellationToken.None);

        Assert.False(success);
        Assert.Contains("redirect", message, StringComparison.OrdinalIgnoreCase);
    }
}
