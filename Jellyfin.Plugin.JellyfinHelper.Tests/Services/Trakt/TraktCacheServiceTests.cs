using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Trakt;

/// <summary>
///     Verifies the Trakt cache: per-user personal and global trending get/set, TTL expiry, invalidation, and
///     per-user isolation, all driven by a deterministic clock.
/// </summary>
public sealed class TraktCacheServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldTrendingScoringCannotCaptureOrCommitAgainstAReplacementPool(bool capturedBeforeReplacement)
    {
        var cache = new TraktCacheService();
        var user = Guid.NewGuid();
        var oldPool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11 } };
        var newPool = new[] { new ExternalDiscoveryCandidate { TmdbId = 22 } };
        var ttl = TimeSpan.FromHours(12);
        cache.SetTrendingPool(oldPool);
        var revision = capturedBeforeReplacement ? cache.BeginTrendingScoring(user, oldPool, ttl) : null;
        cache.SetTrendingPool(newPool);
        if (!capturedBeforeReplacement)
        {
            Assert.Null(cache.BeginTrendingScoring(user, oldPool, ttl));
            revision = cache.CaptureTrendingRevision();
        }

        var currentRevision = cache.BeginTrendingScoring(user, newPool, ttl)!.Value;
        Assert.False(cache.TryMarkTrendingScoringBackoff(user, oldPool, revision!.Value, TimeSpan.FromMinutes(5), () => true, deferred: true));
        Assert.False(cache.TrySetTrending(user, Result(user), oldPool, ttl, revision: revision));
        Assert.False(cache.IsTrendingBackoffActive());
        Assert.False(cache.IsTransientRefreshUnavailable(user, personal: false, producerIdentity: null));
        Assert.True(cache.TrySetTrending(user, Result(user), newPool, ttl, revision: currentRevision));
        Assert.NotNull(cache.BeginTrendingScoring(Guid.NewGuid(), newPool, ttl));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrendingScoringCooldownRetainsOnlyItsRecipientAndExpiresWithoutReusingTheDeadline(bool deferred)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new TraktCacheService(() => now);
        var user = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11 } };
        cache.SetTrendingPool(pool);
        cache.SetTrending(user, Result(user));
        var revision = cache.BeginTrendingScoring(user, pool, TimeSpan.FromHours(12))!.Value;
        Assert.True(cache.TryMarkTrendingScoringBackoff(user, pool, revision, TimeSpan.FromSeconds(30), () => true, deferred));
        Assert.NotNull(cache.GetRetainedPredictionLease(user, personal: false));
        Assert.Null(cache.GetRetainedPredictionLease(Guid.NewGuid(), personal: false));
        Assert.Equal(deferred, cache.IsTransientRefreshUnavailable(user, personal: false, producerIdentity: null));
        Assert.Null(cache.BeginTrendingScoring(user, pool, TimeSpan.FromHours(12)));
        Assert.False(cache.IsTrendingBackoffActive());
        now = now.AddSeconds(30);
        Assert.Null(cache.GetRetainedPredictionLease(user, personal: false));
        Assert.NotNull(cache.BeginTrendingScoring(user, pool, TimeSpan.FromHours(12)));
    }

    [Fact]
    public void TrendingScoringAdmissionPreservesAll512CooldownsAndReleasesExpiredCapacity()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new TraktCacheService(() => now);
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11 } };
        var ttl = TimeSpan.FromHours(12);
        cache.SetTrendingPool(pool);
        var users = new List<Guid>();
        for (var index = 0; index < 512; index++)
        {
            var user = Guid.NewGuid();
            users.Add(user);
            var revision = cache.BeginTrendingScoring(user, pool, ttl)!.Value;
            Assert.True(cache.TryMarkTrendingScoringBackoff(user, pool, revision, TimeSpan.FromSeconds(30), () => true));
        }

        var unknown = Guid.NewGuid();
        Assert.NotNull(cache.BeginTrendingScoring(unknown, pool, ttl));
        Assert.Equal(512, cache.TrendingCooldownCount);
        foreach (var user in users) Assert.Null(cache.BeginTrendingScoring(user, pool, ttl));
        Assert.Equal(512, cache.MaximumUserEntries);
        now = now.AddSeconds(30);
        Assert.NotNull(cache.BeginTrendingScoring(unknown, pool, ttl));
        Assert.NotNull(cache.BeginTrendingScoring(users[0], pool, ttl));
    }

    [Fact]
    public void TrendingScoringBackoffRequiresCurrentSourceAndRefreshPreservesPoolGeneration()
    {
        var cache = new TraktCacheService();
        var user = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11 } };
        var ttl = TimeSpan.FromHours(12);
        cache.SetTrendingPool(pool);
        var revision = cache.BeginTrendingScoring(user, pool, ttl)!.Value;
        Assert.False(cache.TryMarkTrendingScoringBackoff(user, pool, revision, TimeSpan.FromSeconds(90), () => false, deferred: true));
        Assert.False(cache.IsTransientRefreshUnavailable(user, personal: false, producerIdentity: null));
        Assert.NotNull(cache.BeginTrendingScoring(user, pool, ttl));
        cache.RequestTrendingRefresh();
        Assert.True(cache.TryMarkTrendingScoringBackoff(user, pool, revision, TimeSpan.FromSeconds(90), () => true, deferred: true));
        Assert.True(cache.TrySetTrending(user, Result(user), pool, ttl, revision: revision));
        Assert.False(cache.IsTransientRefreshUnavailable(user, personal: false, producerIdentity: null));
    }

    [Fact]
    public void RefreshRequestRevokesRawFetchOwnershipWithoutRevokingFreshPoolScoring()
    {
        var cache = new TraktCacheService();
        var user = Guid.NewGuid();
        var pool = new[] { new ExternalDiscoveryCandidate { TmdbId = 11 } };
        var ttl = TimeSpan.FromHours(12);
        cache.SetTrendingPool(pool);
        var scoringRevision = cache.BeginTrendingScoring(user, pool, ttl)!.Value;
        var fetchRevision = cache.CaptureTrendingRevision();
        cache.RequestTrendingRefresh();
        Assert.False(cache.TrySetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 22 }], fetchRevision));
        Assert.False(cache.TryMarkTrendingBackoff(fetchRevision, null, false, () => true));
        Assert.True(cache.TrySetTrending(user, Result(user), pool, ttl, revision: scoringRevision));
        Assert.True(cache.TrySetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 33 }], cache.CaptureTrendingRevision()));
        Assert.False(cache.TrySetTrending(user, Result(user), pool, ttl, revision: scoringRevision));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PersonalExpiryCleanupRechecksRenewedDeadlineAndRetention(bool deferred)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Action? renew = null;
        var cache = new TraktCacheService(() =>
        {
            var action = renew;
            renew = null;
            action?.Invoke();
            return now;
        });
        var user = Guid.NewGuid();
        cache.SetPersonal(user, Result(user));
        cache.MarkPersonalFailed(user, TimeSpan.FromSeconds(1));
        now = now.AddSeconds(1);
        renew = () =>
        {
            if (deferred) cache.DeferPersonal(user, TimeSpan.FromSeconds(90));
            else cache.MarkPersonalFailed(user, TimeSpan.FromSeconds(90));
        };
        Assert.True(cache.IsPersonalBackoffActive(user));
        Assert.NotNull(cache.GetRetainedPredictionLease(user, personal: true));
        Assert.Equal(deferred, cache.IsTransientRefreshUnavailable(user, personal: true, producerIdentity: null));
        now = now.AddSeconds(90);
        Assert.False(cache.IsPersonalBackoffActive(user));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(90)]
    public void TrendingRejectionPreservesPositiveRetryAfterAndNeverRetainsOldSnapshots(int seconds)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new TraktCacheService(() => now);
        var user = Guid.NewGuid();
        cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11 }]);
        cache.SetTrending(user, Result(user));
        var revision = cache.CaptureTrendingRevision();
        var retryAfter = seconds == -2 ? (TimeSpan?)null : TimeSpan.FromSeconds(seconds);
        cache.RejectTrendingRefresh(revision, () => false, retryAfter);
        Assert.NotNull(cache.GetTrending(user, TimeSpan.FromHours(12)));
        cache.RejectTrendingRefresh(revision - 1, () => true, retryAfter);
        Assert.NotNull(cache.GetTrending(user, TimeSpan.FromHours(12)));
        cache.RejectTrendingRefresh(revision, () => true, retryAfter);
        Assert.Null(cache.GetRetainedPredictionLease(user, personal: false));
        Assert.Null(cache.GetTrendingPool(TimeSpan.FromHours(12)));
        now = now.AddSeconds(seconds > 0 ? seconds : 15).AddTicks(-1);
        Assert.True(cache.IsTrendingBackoffActive());
        now = now.AddTicks(1);
        Assert.False(cache.IsTrendingBackoffActive());
    }

    [Fact]
    public void TrendingPositiveRetryAfterClampsSafelyAtDateTimeMaxValue()
    {
        var now = DateTime.MaxValue.AddSeconds(-1);
        var cache = new TraktCacheService(() => now);
        cache.RejectTrendingRefresh(cache.CaptureTrendingRevision(), () => true, TimeSpan.MaxValue);
        Assert.True(cache.IsTrendingBackoffActive());
        now = DateTime.MaxValue;
        Assert.False(cache.IsTrendingBackoffActive());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetainedLeaseIsExplicitAndRevokedByEntryReplacementOrInvalidation(bool personal)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new TraktCacheService(() => now);
        var user = Guid.NewGuid();
        var prediction = new DiscoveryResult { UserId = user, GeneratedAt = now };
        if (personal)
        {
            cache.SetPersonalWithLease(user, prediction, "source-a", false);
        }
        else
        {
            cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11 }]);
            cache.SetTrending(user, prediction, false);
        }

        var fresh = cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12))!;
        now = now.AddHours(24);
        Assert.Null(cache.GetPredictionLease(user, personal, TimeSpan.FromHours(12)));
        Assert.False(cache.IsCurrentPrediction(user, personal, fresh, TimeSpan.FromHours(12)));
        Assert.Null(cache.GetRetainedPredictionLease(user, personal, "source-a"));
        if (personal)
        {
            cache.DeferPersonal(user, TimeSpan.FromSeconds(30), "source-a");
        }
        else
        {
            cache.MarkTrendingFailed(TimeSpan.FromSeconds(30));
        }
        var retained = cache.GetRetainedPredictionLease(user, personal, "source-a")!;
        Assert.True(retained.Retained);
        Assert.True(cache.IsCurrentPrediction(user, personal, retained, TimeSpan.FromHours(12)));
        var bound = cache.BindPosterPolicy(user, personal, retained, true)!;
        Assert.True(bound.Retained);
        Assert.Equal(retained.PoolRevision, bound.PoolRevision);
        Assert.True(cache.IsCurrentPrediction(user, personal, bound, TimeSpan.FromHours(12)));
        if (personal)
        {
            cache.InvalidatePersonal(user);
        }
        else
        {
            cache.InvalidateTrendingPool();
        }
        Assert.False(cache.IsCurrentPrediction(user, personal, bound, TimeSpan.FromHours(12)));
        Assert.Null(cache.GetRetainedPredictionLease(user, personal, "source-a"));
    }

    [Fact]
    public void RetainedPersonalLeaseRequiresExactCredentialBindingAndDoesNotCrossUsers()
    {
        var now = DateTime.UtcNow;
        var cache = new TraktCacheService(() => now);
        var user = Guid.NewGuid();
        cache.SetPersonalWithLease(user, new DiscoveryResult { UserId = user }, "source-a");
        now = now.AddHours(24);
        cache.DeferPersonal(user, TimeSpan.FromSeconds(30), "source-a");
        Assert.NotNull(cache.GetRetainedPredictionLease(user, personal: true, "source-a"));
        Assert.Null(cache.GetRetainedPredictionLease(user, personal: true, "source-b"));
        Assert.Null(cache.GetRetainedPredictionLease(Guid.NewGuid(), personal: true, "source-a"));
        cache.InvalidateMismatchedPersonalSource(user, "source-b");
        cache.DeferPersonal(user, TimeSpan.FromSeconds(30), "source-b");
        Assert.Null(cache.GetRetainedPredictionLease(user, personal: true, "source-b"));
    }

    [Fact]
    public void RetainedTrendingLeaseCannotSurviveRawPoolReplacement()
    {
        var now = DateTime.UtcNow;
        var cache = new TraktCacheService(() => now);
        var user = Guid.NewGuid();
        cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 11 }]);
        cache.SetTrending(user, new DiscoveryResult { UserId = user });
        now = now.AddHours(24);
        cache.MarkTrendingFailed(TimeSpan.FromSeconds(30));
        var retained = cache.GetRetainedPredictionLease(user, personal: false)!;
        cache.SetTrendingPool([new ExternalDiscoveryCandidate { TmdbId = 22 }]);
        cache.MarkTrendingFailed(TimeSpan.FromSeconds(30));
        Assert.False(cache.IsCurrentPrediction(user, personal: false, retained, TimeSpan.FromHours(12)));
        Assert.Null(cache.GetRetainedPredictionLease(user, personal: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedStrictPosterWorkerCannotBorrowAReboundInsecureSnapshot(bool personal)
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var prediction = Result(user);
        prediction.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77, MediaType = "movie" });
        if (personal) cache.SetPersonalWithLease(user, prediction, "producer", false);
        else cache.SetTrending(user, prediction, false);
        var strict = cache.GetPredictionLease(user, personal, _ttl)!;
        var queued = new QueuedPosterContext();
        var previous = SynchronizationContext.Current;
        Task<DiscoveryResult> older;
        DiscoveryResult? borrowed = null;
        try
        {
            SynchronizationContext.SetSynchronizationContext(queued);
            older = cache.HydratePostersAsync(user, personal, strict, (copy, _) =>
            {
                borrowed = copy;
                return Task.FromResult(copy);
            }, TestContext.Current.CancellationToken);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        try
        {
            var insecure = cache.BindPosterPolicy(user, personal, strict, true)!;
            var newer = await cache.HydratePostersAsync(user, personal, insecure, (copy, _) =>
            {
                copy.Recommendations[0].PosterPath = "/insecure.jpg";
                copy.ActualPosterSkipCertificateValidation = true;
                return Task.FromResult(copy);
            }, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("/insecure.jpg", newer.Recommendations[0].PosterPath);
            Assert.False(older.IsCompleted);
        }
        finally
        {
            queued.Resume();
        }

        var response = await older.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Null(response.Recommendations[0].PosterPath);
        Assert.NotNull(borrowed);
        Assert.Null(borrowed.Recommendations[0].PosterPath);
        Assert.False(borrowed.ActualPosterSkipCertificateValidation);
        var stored = cache.GetPredictionLease(user, personal, _ttl)!;
        Assert.Equal(strict.EntryId, stored.EntryId);
        Assert.True(stored.PosterPolicy);
        Assert.Equal("/insecure.jpg", stored.Result.Recommendations[0].PosterPath);
    }

    private sealed class QueuedPosterContext : SynchronizationContext
    {
        private SendOrPostCallback? _callback;
        private object? _state;

        public override void Post(SendOrPostCallback d, object? state)
        {
            _callback = d;
            _state = state;
        }

        internal void Resume() => _callback!(_state);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PosterPolicyMismatchUnderTheSameEntryIdNeverReturnsNewPolicyImagesToAnOlderLease(bool personal)
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var original = Result(user);
        original.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77, MediaType = "movie", PosterPath = "/strict.jpg" });
        if (personal) cache.SetPersonalWithLease(user, original, "producer", false);
        else cache.SetTrending(user, original, false);
        var strict = cache.GetPredictionLease(user, personal, _ttl)!;
        var insecure = cache.BindPosterPolicy(user, personal, strict, true)!;
        await cache.HydratePostersAsync(user, personal, insecure, (copy, _) =>
        {
            copy.Recommendations[0].PosterPath = "/insecure.jpg";
            copy.ActualPosterSkipCertificateValidation = true;
            return Task.FromResult(copy);
        }, TestContext.Current.CancellationToken);
        var calls = 0;
        var mismatched = await cache.HydratePostersAsync(user, personal, strict, (copy, _) =>
        {
            calls++;
            return Task.FromResult(copy);
        }, TestContext.Current.CancellationToken);
        Assert.Equal(0, calls);
        Assert.Null(mismatched.Recommendations[0].PosterPath);
        Assert.Equal(strict.EntryId, cache.GetPredictionLease(user, personal, _ttl)!.EntryId);
        Assert.Equal("/insecure.jpg", cache.GetPredictionLease(user, personal, _ttl)!.Result.Recommendations[0].PosterPath);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreCancelledDirectPosterEntryDoesNotCreateAFlightOrConsumeRetry(bool personal, bool leaseOverload)
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var prediction = Result(user);
        prediction.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77, MediaType = "movie" });
        if (personal) cache.SetPersonal(user, prediction);
        else cache.SetTrending(user, prediction);
        var lease = cache.GetPredictionLease(user, personal, _ttl)!;
        var cancelledCalls = 0;
        Task<DiscoveryResult> CancelledHydrate(DiscoveryResult copy, CancellationToken token)
        {
            Interlocked.Increment(ref cancelledCalls);
            return Task.FromResult(copy);
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaseOverload
            ? cache.HydratePostersAsync(user, personal, lease, CancelledHydrate, cancelled.Token)
            : cache.HydratePostersAsync(user, personal, prediction, CancelledHydrate, cancelled.Token));
        var validCalls = 0;
        var response = await cache.HydratePostersAsync(user, personal, lease, (copy, _) =>
        {
            Interlocked.Increment(ref validCalls);
            copy.Recommendations[0].PosterPath = "/valid.jpg";
            return Task.FromResult(copy);
        }, TestContext.Current.CancellationToken);
        Assert.Equal(0, cancelledCalls);
        Assert.Equal(1, validCalls);
        Assert.Equal("/valid.jpg", response.Recommendations[0].PosterPath);
        Assert.Equal(lease.EntryId, cache.GetPredictionLease(user, personal, _ttl)!.EntryId);
    }

    [Fact]
    public async Task PosterPolicyRebindRevokesTheOldFlightWithoutRevokingProducerOrPrediction()
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var original = Result(user);
        original.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77, Score = 0.6 });
        var lease = cache.SetPersonalWithLease(user, original, "producer-a", true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldFlight = cache.HydratePostersAsync(
            user,
            true,
            lease,
            async (copy, token) =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
                copy.Recommendations[0].PosterPath = "/old-policy.jpg";
                copy.ActualPosterSkipCertificateValidation = true;
                return copy;
            },
            TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var current = cache.BindPosterPolicy(user, true, lease, false)!;
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await oldFlight.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var fresh = await cache.HydratePostersAsync(
            user,
            true,
            current,
            (copy, _) =>
            {
                copy.Recommendations[0].PosterPath = "/current-policy.jpg";
                copy.ActualPosterSkipCertificateValidation = false;
                return Task.FromResult(copy);
            },
            TestContext.Current.CancellationToken);
        release.TrySetResult();
        var stored = cache.GetPredictionLease(user, true, _ttl)!;
        Assert.Equal(lease.EntryId, stored.EntryId);
        Assert.Equal(lease.ProducerIdentity, stored.ProducerIdentity);
        Assert.False(stored.PosterPolicy);
        Assert.Equal("/current-policy.jpg", fresh.Recommendations[0].PosterPath);
        Assert.Equal("/current-policy.jpg", stored.Result.Recommendations[0].PosterPath);
        Assert.Null(original.Recommendations[0].PosterPath);
    }

    [Theory]
    [InlineData("replacement", true)]
    [InlineData("replacement", false)]
    [InlineData("eviction", true)]
    [InlineData("eviction", false)]
    [InlineData("pool", false)]
    public async Task RevokedPosterWorkSettlesWithoutASecondLookupOrTimeout(string boundary, bool personal)
    {
        var cache = new TraktCacheService { MaximumUserEntries = 1 };
        var user = Guid.NewGuid();
        var prediction = Result(user);
        if (personal) cache.SetPersonal(user, prediction);
        else cache.SetTrending(user, prediction);
        var lease = cache.GetPredictionLease(user, personal, TimeSpan.FromHours(1))!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hydrate = cache.HydratePostersAsync(
            user,
            personal,
            lease,
            async (copy, token) =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return copy;
            },
            TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (boundary == "pool") cache.SetTrendingPool([]);
        else if (personal) cache.SetPersonal(boundary == "eviction" ? Guid.NewGuid() : user, Result(user));
        else cache.SetTrending(boundary == "eviction" ? Guid.NewGuid() : user, Result(user));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await hydrate.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(cache.IsCurrentPrediction(user, personal, lease, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void ProducerIdentityInvalidatesOnlyMismatchedPersonalResultAndBackoff()
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        var original = Result(user);
        cache.SetPersonalWithLease(user, original, "account-a");
        cache.SetPersonalWithLease(other, Result(other), "other");
        cache.MarkPersonalFailed(user, null, "account-a");
        cache.InvalidateMismatchedPersonalSource(user, "account-a");
        Assert.Same(original, cache.GetPersonal(user, _ttl));
        Assert.True(cache.IsPersonalBackoffActive(user));
        cache.InvalidateMismatchedPersonalSource(user, "account-b");
        Assert.Null(cache.GetPersonal(user, _ttl));
        Assert.False(cache.IsPersonalBackoffActive(user));
        Assert.NotNull(cache.GetPersonal(other, _ttl));
    }

    [Fact]
    public void InvalidatedTrendingRevisionCannotBeRepublishedByAnOlderFetch()
    {
        var cache = new TraktCacheService();
        var revision = cache.CaptureTrendingRevision();
        var old = new[] { new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.ExternalDiscoveryCandidate { TmdbId = 77 } };
        cache.InvalidateTrendingPool();
        Assert.False(cache.TrySetTrendingPool(old, revision));
        Assert.Null(cache.GetTrendingPool(TimeSpan.FromHours(12)));
        var current = cache.CaptureTrendingRevision();
        Assert.True(cache.TrySetTrendingPool(old, current));
        Assert.Same(old, cache.GetTrendingPool(TimeSpan.FromHours(12)));
        cache.RequestTrendingRefresh();
        Assert.False(cache.TrySetTrendingPool(old, current));
        Assert.Same(old, cache.GetLastGoodTrendingPool(TimeSpan.FromHours(12)));
    }

    private readonly TimeSpan _ttl = TimeSpan.FromHours(1);
    private DateTime _now = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private TraktCacheService Create() => new(() => _now);

    private static DiscoveryResult Result(Guid userId) => new() { UserId = userId, ActualPosterSkipCertificateValidation = false };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PredictionLeaseDistinguishesReplacementEvenWhenTheSameResultObjectIsStoredAgain(bool personal)
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var result = Result(user);
        if (personal) cache.SetPersonal(user, result);
        else cache.SetTrending(user, result);
        var old = cache.GetPredictionLease(user, personal, _ttl)!;
        if (personal) cache.SetPersonal(user, result);
        else cache.SetTrending(user, result);
        var replacement = cache.GetPredictionLease(user, personal, _ttl)!;
        Assert.NotEqual(old.EntryId, replacement.EntryId);
        Assert.False(cache.IsCurrentPrediction(user, personal, old, _ttl));
        cache.InvalidatePrediction(user, personal, old);
        Assert.True(cache.IsCurrentPrediction(user, personal, replacement, _ttl));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PosterHydration_CoalescesWaitersWithoutMutatingOrRenewingThePrediction(bool personal)
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var original = Result(user);
        original.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77, Score = 0.6 });
        if (personal) cache.SetPersonal(user, original);
        else cache.SetTrending(user, original);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<DiscoveryResult> Hydrate(DiscoveryResult copy, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            copy.GeneratedAt = copy.GeneratedAt.AddDays(1);
            copy.Recommendations[0].Score = 0.1;
            copy.Recommendations[0].PosterPath = "/image.jpg";
            return copy;
        }

        using var cancelled = new CancellationTokenSource();
        var first = cache.HydratePostersAsync(user, personal, original, Hydrate, cancelled.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = cache.HydratePostersAsync(user, personal, original, Hydrate, TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.TrySetResult();
        var recovered = await second;
        Assert.Equal(1, calls);
        Assert.Equal("/image.jpg", recovered.Recommendations[0].PosterPath);
        Assert.Equal(0.6, recovered.Recommendations[0].Score);
        Assert.Equal(original.GeneratedAt, recovered.GeneratedAt);
        Assert.Null(original.Recommendations[0].PosterPath);
        recovered.Recommendations[0].PosterPath = "/client.jpg";
        var retained = personal ? cache.GetPersonal(user, _ttl) : cache.GetTrending(user, _ttl);
        Assert.Equal("/image.jpg", retained!.Recommendations[0].PosterPath);
        Assert.True(cache.IsCurrentPrediction(user, personal, original, _ttl));
        _now = _now.Add(_ttl).AddSeconds(1);
        Assert.False(cache.IsCurrentPrediction(user, personal, original, _ttl));
        Assert.Null(personal ? cache.GetPersonal(user, _ttl) : cache.GetTrending(user, _ttl));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PosterHydration_FailurePreservesCacheAndRetriesAfterCooldown(bool throws)
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var original = Result(user);
        original.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77, Score = 0.6 });
        cache.SetPersonal(user, original);
        var calls = 0;
        Task<DiscoveryResult> Hydrate(DiscoveryResult copy, CancellationToken token)
        {
            calls++;
            if (calls == 1 && throws) throw new System.Net.Http.HttpRequestException("provider unavailable");
            if (calls > 1) copy.Recommendations[0].PosterPath = "/recovered.jpg";
            return Task.FromResult(copy);
        }

        Assert.Null((await cache.HydratePostersAsync(user, true, original, Hydrate, TestContext.Current.CancellationToken)).Recommendations[0].PosterPath);
        await cache.HydratePostersAsync(user, true, cache.GetPersonal(user, _ttl)!, Hydrate, TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
        _now = _now.AddSeconds(31);
        var recovered = await cache.HydratePostersAsync(user, true, cache.GetPersonal(user, _ttl)!, Hydrate, TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
        Assert.Equal("/recovered.jpg", recovered.Recommendations[0].PosterPath);
        Assert.Equal(0.6, recovered.Recommendations[0].Score);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PosterHydration_LateLookupCannotOverwriteAReplacementOrInvalidatedEntry(bool invalidate)
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var original = Result(user);
        original.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77 });
        cache.SetPersonal(user, original);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = cache.HydratePostersAsync(user, true, original, async (copy, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            copy.Recommendations[0].PosterPath = "/old.jpg";
            return copy;
        }, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var newer = Result(user);
        if (invalidate) cache.InvalidatePersonal(user);
        else cache.SetPersonal(user, newer);
        release.TrySetResult();
        await pending;
        Assert.Same(invalidate ? null : newer, cache.GetPersonal(user, _ttl));
    }

    [Fact]
    public async Task PosterHydration_IsIsolatedByUserAndSourceAndRejectsForeignResults()
    {
        var cache = Create();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var personal = Result(first);
        var trending = Result(first);
        var other = Result(second);
        foreach (var prediction in new[] { personal, trending, other }) prediction.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77 });
        cache.SetPersonal(first, personal);
        cache.SetTrending(first, trending);
        cache.SetPersonal(second, other);
        await cache.HydratePostersAsync(first, true, personal, (copy, token) =>
        {
            copy.Recommendations[0].PosterPath = "/personal.jpg";
            return Task.FromResult(copy);
        }, TestContext.Current.CancellationToken);
        await cache.HydratePostersAsync(first, false, trending, (copy, token) =>
        {
            copy.Recommendations[0].PosterPath = "/trending.jpg";
            return Task.FromResult(copy);
        }, TestContext.Current.CancellationToken);
        await cache.HydratePostersAsync(second, true, other, (copy, token) => Task.FromResult(cache.GetPersonal(first, _ttl)!), TestContext.Current.CancellationToken);
        Assert.Equal("/personal.jpg", cache.GetPersonal(first, _ttl)!.Recommendations[0].PosterPath);
        Assert.Equal("/trending.jpg", cache.GetTrending(first, _ttl)!.Recommendations[0].PosterPath);
        Assert.Null(cache.GetPersonal(second, _ttl)!.Recommendations[0].PosterPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulUncooperativeLatePosterCannotOverwriteTheReplacement(bool invalidateFirst)
    {
        var cache = Create();
        var user = Guid.NewGuid();
        var original = Result(user);
        original.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77, Score = 0.1 });
        var oldLease = cache.SetPersonalWithLease(user, original, "old-producer", false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<DiscoveryResult>? actualProducer = null;
        async Task<DiscoveryResult> Produce(DiscoveryResult copy)
        {
            await release.Task;
            copy.Recommendations[0].PosterPath = "/successfully-completed-old.jpg";
            return copy;
        }

        var owner = cache.HydratePostersAsync(user, true, oldLease, (copy, _) =>
        {
            actualProducer = Produce(copy);
            entered.TrySetResult();
            return actualProducer;
        }, TestContext.Current.CancellationToken);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var producer = actualProducer!;
            var newer = Result(user);
            newer.GeneratedAt = original.GeneratedAt.AddMinutes(1);
            newer.Recommendations.Add(new DiscoveryRecommendation { TmdbId = 77, Score = 0.9 });
            if (invalidateFirst) cache.InvalidatePersonal(user);
            var currentLease = cache.SetPersonalWithLease(user, newer, "new-producer", false);
            await owner.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(producer.IsCompleted);
            await cache.HydratePostersAsync(user, true, currentLease, (copy, _) =>
            {
                copy.Recommendations[0].PosterPath = "/current.jpg";
                return Task.FromResult(copy);
            }, TestContext.Current.CancellationToken);
            release.TrySetResult();
            var lateSuccess = await producer.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("/successfully-completed-old.jpg", lateSuccess.Recommendations[0].PosterPath);
            Assert.Equal(TaskStatus.RanToCompletion, producer.Status);
            var current = cache.GetPredictionLease(user, true, _ttl)!;
            Assert.Equal(currentLease.EntryId, current.EntryId);
            Assert.Equal("new-producer", current.ProducerIdentity);
            Assert.Equal("/current.jpg", current.Result.Recommendations[0].PosterPath);
            Assert.Equal(0.9, current.Result.Recommendations[0].Score);
            Assert.Equal(newer.GeneratedAt, current.Result.GeneratedAt);
            Assert.False(cache.IsCurrentPrediction(user, true, oldLease, _ttl));
        }
        catch (Exception exception) when (exception is Xunit.Sdk.XunitException or OperationCanceledException or TimeoutException or IOException or InvalidOperationException)
        {
            failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
        }
        finally
        {
            release.TrySetResult();
            await DrainStartedTasksAsync(failure, actualProducer, owner);
        }

        failure?.Throw();
    }

    private static async Task DrainStartedTasksAsync(System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure, params Task?[] tasks)
    {
        var cleanupFailures = new List<Exception>();
        foreach (var task in tasks)
        {
            if (task is null) continue;
            var completion = task.ContinueWith(completed => completed.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                var aggregate = await completion.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                if (aggregate is not null) cleanupFailures.Add(aggregate);
                else if (task.IsCanceled) cleanupFailures.Add(new TaskCanceledException(task));
            }
            catch (TimeoutException exception)
            {
                cleanupFailures.Add(exception);
            }
        }

        if (cleanupFailures.Count == 0) return;
        var cleanupFailure = new AggregateException("Started tasks failed to drain cleanly.", cleanupFailures);
        if (failure is not null) failure.SourceException.Data["Task cleanup failures"] = cleanupFailure;
        else System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TaskCleanupObservesBothFailuresAndPreservesTheOriginalAssertion(bool originalFailure, bool cancelledProducer)
    {
        var assertion = new InvalidOperationException("original assertion");
        var captured = originalFailure ? System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(assertion) : null;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var producerFailure = new IOException("producer failed");
        var ownerFailure = new IOException("owner failed");
        var producer = cancelledProducer ? Task.FromCanceled(cancelled.Token) : Task.FromException(producerFailure);
        var owner = Task.FromException(ownerFailure);
        var observed = await Record.ExceptionAsync(async () =>
        {
            await DrainStartedTasksAsync(captured, producer, owner);
            captured?.Throw();
        });

        var cleanup = originalFailure
            ? Assert.IsType<AggregateException>(assertion.Data["Task cleanup failures"])
            : Assert.IsType<AggregateException>(observed);
        Assert.Equal(2, cleanup.InnerExceptions.Count);
        var failures = cleanup.Flatten().InnerExceptions;
        Assert.Contains(ownerFailure, failures);
        if (cancelledProducer) Assert.Contains(failures, exception => exception is TaskCanceledException);
        else Assert.Contains(producerFailure, failures);
        if (originalFailure) Assert.Same(assertion, observed);
        Assert.True(producer.IsCompleted);
        Assert.True(owner.IsCompleted);
    }

    [Fact]
    public void LateScoringCannotRenewOrOutliveTheSourcePoolsOwnTtl()
    {
        var cache = Create();
        var pool = Pool();
        var owner = Guid.NewGuid();
        var result = Result(owner);
        cache.SetTrendingPool(pool);
        _now = _now.Add(_ttl).AddSeconds(-1);
        Assert.True(cache.TrySetTrending(owner, result, pool, _ttl));
        Assert.Same(result, cache.GetTrending(owner, _ttl));
        _now = _now.AddSeconds(2);
        Assert.Null(cache.GetTrending(owner, _ttl));
        Assert.Null(cache.GetLastGoodTrending(owner, _ttl, pool));
        Assert.False(cache.TrySetTrending(owner, Result(owner), pool, _ttl));
        Assert.Null(cache.GetTrendingPool(_ttl));
    }

    [Fact]
    public void ADeletedSourcePoolCannotBeRepublishedByItsLateUserScore()
    {
        var cache = Create();
        var pool = Pool();
        var owner = Guid.NewGuid();
        cache.SetTrendingPool(pool);
        cache.InvalidateTrendingPool();
        Assert.False(cache.TrySetTrending(owner, Result(owner), pool, _ttl));
        Assert.Null(cache.GetTrending(owner, _ttl));
        Assert.Equal(0, cache.CaptureStatistics().TrendingEntries);
    }

    [Fact]
    public void PersonalInvalidationCannotRemoveAnEvictionCandidateDuringAnAdmittedResultTransaction()
    {
        var cache = new TraktCacheService(() => _now) { MaximumUserEntries = 1 };
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        cache.SetPersonal(owner, Result(owner));
        using var started = new System.Threading.ManualResetEventSlim();
        Exception? error = null;
        var worker = new System.Threading.Thread(() =>
        {
            started.Set();
            error = Record.Exception(() => cache.InvalidatePersonal(owner));
        }) { IsBackground = true };
        var gate = Assert.IsType<System.Threading.Lock>(typeof(TraktCacheService).GetField("_resultGate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(cache));
        try
        {
            using (gate.EnterScope())
            {
                worker.Start();
                Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                Assert.True(System.Threading.SpinWait.SpinUntil(() => (worker.ThreadState & (System.Threading.ThreadState.WaitSleepJoin | System.Threading.ThreadState.Stopped)) != 0, TimeSpan.FromSeconds(5)));
                Assert.False(worker.Join(0));
                Assert.NotNull(cache.GetPersonal(owner, _ttl));
            }

            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(error);
            cache.SetPersonal(other, Result(other));
            Assert.Null(cache.GetPersonal(owner, _ttl));
            Assert.NotNull(cache.GetPersonal(other, _ttl));
            Assert.Equal(1, cache.CaptureStatistics().PersonalEntries);
        }
        finally
        {
            if (worker.IsAlive) worker.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void AFullBackoffRegistryKeepsAdmittedUsersAndAllowsTheirOwnDeadlineToBeExtended()
    {
        var cache = new TraktCacheService(() => _now) { MaximumUserEntries = 1 };
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        cache.MarkPersonalFailed(owner, TimeSpan.FromSeconds(30));
        cache.MarkPersonalFailed(other, TimeSpan.FromSeconds(30));
        Assert.True(cache.IsPersonalBackoffActive(owner));
        Assert.False(cache.IsPersonalBackoffActive(other));
        Assert.Equal(1, cache.CaptureStatistics().CapacityDeferrals);
        cache.MarkPersonalFailed(owner, TimeSpan.FromSeconds(90));
        _now = _now.AddSeconds(31);
        Assert.True(cache.IsPersonalBackoffActive(owner));
        Assert.Null(cache.ReservePersonal(other));
        Assert.Equal(1, cache.CaptureStatistics().BackoffEntries);
    }

    [Fact]
    public void ABackoffBeyondTheRepresentableUtcRangeSaturatesInsteadOfOverflowingOrDiscardingTheOwner()
    {
        _now = DateTime.SpecifyKind(DateTime.MaxValue.AddSeconds(-10), DateTimeKind.Utc);
        var cache = Create();
        var owner = Guid.NewGuid();
        cache.MarkPersonalFailed(owner, TimeSpan.FromSeconds(90));
        Assert.True(cache.IsPersonalBackoffActive(owner));
        _now = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        Assert.False(cache.IsPersonalBackoffActive(owner));
        Assert.Equal(0, cache.CaptureStatistics().BackoffEntries);
    }

    private static IReadOnlyList<ExternalDiscoveryCandidate> Pool() =>
    [
        new ExternalDiscoveryCandidate { TmdbId = 11, MediaType = "movie", Title = "Alpha" },
    ];

    [Fact]
    public void Personal_SetThenGet_ReturnsEntryWhenFresh()
    {
        var cache = Create();
        var userId = Guid.NewGuid();
        var result = Result(userId);

        cache.SetPersonal(userId, result);

        Assert.Same(result, cache.GetPersonal(userId, _ttl));
    }

    [Fact]
    public void Personal_ReturnsNull_WhenStale()
    {
        var cache = Create();
        var userId = Guid.NewGuid();
        cache.SetPersonal(userId, Result(userId));

        _now = _now.Add(_ttl).AddSeconds(1);

        Assert.Null(cache.GetPersonal(userId, _ttl));
    }

    [Fact]
    public void Personal_Miss_ReturnsNull()
    {
        Assert.Null(Create().GetPersonal(Guid.NewGuid(), _ttl));
    }

    [Fact]
    public void Personal_IsIsolatedPerUser()
    {
        var cache = Create();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        cache.SetPersonal(a, Result(a));

        Assert.NotNull(cache.GetPersonal(a, _ttl));
        Assert.Null(cache.GetPersonal(b, _ttl));
    }

    [Fact]
    public void Personal_Invalidate_DropsEntry()
    {
        var cache = Create();
        var userId = Guid.NewGuid();
        cache.SetPersonal(userId, Result(userId));

        cache.InvalidatePersonal(userId);

        Assert.Null(cache.GetPersonal(userId, _ttl));
    }

    [Fact]
    public void Trending_SetThenGet_ReturnsRawPoolWhenFresh()
    {
        var cache = Create();
        var pool = Pool();
        cache.SetTrendingPool(pool);
        Assert.Same(pool, cache.GetTrendingPool(_ttl));
    }

    [Fact]
    public void Trending_ReturnsNull_WhenStale()
    {
        var cache = Create();
        cache.SetTrendingPool(Pool());
        _now = _now.Add(_ttl).AddSeconds(1);
        Assert.Null(cache.GetTrendingPool(_ttl));
    }

    [Fact]
    public void Trending_Invalidate_DropsEntry()
    {
        var cache = Create();
        cache.SetTrendingPool(Pool());
        cache.InvalidateTrendingPool();
        Assert.Null(cache.GetTrendingPool(_ttl));
    }

    [Fact]
    public void TrendingScored_SetThenGet_ReturnsEntryWhenFresh()
    {
        var cache = Create();
        var userId = Guid.NewGuid();
        var result = Result(userId);

        cache.SetTrending(userId, result);

        Assert.Same(result, cache.GetTrending(userId, _ttl));
    }

    [Fact]
    public void TrendingScored_ReturnsNull_WhenStale()
    {
        var cache = Create();
        var userId = Guid.NewGuid();
        cache.SetTrending(userId, Result(userId));

        _now = _now.Add(_ttl).AddSeconds(1);

        Assert.Null(cache.GetTrending(userId, _ttl));
    }

    [Fact]
    public void TrendingScored_IsIsolatedPerUser()
    {
        var cache = Create();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        cache.SetTrending(a, Result(a));

        Assert.NotNull(cache.GetTrending(a, _ttl));
        Assert.Null(cache.GetTrending(b, _ttl));
    }

    [Fact]
    public void TrendingPool_Invalidate_DropsScoredEntries()
    {
        var cache = Create();
        var userId = Guid.NewGuid();
        cache.SetTrendingPool(Pool());
        cache.SetTrending(userId, Result(userId));

        cache.InvalidateTrendingPool();

        Assert.Null(cache.GetTrendingPool(_ttl));
        Assert.Null(cache.GetTrending(userId, _ttl));
    }

    [Fact]
    public void Backoff_InactiveByDefault()
    {
        Assert.False(Create().IsPersonalBackoffActive(Guid.NewGuid()));
    }

    [Fact]
    public void MarkFailed_WithoutRetryAfter_BacksOffForDefaultWindow()
    {
        var cache = Create();
        var userId = Guid.NewGuid();

        cache.MarkPersonalFailed(userId, null);
        Assert.True(cache.IsPersonalBackoffActive(userId));

        // Still active just before the default window elapses, clear just after.
        _now = _now.Add(TraktCacheService.DefaultFailureBackoff).AddSeconds(-1);
        Assert.True(cache.IsPersonalBackoffActive(userId));
        _now = _now.AddSeconds(2);
        Assert.False(cache.IsPersonalBackoffActive(userId));
    }

    [Fact]
    public void MarkFailed_WithRetryAfter_UsesServerDelay()
    {
        var cache = Create();
        var userId = Guid.NewGuid();

        cache.MarkPersonalFailed(userId, TimeSpan.FromSeconds(30));

        _now = _now.AddSeconds(29);
        Assert.True(cache.IsPersonalBackoffActive(userId));
        _now = _now.AddSeconds(2);
        Assert.False(cache.IsPersonalBackoffActive(userId));
    }

    [Fact]
    public void MarkFailed_WithNonPositiveRetryAfter_FallsBackToDefault()
    {
        var cache = Create();
        var userId = Guid.NewGuid();

        cache.MarkPersonalFailed(userId, TimeSpan.Zero);

        // Zero is not a usable delay, so the default window applies instead of clearing immediately.
        _now = _now.Add(TraktCacheService.DefaultFailureBackoff).AddSeconds(-1);
        Assert.True(cache.IsPersonalBackoffActive(userId));
    }

    [Fact]
    public void MarkEmpty_BacksOffForShortWindowOnly()
    {
        var cache = Create();
        var userId = Guid.NewGuid();

        cache.MarkPersonalEmpty(userId);
        Assert.True(cache.IsPersonalBackoffActive(userId));

        _now = _now.Add(TraktCacheService.EmptyBackoff).AddSeconds(1);
        Assert.False(cache.IsPersonalBackoffActive(userId));
    }

    [Fact]
    public void SetPersonal_ClearsActiveBackoff()
    {
        var cache = Create();
        var userId = Guid.NewGuid();
        cache.MarkPersonalFailed(userId, null);

        cache.SetPersonal(userId, Result(userId));

        // A fresh positive result must serve immediately, not wait out the backoff.
        Assert.False(cache.IsPersonalBackoffActive(userId));
        Assert.NotNull(cache.GetPersonal(userId, _ttl));
    }

    [Fact]
    public void Backoff_IsIsolatedPerUser()
    {
        var cache = Create();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        cache.MarkPersonalFailed(a, null);

        Assert.True(cache.IsPersonalBackoffActive(a));
        Assert.False(cache.IsPersonalBackoffActive(b));
    }

    [Fact]
    public void InvalidatePersonal_ClearsBackoff()
    {
        var cache = Create();
        var userId = Guid.NewGuid();
        cache.MarkPersonalFailed(userId, null);

        cache.InvalidatePersonal(userId);

        // A request/dismiss mutation must not leave the user served nothing for the failure window.
        Assert.False(cache.IsPersonalBackoffActive(userId));
    }
}
