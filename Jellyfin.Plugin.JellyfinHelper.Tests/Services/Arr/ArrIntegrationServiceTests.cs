using System.Net;
using System.Security.Authentication;
using System.Text;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Arr;

public class ArrIntegrationServiceTests : IDisposable
{
    private readonly List<HttpClient> _clients = [];

    private static ResourceBudget HealthyResources() => new(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8));

    public void Dispose()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    private ArrIntegrationService CreateService(HttpMessageHandler handler, string clientName = "ArrIntegration")
    {
        var httpClient = new HttpClient(handler);
        _clients.Add(httpClient);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(clientName)).Returns(httpClient);
        var logger = TestMockFactory.CreateLogger<ArrIntegrationService>();
        return new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), logger.Object, HealthyResources());
    }

    // Variant that exposes the pluginLog mock so tests can verify log calls.
    private ArrIntegrationService CreateServiceWithMockLog(
        HttpMessageHandler handler,
        out Mock<IPluginLogService> pluginLogMock)
    {
        pluginLogMock = new Mock<IPluginLogService>();
        var httpClient = new HttpClient(handler);
        _clients.Add(httpClient);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegration")).Returns(httpClient);
        var logger = TestMockFactory.CreateLogger<ArrIntegrationService>();
        return new ArrIntegrationService(factoryMock.Object, pluginLogMock.Object, logger.Object, HealthyResources());
    }

    private static Mock<HttpMessageHandler> CreateMockHandler(HttpStatusCode statusCode, string content)
    {
        return TestMockFactory.CreateHttpMessageHandler(statusCode, content);
    }

    private static Mock<HttpMessageHandler> CreateCapturingHandler(string json, List<Uri?> seenUris)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => seenUris.Add(request.RequestUri))
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        return handler;
    }

    [Fact]
    public async Task TestConnection_EmptyUrl_ReturnsFalse()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{}");
        var service = CreateService(handler.Object);

        var (success, message) = await service.TestConnectionAsync(string.Empty, "apikey123", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.Contains("URL", message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BulkCatalogMapsOptionalMetadataWithoutLosingExistingIdentityAndAvailability(bool movie)
    {
        const string json = """[{"title":"Title","year":2020,"tmdbId":123,"tvdbId":456,"imdbId":"tt123456","hasFile":true,"genres":["Animation","Children"],"seriesType":"anime","status":"ended","overview":"provider synopsis","ratings":{"tmdb":{"value":8},"value":7},"inCinemas":"2020-06-01T00:00:00Z","firstAired":"2020-06-01T00:00:00Z","statistics":{"episodeFileCount":7}}]""";
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object);
        if (movie)
        {
            var item = Assert.Single((await service.GetRadarrMoviesAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken))!);
            Assert.Equal(123, item.TmdbId);
            Assert.Equal("tt123456", item.ImdbId);
            Assert.True(item.HasFile);
            Assert.Equal(["Animation", "Children"], item.Genres);
            Assert.Equal("provider synopsis", item.Overview);
            Assert.Equal(2020, item.Year);
            Assert.Equal(8, item.CommunityRating);
            Assert.Equal(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc), item.PremiereDate);
        }
        else
        {
            var item = Assert.Single((await service.GetSonarrSeriesAsync("http://localhost:8989", "testapikey", cancellationToken: TestContext.Current.CancellationToken))!);
            Assert.Equal(123, item.TmdbId);
            Assert.Equal(456, item.TvdbId);
            Assert.Equal("tt123456", item.ImdbId);
            Assert.Equal(7, item.EpisodeFileCount);
            Assert.Equal("anime", item.SeriesType);
            Assert.Equal(["Animation", "Children"], item.Genres);
            Assert.Equal("provider synopsis", item.Overview);
            Assert.Equal(2020, item.Year);
            Assert.Equal(7, item.CommunityRating);
            Assert.Equal("ended", item.Status);
            Assert.Equal(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc), item.PremiereDate);
        }
    }

    [Theory]
    [InlineData(true, "0")]
    [InlineData(false, "0")]
    [InlineData(true, "true")]
    [InlineData(false, "true")]
    [InlineData(true, "{}")]
    [InlineData(false, "{}")]
    [InlineData(true, "[]")]
    [InlineData(false, "[]")]
    [InlineData(true, "null")]
    [InlineData(false, "null")]
    public async Task MalformedOptionalCatalogMetadataCannotDiscardEitherTheRowOrItsValidPredecessor(bool movie, string optional)
    {
        var json = $$$"""[{"title":"First","year":2020,"tmdbId":1,"tvdbId":11,"imdbId":"tt1","hasFile":true,"path":"/media/first","inCinemas":"2020-06-01","firstAired":"2020-06-01","status":"ended","genres":["Drama"],"overview":"known","seriesType":"anime","statistics":{"episodeFileCount":2}},{"title":"Second","year":2021,"tmdbId":2,"tvdbId":22,"imdbId":"tt2","hasFile":true,"path":"/media/second","inCinemas":{{{optional}}},"firstAired":{{{optional}}},"status":{{{optional}}},"genres":{{{optional}}},"overview":{{{optional}}},"seriesType":{{{optional}}},"statistics":{"episodeFileCount":3}}]""";
        var service = CreateService(CreateMockHandler(HttpStatusCode.OK, json).Object);
        if (movie)
        {
            var items = Assert.IsType<List<ArrMovie>>(await service.GetRadarrMoviesAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(new[] { 1, 2 }, items.Select(item => item.TmdbId));
            Assert.All(items, item => Assert.True(item.HasFile));
            Assert.Equal(new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc), items[0].PremiereDate);
            Assert.Null(items[1].PremiereDate);
            Assert.Null(items[1].Overview);
        }
        else
        {
            var items = Assert.IsType<List<ArrSeries>>(await service.GetSonarrSeriesAsync("http://localhost:8989", "testapikey", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(new[] { 1, 2 }, items.Select(item => item.TmdbId));
            Assert.Equal(new[] { 2, 3 }, items.Select(item => item.EpisodeFileCount));
            Assert.Equal("ended", items[0].Status);
            Assert.Null(items[1].Status);
            Assert.Null(items[1].SeriesType);
            Assert.Null(items[1].PremiereDate);
            Assert.Null(items[1].Overview);
        }
    }

    [Fact]
    public async Task TestConnection_EmptyApiKey_ReturnsFalse()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{}");
        var service = CreateService(handler.Object);

        var (success, message) = await service.TestConnectionAsync("http://localhost:7878", string.Empty, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.Contains("API", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TestConnection_NullUrl_ReturnsFalse()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{}");
        var service = CreateService(handler.Object);

        var (success, _) = await service.TestConnectionAsync(null!, "apikey123", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
    }

    [Fact]
    public async Task TestConnection_NullApiKey_ReturnsFalse()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{}");
        var service = CreateService(handler.Object);

        var (success, _) = await service.TestConnectionAsync("http://localhost:7878", null!, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
    }

    [Fact]
    public async Task TestConnection_CloudMetadataHost_IsBlockedBeforeAnyRequest()
    {
        // SSRF guard: the service (not just the controller) must refuse cloud metadata endpoints, so the configuration-save path that calls the service directly cannot reach them.
        var handler = CreateMockHandler(HttpStatusCode.OK, "{}");
        var service = CreateService(handler.Object);

        var (success, _) = await service.TestConnectionAsync("http://169.254.169.254", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        handler.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("Radarr", "5.2.0.1234", "http://localhost:7878")]
    [InlineData("Sonarr", "4.0.1.100", "http://localhost:8989")]
    public async Task TestConnection_SuccessfulResponse_ReturnsTrue(string appName, string version, string url)
    {
        var json = $$"""{"appName":"{{appName}}","version":"{{version}}"}""";
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object);

        var (success, message) = await service.TestConnectionAsync(url, "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(success);
        Assert.Contains(appName, message);
        Assert.Contains(version, message);
    }

    [Fact]
    public async Task TestConnection_UnauthorizedResponse_ReturnsFalse()
    {
        var handler = CreateMockHandler(HttpStatusCode.Unauthorized, "Unauthorized");
        var service = CreateService(handler.Object);

        var (success, message) = await service.TestConnectionAsync("http://localhost:7878", "wrongkey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.Contains("failed", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TestConnection_ServerError_ReturnsFalse()
    {
        var handler = CreateMockHandler(HttpStatusCode.InternalServerError, "Error");
        var service = CreateService(handler.Object);

        var (success, _) = await service.TestConnectionAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
    }

    [Fact]
    public async Task TestConnection_InvalidJson_ReturnsFalse()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "not-json");
        var service = CreateService(handler.Object);

        var (success, message) = await service.TestConnectionAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.False(string.IsNullOrWhiteSpace(message));
    }

    [Fact]
    public async Task TestConnection_EmptyJsonObject_ReturnsSuccessWithUnknown()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{}");
        var service = CreateService(handler.Object);

        var (success, message) = await service.TestConnectionAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(success);
        Assert.Contains("Unknown", message);
    }

    [Fact]
    public async Task TestConnection_TrailingSlashInUrl_IsHandled()
    {
        var json = """{"appName":"Radarr","version":"5.0.0"}""";
        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.RequestUri.AbsoluteUri == "http://localhost:7878/api/v3/system/status"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(json)
            })
            .Verifiable();
        mockHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());

        var service = CreateService(mockHandler.Object);

        var (success, _) = await service.TestConnectionAsync("http://localhost:7878/", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(success);
        mockHandler.Verify();
    }

    [Fact]
    public async Task TestConnection_SetsXApiKeyHeader()
    {
        var json = """{"appName":"Radarr","version":"5.0.0"}""";
        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.Headers.Contains("X-Api-Key")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(json)
            })
            .Verifiable();
        mockHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());

        var service = CreateService(mockHandler.Object);

        await service.TestConnectionAsync("http://localhost:7878", "my-secret-key", cancellationToken: TestContext.Current.CancellationToken);

        mockHandler.Verify();
    }

    [Fact]
    public async Task TestConnection_CallsCorrectEndpoint()
    {
        var json = """{"appName":"Radarr","version":"5.0.0"}""";
        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.RequestUri.AbsoluteUri == "http://localhost:7878/api/v3/system/status"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(json)
            })
            .Verifiable();
        mockHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());

        var service = CreateService(mockHandler.Object);

        await service.TestConnectionAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        mockHandler.Verify();
    }

    [Fact]
    public async Task TestConnection_CancellationToken_IsRespected()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("Request was canceled"))
            .Verifiable();
        mockHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());

        var service = CreateService(mockHandler.Object);

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            service.TestConnectionAsync("http://localhost:7878", "testapikey", cancellationToken: cts.Token));
    }

    [Fact]
    public async Task GetRadarrMovies_EmptyUrl_ReturnsEmptyList()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "[]");
        var service = CreateService(handler.Object);

        var movies = await service.GetRadarrMoviesAsync(string.Empty, "apikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(movies);
        Assert.Empty(movies);
    }

    [Fact]
    public async Task GetRadarrMovies_EmptyApiKey_ReturnsEmptyList()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "[]");
        var service = CreateService(handler.Object);

        var movies = await service.GetRadarrMoviesAsync("http://localhost:7878", string.Empty, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(movies);
        Assert.Empty(movies);
    }

    [Fact]
    public async Task GetRadarrMovies_ValidResponse_ParsesMovies()
    {
        var json = """
                   [
                       {"title":"The Matrix","year":1999,"imdbId":"tt0133093","tmdbId":603,"hasFile":true,"path":"/movies/The Matrix (1999)"},
                       {"title":"Inception","year":2010,"imdbId":"tt1375666","tmdbId":27205,"hasFile":false,"path":"/movies/Inception (2010)"}
                   ]
                   """;
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object);

        var movies = await service.GetRadarrMoviesAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(movies);
        Assert.Equal(2, movies.Count);
        Assert.Equal("The Matrix", movies[0].Title);
        Assert.Equal(1999, movies[0].Year);
        Assert.True(movies[0].HasFile);
        Assert.Equal("Inception", movies[1].Title);
        Assert.False(movies[1].HasFile);
    }

    [Fact]
    public async Task GetRadarrMovies_ServerError_ReturnsNull()
    {
        var handler = CreateMockHandler(HttpStatusCode.InternalServerError, "Error");
        var service = CreateService(handler.Object);

        var movies = await service.GetRadarrMoviesAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(movies);
    }

    [Fact]
    public async Task GetSonarrSeries_EmptyUrl_ReturnsEmptyList()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "[]");
        var service = CreateService(handler.Object);

        var series = await service.GetSonarrSeriesAsync(string.Empty, "apikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(series);
        Assert.Empty(series);
    }

    [Fact]
    public async Task GetSonarrSeries_ValidResponse_ParsesSeries()
    {
        var json = """
                   [
                       {"title":"Breaking Bad","year":2008,"imdbId":"tt0903747","tvdbId":81189,"path":"/tv/Breaking Bad","statistics":{"episodeFileCount":62,"totalEpisodeCount":62}},
                       {"title":"The Wire","year":2002,"imdbId":"tt0306414","tvdbId":79126,"path":"/tv/The Wire","statistics":{"episodeFileCount":0,"totalEpisodeCount":60}}
                   ]
                   """;
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object);

        var series = await service.GetSonarrSeriesAsync("http://localhost:8989", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(series);
        Assert.Equal(2, series.Count);
        Assert.Equal("Breaking Bad", series[0].Title);
        Assert.Equal(62, series[0].EpisodeFileCount);
        Assert.Equal("The Wire", series[1].Title);
        Assert.Equal(0, series[1].EpisodeFileCount);
    }

    [Fact]
    public async Task GetSonarrSeries_ServerError_ReturnsNull()
    {
        var handler = CreateMockHandler(HttpStatusCode.InternalServerError, "Error");
        var service = CreateService(handler.Object);

        var series = await service.GetSonarrSeriesAsync("http://localhost:8989", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(series);
    }

    [Fact]
    public async Task GetRadarrMovies_Timeout_ReturnsNull_AndLogsWarning_NotError()
    {
        var mock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mock.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException("HttpClient timeout"));

        var service = CreateServiceWithMockLog(mock.Object, out var pluginLogMock);

        var movies = await service.GetRadarrMoviesAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(movies);

        pluginLogMock.Verify(
            p => p.LogWarning(
                "ArrIntegration",
                It.Is<string>(msg => msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);

    }

    [Fact]
    public async Task GetSonarrSeries_Timeout_ReturnsNull_AndLogsWarning_NotError()
    {
        var mock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mock.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException("HttpClient timeout"));

        var service = CreateServiceWithMockLog(mock.Object, out var pluginLogMock);

        var series = await service.GetSonarrSeriesAsync("http://localhost:8989", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(series);

        pluginLogMock.Verify(
            p => p.LogWarning(
                "ArrIntegration",
                It.Is<string>(msg => msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);

    }

    [Fact]
    public void CompareRadarr_MoviesInBoth_AreDetected()
    {
        var movies = new[]
        {
            new ArrMovie { Title = "The Matrix", Year = 1999, HasFile = true, Path = "/movies/The Matrix (1999)" }
        };
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "The Matrix (1999)" };

        var result = ArrIntegrationService.CompareRadarrWithJellyfin(movies, jellyfinFolders);

        Assert.Single(result.InBoth);
        Assert.Contains("The Matrix", result.InBoth);
        Assert.Empty(result.InArrOnly);
        Assert.Empty(result.InJellyfinOnly);
    }

    [Fact]
    public void CompareRadarr_MovieOnlyInArr_WithFile()
    {
        var movies = new[]
        {
            new ArrMovie { Title = "Inception", Year = 2010, HasFile = true, Path = "/movies/Inception (2010)" }
        };
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = ArrIntegrationService.CompareRadarrWithJellyfin(movies, jellyfinFolders);

        Assert.Empty(result.InBoth);
        Assert.Single(result.InArrOnly);
        Assert.Empty(result.InArrOnlyMissing);
    }

    [Fact]
    public void CompareRadarr_MovieOnlyInArr_NoFile()
    {
        var movies = new[]
        {
            new ArrMovie { Title = "Future Movie", Year = 2025, HasFile = false, Path = "/movies/Future Movie (2025)" }
        };
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = ArrIntegrationService.CompareRadarrWithJellyfin(movies, jellyfinFolders);

        Assert.Empty(result.InBoth);
        Assert.Empty(result.InArrOnly);
        Assert.Single(result.InArrOnlyMissing);
    }

    [Fact]
    public void CompareRadarr_MovieOnlyInJellyfin()
    {
        var movies = Array.Empty<ArrMovie>();
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Old Movie (2000)" };

        var result = ArrIntegrationService.CompareRadarrWithJellyfin(movies, jellyfinFolders);

        Assert.Empty(result.InBoth);
        Assert.Single(result.InJellyfinOnly);
        Assert.Contains("Old Movie (2000)", result.InJellyfinOnly);
    }

    [Fact]
    public void CompareSonarr_SeriesInBoth_AreDetected()
    {
        var series = new[]
        {
            new ArrSeries
            {
                Title = "Breaking Bad", Year = 2008, Path = "/tv/Breaking Bad", EpisodeFileCount = 62,
                TotalEpisodeCount = 62
            }
        };
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Breaking Bad" };

        var result = ArrIntegrationService.CompareSonarrWithJellyfin(series, jellyfinFolders);

        Assert.Single(result.InBoth);
        Assert.Contains("Breaking Bad", result.InBoth);
    }

    [Fact]
    public void CompareSonarr_SeriesOnlyInArr_WithEpisodes()
    {
        var series = new[]
        {
            new ArrSeries
            {
                Title = "The Wire", Year = 2002, Path = "/tv/The Wire", EpisodeFileCount = 60, TotalEpisodeCount = 60
            }
        };
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = ArrIntegrationService.CompareSonarrWithJellyfin(series, jellyfinFolders);

        Assert.Single(result.InArrOnly);
        Assert.Empty(result.InBoth);
    }

    [Fact]
    public void CompareSonarr_SeriesOnlyInArr_NoEpisodes()
    {
        var series = new[]
        {
            new ArrSeries
            {
                Title = "Upcoming Show", Year = 2025, Path = "/tv/Upcoming Show", EpisodeFileCount = 0,
                TotalEpisodeCount = 10
            }
        };
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = ArrIntegrationService.CompareSonarrWithJellyfin(series, jellyfinFolders);

        Assert.Single(result.InArrOnlyMissing);
    }

    [Fact]
    public async Task TestConnection_Timeout_LogsWarning()
    {
        var mock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mock.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException("HttpClient timeout"));

        var service = CreateServiceWithMockLog(mock.Object, out var pluginLogMock);

        var (success, message) = await service.TestConnectionAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.Contains("timed out", message, StringComparison.OrdinalIgnoreCase);

        // Must fire exactly once as LogWarning
        pluginLogMock.Verify(
            p => p.LogWarning(
                "ArrIntegration",
                It.Is<string>(msg => msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);
    }

    // (Tested here via ArrIntegrationService which uses request.Headers.Add() directly on per-request HttpRequestMessage - this is safe and does not need the fix.

    [Fact]
    public async Task TestConnectionAsync_ApiKeyWithCrlf_ThrowsArgumentException()
    {
        var handler = new Mock<HttpMessageHandler>();
        var service = CreateService(handler.Object);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.TestConnectionAsync("http://radarr.local", "key\r\nX-Injected: evil", cancellationToken: CancellationToken.None));
        Assert.Contains("CR, LF", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetRadarrMoviesAsync_ApiKeyWithCrLf_ThrowsArgumentException()
    {
        var handler = new Mock<HttpMessageHandler>();
        var service = CreateService(handler.Object);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GetRadarrMoviesAsync("http://radarr.local", "key\r\nX-Injected: evil", cancellationToken: CancellationToken.None));
        Assert.Contains("CR, LF", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetSonarrSeriesAsync_ApiKeyWithCrLf_ThrowsArgumentException()
    {
        var handler = new Mock<HttpMessageHandler>();
        var service = CreateService(handler.Object);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GetSonarrSeriesAsync("http://sonarr.local", "key\nX-Injected: evil", cancellationToken: CancellationToken.None));
        Assert.Contains("CR, LF", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TestConnection_HttpClientNotDisposed_FactoryClientCanBeReused()
    {
        // IHttpClientFactory clients must NOT be disposed by callers - the factory manages handler lifetime.
        var json = "{\"appName\":\"Radarr\",\"version\":\"5.0\"}";
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        using var httpClient = new HttpClient(handler.Object);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegration")).Returns(httpClient);
        var service = new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<ArrIntegrationService>().Object);

        await service.TestConnectionAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);

        // Sending another request actually detects disposal; reading BaseAddress does not.
        using var reusedResponse = await httpClient.GetAsync("http://arr.local/reuse", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, reusedResponse.StatusCode);
    }

    [Fact]
    public async Task GetRadarrMoviesAsync_HttpClientNotDisposed_FactoryClientCanBeReused()
    {
        var json = "[{\"title\":\"Movie\",\"year\":2020,\"imdbId\":\"tt1\",\"tmdbId\":1,\"hasFile\":true,\"path\":\"/movies/Movie\"}]";
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        using var httpClient = new HttpClient(handler.Object);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegration")).Returns(httpClient);
        var service = new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<ArrIntegrationService>().Object, HealthyResources());

        await service.GetRadarrMoviesAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);

        using var reusedResponse = await httpClient.GetAsync("http://arr.local/reuse", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, reusedResponse.StatusCode);
    }

    [Fact]
    public async Task GetSonarrSeriesAsync_HttpClientNotDisposed_FactoryClientCanBeReused()
    {
        var json = "[{\"title\":\"Show\",\"year\":2020,\"imdbId\":\"tt2\",\"tvdbId\":2,\"tmdbId\":3,\"path\":\"/shows/Show\",\"statistics\":{\"episodeFileCount\":5,\"totalEpisodeCount\":10}}]";
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        using var httpClient = new HttpClient(handler.Object);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegration")).Returns(httpClient);
        var service = new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<ArrIntegrationService>().Object, HealthyResources());

        await service.GetSonarrSeriesAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);

        using var reusedResponse = await httpClient.GetAsync("http://arr.local/reuse", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, reusedResponse.StatusCode);
    }

    // ArgumentException from ValidateArrUrl is caught inside each method:
    // TestConnectionAsync returns (false, ...), GetRadarrMoviesAsync/GetSonarrSeriesAsync return null.

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://internal.host/data")]
    [InlineData("ldap://internal.host")]
    [InlineData("javascript:alert(1)")]
    public async Task TestConnection_NonHttpScheme_ReturnsFalse(string url)
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{}");
        var service = CreateService(handler.Object);

        var (success, _) = await service.TestConnectionAsync(url, "apikey", cancellationToken: CancellationToken.None);

        Assert.False(success);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://internal.host/data")]
    public async Task GetRadarrMoviesAsync_NonHttpScheme_ReturnsNull(string url)
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "[]");
        var service = CreateService(handler.Object);

        var result = await service.GetRadarrMoviesAsync(url, "apikey", cancellationToken: CancellationToken.None);

        Assert.Null(result);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://internal.host/data")]
    public async Task GetSonarrSeriesAsync_NonHttpScheme_ReturnsNull(string url)
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "[]");
        var service = CreateService(handler.Object);

        var result = await service.GetSonarrSeriesAsync(url, "apikey", cancellationToken: CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task TestConnection_ResponseExceeds100MB_ReturnsFalse()
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}")
                };
                response.Content.Headers.ContentLength = 101L * 1024 * 1024;
                return response;
            });

        var service = CreateService(handlerMock.Object);

        var (success, message) = await service.TestConnectionAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);
        Assert.False(success);
        Assert.Contains("too large", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetRadarrMoviesAsync_ResponseExceeds100MB_ReturnsNull()
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]")
                };
                response.Content.Headers.ContentLength = 101L * 1024 * 1024;
                return response;
            });

        var service = CreateService(handlerMock.Object);

        var result = await service.GetRadarrMoviesAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetSonarrSeriesAsync_ResponseExceeds100MB_ReturnsNull()
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]")
                };
                response.Content.Headers.ContentLength = 101L * 1024 * 1024;
                return response;
            });

        var service = CreateService(handlerMock.Object);

        var result = await service.GetSonarrSeriesAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);
        Assert.Null(result);
    }

    // A chunked transfer-encoded response has ContentLength == null. The previous guard (`ContentLength > limit`) silently passed null through.

    private static ByteArrayContent MakeChunkedContent(int sizeBytes)
    {
        // Simulate chunked encoding: ContentLength remains null (not set) while the
        // stream yields the requested number of bytes.
        var bytes = new byte[sizeBytes];
        // Fill with valid JSON array so the body itself doesn't cause a parse error
        // before the size guard triggers (only relevant for under-limit tests).
        bytes[0] = (byte)'[';
        bytes[sizeBytes - 1] = (byte)']';
        var content = new ByteArrayContent(bytes);
        content.Headers.Remove("Content-Length"); // ensure no length header
        return content;
    }

    [Fact]
    public async Task TestConnection_ChunkedResponseExceeds100MB_ReturnsFalse()
    {
        const int over100Mb = 100 * 1024 * 1024 + 1;
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = MakeChunkedContent(over100Mb)
            });

        var service = CreateService(handlerMock.Object);

        var (success, message) = await service.TestConnectionAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);
        Assert.False(success);
        Assert.Contains("too large", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetRadarrMoviesAsync_ChunkedResponseExceeds100MB_ReturnsNull()
    {
        const int over100Mb = 100 * 1024 * 1024 + 1;
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = MakeChunkedContent(over100Mb)
            });

        var service = CreateService(handlerMock.Object);

        var result = await service.GetRadarrMoviesAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetSonarrSeriesAsync_ChunkedResponseExceeds100MB_ReturnsNull()
    {
        const int over100Mb = 100 * 1024 * 1024 + 1;
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = MakeChunkedContent(over100Mb)
            });

        var service = CreateService(handlerMock.Object);

        var result = await service.GetSonarrSeriesAsync("http://arr.local", "apikey", cancellationToken: CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public void CompareRadarr_OrdinalIgnoreCaseComparer_IsNotCopied()
    {
        // Jellyfin folder in LOWERCASE, Arr path in MixedCase - only OrdinalIgnoreCase matches. This covers the ReferenceEquals fast-path actually exercises case-insensitive lookup, not just a same-case coincidental match that would pass under any comparer.
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "movie a (2020)" };
        var movies = new[] { new ArrMovie { Title = "Movie A", Year = 2020, HasFile = true, Path = "/m/Movie A (2020)" } };

        var result = ArrIntegrationService.CompareRadarrWithJellyfin(movies, jellyfinFolders);

        Assert.Single(result.InBoth);
    }

    [Fact]
    public void CompareSonarr_OrdinalIgnoreCaseComparer_IsNotCopied()
    {
        // Jellyfin folder in LOWERCASE, Arr path in MixedCase - only OrdinalIgnoreCase matches.
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "show a" };
        var series = new[] { new ArrSeries { Title = "Show A", Year = 2020, EpisodeFileCount = 5, TotalEpisodeCount = 10, Path = "/tv/Show A" } };

        var result = ArrIntegrationService.CompareSonarrWithJellyfin(series, jellyfinFolders);

        Assert.Single(result.InBoth);
    }

    [Fact]
    public void CompareRadarr_NonOrdinalComparer_MakesDefensiveCopy()
    {
        // When the caller uses a different comparer (e.g. Ordinal), a defensive copy with
        // OrdinalIgnoreCase is made, ensuring case-insensitive matching still works.
        var jellyfinFolders = new HashSet<string>(StringComparer.Ordinal) { "movie a (2020)" };
        var movies = new[] { new ArrMovie { Title = "Movie A", Year = 2020, HasFile = true, Path = "/m/Movie A (2020)" } };

        var result = ArrIntegrationService.CompareRadarrWithJellyfin(movies, jellyfinFolders);

        // OrdinalIgnoreCase copy must match "Movie A (2020)" against "movie a (2020)"
        Assert.Single(result.InBoth);
    }

    [Fact]
    public async Task TestConnection_HttpRequestException_DoesNotLeakHostDetails()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused: 192.168.1.100:7878 internal host"));

        var service = CreateService(handler.Object);
        var (success, message) = await service.TestConnectionAsync("http://localhost:7878", "key", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.DoesNotContain("192.168.1.100", message);
        Assert.DoesNotContain("Connection refused", message);
        Assert.False(string.IsNullOrWhiteSpace(message));
    }

    [Fact]
    public async Task TestConnection_HttpRequestException_ReturnsGenericUserMessage()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("ECONNREFUSED 10.0.0.5:7878"));

        var service = CreateService(handler.Object);
        var (success, message) = await service.TestConnectionAsync("http://localhost:7878", "key", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.Contains("Check", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TestConnection_SkipValidation_UsesInsecureClient()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{\"appName\":\"Radarr\",\"version\":\"5.0\"}");
        using var httpClient = new HttpClient(handler.Object);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegrationInsecure")).Returns(httpClient);
        var service = new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<ArrIntegrationService>().Object);

        var (success, _) = await service.TestConnectionAsync("https://arr.local", "apikey", true, CancellationToken.None);

        Assert.True(success);
        factoryMock.Verify(f => f.CreateClient("ArrIntegrationInsecure"), Times.Once);
        factoryMock.Verify(f => f.CreateClient("ArrIntegration"), Times.Never);
    }

    [Fact]
    public async Task TestConnection_DefaultValidation_UsesStrictClient()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "{\"appName\":\"Radarr\",\"version\":\"5.0\"}");
        using var httpClient = new HttpClient(handler.Object);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegration")).Returns(httpClient);
        var service = new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<ArrIntegrationService>().Object);

        var (success, _) = await service.TestConnectionAsync("https://arr.local", "apikey", cancellationToken: CancellationToken.None);

        Assert.True(success);
        factoryMock.Verify(f => f.CreateClient("ArrIntegration"), Times.Once);
        factoryMock.Verify(f => f.CreateClient("ArrIntegrationInsecure"), Times.Never);
    }

    [Fact]
    public async Task TestConnection_CertificateError_ReturnsCertHint()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException(
                "The SSL connection could not be established.",
                new AuthenticationException("PartialChain")));

        var service = CreateService(handler.Object);
        var (success, message) = await service.TestConnectionAsync("https://arr.local", "key", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.Contains("Skip certificate validation", message);
    }

    [Fact]
    public async Task TestConnection_CertificateError_WhenSkipped_DoesNotSuggestEnabling()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException(
                "The SSL connection could not be established.",
                new AuthenticationException("PartialChain")));

        var service = CreateService(handler.Object, "ArrIntegrationInsecure");
        var (success, message) = await service.TestConnectionAsync("https://arr.local", "key", true, CancellationToken.None);

        Assert.False(success);
        Assert.DoesNotContain("enable 'Skip certificate validation'", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRadarrMovies_MixedSkipFlags_RoutesEachInstanceToItsOwnClient()
    {
        // Two instances behind one service: a validated one and a self-signed one.
        // Each request must travel on its own named client with no cross-talk.
        var strictUris = new List<Uri?>();
        var insecureUris = new List<Uri?>();
        using var strictClient = new HttpClient(CreateCapturingHandler(
            """[{"title":"Strict Movie","year":2001,"tmdbId":1,"hasFile":true,"path":"/movies/Strict"}]""",
            strictUris).Object);
        using var insecureClient = new HttpClient(CreateCapturingHandler(
            """[{"title":"Insecure Movie","year":2002,"tmdbId":2,"hasFile":false,"path":"/movies/Insecure"}]""",
            insecureUris).Object);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegration")).Returns(strictClient);
        factoryMock.Setup(f => f.CreateClient("ArrIntegrationInsecure")).Returns(insecureClient);
        var logger = TestMockFactory.CreateLogger<ArrIntegrationService>();
        var service = new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), logger.Object, HealthyResources());

        var strictMovies = await service.GetRadarrMoviesAsync("https://strict.local:7878", "key1", false, CancellationToken.None);
        var insecureMovies = await service.GetRadarrMoviesAsync("https://selfsigned.local:7878", "key2", true, CancellationToken.None);

        Assert.NotNull(strictMovies);
        Assert.NotNull(insecureMovies);
        Assert.Equal("Strict Movie", strictMovies[0].Title);
        Assert.Equal("Insecure Movie", insecureMovies[0].Title);
        factoryMock.Verify(f => f.CreateClient("ArrIntegration"), Times.Once);
        factoryMock.Verify(f => f.CreateClient("ArrIntegrationInsecure"), Times.Once);
        Assert.Equal("strict.local", Assert.Single(strictUris)?.Host);
        Assert.Equal("selfsigned.local", Assert.Single(insecureUris)?.Host);
    }

    [Fact]
    public async Task TestConnection_NonCertError_KeepsGenericMessage()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        var service = CreateService(handler.Object);
        var (success, message) = await service.TestConnectionAsync("https://arr.local", "key", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.DoesNotContain("certificate", message, StringComparison.OrdinalIgnoreCase);
    }

    // TaskCanceledException derives from OperationCanceledException, so with an already-canceled token the `when (cancellationToken.IsCancellationRequested)` filter rethrows instead of returning null (which is reserved for HttpClient.Timeout).

    [Fact]
    public async Task GetRadarrMovies_UserCancellation_RethrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("Request was canceled"));
        mockHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());

        var service = CreateService(mockHandler.Object);

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            service.GetRadarrMoviesAsync("http://localhost:7878", "testapikey", cancellationToken: cts.Token));
    }

    [Fact]
    public async Task GetSonarrSeries_UserCancellation_RethrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("Request was canceled"));
        mockHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());

        var service = CreateService(mockHandler.Object);

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            service.GetSonarrSeriesAsync("http://localhost:8989", "testapikey", cancellationToken: cts.Token));
    }

    // A folder present only in the Jellyfin set (no matching Sonarr series) must land under
    // InJellyfinOnly - the Sonarr counterpart to CompareRadarr_MovieOnlyInJellyfin.
    [Fact]
    public void CompareSonarr_SeriesOnlyInJellyfin()
    {
        var series = Array.Empty<ArrSeries>();
        var jellyfinFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Old Show (2000)" };

        var result = ArrIntegrationService.CompareSonarrWithJellyfin(series, jellyfinFolders);

        Assert.Empty(result.InBoth);
        Assert.Empty(result.InArrOnly);
        Assert.Single(result.InJellyfinOnly);
        Assert.Contains("Old Show (2000)", result.InJellyfinOnly);
    }

    [Fact]
    public async Task GetRootFolders_EmptyUrl_ReturnsEmptyList()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "[]");
        var service = CreateService(handler.Object);

        var folders = await service.GetRootFoldersAsync(string.Empty, "apikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(folders);
        Assert.Empty(folders);
    }

    [Fact]
    public async Task GetRootFolders_EmptyApiKey_ReturnsEmptyList()
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "[]");
        var service = CreateService(handler.Object);

        var folders = await service.GetRootFoldersAsync("http://localhost:7878", string.Empty, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(folders);
        Assert.Empty(folders);
    }

    [Fact]
    public async Task GetRootFolders_ValidResponse_ParsesPaths()
    {
        var json = """
                   [
                       {"path":"/movies-4k","accessible":true},
                       {"path":"/movies-1080p","accessible":true}
                   ]
                   """;
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object);

        var folders = await service.GetRootFoldersAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(folders);
        Assert.Equal(2, folders.Count);
        Assert.Contains("/movies-4k", folders);
        Assert.Contains("/movies-1080p", folders);
    }

    [Fact]
    public async Task GetRootFolders_SkipsBlankPaths()
    {
        var json = """[{"path":"/movies"},{"path":""},{"path":null}]""";
        var handler = CreateMockHandler(HttpStatusCode.OK, json);
        var service = CreateService(handler.Object);

        var folders = await service.GetRootFoldersAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(folders);
        Assert.Single(folders);
        Assert.Contains("/movies", folders);
    }

    [Fact]
    public async Task GetRootFolders_CallsCorrectEndpoint()
    {
        using var response = new HttpResponseMessage
        {
            StatusCode = HttpStatusCode.OK,
            Content = new StringContent("[]")
        };
        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.RequestUri.AbsoluteUri == "http://localhost:7878/api/v3/rootfolder"),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response)
            .Verifiable();
        mockHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());

        var service = CreateService(mockHandler.Object);

        await service.GetRootFoldersAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        mockHandler.Verify();
    }

    [Fact]
    public async Task GetRootFolders_ServerError_ReturnsNull()
    {
        var handler = CreateMockHandler(HttpStatusCode.InternalServerError, "Error");
        var service = CreateService(handler.Object);

        var folders = await service.GetRootFoldersAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(folders);
    }

    [Fact]
    public async Task GetRootFolders_ResponseExceeds100MB_ReturnsNull()
    {
        // An oversized rootfolder listing trips the shared size guard (ResponseTooLargeException):
        // warn-and-null like the other fetchers instead of attempting to parse gigabytes of JSON.
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]")
                };
                response.Content.Headers.ContentLength = 101L * 1024 * 1024;
                return response;
            });

        var service = CreateService(handlerMock.Object);

        var folders = await service.GetRootFoldersAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(folders);
    }

    [Fact]
    public void CompareRadarr_MovieWithBlankPath_IsSkipped()
    {
        // Entries without a usable path (unmapped Radarr placeholder) carry no folder
        // name and must be skipped rather than polluting any bucket.
        var movies = new[]
        {
            new ArrMovie { Title = "Ghost Entry", Year = 2020, HasFile = true, Path = string.Empty },
            new ArrMovie { Title = "The Matrix", Year = 1999, HasFile = true, Path = "/movies/The Matrix (1999)" }
        };

        var result = ArrIntegrationService.CompareRadarrWithJellyfin(movies, new HashSet<string>());

        Assert.DoesNotContain("Ghost Entry", result.InBoth.Concat(result.InArrOnly).Concat(result.InArrOnlyMissing));
        Assert.Contains("The Matrix", result.InArrOnly[0], StringComparison.Ordinal);
    }

    [Fact]
    public void CompareSonarr_SeriesWithBlankPath_IsSkipped()
    {
        // Same skip contract on the Sonarr side: no path, no folder name, no bucket entry.
        var series = new[]
        {
            new ArrSeries { Title = "Ghost Show", Path = string.Empty },
            new ArrSeries { Title = "Breaking Bad", Year = 2008, Path = "/tv/Breaking Bad", EpisodeFileCount = 62, TotalEpisodeCount = 62 }
        };

        var result = ArrIntegrationService.CompareSonarrWithJellyfin(series, new HashSet<string>());

        Assert.DoesNotContain("Ghost Show", result.InBoth.Concat(result.InArrOnly).Concat(result.InArrOnlyMissing));
        Assert.Contains("Breaking Bad", result.InArrOnly[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRootFolders_Timeout_ReturnsNull_AndLogsWarning()
    {
        var mock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mock.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException("HttpClient timeout"));

        var service = CreateServiceWithMockLog(mock.Object, out var pluginLogMock);

        var folders = await service.GetRootFoldersAsync("http://localhost:7878", "testapikey", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(folders);
        pluginLogMock.Verify(
            p => p.LogWarning(
                "ArrIntegration",
                It.Is<string>(msg => msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);
    }

    [Fact]
    public async Task GetRootFolders_UserCancellation_RethrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var mockHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("Request was canceled"));
        mockHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());

        var service = CreateService(mockHandler.Object);

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            service.GetRootFoldersAsync("http://localhost:7878", "testapikey", cancellationToken: cts.Token));
    }

    [Fact]
    public async Task GetRootFolders_ApiKeyWithCrLf_ThrowsArgumentException()
    {
        var handler = new Mock<HttpMessageHandler>();
        var service = CreateService(handler.Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GetRootFoldersAsync("http://radarr.local", "key\r\nX-Injected: evil", cancellationToken: CancellationToken.None));
        Assert.Contains("CR, LF", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://internal.host/data")]
    public async Task GetRootFolders_NonHttpScheme_ReturnsNull(string url)
    {
        var handler = CreateMockHandler(HttpStatusCode.OK, "[]");
        var service = CreateService(handler.Object);

        var result = await service.GetRootFoldersAsync(url, "apikey", cancellationToken: CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public void MatchLibraries_FullPathMatch_ReturnsLibrary()
    {
        var roots = new[] { "/data/movies-4k" };
        var libraries = new[]
        {
            ("Movies 4K", (string?)"movies", (IReadOnlyList<string>)["/data/movies-4k"]),
            ("Movies 1080p", (string?)"movies", (IReadOnlyList<string>)["/data/movies-1080p"])
        };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Single(matched);
        Assert.Contains("Movies 4K", matched);
    }

    [Fact]
    public void MatchLibraries_TrailingSlashDiffers_StillMatches()
    {
        var roots = new[] { "/data/movies-4k/" };
        var libraries = new[] { ("Movies 4K", (string?)"movies", (IReadOnlyList<string>)["/data/movies-4k"]) };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Single(matched);
    }

    [Fact]
    public void MatchLibraries_DifferentMountPrefix_MatchesByBasename()
    {
        // Arr sees /media, Jellyfin sees /mnt/pool for the same physical folder; the last segment matches.
        var roots = new[] { "/media/movies-4k" };
        var libraries = new[]
        {
            ("Movies 4K", (string?)"movies", (IReadOnlyList<string>)["/mnt/pool/movies-4k"]),
            ("Movies 1080p", (string?)"movies", (IReadOnlyList<string>)["/mnt/pool/movies-1080p"])
        };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Single(matched);
        Assert.Contains("Movies 4K", matched);
    }

    [Fact]
    public void MatchLibraries_ExactMatch_TakesPrecedenceOverBasename()
    {
        // The root matches one library's location exactly, so the basename must not also pull in an
        // unrelated same-named library on a different mount.
        var roots = new[] { "/mnt/hdd/movies" };
        var libraries = new[]
        {
            ("HDD Movies", (string?)"movies", (IReadOnlyList<string>)["/mnt/hdd/movies"]),
            ("SSD Movies", (string?)"movies", (IReadOnlyList<string>)["/mnt/ssd/movies"])
        };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Single(matched);
        Assert.Contains("HDD Movies", matched);
    }

    [Fact]
    public void MatchLibraries_NoOverlap_ReturnsEmpty()
    {
        var roots = new[] { "/data/anime" };
        var libraries = new[] { ("Movies", (string?)"movies", (IReadOnlyList<string>)["/data/movies"]) };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Empty(matched);
    }

    [Fact]
    public void MatchLibraries_MultipleRootsAndLibraries_MatchesEach()
    {
        var roots = new[] { "/data/movies-4k", "/data/movies-remux" };
        var libraries = new[]
        {
            ("4K", (string?)"movies", (IReadOnlyList<string>)["/data/movies-4k"]),
            ("Remux", (string?)"movies", (IReadOnlyList<string>)["/data/movies-remux"]),
            ("1080p", (string?)"movies", (IReadOnlyList<string>)["/data/movies-1080p"])
        };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Equal(2, matched.Count);
        Assert.Contains("4K", matched);
        Assert.Contains("Remux", matched);
    }

    [Fact]
    public void MatchLibraries_LibraryWithMultipleLocations_MatchesOnAny()
    {
        var roots = new[] { "/data/movies-b" };
        var libraries = new[] { ("Combined", (string?)"movies", (IReadOnlyList<string>)["/data/movies-a", "/data/movies-b"]) };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Single(matched);
    }

    [Fact]
    public void MatchLibraries_NullLocations_AreSkipped()
    {
        var roots = new[] { "/data/movies" };
        var libraries = new[]
        {
            ("NoLocations", (string?)"movies", (IReadOnlyList<string>)null!),
            ("Movies", (string?)"movies", (IReadOnlyList<string>)["/data/movies"])
        };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Single(matched);
        Assert.Contains("Movies", matched);
    }

    [Fact]
    public void MatchLibraries_BlankRootsAndLocations_AreIgnored()
    {
        var roots = new[] { string.Empty, "  " };
        var libraries = new[] { ("Movies", (string?)"movies", (IReadOnlyList<string>)[string.Empty, "/data/movies"]) };

        var matched = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");

        Assert.Empty(matched);
    }

    [Fact]
    public void MatchLibraries_WrongCollectionType_IsNotMatched()
    {
        // A TV library whose path collides with a Radarr root folder must never match for "movies".
        var roots = new[] { "/data/anime" };
        var libraries = new[]
        {
            ("Anime Series", (string?)"tvshows", (IReadOnlyList<string>)["/data/anime"]),
            ("Movies", (string?)"movies", (IReadOnlyList<string>)["/data/movies"])
        };

        var matchedForMovies = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "movies");
        Assert.Empty(matchedForMovies);

        var matchedForTv = ArrIntegrationService.MatchLibrariesToRootFolders(roots, libraries, "tvshows");
        Assert.Single(matchedForTv);
        Assert.Contains("Anime Series", matchedForTv);
    }

    [Fact]
    [Trait("Category", "Security")]
    public async Task TestConnection_DefaultUsesStrictClient()
    {
        var handler = TestMockFactory.CreateHttpMessageHandler(HttpStatusCode.OK, """{"appName":"Radarr","version":"1.0"}""");
        using var httpClient = new HttpClient(handler.Object) { BaseAddress = new Uri("http://localhost/") };
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegration")).Returns(httpClient);
        factoryMock.Setup(f => f.CreateClient("ArrIntegrationInsecure")).Returns(httpClient);
        var service = new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<ArrIntegrationService>().Object);

        await service.TestConnectionAsync("http://localhost:7878", "key", cancellationToken: TestContext.Current.CancellationToken);

        factoryMock.Verify(f => f.CreateClient("ArrIntegration"), Times.AtLeastOnce);
        factoryMock.Verify(f => f.CreateClient("ArrIntegrationInsecure"), Times.Never);
    }

    [Fact]
    [Trait("Category", "Security")]
    public async Task TestConnection_ExplicitOptInUsesInsecureClient()
    {
        var handler = TestMockFactory.CreateHttpMessageHandler(HttpStatusCode.OK, """{"appName":"Radarr","version":"1.0"}""");
        using var httpClient = new HttpClient(handler.Object) { BaseAddress = new Uri("http://localhost/") };
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ArrIntegration")).Returns(httpClient);
        factoryMock.Setup(f => f.CreateClient("ArrIntegrationInsecure")).Returns(httpClient);
        var service = new ArrIntegrationService(factoryMock.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<ArrIntegrationService>().Object);

        await service.TestConnectionAsync("http://localhost:7878", "key", skipCertificateValidation: true, cancellationToken: TestContext.Current.CancellationToken);

        factoryMock.Verify(f => f.CreateClient("ArrIntegrationInsecure"), Times.AtLeastOnce);
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void CompareRadarr_10000Entries_CompletesWithin1Second()
    {
        var movies = new List<ArrMovie>();
        var jellyfinNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 10_000; i++)
        {
            var folder = $"Movie {i} (2020)";
            movies.Add(new ArrMovie { Title = $"Movie {i}", Year = 2020, HasFile = true, Path = "/data/" + folder });
            if (i % 2 == 0)
            {
                jellyfinNames.Add(folder);
            }
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = ArrIntegrationService.CompareRadarrWithJellyfin(movies, jellyfinNames);
        sw.Stop();

        Assert.Equal(5000, result.InBoth.Count);
        AssertPerfLimit(sw, 1000);
    }

    private static void AssertPerfLimit(System.Diagnostics.Stopwatch sw, long maxMilliseconds)
    {
        if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
        {
            Assert.True(sw.ElapsedMilliseconds < maxMilliseconds, $"Took {sw.ElapsedMilliseconds}ms, expected < {maxMilliseconds}ms");
        }
    }

    [Fact]
    public async Task TestConnection_ServerRedirects_ReturnsActionableMessageWithTarget()
    {
        // A 3xx is never auto-followed (SSRF/MITM hardening); the test must explain the redirect and point
        // at the resolved target instead of surfacing a generic "connection failed".
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                resp.Headers.Location = new Uri("https://radarr.truenas1.local/api/v3/system/status");
                return resp;
            });
        var service = CreateService(handler.Object);

        var (success, message) = await service.TestConnectionAsync("https://radarr.truenas1.local", "apikey", cancellationToken: CancellationToken.None);

        Assert.False(success);
        Assert.Contains("redirect", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("radarr.truenas1.local", message, StringComparison.OrdinalIgnoreCase);
    }
}
