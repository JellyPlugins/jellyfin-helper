using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>
///     Tests for SubmitMyRequest and DismissItem with the access gate ENABLED. Covers the validation and permission logic that the disabled-gate suite cannot reach.
/// </summary>
[Collection("ConfigOverride")]
public sealed class UserDiscoveryControllerSubmitTests : IDisposable
{
    private readonly Mock<ISeerrDiscoveryService> _discoveryMock;
    private readonly Mock<IDiscoveryFeedbackStore> _feedbackStoreMock;
    private readonly DiscoveryCacheService _cache;
    private readonly Mock<ILogger<UserDiscoveryController>> _loggerMock;
    private readonly Mock<IPluginConfigurationService> _configServiceMock;
    private readonly MemoryCache _memoryCache;

    public UserDiscoveryControllerSubmitTests()
    {
        ControllerTestFactory.InitializePluginInstance();
        ControllerTestFactory.ResetPluginConfiguration();
        Plugin.Instance!.Configuration.DiscoveryUserAccessEnabled = true;

        _cache = new DiscoveryCacheService(
            new Mock<IPluginLogService>().Object,
            new Mock<ILogger<DiscoveryCacheService>>().Object);
        _discoveryMock = new Mock<ISeerrDiscoveryService>();
        _discoveryMock.Setup(d => d.VerifyRequestForUserAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Allowed: true, Verified: true));
        _feedbackStoreMock = new Mock<IDiscoveryFeedbackStore>();
        _loggerMock = new Mock<ILogger<UserDiscoveryController>>();
        _configServiceMock = new Mock<IPluginConfigurationService>();
        _configServiceMock.Setup(s => s.GetConfiguration()).Returns(new PluginConfiguration { DiscoveryUserAccessEnabled = true });
        _memoryCache = new MemoryCache(new MemoryCacheOptions());
    }

    public void Dispose()
    {
        ControllerTestFactory.ResetPluginConfiguration();
        _cache.Dispose();
        _memoryCache.Dispose();
    }

    private UserDiscoveryController CreateController(Guid? userId = null, IDiscoveryFeedbackStore? feedbackStore = null, ISeerrDiscoveryService? discovery = null)
    {
        var c = new UserDiscoveryController(_cache, discovery ?? _discoveryMock.Object, feedbackStore ?? _feedbackStoreMock.Object, _configServiceMock.Object, _memoryCache, Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.ITraktDiscoveryService>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.IOfficialTraktPluginReader>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklDiscoveryService>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklHistorySyncService>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External.IOfficialSimklPluginReader>(), Moq.Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklHistoryStore>(), _loggerMock.Object);
        var claims = new List<Claim>();
        if (userId.HasValue)
        {
            claims.Add(new Claim("Jellyfin-UserId", userId.Value.ToString()));
        }

        c.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))
            }
        };
        return c;
    }

    // Validates a DiscoveryRequestDto using Data Annotations + IValidatableObject, mirroring what
    // [ApiController] does in the MVC pipeline before the action body is entered.
    private static List<ValidationResult> ValidateDto(object dto)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(dto, new ValidationContext(dto), results, validateAllProperties: true);
        return results;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACardRequestMustRetainItsOriginalEvidenceBeforeAnyUpstreamSubmission(bool unavailable)
    {
        var user = Guid.NewGuid();
        Plugin.Instance!.Configuration.SeerrUrl = "https://seerr.example.test";
        Plugin.Instance.Configuration.SeerrApiKey = "test-key";
        _configServiceMock.Setup(configuration => configuration.GetConfiguration()).Returns(new PluginConfiguration { DiscoveryUserAccessEnabled = true, RecommendationsTaskMode = TaskMode.Activate });
        _discoveryMock.SetupGet(service => service.MaxVisiblePerUser).Returns(10);
        _discoveryMock.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) => result);
        _discoveryMock.Setup(service => service.GetUserRequestPermissionsAsync(user, "movie", "radarr", It.IsAny<CancellationToken>())).ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock.Setup(service => service.ResolveSeerrUserIdAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(42);
        _discoveryMock.Setup(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new SeerrRequestResult(true, "accepted"));
        var directory = Path.Join(Path.GetTempPath(), "jfh-prepared-controller-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                WriteRecovery = (path, contents) =>
                {
                    if (unavailable) throw new IOException("PRIVATE_CONTROLLER_SENTINEL", new UnauthorizedAccessException("PRIVATE_CONTROLLER_SENTINEL"));
                    Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
                }
            };

            Assert.True(await _cache.SaveAsync([new DiscoveryResult { UserId = user, GeneratedAt = DateTime.UtcNow.AddMinutes(-1), Recommendations = [new() { TmdbId = 700, MediaType = "movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .2 } }] }], TestContext.Current.CancellationToken));
            var controller = CreateController(user, store);
            var loaded = await controller.GetMyDiscoveryResults(TestContext.Current.CancellationToken);
            var delivery = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(loaded.Result).Value);
            var request = await controller.SubmitMyRequest(new DiscoveryRequestDto { TmdbId = 700, MediaType = "movie", DeliveryId = delivery.DeliveryId }, TestContext.Current.CancellationToken);
            var result = Assert.IsType<ObjectResult>(request.Result);
            Assert.Equal(unavailable ? 503 : 201, result.StatusCode);
            _discoveryMock.Verify(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>()), unavailable ? Times.Never() : Times.Once());
            if (!unavailable) Assert.Equal(.2, Assert.Single(store.LoadForUser(user)!.Entries).ScoringFeatures!.GenreSimilarity);
            if (unavailable) AssertPrivateControllerWarnings();
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeCardSubmissionPersistsTheOriginalAtTheActualPostBoundaryOrRetiresTheProvenUnsentAttempt(bool failMark)
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "opencode", "native-card-controller-" + Guid.NewGuid().ToString("N"));
        string? originalPath = null;
        using var handler = new ScriptedHttpHandler();
        using var ensemble = new EnsembleScoringStrategy();
        using var registry = new PerUserEnsembleRegistry(ensemble, null, null, new EnsembleBlendBounds(EnsembleScoringStrategy.DefaultAlphaMin, EnsembleScoringStrategy.DefaultAlphaMax, EnsembleScoringStrategy.DefaultGenrePenaltyFloor), Mock.Of<IPluginLogService>());
        var history = new Mock<IWatchHistoryService>();
        history.Setup(service => service.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        var http = new Mock<IHttpClientFactory>();
        http.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var posts = 0;
        handler.ResponseOverride = (request, _) =>
        {
            Assert.Equal("seerr.example.test", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/api/v1/request", path);
                using var original = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Assert.IsType<string>(originalPath)));
                Assert.True(original.RootElement.GetProperty("ticket").GetProperty("submissionUncertain").GetBoolean());
                posts++;
                return Task.FromResult(handler.CreateResponse(HttpStatusCode.Created, "{}"));
            }

            var body = path switch
            {
                "/api/v1/user" => $$"""{"pageInfo":{"pages":1,"results":1},"results":[{"id":42,"permissions":32,"jellyfinUserId":"{{user:N}}"}]}""",
                "/api/v1/service/radarr" => "[]",
                "/api/v1/movie/700" => """{"id":700,"mediaInfo":null}""",
                _ => throw new InvalidOperationException("Unexpected native request route: " + path)
            };
            return Task.FromResult(handler.CreateResponse(HttpStatusCode.OK, body));
        };
        try
        {
            using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                WriteRecovery = (path, contents) =>
                {
                    using var document = System.Text.Json.JsonDocument.Parse(contents);
                    if (failMark && document.RootElement.GetProperty("ticket").GetProperty("submissionUncertain").GetBoolean()) throw new IOException("submission mark unavailable");
                    Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
                    originalPath = path;
                }
            };

            var delivered = await PrepareConcreteCardRequestAsync(user, store);
            var native = new SeerrDiscoveryService(
                new(http.Object, history.Object, Mock.Of<IArrIntegrationService>(), TestMockFactory.CreateLibraryManager().Object),
                new(registry, _cache, store),
                new(Mock.Of<IPluginLogService>(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()));
            var response = await CreateController(user, store, native).SubmitMyRequest(delivered.Request, TestContext.Current.CancellationToken);
            Assert.Equal(failMark ? 503 : 201, Assert.IsType<ObjectResult>(response.Result).StatusCode);
            Assert.Equal(failMark ? 0 : 1, posts);
            Assert.Empty(store.GetPreparedRequestItems(user, SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration)));
            if (failMark)
            {
                Assert.Empty(store.LoadAll());
                Assert.False(File.Exists(Assert.IsType<string>(originalPath)));
            }
            else
            {
                Assert.Equal(.2, Assert.Single(Assert.Single(store.LoadAll()).Entries).ScoringFeatures!.GenreSimilarity);
            }

            _discoveryMock.Verify(service => service.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("status", "restrict", "movie")]
    [InlineData("status", "disable", "movie")]
    [InlineData("status", "access", "movie")]
    [InlineData("status", "actor", "movie")]
    [InlineData("status", "authentication", "movie")]
    [InlineData("status", "unavailable", "movie")]
    [InlineData("status", "unchanged", "movie")]
    [InlineData("status", "restrict", "tv")]
    [InlineData("status", "disable", "tv")]
    [InlineData("status", "cert-tighten", "movie")]
    [InlineData("status", "cert-tighten", "tv")]
    [InlineData("status", "cert-unchanged", "movie")]
    [InlineData("status", "cert-unchanged", "tv")]
    [InlineData("status", "cert-loosen", "movie")]
    [InlineData("status", "cert-loosen", "tv")]
    [InlineData("status", "country", "movie")]
    [InlineData("status", "country", "tv")]
    [InlineData("coordinator", "restrict", "movie")]
    [InlineData("coordinator", "disable", "movie")]
    [InlineData("coordinator", "access", "movie")]
    [InlineData("coordinator", "actor", "movie")]
    [InlineData("coordinator", "authentication", "movie")]
    [InlineData("coordinator", "unchanged", "movie")]
    [InlineData("existing", "disable", "movie")]
    [InlineData("existing", "access", "movie")]
    [InlineData("existing", "unchanged", "movie")]
    [InlineData("receipt", "disable", "movie")]
    [InlineData("receipt", "access", "movie")]
    [InlineData("receipt", "actor", "movie")]
    [InlineData("receipt", "unchanged", "movie")]
    public async Task NativeSubmissionRechecksLocalOwnerAdmissionAfterExistingAwaits(string boundary, string change, string mediaType)
    {
        ArgumentNullException.ThrowIfNull(change);
        using var fixture = new SubmissionAdmissionFixture(boundary, change, mediaType);
        using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), fixture.Directory);
        var delivered = await PrepareConcreteCardRequestAsync(fixture.User, store);
        var native = CreateAdmissionService(fixture, store);
        var controller = CreateController(fixture.User, store, native);
        var dto = mediaType == "movie" ? delivered.Request : new DiscoveryRequestDto { TmdbId = 700, MediaType = mediaType };
        Task<SeerrRequestResult>? blocker = null;
        Task<ActionResult<RequestResult>>? pending = null;
        try
        {
            blocker = boundary is "coordinator" or "receipt" ? native.SubmitRequestAsync(700, mediaType, null, null, null, null, TestContext.Current.CancellationToken) : null;
            if (blocker is not null) await WaitForSubmissionBoundaryAsync(fixture.Entered.Task, blocker);
            pending = controller.SubmitMyRequest(dto, TestContext.Current.CancellationToken);
            await WaitForSubmissionBoundaryAsync(fixture.Entered.Task, pending);
            Assert.False(pending.IsCompleted);
            Assert.Equal(fixture.Certified ? 2 : 1, fixture.Gets);
            ApplyAdmissionChange(fixture, controller, change);
            fixture.Release.TrySetResult();
            if (blocker is not null) Assert.Equal(boundary == "receipt", (await blocker).Success);
            AssertAdmissionOutcome(fixture, store, Assert.IsType<ObjectResult>((await pending).Result), change);
        }
        finally
        {
            fixture.Release.TrySetResult();
            var work = new List<Task>();
            if (blocker is not null) work.Add(blocker);
            if (pending is not null) work.Add(pending);
            await Task.WhenAll(work);
        }
    }

    private static async Task WaitForSubmissionBoundaryAsync<T>(Task boundary, Task<T> pending)
    {
        var completed = await Task.WhenAny(boundary, pending).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        if (completed == pending || pending.IsCompleted)
        {
            var result = await pending;
            Assert.Fail("Submission completed before the scripted boundary: " + System.Text.Json.JsonSerializer.Serialize(result));
        }

        await boundary;
    }

    [Fact]
    public async Task SubmissionBoundaryWaitReportsAnActualEarlyResultRatherThanWaitingForAnUnreachableGate()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = await Record.ExceptionAsync(() => WaitForSubmissionBoundaryAsync(gate.Task, Task.FromResult(new SeerrRequestResult(false, "actual early rejection"))));
        Assert.NotNull(error);
        Assert.Contains("actual early rejection", error.Message, StringComparison.Ordinal);
        Assert.False(gate.Task.IsCompleted);
    }

    [Fact]
    public async Task SubmissionBoundaryWaitPropagatesTheActualEarlyException()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("actual early dependency failure");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WaitForSubmissionBoundaryAsync(gate.Task, Task.FromException<SeerrRequestResult>(failure)));
        Assert.Same(failure, error);
        Assert.False(gate.Task.IsCompleted);
    }

    private SeerrDiscoveryService CreateAdmissionService(SubmissionAdmissionFixture fixture, DiscoveryFeedbackStore store)
        => new(
            new(fixture.Http.Object, fixture.History.Object, Mock.Of<IArrIntegrationService>(), TestMockFactory.CreateLibraryManager().Object),
            new(fixture.Registry, _cache, store),
            new(Mock.Of<IPluginLogService>(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()),
            new(Localization: fixture.Localization.Object, ServerConfiguration: fixture.Server.Object));

    private void ApplyAdmissionChange(SubmissionAdmissionFixture fixture, UserDiscoveryController controller, string change)
    {
        switch (change)
        {
            case "restrict":
            case "cert-tighten": fixture.Maximum = 6; break;
            case "cert-loosen": fixture.Maximum = null; break;
            case "country": fixture.ServerConfiguration.MetadataCountryCode = "US"; break;
            case "disable":
            case "unavailable": fixture.Available = false; break;
            case "access": _configServiceMock.Setup(service => service.GetConfiguration()).Returns(new PluginConfiguration { DiscoveryUserAccessEnabled = false }); break;
            case "actor": controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", Guid.NewGuid().ToString())], "Test")); break;
            case "authentication": controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", fixture.User.ToString())])); break;
        }
    }

    private static void AssertAdmissionOutcome(SubmissionAdmissionFixture fixture, DiscoveryFeedbackStore store, ObjectResult response, string change)
    {
        var allowed = change is "unchanged" or "cert-unchanged" or "cert-loosen";
        var successStatus = fixture.Boundary is "receipt" or "existing" ? 200 : 201;
        var failureStatus = change is "restrict" or "country" ? 503 : 403;
        Assert.Equal(allowed ? successStatus : failureStatus, response.StatusCode);
        Assert.Equal(fixture.Boundary == "receipt" || (allowed && fixture.Boundary != "existing") ? 1 : 0, fixture.Posts);
        var ordinaryGets = (fixture.Boundary is "coordinator" or "receipt") && allowed ? 2 : 1;
        var expectedGets = fixture.Certified ? 2 : ordinaryGets;
        Assert.Equal(expectedGets, fixture.Gets);
        Assert.Empty(store.GetPreparedRequestItems(fixture.User, SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration)));
        if (!allowed) Assert.Empty(store.LoadAll());
    }

    private sealed class SubmissionAdmissionFixture : IDisposable
    {
        private readonly EnsembleScoringStrategy _ensemble = new();
        private readonly ScriptedHttpHandler _handler = new();
        private readonly CancellationTokenSource _gateDeadline = new(TimeSpan.FromSeconds(30));

        internal SubmissionAdmissionFixture(string boundary, string change, string mediaType)
        {
            Boundary = boundary;
            MediaType = mediaType;
            Certified = change.StartsWith("cert-", StringComparison.Ordinal) || change == "country";
            Maximum = Certified ? 18 : null;
            Registry = new PerUserEnsembleRegistry(_ensemble, null, null, new EnsembleBlendBounds(EnsembleScoringStrategy.DefaultAlphaMin, EnsembleScoringStrategy.DefaultAlphaMax, EnsembleScoringStrategy.DefaultGenrePenaltyFloor), Mock.Of<IPluginLogService>());
            Server.SetupGet(service => service.Configuration).Returns(ServerConfiguration);
            Localization.Setup(service => service.GetRatingScore("18", "DE")).Returns(new MediaBrowser.Model.Entities.ParentalRatingScore(18, null));
            History.Setup(service => service.GetUserParentalPolicy(User)).Returns(() => (Available, Maximum));
            Http.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
            _handler.ResponseOverride = RespondAsync;
        }

        internal Guid User { get; } = Guid.NewGuid();
        internal string Directory { get; } = Path.Join(Path.GetTempPath(), "opencode", "request-admission-" + Guid.NewGuid().ToString("N"));
        internal string Boundary { get; }
        internal string MediaType { get; }
        internal bool Certified { get; }
        internal bool Available { get; set; } = true;
        internal int? Maximum { get; set; }
        internal int Gets { get; private set; }
        internal int Posts { get; private set; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal PerUserEnsembleRegistry Registry { get; }
        internal MediaBrowser.Model.Configuration.ServerConfiguration ServerConfiguration { get; } = new() { MetadataCountryCode = "DE" };
        internal Mock<MediaBrowser.Controller.Configuration.IServerConfigurationManager> Server { get; } = new();
        internal Mock<MediaBrowser.Model.Globalization.ILocalizationManager> Localization { get; } = new();
        internal Mock<IWatchHistoryService> History { get; } = new();
        internal Mock<IHttpClientFactory> Http { get; } = new();

        public void Dispose()
        {
            Release.TrySetResult();
            if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
            Registry.Dispose();
            _ensemble.Dispose();
            _handler.Dispose();
            _gateDeadline.Dispose();
        }

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                if (Boundary == "receipt")
                {
                    Entered.SetResult();
                    await Release.Task.WaitAsync(_gateDeadline.Token);
                }

                return _handler.CreateResponse(HttpStatusCode.Created, "{}");
            }

            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/v1/{MediaType}/700") return await RespondToTitleAsync();
            return _handler.CreateResponse(HttpStatusCode.OK, path == "/api/v1/user"
                ? $$"""{"pageInfo":{"pages":1,"results":1},"results":[{"id":42,"permissions":32,"jellyfinUserId":"{{User:N}}"}]}"""
                : "[]");
        }

        private async Task<HttpResponseMessage> RespondToTitleAsync()
        {
            Gets++;
            if (Certified && Gets == 1)
            {
                return _handler.CreateResponse(HttpStatusCode.OK, MediaType == "movie"
                    ? """{"id":700,"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"18"}]}]}}"""
                    : """{"id":700,"contentRatings":{"results":[{"iso_3166_1":"DE","rating":"18"}]}}""");
            }

            if (Boundary != "receipt" && Gets == (Certified ? 2 : 1))
            {
                Entered.SetResult();
                await Release.Task.WaitAsync(_gateDeadline.Token);
                if (Boundary == "coordinator") return _handler.CreateResponse(HttpStatusCode.OK, """{"id":700,"mediaInfo":{"status":5}}""");
            }

            return _handler.CreateResponse(HttpStatusCode.OK, Boundary == "existing" ? """{"id":700,"mediaInfo":{"status":2}}""" : """{"id":700,"mediaInfo":null}""");
        }
    }

    [Theory]
    [InlineData(false, "/movies/hd", 201)]
    [InlineData(false, "/movies/4k", 201)]
    [InlineData(true, "/movies/hd", 201)]
    [InlineData(true, "/movies/4k", 201)]
    [InlineData(false, " /movies/hd ", 201)]
    [InlineData(false, "/movies/foreign", 403)]
    [InlineData(true, "/movies/foreign", 403)]
    [InlineData(false, null, 403)]
    public async Task SubmissionAuthorizesTheCompleteProfileRootTupleIndependentlyOfOrder(bool reverse, string? root, int expected)
    {
        var user = Guid.NewGuid();
        var profiles = new List<AllowedQualityProfile>
        {
            new() { ServerId = 1, ProfileId = 10, RootFolder = "/movies/hd" },
            new() { ServerId = 1, ProfileId = 10, RootFolder = "/movies/4k" }
        };
        if (reverse) profiles.Reverse();
        var normalizedRoot = string.IsNullOrWhiteSpace(root) ? null : root.Trim();
        _discoveryMock.Setup(service => service.GetUserRequestPermissionsAsync(user, "movie", "radarr", It.IsAny<CancellationToken>())).ReturnsAsync(new UserRequestPermissionResult { CanRequest = true, Profiles = profiles });
        _discoveryMock.Setup(service => service.ResolveSeerrUserIdAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(42);
        _discoveryMock.Setup(service => service.SubmitRequestAsync(100, "movie", 42, 1, 10, normalizedRoot, It.IsAny<CancellationToken>())).ReturnsAsync(new SeerrRequestResult(true, "accepted"));
        var response = await CreateController(user).SubmitMyRequest(new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 1, ProfileId = 10, RootFolder = root }, TestContext.Current.CancellationToken);
        Assert.Equal(expected, Assert.IsType<ObjectResult>(response.Result).StatusCode);
        _discoveryMock.Verify(service => service.SubmitRequestAsync(100, "movie", 42, 1, 10, normalizedRoot, It.IsAny<CancellationToken>()), expected == 201 ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ConfiguredRootPathsRemainVerbatimWhileClientPaddingIsNormalized(bool reverse, bool exactAlternative)
    {
        var user = Guid.NewGuid();
        var profiles = new List<AllowedQualityProfile>
        {
            new() { ServerId = 1, ProfileId = 10, RootFolder = "/movies/hd " },
            new() { ServerId = exactAlternative ? 1 : 2, ProfileId = 10, RootFolder = "/movies/hd" }
        };
        if (reverse) profiles.Reverse();
        _discoveryMock.Setup(service => service.GetUserRequestPermissionsAsync(user, "movie", "radarr", It.IsAny<CancellationToken>())).ReturnsAsync(new UserRequestPermissionResult { CanRequest = true, Profiles = profiles });
        _discoveryMock.Setup(service => service.ResolveSeerrUserIdAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(42);
        _discoveryMock.Setup(service => service.SubmitRequestAsync(100, "movie", 42, 1, 10, "/movies/hd", It.IsAny<CancellationToken>())).ReturnsAsync(new SeerrRequestResult(true, "accepted"));

        var response = await CreateController(user).SubmitMyRequest(new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 1, ProfileId = 10, RootFolder = " /movies/hd " }, TestContext.Current.CancellationToken);
        Assert.Equal(exactAlternative ? 201 : 403, Assert.IsType<ObjectResult>(response.Result).StatusCode);
        _discoveryMock.Verify(service => service.SubmitRequestAsync(100, "movie", 42, 1, 10, "/movies/hd", It.IsAny<CancellationToken>()), exactAlternative ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedDurableSubmissionMarkCannotCallSeerrAndADeferredRetirementPreservesTheOriginal(bool retirementUnavailable)
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "jfh-prepared-mark-" + Guid.NewGuid().ToString("N"));
        var markUnavailable = true;
        var failRetirement = retirementUnavailable;
        string? originalPath = null;
        string? originalContents = null;
        try
        {
            using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                WriteRecovery = (path, contents) =>
                {
                    using var document = System.Text.Json.JsonDocument.Parse(contents);
                    if (document.RootElement.TryGetProperty("ticket", out var ticket))
                    {
                        if (markUnavailable && ticket.GetProperty("submissionUncertain").GetBoolean())
                        {
                            throw new IOException("durable pre-submission mark unavailable");
                        }

                        originalPath ??= path;
                        originalContents ??= contents;
                    }

                    Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
                },
                DeleteRecovery = path =>
                {
                    if (failRetirement) throw new IOException("unsubmitted intent retirement unavailable");
                    File.Delete(path);
                }
            };

            var prepared = await PrepareConcreteCardRequestAsync(user, store);
            var response = await prepared.Controller.SubmitMyRequest(prepared.Request, TestContext.Current.CancellationToken);

            Assert.Equal(503, Assert.IsType<ObjectResult>(response.Result).StatusCode);
            _discoveryMock.Verify(service => service.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.Empty(store.GetRequestedItems(user));
            var path = Assert.IsType<string>(originalPath);
            var scope = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration);
            if (retirementUnavailable)
            {
                Assert.Equal(originalContents, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
                Assert.Contains((700, "movie"), store.GetPreparedRequestItems(user, scope));
            }
            else
            {
                Assert.False(File.Exists(path));
                Assert.Empty(store.GetPreparedRequestItems(user, scope));
            }

            markUnavailable = false;
            failRetirement = false;
            var limited = await prepared.Controller.SubmitMyRequest(prepared.Request, TestContext.Current.CancellationToken);
            Assert.Equal(429, Assert.IsType<ObjectResult>(limited.Result).StatusCode);
            _discoveryMock.Verify(service => service.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
            // Advance only this user's rate-limit evidence; keep the delivered
            // card and durable original intact for a retry after the real window.
            _memoryCache.Set(UserDiscoveryController.BuildRateLimitKey(user), DateTime.UtcNow.AddMinutes(-1));
            var retry = await prepared.Controller.SubmitMyRequest(prepared.Request, TestContext.Current.CancellationToken);
            Assert.Equal(201, Assert.IsType<ObjectResult>(retry.Result).StatusCode);
            _discoveryMock.Verify(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal(.2, Assert.Single(Assert.Single(store.LoadAll()).Entries).ScoringFeatures!.GenreSimilarity);
            Assert.Empty(store.GetPreparedRequestItems(user, scope));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task BestEffortCompletionReleasesItsLeaseButKeepsTheOriginalWhenRetirementStorageFails()
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "jfh-completion-retirement-" + Guid.NewGuid().ToString("N"));
        var retirementUnavailable = false;
        string? originalPath = null;
        try
        {
            using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                PreparedAttemptLimit = 1,
                WriteRecovery = (path, contents) =>
                {
                    using var document = System.Text.Json.JsonDocument.Parse(contents);
                    if (document.RootElement.TryGetProperty("ticket", out _)) originalPath = path;
                    Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
                },
                DeleteRecovery = path =>
                {
                    if (retirementUnavailable) throw new IOException("PRIVATE_CONTROLLER_SENTINEL", new UnauthorizedAccessException("PRIVATE_CONTROLLER_SENTINEL"));
                    File.Delete(path);
                }
            };

            var request = await PrepareConcreteCardRequestAsync(user, store);
            var generated = DateTime.UtcNow.AddMinutes(-5);
            var scope = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration)!;
            var original = new DiscoveryRecommendation
            {
                TmdbId = 700, MediaType = "movie", Title = "original delivered card", Score = .7,
                KnownPeople = ["original person"], ScoringFeatures = new CandidateFeatures { GenreSimilarity = .4 }
            };
            var prepared = store.PrepareRequestedCard(user, original, generated, scope);
            store.MarkPreparedSubmission(prepared);
            var path = Assert.IsType<string>(originalPath);
            var contents = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            retirementUnavailable = true;

            // Exercise the best-effort completion boundary with a real durable
            // prepared original and a failed filesystem retirement, not a mock store.
            typeof(UserDiscoveryController).GetMethod("FinishUpstreamAttempt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(request.Controller, [prepared, false, true]);

            using var before = System.Text.Json.JsonDocument.Parse(contents);
            using var after = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            var originalTicket = Assert.IsType<DiscoveryFeedbackRecoveryJournal.Ticket>(System.Text.Json.JsonSerializer.Deserialize<DiscoveryFeedbackRecoveryJournal.Ticket>(before.RootElement.GetProperty("ticket").GetRawText(), Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
            var retainedTicket = Assert.IsType<DiscoveryFeedbackRecoveryJournal.Ticket>(System.Text.Json.JsonSerializer.Deserialize<DiscoveryFeedbackRecoveryJournal.Ticket>(after.RootElement.GetProperty("ticket").GetRawText(), Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
            Assert.True(DiscoveryFeedbackRecoveryJournal.SameOriginal(originalTicket, retainedTicket));
            Assert.Equal(before.RootElement.GetProperty("payload").GetString(), after.RootElement.GetProperty("payload").GetString());
            Assert.False(retainedTicket.SubmissionUncertain);
            Assert.True(retainedTicket.LastSubmissionDefinitelyUnaccepted);
            Assert.Equal(prepared.Attempt, retainedTicket.LastSubmissionAttempt);
            Assert.Contains((700, "movie"), store.GetPreparedRequestItems(user, scope));
            var warning = Assert.Single(_loggerMock.Invocations, invocation => invocation.Method.Name == "Log" && invocation.Arguments[0] is LogLevel.Warning);
            Assert.Null(warning.Arguments[3]);
            Assert.Contains("Upstream attempt ended", Assert.IsType<string>(Assert.IsType<object>(warning.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
            Assert.Contains("HResult: " + new IOException().HResult, Assert.IsType<string>(Assert.IsType<object>(warning.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
            AssertPrivateControllerWarnings();
            _discoveryMock.Verify(service => service.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

            retirementUnavailable = false;
            var retry = await request.Controller.SubmitMyRequest(request.Request, TestContext.Current.CancellationToken);
            Assert.Equal(201, Assert.IsType<ObjectResult>(retry.Result).StatusCode);
            var recovered = Assert.Single(Assert.Single(store.LoadAll()).Entries);
            Assert.Equal("original delivered card", recovered.Title);
            Assert.Equal(.4, recovered.ScoringFeatures!.GenreSimilarity);
            Assert.Equal(generated, recovered.ShownAtUtc);
            Assert.Equal(new[] { "original person" }, recovered.KnownPeople);
            Assert.Empty(store.GetPreparedRequestItems(user, scope));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SuccessfulAlreadyRequestedCardPreservesOriginalRequestAndNativeBaselineBeforeReconciliation()
    {
        var user = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var clock = new RequestReceiptClock { Now = DateTime.UtcNow.AddMinutes(-3) };
        var history = new Mock<IWatchHistoryService>();
        history.Setup(source => source.CaptureCompletionBaseline(user)).Returns((epoch, 0L));
        history.Setup(source => source.GetCompletionSourceEpoch()).Returns(epoch);
        var directory = Path.Join(Path.GetTempPath(), "jfh-duplicate-request-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory) { ReceiptTimeProvider = clock, CompletionHistory = history.Object };
            var request = await PrepareConcreteCardRequestAsync(user, store);
            var first = Assert.IsType<ObjectResult>((await request.Controller.SubmitMyRequest(request.Request, TestContext.Current.CancellationToken)).Result);
            Assert.Equal(201, first.StatusCode);
            Assert.True(Assert.IsType<RequestResult>(first.Value).Success);
            var original = Assert.Single(store.LoadForUser(user)!.Entries);
            clock.Now = clock.Now.AddMinutes(1);
            var completion = (CompletedAtUtc: clock.Now, Epoch: epoch, Sequence: 1L);
            history.Setup(source => source.CaptureCompletionBaseline(user)).Returns((epoch, 1L));
            clock.Now = clock.Now.AddMinutes(1);
            _memoryCache.Set(UserDiscoveryController.BuildRateLimitKey(user), DateTime.UtcNow.AddMinutes(-1));
            _discoveryMock.Setup(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new SeerrRequestResult(true, "already requested") { AlreadyRequested = true });
            var duplicate = Assert.IsType<ObjectResult>((await request.Controller.SubmitMyRequest(request.Request, TestContext.Current.CancellationToken)).Result);
            Assert.Equal(200, duplicate.StatusCode);
            var result = Assert.IsType<RequestResult>(duplicate.Value);
            Assert.True(result.Success);
            Assert.True(result.AlreadyRequested);
            var confirmed = Assert.Single(store.LoadForUser(user)!.Entries);
            Assert.Equal(original.RequestedAtUtc, confirmed.RequestedAtUtc);
            Assert.Equal(original.RequestCompletionBaseline, confirmed.RequestCompletionBaseline);
            store.MarkWatched(user, new Dictionary<(int, string), (DateTime CompletedAtUtc, Guid Epoch, long Sequence)> { [(700, "movie")] = completion });
            Assert.True(Assert.Single(store.LoadForUser(user)!.Entries).HasCertifiedPostRequestPlayback);
            history.Verify(source => source.CaptureCompletionBaseline(user), Times.Exactly(2));
            _discoveryMock.Verify(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class RequestReceiptClock : TimeProvider
    {
        public DateTime Now { get; set; }

        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private async Task<(UserDiscoveryController Controller, DiscoveryRequestDto Request)> PrepareConcreteCardRequestAsync(Guid user, DiscoveryFeedbackStore store)
    {
        Plugin.Instance!.Configuration.SeerrUrl = "https://seerr.example.test";
        Plugin.Instance.Configuration.SeerrApiKey = "test-key";
        _configServiceMock.Setup(configuration => configuration.GetConfiguration()).Returns(new PluginConfiguration { DiscoveryUserAccessEnabled = true, RecommendationsTaskMode = TaskMode.Activate });
        _discoveryMock.SetupGet(service => service.MaxVisiblePerUser).Returns(10);
        _discoveryMock.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) => result);
        _discoveryMock.Setup(service => service.GetUserRequestPermissionsAsync(user, "movie", "radarr", It.IsAny<CancellationToken>())).ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock.Setup(service => service.ResolveSeerrUserIdAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(42);
        _discoveryMock.Setup(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new SeerrRequestResult(true, "accepted"));
        Assert.True(await _cache.SaveAsync([new DiscoveryResult { UserId = user, GeneratedAt = DateTime.UtcNow.AddMinutes(-1), Recommendations = [new() { TmdbId = 700, MediaType = "movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .2 } }] }], TestContext.Current.CancellationToken));
        var controller = CreateController(user, store);
        var loaded = await controller.GetMyDiscoveryResults(TestContext.Current.CancellationToken);
        var delivery = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(loaded.Result).Value);
        return (controller, new DiscoveryRequestDto { TmdbId = 700, MediaType = "movie", DeliveryId = delivery.DeliveryId });
    }

    [Theory]
    [InlineData("rejected", 502)]
    [InlineData("retire-failure", 502)]
    [InlineData("confirm-failure", 503)]
    [InlineData("intent-confirm-failure", 503)]
    [InlineData("source-changed", 503)]
    [InlineData("client-cancelled", 201)]
    public async Task ConcreteCardRequestFailuresKeepTheOriginalContractWithoutAcknowledgingUnconfirmedSuccess(string boundary, int status)
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "jfh-request-boundary-" + Guid.NewGuid().ToString("N"));
        var retry = new ControlledWaitTimeProvider();
        var failWrite = boundary == "confirm-failure";
        var failIntent = false;
        var export = new PluginLogService(_configServiceMock.Object) { TestMinLevelOverride = "DEBUG" };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            using var store = new DiscoveryFeedbackStore(export, Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                RetryTimeProvider = retry,
                WriteRecovery = (path, contents) =>
                {
                    if (failIntent) throw new IOException("PRIVATE_CONTROLLER_SENTINEL", new UnauthorizedAccessException("PRIVATE_CONTROLLER_SENTINEL"));
                    Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
                },
                WriteFeedback = (path, contents) =>
                {
                    if (failWrite) throw new IOException("PRIVATE_CONTROLLER_SENTINEL", new UnauthorizedAccessException("PRIVATE_CONTROLLER_SENTINEL"));
                    Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
                },
                DeleteRecovery = path =>
                {
                    if (boundary == "retire-failure") throw new IOException("PRIVATE_CONTROLLER_SENTINEL", new UnauthorizedAccessException("PRIVATE_CONTROLLER_SENTINEL"));
                    File.Delete(path);
                }
            };

            var request = await PrepareConcreteCardRequestAsync(user, store);
            ConfigureConcreteRequestBoundary(user, boundary, cancellation, () => failIntent = true);
            var response = await request.Controller.SubmitMyRequest(request.Request, cancellation.Token);
            Assert.Equal(status, Assert.IsType<ObjectResult>(response.Result).StatusCode);
            _discoveryMock.Verify(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>()), boundary == "source-changed" ? Times.Never() : Times.Once());
            if (boundary is "retire-failure" or "intent-confirm-failure") AssertPrivateControllerWarnings();
            if (boundary == "confirm-failure") Assert.Empty(_loggerMock.Invocations);
            Assert.DoesNotContain("PRIVATE_CONTROLLER_SENTINEL", export.ExportAsText(), StringComparison.Ordinal);
            Assert.All(export.GetEntries(), entry => Assert.Null(entry.Exception));
            if (boundary is "confirm-failure" or "intent-confirm-failure")
            {
                Assert.Contains((700, "movie"), store.GetPendingRequestedItems(user));
                Assert.Throws<IOException>(() => store.LoadAll());
                failWrite = false;
                failIntent = false;
                await retry.WaitForDeadlineAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                retry.ExpireDeadlines();
                await FeedbackWriter(store).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                Assert.Equal(.2, Assert.Single(Assert.Single(store.LoadAll()).Entries).ScoringFeatures!.GenreSimilarity);
            }
            else if (boundary == "client-cancelled")
            {
                Assert.True(cancellation.IsCancellationRequested);
                Assert.Equal(.2, Assert.Single(Assert.Single(store.LoadAll()).Entries).ScoringFeatures!.GenreSimilarity);
            }
            else
            {
                Assert.Empty(store.LoadAll());
                Assert.Empty(store.GetRequestedItems(user));
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private void ConfigureConcreteRequestBoundary(Guid user, string boundary, CancellationTokenSource cancellation, Action failIntent)
    {
        if (boundary is "rejected" or "retire-failure")
        {
            _discoveryMock.Setup(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(new SeerrRequestResult(false, "not accepted"));
        }
        else if (boundary == "source-changed")
        {
            _discoveryMock.Setup(service => service.GetUserRequestPermissionsAsync(user, "movie", "radarr", It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                Plugin.Instance!.Configuration.SeerrApiKey = "replacement-key";
                return new UserRequestPermissionResult { CanRequest = true };
            });
        }
        else if (boundary == "client-cancelled")
        {
            _discoveryMock.Setup(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await cancellation.CancelAsync();
                return new SeerrRequestResult(true, "accepted");
            });
        }
        else if (boundary == "intent-confirm-failure")
        {
            _discoveryMock.Setup(service => service.SubmitRequestAsync(700, "movie", 42, null, null, null, It.IsAny<CancellationToken>())).Returns(() =>
            {
                failIntent();
                return Task.FromResult(new SeerrRequestResult(true, "accepted"));
            });
        }
    }

    private static Task<bool> FeedbackWriter(DiscoveryFeedbackStore store)
        => (Task<bool>)typeof(DiscoveryFeedbackStore).GetField("_pendingGeneration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(store)!;

    [Fact]
    public async Task AcceptedCardRequestWaitExpiryReportsPendingWhileItsManagedWriterRetainsTheOriginal()
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "jfh-request-wait-" + Guid.NewGuid().ToString("N"));
        var clock = new ControlledWaitTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        try
        {
            using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                WaitTimeProvider = clock,
                WriteFeedback = (path, contents) =>
                {
                    started.TrySetResult();
                    release.Wait(TestContext.Current.CancellationToken);
                    Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
                }
            };

            var submissionStarted = false;
            try
            {
                var prepared = await PrepareConcreteCardRequestAsync(user, store);
                submissionStarted = true;
                var request = prepared.Controller.SubmitMyRequest(prepared.Request, TestContext.Current.CancellationToken);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                await clock.WaitForDeadlineAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                clock.ExpireDeadlines();
                Assert.Equal(503, Assert.IsType<ObjectResult>((await request.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Result).StatusCode);
                Assert.Contains((700, "movie"), store.GetPendingRequestedItems(user));
                Assert.Throws<IOException>(() => store.LoadAll());
                release.Set();
                await FeedbackWriter(store).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                Assert.Equal(.2, Assert.Single(Assert.Single(store.LoadAll()).Entries).ScoringFeatures!.GenreSimilarity);
            }
            finally
            {
                release.Set();
                if (submissionStarted && typeof(DiscoveryFeedbackStore).GetField("_pendingGeneration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(store) is Task<bool> writer)
                {
                    await writer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                }
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RequestDto_TmdbId_Zero_FailsValidation()
    {
        var dto = new DiscoveryRequestDto { TmdbId = 0, MediaType = "movie" };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryRequestDto.TmdbId)));
    }

    [Fact]
    public void RequestDto_TmdbId_Negative_FailsValidation()
    {
        var dto = new DiscoveryRequestDto { TmdbId = -5, MediaType = "movie" };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryRequestDto.TmdbId)));
    }

    [Theory]
    [InlineData("music")]
    [InlineData("")]
    public void RequestDto_InvalidMediaType_FailsValidation(string mt)
    {
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = mt };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryRequestDto.MediaType)));
    }

    [Fact]
    public void RequestDto_RootFolderTooLong_FailsValidation()
    {
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", RootFolder = new string('a', 600) };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryRequestDto.RootFolder)));
    }

    [Fact]
    public void RequestDto_RootFolderPathTraversal_FailsValidation()
    {
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", RootFolder = "/media/../etc/passwd" };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryRequestDto.RootFolder)));
    }

    [Fact]
    public void RequestDto_RootFolderTilde_FailsValidation()
    {
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", RootFolder = "~/movies" };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryRequestDto.RootFolder)));
    }

    [Fact]
    public void RequestDto_RootFolderWithControlChars_FailsValidation()
    {
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", RootFolder = "/media/\0movies" };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryRequestDto.RootFolder)));
    }

    [Fact]
    public void RequestDto_ValidPayload_PassesValidation()
    {
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", RootFolder = "/media/movies" };
        var errors = ValidateDto(dto);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SubmitMyRequest_RootFolderWhitespaceOnly_TreatedAsNull()
    {
        // Whitespace-only RootFolder is coalesced to null inside the controller, so a matching
        // profile with no root folder constraint accepts the request and uses server defaults.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult
            {
                CanRequest = true,
                Profiles = new List<AllowedQualityProfile>
                {
                    new() { ServerId = 5, ProfileId = 20, RootFolder = string.Empty }
                }
            });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, 5, 20, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued"));

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 5, ProfileId = 20, RootFolder = "   " };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(201, ok.StatusCode);
        var body = Assert.IsType<RequestResult>(ok.Value);
        Assert.True(body.Success);
    }

    [Fact]
    public async Task SubmitMyRequest_ServerIdWithoutProfileId_Returns400()
    {
        // Partial overrides (ServerId without ProfileId) are semantically invalid: must reject
        // rather than send a nonsense request to Seerr.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 5 };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task SubmitMyRequest_NoPermission_Returns403()
    {
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = false, IsTransient = false, DeniedReason = "Not authorized" });

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, status.StatusCode);
    }

    [Theory]
    [InlineData(false, true, 403)]
    [InlineData(false, false, 503)]
    [InlineData(true, false, 503)]
    public async Task SubmitMyRequest_DeniedOrUnverifiedCertification_NeverSubmits(bool allowed, bool verified, int expectedStatus)
    {
        var userId = Guid.NewGuid();
        _discoveryMock.Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock.Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(42);
        _discoveryMock.Setup(d => d.VerifyRequestForUserAsync(userId, 100, "movie", It.IsAny<CancellationToken>()))
            .ReturnsAsync((allowed, verified));

        var result = await CreateController(userId).SubmitMyRequest(new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", SeerrUserId = 999 }, CancellationToken.None);

        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(expectedStatus, status.StatusCode);
        Assert.False(Assert.IsType<RequestResult>(status.Value).Success);
        _discoveryMock.Verify(d => d.VerifyRequestForUserAsync(userId, 100, "movie", It.IsAny<CancellationToken>()), Times.Once);
        _discoveryMock.Verify(d => d.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _feedbackStoreMock.Verify(f => f.RecordRequested(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task SubmitMyRequest_TransientPermissionFailure_Returns503()
    {
        // Transient upstream failure (Seerr temporarily down) must return 503 so the client retries.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "tv", "sonarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = false, IsTransient = true, DeniedReason = "upstream" });

        var dto = new DiscoveryRequestDto { TmdbId = 200, MediaType = "tv" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(503, status.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_SeerrUserIdCannotBeResolved_Returns502()
    {
        // After CanRequest=true, an unresolvable user ID is a transient upstream failure: 502 not 500.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((int?)null);

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(502, status.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_ProfileNotInAllowList_Returns403()
    {
        // Security: user requested a profile not in their allow-list -> reject.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult
            {
                CanRequest = true,
                Profiles = new List<AllowedQualityProfile> { new() { ServerId = 1, ProfileId = 10 } }
            });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 1, ProfileId = 99 };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, status.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_RootFolderMismatch_Returns403()
    {
        // Security: profile has a specific RootFolder - client MUST match it exactly.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult
            {
                CanRequest = true,
                Profiles = new List<AllowedQualityProfile> { new() { ServerId = 1, ProfileId = 10, RootFolder = "/movies/hd" } }
            });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 1, ProfileId = 10, RootFolder = "/movies/4k" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, status.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_MatchingProfileOverride_SubmitsWithOverride()
    {
        // The mirror of the mismatch case: an override matching the allowed profile
        // exactly must pass validation and reach Seerr with the override values.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult
            {
                CanRequest = true,
                Profiles = new List<AllowedQualityProfile> { new() { ServerId = 1, ProfileId = 10, RootFolder = "/movies/hd" } }
            });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, 1, 10, "/movies/hd", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued"));

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 1, ProfileId = 10, RootFolder = "/movies/hd" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);

        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(201, ok.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_HappyPath_Returns201_AndRecordsFeedback()
    {
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued"));

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);

        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(201, ok.StatusCode);
        var body = Assert.IsType<RequestResult>(ok.Value);
        Assert.True(body.Success);
        _feedbackStoreMock.Verify(f => f.RecordRequested(userId, 100, "movie"), Times.Once);
    }

    [Fact]
    public async Task SubmitMyRequest_SeerrSubmissionFails_Returns502()
    {
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(false, "Seerr HTTP 500"));

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(502, status.StatusCode);
        _feedbackStoreMock.Verify(f => f.RecordRequested(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubmitMyRequest_HappyPath_SwallowsFeedbackStoreException(bool alreadyRequested)
    {
        // Even if feedback bookkeeping throws, the 201 must still be returned.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued") { AlreadyRequested = alreadyRequested });
        _feedbackStoreMock
            .Setup(f => f.RecordRequested(userId, 100, "movie"))
            .Throws(new IOException("PRIVATE_CONTROLLER_SENTINEL", new UnauthorizedAccessException("PRIVATE_CONTROLLER_SENTINEL")));

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);

        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(alreadyRequested ? 200 : 201, ok.StatusCode);
        var body = Assert.IsType<RequestResult>(ok.Value);
        Assert.True(body.Success);
        Assert.Equal(alreadyRequested, body.AlreadyRequested);
        AssertPrivateControllerWarnings();
    }

    [Fact]
    public async Task SubmitMyRequest_CacheMarkThrows_StillReturns201AndRecordsFeedback()
    {
        // Best-effort bookkeeping, cache half: a disposed cache makes every
        // MarkAsRequestedAsync throw ObjectDisposedException (non-fatal). The 201
        // must still be returned and RecordRequested must still fire; the failure
        // surfaces only as a warning log.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued"));
        _cache.Dispose();

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);

        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(201, ok.StatusCode);
        Assert.True(Assert.IsType<RequestResult>(ok.Value).Success);
        _feedbackStoreMock.Verify(f => f.RecordRequested(userId, 100, "movie"), Times.Once);
        _loggerMock.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v!.ToString()!.Contains("Failed to mark item")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void DismissDto_TmdbId_Zero_FailsValidation()
    {
        var dto = new DiscoveryDismissDto { TmdbId = 0, MediaType = "movie" };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryDismissDto.TmdbId)));
    }

    [Fact]
    public void DismissDto_TmdbId_Negative_FailsValidation()
    {
        var dto = new DiscoveryDismissDto { TmdbId = -1, MediaType = "movie" };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryDismissDto.TmdbId)));
    }

    [Theory]
    [InlineData("music")]
    [InlineData("")]
    public void DismissDto_InvalidMediaType_FailsValidation(string mt)
    {
        var dto = new DiscoveryDismissDto { TmdbId = 100, MediaType = mt };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryDismissDto.MediaType)));
    }

    [Fact]
    public void DismissItem_NoUserClaim_ReturnsUnauthorized()
    {
        var dto = new DiscoveryDismissDto { TmdbId = 100, MediaType = "movie" };
        var result = CreateController(null).DismissItem(dto);
        Assert.IsType<UnauthorizedResult>(result.Result);
    }

    [Fact]
    public void DismissItem_HappyPath_RecordsAndReturnsSuccess()
    {
        var userId = Guid.NewGuid();
        var dto = new DiscoveryDismissDto { TmdbId = 100, MediaType = "movie" };

        var result = CreateController(userId).DismissItem(dto);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<RequestResult>(ok.Value);
        Assert.True(body.Success);
        _feedbackStoreMock.Verify(f => f.RecordDismissed(userId, 100, "movie"), Times.Once);
    }

    [Fact]
    public void DismissItem_FeedbackStoreThrows_DoesNotAcknowledgePermanentSuccess()
    {
        var userId = Guid.NewGuid();
        _feedbackStoreMock
            .Setup(f => f.RecordDismissed(userId, 100, "movie"))
            .Throws(new IOException("PRIVATE_CONTROLLER_SENTINEL", new UnauthorizedAccessException("PRIVATE_CONTROLLER_SENTINEL")));

        var dto = new DiscoveryDismissDto { TmdbId = 100, MediaType = "movie" };
        var result = CreateController(userId).DismissItem(dto);
        var error = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, error.StatusCode);
        var body = Assert.IsType<RequestResult>(error.Value);
        Assert.False(body.Success);
        AssertPrivateControllerWarnings();
    }

    private void AssertPrivateControllerWarnings()
    {
        var calls = _loggerMock.Invocations.Where(call => call.Method.Name == nameof(ILogger.Log)).ToArray();
        Assert.Contains(calls, call => Assert.IsType<LogLevel>(call.Arguments[0]) == LogLevel.Warning);
        Assert.All(calls, call =>
        {
            Assert.Null(call.Arguments[3]);
            Assert.DoesNotContain("PRIVATE_CONTROLLER_SENTINEL", Assert.IsType<string>(Assert.IsType<object>(call.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task ActualImpressionLoadFailureReturns503WithoutExportingPrivateDiagnostics()
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "opencode", "PRIVATE_CONTROLLER_SENTINEL-" + Guid.NewGuid().ToString("N"));
        _configServiceMock.Object.GetConfiguration().RecommendationsTaskMode = TaskMode.Activate;
        _discoveryMock.SetupGet(service => service.MaxVisiblePerUser).Returns(10);
        _discoveryMock.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) => result);
        var export = new PluginLogService(_configServiceMock.Object) { TestMinLevelOverride = "DEBUG" };
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Join(directory, "jellyfin-helper-discovery-feedback.json"), "malformed PRIVATE_CONTROLLER_SENTINEL", TestContext.Current.CancellationToken);
            using var store = new DiscoveryFeedbackStore(export, Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory);
            Assert.True(await _cache.SaveAsync([new DiscoveryResult { UserId = user, GeneratedAt = DateTime.UtcNow, Recommendations = [new() { TmdbId = 700, MediaType = "movie" }] }], TestContext.Current.CancellationToken));
            var controller = CreateController(user, store);
            var delivered = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>((await controller.GetMyDiscoveryResults(TestContext.Current.CancellationToken)).Result).Value);

            var result = Assert.IsType<ObjectResult>(controller.RecordImpressions(new DiscoveryImpressionsDto { DeliveryId = delivered.DeliveryId, Items = [new() { TmdbId = 700, MediaType = "movie" }] }));
            Assert.Equal(503, result.StatusCode);
            AssertPrivateControllerWarnings();
            Assert.DoesNotContain("PRIVATE_CONTROLLER_SENTINEL", export.ExportAsText(), StringComparison.Ordinal);
            Assert.All(export.GetEntries(), entry => Assert.Null(entry.Exception));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ActualDismissalPersistenceFailureReturnsAnErrorWhilePendingExclusionAndSuccessfulRetryRemainCorrect()
    {
        var path = Path.Join(Path.GetTempPath(), "dismissal_ack_" + Guid.NewGuid().ToString("N"));
        var fail = false;
        var clock = new ControlledWaitTimeProvider();
        try
        {
            using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), path)
            {
                RetryTimeProvider = clock,
                WriteFeedback = (file, contents) =>
                {
                    if (fail) throw new IOException("test persistence unavailable");
                    Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(file, contents);
                }
            };

            var user = Guid.NewGuid();
            store.RecordGenerated(user, "test viewer", [new DiscoveryRecommendation { TmdbId = 700, MediaType = "tv" }]);
            fail = true;
            var controller = CreateController(user, store);
            var dto = new DiscoveryDismissDto { TmdbId = 700, MediaType = "tv" };
            var failed = Assert.IsType<ObjectResult>(controller.DismissItem(dto).Result);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, failed.StatusCode);
            Assert.False(Assert.IsType<RequestResult>(failed.Value).Success);
            Assert.Contains((700, "tv"), store.GetDismissedItems(user));
            Assert.DoesNotContain((700, "movie"), store.GetDismissedItems(user));
            Assert.Throws<IOException>(() => store.LoadAll());
            using (var beforeRecovery = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), path))
            {
                Assert.Contains((700, "tv"), beforeRecovery.GetDismissedItems(user));
                Assert.Null(Assert.Single(beforeRecovery.LoadForUser(user)!.Entries).DismissedAtUtc);
            }

            fail = false;
            var succeeded = Assert.IsType<OkObjectResult>(controller.DismissItem(dto).Result);
            Assert.True(Assert.IsType<RequestResult>(succeeded.Value).Success);
            using var afterSuccess = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), path);
            Assert.Contains((700, "tv"), afterSuccess.GetDismissedItems(user));
            Assert.Empty(afterSuccess.GetDismissedItems(Guid.NewGuid()));
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public void GetExternalLinksConfig_NoUserClaim_ReturnsUnauthorized()
    {
        var result = CreateController(null).GetExternalLinksConfig();
        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public void GetExternalLinksConfig_ReturnsSeerrUrl_TrimmedAndNormalised()
    {
        _configServiceMock.Setup(s => s.GetConfiguration()).Returns(new PluginConfiguration
        {
            DiscoveryUserAccessEnabled = true,
            SeerrUrl = "  https://seerr.example.com/  "
        });
        var result = CreateController(Guid.NewGuid()).GetExternalLinksConfig();
        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);
        var seerrUrlProp = ok.Value!.GetType().GetProperty("SeerrUrl");
        Assert.NotNull(seerrUrlProp);
        Assert.Equal("https://seerr.example.com", seerrUrlProp!.GetValue(ok.Value) as string);
    }

    [Fact]
    public void GetExternalLinksConfig_NoSeerrUrlConfigured_ReturnsEmpty()
    {
        _configServiceMock.Setup(s => s.GetConfiguration()).Returns(new PluginConfiguration
        {
            DiscoveryUserAccessEnabled = true,
            SeerrUrl = null!
        });
        var result = CreateController(Guid.NewGuid()).GetExternalLinksConfig();
        var ok = Assert.IsType<OkObjectResult>(result);
        var seerrUrlProp = ok.Value!.GetType().GetProperty("SeerrUrl");
        Assert.Equal(string.Empty, seerrUrlProp!.GetValue(ok.Value) as string);
    }

    [Fact]
    public async Task SubmitMyRequest_SameUser_SecondCallWithinWindow_Returns429()
    {
        var userId = Guid.NewGuid();
        var dto = new DiscoveryRequestDto { TmdbId = 1, MediaType = "movie" };

        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "OK"));

        var controller = CreateController(userId);

        var first = await controller.SubmitMyRequest(dto, CancellationToken.None);
        var firstResult = Assert.IsType<ObjectResult>(first.Result);
        Assert.Equal(201, firstResult.StatusCode);

        var second = await controller.SubmitMyRequest(dto, CancellationToken.None);
        var tooMany = Assert.IsType<ObjectResult>(second.Result);
        Assert.Equal(429, tooMany.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_SameUser_ConcurrentBurst_SubmitsUpstreamOnlyOnce()
    {
        // Regression for the non-atomic rate-limit check: without a lock around the cache read+write, concurrent requests for the same user could all observe a cache miss and each submit an upstream request, bypassing the 10-second limit.
        var userId = Guid.NewGuid();
        var dto = new DiscoveryRequestDto { TmdbId = 7, MediaType = "movie" };

        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "OK"));

        const int concurrency = 16;
        var start = new TaskCompletionSource();

        // Each request gets its own controller (per-request HttpContext), all sharing _memoryCache.
        var tasks = new Task<ActionResult<RequestResult>>[concurrency];
        for (var i = 0; i < concurrency; i++)
        {
            var controller = CreateController(userId);
            tasks[i] = Task.Run(async () =>
            {
                await start.Task.ConfigureAwait(false);
                return await controller.SubmitMyRequest(dto, CancellationToken.None).ConfigureAwait(false);
            });
        }

        // Release all tasks at once to maximise the chance of interleaving the check-and-update.
        start.SetResult();
        var results = await Task.WhenAll(tasks);

        var accepted = 0;
        var rejected = 0;
        foreach (var obj in results.Select(result => Assert.IsType<ObjectResult>(result.Result)))
        {
            if (obj.StatusCode == 201)
            {
                accepted++;
            }
            else if (obj.StatusCode == 429)
            {
                rejected++;
            }
        }

        Assert.Equal(1, accepted);
        Assert.Equal(concurrency - 1, rejected);

        // The authoritative assertion: the upstream request was submitted exactly once.
        _discoveryMock.Verify(
            d => d.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ClearRateLimitState_AfterReset_UserNoLongerRateLimited()
    {
        // ClearRateLimitState is called on plugin load/uninstall and must actually reset the window: a user who just hit 429 must be allowed through again immediately after a reset, even though the underlying IMemoryCache entry has not yet expired.
        var userId = Guid.NewGuid();
        var dto = new DiscoveryRequestDto { TmdbId = 1, MediaType = "movie" };

        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "OK"));

        var first = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        Assert.Equal(201, Assert.IsType<ObjectResult>(first.Result).StatusCode);

        var blocked = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        Assert.Equal(429, Assert.IsType<ObjectResult>(blocked.Result).StatusCode);

        // Simulate a plugin reload/uninstall resetting the rate-limit state.
        UserDiscoveryController.ClearRateLimitState();

        var afterReset = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        Assert.Equal(201, Assert.IsType<ObjectResult>(afterReset.Result).StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_DifferentUsers_BothSucceed()
    {
        var dto = new DiscoveryRequestDto { TmdbId = 2, MediaType = "movie" };
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        foreach (var uid in new[] { userA, userB })
        {
            _discoveryMock
                .Setup(d => d.GetUserRequestPermissionsAsync(uid, "movie", "radarr", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
            _discoveryMock
                .Setup(d => d.ResolveSeerrUserIdAsync(uid, It.IsAny<CancellationToken>()))
                .ReturnsAsync(uid == userA ? 10 : 20);
        }

        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "OK"));

        var resultA = await CreateController(userA).SubmitMyRequest(dto, CancellationToken.None);
        var resultB = await CreateController(userB).SubmitMyRequest(dto, CancellationToken.None);

        var okA = Assert.IsType<ObjectResult>(resultA.Result);
        Assert.Equal(201, okA.StatusCode);
        var okB = Assert.IsType<ObjectResult>(resultB.Result);
        Assert.Equal(201, okB.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_NoUserClaim_ReturnsUnauthorized()
    {
        // Access gate passes (enabled), so the authenticated-user guard is the next line of defence.
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await CreateController(null).SubmitMyRequest(dto, CancellationToken.None);
        Assert.IsType<UnauthorizedResult>(result.Result);
    }

    [Fact]
    public async Task SubmitMyRequest_OverrideRequestedButUserHasNoAllowedProfiles_Returns403()
    {
        // Client sent a profile override but the user has zero allowed profiles -> must not override.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult
            {
                CanRequest = true,
                Profiles = new List<AllowedQualityProfile>()
            });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 1, ProfileId = 10 };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, status.StatusCode);
    }

    [Fact]
    public async Task SubmitMyRequest_MatchedProfileHasNoRootFolderButClientSendsOne_Returns403()
    {
        // The matched profile has no root-folder constraint, so the client must not smuggle an
        // arbitrary path in - that would let a user write anywhere the profile never authorised.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult
            {
                CanRequest = true,
                Profiles = new List<AllowedQualityProfile>
                {
                    new() { ServerId = 1, ProfileId = 10 }
                }
            });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", ServerId = 1, ProfileId = 10, RootFolder = "/movies/hd" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);
        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, status.StatusCode);
        var body = Assert.IsType<RequestResult>(status.Value);
        Assert.Contains("root folder", body.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitMyRequest_MarkAsRequestedThrows_StillReturns201()
    {
        // The local cache-mark is best-effort: even a matching cached item that fails to persist
        // must not fail the request once Seerr has already accepted it, and RecordRequested still fires.
        var userId = Guid.NewGuid();
        _cache.Save(new List<DiscoveryResult>
        {
            new()
            {
                UserId = userId,
                UserName = "erin",
                GeneratedAt = DateTime.UtcNow,
                Recommendations =
                {
                    new DiscoveryRecommendation { TmdbId = 100, MediaType = "movie", AlreadyRequested = false }
                }
            }
        });
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued"));

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);

        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(201, ok.StatusCode);
        var body = Assert.IsType<RequestResult>(ok.Value);
        Assert.True(body.Success);
        _feedbackStoreMock.Verify(f => f.RecordRequested(userId, 100, "movie"), Times.Once);
    }

    [Fact]
    public async Task SubmitMyRequest_SameUser_AfterWindowElapsed_AcceptsRequest()
    {
        // A request made once the 10s per-user window has elapsed must be admitted again. With IMemoryCache the rate-limit value is the DateTime of the last request; when elapsed >= window the cache check passes and the request is accepted.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued"));

        // Seed a stale rate-limit entry: the stored timestamp is 30s old (past the 10s window). Use a long absolute TTL so the cache entry itself is still present when the controller reads it.
        var rateLimitKey = UserDiscoveryController.BuildRateLimitKey(userId);
        _memoryCache.Set(rateLimitKey, DateTime.UtcNow - TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));

        var result = await CreateController(userId).SubmitMyRequest(
            new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" }, CancellationToken.None);

        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(201, ok.StatusCode);
        var body = Assert.IsType<RequestResult>(ok.Value);
        Assert.True(body.Success);
    }

    [Fact]
    public async Task SubmitMyRequest_ExpiredCacheEntry_DoesNotBlockAndIsNotRetained()
    {
        // Replaces the old "100th-request opportunistic sweep" test. That manual eviction path no longer exists: rate-limit entries are stored in IMemoryCache with a TTL and expire automatically, so stale entries can neither block a later request nor accumulate.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued"));

        // Seed a rate-limit entry that expires almost immediately, then wait past its TTL so IMemoryCache evicts it.
        var rateLimitKey = UserDiscoveryController.BuildRateLimitKey(userId);
        _memoryCache.Set(rateLimitKey, DateTime.UtcNow, TimeSpan.FromMilliseconds(1));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(_memoryCache.TryGetValue(rateLimitKey, out _));

        var result = await CreateController(userId).SubmitMyRequest(
            new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie" }, CancellationToken.None);

        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(201, ok.StatusCode);
        var body = Assert.IsType<RequestResult>(ok.Value);
        Assert.True(body.Success);
    }

    [Fact]
    [Trait("Category", "Security")]
    public async Task SubmitMyRequest_IgnoresDtoSeerrUserId_UsesResolvedId()
    {
        // The DTO still carries a legacy SeerrUserId field. It must never be trusted: the
        // request is always submitted as the Seerr id resolved from the caller's claims.
        var userId = Guid.NewGuid();
        _discoveryMock
            .Setup(d => d.GetUserRequestPermissionsAsync(userId, "movie", "radarr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discoveryMock
            .Setup(d => d.ResolveSeerrUserIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        _discoveryMock
            .Setup(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeerrRequestResult(true, "queued"))
            .Verifiable();

        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", SeerrUserId = 9999 };
        var result = await CreateController(userId).SubmitMyRequest(dto, CancellationToken.None);

        var ok = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(201, ok.StatusCode);
        _discoveryMock.Verify(d => d.SubmitRequestAsync(100, "movie", 42, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
        _discoveryMock.Verify(d => d.SubmitRequestAsync(100, "movie", 9999, null, null, null, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [Trait("Category", "Security")]
    [InlineData(0)]
    [InlineData(-1)]
    public void RequestDto_SeerrUserId_OutOfRange_FailsValidation(int seerrUserId)
    {
        var dto = new DiscoveryRequestDto { TmdbId = 100, MediaType = "movie", SeerrUserId = seerrUserId };
        var errors = ValidateDto(dto);
        Assert.Contains(errors, e => e.MemberNames.Contains(nameof(DiscoveryRequestDto.SeerrUserId)));
    }
}
