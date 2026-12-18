using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Trakt;

/// <summary>
///     Verifies the Trakt discovery service: guards, cache-first serving, per-user rescoring,
///     refresh isolation, and ctor guards. HTTP is scripted; no real network is touched.
/// </summary>
[Collection("ConfigOverride")]
public sealed class TraktDiscoveryServiceTests : IDisposable
{
    private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();
    private readonly Mock<IHttpClientFactory> _factory;
    private readonly Mock<ISeerrDiscoveryService> _discovery;
    private readonly TraktCacheService _cache;
    private readonly Mock<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.IOfficialTraktPluginReader> _officialPlugin;
    private readonly Mock<IUserManager> _userManager = new();
    private Action<string>? _onResponse;

    // Cache clock: tests that exercise backoff expiry advance this; everyone else leaves it at the start value.
    private DateTime _cacheNow = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Not readonly: a couple of logging tests swap in a DEBUG-level log service before building the SUT.
    private PluginLogService _pluginLog;

    public TraktDiscoveryServiceTests()
    {
        ControllerTestFactory.InitializePluginInstance();
        Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = false;

        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var (status, body) = _responses.Dequeue();
                _onResponse?.Invoke(body);
                return new HttpResponseMessage(status) { Content = new StringContent(body) };
            });

        _factory = new Mock<IHttpClientFactory>();
        _factory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));

        _discovery = new Mock<ISeerrDiscoveryService>();
        // Consumed-item filtering is the seam's job; pass through by default so these
        // tests exercise the Trakt orchestration, not the filter (covered at the seam).
        _discovery.Setup(d => d.FilterConsumedItems(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>()))
            .Returns((Guid u, DiscoveryResult r) => r);
        _discovery.Setup(d => d.HydratePosterPathsAsync(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((Guid user, DiscoveryResult result, bool policy, CancellationToken token) => _discovery.Object.HydratePosterPathsAsync(user, result, token));
        _cache = new TraktCacheService(() => _cacheNow);
        // Trakt is sourced only through the official plugin: present by default with a usable token for every
        // user, so fetch-path tests reach the network. Tests for the absent/no-token cases override this.
        _officialPlugin = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.IOfficialTraktPluginReader>();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.TryGetToken(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));
        _officialPlugin.Setup(p => p.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns(System.Array.Empty<Guid>());
        _pluginLog = TestMockFactory.CreatePluginLogService();
    }

    public void Dispose()
    {
        Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
        Plugin.Instance!.Configuration.RecommendationsTaskMode = Jellyfin.Plugin.JellyfinHelper.Configuration.TaskMode.DryRun;
        ControllerTestFactory.TeardownPluginInstance();
        GC.SuppressFinalize(this);
    }

    private TraktDiscoveryService CreateService()
        => CreateService(() => DateTimeOffset.Now);

    private TraktDiscoveryService CreateService(Func<DateTimeOffset> now)
        => CreateServiceWithFactory(_factory.Object, now);

    private static string SourceIdentity(string token = "official-tok")
        => TraktDiscoveryService.CurrentSourceBinding(new TraktPersonalSource(Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader.OfficialTraktClientId, token));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FullTrendingCooldownCacheAllowsUnrelatedScoringAndReturnsUncachedCurrentDeferral(bool deferred, bool disableSource)
    {
        var user = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        _cache.SetTrendingPool(pool);
        var owners = Enumerable.Range(0, 512).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var owner in owners)
        {
            var revision = _cache.BeginTrendingScoring(owner, pool, TimeSpan.FromHours(12))!.Value;
            Assert.True(_cache.TryMarkTrendingScoringBackoff(owner, pool, revision, TimeSpan.FromSeconds(90), () => true, deferred: true));
        }

        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, pool, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (disableSource) Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
                return deferred
                    ? Task.FromException<DiscoveryResult?>(new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "Capacity unavailable"))
                    : Task.FromResult<DiscoveryResult?>(Scored(user, (11, "movie", "Unrelated recipient")));
            });
        var result = await CreateService().GetTrendingAsync(user, TestContext.Current.CancellationToken);
        if (disableSource)
        {
            Assert.Null(result);
        }
        else if (deferred)
        {
            Assert.True(Assert.IsType<DiscoveryResult>(result).RefreshDeferred);
            Assert.Empty(result!.Recommendations);
            Assert.Null(_cache.GetTrending(user, TimeSpan.FromHours(12)));
            Assert.False(_cache.IsTransientRefreshUnavailable(user, personal: false, producerIdentity: null));
        }
        else
        {
            Assert.Equal(11, Assert.Single(Assert.IsType<DiscoveryResult>(result).Recommendations).TmdbId);
        }

        Assert.Equal(512, _cache.TrendingCooldownCount);
        foreach (var owner in owners) Assert.Null(_cache.BeginTrendingScoring(owner, pool, TimeSpan.FromHours(12)));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, pool, It.IsAny<CancellationToken>()), Times.Once);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task TrendingActiveFlightCapacityDefersWithoutScoringOrEvictingLiveWork()
    {
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        _cache.SetTrendingPool(pool);
        var release = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), pool, It.IsAny<CancellationToken>())).Returns(release.Task);
        var service = CreateService();
        var pending = Enumerable.Range(0, 512).Select(_ => service.GetTrendingAsync(Guid.NewGuid(), TestContext.Current.CancellationToken)).ToArray();
        try
        {
            var denied = Guid.NewGuid();
            var result = Assert.IsType<DiscoveryResult>(await service.GetTrendingAsync(denied, TestContext.Current.CancellationToken));
            Assert.True(result.RefreshDeferred);
            Assert.Empty(result.Recommendations);
            Assert.Null(_cache.GetTrending(denied, TimeSpan.FromHours(12)));
            Assert.Equal(0, _cache.TrendingCooldownCount);
            Assert.All(pending, task => Assert.False(task.IsCompleted));
            _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), pool, It.IsAny<CancellationToken>()), Times.Exactly(512));
            _discovery.Verify(value => value.ScoreExternalCandidatesAsync(denied, pool, It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            release.TrySetResult(null);
            await Task.WhenAll(pending);
        }

        var recovered = Guid.NewGuid();
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(recovered, pool, It.IsAny<CancellationToken>())).ReturnsAsync(Scored(recovered, (11, "movie", "Released capacity")));
        Assert.NotNull(await service.GetTrendingAsync(recovered, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledRefreshRequestPreservesPendingSamePoolScoringUnlessPoolIsReplaced(bool replacePool)
    {
        var user = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        _cache.SetTrendingPool(pool);
        var release = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, pool, It.IsAny<CancellationToken>())).Returns(release.Task);
        var pending = CreateService().GetTrendingAsync(user, TestContext.Current.CancellationToken);
        try
        {
            _cache.RequestTrendingRefresh();
            if (replacePool) _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 22, MediaType = "movie" }]);
            release.TrySetResult(Scored(user, (11, "movie", "Completed ranking")));
            var result = await pending;
            if (replacePool) Assert.Null(result);
            else Assert.Equal(11, Assert.Single(Assert.IsType<DiscoveryResult>(result).Recommendations).TmdbId);
        }
        finally
        {
            release.TrySetResult(null);
            await pending;
        }
    }

    [Theory]
    [InlineData(503, false, false, true)]
    [InlineData(503, true, false, false)]
    [InlineData(503, false, true, false)]
    [InlineData(401, false, false, false)]
    [InlineData(200, false, false, false)]
    public async Task ScheduledRefreshFailureScoresOnlyFreshOrdinaryFallbackAfterRetainedPrediction(int status, bool retained, bool stalePool, bool shouldScore)
    {
        var user = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        _cache.SetTrendingPool(pool);
        if (retained)
        {
            var current = _cacheNow;
            _cacheNow = current.AddDays(-1);
            _cache.SetTrending(user, Scored(user, (99, "movie", "Retained prediction")), false);
            _cacheNow = current;
        }

        if (stalePool) _cacheNow = _cacheNow.AddHours(13);
        _cache.RequestTrendingRefresh();
        _responses.Enqueue(((HttpStatusCode)status, "[]"));
        if (status == 200) _responses.Enqueue((HttpStatusCode.OK, "[]"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, pool, It.IsAny<CancellationToken>())).ReturnsAsync(Scored(user, (11, "movie", "Fresh old pool")));
        var result = await CreateService().GetTrendingAsync(user, TestContext.Current.CancellationToken);
        if (shouldScore || retained) Assert.Equal(retained ? 99 : 11, Assert.Single(Assert.IsType<DiscoveryResult>(result).Recommendations).TmdbId);
        else Assert.Null(result);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), shouldScore ? Times.Once : Times.Never);
    }

    [Fact]
    public async Task TypedRawRefreshDeferralNeverScoresFreshFallbackForUncachedRecipients()
    {
        _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" }]);
        _cache.RequestTrendingRefresh();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new ProviderDeferredException(TimeSpan.FromSeconds(90), HttpStatusCode.ServiceUnavailable, "Raw capacity unavailable"));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        var service = CreateServiceWithFactory(factory.Object);
        for (var index = 0; index < 2; index++)
        {
            var result = Assert.IsType<DiscoveryResult>(await service.GetTrendingAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
            Assert.True(result.RefreshDeferred);
            Assert.Empty(result.Recommendations);
        }

        Assert.NotNull(_cache.GetLastGoodTrendingPool(TimeSpan.FromHours(12)));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(false, 60)]
    [InlineData(true, 5)]
    [InlineData(true, 60)]
    public async Task PersonalCallerDeadlineDefersWithoutCancellingTheSharedProducerAndLaterReusesItsValidatedPrediction(bool blockTransport, int configuredTimeout)
    {
        var user = Guid.NewGuid();
        Plugin.Instance!.Configuration.TraktTimeoutSeconds = configuredTimeout;
        var old = Scored(user, (99, "movie", "Previous prediction"));
        old.GeneratedAt = _cacheNow.AddDays(-1);
        var oldLease = _cache.SetPersonalWithLease(user, old, SourceIdentity(), posterPolicy: false);
        _cacheNow = _cacheNow.AddHours(24);
        var clock = new ControlledWaitTimeProvider();
        var waitClock = new Mock<TimeProvider>();
        waitClock.Setup(value => value.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Returns((TimerCallback callback, object? state, TimeSpan due, TimeSpan period) =>
            {
                Assert.Equal(TimeSpan.FromSeconds(Math.Min(configuredTimeout, 30)), due);
                return clock.CreateTimer(callback, state, due, period);
            });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        CancellationToken producerToken = default;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage _, CancellationToken token) =>
            {
                var number = Interlocked.Increment(ref requests);
                if (blockTransport && number == 1)
                {
                    producerToken = token;
                    await release.Task.ConfigureAwait(false);
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(number == 1 ? MoviesJson : ShowsJson) };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        var expected = Scored(user, (11, "movie", "Alpha"));
        expected.GeneratedAt = _cacheNow.AddDays(-1);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, IReadOnlyList<ExternalDiscoveryCandidate> _, CancellationToken token) =>
            {
                producerToken = token;
                if (!blockTransport) await release.Task.ConfigureAwait(false);
                return expected;
            });
        var service = CreateServiceWithFactory(factory.Object);
        service.RequestTimeProvider = waitClock.Object;
        var first = service.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        await clock.WaitForDeadlineAsync(TestContext.Current.CancellationToken);
        clock.ExpireDeadlines();
        var deferred = Assert.IsType<DiscoveryResult>(await first);
        Assert.True(deferred.RefreshDeferred);
        Assert.Empty(deferred.Recommendations);
        Assert.Equal(DateTime.UnixEpoch, deferred.GeneratedAt);
        Assert.Null(deferred.DeliveryId);
        Assert.False(producerToken.IsCancellationRequested);
        Assert.False(_cache.IsPersonalBackoffActive(user));
        Assert.Equal(1, _cache.CaptureStatistics().ActivePersonalReservations);
        Assert.Null(_cache.GetPredictionLease(user, personal: true, TimeSpan.FromHours(12)));
        Assert.Null(_cache.GetRetainedPredictionLease(user, personal: true, SourceIdentity()));
        var unchanged = Assert.IsType<TraktCacheService.PredictionLease>(_cache.GetPredictionLease(user, personal: true, TimeSpan.FromHours(48)));
        Assert.Equal(oldLease.EntryId, unchanged.EntryId);
        Assert.Equal(old.GeneratedAt, unchanged.Result.GeneratedAt);
        Assert.False(unchanged.Result.RefreshDeferred);
        var joined = service.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        await clock.WaitForDeadlineAsync(TestContext.Current.CancellationToken);
        Assert.False(joined.IsCompleted);
        Assert.Equal(blockTransport ? 1 : 2, requests);
        release.SetResult();
        var completed = Assert.IsType<DiscoveryResult>(await joined);
        Assert.Equal(expected.GeneratedAt, completed.GeneratedAt);
        Assert.False(completed.RefreshDeferred);
        var lease = Assert.IsType<TraktCacheService.PredictionLease>(_cache.GetPredictionLease(user, personal: true, TimeSpan.FromHours(12)));
        Assert.Equal(SourceIdentity(), lease.ProducerIdentity);
        Assert.Equal(expected.GeneratedAt, lease.Result.GeneratedAt);
        Assert.Single(lease.Result.Recommendations);
        var cached = Assert.IsType<DiscoveryResult>(await service.GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.Equal(expected.GeneratedAt, cached.GeneratedAt);
        Assert.Equal(2, requests);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(_cache.IsPersonalBackoffActive(user));
    }

    [Theory]
    [InlineData("unlink")]
    [InlineData("replace")]
    [InlineData("switch-off")]
    public async Task PersonalCallerDeadlineCannotLabelARevokedSourceAsDeferredOrPublishItsLatePrediction(string boundary)
    {
        var user = Guid.NewGuid();
        var clock = new ControlledWaitTimeProvider();
        var scoring = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).Returns(scoring.Task);
        EnqueuePersonalPages();
        var service = CreateService();
        service.RequestTimeProvider = clock;
        var pending = service.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        await clock.WaitForDeadlineAsync(TestContext.Current.CancellationToken);
        var expireFirst = clock.CaptureLatestCallback();
        var joined = service.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        await clock.WaitForDeadlineAsync(TestContext.Current.CancellationToken);
        if (boundary == "switch-off") Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        else _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>()))
            .Returns(boundary == "unlink" ? null : new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("replacement", FarFuture));
        expireFirst();
        Assert.Null(await pending);
        scoring.SetResult(Scored(user, (11, "movie", "Alpha")));
        Assert.Null(await joined);
        Assert.Null(_cache.GetPersonal(user, TimeSpan.FromHours(12)));
        Assert.False(_cache.IsPersonalBackoffActive(user));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    public async Task CompletedPersonalEmptyOrAuthDenialIsNotReclassifiedAsCallerDeferral(int status)
    {
        var user = Guid.NewGuid();
        _responses.Enqueue(((HttpStatusCode)status, "[]"));
        if (status == 200) _responses.Enqueue((HttpStatusCode.OK, "[]"));
        var service = CreateService();
        service.RequestTimeProvider = new ControlledWaitTimeProvider();
        Assert.Null(await service.GetPersonalAsync(user, TestContext.Current.CancellationToken));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrendingRecipientScoringFailureDoesNotSuppressAnotherRecipientAndReplacementClearsIt(bool certificationDeferred)
    {
        var restricted = Guid.NewGuid();
        var unrestricted = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        _cache.SetTrendingPool(pool);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(restricted, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(certificationDeferred
                ? new ProviderDeferredException(TimeSpan.FromSeconds(90), HttpStatusCode.ServiceUnavailable, "Required restricted-user certification unavailable.")
                : new InvalidOperationException("Recipient scoring failure"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(unrestricted, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(unrestricted, (11, "movie", "Unrestricted result")));
        var service = CreateService();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await service.GetTrendingAsync(restricted, TestContext.Current.CancellationToken);
            if (certificationDeferred)
            {
                Assert.True(Assert.IsType<DiscoveryResult>(result).RefreshDeferred);
                Assert.Empty(result!.Recommendations);
            }
            else
            {
                Assert.Null(result);
            }
        }
        Assert.False(_cache.IsTrendingBackoffActive());
        Assert.NotNull(await service.GetTrendingAsync(unrestricted, TestContext.Current.CancellationToken));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(restricted, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(unrestricted, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 22, MediaType = "movie" }]);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(restricted, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(restricted, (22, "movie", "Recovered")));
        Assert.Equal(22, Assert.Single((await service.GetTrendingAsync(restricted, TestContext.Current.CancellationToken))!.Recommendations).TmdbId);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(restricted, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrendingScoringBackoffRetainsTheRecipientsActualOldSnapshotWithoutGlobalBackoff(bool deferred)
    {
        var user = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        _cache.SetTrendingPool(pool);
        var current = _cacheNow;
        // Independently age the scored entry while keeping its raw owner fresh.
        _cacheNow = _cacheNow.AddHours(-24);
        var original = Scored(user, (11, "movie", "Original successful prediction"));
        original.GeneratedAt = _cacheNow;
        original.Recommendations[0].ScoringFeatures = new CandidateFeatures { GenreSimilarity = 0.73 };
        _cache.SetTrending(user, original, false);
        _cacheNow = current;
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(deferred ? new ProviderDeferredException(TimeSpan.FromSeconds(90), HttpStatusCode.ServiceUnavailable, "Recipient deferred") : new InvalidOperationException("Recipient failure"));
        var service = CreateService();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var retained = Assert.IsType<DiscoveryResult>(await service.GetTrendingAsync(user, TestContext.Current.CancellationToken));
            Assert.Equal(original.GeneratedAt, retained.GeneratedAt);
            Assert.Equal(11, Assert.Single(retained.Recommendations).TmdbId);
            Assert.Equal(0.73, retained.Recommendations[0].ScoringFeatures!.GenreSimilarity);
            Assert.True(retained.RefreshDeferred);
        }

        Assert.False(original.RefreshDeferred);
        Assert.False(_cache.IsTrendingBackoffActive());
        Assert.Null(_cache.GetRetainedPredictionLease(Guid.NewGuid(), personal: false));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateOldPoolScoringFailureCannotBackoffEitherNewPoolRecipient(bool deferred)
    {
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        var oldPool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        var newPool = new[] { new ExternalDiscoveryCandidate { TmdbId = 22, MediaType = "movie" } };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _cache.SetTrendingPool(oldPool);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid recipient, IReadOnlyList<ExternalDiscoveryCandidate> candidates, CancellationToken _) =>
            {
                if (ReferenceEquals(candidates, oldPool))
                {
                    entered.TrySetResult();
                    return release.Task;
                }

                Assert.Same(newPool, candidates);
                return Task.FromResult<DiscoveryResult?>(Scored(recipient, (22, "movie", "New owner")));
            });
        var service = CreateService();
        var pending = service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Exception? failure = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            _cache.SetTrendingPool(newPool);
            release.TrySetException(deferred ? new ProviderDeferredException(TimeSpan.FromSeconds(90), HttpStatusCode.ServiceUnavailable, "Old owner deferred") : new InvalidOperationException("Old owner failed"));
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.False(_cache.IsTrendingBackoffActive());
            Assert.False(_cache.IsTransientRefreshUnavailable(user, personal: false, producerIdentity: null));
            Assert.Equal(22, Assert.Single((await service.GetTrendingAsync(user, TestContext.Current.CancellationToken))!.Recommendations).TmdbId);
            Assert.Equal(22, Assert.Single((await service.GetTrendingAsync(other, TestContext.Current.CancellationToken))!.Recommendations).TmdbId);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            release.TrySetResult(null);
            await DrainStartedTasksAsync(failure, pending);
        }
    }

    [Theory]
    [InlineData(false, "positive")]
    [InlineData(true, "positive")]
    [InlineData(false, "date")]
    [InlineData(true, "date")]
    [InlineData(false, "absent")]
    [InlineData(true, "absent")]
    [InlineData(false, "zero")]
    [InlineData(true, "zero")]
    [InlineData(false, "negative")]
    [InlineData(true, "negative")]
    [InlineData(false, "expired-date")]
    [InlineData(true, "expired-date")]
    public async Task TrendingMovieAndShowAuthDenialUsesRetryAfterOr15SecondFallbackWithoutRetainingOldSnapshot(bool denyShows, string retryPolicy)
    {
        var user = Guid.NewGuid();
        _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" }]);
        _cache.SetTrending(user, Scored(user, (11, "movie", "Old prediction")));
        _cache.RequestTrendingRefresh();
        var calls = 0;
        var deniedCall = denyShows ? 2 : 1;
        var delay = TrendingAuthDenialRetryDelay(retryPolicy);
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                calls++;
                return CreateTrendingAuthDenialResponse(request, calls == deniedCall, retryPolicy, _cacheNow);
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid recipient, IReadOnlyList<ExternalDiscoveryCandidate> _, CancellationToken _) => Scored(recipient, (33, "movie", "New result")));
        var service = CreateServiceWithFactory(factory.Object, () => new DateTimeOffset(_cacheNow));
        Assert.Null(await service.GetTrendingAsync(user, TestContext.Current.CancellationToken));
        Assert.Null(_cache.GetRetainedPredictionLease(user, personal: false));
        Assert.Null(_cache.GetTrendingPool(TimeSpan.FromHours(12)));
        _cacheNow = _cacheNow.Add(delay).AddTicks(-1);
        Assert.Null(await service.GetTrendingAsync(user, TestContext.Current.CancellationToken));
        Assert.Null(await service.GetTrendingAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Equal(deniedCall, calls);
        _cacheNow = _cacheNow.AddTicks(1);
        Assert.NotNull(await service.GetTrendingAsync(user, TestContext.Current.CancellationToken));
        Assert.Equal(deniedCall + 2, calls);
    }

    private static TimeSpan TrendingAuthDenialRetryDelay(string retryPolicy)
        => TimeSpan.FromSeconds(retryPolicy is "positive" or "date" ? 90 : 15);

    private static HttpResponseMessage CreateTrendingAuthDenialResponse(HttpRequestMessage request, bool denied, string retryPolicy, DateTime now)
    {
        var response = new HttpResponseMessage(denied ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.Contains("movies", StringComparison.Ordinal) ? TrendingMoviesJson : TrendingShowsJson),
        };
        if (!denied)
        {
            return response;
        }

        if (retryPolicy is "date" or "expired-date")
        {
            var headerDate = new DateTimeOffset(now).AddSeconds(retryPolicy == "date" ? 90 : -1);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(headerDate);
        }
        else if (retryPolicy != "absent")
        {
            var headerValue = retryPolicy switch
            {
                "positive" => "90",
                "zero" => "0",
                _ => "-1",
            };
            response.Headers.TryAddWithoutValidation("Retry-After", headerValue);
        }

        return response;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrendingRawProviderBackoffStillSuppressesAllRecipients(bool deferred)
    {
        var calls = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                calls++;
                if (deferred) throw new ProviderDeferredException(TimeSpan.FromSeconds(90), HttpStatusCode.ServiceUnavailable, "Shared raw provider deferred");
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("unavailable") };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        var service = CreateServiceWithFactory(factory.Object);
        await service.GetTrendingAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
        await service.GetTrendingAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
        Assert.True(_cache.IsTrendingBackoffActive());
        Assert.Equal(1, calls);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwentyFourHourOldSuccessfulPredictionSurvivesTypedRefreshDeferralWithoutNewScoringOrDates(bool personal)
    {
        var user = Guid.NewGuid();
        var originalGeneratedAt = _cacheNow;
        var original = Scored(user, (11, "movie", "Last successful prediction"));
        original.GeneratedAt = originalGeneratedAt;
        original.Recommendations[0].ScoringFeatures = new CandidateFeatures { GenreSimilarity = 0.73 };
        var replacement = Scored(user, (22, "movie", "Later complete refresh"));
        _discovery.SetupSequence(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(original).ReturnsAsync(replacement);
        var calls = 0;
        var blocked = false;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                calls++;
                if (blocked) throw new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "Runtime memory-pressure admission deferred.");
                var movies = request.RequestUri!.AbsolutePath.Contains("movies", StringComparison.Ordinal);
                var personalBody = movies ? MoviesJson : ShowsJson;
                var trendingBody = movies ? TrendingMoviesJson : TrendingShowsJson;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(personal ? personalBody : trendingBody) };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        var service = CreateServiceWithFactory(factory.Object, () => new DateTimeOffset(_cacheNow));
        var warm = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.NotNull(warm);
        _cacheNow = _cacheNow.AddHours(24);
        Assert.Null(_cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12)));
        blocked = true;
        var retained = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.True(retained!.RefreshDeferred);
        Assert.Equal(originalGeneratedAt, retained.GeneratedAt);
        Assert.Equal(11, Assert.Single(retained.Recommendations).TmdbId);
        Assert.Equal(0.73, retained.Recommendations[0].ScoringFeatures!.GenreSimilarity);
        Assert.False(original.RefreshDeferred);
        var repeated = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.True(repeated!.RefreshDeferred);
        Assert.Equal(originalGeneratedAt, repeated.GeneratedAt);
        Assert.Equal(3, calls);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        _discovery.Verify(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _cacheNow = _cacheNow.AddSeconds(30);
        replacement.GeneratedAt = _cacheNow;
        blocked = false;
        var refreshed = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.False(refreshed!.RefreshDeferred);
        Assert.Equal(22, Assert.Single(refreshed.Recommendations).TmdbId);
        Assert.Equal(_cacheNow, refreshed.GeneratedAt);
        Assert.Equal(5, calls);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(true, "empty")]
    [InlineData(false, "empty")]
    [InlineData(true, "denied")]
    [InlineData(false, "denied")]
    public async Task GenuineEmptyOrAuthDeniedRefreshCannotReviveOldPredictionOnTheNextDeferral(bool personal, string boundary)
    {
        var user = Guid.NewGuid();
        var old = Scored(user, (11, "movie", "Old prediction"));
        if (personal)
        {
            _cache.SetPersonalWithLease(user, old, SourceIdentity(), false);
        }
        else
        {
            _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" }]);
            _cache.SetTrending(user, old, false);
        }

        _cacheNow = _cacheNow.AddHours(24);
        _responses.Enqueue((boundary == "empty" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, "[]"));
        if (boundary == "empty")
        {
            _responses.Enqueue((HttpStatusCode.OK, "[]"));
        }
        var service = CreateService(() => new DateTimeOffset(_cacheNow));
        Assert.Null(personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken));
        _cacheNow = _cacheNow.AddMinutes(6);
        if (personal)
        {
            _cache.DeferPersonal(user, TimeSpan.FromSeconds(30), SourceIdentity());
        }
        else
        {
            _cache.MarkTrendingFailed(TimeSpan.FromSeconds(30), deferred: true);
        }
        var unavailable = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        AssertUnavailable(unavailable);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RetainedDeliveryRechecksCurrentConsumedAndParentalFilteringAndStripsUnsafePosters(bool personal, bool denyAll)
    {
        var user = Guid.NewGuid();
        var original = Scored(user, (11, "movie", "Now consumed or denied"), (22, "movie", "Still eligible"));
        original.ActualPosterSkipCertificateValidation = true;
        original.Recommendations.ForEach(item => item.PosterPath = "/insecure.jpg");
        if (personal)
        {
            _cache.SetPersonalWithLease(user, original, SourceIdentity(), true);
        }
        else
        {
            _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" }]);
            _cache.SetTrending(user, original, true);
        }

        _cacheNow = _cacheNow.AddHours(24);
        if (personal)
        {
            _cache.DeferPersonal(user, TimeSpan.FromSeconds(30), SourceIdentity());
        }
        else
        {
            _cache.MarkTrendingFailed(TimeSpan.FromSeconds(30));
        }
        _discovery.Setup(value => value.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult snapshot) =>
        {
            var filtered = snapshot.Clone();
            filtered.Recommendations.RemoveAll(item => denyAll || item.TmdbId == 11);
            return filtered;
        });
        var service = CreateService(() => new DateTimeOffset(_cacheNow));
        var result = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.True(result!.RefreshDeferred);
        if (denyAll)
        {
            Assert.Empty(result.Recommendations);
        }
        else
        {
            Assert.Equal(22, Assert.Single(result.Recommendations).TmdbId);
            Assert.Null(result.Recommendations[0].PosterPath);
        }
        Assert.Equal(original.GeneratedAt, result.GeneratedAt);
        Assert.Equal(2, original.Recommendations.Count);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        _discovery.Verify(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static void AssertUnavailable(DiscoveryResult? result)
    {
        Assert.NotNull(result);
        Assert.True(result.RefreshDeferred);
        Assert.Empty(result.Recommendations);
        Assert.Equal(DateTime.UnixEpoch, result.GeneratedAt);
        Assert.Null(result.DeliveryId);
        Assert.Null(result.DeliveryExpiresAtUtc);
    }

    [Theory]
    [InlineData("unlink")]
    [InlineData("credential-change")]
    [InlineData("switch-off")]
    public async Task ExpiredPersonalPredictionCannotCrossARealSourceRevocation(string boundary)
    {
        var user = Guid.NewGuid();
        _cache.SetPersonalWithLease(user, Scored(user, (11, "movie", "Previous account")), SourceIdentity(), false);
        _cacheNow = _cacheNow.AddHours(24);
        _cache.DeferPersonal(user, TimeSpan.FromSeconds(30), SourceIdentity());
        if (boundary == "switch-off")
        {
            Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        }
        else if (boundary == "credential-change")
        {
            _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>()))
                .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("changed-account", FarFuture));
        }
        else
        {
            _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
            Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? absent = null;
            _officialPlugin.Setup(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out absent)).Returns(true);
        }

        var result = await CreateService(() => new DateTimeOffset(_cacheNow)).GetPersonalAsync(user, TestContext.Current.CancellationToken);
        Assert.Null(result);
        Assert.Null(_cache.GetRetainedPredictionLease(user, personal: true, SourceIdentity()));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnlinkedRecipientCanReceiveRetainedGlobalTrendingWithoutAnyBearerResolution()
    {
        var user = Guid.NewGuid();
        _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
        _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 33, MediaType = "movie" }]);
        _cache.SetTrending(user, Scored(user, (33, "movie", "Global last-good")), false);
        _cacheNow = _cacheNow.AddHours(24);
        _cache.MarkTrendingFailed(TimeSpan.FromSeconds(30), deferred: true);
        var result = await CreateService(() => new DateTimeOffset(_cacheNow)).GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.True(result!.RefreshDeferred);
        Assert.Equal(33, Assert.Single(result.Recommendations).TmdbId);
        _officialPlugin.Verify(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>()), Times.Never);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TypedScoringDeferralOnlyRetainsPredictionsWhoseRawOwnerWasNotReplaced(bool personal)
    {
        var user = Guid.NewGuid();
        var originalGeneratedAt = _cacheNow;
        var old = Scored(user, (11, "movie", "Old prediction"));
        old.GeneratedAt = originalGeneratedAt;
        if (personal)
        {
            _cache.SetPersonalWithLease(user, old, SourceIdentity(), false);
        }
        else
        {
            _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" }]);
            _cache.SetTrending(user, old, false);
        }

        _cacheNow = _cacheNow.AddHours(24);
        _responses.Enqueue((HttpStatusCode.OK, personal ? MoviesJson : TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, personal ? ShowsJson : TrendingShowsJson));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "Scoring admission deferred."));
        var service = CreateService(() => new DateTimeOffset(_cacheNow));
        var result = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        if (personal)
        {
            Assert.True(result!.RefreshDeferred);
            Assert.Equal(originalGeneratedAt, result.GeneratedAt);
            Assert.Equal(11, Assert.Single(result.Recommendations).TmdbId);
        }
        else
        {
            AssertUnavailable(result);
        }
        Assert.False(old.RefreshDeferred);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        _discovery.Verify(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetainedPredictionRevokedDuringFinalFilteringCannotBeDelivered(bool personal)
    {
        var user = Guid.NewGuid();
        var old = Scored(user, (11, "movie", "Revoked during delivery"));
        if (personal)
        {
            _cache.SetPersonalWithLease(user, old, SourceIdentity(), false);
        }
        else
        {
            _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" }]);
            _cache.SetTrending(user, old, false);
        }

        _cacheNow = _cacheNow.AddHours(24);
        if (personal)
        {
            _cache.DeferPersonal(user, TimeSpan.FromSeconds(30), SourceIdentity());
        }
        else
        {
            _cache.MarkTrendingFailed(TimeSpan.FromSeconds(30), deferred: true);
        }
        var filters = 0;
        _discovery.Setup(value => value.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult snapshot) =>
        {
            if (++filters == 2)
            {
                if (personal)
                {
                    _cache.InvalidatePersonal(user);
                }
                else
                {
                    _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 22, MediaType = "movie" }]);
                }
            }

            return snapshot;
        });
        var service = CreateService(() => new DateTimeOffset(_cacheNow));
        Assert.Null(personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken));
        Assert.Equal(2, filters);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task AnUnlinkedRecipientGetsColdAndWarmGlobalTrendingWithoutBorrowingTheAdminBearer()
    {
        var admin = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        _officialPlugin.Setup(value => value.TryGetToken(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()))
            .Returns((Guid user, DateTimeOffset _) => user == admin
                ? new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("synthetic-admin-token", FarFuture)
                : null);
        _officialPlugin.Setup(value => value.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns([admin]);
        Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? absent = null;
        _officialPlugin.Setup(value => value.TryReadToken(recipient, It.IsAny<DateTimeOffset>(), out absent)).Returns(true);
        var requests = new List<(string Path, string? ApiKey, string? Authorization)>();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                requests.Add((path, request.Headers.GetValues("trakt-api-key").Single(), request.Headers.Authorization?.ToString()));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(path.Contains("movies", StringComparison.Ordinal) ? TrendingMoviesJson : TrendingShowsJson) };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        var scored = Scored(recipient, (33, "movie", "Recipient eligible trending movie"));
        scored.GeneratedAt = _cacheNow;
        scored.ActualPosterSkipCertificateValidation = false;
        scored.Recommendations[0].PosterPath = "/global.jpg";
        scored.Recommendations[0].IsPersonalized = false;
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(recipient, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(scored);
        var service = CreateServiceWithFactory(factory.Object, () => new DateTimeOffset(_cacheNow));
        Assert.NotNull(_officialPlugin.Object.TryGetToken(admin, new DateTimeOffset(_cacheNow)));
        Assert.Null(await service.GetPersonalAsync(recipient, TestContext.Current.CancellationToken));
        Assert.Empty(requests);
        var cold = await service.GetTrendingAsync(recipient, TestContext.Current.CancellationToken);
        var warm = await service.GetTrendingAsync(recipient, TestContext.Current.CancellationToken);
        Assert.Equal(recipient, cold!.UserId);
        Assert.Equal(recipient, warm!.UserId);
        Assert.Equal(33, Assert.Single(cold.Recommendations).TmdbId);
        Assert.Equal(33, Assert.Single(warm.Recommendations).TmdbId);
        Assert.Equal(new[] { "/movies/trending", "/shows/trending" }, requests.Select(request => request.Path));
        Assert.All(requests, request =>
        {
            Assert.Equal(Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader.OfficialTraktClientId, request.ApiKey);
            Assert.Null(request.Authorization);
        });
        _officialPlugin.Verify(value => value.TryGetToken(recipient, It.IsAny<DateTimeOffset>()), Times.Once);
        _officialPlugin.Verify(value => value.TryGetToken(admin, It.IsAny<DateTimeOffset>()), Times.Once);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(recipient, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(admin, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.NotNull(_cache.GetTrending(recipient, TimeSpan.FromHours(12)));
        Assert.Null(_cache.GetTrending(admin, TimeSpan.FromHours(12)));
        Assert.Null(_cache.GetPersonal(recipient, TimeSpan.FromHours(12)));
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 5)]
    public async Task WarmPersonalServingReadsOneAuthoritativeSourceAtEachBoundary(bool hydrate, int expectedReads)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Prediction"));
        if (!hydrate) prediction.Recommendations[0].PosterPath = "/strict.jpg";
        _cache.SetPersonalWithLease(user, prediction, SourceIdentity(), false);
        _discovery.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, DiscoveryResult copy, CancellationToken token) =>
            {
                copy.Recommendations[0].PosterPath = "/strict.jpg";
                copy.ActualPosterSkipCertificateValidation = false;
                return copy;
            });
        var response = await CreateService().GetPersonalAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal("/strict.jpg", response!.Recommendations[0].PosterPath);
        _officialPlugin.Verify(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>()), Times.Exactly(expectedReads));
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("movie-error", false)]
    [InlineData("movie-error", true)]
    [InlineData("show-error", false)]
    [InlineData("show-error", true)]
    [InlineData("empty", false)]
    [InlineData("empty", true)]
    [InlineData("transport", false)]
    [InlineData("transport", true)]
    [InlineData("mapping-fault", false)]
    [InlineData("mapping-fault", true)]
    [InlineData("source-disabled", true)]
    public async Task TrendingBackoffCanOnlyBePublishedByTheCurrentRawOwner(string boundary, bool revoked)
    {
        var user = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var oldCalls = boundary is "show-error" or "empty" ? 2 : 1;
        var blockedCall = boundary == "show-error" ? 2 : 1;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage request, CancellationToken token) =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call == blockedCall)
                {
                    entered.TrySetResult();
                    await release.Task;
                }

                return CreateTrendingBackoffResponse(request, boundary, call, oldCalls, blockedCall);
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(Scored(user, (33, "movie", "Current")));
        var service = CreateServiceWithFactory(factory.Object);
        var pending = service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Exception? failure = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (boundary == "source-disabled") Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
            else if (revoked) _cache.InvalidateTrendingPool();
            release.TrySetResult();
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(!revoked, _cache.IsTrendingBackoffActive());
            Assert.Equal(oldCalls, calls);
            if (revoked)
            {
                Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
                Assert.NotNull(await service.GetTrendingAsync(user, TestContext.Current.CancellationToken));
                Assert.Equal(oldCalls + 2, calls);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            release.TrySetResult();
            await DrainStartedTasksAsync(failure, pending);
        }
    }

    private static HttpResponseMessage CreateTrendingBackoffResponse(HttpRequestMessage request, string boundary, int call, int oldCalls, int blockedCall)
    {
        if (call <= oldCalls && boundary == "transport")
        {
            throw new HttpRequestException("synthetic transport failure");
        }

        var failed = call <= oldCalls && boundary != "empty" && call == blockedCall;
        if (boundary == "mapping-fault") failed = false;
        var body = request.RequestUri!.AbsolutePath.Contains("movies", StringComparison.Ordinal) ? TrendingMoviesJson : TrendingShowsJson;
        if (call <= oldCalls && boundary == "empty")
        {
            body = "[]";
        }
        else if (call <= oldCalls && boundary == "mapping-fault")
        {
            body = "[null]";
        }

        return new HttpResponseMessage(failed ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    [Fact]
    public async Task InconclusiveTransitionReadPreservesTheExistingCooldown()
    {
        var user = Guid.NewGuid();
        _cache.MarkPersonalFailed(user, TimeSpan.FromMinutes(5), SourceIdentity());
        _officialPlugin.SetupSequence(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture))
            .Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
        Assert.Null(await CreateService().GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.True(_cache.IsPersonalBackoffActive(user));
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task InconclusiveEntryReadPreservesTheExistingCooldown()
    {
        var user = Guid.NewGuid();
        _cache.MarkPersonalFailed(user, TimeSpan.FromMinutes(5), SourceIdentity());
        _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
        Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? absent = null;
        _officialPlugin.Setup(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out absent)).Returns(false);
        Assert.Null(await CreateService().GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.True(_cache.IsPersonalBackoffActive(user));
        _officialPlugin.Verify(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>()), Times.Once);
        _officialPlugin.Verify(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out absent), Times.Once);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InconclusiveLinkReadPreservesPredictionAndCooldownButConfirmedUnlinkClearsBoth(bool complete)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Prediction"));
        _cache.SetPersonalWithLease(user, prediction, SourceIdentity());
        _cache.MarkPersonalFailed(user, TimeSpan.FromMinutes(5), SourceIdentity());
        _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
        Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? token = null;
        _officialPlugin.Setup(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out token)).Returns(complete);
        Assert.Null(await CreateService().GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.Equal(!complete, _cache.IsPersonalBackoffActive(user));
        Assert.Equal(!complete, _cache.GetPersonal(user, TimeSpan.FromHours(12)) is not null);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ARealLockedOfficialInventoryAfterTheLinkCheckPreservesCooldownWithoutServingOrFetching()
    {
        var user = Guid.NewGuid();
        var directory = System.IO.Path.Join(System.IO.Path.GetTempPath(), "opencode", "review89-trakt-" + Guid.NewGuid().ToString("N"));
        using var locked = new ExclusiveInventoryLock();
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            var path = System.IO.Path.Join(directory, "Trakt.xml");
            await System.IO.File.WriteAllTextAsync(path, $"<PluginConfiguration><TraktUsers><TraktUser><AccessToken>synthetic</AccessToken><LinkedMbUserId>{user}</LinkedMbUserId><AccessTokenExpiration>2099-01-01T00:00:00Z</AccessTokenExpiration></TraktUser></TraktUsers></PluginConfiguration>", TestContext.Current.CancellationToken);
            var reader = new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader(() => true, path, _pluginLog, NullLogger<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader>.Instance);
            var reads = 0;
            var observedTokens = new List<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?>();
            _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns((Guid owner, DateTimeOffset now) =>
            {
                var token = reader.TryGetToken(owner, now);
                observedTokens.Add(token);
                if (Interlocked.Increment(ref reads) == 1) locked.Open(path);
                return token;
            });
            Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? unused = null;
            _officialPlugin.Setup(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out unused))
                .Returns((Guid owner, DateTimeOffset now, out Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? token) => reader.TryReadToken(owner, now, out token));
            _cache.MarkPersonalFailed(user, TimeSpan.FromMinutes(5), SourceIdentity("synthetic"));
            Assert.Null(await CreateService().GetPersonalAsync(user, TestContext.Current.CancellationToken));
            Assert.Equal(2, observedTokens.Count);
            Assert.Equal("synthetic", Assert.IsType<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken>(observedTokens[0]).AccessToken);
            Assert.Null(observedTokens[1]);
            Assert.True(locked.IsOpen);
            Assert.True(_cache.IsPersonalBackoffActive(user));
            _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        }
        finally
        {
            locked.Dispose();
            System.IO.Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ExclusiveInventoryLock : IDisposable
    {
        private System.IO.FileStream? _stream;

        internal bool IsOpen => _stream is not null;

        internal void Open(string path)
            => _stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None);

        public void Dispose()
        {
            _stream?.Dispose();
            _stream = null;
        }
    }

    [Theory]
    [InlineData("unlinked")]
    [InlineData("inconclusive")]
    [InlineData("linked")]
    [InlineData("changed")]
    public async Task WarmPersonalFinalBoundaryRechecksTheActualOfficialCredential(string transition)
    {
        var user = Guid.NewGuid();
        var directory = System.IO.Path.Join(System.IO.Path.GetTempPath(), "opencode", "review136-trakt-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            var path = System.IO.Path.Join(directory, "Trakt.xml");
            var linkedXml = $"<PluginConfiguration><TraktUsers><TraktUser><AccessToken>synthetic</AccessToken><LinkedMbUserId>{user}</LinkedMbUserId><AccessTokenExpiration>2099-01-01T00:00:00Z</AccessTokenExpiration></TraktUser></TraktUsers></PluginConfiguration>";
            await System.IO.File.WriteAllTextAsync(path, linkedXml, TestContext.Current.CancellationToken);
            var reader = new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader(() => true, path, _pluginLog, NullLogger<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader>.Instance);
            var filters = 0;
            var transitioned = false;
            _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns((Guid owner, DateTimeOffset now) =>
            {
                var token = reader.TryGetToken(owner, now);
                if (filters == 2 && !transitioned)
                {
                    transitioned = true;
                    var xml = transition switch
                    {
                        "unlinked" => "<PluginConfiguration><TraktUsers/></PluginConfiguration>",
                        "inconclusive" => linkedXml.Replace("AccessTokenExpiration", "ExpiresAt", StringComparison.Ordinal),
                        "changed" => linkedXml.Replace("synthetic", "replacement", StringComparison.Ordinal),
                        _ => linkedXml,
                    };
                    System.IO.File.WriteAllText(path, xml);
                }

                return token;
            });
            Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? unused = null;
            _officialPlugin.Setup(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out unused))
                .Returns((Guid owner, DateTimeOffset now, out Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? token) => reader.TryReadToken(owner, now, out token));
            var prediction = Scored(user, (11, "movie", "Prediction"));
            prediction.Recommendations[0].PosterPath = "/strict.jpg";
            prediction.ActualPosterSkipCertificateValidation = false;
            var before = _cache.SetPersonalWithLease(user, prediction, SourceIdentity("synthetic"), false);
            _cache.MarkPersonalFailed(user, TimeSpan.FromMinutes(5), SourceIdentity("synthetic"));
            _cacheNow = _cacheNow.AddMinutes(2);
            _discovery.Setup(value => value.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) =>
            {
                filters++;
                return result;
            });
            var response = await CreateService().GetPersonalAsync(user, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(transitioned);
            Assert.Equal(transition == "linked", response is not null);
            if (transition == "unlinked")
            {
                Assert.Null(_cache.GetPersonal(user, TimeSpan.FromHours(12)));
                Assert.False(_cache.IsPersonalBackoffActive(user));
            }
            else
            {
                Assert.Equal(before.EntryId, _cache.GetPredictionLease(user, true, TimeSpan.FromHours(12))!.EntryId);
                _cacheNow = _cacheNow.AddMinutes(3).AddTicks(-1);
                Assert.True(_cache.IsPersonalBackoffActive(user));
                _cacheNow = _cacheNow.AddTicks(1);
                Assert.False(_cache.IsPersonalBackoffActive(user));
            }

            _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        }
        finally
        {
            System.IO.Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScorerReturningInsecureImagesIntoCurrentStrictPolicyPublishesAPosterlessStrictLease(bool personal)
    {
        var user = Guid.NewGuid();
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = true;
        var prediction = Scored(user, (11, "movie", "Prediction"));
        prediction.ActualPosterSkipCertificateValidation = true;
        prediction.Recommendations[0].PosterPath = "/insecure-acquisition.jpg";
        _responses.Enqueue((HttpStatusCode.OK, personal ? MoviesJson : TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, personal ? ShowsJson : TrendingShowsJson));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = false;
            return prediction;
        });
        TraktCacheService.PredictionLease? published = null;
        _discovery.Setup(value => value.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) =>
        {
            published ??= _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12));
            return result;
        });
        var service = CreateService();
        var response = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.NotNull(published);
        Assert.Equal(false, published.PosterPolicy);
        Assert.Null(published.Result.Recommendations[0].PosterPath);
        Assert.Null(response!.Recommendations[0].PosterPath);
        var cached = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        Assert.Equal(false, cached.PosterPolicy);
        Assert.Null(cached.Result.Recommendations[0].PosterPath);
        Assert.Equal(prediction.GeneratedAt, cached.Result.GeneratedAt);
        Assert.Equal(prediction.Recommendations[0].Score, cached.Result.Recommendations[0].Score);
        Assert.Equal("/insecure-acquisition.jpg", prediction.Recommendations[0].PosterPath);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, null)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ScorerPosterPolicyUsesActualAcquisitionRatherThanTheTraktStartSample(bool personal, bool? actualPolicy)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Prediction"));
        prediction.Recommendations[0].PosterPath = "/acquired.jpg";
        prediction.ActualPosterSkipCertificateValidation = actualPolicy;
        var configuredPolicy = personal;
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = configuredPolicy;
        _responses.Enqueue((HttpStatusCode.OK, personal ? MoviesJson : TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, personal ? ShowsJson : TrendingShowsJson));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = !configuredPolicy;
                Plugin.Instance.Configuration.SeerrSkipCertificateValidation = configuredPolicy;
                return prediction;
            });
        var service = CreateService();
        var response = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.NotNull(response);
        var expectedPoster = actualPolicy == configuredPolicy ? "/acquired.jpg" : null;
        Assert.Equal(expectedPoster, response.Recommendations[0].PosterPath);
        var cached = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        Assert.Equal(expectedPoster, cached.Result.Recommendations[0].PosterPath);
        Assert.Equal(prediction.Recommendations[0].Score, cached.Result.Recommendations[0].Score);
        Assert.Equal(prediction.GeneratedAt, cached.Result.GeneratedAt);
        Assert.Equal("/acquired.jpg", prediction.Recommendations[0].PosterPath);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, null)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task WarmPosterHydrationRequiresTheActualAcquisitionPolicy(bool personal, bool? actualPolicy)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Prediction"));
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = personal;
        if (personal) _cache.SetPersonalWithLease(user, prediction, SourceIdentity(), personal);
        else _cache.SetTrending(user, prediction, personal);
        var before = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        _discovery.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, DiscoveryResult copy, CancellationToken token) =>
            {
                copy.Recommendations[0].PosterPath = "/acquired.jpg";
                copy.ActualPosterSkipCertificateValidation = actualPolicy;
                return copy;
            });
        var service = CreateService();
        var response = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        var expectedPoster = actualPolicy == personal ? "/acquired.jpg" : null;
        Assert.Equal(expectedPoster, response!.Recommendations[0].PosterPath);
        var after = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        Assert.Equal(before.EntryId, after.EntryId);
        Assert.Equal(before.Result.GeneratedAt, after.Result.GeneratedAt);
        Assert.Equal(expectedPoster, after.Result.Recommendations[0].PosterPath);
        Assert.Equal(prediction.Recommendations[0].Score, after.Result.Recommendations[0].Score);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderCredentialSnapshotCannotRevokeANewerFlightOrCooldown(bool pendingFlight)
    {
        var user = Guid.NewGuid();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSnapshot = new ManualResetEventSlim();
        var reads = 0;
        _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns(() =>
        {
            var read = Interlocked.Increment(ref reads);
            if (read == 1)
            {
                observed.TrySetResult();
                Assert.True(releaseSnapshot.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                return new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("older-token", FarFuture);
            }

            return new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("newer-token", FarFuture);
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage request, CancellationToken token) =>
            {
                var call = Interlocked.Increment(ref calls);
                entered.TrySetResult();
                if (pendingFlight && call == 1) await releaseHttp.Task.WaitAsync(token);
                return new HttpResponseMessage(pendingFlight ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
                { Content = new StringContent(call == 1 ? MoviesJson : ShowsJson) };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        var prediction = Scored(user, (11, "movie", "New owner"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(prediction);
        var service = CreateServiceWithFactory(factory.Object);
        var older = Task.Run(() => service.GetPersonalAsync(user, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Task<DiscoveryResult?>? newer = null;
        Exception? failure = null;
        try
        {
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            newer = service.GetPersonalAsync(user, TestContext.Current.CancellationToken);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (!pendingFlight) Assert.Null(await newer);
            releaseSnapshot.Set();
            Assert.Null(await older.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (pendingFlight) Assert.False(newer.IsCompleted);
            else Assert.True(_cache.IsPersonalBackoffActive(user));
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            releaseSnapshot.Set();
            releaseHttp.TrySetResult();
            await DrainStartedTasksAsync(failure, older, newer);
        }

        if (pendingFlight) Assert.Same(prediction, await newer!);
        Assert.Equal(pendingFlight ? 2 : 1, calls);
        Assert.Equal(0, _cache.CaptureStatistics().ActivePersonalReservations);
    }

    [Theory]
    [InlineData(false, "cold")]
    [InlineData(false, "raw")]
    [InlineData(false, "poster")]
    [InlineData(true, "cold")]
    [InlineData(true, "poster")]
    public async Task PreCancelledCallDoesNotStartProviderScoringOrPosterWork(bool personal, string warmth)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Prediction"));
        if (warmth == "raw") _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" }]);
        if (warmth == "poster")
        {
            if (personal) _cache.SetPersonalWithLease(user, prediction, SourceIdentity());
            else _cache.SetTrending(user, prediction);
        }

        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(prediction);
        _discovery.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>())).ReturnsAsync(prediction);
        var service = CreateService();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => personal ? service.GetPersonalAsync(user, cancelled.Token) : service.GetTrendingAsync(user, cancelled.Token));
        Assert.Equal(2, _responses.Count);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        _discovery.Verify(value => value.HydratePosterPathsAsync(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, _cache.CaptureStatistics().ActivePersonalReservations);
        Assert.Equal(0, _cache.CaptureStatistics().BackoffEntries);
    }

    [Theory]
    [InlineData("personal")]
    [InlineData("trending")]
    [InlineData("refresh")]
    [InlineData("linked")]
    public async Task PreCancelledPublicEntryPreservesWarmCachesWhenSourcingIsDisabled(string entry)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Prediction"));
        _cache.SetPersonal(user, prediction);
        _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11 }]);
        _cache.SetTrending(user, prediction);
        Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        var service = CreateService();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (entry == "personal") await service.GetPersonalAsync(user, cancelled.Token);
            else if (entry == "trending") await service.GetTrendingAsync(user, cancelled.Token);
            else if (entry == "refresh") await service.RefreshAllAsync(cancelled.Token);
            else await service.IsLinkedForAsync(user, cancelled.Token);
        });
        Assert.Same(prediction, _cache.GetPersonal(user, TimeSpan.FromHours(12)));
        Assert.Same(prediction, _cache.GetTrending(user, TimeSpan.FromHours(12)));
        Assert.NotNull(_cache.GetTrendingPool(TimeSpan.FromHours(12)));
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrendingSharedOwnerSurvivesOneCancelledCallerAndPublishesWithoutRefetch(bool holdScoring)
    {
        var user = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var httpCalls = 0;
        CancellationToken ownerToken = default;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage request, CancellationToken token) =>
            {
                var call = Interlocked.Increment(ref httpCalls);
                if (!holdScoring && call == 1)
                {
                    ownerToken = token;
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(call == 1 ? TrendingMoviesJson : TrendingShowsJson) };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        var prediction = Scored(user, (11, "movie", "Prediction"));
        prediction.Recommendations[0].PosterPath = "/existing.jpg";
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, IReadOnlyList<ExternalDiscoveryCandidate> pool, CancellationToken token) =>
            {
                if (holdScoring)
                {
                    ownerToken = token;
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }

                return prediction;
            });
        var service = CreateServiceWithFactory(factory.Object);
        using var cancellation = new CancellationTokenSource();
        Task<DiscoveryResult?>? cancelled = null;
        Task<DiscoveryResult?>? survivor = null;
        Exception? failure = null;
        try
        {
            cancelled = service.GetTrendingAsync(user, cancellation.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            survivor = service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
            Assert.False(ownerToken.IsCancellationRequested);
            Assert.False(survivor.IsCompleted);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            release.TrySetResult();
            await DrainStartedTasksAsync(failure, cancelled, survivor);
        }

        Assert.NotNull(survivor);
        Assert.NotNull(await survivor.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.NotNull(await service.GetTrendingAsync(user, TestContext.Current.CancellationToken));
        Assert.Equal(2, httpCalls);
        Assert.Same(prediction, _cache.GetTrending(user, TimeSpan.FromHours(12)));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(0, _cache.CaptureStatistics().ActivePersonalReservations);
    }

    private static async Task DrainStartedTasksAsync(Exception? failure, params Task?[] tasks)
    {
        Exception? cleanupFailure = null;
        foreach (var task in tasks)
        {
            if (task is null) continue;
            var completion = task.ContinueWith(completed => completed.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                var aggregate = await completion.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                if (aggregate is not null && cleanupFailure is null) cleanupFailure = aggregate.InnerException ?? aggregate;
            }
            catch (TimeoutException exception)
            {
                cleanupFailure ??= exception;
            }
        }

        if (failure is null && cleanupFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
    }

    [Fact]
    public async Task CancellationDuringReadOnlyPersonalResolutionDoesNotRebindTheWarmPrediction()
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Prediction"));
        _cache.SetPersonalWithLease(user, prediction, SourceIdentity("previous"));
        using var cancellation = new CancellationTokenSource();
        var resolutions = 0;
        _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>()))
            .Returns(() =>
            {
                if (++resolutions == 2) cancellation.Cancel();
                return new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture);
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService().GetPersonalAsync(user, cancellation.Token));
        Assert.Same(prediction, _cache.GetPersonal(user, TimeSpan.FromHours(12)));
        Assert.Equal(0, _cache.CaptureStatistics().ActivePersonalReservations);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyHydrationContractCannotInventCertificatePolicyForAnUnpinnedProvider(bool changesDuringHydration)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Prediction"));
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = changesDuringHydration;
        var provider = new Mock<ISeerrDiscoveryService> { CallBase = true };
        provider.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = false;
            var hydrated = prediction.Clone();
            hydrated.Recommendations[0].PosterPath = "/insecure.jpg";
            return hydrated;
        });
        var response = await provider.Object.HydratePosterPathsAsync(user, prediction, true, TestContext.Current.CancellationToken);
        Assert.Null(response.Recommendations[0].PosterPath);
        Assert.NotSame(prediction, response);
        Assert.Equal(prediction.ActualPosterSkipCertificateValidation, response.ActualPosterSkipCertificateValidation);
        provider.Verify(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedInsecurePostersAreDiscardedWhenCertificateValidationIsEnabledWithoutRefetching(bool personal)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Same ranking"));
        prediction.Recommendations[0].PosterPath = "/insecure.jpg";
        prediction.ActualPosterSkipCertificateValidation = true;
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = true;
        if (personal) _cache.SetPersonalWithLease(user, prediction, SourceIdentity(), true);
        else _cache.SetTrending(user, prediction, true);
        var originalLease = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        var service = CreateService();
        var first = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal("/insecure.jpg", first!.Recommendations[0].PosterPath);
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = false;
        var current = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        var currentLease = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        Assert.Null(current!.Recommendations[0].PosterPath);
        Assert.Equal(prediction.Recommendations[0].Score, current.Recommendations[0].Score);
        Assert.Equal(originalLease.EntryId, currentLease.EntryId);
        Assert.Equal(originalLease.ProducerIdentity, currentLease.ProducerIdentity);
        Assert.False(currentLease.PosterPolicy);
        Assert.Equal("/insecure.jpg", prediction.Recommendations[0].PosterPath);
        _factory.Verify(value => value.CreateClient("Trakt"), Times.Never);
        _discovery.Verify(value => value.HydratePosterPathsAsync(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingInsecurePosterCompletionCannotPublishAfterCertificateValidationIsEnabled(bool personal)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Same ranking"));
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = true;
        if (personal) _cache.SetPersonalWithLease(user, prediction, SourceIdentity(), true);
        else _cache.SetTrending(user, prediction, true);
        var originalLease = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid owner, DiscoveryResult copy, CancellationToken token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                copy.Recommendations[0].PosterPath = "/insecure-late.jpg";
                copy.ActualPosterSkipCertificateValidation = true;
                return copy;
            });
        var service = CreateService();
        var pending = personal ? service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = false;
        release.TrySetResult();
        var served = await pending.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var currentLease = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        Assert.Null(served!.Recommendations[0].PosterPath);
        Assert.Null(currentLease.Result.Recommendations[0].PosterPath);
        Assert.Equal(originalLease.EntryId, currentLease.EntryId);
        Assert.Equal(originalLease.ProducerIdentity, currentLease.ProducerIdentity);
        Assert.False(currentLease.PosterPolicy);
        _discovery.Verify(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), true, It.IsAny<CancellationToken>()), Times.Once);
        _factory.Verify(value => value.CreateClient("Trakt"), Times.Never);
    }

    [Theory]
    [InlineData("official-tok", false)]
    [InlineData("account-b-token", true)]
    [InlineData("same-account-renewed-token", true)]
    public async Task WarmResultIsBoundToItsProducingCredentialBeforeCacheLookup(string nextToken, bool refetch)
    {
        var user = Guid.NewGuid();
        var old = Scored(user, (11, "movie", "Account A"));
        var current = Scored(user, (22, "movie", "Current credential"));
        _responses.Enqueue((HttpStatusCode.OK, "[{\"ids\":{\"tmdb\":11}}]"));
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(old);
        var service = CreateService();
        Assert.Same(old, await service.GetPersonalAsync(user, TestContext.Current.CancellationToken));
        _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken(nextToken, FarFuture));
        if (refetch)
        {
            _responses.Enqueue((HttpStatusCode.OK, "[{\"ids\":{\"tmdb\":22}}]"));
            _responses.Enqueue((HttpStatusCode.OK, "[]"));
        }

        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(current);
        var served = await service.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal(refetch ? 22 : 11, Assert.Single(served!.Recommendations).TmdbId);
        Assert.Empty(_responses);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Exactly(refetch ? 2 : 1));
    }

    [Fact]
    public async Task FailureBackoffFromAccountACannotSuppressAccountB()
    {
        var user = Guid.NewGuid();
        _responses.Enqueue((HttpStatusCode.Unauthorized, "{}"));
        var service = CreateService();
        Assert.Null(await service.GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.True(_cache.IsPersonalBackoffActive(user));
        _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("account-b-token", FarFuture));
        _responses.Enqueue((HttpStatusCode.OK, "[{\"ids\":{\"tmdb\":22}}]"));
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        var current = Scored(user, (22, "movie", "Account B"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(current);
        Assert.NotNull(await service.GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.False(_cache.IsPersonalBackoffActive(user));
        Assert.Empty(_responses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiryDuringFinalConsumedFilterCannotReturnAnOldWarmPrediction(bool personal)
    {
        var user = Guid.NewGuid();
        var old = Scored(user, (11, "movie", "Expired"));
        old.Recommendations[0].PosterPath = "/already.jpg";
        if (personal) _cache.SetPersonalWithLease(user, old, SourceIdentity(), false);
        else _cache.SetTrending(user, old, false);
        var filters = 0;
        _discovery.Setup(value => value.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid owner, DiscoveryResult result) =>
        {
            if (++filters == 2) _cacheNow = _cacheNow.AddHours(13);
            return result;
        });
        var service = CreateService();
        var served = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.Null(served);
        Assert.Equal(2, filters);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DroppedMovieRanksCannotCollideWithShowsInConcatenatedSourceOrder(bool trending)
    {
        var user = Guid.Parse("00000000-0000-0000-0000-000000000001");
        const string movies = "[{\"ids\":{}},{\"ids\":{}},{\"title\":\"Movie\",\"ids\":{\"tmdb\":10}}]";
        const string shows = "[{\"title\":\"Show\",\"ids\":{\"tmdb\":20}}]";
        _responses.Enqueue((HttpStatusCode.OK, trending ? "[{\"movie\":{\"ids\":{}}},{\"movie\":{\"ids\":{}}},{\"movie\":{\"ids\":{\"tmdb\":10}}}]" : movies));
        _responses.Enqueue((HttpStatusCode.OK, trending ? "[{\"show\":{\"ids\":{\"tmdb\":20}}}]" : shows));
        IReadOnlyList<ExternalDiscoveryCandidate>? captured = null;
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Callback((Guid owner, IReadOnlyList<ExternalDiscoveryCandidate> candidates, CancellationToken token) => captured = candidates)
            .ReturnsAsync(Scored(user, (10, "movie", "Movie"), (20, "tv", "Show")));
        var service = CreateService();
        if (trending) await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        else await service.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        Assert.NotNull(captured);
        Assert.Equal(new int?[] { 2, 3 }, captured.Select(candidate => candidate.SourceRank));
        Assert.All(captured, candidate => Assert.Equal(trending ? PredictionOrigin.TraktTrending : PredictionOrigin.TraktPersonal, candidate.PredictionOrigin));
        Assert.Equal(new[] { 10, 20 }, captured.OrderBy(candidate => candidate.SourceRank).Select(candidate => candidate.TmdbId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmScoredPosters_RecoverWithoutRescoringAndSkipFurtherLookups(bool personal)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "Cached title"));
        prediction.Recommendations[0].Score = 0.7;
        if (personal) _cache.SetPersonalWithLease(user, prediction, SourceIdentity(), false);
        else _cache.SetTrending(user, prediction, false);
        _discovery.Setup(value => value.MaxVisiblePerUser).Returns(10);
        _discovery.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, DiscoveryResult copy, CancellationToken token) =>
            {
                copy.Recommendations[0].PosterPath = "/recovered.jpg";
                return copy;
            });
        var service = CreateService();
        var first = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        var second = personal ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal("/recovered.jpg", first!.Recommendations[0].PosterPath);
        Assert.Equal("/recovered.jpg", second!.Recommendations[0].PosterPath);
        Assert.Equal(prediction.GeneratedAt, first.GeneratedAt);
        Assert.Equal(0.7, first.Recommendations[0].Score);
        Assert.Null(prediction.Recommendations[0].PosterPath);
        _discovery.Verify(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()), Times.Once);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmPosterRetryAfterCooldownKeepsPredictionIdentityAcrossPartialHydration(bool personal)
    {
        var user = Guid.NewGuid();
        var prediction = Scored(user, (11, "movie", "First"), (12, "movie", "Still missing"));
        if (personal) _cache.SetPersonalWithLease(user, prediction, SourceIdentity(), false);
        else _cache.SetTrending(user, prediction, false);
        _discovery.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, DiscoveryResult copy, CancellationToken token) =>
            {
                copy.Recommendations[0].PosterPath = "/first.jpg";
                return copy;
            });
        var service = CreateService();
        var identity = _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = personal
                ? await service.GetPersonalAsync(user, TestContext.Current.CancellationToken)
                : await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
            Assert.NotNull(result);
            Assert.Equal(2, result.Recommendations.Count);
            Assert.Equal("/first.jpg", result.Recommendations[0].PosterPath);
            Assert.Null(result.Recommendations[1].PosterPath);
            Assert.Equal(prediction.GeneratedAt, result.GeneratedAt);
            Assert.Equal(identity.EntryId, _cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!.EntryId);
            _cacheNow = _cacheNow.AddSeconds(31);
        }

        _discovery.Verify(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WarmTrendingHydrationCannotServeAfterItsOlderRawPoolExpires()
    {
        var user = Guid.NewGuid();
        _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11 }]);
        _cacheNow = _cacheNow.AddHours(12).AddSeconds(-2);
        _cache.SetTrending(user, Scored(user, (11, "movie", "Fresh score on old pool")), false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid owner, DiscoveryResult copy, CancellationToken token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                copy.Recommendations[0].PosterPath = "/late.jpg";
                return copy;
            });
        var pending = CreateService().GetTrendingAsync(user, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        _cacheNow = _cacheNow.AddSeconds(3);
        release.TrySetResult();
        Assert.Null(await pending);
        Assert.Null(_cache.GetTrending(user, TimeSpan.FromHours(12)));
    }

    [Theory]
    [InlineData(true, "disabled")]
    [InlineData(false, "disabled")]
    [InlineData(true, "unlinked")]
    [InlineData(true, "relinked")]
    [InlineData(true, "newer-source")]
    [InlineData(true, "plugin-removed")]
    [InlineData(false, "plugin-removed")]
    [InlineData(true, "invalidated")]
    [InlineData(false, "invalidated")]
    [InlineData(true, "configuration-generation")]
    [InlineData(false, "configuration-generation")]
    [InlineData(true, "expired")]
    [InlineData(false, "expired")]
    [InlineData(true, "expired-replaced")]
    [InlineData(false, "expired-replaced")]
    public async Task WarmPosterAwait_RechecksCurrentSourceAndNeverReturnsRevokedOrReplacedPredictions(bool personal, string boundary)
    {
        var user = Guid.NewGuid();
        var old = Scored(user, (11, "movie", "Old source"));
        if (personal) _cache.SetPersonalWithLease(user, old, SourceIdentity(), false);
        else _cache.SetTrending(user, old, false);
        if (boundary is "expired" or "expired-replaced") _cacheNow = _cacheNow.AddHours(12).AddSeconds(-1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.HydratePosterPathsAsync(user, It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid owner, DiscoveryResult copy, CancellationToken token) =>
            {
                entered.TrySetResult();
                try
                {
                    await release.Task.WaitAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                    throw;
                }

                copy.Recommendations[0].PosterPath = "/old-source.jpg";
                return copy;
            });
        var service = CreateService();
        var pending = personal ? service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var newer = Scored(user, (22, "movie", "New source"));
        await ApplyWarmPosterBoundaryAsync(service, user, personal, boundary, newer, cancelled.Task);

        release.TrySetResult();
        Assert.Null(await pending);
        Assert.Same(boundary is "newer-source" or "expired-replaced" ? newer : null, personal ? _cache.GetPersonal(user, TimeSpan.FromHours(12)) : _cache.GetTrending(user, TimeSpan.FromHours(12)));
        Assert.Null(old.Recommendations[0].PosterPath);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task ApplyWarmPosterBoundaryAsync(TraktDiscoveryService service, Guid user, bool personal, string boundary, DiscoveryResult newer, Task cancelled)
    {
        switch (boundary)
        {
            case "disabled":
                Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
                break;
            case "unlinked":
                _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
                break;
            case "relinked":
            case "newer-source":
                _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("different-source-token", FarFuture));
                if (boundary == "newer-source") _cache.SetPersonalWithLease(user, newer, SourceIdentity("different-source-token"), false);
                break;
            case "plugin-removed":
                _officialPlugin.Setup(value => value.IsPresent()).Returns(false);
                break;
            case "invalidated":
                if (personal) service.InvalidatePersonal(user);
                else _cache.InvalidateTrendingPool();
                await cancelled.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                break;
            case "configuration-generation":
                ControllerTestFactory.ResetPluginConfiguration();
                Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
                break;
            case "expired":
                _cacheNow = _cacheNow.AddSeconds(2);
                break;
            case "expired-replaced":
                _cacheNow = _cacheNow.AddSeconds(2);
                if (personal) _cache.SetPersonalWithLease(user, newer, SourceIdentity(), false);
                else _cache.SetTrending(user, newer, false);
                break;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdScoringAwait_CannotPublishOrReturnAfterSourcingIsDisabled(bool personal)
    {
        var user = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(TestContext.Current.CancellationToken);
                return Scored(user, (11, "movie", "Revoked"));
            });
        if (personal) EnqueuePersonalPages();
        else _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11 }]);
        var service = CreateService();
        var pending = personal ? service.GetPersonalAsync(user, TestContext.Current.CancellationToken) : service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        release.TrySetResult();
        Assert.Null(await pending);
        Assert.Null(personal ? _cache.GetPersonal(user, TimeSpan.FromHours(12)) : _cache.GetTrending(user, TimeSpan.FromHours(12)));
    }

    private TraktDiscoveryService CreateServiceWithFactory(IHttpClientFactory factory)
        => CreateServiceWithFactory(factory, () => DateTimeOffset.Now);

    private TraktDiscoveryService CreateServiceWithFactory(IHttpClientFactory factory, Func<DateTimeOffset> now, TitleMetadataCache? metadataCache = null, TraktCacheService? cache = null)
        => new(
            factory,
            new TraktPersonalSourceService(_officialPlugin.Object, now),
            _discovery.Object,
            cache ?? _cache,
            _pluginLog,
            _userManager.Object,
            NullLogger<TraktDiscoveryService>.Instance)
        {
            UtcNow = now,
            MetadataCache = metadataCache,
        };

    [Theory]
    [InlineData("null")]
    [InlineData("too-many-rows")]
    public async Task AProviderSchemaFailureCannotPublishAPartialPersonalPopulationOrRevokeTheOfficialLink(string boundary)
    {
        var owner = Guid.NewGuid();
        var body = boundary == "null" ? "null" : "[" + string.Join(',', Enumerable.Repeat("{\"ids\":{\"tmdb\":11}}", 21)) + "]";
        _responses.Enqueue((HttpStatusCode.OK, body));
        var service = CreateService();
        Assert.Null(await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken));
        Assert.Null(_cache.GetPersonal(owner, TimeSpan.FromHours(12)));
        Assert.True(_cache.IsPersonalBackoffActive(owner));
        Assert.True(await service.IsLinkedForAsync(owner, TestContext.Current.CancellationToken));
        _factory.Verify(value => value.CreateClient("Trakt"), Times.Once);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(420)]
    public async Task LocalPersonalScoringDeferralUsesOnlyItsRetryAfterAndNeverProviderFailureBackoff(int? retrySeconds)
    {
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var owner = Guid.NewGuid();
        var startedAt = _cacheNow;
        var deferred = retrySeconds.HasValue
            ? new ProviderDeferredException(TimeSpan.FromSeconds(retrySeconds.Value), HttpStatusCode.ServiceUnavailable, "Local metadata capacity is unavailable.")
            : new ProviderDeferredException();
        var expected = Scored(owner, (11, "movie", "Recovered"));
        _discovery.SetupSequence(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(deferred).ReturnsAsync(expected);
        EnqueuePersonalPages();
        EnqueuePersonalPages();
        var service = CreateService(() => new DateTimeOffset(_cacheNow));
        var unavailable = await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true);
        if (deferred.RetryAfter > TimeSpan.Zero) AssertUnavailable(unavailable);
        else Assert.Null(unavailable);
        Assert.Null(_cache.GetPersonal(owner, TimeSpan.FromHours(12)));
        Assert.Equal(0, _cache.CaptureStatistics().ActivePersonalReservations);
        Assert.False(_cache.IsPersonalBackoffActive(Guid.NewGuid()));
        Assert.DoesNotContain(_pluginLog.GetEntries(source: "Trakt"), entry => entry.Level is "WARN" or "ERROR");
        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), entry => entry.Level == "DEBUG" && entry.Message.Contains("Personal discovery deferred", StringComparison.Ordinal));
        if (deferred.RetryAfter > TimeSpan.Zero)
        {
            _cacheNow = startedAt.Add(deferred.RetryAfter).AddTicks(-1);
            Assert.True(_cache.IsPersonalBackoffActive(owner));
            AssertUnavailable(await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true));
            _factory.Verify(value => value.CreateClient("Trakt"), Times.Exactly(2));
            _cacheNow = _cacheNow.AddTicks(1);
        }

        Assert.False(_cache.IsPersonalBackoffActive(owner));
        Assert.Same(expected, await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Same(expected, _cache.GetPersonal(owner, TimeSpan.FromHours(12)));
        Assert.Equal(0, _cache.CaptureStatistics().BackoffEntries);
        Assert.Equal(0, _cache.CaptureStatistics().ActivePersonalReservations);
        _factory.Verify(value => value.CreateClient("Trakt"), Times.Exactly(4));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Empty(_responses);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ALocalTraktTransportDeferralKeepsItsDeadlineInsteadOfBecomingAnHttpFailure(int retrySeconds)
    {
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var owner = Guid.NewGuid();
        var calls = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>()).ReturnsAsync(() =>
        {
            if (++calls == 1) throw new ProviderDeferredException(TimeSpan.FromSeconds(retrySeconds), HttpStatusCode.ServiceUnavailable, "Local provider request capacity is unavailable.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(calls == 2 ? MoviesJson : ShowsJson) };
        });
        using var client = new HttpClient(handler.Object);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(client);
        var expected = Scored(owner, (11, "movie", "Recovered"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(expected);
        var service = CreateServiceWithFactory(factory.Object, () => new DateTimeOffset(_cacheNow));
        var unavailable = await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true);
        if (retrySeconds > 0) AssertUnavailable(unavailable);
        else Assert.Null(unavailable);
        Assert.Equal(1, calls);
        Assert.DoesNotContain(_pluginLog.GetEntries(source: "Trakt"), entry => entry.Level is "WARN" or "ERROR");
        if (retrySeconds > 0)
        {
            _cacheNow = _cacheNow.AddSeconds(retrySeconds).AddTicks(-1);
            Assert.True(_cache.IsPersonalBackoffActive(owner));
            AssertUnavailable(await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true));
            Assert.Equal(1, calls);
            _cacheNow = _cacheNow.AddTicks(1);
        }

        Assert.False(_cache.IsPersonalBackoffActive(owner));
        Assert.Same(expected, await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Equal(3, calls);
        Assert.Equal(0, _cache.CaptureStatistics().ActivePersonalReservations);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("invalidate")]
    [InlineData("switch-off")]
    [InlineData("unlink")]
    public async Task AnInvalidatedPersonalFlightCannotWriteALateLocalDeferralAgainstTheOwner(string boundary)
    {
        var owner = Guid.NewGuid();
        var scoring = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).Returns(scoring.Task);
        EnqueuePersonalPages();
        var service = CreateService();
        var pending = service.GetPersonalAsync(owner, TestContext.Current.CancellationToken);
        try
        {
            Assert.False(pending.IsCompleted);
            switch (boundary)
            {
                case "invalidate": service.InvalidatePersonal(owner); break;
                case "switch-off": Plugin.Instance!.Configuration.TraktSourcingEnabled = false; break;
                case "unlink":
                    _officialPlugin.Setup(value => value.TryGetToken(owner, It.IsAny<DateTimeOffset>())).Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
                    Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? missing = null;
                    _officialPlugin.Setup(value => value.TryReadToken(owner, It.IsAny<DateTimeOffset>(), out missing)).Returns(true);
                    break;
            }

            if (boundary != "invalidate") Assert.Null(await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true));
            scoring.SetException(new ProviderDeferredException(TimeSpan.FromMinutes(10), HttpStatusCode.ServiceUnavailable, "Local scoring deferred after invalidation."));
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true));
            Assert.False(_cache.IsPersonalBackoffActive(owner));
            Assert.Null(_cache.GetPersonal(owner, TimeSpan.FromHours(12)));
            Assert.Equal(0, _cache.CaptureStatistics().ActivePersonalReservations);
            Assert.DoesNotContain(_pluginLog.GetEntries(source: "Trakt"), entry => entry.Level is "WARN" or "ERROR");
        }
        finally
        {
            scoring.TrySetException(new ProviderDeferredException());
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task ACancelledPersonalWaiterCannotStrandADeferredSharedFlightOrReleaseAnotherReservation()
    {
        var owner = Guid.NewGuid();
        var cache = new TraktCacheService(() => _cacheNow) { MaximumUserEntries = 2 };
        var otherReservation = cache.ReservePersonal(Guid.NewGuid())!.Value;
        var scoring = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).Returns(scoring.Task);
        EnqueuePersonalPages();
        var service = CreateServiceWithFactory(_factory.Object, () => new DateTimeOffset(_cacheNow), cache: cache);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var cancelled = service.GetPersonalAsync(owner, cancellation.Token);
        var surviving = service.GetPersonalAsync(owner, TestContext.Current.CancellationToken);
        try
        {
            await cancellation.CancelAsync().ConfigureAwait(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled).ConfigureAwait(true);
            Assert.False(surviving.IsCompleted);
            Assert.Equal(2, cache.CaptureStatistics().ActivePersonalReservations);
            scoring.SetException(new ProviderDeferredException(TimeSpan.FromSeconds(2), HttpStatusCode.ServiceUnavailable, "Local metadata deferred."));
            AssertUnavailable(await surviving.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true));
            Assert.Equal(1, cache.CaptureStatistics().ActivePersonalReservations);
            Assert.True(cache.IsPersonalBackoffActive(owner));
            _discovery.Verify(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
            _factory.Verify(value => value.CreateClient("Trakt"), Times.Exactly(2));
            _cacheNow = _cacheNow.AddSeconds(2);
            var expected = Scored(owner, (11, "movie", "Recovered"));
            _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(expected);
            EnqueuePersonalPages();
            Assert.Same(expected, await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true));
            Assert.Equal(1, cache.CaptureStatistics().ActivePersonalReservations);
        }
        finally
        {
            scoring.TrySetException(new ProviderDeferredException());
            await surviving.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true);
            cache.ReleasePersonal(otherReservation);
        }

        Assert.Equal(0, cache.CaptureStatistics().ActivePersonalReservations);
    }

    private void EnqueuePersonalPages()
    {
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
    }

    [Fact]
    public async Task PersonalCapacityExhaustionDefersBeforeHttpAndReleasesNoOtherUsersReservations()
    {
        var reservations = Enumerable.Range(0, 512).Select(_ => _cache.ReservePersonal(Guid.NewGuid())!.Value).ToArray();
        try
        {
            Assert.Null(await CreateService().GetPersonalAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
            Assert.Equal(512, _cache.CaptureStatistics().ActivePersonalReservations);
            Assert.Equal(1, _cache.CaptureStatistics().CapacityDeferrals);
            _factory.Verify(value => value.CreateClient("Trakt"), Times.Never);
            _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            foreach (var reservation in reservations) _cache.ReleasePersonal(reservation);
        }
    }

    [Fact]
    public async Task SharedProviderCooldownDegradesPersonalFetchingWithoutAnotherHttpAttemptOrAnOfficialTokenWrite()
    {
        using var coordinator = new ProviderRequestCoordinator(new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8)));
        var calls = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>()).ReturnsAsync(() =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return response;
        });
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "trakt") { InnerHandler = handler.Object });
        using (var request = new HttpRequestMessage(HttpMethod.Get, TraktApi.BaseUrl + "/recommendations/movies"))
        {
            request.Headers.Add("trakt-api-key", Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader.OfficialTraktClientId);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(client);
        var owner = Guid.NewGuid();
        var service = CreateServiceWithFactory(factory.Object);
        AssertUnavailable(await service.GetPersonalAsync(owner, TestContext.Current.CancellationToken));
        Assert.True(_cache.IsPersonalBackoffActive(owner));
        Assert.True(await service.IsLinkedForAsync(owner, TestContext.Current.CancellationToken));
        Assert.Equal(1, calls);
        Assert.Equal(1, coordinator.CaptureStatistics().DeferredRequests);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AFailedTrendingShowsPageNeverPublishesTheSuccessfullyFetchedMoviesPrefix()
    {
        _responses.Enqueue((HttpStatusCode.OK, TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.ServiceUnavailable, "{}"));
        Assert.Null(await CreateService().GetTrendingAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Null(_cache.GetLastGoodTrendingPool(TimeSpan.FromHours(12)));
        Assert.True(_cache.IsTrendingBackoffActive());
        Assert.Empty(_responses);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ATrendingMappingFaultRetainsTheLastGoodPredictionWithoutNewScoring()
    {
        var owner = Guid.NewGuid();
        var previous = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        _cache.SetTrendingPool(previous);
        _cache.SetTrending(owner, Scored(owner, (11, "movie", "last good")));
        _cache.RequestTrendingRefresh();
        _responses.Enqueue((HttpStatusCode.OK, "[null]"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(Scored(owner, (11, "movie", "last good")));
        var result = await CreateService().GetTrendingAsync(owner, TestContext.Current.CancellationToken);
        Assert.Equal(11, Assert.Single(result!.Recommendations).TmdbId);
        Assert.Same(previous, _cache.GetLastGoodTrendingPool(TimeSpan.FromHours(12)));
        Assert.True(_cache.IsTrendingBackoffActive());
        Assert.True(result.RefreshDeferred);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), entry => entry.Level == "WARN" && entry.Message.Contains("Trending refresh unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASharedTrendingFetchCannotRepopulateAPoolInvalidatedWhileItsHttpRequestWasPending()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage request, CancellationToken token) =>
            {
                var movies = request.RequestUri!.AbsolutePath.Contains("movies", StringComparison.Ordinal);
                if (movies) { started.TrySetResult(); await release.Task.WaitAsync(token); }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(movies ? TrendingMoviesJson : TrendingShowsJson) };
            });
        using var client = new HttpClient(handler.Object);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(client);
        var pending = CreateServiceWithFactory(factory.Object).GetTrendingAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            _cache.InvalidateTrendingPool();
            release.TrySetResult();
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Null(_cache.GetLastGoodTrendingPool(TimeSpan.FromHours(12)));
            _discovery.Verify(value => value.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task SynchronouslyCompletedTrendingScoringReleasesEveryOldPoolReferenceImmediately()
    {
        var owner = Guid.NewGuid();
        var sut = CreateService();
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid user, IReadOnlyList<ExternalDiscoveryCandidate> pool, CancellationToken _) => Task.FromResult<DiscoveryResult?>(Scored(user, (pool[0].TmdbId, "movie", "Current title"))));
        var flights = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<(Guid User, object Pool), Task<DiscoveryResult?>>>(
            typeof(TraktDiscoveryService).GetField("_inflightTrending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(sut));
        for (var id = 1; id <= 20; id++)
        {
            _cache.SetTrendingPool(new[] { new ExternalDiscoveryCandidate { TmdbId = id, MediaType = "movie" } });
            var result = await sut.GetTrendingAsync(owner, TestContext.Current.CancellationToken);
            Assert.Equal(id, Assert.Single(result!.Recommendations).TmdbId);
            Assert.Empty(flights);
        }

        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Exactly(20));
        Assert.Empty(_responses);
    }

    [Fact]
    public async Task ExistingPersonalFetchPublishesFullMetadataAndTvdbOnlyTitlesWithoutAdditionalRequests()
    {
        var user = Guid.NewGuid();
        var metadata = new TitleMetadataCache();
        var acquired = DateTimeOffset.UtcNow.AddHours(-1);
        var movieAcquired = acquired;
        var showAcquired = acquired.AddMinutes(1);
        _onResponse = body => acquired = body.Contains("\"tvdb\":22", StringComparison.Ordinal) ? showAcquired : movieAcquired;
        var sut = CreateServiceWithFactory(_factory.Object, () => acquired, metadata);
        IReadOnlyList<ExternalDiscoveryCandidate>? mapped = null;
        _responses.Enqueue((HttpStatusCode.OK, """[{"title":"Movie","genres":["animation"],"language":"ja","country":"jp","overview":"movie synopsis","ids":{"tmdb":11,"imdb":"tt123456"}}]"""));
        _responses.Enqueue((HttpStatusCode.OK, """[{"title":"Show","genres":["anime"],"language":"ja","country":"jp","ids":{"tvdb":22}}]"""));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, IReadOnlyList<ExternalDiscoveryCandidate> candidates, CancellationToken _) => mapped = candidates)
            .ReturnsAsync(Scored(user, (11, "movie", "Movie")));
        await sut.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        var config = Plugin.Instance!.Configuration;
        var movie = metadata.Get(config, 11, "movie")!;
        Assert.Equal(movieAcquired.UtcDateTime, movie.FetchedAtUtc);
        Assert.Equal(movieAcquired.UtcDateTime, Assert.Single(Assert.IsType<IReadOnlyList<ExternalDiscoveryCandidate>>(mapped, exactMatch: false)).TitleMetadata!.FetchedAtUtc);
        Assert.Equal("movie synopsis", movie.Overview);
        Assert.Equal("ja", movie.OriginalLanguage);
        Assert.Equal("tt123456", movie.ImdbId);
        var show = metadata.Get(config, 0, "tv", 22)!;
        Assert.Equal(showAcquired.UtcDateTime, show.FetchedAtUtc);
        Assert.Equal(0, show.TmdbId);
        Assert.Equal("anime", ContentDescriptor.Create([], [], show).Representation);
        Assert.Empty(_responses);
    }

    [Fact]
    public async Task NullPersonalRowsDoNotLoseValidMetadataOrTriggerFailureBackoff()
    {
        var user = Guid.NewGuid();
        var metadata = new TitleMetadataCache();
        var sut = CreateServiceWithFactory(_factory.Object, () => DateTimeOffset.UtcNow, metadata);
        _responses.Enqueue((HttpStatusCode.OK, """[null,{"title":"Movie","language":"ja","overview":"kept","ids":{"tmdb":11}}]"""));
        _responses.Enqueue((HttpStatusCode.OK, """[null,{"title":"Show","ids":{"tmdb":22}}]"""));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(user, (11, "movie", "Movie"), (22, "tv", "Show")));
        var result = await sut.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal(2, result!.Recommendations.Count);
        Assert.Equal("kept", metadata.Get(Plugin.Instance!.Configuration, 11, "movie")!.Overview);
        Assert.NotNull(metadata.Get(Plugin.Instance.Configuration, 22, "tv"));
        Assert.Empty(_responses);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user,
            It.Is<IReadOnlyList<ExternalDiscoveryCandidate>>(items => items.Count == 2), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static DiscoveryResult Scored(Guid userId, params (int TmdbId, string MediaType, string Title)[] items)
        => new()
        {
            UserId = userId,
            ActualPosterSkipCertificateValidation = false,
            Recommendations = items.Select(i => new DiscoveryRecommendation
            {
                TmdbId = i.TmdbId,
                MediaType = i.MediaType,
                Title = i.Title,
            }).ToList(),
        };

    private const string MoviesJson =
        """[{"title":"Alpha","year":2020,"overview":"o","rating":8.1,"ids":{"tmdb":11}},{"title":"NoId","year":2021,"ids":{}}]""";

    private const string ShowsJson =
        """[{"title":"Beta","year":2019,"ids":{"tmdb":22}}]""";

    private const string TrendingMoviesJson =
        """[{"watchers":5,"movie":{"title":"T1","year":2022,"ids":{"tmdb":33}}}]""";

    private const string TrendingShowsJson =
        """[{"watchers":7,"show":{"title":"T2","year":2023,"ids":{"tmdb":44}}}]""";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Ctor_NullDependency_Throws(int index)
    {
        var factory = new Mock<IHttpClientFactory>().Object;
        var sources = new Mock<ITraktPersonalSourceService>().Object;
        var discovery = new Mock<ISeerrDiscoveryService>().Object;
        var cache = new TraktCacheService();
        var pluginLog = TestMockFactory.CreatePluginLogService();
        var userManager = new Mock<IUserManager>().Object;
        var logger = NullLogger<TraktDiscoveryService>.Instance;

        Assert.Throws<ArgumentNullException>(() => index switch
        {
            0 => new TraktDiscoveryService(null!, sources, discovery, cache, pluginLog, userManager, logger),
            1 => new TraktDiscoveryService(factory, null!, discovery, cache, pluginLog, userManager, logger),
            2 => new TraktDiscoveryService(factory, sources, null!, cache, pluginLog, userManager, logger),
            3 => new TraktDiscoveryService(factory, sources, discovery, null!, pluginLog, userManager, logger),
            4 => new TraktDiscoveryService(factory, sources, discovery, cache, null!, userManager, logger),
            5 => new TraktDiscoveryService(factory, sources, discovery, cache, pluginLog, null!, logger),
            _ => new TraktDiscoveryService(factory, sources, discovery, cache, pluginLog, userManager, null!),
        });
    }

    [Fact]
    public async Task GetPersonal_Disabled_ReturnsNullWithoutFetch()
    {
        Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        var sut = CreateService();

        Assert.Null(await sut.GetPersonalAsync(Guid.NewGuid(), CancellationToken.None));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetPersonal_CacheHit_ServesWithoutRefetch()
    {
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) => Scored(u, (11, "movie", "Alpha"), (22, "tv", "Beta")));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        var first = await sut.GetPersonalAsync(userId, CancellationToken.None);
        Assert.NotNull(first);

        // The queue is now empty: a Strict handler would throw on any further fetch,
        // so serving the second call proves it came from the cache. Served copies are
        // fresh instances (the cache is never handed out for mutation).
        var second = await sut.GetPersonalAsync(userId, CancellationToken.None);
        Assert.NotNull(second);
        Assert.Equal(
            first!.Recommendations.Select(r => r.TmdbId),
            second.Recommendations.Select(r => r.TmdbId));
    }

    [Fact]
    public async Task InvalidatePersonal_DropsCache_NextCallRefetches()
    {
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) => Scored(u, (11, "movie", "Alpha"), (22, "tv", "Beta")));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        Assert.NotNull(await sut.GetPersonalAsync(userId, CancellationToken.None));

        // After invalidation the warm pool is gone, so the next call must fetch again: queue a fresh pair.
        // A Strict handler would throw on an un-queued fetch, so completing proves the re-fetch happened.
        sut.InvalidatePersonal(userId);
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));

        Assert.NotNull(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.Empty(_responses); // both queued fetches were consumed - no stale cache served
    }

    [Fact]
    public async Task GetPersonal_ServesSeamFilteredResult()
    {
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) => Scored(u, (11, "movie", "Alpha"), (22, "tv", "Beta")));
        var filtered = Scored(userId, (22, "tv", "Beta"));
        _discovery.Setup(d => d.FilterConsumedItems(userId, It.IsAny<DiscoveryResult>())).Returns(filtered);
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        // Consumed-item filtering belongs to the seam; the Trakt service serves whatever it returns.
        var result = await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Same(filtered, result);
        _discovery.Verify(d => d.FilterConsumedItems(userId, It.IsAny<DiscoveryResult>()), Times.Once);
    }

    [Fact]
    public async Task GetTrending_ServesSeamFilteredResult()
    {
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) => Scored(u, (33, "movie", "T1"), (44, "tv", "T2")));
        var filtered = Scored(userId, (44, "tv", "T2"));
        _discovery.Setup(d => d.FilterConsumedItems(userId, It.IsAny<DiscoveryResult>())).Returns(filtered);
        _responses.Enqueue((HttpStatusCode.OK, TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, TrendingShowsJson));
        var sut = CreateService();

        var result = await sut.GetTrendingAsync(userId, CancellationToken.None);

        Assert.Same(filtered, result);
    }

    [Fact]
    public async Task GetPersonal_NoToken_ReturnsNullWithoutFetch()
    {
        var userId = Guid.NewGuid();
        var sut = CreateService();

        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetPersonal_FetchScoresCachesAndDropsIdless()
    {
        var userId = Guid.NewGuid();
        IReadOnlyList<ExternalDiscoveryCandidate>? seen = null;
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Callback((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) => seen = c)
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) => Scored(u));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        var result = await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.NotNull(result);
        // The id-less "NoId" item is dropped before scoring: 1 movie + 1 show reach the scorer.
        Assert.NotNull(seen);
        Assert.Equal(2, seen!.Count);
        Assert.Contains(seen, c => c.TmdbId == 11 && c.MediaType == "movie");
        Assert.Contains(seen, c => c.TmdbId == 22 && c.MediaType == "tv");
    }

    [Fact]
    public async Task GetPersonal_TraktError_ReturnsNullWithoutScoring()
    {
        var userId = Guid.NewGuid();
        _responses.Enqueue((HttpStatusCode.InternalServerError, "boom"));
        _responses.Enqueue((HttpStatusCode.InternalServerError, "boom"));
        var sut = CreateService();

        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetPersonal_NullScore_DoesNotCacheResult_AndSetsNoBackoff()
    {
        // Scoring-null is ambiguous (owned-collapse, or not-ready: no profile / Seerr unconfigured). It must
        // cache no result AND set no backoff, so the next call retries the moment the user's data could have
        // changed rather than being suppressed. Only a definite empty Trakt fetch dampens; this does not.
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DiscoveryResult?)null);
        // Two full fetch rounds queued: the second call must be free to refetch (no backoff).
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.Null(_cache.GetPersonal(userId, TimeSpan.FromHours(12))); // no positive result cached
        Assert.False(_cache.IsPersonalBackoffActive(userId)); // ambiguous null sets no backoff

        // The second call refetches (consumes the second queued pair) instead of being suppressed.
        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.Empty(_responses);
    }

    [Fact]
    public async Task GetPersonal_EmptyTraktFetch_SetsShortBackoff()
    {
        // A definite empty Trakt result (Trakt itself returned nothing) is stable, so it dampens duplicate loads
        // with the short empty backoff; a second immediate call is suppressed rather than refetching.
        var userId = Guid.NewGuid();
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        var sut = CreateService();

        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.True(_cache.IsPersonalBackoffActive(userId));
        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        // The second call was suppressed by the backoff, so no extra fetch ran.
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetTrending_Disabled_ReturnsNullWithoutFetch()
    {
        Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        var sut = CreateService();

        Assert.Null(await sut.GetTrendingAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task GetTrending_FetchCachesGloballyButRescoresPerUser()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.Is<Guid>(u => u == userA), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(userA, (33, "movie", "T1"), (44, "tv", "T2")));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.Is<Guid>(u => u == userB), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(userB, (33, "movie", "T1"), (44, "tv", "T2")));
        _responses.Enqueue((HttpStatusCode.OK, TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, TrendingShowsJson));
        var sut = CreateService();

        var forA = await sut.GetTrendingAsync(userA, CancellationToken.None);
        Assert.NotNull(forA);
        Assert.Equal(userA, forA!.UserId);

        // The queue is empty now: user B must be served by rescoring the shared pool, not refetching.
        var forB = await sut.GetTrendingAsync(userB, CancellationToken.None);
        Assert.NotNull(forB);
        Assert.Equal(userB, forB!.UserId);
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task GetTrending_EmptyPool_ReturnsNull()
    {
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        var sut = CreateService();

        Assert.Null(await sut.GetTrendingAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task RefreshAll_Disabled_DoesNothing()
    {
        Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        var sut = CreateService();

        await sut.RefreshAllAsync(CancellationToken.None);

        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledPersonalWarmupWaitsForTheSharedProducerAfterTheHttpCallerDeadlineExpires(bool taskProgress)
    {
        var user = Guid.NewGuid();
        _officialPlugin.Setup(value => value.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns(new[] { user });
        var clock = new ControlledWaitTimeProvider();
        var waitClock = new Mock<TimeProvider>();
        waitClock.Setup(value => value.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Returns((TimerCallback callback, object? state, TimeSpan due, TimeSpan period) => clock.CreateTimer(callback, state, due, period));
        var scoring = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).Returns(scoring.Task);
        EnqueuePersonalPages();
        var service = CreateService();
        service.RequestTimeProvider = waitClock.Object;
        var refresh = taskProgress
            ? service.RefreshAllForTaskAsync(new InlineProgress(_ => { }), TestContext.Current.CancellationToken)
            : service.RefreshAllAsync(TestContext.Current.CancellationToken);
        Assert.False(refresh.IsCompleted);
        waitClock.Verify(value => value.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()), Times.Never);
        var caller = service.GetPersonalAsync(user, TestContext.Current.CancellationToken);
        await clock.WaitForDeadlineAsync(TestContext.Current.CancellationToken);
        clock.ExpireDeadlines();
        Assert.True(Assert.IsType<DiscoveryResult>(await caller).RefreshDeferred);
        Assert.False(refresh.IsCompleted);
        Assert.Equal(1, _cache.CaptureStatistics().ActivePersonalReservations);
        Assert.False(_cache.IsPersonalBackoffActive(user));
        var expected = Scored(user, (11, "movie", "Alpha"));
        expected.GeneratedAt = _cacheNow.AddDays(-1);
        scoring.SetResult(expected);
        await refresh;
        var cached = Assert.IsType<TraktCacheService.PredictionLease>(_cache.GetPredictionLease(user, personal: true, TimeSpan.FromHours(12)));
        Assert.Equal(SourceIdentity(), cached.ProducerIdentity);
        Assert.Equal(expected.GeneratedAt, cached.Result.GeneratedAt);
        Assert.False(cached.Result.RefreshDeferred);
        Assert.Single(cached.Result.Recommendations);
        Assert.NotNull(await service.GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.Empty(_responses);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshAll_WarmsLinkedUsersAndIsolatesFailures(bool taskProgress)
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        _officialPlugin.Setup(p => p.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns(new[] { userA, userB });
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.Is<Guid>(u => u == userA), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(userA, (11, "movie", "Alpha")));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.Is<Guid>(u => u == userB), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("trakt down"));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        var values = new List<double>();
        if (taskProgress)
            await sut.RefreshAllForTaskAsync(new InlineProgress(value =>
            {
                values.Add(value);
                throw new System.IO.IOException("observer unavailable");
            }), TestContext.Current.CancellationToken);
        else
            await sut.RefreshAllAsync(TestContext.Current.CancellationToken);
        if (taskProgress) Assert.Equal([5, 52.5, 100], values);

        // User A was warmed despite user B failing: served from cache with an empty queue
        // (the Strict handler would throw on any live fetch).
        var served = await sut.GetPersonalAsync(userA, CancellationToken.None);
        Assert.NotNull(served);
        Assert.Single(served.Recommendations);
    }

    [Fact]
    public async Task RefreshAll_Cancelled_Throws()
    {
        _officialPlugin.Setup(p => p.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns(new[] { Guid.NewGuid() });
        var sut = CreateService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => sut.RefreshAllAsync(cts.Token));
    }

    private sealed class InlineProgress(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }

    [Fact]
    public async Task GetTrending_SecondCall_ServedFromScoredCacheWithoutRescoring()
    {
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) => Scored(u, (33, "movie", "T1"), (44, "tv", "T2")));
        _responses.Enqueue((HttpStatusCode.OK, TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, TrendingShowsJson));
        var sut = CreateService();

        var first = await sut.GetTrendingAsync(userId, CancellationToken.None);
        Assert.NotNull(first);

        // The queue is empty and the handler is Strict: any refetch would throw, and any
        // rescoring would show up in the verify below. The second call serves the cache.
        var second = await sut.GetTrendingAsync(userId, CancellationToken.None);
        Assert.NotNull(second);
        Assert.Equal(
            first!.Recommendations.Select(r => r.TmdbId),
            second.Recommendations.Select(r => r.TmdbId));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task APoolPublishedBetweenTheInitialMissAndFlightDecisionDoesNotCauseAnotherHttpFetch()
    {
        var owner = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 33, MediaType = "movie" } };
        var publish = false;
        TraktCacheService? cache = null;
        cache = new TraktCacheService(() =>
        {
            if (publish)
            {
                publish = false;
                cache!.SetTrendingPool(pool);
            }

            return _cacheNow;
        });
        var expected = Scored(owner, (33, "movie", "published"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(expected);
        var service = CreateServiceWithFactory(_factory.Object, () => DateTimeOffset.Now, cache: cache);
        publish = true;
        Assert.Same(expected, await service.GetTrendingAsync(owner, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ALastGoodPoolExpiringDuringItsScoringCannotPublishOrServeThatLateScore()
    {
        var owner = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 33, MediaType = "movie" } };
        _cache.SetTrendingPool(pool);
        _cacheNow = _cacheNow.AddHours(12).AddSeconds(-1);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            _cacheNow = _cacheNow.AddSeconds(2);
            return Scored(owner, (33, "movie", "expired source"));
        });
        Assert.Null(await CreateService().GetTrendingAsync(owner, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Null(_cache.GetTrending(owner, TimeSpan.FromHours(12)));
        Assert.Null(_cache.GetLastGoodTrendingPool(TimeSpan.FromHours(12)));
    }

    [Fact]
    public async Task RecoveredTrendingScoreIsReusedDuringBackoffAndAReplacementPoolInvalidatesIt()
    {
        var user = Guid.NewGuid();
        _cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie", Title = "previous" }]);
        _cache.SetTrending(user, Scored(user, (11, "movie", "previous")));
        _cache.RequestTrendingRefresh();
        _responses.Enqueue((HttpStatusCode.ServiceUnavailable, "unavailable"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, IReadOnlyList<ExternalDiscoveryCandidate> pool, CancellationToken _) => Scored(user, pool.Select(item => (item.TmdbId, item.MediaType, item.Title ?? string.Empty)).ToArray()));
        var service = CreateService();
        var recovered = await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal(11, Assert.Single(Assert.IsType<DiscoveryResult>(recovered).Recommendations).TmdbId);
        var repeated = await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal(11, Assert.Single(Assert.IsType<DiscoveryResult>(repeated).Recommendations).TmdbId);
        Assert.True(_cache.IsTrendingBackoffActive());
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        _cacheNow = _cacheNow.AddMinutes(6);
        _responses.Enqueue((HttpStatusCode.OK, """[{"movie":{"title":"replacement","ids":{"tmdb":22}}}]"""));
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        var replacement = await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Assert.Equal(22, Assert.Single(Assert.IsType<DiscoveryResult>(replacement).Recommendations).TmdbId);
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(_responses);
    }

    [Fact]
    public async Task ALocalTrendingTransportDeferralRetainsTheCompletePoolAndItsOriginalRetryDeadline()
    {
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var owner = Guid.NewGuid();
        var previous = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie", Title = "Complete previous pool" } };
        _cache.SetTrendingPool(previous);
        _cache.SetTrending(owner, Scored(owner, (11, "movie", "Complete previous pool")));
        _cache.RequestTrendingRefresh();
        using var movies = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(TrendingMoviesJson) };
        using var shows = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(TrendingShowsJson) };
        var calls = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>()).ReturnsAsync(() =>
        {
            if (++calls == 1) throw new ProviderDeferredException(TimeSpan.FromSeconds(2), HttpStatusCode.ServiceUnavailable, "Local provider request capacity is unavailable.");
            return calls == 2 ? movies : shows;
        });
        using var client = new HttpClient(handler.Object);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(client);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(owner, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, IReadOnlyList<ExternalDiscoveryCandidate> pool, CancellationToken _) => Scored(owner, pool.Select(item => (item.TmdbId, item.MediaType, item.Title ?? string.Empty)).ToArray()));
        var service = CreateServiceWithFactory(factory.Object, () => new DateTimeOffset(_cacheNow));
        var recovered = Assert.IsType<DiscoveryResult>(await service.GetTrendingAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Equal(11, Assert.Single(recovered.Recommendations).TmdbId);
        Assert.Same(previous, _cache.GetLastGoodTrendingPool(TimeSpan.FromHours(12)));
        Assert.False(_cache.IsPersonalBackoffActive(owner));
        _cacheNow = _cacheNow.AddSeconds(2).AddTicks(-1);
        Assert.True(_cache.IsTrendingBackoffActive());
        Assert.Equal(11, Assert.Single(Assert.IsType<DiscoveryResult>(await service.GetTrendingAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true)).Recommendations).TmdbId);
        Assert.Equal(1, calls);
        _cacheNow = _cacheNow.AddTicks(1);
        var replacement = Assert.IsType<DiscoveryResult>(await service.GetTrendingAsync(owner, TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Equal(new[] { 33, 44 }, replacement.Recommendations.Select(item => item.TmdbId));
        Assert.False(_cache.IsTrendingBackoffActive());
        Assert.Equal(3, calls);
        Assert.Equal(11, Assert.Single(previous).TmdbId);
        Assert.DoesNotContain(_pluginLog.GetEntries(source: "Trakt"), entry => entry.Level is "WARN" or "ERROR");
    }

    [Fact]
    public async Task ACurrentPoolRequestNeverJoinsTheScoringFlightForAReplacedPool()
    {
        var user = Guid.NewGuid();
        var oldPool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie" } };
        var newPool = new[] { new ExternalDiscoveryCandidate { TmdbId = 22, MediaType = "movie" } };
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldScore = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newScore = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, IReadOnlyList<ExternalDiscoveryCandidate> pool, CancellationToken _) =>
            {
                if (ReferenceEquals(pool, oldPool)) { oldStarted.TrySetResult(); return oldScore.Task; }
                Assert.Same(newPool, pool);
                newStarted.TrySetResult();
                return newScore.Task;
            });
        var service = CreateService();
        _cache.SetTrendingPool(oldPool);
        var previous = service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
        Task<DiscoveryResult?>? current = null;
        Task<DiscoveryResult?>? duplicate = null;
        try
        {
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            _cache.SetTrendingPool(newPool);
            current = service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
            duplicate = service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
            await newStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var expected = Scored(user, (22, "movie", "replacement"));
            newScore.TrySetResult(expected);
            Assert.Same(expected, await current.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Same(expected, await duplicate.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            oldScore.TrySetResult(Scored(user, (11, "movie", "old")));
            Assert.Null(await previous.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Same(expected, _cache.GetTrending(user, TimeSpan.FromHours(12)));
            _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
        finally
        {
            oldScore.TrySetResult(null);
            newScore.TrySetResult(null);
            await Task.WhenAll(new[] { previous, current, duplicate }.OfType<Task<DiscoveryResult?>>()).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task GetPersonal_TransportFailure_ReturnsNullWithoutScoring()
    {
        var userId = Guid.NewGuid();
        var throwingHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        throwingHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        throwingHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("trakt down"));
        var throwingFactory = new Mock<IHttpClientFactory>();
        throwingFactory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(throwingHandler.Object));
        var sut = CreateServiceWithFactory(throwingFactory.Object);

        // A network failure degrades to null instead of an HTTP 500, and never scores.
        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetTrending_TransportFailure_ReturnsNullWithoutThrowing()
    {
        var throwingHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        throwingHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        throwingHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("trakt down"));
        var throwingFactory = new Mock<IHttpClientFactory>();
        throwingFactory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(throwingHandler.Object));
        var sut = CreateServiceWithFactory(throwingFactory.Object);

        Assert.Null(await sut.GetTrendingAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task GetTrending_MoviesFailure_DoesNotPublishOrCacheAnIncompletePool()
    {
        var userId = Guid.NewGuid();
        var calls = 0;
        var flakyHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        flakyHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        flakyHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                calls++;
                if (calls == 1)
                {
                    throw new HttpRequestException("movies down");
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(TrendingShowsJson) };
            });
        var flakyFactory = new Mock<IHttpClientFactory>();
        flakyFactory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(flakyHandler.Object));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) =>
                Scored(u, c.Select(x => (x.TmdbId, x.MediaType, x.Title ?? string.Empty)).ToArray()));
        var sut = CreateServiceWithFactory(flakyFactory.Object);

        // A failed list is not a complete empty or personal discovery pool.
        var result = await sut.GetTrendingAsync(userId, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(1, calls);
        Assert.Null(_cache.GetTrendingPool(TimeSpan.FromHours(12)));
        Assert.True(_cache.IsTrendingBackoffActive());
        _discovery.Verify(service => service.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefreshAll_InvalidatesTrendingPool()
    {
        Plugin.Instance!.Configuration.RecommendationsTaskMode = Jellyfin.Plugin.JellyfinHelper.Configuration.TaskMode.Activate;
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) =>
                Scored(u, c.Select(x => (x.TmdbId, x.MediaType, x.Title ?? string.Empty)).ToArray()));
        var sut = CreateService();

        // Seed tested via the public path would fetch; seed the cache entry directly instead.
        _responses.Enqueue((HttpStatusCode.OK, TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, TrendingShowsJson));
        var seeded = await sut.GetTrendingAsync(userId, CancellationToken.None);
        Assert.NotNull(seeded);

        await sut.RefreshAllAsync(CancellationToken.None);

        // The stale pool is gone: the next call refetches (fresh titles from the new fixtures).
        _responses.Enqueue((HttpStatusCode.OK, """[{"watchers":9,"movie":{"title":"New","year":2024,"ids":{"tmdb":55}}}]"""));
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        var fresh = await sut.GetTrendingAsync(userId, CancellationToken.None);
        Assert.NotNull(fresh);
        Assert.Contains(fresh.Recommendations, r => r.TmdbId == 55);
    }

    [Fact]
    public async Task RefreshAll_DryRun_PreservesTrendingPool()
    {
        // Dry run warms personal caches without evicting trending, so a later outage serves
        // the previous pool instead of an empty result. Runs in the default DryRun mode.
        Plugin.Instance!.Configuration.RecommendationsTaskMode = Jellyfin.Plugin.JellyfinHelper.Configuration.TaskMode.DryRun;
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) =>
                Scored(u, c.Select(x => (x.TmdbId, x.MediaType, x.Title ?? string.Empty)).ToArray()));
        var sut = CreateService();

        _responses.Enqueue((HttpStatusCode.OK, TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, TrendingShowsJson));
        var seeded = await sut.GetTrendingAsync(userId, CancellationToken.None);
        Assert.NotNull(seeded);

        await sut.RefreshAllAsync(CancellationToken.None);

        // A different user has no scored cache entry, so serving them must read the shared
        // pool. No refetch: the strict handler would throw on any live fetch, so serving the
        // seeded pool proves it survived the refresh.
        var otherUser = Guid.NewGuid();
        var preserved = await sut.GetTrendingAsync(otherUser, CancellationToken.None);
        Assert.NotNull(preserved);
        Assert.Equal(
            seeded.Recommendations.Select(r => r.TmdbId),
            preserved.Recommendations.Select(r => r.TmdbId));
    }

    // --- Official-Trakt-plugin source mode -------------------------------------------------------------
    private static readonly DateTimeOffset FarFuture = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed record CapturedRequest(string? ApiKey, string? Authorization);

    // Builds a service wired with a capturing handler so a test can assert WHICH Trakt app (client id) and token
    // the fetch actually used. Captures the first request's headers.
    private (TraktDiscoveryService Sut, List<CapturedRequest> Captured) CreateCapturingService()
    {
        var captured = new List<CapturedRequest>();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) =>
            {
                var apiKey = req.Headers.TryGetValues("trakt-api-key", out var keys) ? keys.FirstOrDefault() : null;
                captured.Add(new CapturedRequest(apiKey, req.Headers.Authorization?.ToString()));
                var (status, body) = _responses.Dequeue();
                return new HttpResponseMessage(status) { Content = new StringContent(body) };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));

        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken t) =>
                Scored(u, c.Select(x => (x.TmdbId, x.MediaType, x.Title ?? string.Empty)).ToArray()));

        var sut = new TraktDiscoveryService(
            factory.Object,
            new TraktPersonalSourceService(_officialPlugin.Object, () => FarFuture),
            _discovery.Object,
            _cache,
            _pluginLog,
            new Mock<IUserManager>().Object,
            NullLogger<TraktDiscoveryService>.Instance);
        return (sut, captured);
    }

    [Fact]
    public async Task GetPersonal_OfficialPresent_SourcesViaOfficialToken()
    {
        var userId = Guid.NewGuid();
        // The official plugin holds a token for the user.
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));

        var (sut, captured) = CreateCapturingService();
        var result = await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.NotNull(result);
        // Proves the official plugin's app id + its token were used.
        Assert.All(captured, c =>
        {
            Assert.Equal(Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader.OfficialTraktClientId, c.ApiKey);
            Assert.Equal("Bearer official-tok", c.Authorization);
        });
    }

    [Fact]
    public async Task GetPersonal_OfficialTokenExpired_NoSourceReturnsNull()
    {
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        // Reader returns null for an expired token (its own responsibility); discovery then has no source.
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);

        var (sut, _) = CreateCapturingService();
        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetPersonal_OfficialSource401_ReturnsNullWithoutScoring()
    {
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));
        // Both fetches 401: the official token went stale; serve null without scoring.
        _responses.Enqueue((HttpStatusCode.Unauthorized, "{}"));
        _responses.Enqueue((HttpStatusCode.Unauthorized, "{}"));

        var (sut, _) = CreateCapturingService();
        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));

    }

    [Fact]
    public async Task GetPersonal_OfficialSource403_LogsAtDebugNotWarn_WithEndpoint()
    {
        // A stale/revoked official token (403/401) is expected and unactionable here - only the official plugin
        // can re-link it. It must NOT spam WARN on every movies+shows pass; it is downgraded to a single DEBUG
        // line that names the endpoint so the admin can diagnose which user needs a re-link.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));
        _responses.Enqueue((HttpStatusCode.Forbidden, "{}"));
        _responses.Enqueue((HttpStatusCode.Forbidden, "{}"));

        var sut = CreateService();
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        var traktEntries = _pluginLog.GetEntries(source: "Trakt");
        Assert.NotEmpty(traktEntries);
        // No WARN for the foreign auth failure; the entry is DEBUG and carries the endpoint.
        Assert.DoesNotContain(traktEntries, e => e.Level == "WARN");
        Assert.Contains(traktEntries, e =>
            e.Level == "DEBUG"
            && e.Message.Contains("403", StringComparison.Ordinal)
            && e.Message.Contains("/recommendations/", StringComparison.Ordinal));
        // The shows call is skipped after the movies auth-failure, so exactly ONE forbidden fetch is logged -
        // one Forbidden response stays un-consumed in the queue.
        Assert.Single(traktEntries, e =>
            e.Level == "DEBUG"
            && e.Message.StartsWith("Trakt fetch failed: 403", StringComparison.Ordinal));
        Assert.Single(_responses);
    }

    [Fact]
    public async Task GetPersonal_AuthFailure_NamesTheAffectedUserInDebugLog()
    {
        // The admin-only plugin log must name WHO needs a re-link, not just that "a user" does; otherwise the
        // admin cannot act. Resolve the username from the user manager and surface it in the DEBUG line.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        _userManager.Setup(m => m.GetUserById(userId)).Returns(new Jellyfin.Database.Implementations.Entities.User("alice", "Default", "Default"));
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));
        _responses.Enqueue((HttpStatusCode.Unauthorized, "{}"));

        var sut = CreateService();
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "DEBUG" && e.Message.Contains("alice", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_AuthFailure_FallsBackToUserIdWhenNameUnavailable()
    {
        // A renamed/removed account (user manager returns null) must not blank the message or throw: fall back
        // to the raw id so the admin still has an unambiguous handle.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        _userManager.Setup(m => m.GetUserById(userId)).Returns((Jellyfin.Database.Implementations.Entities.User?)null);
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));
        _responses.Enqueue((HttpStatusCode.Unauthorized, "{}"));

        var sut = CreateService();
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "DEBUG" && e.Message.Contains(userId.ToString("N"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_OfficialSource403OnMovies_SkipsShowsFetch()
    {
        // Core of the dead-foreign-token fix: a 403/401 on the movies call means the same token would fail the
        // shows call identically, so the shows request must NOT fire (no repeated doomed call / duplicate log).
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));
        // Only the movies response is enqueued: if the shows fetch wrongly fired, the strict handler would throw
        // on the empty queue, failing the test.
        _responses.Enqueue((HttpStatusCode.Forbidden, "{}"));

        var sut = CreateService();
        var result = await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(_responses); // movies consumed, shows never attempted
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetPersonal_Success_LogsOutcomeAtDebugNotInfo()
    {
        // A non-empty personal result is routine and must stay at DEBUG so a per-tab-load Info line never spams
        // the admin log. The summary still records the fetched-to-final counts for diagnosis.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(userId, (11, "movie", "Alpha")));

        var sut = CreateService();
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        var entries = _pluginLog.GetEntries(source: "Trakt");
        Assert.Contains(entries, e => e.Level == "DEBUG" && e.Message.Contains("final", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Level == "INFO" && e.Message.Contains("Personal discovery", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_ScoringReturnsNull_LogsEmptyOutcomeAtInfo()
    {
        // Scoring that returns null (for example every candidate excluded as already owned) is the case an admin
        // needs to see without turning on DEBUG: it is the symptom behind an empty "Trakt for you" tab.
        _pluginLog = TestMockFactory.CreatePluginLogService();
        var userId = Guid.NewGuid();
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DiscoveryResult?)null);

        var sut = CreateService();
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "INFO"
            && e.Message.Contains("Personal discovery", StringComparison.Ordinal)
            && e.Message.Contains("→ 0 final", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_EmptyFetch_LogsEmptyOutcomeAtInfo()
    {
        // Trakt returning nothing (empty arrays) is distinct from a scoring collapse; the outcome line names it
        // so the admin can tell "Trakt had nothing" apart from "we filtered it all away".
        _pluginLog = TestMockFactory.CreatePluginLogService();
        var userId = Guid.NewGuid();
        _responses.Enqueue((HttpStatusCode.OK, "[]"));
        _responses.Enqueue((HttpStatusCode.OK, "[]"));

        var sut = CreateService();
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "INFO"
            && e.Message.Contains("Personal discovery", StringComparison.Ordinal)
            && e.Message.Contains("no personal recommendations", StringComparison.Ordinal));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetPersonal_SourceUnresolvableAtEntry_LogsOutcomeAndServesNull()
    {
        _pluginLog = TestMockFactory.CreatePluginLogService();
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);

        var result = await CreateService().GetPersonalAsync(userId, CancellationToken.None);

        Assert.Null(result);
        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "INFO" && e.Message.Contains("source unresolvable", StringComparison.Ordinal));
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task GetPersonal_SourceLostBeforeShows_LogsOutcomeAndServesNull()
    {
        // The token survives the gate and the movies fetch but vanishes before the shows re-resolve. The movies
        // already fetched are discarded, the fetch backs off, and the outcome names the lost-source reason.
        _pluginLog = TestMockFactory.CreatePluginLogService();
        var userId = Guid.NewGuid();
        _officialPlugin.SetupSequence(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("tok", FarFuture))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("tok", FarFuture))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("tok", FarFuture))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("tok", FarFuture))
            .Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null); // shows resolve lost
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));

        var result = await CreateService().GetPersonalAsync(userId, CancellationToken.None);

        Assert.Null(result);
        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "INFO" && e.Message.Contains("source lost before shows fetch", StringComparison.Ordinal));
        _factory.Verify(value => value.CreateClient("Trakt"), Times.Once);
        Assert.Empty(_responses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdPersonalSourceRevocationInvalidatesTheStoredLeaseRatherThanItsFilteredClone(bool replacement)
    {
        var user = Guid.NewGuid();
        var original = Scored(user, (11, "movie", "Original"));
        var newer = Scored(user, (22, "movie", "Replacement"));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(original);
        _discovery.Setup(value => value.FilterConsumedItems(user, original)).Returns(() =>
        {
            _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("changed-source", FarFuture));
            if (replacement) _cache.SetPersonalWithLease(user, newer, SourceIdentity(), false);
            return original.Clone();
        });
        EnqueuePersonalPages();
        Assert.Null(await CreateService().GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.Same(replacement ? newer : null, _cache.GetPersonal(user, TimeSpan.FromHours(12)));
    }

    [Fact]
    public async Task GetTrending_ScoringReturnsNull_LogsDebugAndServesNull()
    {
        // A non-empty trending pool that scores to nothing (for example every candidate already owned) serves
        // null; the Debug line records the collapse without spamming Info on a working feature.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        _responses.Enqueue((HttpStatusCode.OK, TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, TrendingShowsJson));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DiscoveryResult?)null);

        var result = await CreateService().GetTrendingAsync(userId, CancellationToken.None);

        Assert.Null(result);
        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "DEBUG" && e.Message.Contains("Trending scoring produced no result", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_Source5xx_StaysWarn()
    {
        // Regression guard against over-suppression: a 5xx is a real, actionable failure and must remain a WARN
        // (only a 401/403 on a bearer call is downgraded to DEBUG).
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        _responses.Enqueue((HttpStatusCode.InternalServerError, "{}"));
        _responses.Enqueue((HttpStatusCode.InternalServerError, "{}"));

        var sut = CreateService();
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        var traktEntries = _pluginLog.GetEntries(source: "Trakt");
        Assert.Contains(traktEntries, e =>
            e.Level == "WARN"
            && e.Message.Contains("500", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RefreshAll_WarmsOfficialUsers()
    {
        // The official plugin holds a token for a user; RefreshAll warms that user through it.
        var officialUser = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns(new[] { officialUser });
        _officialPlugin.Setup(p => p.TryGetToken(officialUser, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));

        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));

        var (sut, captured) = CreateCapturingService();
        await sut.RefreshAllAsync(CancellationToken.None);

        // The user was warmed: a fetch ran under the official plugin's app + seeded token.
        AssertOfficialCaptured(captured);
    }

    [Fact]
    public async Task RefreshAll_OfficialPluginAbsent_WarmsNothing()
    {
        // Trakt is sourced only through the official plugin; with it absent RefreshAll must return before any
        // fetch so no stale pool is built.
        _officialPlugin.Setup(p => p.IsPresent()).Returns(false);

        var sut = CreateService();
        await sut.RefreshAllAsync(CancellationToken.None);

        // No response was dequeued: a strict handler would have thrown on an unexpected fetch.
        Assert.Empty(_pluginLog.GetEntries(source: "Trakt"));
    }

    [Fact]
    public async Task GetPersonal_AuthFailure_UserLookupThrows_FallsBackToId()
    {
        // A user-manager that throws during the diagnostic name lookup must not break logging: the message
        // falls back to the raw id so the admin still has a handle.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        _userManager.Setup(m => m.GetUserById(userId)).Throws(new InvalidOperationException("boom"));
        _responses.Enqueue((HttpStatusCode.Unauthorized, "{}"));

        var sut = CreateService();
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Message.Contains(userId.ToString("N"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_EmptyUserId_AuthFailure_UsesGenericIdentity()
    {
        // Guid.Empty has no meaningful identity; the diagnostic line uses the generic "this user" rather than
        // an empty or malformed handle.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        _officialPlugin.Setup(p => p.TryGetToken(Guid.Empty, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("tok", FarFuture));
        _responses.Enqueue((HttpStatusCode.Unauthorized, "{}"));

        var sut = CreateService();
        await sut.GetPersonalAsync(Guid.Empty, CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Message.Contains("this user", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_FetchFailure_WithVipHeader_IncludesItInDiagnosticLog()
    {
        // Trakt returns an X-VIP-User header on some failures; the diagnostic line surfaces it so the admin can
        // correlate the failure with the account Trakt saw.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                response.Headers.TryAddWithoutValidation("X-VIP-User", "vip-123");
                return response;
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));

        var sut = CreateServiceWithFactory(factory.Object);
        await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Message.Contains("X-VIP-User=vip-123", StringComparison.Ordinal));
    }

    // Builds a service whose single scripted response carries the given status, Retry-After header, and body.
    private TraktDiscoveryService ServiceWithResponse(HttpStatusCode status, Action<HttpResponseMessage> configure, Func<DateTimeOffset>? now = null)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var response = new HttpResponseMessage(status) { Content = new StringContent("{}") };
                configure(response);
                return response;
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        return CreateServiceWithFactory(factory.Object, now ?? (() => DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task GetPersonal_RateLimited_WithDeltaRetryAfter_LogsSeconds()
    {
        // A 429 with a delta-seconds Retry-After is a real backoff signal (not an auth failure), so it stays a
        // WARN and surfaces the delay the server asked for.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var sut = ServiceWithResponse(
            HttpStatusCode.TooManyRequests,
            r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(42)));

        await sut.GetPersonalAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "WARN" && e.Message.Contains("Retry-After=42s", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(503, false)]
    [InlineData(503, true)]
    [InlineData(401, true)]
    public async Task FailedPersonalListDoesNotBecomeAnEmptyOrTwelveHourPartialResultAndHonorsRetryAfter(int status, bool failShows)
    {
        var user = Guid.NewGuid();
        var calls = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                calls++;
                var failed = calls == (failShows ? 2 : 1);
                var response = new HttpResponseMessage(failed ? (HttpStatusCode)status : HttpStatusCode.OK) { Content = new StringContent(calls == 1 ? MoviesJson : ShowsJson) };
                if (failed) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
                return response;
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        _discovery.Setup(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(user, (11, "movie", "Alpha"), (22, "tv", "Beta")));
        var service = CreateServiceWithFactory(factory.Object, () => new DateTimeOffset(_cacheNow));
        Assert.Null(await service.GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.Equal(failShows ? 2 : 1, calls);
        Assert.Null(_cache.GetPersonal(user, TimeSpan.FromHours(12)));
        _discovery.Verify(value => value.ScoreExternalCandidatesAsync(user, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        _cacheNow = _cacheNow.AddSeconds(30);
        Assert.True(_cache.IsPersonalBackoffActive(user));
        Assert.Null(await service.GetPersonalAsync(user, TestContext.Current.CancellationToken));
        Assert.Equal(failShows ? 2 : 1, calls);
        _cacheNow = _cacheNow.AddSeconds(61);
        Assert.False(_cache.IsPersonalBackoffActive(user));
    }

    [Fact]
    public async Task GetPersonal_RateLimited_WithHttpDateRetryAfter_ResolvedAgainstClock()
    {
        // An HTTP-date Retry-After is resolved against the injected clock into a remaining delay.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var sut = ServiceWithResponse(
            HttpStatusCode.TooManyRequests,
            r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(30)),
            now: () => now);

        await sut.GetPersonalAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "WARN" && e.Message.Contains("Retry-After=30s", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_RateLimited_WithPastHttpDate_OmitsRetryAfter()
    {
        // A Retry-After date already in the past yields no backoff hint rather than a negative one.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var sut = ServiceWithResponse(
            HttpStatusCode.TooManyRequests,
            r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(-30)),
            now: () => now);

        await sut.GetPersonalAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "WARN" && !e.Message.Contains("Retry-After=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_AuthFailure_WithRetryAfter_NamesRateLimitInOutcome()
    {
        // A 401 carrying Retry-After is both an auth failure (Debug, no re-link spam) and a rate limit: the
        // user-facing outcome names the backoff so an admin sees why the tab is empty right now.
        _pluginLog = TestMockFactory.CreatePluginLogService();
        var userId = Guid.NewGuid();
        var sut = ServiceWithResponse(
            HttpStatusCode.Unauthorized,
            r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(90)));

        await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "INFO" && e.Message.Contains("rate-limited for 90s", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetPersonal_AfterFailure_SecondCallIsSuppressedByBackoff()
    {
        // The negative cache must stop a second live fetch while the backoff is active: a rate-limited or down
        // Trakt is hit once, then served null from the backoff until it elapses (the duplicate-tab-load dampener).
        var userId = Guid.NewGuid();
        var fetches = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                fetches++;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        var sut = CreateServiceWithFactory(factory.Object);

        await sut.GetPersonalAsync(userId, CancellationToken.None);
        var afterFirst = fetches;
        var second = await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.Equal(1, afterFirst); // movies fetch failed with 401; shows is skipped on auth failure
        Assert.Equal(1, fetches); // the second call never reached the network
        Assert.Null(second);
    }

    [Fact]
    public async Task GetPersonal_SuccessAfterBackoffExpires_FetchesLiveAndServes()
    {
        // The real path CodeRabbit asked for: a first fetch fails and sets the backoff; once the backoff window
        // elapses a second live call fetches successfully and serves the fresh result.
        var userId = Guid.NewGuid();
        var step = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                // First call (movies) 401 to set the backoff; later calls succeed with real payloads.
                step++;
                if (step == 1) return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
                var body = step % 2 == 0 ? MoviesJson : ShowsJson;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken _) =>
                Scored(u, c.Select(x => (x.TmdbId, x.MediaType, x.Title ?? string.Empty)).ToArray()));
        var sut = CreateServiceWithFactory(factory.Object);

        var first = await sut.GetPersonalAsync(userId, CancellationToken.None);
        Assert.Null(first); // failed, backoff set
        Assert.True(_cache.IsPersonalBackoffActive(userId));
        Assert.Equal(1, step); // only the movies 401 fired

        // While the backoff is active the live fetch is still suppressed.
        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.Equal(1, step); // no extra fetch during backoff

        // Advance past the failure backoff; the next call fetches live and serves the result.
        _cacheNow = _cacheNow.Add(TraktCacheService.DefaultFailureBackoff).AddSeconds(1);
        Assert.False(_cache.IsPersonalBackoffActive(userId));
        var served = await sut.GetPersonalAsync(userId, CancellationToken.None);

        Assert.NotNull(served);
        Assert.NotEmpty(served.Recommendations);
    }

    [Fact]
    public async Task GetPersonal_ConcurrentCallsForSameUser_ShareOneFetch()
    {
        // Single-flight: two simultaneous requests for the same user (e.g. two devices) must coalesce onto one
        // live fetch, not fire two. The gate holds the first fetch open until both callers are awaiting.
        var userId = Guid.NewGuid();
        var fetchCount = 0;
        var gate = new TaskCompletionSource();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async () =>
            {
                var n = System.Threading.Interlocked.Increment(ref fetchCount);
                if (n == 1)
                {
                    await gate.Task.ConfigureAwait(false); // hold the first (movies) fetch open
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(n % 2 == 1 ? MoviesJson : ShowsJson),
                };
            });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("Trakt")).Returns(() => new HttpClient(handler.Object));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken _) =>
                Scored(u, c.Select(x => (x.TmdbId, x.MediaType, x.Title ?? string.Empty)).ToArray()));
        var sut = CreateServiceWithFactory(factory.Object);

        var first = sut.GetPersonalAsync(userId, CancellationToken.None);
        var second = sut.GetPersonalAsync(userId, CancellationToken.None);
        gate.SetResult(); // release the shared fetch
        var results = await Task.WhenAll(first, second);

        Assert.NotNull(results[0]);
        Assert.NotNull(results[1]);
        // Only one movies + one shows fetch ran total, proving the second caller joined the first's fetch.
        Assert.Equal(2, fetchCount);
    }

    [Fact]
    public async Task GetPersonal_SequentialCalls_AfterCompletion_StartFreshFetch()
    {
        // The in-flight slot clears once the shared fetch settles, so a later call is not stuck awaiting the
        // old completed task: with the warm cache dropped it fetches again.
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken _) =>
                Scored(u, c.Select(x => (x.TmdbId, x.MediaType, x.Title ?? string.Empty)).ToArray()));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        Assert.NotNull(await sut.GetPersonalAsync(userId, CancellationToken.None));

        // Drop the warm cache and the in-flight slot; the next call must fetch again (strict handler would throw
        // if it did not and the queue were empty).
        sut.InvalidatePersonal(userId);
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));

        Assert.NotNull(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.Empty(_responses);
    }

    [Fact]
    public async Task GetPersonal_CancelledWaiter_DoesNotCancelOrStrandSharedFlight()
    {
        var userId = Guid.NewGuid();
        var scoringGate = new TaskCompletionSource<DiscoveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns(scoringGate.Task);
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();
        using var callerCts = new CancellationTokenSource();
        var cancelledWaiter = sut.GetPersonalAsync(userId, callerCts.Token);
        var survivingWaiter = sut.GetPersonalAsync(userId, CancellationToken.None);
        var expected = Scored(userId, (11, "movie", "Alpha"));
        try
        {
            callerCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);
            Assert.False(survivingWaiter.IsCompleted);
        }
        finally
        {
            scoringGate.TrySetResult(expected);
        }

        Assert.Same(expected, await survivingWaiter);
        _discovery.Verify(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
        sut.InvalidatePersonal(userId);
        sut.InvalidatePersonal(userId);
        Assert.Null(_cache.GetPersonal(userId, TimeSpan.FromHours(12)));
    }

    [Fact]
    public async Task IsLinkedFor_OfficialHasToken_ReturnsTrue()
    {
        // An official-plugin user must report linked so the controller fetches their recommendations
        // instead of showing the not-linked message.
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("official-tok", FarFuture));

        var (sut, _) = CreateCapturingService();
        Assert.True(await sut.IsLinkedForAsync(userId, CancellationToken.None));
    }

    [Theory]
    [InlineData("linked", true)]
    [InlineData("confirmed-unlinked", false)]
    [InlineData("expired", false)]
    [InlineData("unknown", null)]
    [InlineData("disabled", false)]
    [InlineData("absent", false)]
    public async Task GetLinkStatus_PreservesAuthoritativeAndInconclusiveStatesWithoutWork(string state, bool? expected)
    {
        var user = Guid.NewGuid();
        if (state == "disabled") Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        if (state == "absent") _officialPlugin.Setup(value => value.IsPresent()).Returns(false);
        if (state == "linked")
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? linkedToken = new("official-tok", FarFuture);
            _officialPlugin.Setup(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out linkedToken)).Returns(true);
        }
        if (state is "confirmed-unlinked" or "expired" or "unknown")
        {
            _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
            Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? token = null;
            _officialPlugin.Setup(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out token)).Returns(state != "unknown");
        }

        var prediction = Scored(user, (11, "movie", "Existing prediction"));
        _cache.SetPersonalWithLease(user, prediction, SourceIdentity());
        _cache.MarkPersonalFailed(user, TimeSpan.FromMinutes(5), SourceIdentity());

        var result = await CreateService().GetLinkStatusAsync(user, TestContext.Current.CancellationToken);

        Assert.Equal(expected, result);
        Assert.Same(prediction, _cache.GetPersonal(user, TimeSpan.FromHours(12)));
        Assert.True(_cache.IsPersonalBackoffActive(user));
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        _discovery.VerifyNoOtherCalls();
        _userManager.VerifyNoOtherCalls();
        if (state == "disabled") _officialPlugin.VerifyNoOtherCalls();
        if (state is not "disabled" and not "absent")
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? token = null;
            _officialPlugin.Verify(value => value.TryReadToken(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), out token), Times.Once);
        }
        _officialPlugin.Verify(value => value.TryGetToken(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Never);
    }

    [Fact]
    public async Task GetLinkStatus_PreCancelledCallDoesNotReadInventoryOrStartWork()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var service = CreateService();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetLinkStatusAsync(Guid.NewGuid(), cancellation.Token));

        _officialPlugin.VerifyNoOtherCalls();
        _factory.Verify(value => value.CreateClient(It.IsAny<string>()), Times.Never);
        _discovery.VerifyNoOtherCalls();
        _userManager.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task IsLinkedFor_NeitherSource_ReturnsFalse()
    {
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(false);

        var (sut, _) = CreateCapturingService();
        Assert.False(await sut.IsLinkedForAsync(userId, CancellationToken.None));
    }

    [Fact]
    public async Task GetTrending_UsesOfficialClientId()
    {
        // Trending is client-id-only (no bearer) and uses the official app's public id. (Regression guard for B2.)
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _responses.Enqueue((HttpStatusCode.OK, TrendingMoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, TrendingShowsJson));

        var (sut, captured) = CreateCapturingService();
        var result = await sut.GetTrendingAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.NotEmpty(captured);
        Assert.All(captured, c =>
        {
            Assert.Equal(Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader.OfficialTraktClientId, c.ApiKey);
            Assert.Null(c.Authorization);
        });
    }

    [Fact]
    public async Task MasterSwitchOff_DisablesAllSourcing()
    {
        // The user-facing master switch kills personal, trending, link-status and refresh regardless of own
        // creds or official-plugin presence - the admin's global off-switch for Trakt.
        Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns(new[] { userId });

        var (sut, _) = CreateCapturingService();

        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.Null(await sut.GetTrendingAsync(userId, CancellationToken.None));
        Assert.False(await sut.IsLinkedForAsync(userId, CancellationToken.None));
        await sut.RefreshAllAsync(CancellationToken.None); // must not throw and must warm nothing

        // No HTTP fetch happened on any path (a Strict handler would have thrown on an un-queued dequeue).
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetConfigNull_AllPathsReturnEmptyWithoutThrowing()
    {
        // With no plugin configuration available, every entry point degrades to empty rather than throwing.
        ControllerTestFactory.TeardownPluginInstance();
        try
        {
            var (sut, _) = CreateCapturingService();
            Assert.Null(await sut.GetPersonalAsync(Guid.NewGuid(), CancellationToken.None));
            Assert.Null(await sut.GetTrendingAsync(Guid.NewGuid(), CancellationToken.None));
            Assert.False(await sut.IsLinkedForAsync(Guid.NewGuid(), CancellationToken.None));
            await sut.RefreshAllAsync(CancellationToken.None);
        }
        finally
        {
            // Restore the singleton for the Dispose teardown + any later test in this collection.
            ControllerTestFactory.InitializePluginInstance();
            Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
        }
    }

    [Fact]
    public async Task GetPersonal_InvalidatedMidFetch_DoesNotWriteStaleResult()
    {
        // The CodeRabbit data-integrity case: an invalidation (master switch off or unlink on a concurrent call)
        // lands while a fetch is in flight. The invalidation cancels the flight, so when the fetch finishes it
        // must NOT write its now-stale result into the cache; a later re-link therefore refetches instead of
        // serving the pre-invalidation data for up to the full TTL.
        var userId = Guid.NewGuid();
        var scoringGate = new TaskCompletionSource();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken _) =>
            {
                // Hold the fetch open until the test has invalidated, so the write decision happens post-cancel.
                await scoringGate.Task.ConfigureAwait(false);
                return Scored(u, (11, "movie", "Alpha"));
            });
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        var fetch = sut.GetPersonalAsync(userId, CancellationToken.None);
        sut.InvalidatePersonal(userId); // cancels the in-flight flight
        scoringGate.SetResult();
        await fetch;

        // The cancelled flight did not persist its result: the cache holds nothing for this user.
        Assert.Null(_cache.GetPersonal(userId, TimeSpan.FromHours(12)));
    }

    [Fact]
    public async Task GetPersonal_SwitchedOffDuringFetch_WritesNoStaleResultOrBackoff()
    {
        // Switch-off on a CONCURRENT call while a fetch is in flight. The master-switch path routes through the
        // service-level invalidation, which cancels the running flight, so the surviving fetch writes neither a
        // stale result nor a backoff that would suppress the user once the switch is turned back on.
        var userId = Guid.NewGuid();
        var scoringGate = new TaskCompletionSource();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken _) =>
            {
                await scoringGate.Task.ConfigureAwait(false);
                return Scored(u, (11, "movie", "Alpha"));
            });
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        var fetch = sut.GetPersonalAsync(userId, CancellationToken.None);

        // A concurrent call observes the master switch off and takes the invalidating path.
        Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));

        scoringGate.SetResult();
        await fetch;

        Assert.Null(_cache.GetPersonal(userId, TimeSpan.FromHours(12)));
        Assert.False(_cache.IsPersonalBackoffActive(userId));
    }

    [Fact]
    public async Task GetPersonal_UnlinkedDuringFetch_WritesNoStaleResultOrBackoff()
    {
        // Unlink on a CONCURRENT call while a fetch is in flight. The link-gate path routes through the
        // service-level invalidation, cancelling the running flight so no stale result or backoff is written for
        // a user who just unlinked and may relink.
        var userId = Guid.NewGuid();
        var scoringGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken scoringToken = default;
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken token) =>
            {
                scoringToken = token;
                entered.TrySetResult();
                await scoringGate.Task.ConfigureAwait(false);
                return Scored(u, (11, "movie", "Alpha"));
            });
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        Task<DiscoveryResult?>? fetch = null;
        Task<DiscoveryResult?>? unlink = null;
        Exception? failure = null;
        try
        {
            fetch = sut.GetPersonalAsync(userId, CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            _officialPlugin.Setup(p => p.TryGetToken(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()))
                .Returns((Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken?)null);
            Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken? absent = null;
            _officialPlugin.Setup(p => p.TryReadToken(userId, It.IsAny<DateTimeOffset>(), out absent)).Returns(true);
            unlink = sut.GetPersonalAsync(userId, CancellationToken.None);
            Assert.Null(await unlink.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(scoringToken.IsCancellationRequested);
            Assert.False(scoringGate.Task.IsCompleted);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            scoringGate.TrySetResult();
            await DrainStartedTasksAsync(failure, fetch, unlink);
        }

        Assert.Null(await fetch!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Null(_cache.GetPersonal(userId, TimeSpan.FromHours(12)));
        Assert.False(_cache.IsPersonalBackoffActive(userId));
    }

    [Fact]
    public async Task GetPersonal_SharedFetchFaults_DegradesToNullWarnsAndBacksOff()
    {
        // A non-fatal fault inside the shared fetch (here the scorer throws) must never surface to waiters as an
        // exception: the caller gets null, a warning is logged, and the failure arms the backoff so an immediate
        // second call is suppressed without re-fetching.
        var userId = Guid.NewGuid();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("scorer blew up"));
        _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
        _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        var sut = CreateService();

        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.True(_cache.IsPersonalBackoffActive(userId));
        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "WARN" && e.Message.Contains("Personal fetch failed", StringComparison.Ordinal));

        // The second immediate call is suppressed by the backoff: it never reaches the scorer again.
        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _cacheNow = _cacheNow.Add(TraktCacheService.DefaultFailureBackoff).AddTicks(-1);
        Assert.True(_cache.IsPersonalBackoffActive(userId));
        _cacheNow = _cacheNow.AddTicks(1);
        Assert.False(_cache.IsPersonalBackoffActive(userId));
    }

    [Fact]
    public async Task GetPersonal_BackoffAlreadyActive_ReturnsNullAndLogsDebug()
    {
        // Entering with an already-active backoff short-circuits before any fetch and records the gated skip at
        // Debug (it is per tab load and expected during the window), so an admin can tell a backoff from an
        // empty result.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        _cache.MarkPersonalFailed(userId, null, SourceIdentity()); // arm the backoff before the call
        var sut = CreateService();

        Assert.Null(await sut.GetPersonalAsync(userId, CancellationToken.None));
        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "DEBUG" && e.Message.Contains("Personal fetch suppressed by active backoff for", StringComparison.Ordinal));
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetPersonal_EmptyOutcome_FirstLogsInfoSecondLogsDebugRecurrenceLogsInfoAgain()
    {
        // The empty-outcome transition: the FIRST empty outcome for a user is Info (an admin needs to see the empty
        // tab's cause without Debug); a SECOND consecutive empty for the same user drops to Debug so repeated loads
        // do not spam. A later non-empty result clears the flag, so a subsequent empty is reported at Info again.
        _pluginLog = TestMockFactory.CreatePluginLogService(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { PluginLogLevel = "DEBUG" });
        var userId = Guid.NewGuid();
        // Scoring-null is the empty path that sets NO backoff, so each sequential call refetches freely.
        _discovery.SetupSequence(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DiscoveryResult?)null) // call 1: first empty
            .ReturnsAsync((DiscoveryResult?)null) // call 2: second consecutive empty
            .ReturnsAsync(Scored(userId, (11, "movie", "Alpha"))) // call 3: non-empty clears the flag
            .ReturnsAsync((DiscoveryResult?)null); // call 4: empty again after the non-empty
        for (var i = 0; i < 4; i++)
        {
            _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
            _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        }

        var sut = CreateService();

        int CountEmptyOutcome(string level) => _pluginLog.GetEntries(source: "Trakt").Count(e =>
            e.Level == level && e.Message.Contains("Personal discovery", StringComparison.Ordinal)
            && e.Message.Contains("scoring returned no result", StringComparison.Ordinal));

        await sut.GetPersonalAsync(userId, CancellationToken.None); // empty #1 -> Info
        Assert.Equal(1, CountEmptyOutcome("INFO"));

        await sut.GetPersonalAsync(userId, CancellationToken.None); // empty #2 -> Debug
        Assert.Equal(1, CountEmptyOutcome("INFO"));
        Assert.Equal(1, CountEmptyOutcome("DEBUG"));

        await sut.GetPersonalAsync(userId, CancellationToken.None); // non-empty clears the flag (and caches)
        sut.InvalidatePersonal(userId); // drop the cached non-empty so the next call refetches to empty

        await sut.GetPersonalAsync(userId, CancellationToken.None); // empty again -> Info once more
        Assert.Equal(2, CountEmptyOutcome("INFO"));
    }

    [Fact]
    public async Task RefreshAll_LogsHonestWarmedAggregate()
    {
        // The summary reports warmed/attempted honestly: of two linked users one yields a non-empty result and one
        // scores to nothing, so exactly 1 of 2 is counted warmed.
        var warmedUser = Guid.NewGuid();
        var emptyUser = Guid.NewGuid();
        _officialPlugin.Setup(p => p.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns(new[] { warmedUser, emptyUser });
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(warmedUser, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scored(warmedUser, (11, "movie", "Alpha")));
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(emptyUser, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DiscoveryResult?)null);
        for (var i = 0; i < 2; i++)
        {
            _responses.Enqueue((HttpStatusCode.OK, MoviesJson));
            _responses.Enqueue((HttpStatusCode.OK, ShowsJson));
        }

        var sut = CreateService();
        await sut.RefreshAllAsync(CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries(source: "Trakt"), e =>
            e.Level == "INFO" && e.Message.Contains("Personal refresh warmed 1/2 linked users.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetTrending_ConcurrentCallsForSameUser_ShareOneScoring()
    {
        // Per-user trending single-flight: the shared pool is pre-seeded so both concurrent calls skip the fetch
        // and reach the expensive per-user scoring together. A gate holds the first scoring open until the second
        // caller has joined, so exactly one ScoreExternalCandidatesAsync runs.
        var userId = Guid.NewGuid();
        _cache.SetTrendingPool(new[]
        {
            new ExternalDiscoveryCandidate { TmdbId = 33, MediaType = "movie", Title = "T1" },
            new ExternalDiscoveryCandidate { TmdbId = 44, MediaType = "tv", Title = "T2" },
        });
        var gate = new TaskCompletionSource();
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid u, IReadOnlyList<ExternalDiscoveryCandidate> c, CancellationToken _) =>
            {
                await gate.Task.ConfigureAwait(false); // hold the shared scoring open until both callers are in flight
                return (DiscoveryResult?)Scored(u, (33, "movie", "T1"), (44, "tv", "T2"));
            });
        var sut = CreateService();

        var first = sut.GetTrendingAsync(userId, CancellationToken.None);
        var second = sut.GetTrendingAsync(userId, CancellationToken.None);
        gate.SetResult(); // release the shared scoring
        var results = await Task.WhenAll(first, second);

        Assert.NotNull(results[0]);
        Assert.NotNull(results[1]);
        _discovery.Verify(
            d => d.ScoreExternalCandidatesAsync(userId, It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static void AssertOfficialCaptured(List<CapturedRequest> captured)
    {
        Assert.NotEmpty(captured);
        Assert.All(captured, c =>
        {
            Assert.Equal(Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktPluginReader.OfficialTraktClientId, c.ApiKey);
            Assert.Equal("Bearer official-tok", c.Authorization);
        });
    }
}
