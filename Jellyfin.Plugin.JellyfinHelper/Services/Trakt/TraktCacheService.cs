using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Trakt;

/// <summary>
///     Personal results per user, per-user trending results, plus one global trending candidate pool.
///     The pool stays raw (unscored, unfiltered) so every user scores the full set with their own
///     filters; a single shared ranking would shrink it to the first user's top-N for everyone else.
///     Best-effort and process-local; the task warms it, requests refresh it lazily.
/// </summary>
public sealed class TraktCacheService
{
    /// <summary>Default backoff for a failed personal fetch when the server gave no Retry-After.</summary>
    public static readonly TimeSpan DefaultFailureBackoff = TimeSpan.FromMinutes(5);

    /// <summary>Short dampener for a stable empty personal result (Trakt itself returned nothing), enough to
    /// absorb duplicate tab loads without hiding a result that only appears once the user's data changes.</summary>
    public static readonly TimeSpan EmptyBackoff = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<Guid, CacheEntry<DiscoveryResult>> _personal = new();
    private readonly ConcurrentDictionary<Guid, CacheEntry<DiscoveryResult>> _trendingScored = new();

    // Negative cache: the UTC instant until which a user's personal fetch should not be retried. A failure
    // backs off (so a rate-limited or down Trakt is not hammered every tab load); a legitimately empty result
    // backs off only briefly (just to absorb duplicate loads) so a genuine first result appears fast.
    private readonly ConcurrentDictionary<Guid, PersonalBackoff> _personalBackoffUntil = new();
    private readonly Dictionary<Guid, Guid> _personalReservations = new();
    private readonly Lock _resultGate = new();

    private readonly Func<DateTime> _utcNow;
    private readonly Lock _trendingGate = new();
    private readonly Dictionary<Guid, TrendingScoringBackoff> _trendingScoringBackoff = new();
    private bool _trendingRefreshRequired;
    private DateTime _trendingBackoffUntil;
    private bool _trendingRetainedAllowed;
    private bool _trendingDeferred;
    private long _capacityDeferrals;
    // A requested fetch revokes older fetches, but scoring remains valid until the raw pool changes.
    private long _trendingRevision;
    private long _trendingRefreshRevision;

    // volatile so a set/invalidate on one thread is observed by a concurrent reader without a lock. The
    // reference assignment is already atomic; volatile only forbids a stale cached read, which is all this
    // best-effort pool needs - a full lock would be overkill for process-local cache state.
    private volatile CacheEntry<IReadOnlyList<ExternalDiscoveryCandidate>>? _trending;

