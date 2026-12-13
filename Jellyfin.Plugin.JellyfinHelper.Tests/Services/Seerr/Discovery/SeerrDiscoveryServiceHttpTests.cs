using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;

/// <summary>
///     Tests SeerrDiscoveryService's HTTP-driven public API surface using a scripted HttpMessageHandler that pattern-matches on request URIs.
/// </summary>
[Collection("ConfigOverride")]
public sealed class SeerrDiscoveryServiceHttpTests : IDisposable
{
    private readonly ScriptedHttpHandler _handler;
    private readonly Mock<IHttpClientFactory> _httpFactoryMock;
    private readonly SeerrDiscoveryService _sut;
    private readonly DiscoveryCacheService _cache;
    private readonly PerUserEnsembleRegistry _perUserRegistry;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationOrSourceWithdrawalAfterOriginalAdmissionRetiresOnlyTheProvenUnsubmittedAttempt(bool sourceChanges)
    {
        var directory = Path.Join(Path.GetTempPath(), "opencode", "unsent-original-" + Guid.NewGuid().ToString("N"));
        var scope = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration)!;
        var owner = Guid.NewGuid();
        using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var prepared = store.PrepareRequestedCard(owner, new DiscoveryRecommendation { TmdbId = 1234, MediaType = "movie", ScoringFeatures = new CandidateFeatures() }, DateTime.UtcNow.AddMinutes(-1), scope);
        var sends = 0;
        var submission = new SeerrDiscoveryService.CapturedSubmission(1234, "movie", null, null, null, null, scope)
        {
            BeforeSend = () =>
            {
                store.MarkPreparedSubmission(prepared);
                if (sourceChanges) Plugin.Instance.Configuration.SeerrUrl = "https://other.example.test";
                else cancellation.Cancel();
            },
            SendStarted = () => sends++
        };
        try
        {
            if (sourceChanges)
            {
                Assert.False((await _sut.SubmitCapturedRequestAsync(submission, cancellation.Token)).Success);
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.SubmitCapturedRequestAsync(submission, cancellation.Token));
            }
            Assert.Equal(0, sends);
            Assert.DoesNotContain(_handler.Requests, request => request.Method == HttpMethod.Post);
            Assert.Contains((1234, "movie"), store.GetPreparedRequestItems(owner, scope));
            store.FinishPreparedAttempt(prepared, submissionUncertain: false, definitelyUnaccepted: true);
            Assert.Empty(store.GetPreparedRequestItems(owner, scope));
            Assert.Empty(store.GetPendingRequestedItems(owner));
            Assert.Empty(store.LoadAll().SelectMany(result => result.Entries));
        }
        finally
        {
            store.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ASourceSwitchAtReceiptAcquisitionCannotAdmitAnIdentityRequestForTheOldServer()
    {
        var directory = Path.Join(Path.GetTempPath(), "opencode", "scoped-admission-" + Guid.NewGuid().ToString("N"));
        var owner = Guid.NewGuid();
        var source = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration)!;
        using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            ReceiptTimeProvider = new AdmissionClock(() => Plugin.Instance.Configuration.SeerrUrl = "https://other.example.test")
        };
        try
        {
            Assert.False(await store.RecordRequestedForSourceAsync(owner, 1234, "movie", source, TestContext.Current.CancellationToken));
            Assert.Empty(store.GetRequestedItems(owner));
            Assert.Empty(store.GetPendingRequestedItems(owner));
            Assert.Empty(store.LoadAll());
        }
        finally
        {
            store.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class AdmissionClock(Action action) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            action();
            return DateTimeOffset.UtcNow;
        }
    }

    public SeerrDiscoveryServiceHttpTests()
    {
        ControllerTestFactory.InitializePluginInstance();
        ControllerTestFactory.ResetPluginConfiguration();
        Plugin.Instance!.Configuration.SeerrUrl = "https://seerr.example.com";
        Plugin.Instance!.Configuration.SeerrApiKey = "test-api-key";

        _handler = new ScriptedHttpHandler();
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/1234", HttpStatusCode.OK, """{"id":1234,"mediaInfo":null}""");
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/tv/999", HttpStatusCode.OK, """{"id":999,"mediaInfo":null}""");

        _httpFactoryMock = new Mock<IHttpClientFactory>();
        _httpFactoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(_handler, disposeHandler: false));

        var history = new Mock<IWatchHistoryService>();
        var arr = new Mock<IArrIntegrationService>();
        var libraryManager = TestMockFactory.CreateLibraryManager();
        libraryManager.Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        var learned = new LearnedScoringStrategy(null, new Mock<ILogger<LearnedScoringStrategy>>().Object);
        var heuristic = new HeuristicScoringStrategy(genrePenaltyFloor: 1.0);
        var neural = new NeuralScoringStrategy(null, new Mock<ILogger<NeuralScoringStrategy>>().Object);
        var ensemble = new EnsembleScoringStrategy(
            learned, heuristic, neural, logger: new Mock<ILogger<EnsembleScoringStrategy>>().Object);
        var pluginLog = new Mock<IPluginLogService>();
        _cache = new DiscoveryCacheService(pluginLog.Object, new Mock<ILogger<DiscoveryCacheService>>().Object);
        var feedbackStore = new Mock<IDiscoveryFeedbackStore>();

        var perUserRegistry = new PerUserEnsembleRegistry(
            ensemble,
            null,
            null,
            new EnsembleBlendBounds(
                EnsembleScoringStrategy.DefaultAlphaMin,
                EnsembleScoringStrategy.DefaultAlphaMax,
                EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            pluginLog.Object);
        _perUserRegistry = perUserRegistry;

        _sut = new SeerrDiscoveryService(
            new(_httpFactoryMock.Object, history.Object, arr.Object, libraryManager.Object),
            new(perUserRegistry, _cache, feedbackStore.Object),
            new(pluginLog.Object, TestFixtures.TestMockFactory.CreateSecretProtector(), TestFixtures.TestMockFactory.CreateVirtualItemDetector(), new Mock<ILogger<SeerrDiscoveryService>>().Object));
    }

    public void Dispose()
    {
        _perUserRegistry.Dispose();
        _handler.Dispose();
        _cache.Dispose();
        ControllerTestFactory.ResetPluginConfiguration();
    }

    // SubmitRequestAsync

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUncertainPostNeverAcknowledgesSuccessOrLosesTheUncertaintySignal(bool timeout)
    {
        Exception failure = timeout ? new TaskCanceledException("provider timeout") : new HttpRequestException("connection lost after POST");
        _handler.ResponseOverride = (request, _) =>
        {
            if (request.Method == HttpMethod.Post) return Task.FromException<HttpResponseMessage>(failure);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":1234,"mediaInfo":null}""") });
        };
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.True(result.SubmissionUncertain);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task AQueuedSubmissionCannotReuseTheOldSourceAfterWaitingForAnEarlierAcceptedPost()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.ResponseOverride = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":1234,"mediaInfo":null}""") };
        };
        var first = _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Task<SeerrRequestResult>? queued = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            queued = _sut.SubmitRequestAsync(1234, "movie", 43, null, null, null, TestContext.Current.CancellationToken);
            Assert.False(queued.IsCompleted);
            Plugin.Instance!.Configuration.SeerrApiKey = "replacement-key";
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (queued is not null) await queued.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        Assert.True((await first).Success);
        Assert.False((await queued).Success);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Get);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task NativeReconciliationRestoresThePreparedOriginalWithoutACachedDeliveryAfterRestart(bool completedIdentity, bool failConfirmation, bool sourceChanges)
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-native-prepared-" + Guid.NewGuid().ToString("N"));
        var user = Guid.NewGuid();
        var generated = DateTime.UtcNow.AddMinutes(-20);
        var scope = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration)!;
        DateTime? requested = null;
        DateTime? watched = null;
        using (var original = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory))
        {
            var prepared = original.PrepareRequestedCard(user, new DiscoveryRecommendation { TmdbId = 700, MediaType = "movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .2 } }, generated, scope);
            original.MarkPreparedSubmission(prepared);
            if (completedIdentity)
            {
                original.RecordRequested(user, 700, "movie");
                original.MarkWatched(user, new HashSet<(int, string)> { (700, "movie") });
                var entry = Assert.Single(original.LoadForUser(user)!.Entries);
                requested = entry.RequestedAtUtc;
                watched = entry.WatchedAtUtc;
                Assert.True(entry.WasWatched);
                Assert.Null(entry.CardRequestedAtUtc);
            }
        }

        var retry = new ControlledWaitTimeProvider();
        var offline = failConfirmation;
        var writes = 0;
        using var restored = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            RetryTimeProvider = retry,
            WriteFeedback = (path, contents) =>
            {
                if (offline) throw new IOException("accepted original confirmation unavailable");
                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
                Interlocked.Increment(ref writes);
                if (sourceChanges) Plugin.Instance.Configuration.SeerrApiKey = "changed-after-confirmation";
            }
        };
        try
        {
            Assert.True(await _cache.SaveAsync([], TestContext.Current.CancellationToken));
            Assert.Empty(await _cache.LoadAsync(TestContext.Current.CancellationToken));
            _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, $$"""{"pageInfo":{"pages":1,"results":1},"results":[{"id":42,"jellyfinUserId":"{{user:N}}"}]}""");
            _handler.RegisterResponse(HttpMethod.Get, "requestedBy=42", HttpStatusCode.OK, """{"pageInfo":{"pages":1,"results":1},"results":[{"id":70,"status":2,"media":{"tmdbId":700,"mediaType":"movie","status":3}}]}""");
            var library = TestMockFactory.CreateLibraryManager();
            library.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
            var service = new SeerrDiscoveryService(
                new(_httpFactoryMock.Object, Mock.Of<IWatchHistoryService>(), Mock.Of<IArrIntegrationService>(), library.Object),
                new(_perUserRegistry, _cache, restored),
                new(Mock.Of<IPluginLogService>(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()));
            Assert.Equal(failConfirmation || sourceChanges ? 0 : 1, await service.ReconcileRequestedItemsAsync(user, TestContext.Current.CancellationToken));
            if (sourceChanges) Assert.Equal(1, writes);
            if (failConfirmation)
            {
                Assert.Throws<IOException>(() => restored.LoadAll());
                Assert.Contains((700, "movie"), restored.GetPendingRequestedItems(user));
                Assert.Empty(await _cache.LoadAsync(TestContext.Current.CancellationToken));
                offline = false;
                await retry.WaitForDeadlineAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                retry.ExpireDeadlines();
                var writer = (Task<bool>)typeof(DiscoveryFeedbackStore).GetField("_pendingGeneration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(restored)!;
                await writer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            }

            var recovered = Assert.Single(Assert.Single(restored.LoadAll()).Entries);
            Assert.Equal(.2, recovered.ScoringFeatures!.GenreSimilarity);
            Assert.Equal(generated, recovered.ShownAtUtc);
            if (completedIdentity)
            {
                Assert.Equal(requested, recovered.RequestedAtUtc);
                Assert.Equal(watched, recovered.WatchedAtUtc);
                Assert.True(recovered.WasWatched);
            }

            Assert.Empty(restored.GetPreparedRequestItems(user, scope));
            Assert.Empty(await _cache.LoadAsync(TestContext.Current.CancellationToken));
            Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        }
        finally
        {
            restored.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FailedNegativeObservationAndDormantCopyRetainTheOriginalUntilACompleteRequestGetConfirmsIt()
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-negative-snapshot-" + Guid.NewGuid().ToString("N"));
        var user = Guid.NewGuid();
        var clock = new RequestReceiptClock { Now = DateTime.UtcNow.AddMinutes(-40) };
        var generated = clock.Now.AddMinutes(-1);
        var scope = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration)!;
        var failObservation = false;
        var failArchive = false;
        var archiveDirectory = Path.Join(directory, "jellyfin-helper-deferred-request-intents");
        using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            ReceiptTimeProvider = clock,
            WriteRecovery = (path, contents) =>
            {
                if (failObservation || (failArchive && Path.GetDirectoryName(path) == archiveDirectory))
                {
                    throw new IOException("unresolved intent transition unavailable");
                }

                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            }
        };
        try
        {
            var prepared = store.PrepareRequestedCard(user, new DiscoveryRecommendation
            {
                TmdbId = 700, MediaType = "movie", Title = "unresolved original", KnownPeople = ["original person"],
                ScoringFeatures = new CandidateFeatures { GenreSimilarity = .2 }
            }, generated, scope);
            store.MarkPreparedSubmission(prepared);
            store.FinishPreparedAttempt(prepared, submissionUncertain: true);
            var preparedDirectory = Path.Join(directory, "jellyfin-helper-request-intents");
            var originalPath = Assert.Single(Directory.GetFiles(preparedDirectory, "*.json"));
            var originalContents = await File.ReadAllTextAsync(originalPath, TestContext.Current.CancellationToken);
            _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, $$"""{"pageInfo":{"pages":1,"results":1},"results":[{"id":42,"jellyfinUserId":"{{user:N}}"}]}""");
            _handler.RegisterResponse(HttpMethod.Get, "requestedBy=42", HttpStatusCode.OK, """{"pageInfo":{"pages":1,"results":0},"results":[]}""");
            var library = TestMockFactory.CreateLibraryManager();
            library.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
            var log = new Mock<IPluginLogService>();
            var service = new SeerrDiscoveryService(
                new(_httpFactoryMock.Object, Mock.Of<IWatchHistoryService>(), Mock.Of<IArrIntegrationService>(), library.Object),
                new(_perUserRegistry, _cache, store),
                new(log.Object, TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()));

            clock.Now = clock.Now.AddMinutes(20);
            failObservation = true;
            Assert.Equal(0, await service.ReconcileRequestedItemsAsync(user, TestContext.Current.CancellationToken));
            Assert.Equal(originalContents, await File.ReadAllTextAsync(originalPath, TestContext.Current.CancellationToken));
            Assert.Null(new DiscoveryFeedbackRecoveryJournal(preparedDirectory, (_, _) => { }).Get(prepared.Id).FirstNegativeAtUtc);
            Assert.Empty(store.LoadAll());

            failObservation = false;
            clock.Now = clock.Now.AddMinutes(5);
            Assert.Equal(0, await service.ReconcileRequestedItemsAsync(user, TestContext.Current.CancellationToken));
            var observed = await File.ReadAllTextAsync(originalPath, TestContext.Current.CancellationToken);
            Assert.NotNull(new DiscoveryFeedbackRecoveryJournal(preparedDirectory, (_, _) => { }).Get(prepared.Id).FirstNegativeAtUtc);
            failArchive = true;
            clock.Now = clock.Now.AddMinutes(5);
            Assert.Equal(0, await service.ReconcileRequestedItemsAsync(user, TestContext.Current.CancellationToken));
            Assert.Equal(observed, await File.ReadAllTextAsync(originalPath, TestContext.Current.CancellationToken));
            Assert.Contains((700, "movie"), store.GetPreparedRequestItems(user, scope));
            Assert.Empty(store.GetRequestedItems(user));
            Assert.Empty(store.LoadAll());
            log.Verify(value => value.LogWarning(It.IsAny<string>(), It.Is<string>(message => message.Contains("retain unresolved request originals", StringComparison.Ordinal) && message.Contains("HResult=", StringComparison.Ordinal)), null, It.IsAny<ILogger?>()), Times.Exactly(2));
            Assert.DoesNotContain(log.Invocations, call => call.Method.Name == nameof(IPluginLogService.LogWarning) && call.Arguments[1] is string message && message.Contains("unresolved intent transition unavailable", StringComparison.Ordinal));

            failArchive = false;
            clock.Now = clock.Now.AddMinutes(5);
            Assert.Equal(0, await service.ReconcileRequestedItemsAsync(user, TestContext.Current.CancellationToken));
            Assert.False(File.Exists(originalPath));
            Assert.Single(Directory.GetFiles(archiveDirectory, "*.json"));
            Assert.Empty(store.LoadAll());

            _handler.RegisterResponse(HttpMethod.Get, "requestedBy=42", HttpStatusCode.OK, """{"pageInfo":{"pages":1,"results":1},"results":[{"id":70,"status":2,"media":{"tmdbId":700,"mediaType":"movie","status":3}}]}""");
            Assert.Equal(1, await service.ReconcileRequestedItemsAsync(user, TestContext.Current.CancellationToken));
            var recovered = Assert.Single(Assert.Single(store.LoadAll()).Entries);
            Assert.Equal("unresolved original", recovered.Title);
            Assert.Equal(.2, recovered.ScoringFeatures!.GenreSimilarity);
            Assert.Equal(generated, recovered.ShownAtUtc);
            Assert.Equal(new[] { "original person" }, recovered.KnownPeople);
            Assert.Empty(store.GetPreparedRequestItems(user, scope));
            Assert.Empty(Directory.GetFiles(archiveDirectory, "*.json"));
            Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
            Assert.Equal(5, _handler.Requests.Count(request => request.Path.Contains("requestedBy=42", StringComparison.Ordinal)));
        }
        finally
        {
            store.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class RequestReceiptClock : TimeProvider
    {
        internal DateTime Now { get; set; }

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturedSubmissionCannotUseAWithdrawnSourceBeforeOrAfterItsBlockingStatusCheck(bool afterStatus)
    {
        var scope = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance!.Configuration);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.ResponseOverride = async (request, token) =>
        {
            if (request.Method != HttpMethod.Get) throw new InvalidOperationException("Withdrawn submissions must not POST.");
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":1234,"mediaInfo":null}""") };
        };
        if (!afterStatus) Plugin.Instance.Configuration.SeerrApiKey = "changed-key";
        var submission = _sut.SubmitCapturedRequestAsync(new SeerrDiscoveryService.CapturedSubmission(1234, "movie", 42, null, null, null, scope), TestContext.Current.CancellationToken);
        try
        {
            if (afterStatus)
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                Plugin.Instance.Configuration.SeerrApiKey = "changed-key";
            }
        }
        finally
        {
            release.TrySetResult();
        }

        var result = await submission.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.False(result.SubmissionUncertain);
        Assert.DoesNotContain(_handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(afterStatus ? 1 : 0, _handler.Requests.Count);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SubmitRequestAsync_ConfirmedExistingRequest_IsSuccessfulWithoutPosting(int status)
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/1234", HttpStatusCode.OK, $$"""{"id":1234,"mediaInfo":{"status":{{status}} } }""");
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.True(result.AlreadyRequested);
        Assert.DoesNotContain(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task OversizedStatusBodyCannotAuthorizeARequestAndDoesNotEscapeAsAnUnhandledFailure()
    {
        var bytes = Jellyfin.Plugin.JellyfinHelper.Services.Common.HttpResponseReader.MetadataMaxBytes;
        var body = "{\"id\":1234,\"mediaInfo\":null,\"overview\":\"" + new string('x', bytes) + "\"}";
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/1234", HttpStatusCode.OK, body);
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.DoesNotContain(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task SubmitRequestAsync_OwnershipAlone_IsNotPositiveRequestFeedback(int status)
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/1234", HttpStatusCode.OK, $$"""{"id":1234,"mediaInfo":{"status":{{status}} } }""");
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.False(result.AlreadyRequested);
        Assert.DoesNotContain(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task SubmitRequestAsync_TvTitleStatus_DoesNotPreventRequestingMissingSeasons(int status)
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/tv/999", HttpStatusCode.OK,
            $$"""{"id":999,"mediaInfo":{"mediaType":"tv","status":{{status}},"seasons":[{"seasonNumber":1,"status":{{status}} },{"seasonNumber":2,"status":1}] } }""");
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");
        var result = await _sut.SubmitRequestAsync(999, "tv", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.False(result.AlreadyRequested);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
        using var payload = JsonDocument.Parse(_handler.LastRequestBody!);
        Assert.Equal("tv", payload.RootElement.GetProperty("mediaType").GetString());
        Assert.Equal("all", payload.RootElement.GetProperty("seasons").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task SubmitRequestAsync_TvNoNewSeasons_IsExistingIntentOnlyAfterSubmittingAndConfirming(HttpStatusCode responseCode)
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/tv/999", HttpStatusCode.OK, """{"id":999,"mediaInfo":{"status":2}}""");
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", responseCode, "No seasons available to request");
        var result = await _sut.SubmitRequestAsync(999, "tv", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.True(result.AlreadyRequested);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(2, _handler.Requests.Count(request => request.Method == HttpMethod.Get));
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task SingleResponseBudgetDoesNotBlockTheIndependentDuplicateRequestConfirmation(HttpStatusCode responseCode)
    {
        using var coordinator = new ProviderRequestCoordinator(new ResourceBudget(() => new ResourceUsage(0, 100, 0, 512 * 1024 * 1024, 4)));
        Assert.Equal(1, coordinator.ConcurrentResponseLimit);
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr") { InnerHandler = _handler });
        _httpFactoryMock.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(client);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/tv/999", HttpStatusCode.OK, """{"id":999,"mediaInfo":{"status":2}}""");
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", responseCode, "No seasons available to request");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var result = await _sut.SubmitRequestAsync(999, "tv", 42, null, null, null, deadline.Token);
        Assert.True(result.Success);
        Assert.True(result.AlreadyRequested);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(2, _handler.Requests.Count(request => request.Method == HttpMethod.Get));
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, true)]
    [InlineData(HttpStatusCode.Conflict, true)]
    [InlineData(HttpStatusCode.Accepted, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    public async Task DuplicateConfirmationDoesNotReadOrBufferThePostDiagnosticBody(HttpStatusCode responseCode, bool confirmed)
    {
        var posted = false;
        CountedResponse? postResponse = null;
        using var diagnostic = new UnreadableDiagnosticContent();
        _handler.ResponseOverride = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posted = true;
                postResponse = new CountedResponse(responseCode) { Content = diagnostic };
                return Task.FromResult<HttpResponseMessage>(postResponse);
            }

            if (posted)
            {
                Assert.True(diagnostic.WasDisposed);
                Assert.Equal(1, postResponse!.Disposals);
            }
            return Task.FromResult(Response(HttpStatusCode.OK, $$"""{"id":1234,"mediaInfo":{"status":{{(posted && confirmed ? 2 : 1)}} } }"""));
        };
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(confirmed, result.Success);
        Assert.Equal(confirmed, result.AlreadyRequested);
        Assert.Equal(0, diagnostic.BodyReads);
        Assert.Equal(2, _handler.Requests.Count(request => request.Method == HttpMethod.Get));
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(1, postResponse!.Disposals);
    }

    private sealed class CountedResponse(HttpStatusCode status) : HttpResponseMessage(status)
    {
        internal int Disposals { get; private set; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposals++;
            base.Dispose(disposing);
        }
    }

    private sealed class UnreadableDiagnosticContent : HttpContent
    {
        internal int BodyReads { get; private set; }
        internal bool WasDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            BodyReads++;
            return Task.FromException(new IOException("The diagnostic body must not gate duplicate confirmation."));
        }

        protected override bool TryComputeLength(out long length) { length = HttpResponseReader.MetadataMaxBytes + 1L; return true; }
        protected override void Dispose(bool disposing) { WasDisposed = true; base.Dispose(disposing); }
    }

    [Fact]
    public async Task SingleResponseBudgetAllowsServiceDetailsAfterTheListBodyHasBeenConsumed()
    {
        using var coordinator = new ProviderRequestCoordinator(new ResourceBudget(() => new ResourceUsage(0, 100, 0, 512 * 1024 * 1024, 4)));
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr") { InnerHandler = _handler });
        _httpFactoryMock.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(client);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.OK, """[{"id":5,"name":"Radarr"}]""");
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr/5", HttpStatusCode.OK, """{"id":5,"profiles":[{"id":100,"name":"1080p"}],"rootFolders":[{"path":"/movies"}]}""");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var server = Assert.Single(await _sut.GetServiceInfoAsync("radarr", deadline.Token));
        Assert.Single(server.Profiles);
        Assert.Single(server.RootFolders);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task ServiceListResponseIsDisposedExactlyOnceBeforeEnrichmentStarts()
    {
        CountedResponse? listResponse = null;
        _handler.ResponseOverride = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/service/radarr")
            {
                listResponse = new CountedResponse(HttpStatusCode.OK) { Content = new StringContent("[{\"id\":5,\"name\":\"Radarr\"}]") };
                return Task.FromResult<HttpResponseMessage>(listResponse);
            }

            Assert.Equal(1, listResponse!.Disposals);
            return Task.FromResult(Response(HttpStatusCode.OK, "{\"id\":5,\"profiles\":[{\"id\":100,\"name\":\"1080p\"}]}"));
        };
        var server = Assert.Single(await _sut.GetServiceInfoAsync("radarr", TestContext.Current.CancellationToken));
        Assert.Single(server.Profiles);
        Assert.Equal(1, listResponse!.Disposals);
    }

    [Fact]
    public async Task SubmitRequestAsync_TvExistingSeason_DoesNotMaskSeerrPermissionFailures()
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/tv/999", HttpStatusCode.OK, """{"id":999,"mediaInfo":{"status":2}}""");
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Forbidden, "Permission denied");
        var result = await _sut.SubmitRequestAsync(999, "tv", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.False(result.AlreadyRequested);
        Assert.Contains("403", result.Message, StringComparison.Ordinal);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SubmitRequestAsync_DeletedMovie_IsRequestableAgain()
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/1234", HttpStatusCode.OK, """{"id":1234,"mediaInfo":{"status":7}}""");
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.False(result.AlreadyRequested);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SubmitRequestAsync_BlocklistedMovieWithOldRequest_DoesNotBecomePositiveIntent()
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/1234", HttpStatusCode.OK, """{"id":1234,"mediaInfo":{"status":6,"requests":[{"status":2,"is4k":false}]}}""");
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Forbidden, "Blocklisted");
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.False(result.AlreadyRequested);
        Assert.Contains("403", result.Message, StringComparison.Ordinal);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{broken")]
    [InlineData("{\"id\":999,\"mediaInfo\":{\"status\":2}}")]
    [InlineData("{\"id\":1234,\"mediaType\":\"tv\",\"mediaInfo\":{\"status\":2}}")]
    public async Task SubmitRequestAsync_InvalidStatus_NeverPostsOrClaimsSuccess(string body)
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/1234", HttpStatusCode.OK, body);
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.False(result.AlreadyRequested);
        Assert.DoesNotContain(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, 2, true)]
    [InlineData(HttpStatusCode.Accepted, 2, true)]
    [InlineData(HttpStatusCode.Conflict, 1, false)]
    [InlineData(HttpStatusCode.Accepted, 1, false)]
    [InlineData(HttpStatusCode.Forbidden, 2, false)]
    [InlineData(HttpStatusCode.BadRequest, 2, false)]
    [InlineData(HttpStatusCode.InternalServerError, 2, false)]
    public async Task SubmitRequestAsync_ConflictIsOnlySuccessAfterFreshConfirmation(HttpStatusCode responseCode, int laterStatus, bool success)
    {
        var posted = false;
        _handler.ResponseOverride = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posted = true;
                return Task.FromResult(Response(responseCode, "duplicate request"));
            }

            return Task.FromResult(Response(HttpStatusCode.OK, $$"""{"id":1234,"mediaInfo":{"status":{{(posted ? laterStatus : 1)}} } }"""));
        };
        var result = await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        Assert.Equal(success, result.Success);
        Assert.Equal(success, result.AlreadyRequested);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(responseCode is HttpStatusCode.Conflict or HttpStatusCode.Accepted ? 2 : 1, _handler.Requests.Count(request => request.Method == HttpMethod.Get));
    }

    [Theory]
    [InlineData(false, "movie")]
    [InlineData(true, "movie")]
    [InlineData(false, "tv")]
    [InlineData(true, "tv")]
    public async Task SubmitRequestAsync_SimultaneousUsers_OnlyPostOnceEvenWhenDetailsLag(bool secondCheckFails, string mediaType)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        var enteredPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        _handler.ResponseOverride = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                enteredPost.SetResult();
                await releasePost.Task.WaitAsync(token);
                return Response(HttpStatusCode.Created, "{}");
            }

            return ++checks == 2 && secondCheckFails
                ? Response(HttpStatusCode.ServiceUnavailable, "")
                : Response(HttpStatusCode.OK, """{"id":1234,"mediaInfo":null}""");
        };
        var first = _sut.SubmitRequestAsync(1234, mediaType, 42, null, null, null, TestContext.Current.CancellationToken);
        await enteredPost.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = _sut.SubmitRequestAsync(1234, " " + mediaType.ToUpperInvariant() + " ", 43, null, null, null, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        releasePost.SetResult();
        var results = await Task.WhenAll(first, second);
        Assert.True(results[0].Success);
        Assert.False(results[0].AlreadyRequested);
        Assert.Equal(!secondCheckFails, results[1].Success);
        Assert.Equal(!secondCheckFails, results[1].AlreadyRequested);
        Assert.Equal(2, checks);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
        using var payload = JsonDocument.Parse(_handler.LastRequestBody!);
        Assert.Equal(42, payload.RootElement.GetProperty("userId").GetInt32());
        Assert.Equal(mediaType, payload.RootElement.GetProperty("mediaType").GetString());
    }

    [Fact]
    public async Task SubmitRequestAsync_CancelledWaiter_DoesNotCancelTheOwnerOrPoisonLaterRequests()
    {
        var enteredPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = false;
        _handler.ResponseOverride = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                enteredPost.SetResult();
                await releasePost.Task.WaitAsync(token);
                posted = true;
                return Response(HttpStatusCode.Created, "{}");
            }

            return Response(HttpStatusCode.OK, $$"""{"id":1234,"mediaInfo":{"status":{{(posted ? 2 : 1)}} } }""");
        };
        var first = _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        await enteredPost.Task.WaitAsync(TestContext.Current.CancellationToken);
        using var cancel = new CancellationTokenSource();
        var second = _sut.SubmitRequestAsync(1234, "movie", 43, null, null, null, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        releasePost.SetResult();
        Assert.True((await first).Success);
        var later = await _sut.SubmitRequestAsync(1234, "movie", 44, null, null, null, TestContext.Current.CancellationToken);
        Assert.True(later.Success);
        Assert.True(later.AlreadyRequested);
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json) };

    [Fact]
    public async Task SubmitRequestAsync_FailedOwner_DoesNotTurnTheWaitingUsersRequestIntoDuplicateFeedback()
    {
        var enteredPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        _handler.ResponseOverride = async (request, token) =>
        {
            if (request.Method != HttpMethod.Post) return Response(HttpStatusCode.OK, """{"id":1234,"mediaInfo":null}""");
            if (++posts == 1)
            {
                enteredPost.SetResult();
                await releasePost.Task.WaitAsync(token);
                return Response(HttpStatusCode.Forbidden, "permission denied");
            }

            return Response(HttpStatusCode.Created, "{}");
        };
        var first = _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        await enteredPost.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = _sut.SubmitRequestAsync(1234, "movie", 43, null, null, null, TestContext.Current.CancellationToken);
        releasePost.SetResult();
        var results = await Task.WhenAll(first, second);
        Assert.False(results[0].Success);
        Assert.True(results[1].Success);
        Assert.All(results, result => Assert.False(result.AlreadyRequested));
        Assert.Equal(2, posts);
    }

    [Fact]
    public async Task SubmitRequestAsync_SameIdDifferentMediaTypes_DoNotShareTheRequestLock()
    {
        var enteredPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.ResponseOverride = async (request, token) =>
        {
            if (request.Method != HttpMethod.Post) return Response(HttpStatusCode.OK, """{"id":1234,"mediaInfo":null}""");
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (payload.RootElement.GetProperty("mediaType").GetString() == "movie")
            {
                enteredPost.SetResult();
                await releasePost.Task.WaitAsync(token);
            }

            return Response(HttpStatusCode.Created, "{}");
        };
        var movie = _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, TestContext.Current.CancellationToken);
        await enteredPost.Task.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            var tv = await _sut.SubmitRequestAsync(1234, "tv", 43, null, null, null, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(tv.Success);
            Assert.False(tv.AlreadyRequested);
            Assert.False(movie.IsCompleted);
        }
        finally
        {
            releasePost.SetResult();
        }

        Assert.True((await movie).Success);
        Assert.Equal(2, _handler.Requests.Count(request => request.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task SubmitRequestAsync_HappyPath_MovieRequest_ReturnsSuccess()
    {
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");

        var (success, message) = await _sut.SubmitRequestAsync(
            1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.True(success);
        Assert.Contains("submitted", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitRequestAsync_HappyPath_TvRequest_IncludesSeasonsAllInPayload()
    {
        // BUG GUARD: Overseerr crashes if TV requests omit "seasons". The service must always add "seasons": "all" for tv requests.
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");

        var (success, _) = await _sut.SubmitRequestAsync(
            999, "TV", null, null, null, null, CancellationToken.None);

        Assert.True(success);
        Assert.NotNull(_handler.LastRequestBody);
        Assert.Contains("\"seasons\"", _handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("\"all\"", _handler.LastRequestBody!, StringComparison.Ordinal);
        // Media type must be lowercased before wire submission (case-sensitive check).
        Assert.Contains("\"mediaType\"", _handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("\"tv\"", _handler.LastRequestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmitRequestAsync_MovieRequest_DoesNotIncludeSeasonsField()
    {
        // Symmetric to the TV BUG GUARD above: movie requests must NOT carry the seasons
        // field. Sending it may confuse Radarr backends that don't understand the key.
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");

        await _sut.SubmitRequestAsync(1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.NotNull(_handler.LastRequestBody);
        Assert.DoesNotContain("\"seasons\"", _handler.LastRequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmitRequestAsync_ServerReturnsError_ReturnsFailureWithStatusCode()
    {
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Conflict, "duplicate request");

        var (success, message) = await _sut.SubmitRequestAsync(
            1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.False(success);
        // Only the status code, not the body, must be surfaced to the caller (info-disclosure guard).
        Assert.Contains("409", message, StringComparison.Ordinal);
        Assert.DoesNotContain("duplicate", message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(-1, null, "serverId")]
    [InlineData(null, -5, "profileId")]
    public async Task SubmitRequestAsync_NegativeId_ReturnsFailure(int? serverId, int? profileId, string expectedToken)
    {
        var (success, message) = await _sut.SubmitRequestAsync(
            1234, "movie", null, serverId, profileId, null, CancellationToken.None);

        Assert.False(success);
        Assert.Contains(expectedToken, message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitRequestAsync_InvalidBaseUrl_ReturnsFailure()
    {
        Plugin.Instance!.Configuration.SeerrUrl = "not-a-url";

        var (success, message) = await _sut.SubmitRequestAsync(
            1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Invalid", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitRequestAsync_FtpBaseUrl_ReturnsFailure()
    {
        // Only http/https allowed - file://, ftp://, javascript: etc must be rejected.
        Plugin.Instance!.Configuration.SeerrUrl = "ftp://seerr.example.com";

        var (success, _) = await _sut.SubmitRequestAsync(
            1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.False(success);
    }

    [Fact]
    public async Task SubmitRequestAsync_HttpRequestException_ReturnsFailure()
    {
        _handler.ThrowNext = new HttpRequestException("connection refused");

        var (success, message) = await _sut.SubmitRequestAsync(
            1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.False(success);
        Assert.Contains("failed", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitRequestAsync_UpstreamTimeout_ReturnsTimeoutMessage()
    {
        // TaskCanceledException without cancellationToken firing represents a timeout.
        _handler.ThrowNext = new TaskCanceledException("timeout");

        var (success, message) = await _sut.SubmitRequestAsync(
            1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.False(success);
        Assert.Contains("timed out", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitRequestAsync_UserIdIncludedInPayloadWhenPositive()
    {
        // BUG GUARD: the earlier version of this test asserted `Contains("42")` on the raw JSON string, which also matches the existing mediaId 1234 - so a broken implementation that dropped the userId field entirely (or wrote the wrong value) would still pass.
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");

        await _sut.SubmitRequestAsync(1234, "movie", 42, null, null, null, CancellationToken.None);

        Assert.NotNull(_handler.LastRequestBody);

        using var payload = JsonDocument.Parse(_handler.LastRequestBody!);
        // The property MUST exist and carry exactly 42.
        Assert.True(payload.RootElement.TryGetProperty("userId", out var userIdElement),
            $"payload missing 'userId' property; body was: {_handler.LastRequestBody}");
        Assert.Equal(42, userIdElement.GetInt32());
        // Sanity: the mediaId was serialised alongside as expected - this makes the
        // parsing sanity check tight and future-proofs against accidental field renames.
        Assert.True(payload.RootElement.TryGetProperty("mediaId", out var mediaIdElement));
        Assert.Equal(1234, mediaIdElement.GetInt32());
    }

    [Fact]
    public async Task SubmitRequestAsync_ZeroSeerrUserId_NotIncludedInPayload()
    {
        // Contract: only positive user IDs are forwarded - 0 or null means "use API key owner".
        // A defensive test to prevent the payload from carrying a nonsense userId=0.
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");

        await _sut.SubmitRequestAsync(1234, "movie", 0, null, null, null, CancellationToken.None);

        Assert.NotNull(_handler.LastRequestBody);
        Assert.DoesNotContain("\"userId\"", _handler.LastRequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmitRequestAsync_RootFolderIncludedInPayloadWhenSet()
    {
        // Same rationale as SubmitRequestAsync_UserIdIncludedInPayloadWhenPositive: JsonDefaults.Options is indented, so we assert on property name + value pairs separately (not glued together) to stay resilient to whitespace formatting.
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");

        await _sut.SubmitRequestAsync(1234, "movie", null, 1, 2, "/movies/hd", CancellationToken.None);

        Assert.NotNull(_handler.LastRequestBody);
        Assert.Contains("\"rootFolder\"", _handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("/movies/hd", _handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("\"serverId\"", _handler.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("\"profileId\"", _handler.LastRequestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmitRequestAsync_CancellationTokenFired_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await _sut.SubmitRequestAsync(1234, "movie", null, null, null, null, cts.Token));
    }

    // GetSeerrUsersAsync

    [Fact]
    public async Task GetSeerrUsersAsync_SinglePage_ReturnsUsers()
    {
        const string json = """
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 2, "page": 1 },
          "results": [
            { "id": 1, "displayName": "alice", "jellyfinUserId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
            { "id": 2, "displayName": "bob",   "jellyfinUserId": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }
          ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, json);

        var users = await _sut.GetSeerrUsersAsync(CancellationToken.None);
        Assert.Equal(2, users.Count);
        Assert.Equal("alice", users[0].DisplayName);
    }

    [Fact]
    public async Task GetSeerrUsersAsync_MultiPage_FetchesAllPages()
    {
        // BUG GUARD: pagination loop must continue when results.Count == take AND currentPage < totalPages. Page 1 must return exactly 50 results (== take) so the loop does not early-exit on the "fewer than take results" guard before checking totalPages.

        // Build 50 users for page 1 (ids 1-50)
        var page1Results = string.Join(",\n", Enumerable.Range(1, 50).Select(i =>
            $"{{ \"id\": {i}, \"displayName\": \"user{i:D3}\", \"jellyfinUserId\": \"{i:D32}\" }}"));
        var page1Json = $$"""
        {
          "pageInfo": { "pages": 2, "pageSize": 50, "results": 51, "page": 1 },
          "results": [{{page1Results}}]
        }
        """;
        const string page2Json = """
        {
          "pageInfo": { "pages": 2, "pageSize": 50, "results": 51, "page": 2 },
          "results": [
            { "id": 51, "displayName": "carol", "jellyfinUserId": "cccccccccccccccccccccccccccccccc" }
          ]
        }
        """;

        _handler.RegisterResponse(HttpMethod.Get, "skip=0&sort=displayname", HttpStatusCode.OK, page1Json);
        _handler.RegisterResponse(HttpMethod.Get, "skip=50&sort=displayname", HttpStatusCode.OK, page2Json);

        var users = await _sut.GetSeerrUsersAsync(CancellationToken.None);

        Assert.Equal(51, users.Count);
        Assert.Contains(users, u => u.DisplayName == "user001");
        Assert.Contains(users, u => u.DisplayName == "carol");
    }

    [Fact]
    public async Task GetSeerrUsersAsync_UpstreamError_ReturnsEmptyList()
    {
        // BUG GUARD: A partial fetch must return empty rather than a truncated roster. Callers assume "not in the roster -> not linked".
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.InternalServerError, "boom");

        var users = await _sut.GetSeerrUsersAsync(CancellationToken.None);
        Assert.Empty(users);
    }

    [Fact]
    public async Task GetSeerrUsersAsync_NotConfigured_ReturnsEmpty()
    {
        Plugin.Instance!.Configuration.SeerrUrl = string.Empty;

        var users = await _sut.GetSeerrUsersAsync(CancellationToken.None);
        Assert.Empty(users);
    }

    // ResolveSeerrUserIdAsync

    [Fact]
    public async Task ResolveSeerrUserIdAsync_EmptyGuid_ReturnsNull()
    {
        var result = await _sut.ResolveSeerrUserIdAsync(Guid.Empty, CancellationToken.None);
        Assert.Null(result);
    }

    [Theory]
    [InlineData("D", 77)]
    [InlineData("N", 88)]
    public async Task ResolveSeerrUserIdAsync_MatchByGuidFormat_ReturnsUserId(string format, int expectedId)
    {
        // BUG GUARD: Seerr may store the Jellyfin ID with OR without hyphens. The service must normalise both sides before comparing.
        var jf = Guid.NewGuid();
        var stored = jf.ToString(format);
        var json = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [ { "id": {{expectedId}}, "displayName": "match", "jellyfinUserId": "{{stored}}" } ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, json);

        var result = await _sut.ResolveSeerrUserIdAsync(jf, CancellationToken.None);
        Assert.Equal(expectedId, result);
    }

    [Fact]
    public async Task ResolveSeerrUserIdAsync_NoMatch_ReturnsNull()
    {
        var json = """
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [ { "id": 99, "displayName": "stranger", "jellyfinUserId": "ffffffffffffffffffffffffffffffff" } ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, json);

        var result = await _sut.ResolveSeerrUserIdAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Null(result);
    }

    // GetServiceInfoAsync

    [Fact]
    public async Task GetServiceInfoAsync_InvalidServiceType_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _sut.GetServiceInfoAsync("plex", CancellationToken.None));
    }

    [Fact]
    public async Task GetServiceInfoAsync_NotConfigured_ReturnsEmpty()
    {
        Plugin.Instance!.Configuration.SeerrUrl = string.Empty;
        var services = await _sut.GetServiceInfoAsync("radarr", CancellationToken.None);
        Assert.Empty(services);
    }

    [Fact]
    public async Task GetServiceInfoAsync_HappyPath_EnrichesEachServer()
    {
        // First call: list of servers. Second call: details for server 5.
        const string listJson = """[ { "id": 5, "name": "Radarr", "isDefault": true, "is4k": false } ]""";
        const string detailJson = """
        {
          "id": 5,
          "name": "Radarr",
          "profiles": [ { "id": 100, "name": "1080p" } ],
          "rootFolders": [ { "path": "/movies" } ],
          "activeProfileId": 100,
          "activeDirectory": "/movies"
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.OK, listJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr/5", HttpStatusCode.OK, detailJson);

        var services = await _sut.GetServiceInfoAsync("radarr", CancellationToken.None);
        var svc = Assert.Single(services);
        Assert.Equal(5, svc.Id);
        Assert.Single(svc.Profiles);
        Assert.Single(svc.RootFolders);
        Assert.Equal(100, svc.ActiveProfileId);
    }

    [Fact]
    public async Task GetServiceInfoAsync_ListEndpointFails_ReturnsEmpty()
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.Unauthorized, "");

        var services = await _sut.GetServiceInfoAsync("radarr", CancellationToken.None);
        Assert.Empty(services);
    }

    [Fact]
    public async Task GetServiceInfoAsync_ListEndpointReturnsEmptyArray_ReturnsEmpty()
    {
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.OK, "[]");

        var services = await _sut.GetServiceInfoAsync("radarr", CancellationToken.None);
        Assert.Empty(services);
    }

    [Fact]
    public async Task GetServiceInfoAsync_DetailFails_ServerKeptWithoutProfiles()
    {
        // Contract: if detail fetch fails, the server is still returned in the list
        // (partial data is better than dropping known configuration).
        const string listJson = """[ { "id": 7, "name": "Radarr-Dev", "isDefault": true, "is4k": false } ]""";
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.OK, listJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr/7", HttpStatusCode.InternalServerError, "");

        var services = await _sut.GetServiceInfoAsync("radarr", CancellationToken.None);
        var svc = Assert.Single(services);
        Assert.Equal(7, svc.Id);
        Assert.Empty(svc.Profiles);
    }

    // GetUserRequestPermissionsAsync

    [Theory]
    [InlineData("music", "radarr", "media")]
    [InlineData("movie", "plex", "service")]
    public async Task GetUserRequestPermissionsAsync_InvalidType_ReturnsCannotRequest(string mediaType, string serviceType, string expectedToken)
    {
        var result = await _sut.GetUserRequestPermissionsAsync(
            Guid.NewGuid(), mediaType, serviceType, CancellationToken.None);
        Assert.False(result.CanRequest);
        Assert.Contains(expectedToken, result.DeniedReason ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetUserRequestPermissionsAsync_UsersListEmpty_ReturnsTransient()
    {
        // Empty roster (upstream error) means "temporary unavailable" - must set IsTransient=true.
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.InternalServerError, "");

        var result = await _sut.GetUserRequestPermissionsAsync(
            Guid.NewGuid(), "movie", "radarr", CancellationToken.None);

        Assert.False(result.CanRequest);
        Assert.True(result.IsTransient);
    }

    [Fact]
    public async Task GetUserRequestPermissionsAsync_UserNotInSeerr_ReturnsNonTransient()
    {
        // Roster fetched successfully but no matching user -> permanent denial, not transient.
        var json = """
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [ { "id": 1, "displayName": "someone", "jellyfinUserId": "ffffffffffffffffffffffffffffffff", "permissions": 0 } ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, json);

        var result = await _sut.GetUserRequestPermissionsAsync(
            Guid.NewGuid(), "movie", "radarr", CancellationToken.None);

        Assert.False(result.CanRequest);
        Assert.False(result.IsTransient);
    }

    // Happy-path branches for GetUserRequestPermissionsAsync.

    private static readonly Guid LinkedJellyfinUserId = new("11111111-2222-3333-4444-555555555555");
    private const string LinkedJellyfinUserIdJson = "11111111222233334444555555555555";

    [Fact]
    public async Task GetUserRequestPermissionsAsync_UserLacksRequestPermission_ReturnsCannotRequest()
    {
        // BUG GUARD: user is correctly linked (jellyfinUserId matches) but their permissions bitmask does NOT include Request (32), RequestMovie (1024), RequestTv (2048), or Admin (2).
        var json = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [
            { "id": 1, "displayName": "readonly-user", "jellyfinUserId": "{{LinkedJellyfinUserIdJson}}", "permissions": 64 }
          ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, json);

        var result = await _sut.GetUserRequestPermissionsAsync(
            LinkedJellyfinUserId, "movie", "radarr", CancellationToken.None);

        Assert.False(result.CanRequest);
        Assert.False(result.IsTransient);
        Assert.NotNull(result.DeniedReason);
        Assert.Contains("permission", result.DeniedReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetUserRequestPermissionsAsync_UserCanRequest_NoServicesConfigured_ReturnsSuccessWithEmptyProfiles()
    {
        // BUG GUARD: user has Request perm, service list is empty (Seerr admin never linked any Radarr/Sonarr).
        var userJson = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [
            { "id": 1, "displayName": "requester", "jellyfinUserId": "{{LinkedJellyfinUserIdJson}}", "permissions": 32 }
          ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, userJson);
        // Successful fetch but empty list - this is the "configured Seerr with no Arr servers" case.
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.OK, "[]");

        var result = await _sut.GetUserRequestPermissionsAsync(
            LinkedJellyfinUserId, "movie", "radarr", CancellationToken.None);

        Assert.True(result.CanRequest);
        Assert.False(result.IsTransient);
        Assert.Empty(result.Profiles);
    }

    [Fact]
    public async Task GetUserRequestPermissionsAsync_UserCanRequest_ServiceLookupFails_StillAllowsRequestWithoutProfiles()
    {
        // BUG GUARD: user has Request perm, but Seerr's /service/radarr endpoint fails (500 Internal Server Error).
        var userJson = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [
            { "id": 1, "displayName": "requester", "jellyfinUserId": "{{LinkedJellyfinUserIdJson}}", "permissions": 32 }
          ]
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, userJson);
        // Service list returns 500 -> GetServiceInfoWithStatusAsync returns ([], false).
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.InternalServerError, "");

        var result = await _sut.GetUserRequestPermissionsAsync(
            LinkedJellyfinUserId, "movie", "radarr", CancellationToken.None);

        Assert.True(result.CanRequest, "transient Seerr failure must not block requests");
        Assert.Empty(result.Profiles);
    }

    // Quality-profile exposure depends on user's permission level. Admin / ManageRequests / RequestAdvanced -> filterToDefault=false -> ALL profiles.

    [Fact]
    public async Task GetUserRequestPermissionsAsync_AdminUser_ExposesAllProfiles()
    {
        // BUG GUARD: admin users must receive ALL configured profiles (filterToDefault=false).
        var userJson = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [
            { "id": 1, "displayName": "admin-user", "jellyfinUserId": "{{LinkedJellyfinUserIdJson}}", "permissions": 2 }
          ]
        }
        """;
        const string listJson = """[ { "id": 1, "name": "Radarr", "isDefault": true, "is4k": false } ]""";
        const string detailJson = """
        {
          "id": 1, "name": "Radarr",
          "profiles": [ { "id": 100, "name": "HD" }, { "id": 200, "name": "4K" } ],
          "rootFolders": [ { "path": "/movies" } ],
          "activeProfileId": 100,
          "activeDirectory": "/movies"
        }
        """;

        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, userJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.OK, listJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr/1", HttpStatusCode.OK, detailJson);

        var result = await _sut.GetUserRequestPermissionsAsync(
            LinkedJellyfinUserId, "movie", "radarr", CancellationToken.None);

        Assert.True(result.CanRequest);
        // Admin -> all profiles exposed: HD (default) + 4K (non-default) - both for the single root folder.
        Assert.Equal(2, result.Profiles.Count);
        Assert.Contains(result.Profiles, p => p.ProfileId == 100);
        Assert.Contains(result.Profiles, p => p.ProfileId == 200);
    }

    [Fact]
    public async Task GetUserRequestPermissionsAsync_NormalUser_ExposesOnlyDefaultProfile()
    {
        // BUG GUARD: a user with only Request (32) must be restricted to the server's active profile.
        var userJson = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [
            { "id": 1, "displayName": "normal-user", "jellyfinUserId": "{{LinkedJellyfinUserIdJson}}", "permissions": 32 }
          ]
        }
        """;
        const string listJson = """[ { "id": 1, "name": "Radarr", "isDefault": true, "is4k": false } ]""";
        const string detailJson = """
        {
          "id": 1, "name": "Radarr",
          "profiles": [ { "id": 100, "name": "HD" }, { "id": 200, "name": "4K" } ],
          "rootFolders": [ { "path": "/movies" } ],
          "activeProfileId": 100,
          "activeDirectory": "/movies"
        }
        """;

        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, userJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.OK, listJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr/1", HttpStatusCode.OK, detailJson);

        var result = await _sut.GetUserRequestPermissionsAsync(
            LinkedJellyfinUserId, "movie", "radarr", CancellationToken.None);

        Assert.True(result.CanRequest);
        // Normal user -> only the default (active) profile.
        var profile = Assert.Single(result.Profiles);
        Assert.Equal(100, profile.ProfileId);
        Assert.Equal("HD", profile.ProfileName);
        Assert.True(profile.IsDefault);
    }

    [Fact]
    public async Task GetUserRequestPermissionsAsync_RequestAdvancedUser_ExposesAllProfiles()
    {
        // Users with RequestAdvanced (2097152) should be treated the same as admin for profile exposure. This verifies the CanSelectQualityProfile() path that grants full-profile access via RequestAdvanced without also having Admin/ManageRequests.
        var userJson = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [
            { "id": 1, "displayName": "power-user", "jellyfinUserId": "{{LinkedJellyfinUserIdJson}}", "permissions": 2097184 }
          ]
        }
        """;
        // permissions: 32 (Request) | 2097152 (RequestAdvanced) = 2097184
        const string listJson = """[ { "id": 1, "name": "Radarr", "isDefault": true, "is4k": false } ]""";
        const string detailJson = """
        {
          "id": 1, "name": "Radarr",
          "profiles": [ { "id": 100, "name": "HD" }, { "id": 200, "name": "4K" } ],
          "rootFolders": [ { "path": "/movies" } ],
          "activeProfileId": 100,
          "activeDirectory": "/movies"
        }
        """;

        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, userJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr", HttpStatusCode.OK, listJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/radarr/1", HttpStatusCode.OK, detailJson);

        var result = await _sut.GetUserRequestPermissionsAsync(
            LinkedJellyfinUserId, "movie", "radarr", CancellationToken.None);

        Assert.True(result.CanRequest);
        Assert.Equal(2, result.Profiles.Count);
    }

    [Fact]
    public async Task GetUserRequestPermissionsAsync_SonarrServiceType_HappyPath_AdminUser()
    {
        // Verifies that "sonarr" is accepted as a valid serviceType and routes to the correct
        // /api/v1/service/sonarr endpoint. Previously, only radarr paths were exercised.
        var userJson = $$"""
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 1, "page": 1 },
          "results": [
            { "id": 1, "displayName": "admin-user", "jellyfinUserId": "{{LinkedJellyfinUserIdJson}}", "permissions": 2 }
          ]
        }
        """;
        const string listJson = """[ { "id": 3, "name": "Sonarr", "isDefault": true, "is4k": false } ]""";
        const string detailJson = """
        {
          "id": 3, "name": "Sonarr",
          "profiles": [ { "id": 10, "name": "HDTV" } ],
          "rootFolders": [ { "path": "/tv" } ],
          "activeProfileId": 10,
          "activeDirectory": "/tv"
        }
        """;

        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, userJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/sonarr", HttpStatusCode.OK, listJson);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/service/sonarr/3", HttpStatusCode.OK, detailJson);

        var result = await _sut.GetUserRequestPermissionsAsync(
            LinkedJellyfinUserId, "tv", "sonarr", CancellationToken.None);

        Assert.True(result.CanRequest);
        var resultProfile = Assert.Single(result.Profiles);
        Assert.Equal(10, resultProfile.ProfileId);
    }

    // Config-boundary guards, cancellation, pagination and header-injection defence

    [Fact]
    public void MaxVisiblePerUser_ExplicitInterfaceMember_ReturnsTen()
    {
        // The API layer trims the persisted pool down to this count; it must match the
        // internal const the frontend relies on (10 visible items per user).
        Assert.Equal(10, ((ISeerrDiscoveryService)_sut).MaxVisiblePerUser);
    }

    [Fact]
    public async Task SubmitRequestAsync_WhitespaceSeerrUrl_ReturnsNotConfigured()
    {
        // Empty URL trips the not-configured guard BEFORE any URL validation - distinct
        // from the invalid-URL path which returns "Invalid Seerr configuration".
        Plugin.Instance!.Configuration.SeerrUrl = string.Empty;

        var (success, message) = await _sut.SubmitRequestAsync(
            1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.False(success);
        Assert.Contains("not configured", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitRequestAsync_RootFolderWithTraversal_ThrowsArgumentException()
    {
        // Path traversal must be rejected at the service boundary before any HTTP call.
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            _sut.SubmitRequestAsync(1234, "movie", null, null, null, "/movies/../etc", CancellationToken.None));

        Assert.Equal("rootFolder", ex.ParamName);
    }

    [Fact]
    public async Task SubmitRequestAsync_ApiKeyWithCrlf_ReturnsInvalidConfiguration()
    {
        // A CRLF-laced key passes the whitespace guard but must be blocked by EnsureApiKeyHeaderSafe (HTTP header-injection defence).
        Plugin.Instance!.Configuration.SeerrApiKey = "key\r\ninject";
        _handler.RegisterResponse(HttpMethod.Post, "/api/v1/request", HttpStatusCode.Created, "{}");

        var (success, message) = await _sut.SubmitRequestAsync(
            1234, "movie", null, null, null, null, CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Invalid", message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(_handler.LastRequestBody);
    }

    [Fact]
    public async Task GetSeerrUsersAsync_MalformedBaseUrl_ReturnsEmpty()
    {
        // A non-empty but unparseable URL passes the whitespace guard and trips
        // ValidateSeerrConfig's UriFormatException - which must be swallowed into an
        // empty roster, never surfaced.
        Plugin.Instance!.Configuration.SeerrUrl = "not-a-url";

        var users = await _sut.GetSeerrUsersAsync(CancellationToken.None);

        Assert.Empty(users);
    }

    [Fact]
    public async Task GetSeerrUsersAsync_EmptyResultsPage_StopsAndReturnsEmpty()
    {
        // A page with an empty results array must exit the loop cleanly (fetch complete),
        // yielding an empty roster without erroring.
        const string json = """
        {
          "pageInfo": { "pages": 1, "pageSize": 50, "results": 0, "page": 1 },
          "results": []
        }
        """;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/user", HttpStatusCode.OK, json);

        var users = await _sut.GetSeerrUsersAsync(CancellationToken.None);

        Assert.Empty(users);
    }

    [Fact]
    public async Task GetSeerrUsersAsync_CancelledToken_ThrowsOperationCanceled()
    {
        // A pre-cancelled token must propagate as OCE from the pagination loop's
        // ThrowIfCancellationRequested - cancellation is never swallowed into an empty roster.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _sut.GetSeerrUsersAsync(cts.Token));
    }

    [Fact]
    public async Task GetSeerrUsersAsync_TransportException_ReturnsEmpty()
    {
        // A transport failure (not cancellation) must be caught and yield an empty roster
        // rather than surfacing a partial or failed fetch.
        _handler.ThrowNext = new HttpRequestException("connection refused");

        var users = await _sut.GetSeerrUsersAsync(CancellationToken.None);

        Assert.Empty(users);
    }

    [Fact]
    public async Task GetSeerrUsersAsync_ExceedsPageSafetyCap_ReturnsWithoutInfiniteLoop()
    {
        // Every page reports 50 results and a page count far above the 20-page safety cap so neither early-exit guard fires.
        for (var skip = 0; skip <= 950; skip += 50)
        {
            var results = string.Join(",\n", Enumerable.Range(skip + 1, 50).Select(i =>
                $"{{ \"id\": {i}, \"displayName\": \"user{i}\", \"jellyfinUserId\": \"{i:D32}\" }}"));
            var json = $$"""
            {
              "pageInfo": { "pages": 100, "pageSize": 50, "results": 5000, "page": {{(skip / 50) + 1}} },
              "results": [{{results}}]
            }
            """;
            _handler.RegisterResponse(HttpMethod.Get, $"skip={skip}&sort=displayname", HttpStatusCode.OK, json);
        }

        var users = await _sut.GetSeerrUsersAsync(CancellationToken.None);

        // Incomplete (capped) fetch is not surfaced as a truncated roster.
        Assert.Empty(users);
    }

    [Fact]
    public async Task GetServiceInfoAsync_PluginInstanceNull_ReturnsEmpty()
    {
        // Null plugin config is a valid state - the method must return an empty list, not throw.
        ControllerTestFactory.TeardownPluginInstance();
        try
        {
            var services = await _sut.GetServiceInfoAsync("radarr", CancellationToken.None);
            Assert.Empty(services);
        }
        finally
        {
            ControllerTestFactory.InitializePluginInstance();
        }
    }

    [Fact]
    public async Task GetServiceInfoAsync_MalformedBaseUrl_ReturnsEmpty()
    {
        // A non-empty but unparseable URL trips ValidateSeerrConfig; the invalid-config catch
        // returns an empty list rather than throwing.
        Plugin.Instance!.Configuration.SeerrUrl = "not-a-url";

        var services = await _sut.GetServiceInfoAsync("radarr", CancellationToken.None);

        Assert.Empty(services);
    }

    [Fact]
    public async Task GetServiceInfoAsync_CancelledToken_ThrowsOperationCanceled()
    {
        // The service-list SendAsync throws OCE under a cancelled token; the outer
        // cancellation guard must re-throw rather than mapping to an empty list.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _sut.GetServiceInfoAsync("radarr", cts.Token));
    }

    [Fact]
    public async Task GetServiceInfoAsync_ListTransportException_ReturnsEmpty()
    {
        // A transport failure on the service-list request (not cancellation) must be caught
        // and yield an empty list.
        _handler.ThrowNext = new HttpRequestException("connection refused");

        var services = await _sut.GetServiceInfoAsync("radarr", CancellationToken.None);

        Assert.Empty(services);
    }

    [Fact]
    public async Task ResolveSeerrUserIdAsync_CancelledToken_ThrowsOperationCanceled()
    {
        // A non-empty Guid with a pre-cancelled token drives the underlying roster fetch to
        // throw OCE, which ResolveSeerrUserIdAsync must re-throw, never mapping to null.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _sut.ResolveSeerrUserIdAsync(Guid.NewGuid(), cts.Token));
    }
}

/// <summary>
///     A scripted HttpMessageHandler that pattern-matches on request path suffixes and returns a pre-registered response.
/// </summary>
internal sealed class ScriptedHttpHandler : HttpMessageHandler
{
    private readonly List<HttpResponseMessage> _ownedResponses = [];
    private readonly Dictionary<(HttpMethod Method, string PathSuffix), (HttpStatusCode Status, string Body)> _routes =
        new();
    private readonly object _delayLock = new();
    private readonly Dictionary<(HttpMethod Method, string PathSuffix), Exception> _failures = new();
    private bool _disposed;

    public string? LastRequestBody { get; private set; }

    public List<(HttpMethod Method, string Path)> Requests { get; } = [];

    public Exception? ThrowNext { get; set; }

    /// <summary>Gets or sets explicit successful-empty defaults for supported genre/language fixtures; overrides and unknown routes remain authoritative.</summary>
    internal bool EmptyStandardDiscoveryRoutes { get; set; }

    /// <summary>Gets or sets an asynchronous response script for deterministic races and changing status.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? ResponseOverride { get; set; }

    /// <summary>Gets or sets a simulated provider-detail delay, cancelled by the real request budget.</summary>
    public TimeSpan DetailResponseDelay { get; set; }

    /// <summary>Gets the measured peak number of simultaneous delayed detail requests.</summary>
    public int MaxConcurrentDelayedDetails { get; private set; }

    /// <summary>
    ///     Gets or sets an exception thrown once the handler has served <see cref="ThrowAfterCallIndex"/> calls. Lets a test allow the first N calls (e.g. user resolution) through and fail a later one (e.g. the request-page fetch).
    /// </summary>
    public Exception? ThrowAfter { get; set; }

    /// <summary>
    ///     Gets or sets the zero-based call index at which <see cref="ThrowAfter"/> fires.
    /// </summary>
    public int ThrowAfterCallIndex { get; set; }

    /// <summary>
    ///     Gets or sets a token source cancelled after <see cref="CancelAfterCallIndex"/> calls have been served, letting a test cancel the caller's token mid-pagination rather than before the first call.
    /// </summary>
    public CancellationTokenSource? CancelAfter { get; set; }

    /// <summary>
    ///     Gets or sets the zero-based call index after which <see cref="CancelAfter"/> is cancelled.
    /// </summary>
    public int CancelAfterCallIndex { get; set; }

    private int _callCount;
    private int _activeDelayedDetails;

    public void RegisterResponse(HttpMethod method, string pathSuffix, HttpStatusCode status, string body)
    {
        _routes[(method, pathSuffix)] = (status, body);
    }

    public void RegisterFailure(HttpMethod method, string pathSuffix, Exception failure)
        => _failures[(method, pathSuffix)] = failure;

    /// <summary>Owns a scripted response as a fixture fallback; the production caller still disposes its returned response.</summary>
    /// <param name="status">The scripted provider status.</param>
    /// <param name="body">The scripted response body.</param>
    /// <returns>A response whose lifetime cannot escape fixture cleanup.</returns>
    internal HttpResponseMessage CreateResponse(HttpStatusCode status, string body)
    {
        lock (_delayLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            _ownedResponses.Add(response);
            return response;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_delayLock)
            {
                _disposed = true;
                foreach (var response in _ownedResponses) response.Dispose();
                _ownedResponses.Clear();
            }
        }

        base.Dispose(disposing);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_delayLock)
        {
            Requests.Add((request.Method, request.RequestUri?.PathAndQuery ?? string.Empty));
        }

        await DelayMovieDetailsAsync(request, cancellationToken).ConfigureAwait(false);

        if (ThrowNext is not null)
        {
            var toThrow = ThrowNext;
            ThrowNext = null;
            throw toThrow;
        }

        if (ThrowAfter is not null && _callCount >= ThrowAfterCallIndex)
        {
            var toThrow = ThrowAfter;
            ThrowAfter = null;
            throw toThrow;
        }

        _callCount++;

        // Cancel the caller's token once the requested number of calls have been served, so a test
        // can drive a cancellation that lands between pagination iterations rather than up front.
        if (CancelAfter is not null && _callCount > CancelAfterCallIndex)
        {
            CancelAfter.Cancel();
        }

        if (request.Content is not null)
        {
            LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        if (ResponseOverride is not null)
        {
            return await ResponseOverride(request, cancellationToken).ConfigureAwait(false);
        }

        var url = request.RequestUri?.AbsolutePath ?? string.Empty;
        var fullUrl = request.RequestUri?.PathAndQuery ?? string.Empty;
        return ResolveScriptedResponse(request.Method, url, fullUrl);
    }

    private async Task DelayMovieDetailsAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (DetailResponseDelay <= TimeSpan.Zero || request.RequestUri?.AbsolutePath.StartsWith("/api/v1/movie/", StringComparison.Ordinal) != true) return;
        lock (_delayLock)
        {
            _activeDelayedDetails++;
            MaxConcurrentDelayedDetails = Math.Max(MaxConcurrentDelayedDetails, _activeDelayedDetails);
        }

        try
        {
            await Task.Delay(DetailResponseDelay, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_delayLock) _activeDelayedDetails--;
        }
    }

    private HttpResponseMessage ResolveScriptedResponse(HttpMethod method, string url, string fullUrl)
    {
        var scriptedFailure = _failures.FirstOrDefault(pair => pair.Key.Method == method && fullUrl.EndsWith(pair.Key.PathSuffix, StringComparison.Ordinal)).Value;
        if (scriptedFailure is not null)
        {
            throw scriptedFailure;
        }

        foreach (var kvp in _routes)
        {
            if (kvp.Key.Method == method &&
                (url.EndsWith(kvp.Key.PathSuffix, StringComparison.Ordinal) ||
                 fullUrl.EndsWith(kvp.Key.PathSuffix, StringComparison.Ordinal)))
            {
                return CreateResponse(kvp.Value.Status, kvp.Value.Body);
            }
        }

        if (EmptyStandardDiscoveryRoutes && method == HttpMethod.Get
            && (url.StartsWith("/api/v1/discover/movies/", StringComparison.Ordinal) || url.StartsWith("/api/v1/discover/tv/", StringComparison.Ordinal))
            && (url.Contains("/genre/", StringComparison.Ordinal) || url.Contains("/language/", StringComparison.Ordinal)))
        {
            return CreateResponse(HttpStatusCode.OK, "{\"results\":[]}");
        }

        // No registered route -> 404 so unregistered calls surface as failed assertions.
        return CreateResponse(HttpStatusCode.NotFound, $"No route registered for {method} {url}");
    }
}
