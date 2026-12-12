using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;

/// <summary>
///     Covers the fail-safe catch branches of discovery reconciliation that only fire when a
///     dependency throws: a feedback store whose read or write fails, and an invalid Seerr URL
///     reached after the user roster was already resolved from cache.
/// </summary>
[Collection("ConfigOverride")]
public sealed class SeerrDiscoveryReconcileFailureTests : IDisposable
{
    private const int SeerrUserId = 42;
    private static readonly Guid JellyfinUserId = new("11111111-2222-3333-4444-555555555555");
    private const string JellyfinUserIdHex = "11111111222233334444555555555555";

    private readonly ScriptedHttpHandler _handler;
    private readonly SeerrDiscoveryService _sut;
    private readonly DiscoveryCacheService _cache;
    private readonly Mock<IDiscoveryFeedbackStore> _feedbackStore;
    private readonly NeuralScoringStrategy _neural;
    private readonly EnsembleScoringStrategy _ensemble;
    private readonly PerUserEnsembleRegistry _perUserRegistry;
    private readonly Mock<IPluginLogService> _pluginLog = new();
    private readonly Mock<ILogger<SeerrDiscoveryService>> _logger = new();
    private readonly PluginLogService _export = new(Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess.IPluginConfigurationService>()) { TestMinLevelOverride = "DEBUG" };

    public SeerrDiscoveryReconcileFailureTests()
    {
        ControllerTestFactory.InitializePluginInstance();
        ControllerTestFactory.ResetPluginConfiguration();
        Plugin.Instance!.Configuration.SeerrUrl = "https://seerr.example.com";
        Plugin.Instance!.Configuration.SeerrApiKey = "test-api-key";

        _handler = new ScriptedHttpHandler();

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(_handler, disposeHandler: false));

        var pluginLog = _pluginLog;
        pluginLog.Setup(log => log.LogWarning(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>(), It.IsAny<ILogger?>()))
            .Callback<string, string, Exception?, ILogger?>((source, message, exception, logger) => _export.LogWarning(source, message, exception, logger));
        pluginLog.Setup(log => log.LogDebug(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ILogger?>()))
            .Callback<string, string, ILogger?>((source, message, logger) => _export.LogDebug(source, message, logger));
        _cache = new DiscoveryCacheService(pluginLog.Object, new Mock<ILogger<DiscoveryCacheService>>().Object, filePath: Path.GetTempFileName());
        Assert.True(_cache.Save([]));

        _feedbackStore = new Mock<IDiscoveryFeedbackStore>();
        _feedbackStore.Setup(store => store.RecordRequestedAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _feedbackStore.Setup(f => f.GetDismissedItems(It.IsAny<Guid>()))
            .Returns(new HashSet<(int, string)>());
        _feedbackStore.Setup(f => f.GetRequestedItems(It.IsAny<Guid>()))
            .Returns(new HashSet<(int, string)>());

        var learned = new LearnedScoringStrategy(null, new Mock<ILogger<LearnedScoringStrategy>>().Object);
        var heuristic = new HeuristicScoringStrategy(genrePenaltyFloor: 1.0);
        _neural = new NeuralScoringStrategy(null, new Mock<ILogger<NeuralScoringStrategy>>().Object);
        _ensemble = new EnsembleScoringStrategy(
            learned, heuristic, _neural, logger: new Mock<ILogger<EnsembleScoringStrategy>>().Object);

        var libraryManager = TestMockFactory.CreateLibraryManager();
        libraryManager.Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);

        var perUserRegistry = new PerUserEnsembleRegistry(
            _ensemble,
            null,
            null,
            new EnsembleBlendBounds(
                EnsembleScoringStrategy.DefaultAlphaMin,
                EnsembleScoringStrategy.DefaultAlphaMax,
                EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            pluginLog.Object);
        _perUserRegistry = perUserRegistry;

        _sut = new SeerrDiscoveryService(
            new(httpFactory.Object, new Mock<IWatchHistoryService>().Object, new Mock<IArrIntegrationService>().Object, libraryManager.Object),
            new(perUserRegistry, _cache, _feedbackStore.Object),
            new(pluginLog.Object, TestFixtures.TestMockFactory.CreateSecretProtector(), TestFixtures.TestMockFactory.CreateVirtualItemDetector(), _logger.Object));
    }

    public void Dispose()
    {
        _perUserRegistry.Dispose();
        _handler.Dispose();
        _cache.Dispose();
        _ensemble.Dispose();
        _neural.Dispose();
        ControllerTestFactory.ResetPluginConfiguration();
    }

    private void RegisterUserResolution()
    {
        var json = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [ { "id": {{SeerrUserId}}, "displayName": "alice", "jellyfinUserId": "{{JellyfinUserIdHex}}" } ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, json);
    }

    private void RegisterRequestPage(params (int TmdbId, string MediaType)[] items)
    {
        var rows = string.Join(",\n", Array.ConvertAll(items, i =>
            $$"""{ "id": {{i.TmdbId}}, "status": 2, "media": { "tmdbId": {{i.TmdbId}}, "mediaType": "{{i.MediaType}}", "status": 3 } }"""));
        var body = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": {{items.Length}}, "page": 1 },
          "results": [ {{rows}} ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, $"requestedBy={SeerrUserId}", HttpStatusCode.OK, body);
    }

