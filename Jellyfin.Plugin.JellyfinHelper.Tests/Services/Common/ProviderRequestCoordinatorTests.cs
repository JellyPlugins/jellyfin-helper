using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>Shared upstream cooldown, bounded response lifetimes and cancellation without real provider traffic.</summary>
public sealed class ProviderRequestCoordinatorTests : IDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentBag<HttpResponseMessage> _ownedResponses = [];

    public void Dispose()
    {
        foreach (var response in _ownedResponses) response.Dispose();
        GC.SuppressFinalize(this);
    }

    private static ResourceBudget Healthy() => new(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8));

    [Fact]
    public async Task ScopeDiscriminator_SeparatesCooldowns()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), 2, 2, 4);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "simkl")
        {
            InnerHandler = new Handler((_, _) =>
            {
                var response = new HttpResponseMessage(++calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK) { Content = new StringContent("{}") };
                _ownedResponses.Add(response);
                return Task.FromResult(response);
            })
        });

        async Task<HttpStatusCode> Send(string account)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.test/sync/activities");
            request.Options.Set(ProviderRequestCoordinator.ScopeDiscriminatorKey, account);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, await Send("account:a"));
        Assert.Equal(HttpStatusCode.OK, await Send("account:b"));
        await Assert.ThrowsAsync<ProviderDeferredException>(() => Send("account:a"));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task NoDiscriminator_KeepsExistingScope()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://host.example.test/base/api/v3/movie");
        request.Headers.Add("X-Api-Key", "k");
        using var lease = await coordinator.EnterAsync(request, "arr", TestContext.Current.CancellationToken);

        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("arr\nhttps://host.example.test\n/base\nk")));
        Assert.Equal(expected, Assert.Single(coordinator.CaptureStatistics().Scopes).Scope);
    }

    [Theory]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(503, false)]
    [InlineData(503, true)]
    public async Task ExcessiveProviderRetryAfterCannotBlockTheScopeBeyondTheMaximumCooldown(int status, bool httpDate)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 1, 1, 1);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) =>
            {
                var response = new HttpResponseMessage(++calls == 1 ? (HttpStatusCode)status : HttpStatusCode.OK) { Content = new StringContent("[]") };
                _ownedResponses.Add(response); // Retain cleanup even if header setup fails before ownership reaches HttpClient.
                if (calls == 1)
                {
                    if (httpDate) response.Headers.RetryAfter = new RetryConditionHeaderValue(new DateTimeOffset(now.AddYears(50)));
                    else response.Headers.TryAddWithoutValidation("Retry-After", "2147483647");
                }

                return Task.FromResult(response);
            })
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            Assert.Equal((HttpStatusCode)status, response.StatusCode);
        }

        Assert.Equal(now.AddHours(1), Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
        now = now.AddHours(1).AddSeconds(-1);
        using (var request = Request())
        {
            var deferred = await Assert.ThrowsAsync<ProviderDeferredException>(() => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken));
            Assert.Equal(TimeSpan.FromSeconds(1), deferred.RetryAfter);
        }

        Assert.Equal(1, calls);
        now = now.AddSeconds(2);
        using var retryRequest = Request();
        using var retry = await client.SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("4000000000")]
    [InlineData("-1")]
    [InlineData("not-a-delay")]
    [InlineData("0")]
    public async Task UnparseableOrNonPositiveRetryAfterUsesTheBoundedFallback(string supplied)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 1, 1, 1);
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) =>
            {
                var response = OwnResponse(HttpStatusCode.ServiceUnavailable, new StringContent("[]"));
                response.Headers.TryAddWithoutValidation("Retry-After", supplied);
                return Task.FromResult(response);
            })
        });
        using var request = Request();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(now.AddSeconds(30), Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
    }

    [Fact]
    public async Task AQueuedRequestRechecksPressureAfterItsGlobalPermitAndReleasesTheRejectedReservation()
    {
        var pressured = false;
        var resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 1000, 4));
        using var coordinator = new ProviderRequestCoordinator(resources, () => DateTime.UtcNow, 1, 1, 2);
        using var firstRequest = Request();
        using var secondRequest = Request();
        using var first = await coordinator.EnterAsync(firstRequest, "arr", TestContext.Current.CancellationToken);
        var queued = coordinator.EnterAsync(secondRequest, "arr", TestContext.Current.CancellationToken);
        Assert.Equal(1, coordinator.CaptureStatistics().QueuedRequests);
        pressured = true;
        first.Dispose();
        try
        {
            await Assert.ThrowsAsync<ProviderDeferredException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            var state = coordinator.CaptureStatistics();
            Assert.Equal(0, state.ActiveRequests);
            Assert.Equal(0, state.QueuedRequests);
            Assert.Equal(1, Assert.Single(state.Scopes).Counters.Requests);
            Assert.Equal(1, state.DeferredRequests);
        }
        finally
        {
            if (queued.IsCompletedSuccessfully) (await queued).Dispose();
        }

        pressured = false;
        using var retry = Request();
        using var next = await coordinator.EnterAsync(retry, "arr", TestContext.Current.CancellationToken);
        Assert.Equal(1, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task ADeadlineExpiringInsideTheFinalHealthyCapacityProbeCannotPublishAnAdmission()
    {
        var clock = new ControlledWaitTimeProvider();
        var samples = 0;
        var resources = new ResourceBudget(() =>
        {
            if (Interlocked.Increment(ref samples) == 4) clock.ExpireDeadlines();
            return new ResourceUsage(0, 100, 0, 2147483648, 4);
        });
        using var coordinator = new ProviderRequestCoordinator(resources, () => DateTime.UtcNow, 1, 1, 1);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr", () => TimeSpan.FromSeconds(30), clock)
        {
            InnerHandler = new Handler((_, _) => { calls++; return Task.FromResult(OwnResponse(HttpStatusCode.OK, new StringContent("[]"))); })
        }) { Timeout = Timeout.InfiniteTimeSpan };
        using var firstRequest = Request();
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var queuedRequest = Request();
        var queued = client.SendAsync(queuedRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(1, coordinator.CaptureStatistics().QueuedRequests);
        first.Dispose();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            var state = coordinator.CaptureStatistics();
            Assert.Equal(0, state.ActiveRequests);
            Assert.Equal(0, state.QueuedRequests);
            Assert.Equal(1, Assert.Single(state.Scopes).Counters.Requests);
            Assert.Equal(0, Assert.Single(state.Scopes).Counters.Failures);
            Assert.Equal(1, calls);
        }
        finally
        {
            if (queued.IsCompletedSuccessfully) (await queued).Dispose();
        }

        using var retryRequest = Request();
        using var retry = await client.SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task AThrowingContentLengthProbeDisposesTheUnreturnedResponseAndReleasesAdmission()
    {
        using var broken = new ThrowingLengthStream();
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => DateTime.UtcNow, 1, 1, 1);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK,
                ++calls == 1 ? new StreamContent(broken) : new StringContent("[]"))))
        });
        using var request = Request();
        await Assert.ThrowsAsync<IOException>(() => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken));
        Assert.True(broken.WasDisposed);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(0, coordinator.CaptureStatistics().QueuedRequests);
        using var retryRequest = Request();
        using var retry = await client.SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
    }

    private sealed class ThrowingLengthStream : MemoryStream
    {
        internal bool WasDisposed { get; private set; }
        public override long Length => throw new IOException("The seekable provider stream could not report its length.");

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task ShutdownDrainsABlockedGlobalWaiterBeforeDisposingItsSemaphoreWithoutReleasingTheHeldResponse()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => DateTime.UtcNow, 1, 1, 2);
        using var firstRequest = Request();
        using var secondRequest = Request();
        using var held = await coordinator.EnterAsync(firstRequest, "arr", TestContext.Current.CancellationToken);
        var queued = coordinator.EnterAsync(secondRequest, "arr", TestContext.Current.CancellationToken);
        Assert.Equal(1, coordinator.CaptureStatistics().QueuedRequests);
        var global = Assert.IsType<SemaphoreSlim>(typeof(ProviderRequestCoordinator).GetField("_global", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(coordinator));
        var cancellationGate = typeof(SemaphoreSlim).GetField("m_lockObjAndDisposed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(global)!;
        // Hold the actual .NET 10 waiter-list lock so cancellation cleanup resumes
        // only after Dispose has returned; the response still owns the sole permit.
        lock (cancellationGate) coordinator.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        Assert.Equal(1, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(0, coordinator.CaptureStatistics().QueuedRequests);
        held.Dispose();
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task ConsecutiveTruncatedSuccessfulResponsesKeepTheirFailureStreakUntilACompleteBodySucceeds()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 1, 1, 2);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK,
                ++calls == 3 ? new StringContent("[]") : new StreamContent(new TruncatedBodyStream()))))
        });
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            using var request = Request();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            if (attempt == 3)
            {
                Assert.Equal("[]", await HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
            }
            else
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
                Assert.Equal(now.AddSeconds(attempt == 2 ? 60 : 30), Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
            }

            now = now.AddSeconds(61);
        }

        var counters = Assert.Single(coordinator.CaptureStatistics().Scopes).Counters;
        Assert.Equal(3, counters.Failures);
        Assert.Equal(1, counters.Successes);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task ShutdownDrainsBothScopeAndGlobalWaitersWhileResponsesStillOwnTheirPermits()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => DateTime.UtcNow, 3, 2, 2);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(OwnResponse(HttpStatusCode.OK, new StringContent("[]"))); })
        });
        using var firstRequest = Request();
        using var secondRequest = Request();
        using var thirdRequest = Request();
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var second = await client.SendAsync(secondRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var third = await client.SendAsync(thirdRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var scopeRequest = Request();
        using var globalRequest = Request(host: "other-provider.example.test");
        var scopeWaiter = client.SendAsync(scopeRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        var globalWaiter = client.SendAsync(globalRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(2, coordinator.CaptureStatistics().QueuedRequests);
        var states = Assert.IsType<Dictionary<string, ProviderRequestCoordinator.ScopeState>>(typeof(ProviderRequestCoordinator).GetField("_scopes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(coordinator));
        var parallelism = Assert.Single(states.Values, state => state.Requests == 3).Parallelism;
        var global = Assert.IsType<SemaphoreSlim>(typeof(ProviderRequestCoordinator).GetField("_global", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(coordinator));
        lock (SemaphoreCancellationGate(parallelism))
        lock (SemaphoreCancellationGate(global)) coordinator.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scopeWaiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => globalWaiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(3, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(0, coordinator.CaptureStatistics().QueuedRequests);
        Assert.Equal(3, calls);
        await Task.WhenAll(new[] { first, second, third }.Select(response => Task.Run(response.Dispose, TestContext.Current.CancellationToken)));
        var drained = coordinator.CaptureStatistics();
        Assert.Equal(0, drained.ActiveRequests);
        Assert.All(drained.Scopes, state => Assert.Equal(0, state.References));
        coordinator.Dispose();
    }

    private static object SemaphoreCancellationGate(SemaphoreSlim semaphore)
        => typeof(SemaphoreSlim).GetField("m_lockObjAndDisposed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(semaphore)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInFlightBodyReadThatFinishesAfterResponseDisposalCannotChangeTheReleasedScopesBackoff(bool readFails)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 1, 1, 1);
        using var delayed = new DisposedReadCompletionStream();
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK,
                ++calls == 2 ? new StreamContent(delayed) : new StreamContent(new TruncatedBodyStream()))))
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
        }

        now = now.AddSeconds(31);
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            using var body = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
            var read = body.ReadAsync(new byte[1].AsMemory(), TestContext.Current.CancellationToken).AsTask();
            await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var before = Assert.Single(coordinator.CaptureStatistics().Scopes);
            response.Dispose();
            Assert.True(delayed.WasDisposed);
            Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
            if (readFails)
            {
                delayed.Completion.TrySetException(new HttpIOException(HttpRequestError.ResponseEnded, "The pending read completed after its response was disposed."));
                await Assert.ThrowsAsync<HttpIOException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            }
            else
            {
                delayed.Completion.TrySetResult(0);
                Assert.Equal(0, await read.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            }

            var after = Assert.Single(coordinator.CaptureStatistics().Scopes);
            Assert.Equal(before.Counters, after.Counters);
            Assert.Equal(before.RetryAtUtc, after.RetryAtUtc);
        }

        using var nextRequest = Request();
        using var next = await client.SendAsync(nextRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(next.Content, TestContext.Current.CancellationToken));
        Assert.Equal(now.AddSeconds(60), Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
        Assert.Equal(2, Assert.Single(coordinator.CaptureStatistics().Scopes).Counters.Failures);
        Assert.Equal(3, calls);
    }

    private sealed class DisposedReadCompletionStream : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<int> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool WasDisposed { get; private set; }
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return await Completion.Task.WaitAsync(cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZeroLengthReadsAndAbandonedPartialBodiesCannotResetAnExistingFailureStreak(bool partialRead)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 1, 1, 1);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK,
                ++calls == 2 ? new ByteArrayContent("known"u8.ToArray()) : new StreamContent(new TruncatedBodyStream()))))
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
        }

        now = now.AddSeconds(31);
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            using var body = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
            var buffer = partialRead ? new byte[1].AsMemory() : Memory<byte>.Empty;
            Assert.Equal(partialRead ? 1 : 0, await body.ReadAsync(buffer, TestContext.Current.CancellationToken));
        }

        using var nextRequest = Request();
        using var next = await client.SendAsync(nextRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(next.Content, TestContext.Current.CancellationToken));
        Assert.Equal(now.AddSeconds(60), Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("buffered")]
    [InlineData("streamed")]
    [InlineData("known-empty")]
    [InlineData("unknown-empty")]
    [InlineData("head")]
    [InlineData("no-content")]
    public async Task ACompletedBodyResetsBackoffIncludingBufferedUnknownEmptyAndHeadResponses(string completion)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 1, 1, 1);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(calls == 1 && completion == "no-content" ? HttpStatusCode.NoContent : HttpStatusCode.OK,
                ++calls == 2 ? CompletionBody(completion) : new StreamContent(new TruncatedBodyStream()))))
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
        }

        now = now.AddSeconds(31);
        using (var request = Request())
        {
            if (completion == "head") request.Method = HttpMethod.Head;
            var option = completion == "buffered" ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead;
            using var response = await client.SendAsync(request, option, TestContext.Current.CancellationToken);
            if (completion is "streamed" or "unknown-empty")
            {
                Assert.Equal(completion == "streamed" ? "[]" : string.Empty, await HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
            }
        }

        using var nextRequest = Request();
        using var next = await client.SendAsync(nextRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(next.Content, TestContext.Current.CancellationToken));
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(now.AddSeconds(30), state.RetryAtUtc);
        Assert.Equal(2, state.Counters.Failures);
        Assert.Equal(1, state.Counters.Successes);
        Assert.Equal(3, calls);
    }

    private static HttpContent CompletionBody(string completion)
    {
        if (completion is "unknown-empty" or "head" or "no-content")
        {
            var content = new StreamContent(new NonSeekableBodyStream([]));
            if (completion == "head") content.Headers.ContentLength = 99;
            return content;
        }

        return new ByteArrayContent(completion == "known-empty" ? [] : "[]"u8.ToArray());
    }

    private sealed class NonSeekableBodyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Theory]
    [InlineData("seek-end", false)]
    [InlineData("position-end", false)]
    [InlineData("skip-rest", false)]
    [InlineData("sequential", true)]
    [InlineData("restart", true)]
    [InlineData("no-op", true)]
    [InlineData("nonzero-initial", true)]
    public async Task OnlyContiguousBodyConsumptionCanResetBackoffAfterSeekOrPositionChanges(string movement, bool complete)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 1, 1, 1);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK,
                ++calls == 2 ? SeekProbeContent(movement) : new StreamContent(new TruncatedBodyStream()))))
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
        }

        now = now.AddSeconds(31);
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            using var body = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
            var consumed = await ConsumeSeekProbeAsync(body, movement);
            if (complete) Assert.Equal("known", System.Text.Encoding.UTF8.GetString(consumed));
            else Assert.InRange(consumed.Length, 0, 1);
        }

        using var nextRequest = Request();
        using var next = await client.SendAsync(nextRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(next.Content, TestContext.Current.CancellationToken));
        Assert.Equal(now.AddSeconds(complete ? 30 : 60), Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
        Assert.Equal(3, calls);
    }

    private static StreamContent SeekProbeContent(string movement)
    {
        var stream = new MemoryStream(movement == "nonzero-initial" ? "xxknown"u8.ToArray() : "known"u8.ToArray());
        if (movement == "nonzero-initial") stream.Position = 2;
        return new StreamContent(stream);
    }

    private static async Task<byte[]> ConsumeSeekProbeAsync(Stream body, string movement)
    {
        var initial = body.Position;
        var result = new List<byte>();
        var buffer = new byte[1];
        switch (movement)
        {
            case "seek-end":
                body.Seek(0, SeekOrigin.End);
                break;
            case "position-end":
                body.Position = body.Length;
                break;
            case "skip-rest":
                Assert.Equal(1, await body.ReadAsync(buffer.AsMemory(), TestContext.Current.CancellationToken));
                result.Add(buffer[0]);
                body.Seek(0, SeekOrigin.End);
                break;
            case "restart":
                body.Seek(0, SeekOrigin.End);
                body.Position = initial;
                break;
            case "no-op":
                body.Seek(0, SeekOrigin.Current);
                body.Position = initial;
                break;
        }

        while (await body.ReadAsync(buffer.AsMemory(), TestContext.Current.CancellationToken) > 0) result.Add(buffer[0]);
        return result.ToArray();
    }

    [Fact]
    public async Task ReobservingAnAlreadyCompletedBodyCannotEraseASubsequentResponsesFailureStreak()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 2, 1, 1);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK,
                ++calls == 1 ? new ByteArrayContent("[]"u8.ToArray()) : new StreamContent(new TruncatedBodyStream()))))
        });
        using var completeRequest = Request();
        using var complete = await client.SendAsync(completeRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var body = await complete.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        var bytes = new byte[2];
        Assert.Equal(2, await body.ReadAsync(bytes.AsMemory(), TestContext.Current.CancellationToken));
        Assert.Equal(0, await body.ReadAsync(bytes.AsMemory(), TestContext.Current.CancellationToken));
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
        }

        Assert.Equal(0, await body.ReadAsync(bytes.AsMemory(), TestContext.Current.CancellationToken));
        now = now.AddSeconds(31);
        using var nextRequest = Request();
        using var next = await client.SendAsync(nextRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(next.Content, TestContext.Current.CancellationToken));
        Assert.Equal(now.AddSeconds(60), Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
    }

    [Fact]
    public async Task BufferedTruncatedRateLimitBodyKeepsItsOriginalRetryAfterWithoutDoubleCounting()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 1, 1, 1);
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) =>
            {
                var response = OwnResponse(HttpStatusCode.TooManyRequests, new TruncatedCopyContent());
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
                return Task.FromResult(response);
            })
        });
        using var request = Request();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, TestContext.Current.CancellationToken));
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(now.AddSeconds(90), state.RetryAtUtc);
        Assert.Equal(429, state.LastStatus);
        Assert.Equal(1, state.Counters.Failures);
        Assert.Equal(1, state.Counters.RateLimited);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task TheAdmissionLeaseUsesTheSameCredentialFreeScopeAsItsPublishedDiagnostics()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var request = Request();
        using var lease = await coordinator.EnterAsync(request, "arr", TestContext.Current.CancellationToken);
        Assert.Equal(Assert.Single(coordinator.CaptureStatistics().Scopes).Scope, lease.Scope);
        Assert.Equal(64, lease.Scope.Length);
        Assert.DoesNotContain("private-app-key", lease.Scope, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHeaderTransportFailureBacksOffTheProviderWithoutReplayingThePost()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => { calls++; return Task.FromException<HttpResponseMessage>(new HttpRequestException("network unavailable")); })
        });
        using var request = Request();
        request.Method = HttpMethod.Post;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, TestContext.Current.CancellationToken));
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(1, state.Counters.Failures);
        Assert.True(state.RetryAtUtc > DateTime.UtcNow);
        using var next = Request();
        await Assert.ThrowsAsync<ProviderDeferredException>(() => client.SendAsync(next, TestContext.Current.CancellationToken));
        Assert.Equal(1, calls);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task AnAuthenticationCauseInALegacyTransportExceptionDoesNotPauseAnOtherwiseUsableProvider()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => ++calls == 1
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("TLS configuration", new IOException("handshake", new System.Security.Authentication.AuthenticationException("private CA"))))
                : Task.FromResult(OwnResponse(HttpStatusCode.OK, new StringContent("[]"))))
        });
        using (var request = Request()) await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, TestContext.Current.CancellationToken));
        using (var request = Request())
        using (var response = await client.SendAsync(request, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(0, state.Counters.Failures);
        Assert.Equal(default, state.RetryAtUtc);
    }

    [Fact]
    public async Task RepeatedReadsOfOneTruncatedBodyProduceOnlyOneFailureAndNoAdditionalHttpAttempt()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var content = new StreamContent(new TruncatedBodyStream());
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => { calls++; return Task.FromResult(OwnResponse(HttpStatusCode.OK, content)); })
        });
        using var request = Request();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var body = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        for (var read = 0; read < 2; read++)
        {
            await Assert.ThrowsAsync<HttpIOException>(() => body.ReadAsync(new byte[1].AsMemory(), TestContext.Current.CancellationToken).AsTask());
        }

        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(1, state.Counters.Failures);
        Assert.Equal(0, state.Counters.Successes);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AWaiterWithAGrantedPermitCannotPublishAnAdmissionAfterCoordinatorDisposal()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => DateTime.UtcNow, 1, 1, 2);
        using var firstRequest = Request();
        using var secondRequest = Request();
        using var first = await coordinator.EnterAsync(firstRequest, "arr", TestContext.Current.CancellationToken);
        var waiter = coordinator.EnterAsync(secondRequest, "arr", TestContext.Current.CancellationToken);
        Assert.False(waiter.IsCompleted);
        Assert.Equal(1, coordinator.CaptureStatistics().QueuedRequests);
        var gate = Assert.IsType<Lock>(typeof(ProviderRequestCoordinator).GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(coordinator));
        using (gate.EnterScope())
        {
            // Release grants the queued global permit, but the final admission lock
            // remains held until disposal has definitely begun.
            first.Dispose();
            coordinator.Dispose();
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(0, coordinator.CaptureStatistics().QueuedRequests);
        using var later = Request();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.EnterAsync(later, "arr", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BufferedBodiesKeepTheirProviderDeadlineAndOriginalCallerCancellation(bool callerCancels)
    {
        var clock = new ControlledWaitTimeProvider();
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var content = new PendingCopyContent();
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr", () => TimeSpan.FromSeconds(30), clock)
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, content)))
        }) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = Request();
        request.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, caller.Token);
        var pending = client.SendAsync(request, caller.Token);
        await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (callerCancels) caller.Cancel();
        else clock.ExpireDeadlines();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(callerCancels ? 0 : 1, state.Counters.Failures);
        Assert.Equal(callerCancels ? 1 : 0, state.Counters.Successes);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
        Assert.True(content.WasDisposed);
    }

    [Fact]
    public async Task BufferedBodyTransportFailureIsCountedEvenWhenHttpContentWrapsItsIOException()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, new TruncatedCopyContent())))
        });
        using var request = Request();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, TestContext.Current.CancellationToken));
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(1, state.Counters.Failures);
        Assert.Equal(0, state.Counters.Successes);
        Assert.True(state.RetryAtUtc > DateTime.UtcNow);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task CancellingOnlyTheBodyConsumerDoesNotCountAsAProviderFailure()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var consumer = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stream = new PendingBodyStream();
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, new StreamContent(stream))))
        });
        using var request = Request();
        request.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, TestContext.Current.CancellationToken);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        var body = HttpResponseReader.ReadLimitedAsync(response.Content, consumer.Token);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        consumer.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => body.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(0, state.Counters.Failures);
        Assert.Equal(1, state.Counters.Successes);
        Assert.Equal(default, state.RetryAtUtc);
    }

    [Fact]
    public async Task ATruncatedRateLimitErrorBodyDoesNotReplaceOrDoubleCountItsOriginalCooldown()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var stream = new TruncatedBodyStream();
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.TooManyRequests, new StreamContent(stream))))
        });
        using var request = Request();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        var before = Assert.Single(coordinator.CaptureStatistics().Scopes);
        await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
        Assert.Equal(before, Assert.Single(coordinator.CaptureStatistics().Scopes));
        Assert.Equal(1, before.Counters.Failures);
        Assert.Equal(1, before.Counters.RateLimited);
        Assert.Equal(429, before.LastStatus);
    }

    private sealed class PendingCopyContent : HttpContent
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool WasDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        protected override bool TryComputeLength(out long length) { length = 0; return false; }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TruncatedCopyContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.FromException(new HttpIOException(HttpRequestError.ResponseEnded, "The buffered provider body was truncated."));

        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeaderDeadlineRecordsProviderTimeoutButNeverCallerCancellationOrPostReplay(bool callerCancels)
    {
        var clock = new ControlledWaitTimeProvider();
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr", () => TimeSpan.FromSeconds(30), clock)
        {
            InnerHandler = new Handler(async (_, token) =>
            {
                calls++;
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return OwnResponse();
            })
        }) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = Request();
        request.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, caller.Token);
        request.Method = HttpMethod.Post;
        var pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, caller.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (callerCancels) caller.Cancel();
        else clock.ExpireDeadlines();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(callerCancels ? 0 : 1, state.Counters.Failures);
        Assert.Equal(callerCancels, state.RetryAtUtc == default);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheResponseBodyKeepsItsDeadlineAndSeparatesCallerCancellationFromProviderFailure(bool callerCancels)
    {
        var clock = new ControlledWaitTimeProvider();
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stream = new PendingBodyStream();
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr", () => TimeSpan.FromSeconds(30), clock)
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, new StreamContent(stream))))
        }) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = Request();
        request.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, caller.Token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, caller.Token);
        var body = HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (callerCancels) caller.Cancel();
        else clock.ExpireDeadlines();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => body.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(callerCancels ? 0 : 1, state.Counters.Failures);
        Assert.Equal(callerCancels ? 1 : 0, state.Counters.Successes);
        response.Dispose();
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
        Assert.True(stream.WasDisposed);
    }

    [Fact]
    public async Task APerRequestDeadlineCannotMasqueradeAsTheUncancelledOriginalCaller()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler(async (_, token) => { started.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return OwnResponse(); })
        }) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = Request();
        request.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, TestContext.Current.CancellationToken);
        var pending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, transport.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        transport.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(1, Assert.Single(coordinator.CaptureStatistics().Scopes).Counters.Failures);
        Assert.False(TestContext.Current.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ATruncatedSuccessfulBodyTransitionsToOneFailureAndReleasesItsResponseLease()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var stream = new TruncatedBodyStream();
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, new StreamContent(stream))))
        });
        using var request = Request();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => HttpResponseReader.ReadLimitedAsync(response.Content, TestContext.Current.CancellationToken));
        Assert.IsType<HttpIOException>(error.InnerException);
        var state = Assert.Single(coordinator.CaptureStatistics().Scopes);
        Assert.Equal(1, state.Counters.Failures);
        Assert.Equal(0, state.Counters.Successes);
        response.Dispose();
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    private sealed class PendingBodyStream : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool WasDisposed { get; private set; }
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TruncatedBodyStream : MemoryStream
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new HttpIOException(HttpRequestError.ResponseEnded, "truncated provider body"));
    }

    [Fact]
    public void DeferredExceptionSupportsStandardConstructorsAndRetainsOriginalCause()
    {
        var cause = new IOException("original failure");
        Assert.False(string.IsNullOrWhiteSpace(new ProviderDeferredException().Message));
        Assert.Equal("deferral", new ProviderDeferredException("deferral").Message);
        var failure = new ProviderDeferredException("deferral", cause);
        Assert.Equal("deferral", failure.Message);
        Assert.Same(cause, failure.InnerException);
        var timed = new ProviderDeferredException(TimeSpan.FromSeconds(90), HttpStatusCode.TooManyRequests, "cooldown");
        Assert.Equal(TimeSpan.FromSeconds(90), timed.RetryAfter);
        Assert.Equal(HttpStatusCode.TooManyRequests, timed.StatusCode);
    }

    [Fact]
    public async Task ThrowingBodyDisposalStillReleasesTheOwnedResponseBudget()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, new ThrowingDisposeContent())))
        });
        using var request = Request();
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(1, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Throws<IOException>(() => response.Dispose());
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(0, coordinator.CaptureStatistics().QueuedRequests);
    }

    [Fact]
    public async Task ThrowingInnerDisposalStillClosesTheBufferedHttpContentAndItsResponseBudget()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, new ThrowingDisposeContent())))
        });
        using var request = Request();
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal("[]", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Throws<IOException>(() => response.Dispose());

        await Assert.ThrowsAsync<ObjectDisposedException>(() => response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task TheReturnedBodyStreamPreservesSeekAndSyncReadSemanticsWithoutAllowingWrites()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, new ByteArrayContent("known"u8.ToArray()))))
        });
        using var request = Request();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var stream = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        Assert.True(stream.CanRead);
        Assert.True(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Equal(5, stream.Length);
        var bytes = new byte[5];
        Assert.Equal(5, stream.Read(bytes, 0, bytes.Length));
        Assert.Equal("known"u8.ToArray(), bytes);
        Assert.Equal(5, stream.Position);
        stream.Position = 0;
        Assert.Equal(0, stream.Seek(0, SeekOrigin.Begin));
        Assert.Equal(5, await stream.ReadAsync(bytes.AsMemory(), TestContext.Current.CancellationToken));
        stream.Flush();
        Assert.Throws<NotSupportedException>(() => stream.SetLength(0));
        Assert.Throws<NotSupportedException>(() => stream.Write(bytes, 0, bytes.Length));
        Assert.Equal(0, Assert.Single(coordinator.CaptureStatistics().Scopes).Counters.Failures);
    }

    private static HttpRequestMessage Request(string bearer = "first-user", string apiKey = "private-app-key", string host = "provider.example.test")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://{host}/api/v1/movie/77"));
        request.Headers.Add("X-Api-Key", apiKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    private sealed class ThrowingDisposeContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync("[]"u8.ToArray()).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 2;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new IOException("body disposal unavailable");
        }
    }

    [Theory]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(503, false)]
    [InlineData(503, true)]
    public async Task RetryAfterAppliesAcrossUsersSharingTheSameProviderAppAndExpiresAtTheRequestedDeadline(int status, bool httpDate)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 4, 8, 4);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) =>
            {
                calls++;
                var response = OwnResponse(calls == 1 ? (HttpStatusCode)status : HttpStatusCode.OK, new StringContent("[]"));
                if (calls == 1) response.Headers.RetryAfter = httpDate ? new RetryConditionHeaderValue(new DateTimeOffset(now.AddSeconds(90))) : new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
                return Task.FromResult(response);
            })
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken)) Assert.Equal((HttpStatusCode)status, response.StatusCode);
        now = now.AddSeconds(30);
        using (var request = Request("second-user"))
        {
            var deferred = await Assert.ThrowsAsync<ProviderDeferredException>(() => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken));
            Assert.Equal(TimeSpan.FromSeconds(60), deferred.RetryAfter);
        }

        Assert.Equal(1, calls);
        var diagnostics = JsonSerializer.Serialize(coordinator.CaptureStatistics());
        Assert.DoesNotContain("private-app-key", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("first-user", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("provider.example.test", diagnostics, StringComparison.Ordinal);
        now = now.AddSeconds(61);
        using (var request = Request("second-user"))
        using (var response = await client.SendAsync(request, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OneUsersAuthFailureDoesNotPauseAnotherUserOrAnotherProviderConfiguration()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "trakt")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(++calls == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, new StringContent("[]"))))
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using (var request = Request("another-user"))
        using (var response = await client.SendAsync(request, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
        Assert.Equal(default, Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
    }

    [Fact]
    public async Task ResponseBudgetIsHeldThroughBodyOwnershipAndCancelledQueuedWaitersReleaseTheirAdmission()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => DateTime.UtcNow, 1, 1, 2);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => { calls++; return Task.FromResult(OwnResponse(HttpStatusCode.OK, new StringContent("[]"))); })
        });
        using var firstRequest = Request();
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var secondRequest = Request();
        var waiting = client.SendAsync(secondRequest, HttpCompletionOption.ResponseHeadersRead, cancelled.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(1, coordinator.CaptureStatistics().QueuedRequests);
        using (var thirdRequest = Request()) await Assert.ThrowsAsync<ProviderDeferredException>(() => client.SendAsync(thirdRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken));
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, coordinator.CaptureStatistics().QueuedRequests);
        Assert.Equal(1, calls);
        first.Dispose();
        using (var nextRequest = Request())
        using (var next = await client.SendAsync(nextRequest, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(2, calls);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task ActiveScopesCannotBeEvictedToGrowTheRegistryButAnInactiveScopeCanReleaseCapacity()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => DateTime.UtcNow, 2, 2, 1);
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(OwnResponse(HttpStatusCode.OK, new StringContent("[]"))))
        });
        using var firstRequest = Request();
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using (var secondRequest = Request(host: "another-provider.example.test")) await Assert.ThrowsAsync<ProviderDeferredException>(() => client.SendAsync(secondRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken));
        first.Dispose();
        using (var nextRequest = Request(host: "another-provider.example.test"))
        using (var next = await client.SendAsync(nextRequest, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(1, coordinator.CaptureStatistics().ScopeEntries);
    }

    [Fact]
    public async Task RuntimePressureDefersNewProviderWorkBeforeNetworkOrQueueAdmission()
    {
        var resources = new ResourceBudget(() => new ResourceUsage(99, 100, 0, 1000, 8));
        using var coordinator = new ProviderRequestCoordinator(resources);
        using var request = Request();
        await Assert.ThrowsAsync<ProviderDeferredException>(() => coordinator.EnterAsync(request, "seerr", TestContext.Current.CancellationToken));
        Assert.Equal(1, resources.Deferrals);
        Assert.Equal(0, coordinator.CaptureStatistics().ScopeEntries);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    private HttpResponseMessage OwnResponse(HttpStatusCode status = HttpStatusCode.OK, HttpContent? content = null)
    {
        var response = new HttpResponseMessage(status) { Content = content };
        _ownedResponses.Add(response);
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
