using System;
using System.Collections.Generic;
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

    private static DiscoveryResult Result(Guid userId) => new() { UserId = userId };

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