    /// <summary>
    ///     Initializes a new instance of the <see cref="TraktCacheService"/> class.
    /// </summary>
    /// <param name="utcNow">Clock seam for deterministic TTL handling in tests; defaults to UTC now.</param>
    public TraktCacheService(Func<DateTime>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    internal int MaximumUserEntries
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = 512;

    internal int TrendingCooldownCount
    {
        get
        {
            lock (_trendingGate)
            {
                return _trendingScoringBackoff.Count;
            }
        }
    }

    /// <summary>
    ///     Returns a user's cached personal result when present and not past <paramref name="ttl"/>, else null.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="ttl">The maximum age a cached entry may have to be served.</param>
    /// <returns>The cached result, or null on miss or stale.</returns>
    public DiscoveryResult? GetPersonal(Guid userId, TimeSpan ttl)
        => GetPredictionLease(userId, personal: true, ttl)?.Result;

    /// <summary>
    ///     Stores (or replaces) a user's personal result with the current timestamp.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="result">The result to cache.</param>
    public void SetPersonal(Guid userId, DiscoveryResult result)
        => SetPersonalWithLease(userId, result);

    internal PredictionLease SetPersonalWithLease(Guid userId, DiscoveryResult result, string? producerIdentity = null, bool? posterPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var lease = StoreResult(_personal, userId, result, producerIdentity, posterPolicy);

        // A fresh positive result clears any backoff so the user is served immediately rather than waiting it out.
        _personalBackoffUntil.TryRemove(userId, out _);
        return lease;
    }

    /// <summary>
    ///     Suppresses personal fetches for this user until the backoff elapses, after a failed fetch. The delay is
    ///     the server's Retry-After when supplied, otherwise <see cref="DefaultFailureBackoff"/>.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="retryAfter">The server-requested backoff, if any.</param>
    /// <param name="producerIdentity">Opaque identity of the credential source producing the backoff.</param>
    public void MarkPersonalFailed(Guid userId, TimeSpan? retryAfter, string? producerIdentity = null)
    {
        var delay = retryAfter is { } wait && wait > TimeSpan.Zero ? wait : DefaultFailureBackoff;
        StoreBackoff(userId, delay, producerIdentity, retainedAllowed: true);
    }

    internal void MarkPersonalRejected(Guid userId, TimeSpan? retryAfter, string producerIdentity)
    {
        InvalidatePersonal(userId);
        StoreBackoff(userId, retryAfter is { } wait && wait > TimeSpan.Zero ? wait : DefaultFailureBackoff, producerIdentity);
    }

    internal bool IsTransientRefreshUnavailable(Guid userId, bool personal, string? producerIdentity)
    {
        if (personal)
        {
            lock (_resultGate)
            {
                return _personalBackoffUntil.TryGetValue(userId, out var backoff) && backoff.Deferred
                    && backoff.ProducerIdentity == producerIdentity && _utcNow() < backoff.UntilUtc;
            }
        }

        lock (_trendingGate)
        {
            return (_trendingDeferred && _utcNow() < _trendingBackoffUntil)
                || (_trendingScoringBackoff.TryGetValue(userId, out var backoff) && backoff.Deferred && _utcNow() < backoff.UntilUtc);
        }
    }

    /// <summary>Defers locally unavailable work only for its stated delay; zero or negative delays never borrow provider-failure backoff.</summary>
    /// <param name="userId">The affected Jellyfin user.</param>
    /// <param name="retryAfter">The local capacity/cooldown deadline.</param>
    /// <param name="producerIdentity">Opaque identity of the credential source producing the backoff.</param>
    internal void DeferPersonal(Guid userId, TimeSpan retryAfter, string? producerIdentity = null)
    {
        if (retryAfter > TimeSpan.Zero)
        {
            StoreBackoff(userId, retryAfter, producerIdentity, retainedAllowed: true, deferred: true);
        }
    }

    /// <summary>
    ///     Applies a short backoff after a legitimately empty personal result, long enough to absorb duplicate tab
    ///     loads but short enough that a genuine first result is not hidden for long.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="producerIdentity">Opaque identity of the credential source producing the backoff.</param>
    public void MarkPersonalEmpty(Guid userId, string? producerIdentity = null)
    {
        InvalidatePersonal(userId);
        StoreBackoff(userId, EmptyBackoff, producerIdentity);
    }

    /// <summary>
    ///     Returns whether a personal fetch for this user is currently suppressed by an active backoff.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <returns><see langword="true"/> while the backoff is active; otherwise <see langword="false"/>.</returns>
    public bool IsPersonalBackoffActive(Guid userId)
    {
        while (_personalBackoffUntil.TryGetValue(userId, out var until))
        {
            if (_utcNow() < until.UntilUtc)
            {
                return true;
            }

            // Expired: drop it so the dictionary does not accumulate stale per-user entries.
            if (((ICollection<KeyValuePair<Guid, PersonalBackoff>>)_personalBackoffUntil).Remove(new(userId, until)))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    ///     Returns the global raw trending candidate pool when present and not past <paramref name="ttl"/>,
    ///     else null. Callers always score the pool for the requesting user; never serve it as a result.
    /// </summary>
    /// <param name="ttl">The maximum age a cached entry may have to be served.</param>
    /// <returns>The cached candidate pool, or null on miss or stale.</returns>
    public IReadOnlyList<ExternalDiscoveryCandidate>? GetTrendingPool(TimeSpan ttl)
    {
        lock (_trendingGate)
        {
            return !_trendingRefreshRequired ? GetLastGoodTrendingPool(ttl) : null;
        }
    }

    internal IReadOnlyList<ExternalDiscoveryCandidate>? GetLastGoodTrendingPool(TimeSpan ttl)
    {
        var entry = _trending;
        return entry is not null && !IsStale(entry, ttl) ? entry.Result : null;
    }

    internal bool IsTrendingBackoffActive()
    {
        lock (_trendingGate)
        {
            return _utcNow() < _trendingBackoffUntil;
        }
    }

    internal IReadOnlyList<ExternalDiscoveryCandidate>? GetTrendingFailureFallback(TimeSpan ttl)
    {
        lock (_trendingGate)
        {
            return _trendingRetainedAllowed && !_trendingDeferred && _utcNow() < _trendingBackoffUntil
                ? GetLastGoodTrendingPool(ttl)
                : null;
        }
    }

    internal void MarkTrendingFailed(TimeSpan? retryAfter, bool deferred = false)
    {
        lock (_trendingGate)
        {
            var defaultDelay = deferred ? TimeSpan.Zero : DefaultFailureBackoff;
            var delay = retryAfter is { } wait && wait > TimeSpan.Zero ? wait : defaultDelay;
            _trendingBackoffUntil = TrendingDeadline(delay);
            _trendingRetainedAllowed = true;
            _trendingDeferred = deferred;
        }
    }

    internal void MarkTrendingEmpty()
    {
        lock (_trendingGate)
        {
            _trendingBackoffUntil = TrendingDeadline(EmptyBackoff);
            _trendingRetainedAllowed = false;
            _trendingDeferred = false;
        }
    }

    internal bool TryMarkTrendingBackoff(long revision, TimeSpan? retryAfter, bool empty, Func<bool> isCurrentSource, bool deferred = false)
    {
        lock (_trendingGate)
        {
            if (_trendingRefreshRevision != revision || !isCurrentSource())
            {
                return false;
            }

            if (empty)
            {
                MarkTrendingEmpty();
            }
            else
            {
                MarkTrendingFailed(retryAfter, deferred);
            }

            return true;
        }
    }

    internal void RequestTrendingRefresh()
    {
        lock (_trendingGate)
        {
            _trendingRefreshRequired = true;
            _trendingRefreshRevision++;
        }
    }

    /// <summary>
    ///     Stores (or replaces) the global raw trending candidate pool with the current timestamp.
    /// </summary>
    /// <param name="pool">The unscored candidate pool to cache.</param>
    public void SetTrendingPool(IReadOnlyList<ExternalDiscoveryCandidate> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        lock (_trendingGate)
        {
            _trending = new CacheEntry<IReadOnlyList<ExternalDiscoveryCandidate>>(pool, _utcNow());
            _trendingRevision++;
            _trendingRefreshRevision++;
            _trendingRefreshRequired = false;
            _trendingBackoffUntil = default;
            _trendingRetainedAllowed = false;
            _trendingDeferred = false;
            _trendingScoringBackoff.Clear();
            lock (_resultGate)
            {
                var replaced = _trendingScored.Values.ToArray();
                _trendingScored.Clear();
                foreach (var entry in replaced)
                {
                    entry.PosterCancellation?.Cancel();
                }
            }
        }
    }

    /// <summary>
    ///     Returns a user's cached trending result when present and not past <paramref name="ttl"/>, else null.
    ///     Callers filter the served copy for consumed items; the stored entry stays unfiltered.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="ttl">The maximum age a cached entry may have to be served.</param>
    /// <returns>The cached result, or null on miss or stale.</returns>
    public DiscoveryResult? GetTrending(Guid userId, TimeSpan ttl)
        => GetPredictionLease(userId, personal: false, ttl)?.Result;

    internal PredictionLease? GetPredictionLease(Guid userId, bool personal, TimeSpan ttl)
    {
        if (personal)
        {
            return GetFreshLease(_personal, userId, ttl);
        }

        lock (_trendingGate)
        {
            if (!_trendingRefreshRequired && (_trending is null || !IsStale(_trending, ttl)))
            {
                return GetFreshLease(_trendingScored, userId, ttl);
            }
        }

        return null;
    }

    internal PredictionLease? GetRetainedPredictionLease(Guid userId, bool personal, string? producerIdentity = null)
    {
        if (personal)
        {
            lock (_resultGate)
            {
                if (_personalBackoffUntil.TryGetValue(userId, out var backoff) && backoff.RetainedAllowed
                    && backoff.ProducerIdentity == producerIdentity && _utcNow() < backoff.UntilUtc
                    && _personal.TryGetValue(userId, out var entry) && entry.ProducerIdentity == producerIdentity)
                {
                    return new PredictionLease(entry.PosterResult ?? entry.Result, entry.Id, entry.ProducerIdentity, entry.PosterPolicy, Retained: true);
                }

                return null;
            }
        }

        lock (_trendingGate)
        {
            lock (_resultGate)
            {
                var scoringRetained = _trendingScoringBackoff.TryGetValue(userId, out var backoff)
                    && backoff.Revision == _trendingRevision && _utcNow() < backoff.UntilUtc;
                if (((_trendingRetainedAllowed && _utcNow() < _trendingBackoffUntil) || scoringRetained) && _trending is not null
                    && _trendingScored.TryGetValue(userId, out var entry))
                {
                    return new PredictionLease(entry.PosterResult ?? entry.Result, entry.Id, entry.ProducerIdentity, entry.PosterPolicy, Retained: true, _trending.Result, _trendingRevision);
                }

                return null;
            }
        }
    }

    internal void RejectTrendingRefresh(long revision, Func<bool> isCurrentSource, TimeSpan? retryAfter = null)
    {
        lock (_trendingGate)
        {
            if (_trendingRefreshRevision == revision && isCurrentSource())
            {
                InvalidateTrendingPool();
                MarkTrendingEmpty();
                if (retryAfter is { } wait && wait > TimeSpan.Zero)
                {
                    _trendingBackoffUntil = TrendingDeadline(wait);
                }
            }
        }
    }

    internal DiscoveryResult? GetLastGoodTrending(Guid userId, TimeSpan ttl, IReadOnlyList<ExternalDiscoveryCandidate> pool)
        => GetLastGoodTrendingLease(userId, ttl, pool)?.Result;

    internal PredictionLease? GetLastGoodTrendingLease(Guid userId, TimeSpan ttl, IReadOnlyList<ExternalDiscoveryCandidate> pool)
    {
        lock (_trendingGate)
        {
            if (ReferenceEquals(_trending?.Result, pool) && GetLastGoodTrendingPool(ttl) is not null)
            {
                return GetFreshLease(_trendingScored, userId, ttl);
            }

            return null;
        }
    }

    /// <summary>
    ///     Stores (or replaces) a user's trending result with the current timestamp.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="result">The result to cache.</param>
    /// <param name="posterPolicy">The certificate-validation policy producing any images.</param>
    public void SetTrending(Guid userId, DiscoveryResult result, bool? posterPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        StoreResult(_trendingScored, userId, result, posterPolicy: posterPolicy);
    }

    internal bool TrySetTrending(Guid userId, DiscoveryResult result, IReadOnlyList<ExternalDiscoveryCandidate> pool, TimeSpan ttl, bool? posterPolicy = null, long? revision = null)
    {
        lock (_trendingGate)
        {
            if (!ReferenceEquals(_trending?.Result, pool) || GetLastGoodTrendingPool(ttl) is null || (revision.HasValue && revision != _trendingRevision))
            {
                return false;
            }

            StoreResult(_trendingScored, userId, result, posterPolicy: posterPolicy);
            _trendingScoringBackoff.Remove(userId);
            return true;
        }
    }

    internal long? BeginTrendingScoring(Guid userId, IReadOnlyList<ExternalDiscoveryCandidate> pool, TimeSpan ttl)
    {
        lock (_trendingGate)
        {
            // Active ownership is held by discovery's bounded single-flight map, not this advisory cache.
            if (!ReferenceEquals(_trending?.Result, pool) || GetLastGoodTrendingPool(ttl) is null)
            {
                return null;
            }

            foreach (var expired in _trendingScoringBackoff.Where(pair => pair.Value.UntilUtc <= _utcNow()).ToArray())
            {
                _trendingScoringBackoff.Remove(expired.Key);
            }

            if (_trendingScoringBackoff.TryGetValue(userId, out var existing) && existing.Revision == _trendingRevision)
            {
                return null;
            }

            return _trendingRevision;
        }
    }

    internal bool TryMarkTrendingScoringBackoff(Guid userId, IReadOnlyList<ExternalDiscoveryCandidate> pool, long revision, TimeSpan? retryAfter, Func<bool> isCurrentSource, bool deferred = false)
    {
        lock (_trendingGate)
        {
            if (_trendingRevision != revision || !ReferenceEquals(_trending?.Result, pool) || !isCurrentSource())
            {
                return false;
            }

            if (!_trendingScoringBackoff.ContainsKey(userId) && _trendingScoringBackoff.Count >= MaximumUserEntries)
            {
                return false;
            }

            var defaultDelay = deferred ? TimeSpan.Zero : DefaultFailureBackoff;
            var delay = retryAfter is { } wait && wait > TimeSpan.Zero ? wait : defaultDelay;
            _trendingScoringBackoff[userId] = new(TrendingDeadline(delay), revision, Deferred: deferred);
            return true;
        }
    }

    internal bool IsCurrentTrendingPool(IReadOnlyList<ExternalDiscoveryCandidate> pool, long revision, TimeSpan ttl)
    {
        lock (_trendingGate)
        {
            return _trendingRevision == revision && ReferenceEquals(_trending?.Result, pool) && GetLastGoodTrendingPool(ttl) is not null;
        }
    }

    private DateTime TrendingDeadline(TimeSpan delay)
    {
        var now = _utcNow();
        return delay >= DateTime.MaxValue - now ? DateTime.MaxValue : now + delay;
    }

    internal long CaptureTrendingRevision()
    {
        lock (_trendingGate)
        {
            return _trendingRefreshRevision;
        }
    }

    internal bool TrySetTrendingPool(IReadOnlyList<ExternalDiscoveryCandidate> pool, long revision)
    {
        lock (_trendingGate)
        {
            if (_trendingRefreshRevision != revision)
            {
                return false;
            }

            SetTrendingPool(pool);
            return true;
        }
    }

    /// <summary>
    ///     Drops a user's cached personal entry and clears any backoff, so the next request fetches fresh. This
    ///     method does not guard against a concurrent in-flight fetch; the caller must cancel any such fetch first
    ///     (see <c>TraktDiscoveryService.InvalidatePersonal</c>), or a surviving fetch could repopulate the entry.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    public void InvalidatePersonal(Guid userId)
    {
        lock (_resultGate)
        {
            if (_personal.TryRemove(userId, out var entry))
            {
                entry.PosterCancellation?.Cancel();
            }

            // Invalidation participates in the same capacity/eviction transaction.
            _personalBackoffUntil.TryRemove(userId, out _);
        }
    }

    /// <summary>
    ///     Drops the cached global trending pool along with every per-user trending result derived from it.
    /// </summary>
    public void InvalidateTrendingPool()
    {
        lock (_trendingGate)
        {
            _trending = null;
            _trendingRevision++;
            _trendingRefreshRevision++;
            _trendingScoringBackoff.Clear();
            lock (_resultGate)
            {
                var invalidated = _trendingScored.Values.ToArray();
                // Cancellation may run waiting continuations inline; revoke their cache entries first.
                _trendingScored.Clear();
                foreach (var entry in invalidated)
                {
                    entry.PosterCancellation?.Cancel();
                }
            }

            _trendingRefreshRequired = false;
            _trendingBackoffUntil = default;
            _trendingRetainedAllowed = false;
            _trendingDeferred = false;
        }
    }

    internal Guid? ReservePersonal(Guid userId)
    {
        lock (_resultGate)
        {
            foreach (var expired in _personalBackoffUntil.Where(pair => pair.Value.UntilUtc <= _utcNow()).ToArray())
            {
                ((ICollection<KeyValuePair<Guid, PersonalBackoff>>)_personalBackoffUntil).Remove(expired);
            }

            if (_personalReservations.Count + _personalBackoffUntil.Count >= MaximumUserEntries)
            {
                _capacityDeferrals++;
                return null;
            }

            var reservation = Guid.NewGuid();
            _personalReservations.Add(reservation, userId);
            return reservation;
        }
    }

    internal void ReleasePersonal(Guid reservation)
    {
        lock (_resultGate)
        {
            _personalReservations.Remove(reservation);
        }
    }

    internal CacheStatistics CaptureStatistics()
    {
        lock (_resultGate)
        {
            return new(_personal.Count, _trendingScored.Count, _personalBackoffUntil.Count, _personalReservations.Count, MaximumUserEntries, _capacityDeferrals);
        }
    }

    private PredictionLease StoreResult(ConcurrentDictionary<Guid, CacheEntry<DiscoveryResult>> cache, Guid userId, DiscoveryResult result, string? producerIdentity = null, bool? posterPolicy = null)
    {
        lock (_resultGate)
        {
            while (!cache.ContainsKey(userId) && cache.Count >= MaximumUserEntries)
            {
                if (cache.TryRemove(cache.MinBy(pair => pair.Value.StoredAtUtc).Key, out var evicted))
                {
                    evicted.PosterCancellation?.Cancel();
                }
            }

            if (cache.TryRemove(userId, out var replaced))
            {
                replaced.PosterCancellation?.Cancel();
            }

            var entry = new CacheEntry<DiscoveryResult>(result, _utcNow()) { ProducerIdentity = producerIdentity, PosterPolicy = posterPolicy };
            cache[userId] = entry;
            return new PredictionLease(result, entry.Id, entry.ProducerIdentity, entry.PosterPolicy);
        }
    }

    internal void InvalidateMismatchedPersonalSource(Guid userId, string producerIdentity)
    {
        lock (_resultGate)
        {
            if (_personal.TryGetValue(userId, out var entry) && entry.ProducerIdentity != producerIdentity)
            {
                _personal.TryRemove(userId, out _);
                entry.PosterCancellation?.Cancel();
            }

            if (_personalBackoffUntil.TryGetValue(userId, out var backoff) && backoff.ProducerIdentity != producerIdentity)
            {
                _personalBackoffUntil.TryRemove(userId, out _);
            }
        }
    }

    private void StoreBackoff(Guid userId, TimeSpan delay, string? producerIdentity = null, bool retainedAllowed = false, bool deferred = false)
    {
        lock (_resultGate)
        {
            if (!_personalBackoffUntil.ContainsKey(userId) && _personalBackoffUntil.Count >= MaximumUserEntries)
            {
                _capacityDeferrals++;
                return; // Keep admitted users' cooldowns; new fetches will defer at ReservePersonal.
            }

            var now = _utcNow();
            _personalBackoffUntil[userId] = new PersonalBackoff(delay >= DateTime.MaxValue - now ? DateTime.MaxValue : now + delay, producerIdentity, retainedAllowed, deferred);
        }
    }

    private bool IsStale<T>(CacheEntry<T> entry, TimeSpan ttl) => _utcNow() - entry.StoredAtUtc > ttl;

    private PredictionLease? GetFreshLease(ConcurrentDictionary<Guid, CacheEntry<DiscoveryResult>> cache, Guid userId, TimeSpan ttl)
    {
        lock (_resultGate)
        {
            return cache.TryGetValue(userId, out var entry) && !IsStale(entry, ttl)
                ? new PredictionLease(entry.PosterResult ?? entry.Result, entry.Id, entry.ProducerIdentity, entry.PosterPolicy)
                : null;
        }
    }

    internal bool IsCurrentPrediction(Guid userId, bool personal, DiscoveryResult expected, TimeSpan ttl)
        => IsMatchingPrediction(userId, personal, ttl, entry => ReferenceEquals(entry.Result, expected) || ReferenceEquals(entry.PosterResult, expected));

    internal bool IsCurrentPrediction(Guid userId, bool personal, PredictionLease expected, TimeSpan ttl)
    {
        if (!expected.Retained)
        {
            return IsMatchingPrediction(userId, personal, ttl, entry => entry.Id == expected.EntryId);
        }

        if (personal)
        {
            lock (_resultGate)
            {
                return _personal.TryGetValue(userId, out var entry) && entry.Id == expected.EntryId
                    && entry.ProducerIdentity == expected.ProducerIdentity;
            }
        }

        lock (_trendingGate)
        {
            lock (_resultGate)
            {
                return _trendingRevision == expected.PoolRevision && ReferenceEquals(_trending?.Result, expected.Pool)
                    && _trendingScored.TryGetValue(userId, out var entry) && entry.Id == expected.EntryId;
            }
        }
    }

    private bool IsMatchingPrediction(Guid userId, bool personal, TimeSpan ttl, Func<CacheEntry<DiscoveryResult>, bool> matches)
    {
        if (personal)
        {
            return MatchesFreshEntry(_personal, userId, ttl, matches);
        }

        lock (_trendingGate)
        {
            return (_trending is null || !IsStale(_trending, ttl)) && MatchesFreshEntry(_trendingScored, userId, ttl, matches);
        }
    }

    private bool MatchesFreshEntry(ConcurrentDictionary<Guid, CacheEntry<DiscoveryResult>> cache, Guid userId, TimeSpan ttl, Func<CacheEntry<DiscoveryResult>, bool> matches)
    {
        lock (_resultGate)
        {
            return cache.TryGetValue(userId, out var entry) && !IsStale(entry, ttl) && matches(entry);
        }
    }

    internal void InvalidatePrediction(Guid userId, bool personal, DiscoveryResult expected)
        => InvalidateMatchingPrediction(userId, personal, entry => ReferenceEquals(entry.Result, expected) || ReferenceEquals(entry.PosterResult, expected));

    internal void InvalidatePrediction(Guid userId, bool personal, PredictionLease expected)
        => InvalidateMatchingPrediction(userId, personal, entry => entry.Id == expected.EntryId);

    private void InvalidateMatchingPrediction(Guid userId, bool personal, Func<CacheEntry<DiscoveryResult>, bool> matches)
    {
        lock (_resultGate)
        {
            var cache = personal ? _personal : _trendingScored;
            if (cache.TryGetValue(userId, out var entry) && matches(entry))
            {
                cache.TryRemove(userId, out _);
                entry.PosterCancellation?.Cancel();
            }
        }
    }

    internal Task<DiscoveryResult> HydratePostersAsync(Guid userId, bool personal, DiscoveryResult expected, Func<DiscoveryResult, CancellationToken, Task<DiscoveryResult>> hydrate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PredictionLease? lease;
        lock (_resultGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cache = personal ? _personal : _trendingScored;
            lease = cache.TryGetValue(userId, out var entry) && (ReferenceEquals(entry.Result, expected) || ReferenceEquals(entry.PosterResult, expected))
                ? new PredictionLease(expected, entry.Id, entry.ProducerIdentity, entry.PosterPolicy)
                : null;
        }

        return lease is null ? Task.FromResult(expected.Clone()) : HydratePostersAsync(userId, personal, lease, hydrate, cancellationToken);
    }

    internal async Task<DiscoveryResult> HydratePostersAsync(Guid userId, bool personal, PredictionLease expected, Func<DiscoveryResult, CancellationToken, Task<DiscoveryResult>> hydrate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cache = personal ? _personal : _trendingScored;
        Task<DiscoveryResult> flight;
        lock (_resultGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!cache.TryGetValue(userId, out var entry) || entry.Id != expected.EntryId)
            {
                return expected.Result.Clone();
            }

            if (entry.PosterPolicy != expected.PosterPolicy)
            {
                return WithoutPosters(expected.Result);
            }

            if (entry.PosterFlight is { IsCompleted: false } active)
            {
                flight = active;
            }
            else if (entry.PosterRetryAtUtc > _utcNow())
            {
                return (entry.PosterResult ?? entry.Result).Clone();
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                entry.PosterCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(SeerrDiscoveryService.MetadataEnrichmentTimeoutMs));
                var snapshot = (entry.PosterResult ?? entry.Result).Clone();
                flight = HydrateEntryAsync(cache, userId, entry, snapshot, entry.PosterPolicy, hydrate, entry.PosterCancellation);
                entry.PosterFlight = flight;
            }
        }

        return (await flight.WaitAsync(cancellationToken).ConfigureAwait(false)).Clone();
    }

    private async Task<DiscoveryResult> HydrateEntryAsync(ConcurrentDictionary<Guid, CacheEntry<DiscoveryResult>> cache, Guid userId, CacheEntry<DiscoveryResult> entry, DiscoveryResult original, bool? posterPolicy, Func<DiscoveryResult, CancellationToken, Task<DiscoveryResult>> hydrate, CancellationTokenSource timeout)
    {
        await Task.Yield();
        if (posterPolicy.HasValue && original.ActualPosterSkipCertificateValidation != posterPolicy)
        {
            original = WithoutPosters(original);
        }

        DiscoveryResult? hydrated = null;
        try
        {
            hydrated = await hydrate(original.Clone(), timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            // Keep the prediction and retry only after the short image-recovery cooldown.
        }

        lock (_resultGate)
        {
            var ownsFlight = ReferenceEquals(entry.PosterCancellation, timeout);
            if (ownsFlight)
            {
                entry.PosterCancellation = null;
            }

            timeout.Dispose();
            if (!ownsFlight || !cache.TryGetValue(userId, out var current) || !ReferenceEquals(current, entry))
            {
                return WithoutPosters(original);
            }

            if (hydrated?.UserId == userId && (!posterPolicy.HasValue || hydrated.ActualPosterSkipCertificateValidation == posterPolicy))
            {
                var originalHasImages = original.Recommendations.Any(item => !string.IsNullOrEmpty(item.PosterPath));
                var originalPolicy = original.ActualPosterSkipCertificateValidation;
                var images = hydrated.Recommendations.Where(item => !string.IsNullOrEmpty(item.PosterPath))
                    .GroupBy(item => (item.TmdbId, item.MediaType)).ToDictionary(group => group.Key, group => group.First().PosterPath);
                var missingImages = original.Recommendations.Where(item => string.IsNullOrEmpty(item.PosterPath))
                    .Select(item => (Item: item, Poster: images.GetValueOrDefault((item.TmdbId, item.MediaType))))
                    .Where(pair => pair.Poster is not null);
                foreach (var (item, poster) in missingImages)
                {
                    item.PosterPath = poster;
                }

                original.ActualPosterSkipCertificateValidation = originalHasImages && originalPolicy != hydrated.ActualPosterSkipCertificateValidation
                    ? null
                    : hydrated.ActualPosterSkipCertificateValidation;
            }

            entry.PosterResult = original;
            entry.PosterFlight = null;
            entry.PosterRetryAtUtc = _utcNow().AddSeconds(30);
            return original;
        }
    }

    internal PredictionLease? BindPosterPolicy(Guid userId, bool personal, PredictionLease expected, bool posterPolicy)
    {
        lock (_resultGate)
        {
            var cache = personal ? _personal : _trendingScored;
            if (!cache.TryGetValue(userId, out var entry) || entry.Id != expected.EntryId)
            {
                return null;
            }

            var images = entry.PosterResult ?? entry.Result;
            if (entry.PosterPolicy != posterPolicy || (images.ActualPosterSkipCertificateValidation != posterPolicy && images.Recommendations.Any(item => !string.IsNullOrEmpty(item.PosterPath))))
            {
                var cancellation = entry.PosterCancellation;
                entry.PosterCancellation = null;
                entry.PosterFlight = null;
                entry.PosterRetryAtUtc = default;
                entry.PosterPolicy = posterPolicy;
                entry.PosterResult = WithoutPosters(images);
                // Revoke image ownership before cancellation can complete the old worker inline.
                cancellation?.Cancel();
            }

            return expected with { Result = entry.PosterResult ?? entry.Result, PosterPolicy = entry.PosterPolicy };
        }
    }

    private static DiscoveryResult WithoutPosters(DiscoveryResult result)
    {
        var detached = result.Clone();
        foreach (var item in detached.Recommendations)
        {
            item.PosterPath = null;
        }

        detached.ActualPosterSkipCertificateValidation = null;
        return detached;
    }

    internal sealed record CacheStatistics(int PersonalEntries, int TrendingEntries, int BackoffEntries, int ActivePersonalReservations, int UserEntryCapacity, long CapacityDeferrals);

    internal sealed record PredictionLease(DiscoveryResult Result, Guid EntryId, string? ProducerIdentity = null, bool? PosterPolicy = null, bool Retained = false, IReadOnlyList<ExternalDiscoveryCandidate>? Pool = null, long PoolRevision = 0);

    private sealed record PersonalBackoff(DateTime UntilUtc, string? ProducerIdentity, bool RetainedAllowed, bool Deferred);

    private sealed record TrendingScoringBackoff(DateTime UntilUtc, long Revision, bool Deferred);

    private sealed record CacheEntry<T>(T Result, DateTime StoredAtUtc)
    {
        private DiscoveryResult? _posterResult;

        internal Guid Id { get; } = Guid.NewGuid();

        internal string? ProducerIdentity { get; init; }

        internal bool? PosterPolicy { get; set; }

        internal DiscoveryResult? PosterResult
        {
            get => Volatile.Read(ref _posterResult);
            set => Volatile.Write(ref _posterResult, value);
        }

        internal Task<DiscoveryResult>? PosterFlight { get; set; }

        internal CancellationTokenSource? PosterCancellation { get; set; }

        internal DateTime PosterRetryAtUtc { get; set; }
    }
}