    private void SeedCache(int tmdbId, string mediaType)
    {
        var result = new DiscoveryResult
        {
            UserId = JellyfinUserId,
            UserName = "alice",
            GeneratedAt = DateTime.UtcNow
        };
        result.Recommendations.Add(new DiscoveryRecommendation { TmdbId = tmdbId, MediaType = mediaType, Title = $"item-{tmdbId}" });
        _cache.Save(new List<DiscoveryResult> { result });
    }

    [Fact]
    public async Task Reconcile_WhenGetRequestedItemsThrows_TreatsNothingAsAlreadyRecordedAndStillReconciles()
    {
        RegisterUserResolution();
        SeedCache(100, "movie");
        RegisterRequestPage((100, "movie"));
        // The already-recorded lookup fails; reconciliation must fall back to an empty set and proceed.
        _feedbackStore.Setup(f => f.GetRequestedItems(JellyfinUserId))
            .Throws(new IOException("PRIVATE_RECONCILE_SENTINEL", new UnauthorizedAccessException("PRIVATE_RECONCILE_SENTINEL")));

        var count = await _sut.ReconcileRequestedItemsAsync(JellyfinUserId, CancellationToken.None);

        Assert.Equal(1, count);
        _feedbackStore.Verify(f => f.RecordRequestedAsync(JellyfinUserId, 100, "movie", It.IsAny<CancellationToken>()), Times.Once);
        AssertPrivateReconciliationLogs();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconcile_WhenPendingFeedbackReadFails_UsesOnlyVerifiedOwnCachedRequestsAndHonorsCancellation(bool cancel)
    {
        RegisterUserResolution();
        SeedCache(100, "movie");
        RegisterRequestPage((100, "movie"), (100, "tv"), (999, "movie"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _feedbackStore.Setup(store => store.GetPendingRequestedItems(JellyfinUserId)).Returns(() =>
        {
            if (cancel) throw new OperationCanceledException(cancellation.Token);
            throw new IOException("PRIVATE_RECONCILE_SENTINEL", new UnauthorizedAccessException("PRIVATE_RECONCILE_SENTINEL"));
        });
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.ReconcileRequestedItemsAsync(JellyfinUserId, cancellation.Token));
            _feedbackStore.Verify(store => store.RecordRequestedAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else
        {
            Assert.Equal(1, await _sut.ReconcileRequestedItemsAsync(JellyfinUserId, cancellation.Token));
            _feedbackStore.Verify(store => store.RecordRequestedAsync(JellyfinUserId, 100, "movie", It.IsAny<CancellationToken>()), Times.Once);
            Assert.True(Assert.Single(Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken)).Recommendations).AlreadyRequested);
            _feedbackStore.Verify(store => store.RecordRequestedAsync(JellyfinUserId, 100, "tv", It.IsAny<CancellationToken>()), Times.Never);
            _feedbackStore.Verify(store => store.RecordRequestedAsync(JellyfinUserId, 999, "movie", It.IsAny<CancellationToken>()), Times.Never);
            AssertPrivateReconciliationLogs();
        }
    }

    [Fact]
    public async Task Reconcile_WhenRecordRequestedThrows_SkipsItemAndLeavesCacheUnstamped()
    {
        RegisterUserResolution();
        SeedCache(100, "movie");
        RegisterRequestPage((100, "movie"));
        // The durable feedback signal is written first and throws, so the cache mark never runs.
        // The item is not counted and the cache stays unstamped, so the next reconciliation retries.
        _feedbackStore.Setup(f => f.RecordRequestedAsync(JellyfinUserId, 100, "movie", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("PRIVATE_RECONCILE_SENTINEL", new UnauthorizedAccessException("PRIVATE_RECONCILE_SENTINEL")));

        var count = await _sut.ReconcileRequestedItemsAsync(JellyfinUserId, CancellationToken.None);

        Assert.Equal(0, count);
        Assert.False(_cache.Load().First(r => r.UserId == JellyfinUserId).Recommendations.Single().AlreadyRequested);
        AssertPrivateReconciliationLogs();
    }

    [Fact]
    public async Task Reconcile_ActualOriginalDormancyFailureRetainsEvidenceWithoutPrivateDiagnostics()
    {
        RegisterUserResolution();
        RegisterRequestPage();
        var directory = Path.Join(Path.GetTempPath(), "opencode", "PRIVATE_RECONCILE_SENTINEL-" + Guid.NewGuid().ToString("N"));
        var scope = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration)!;
        var now = DateTimeOffset.UtcNow;
        var clock = new Mock<TimeProvider>();
        clock.Setup(time => time.GetUtcNow()).Returns(() => now);
        try
        {
            using (var original = new DiscoveryFeedbackStore(_pluginLog.Object, Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory) { ReceiptTimeProvider = clock.Object })
            {
                var prepared = original.PrepareRequestedCard(JellyfinUserId, new() { TmdbId = 100, MediaType = "movie", ScoringFeatures = new CandidateFeatures() }, now.UtcDateTime, scope);
                original.MarkPreparedSubmission(prepared);
            }

            now = now.AddMinutes(20);
            using var restored = new DiscoveryFeedbackStore(_pluginLog.Object, Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                ReceiptTimeProvider = clock.Object,
                WriteRecovery = (_, _) => throw new IOException("PRIVATE_RECONCILE_SENTINEL", new UnauthorizedAccessException("PRIVATE_RECONCILE_SENTINEL"))
            };
            var http = new Mock<IHttpClientFactory>();
            http.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
            var service = new SeerrDiscoveryService(
                new(http.Object, Mock.Of<IWatchHistoryService>(), Mock.Of<IArrIntegrationService>(), TestMockFactory.CreateLibraryManager().Object),
                new(_perUserRegistry, _cache, restored),
                new(_pluginLog.Object, TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), _logger.Object));

            Assert.Equal(0, await service.ReconcileRequestedItemsAsync(JellyfinUserId, TestContext.Current.CancellationToken));
            Assert.Contains(_pluginLog.Invocations, call => call.Method.Name == nameof(IPluginLogService.LogWarning));
            Assert.Contains((100, "movie"), restored.GetPreparedRequestItems(JellyfinUserId, scope));
            AssertPrivateReconciliationLogs();
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private void AssertPrivateReconciliationLogs()
    {
        Assert.NotEmpty(_export.GetEntries());
        Assert.DoesNotContain("PRIVATE_RECONCILE_SENTINEL", _export.ExportAsText(), StringComparison.Ordinal);
        Assert.All(_export.GetEntries(), entry => Assert.Null(entry.Exception));
        Assert.All(_pluginLog.Invocations.Where(call => call.Method.Name == nameof(IPluginLogService.LogWarning)), call => Assert.Null(call.Arguments[2]));
        Assert.All(_logger.Invocations.Where(call => call.Method.Name == nameof(ILogger.Log)), call =>
        {
            Assert.Null(call.Arguments[3]);
            Assert.DoesNotContain("PRIVATE_RECONCILE_SENTINEL", Assert.IsType<string>(Assert.IsType<object>(call.Arguments[2], exactMatch: false).ToString()), StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("body")]
    [InlineData("configuration")]
    public async Task ReconciliationRosterFailuresRetainTheOriginalPoolWithoutPrivateNestedDiagnostics(string failure)
    {
        SeedCache(100, "movie");
        if (failure == "transport")
        {
            _handler.ThrowNext = new HttpRequestException("PRIVATE_RECONCILE_SENTINEL", new IOException("PRIVATE_RECONCILE_SENTINEL"));
        }
        else if (failure == "body")
        {
            _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, "PRIVATE_RECONCILE_SENTINEL");
        }
        else
        {
            Plugin.Instance!.Configuration.SeerrUrl = "PRIVATE_RECONCILE_SENTINEL";
        }

        Assert.Equal(0, await _sut.ReconcileRequestedItemsAsync(JellyfinUserId, TestContext.Current.CancellationToken));
        var original = Assert.Single(Assert.Single(_cache.Load()).Recommendations);
        Assert.Equal(100, original.TmdbId);
        Assert.False(original.AlreadyRequested);
        _feedbackStore.Verify(store => store.RecordRequestedAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.DoesNotContain(_handler.Requests, request => request.Path.Contains("requestedBy", StringComparison.Ordinal));
        AssertPrivateReconciliationLogs();
    }

    [Fact]
    public async Task Reconcile_WhenBoundedFeedbackWriteIsUnconfirmed_DoesNotStampCacheOrClaimSuccess()
    {
        RegisterUserResolution();
        SeedCache(100, "movie");
        RegisterRequestPage((100, "movie"));
        _feedbackStore.Setup(store => store.RecordRequestedAsync(JellyfinUserId, 100, "movie", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Assert.Equal(0, await _sut.ReconcileRequestedItemsAsync(JellyfinUserId, TestContext.Current.CancellationToken));
        Assert.False(Assert.Single(Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken)).Recommendations).AlreadyRequested);
        _feedbackStore.Verify(store => store.RecordRequestedAsync(JellyfinUserId, 100, "movie", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Reconcile_WhenUrlBecomesInvalidAfterRosterCached_ReturnsZeroAndTouchesNothing()
    {
        RegisterUserResolution();
        SeedCache(100, "movie");
        RegisterRequestPage((100, "movie"));

        // Prime the 5-minute Seerr user roster cache with the valid URL.
        var primed = await _sut.ReconcileRequestedItemsAsync(JellyfinUserId, CancellationToken.None);
        Assert.Equal(1, primed);
        _feedbackStore.Invocations.Clear();

        // Now corrupt the URL. Resolution still returns the cached user, but the request fetch
        // re-validates the config and hits the invalid-configuration catch.
        Plugin.Instance!.Configuration.SeerrUrl = "not a valid url";

        var count = await _sut.ReconcileRequestedItemsAsync(JellyfinUserId, CancellationToken.None);

        Assert.Equal(0, count);
        _feedbackStore.Verify(f => f.RecordRequestedAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
