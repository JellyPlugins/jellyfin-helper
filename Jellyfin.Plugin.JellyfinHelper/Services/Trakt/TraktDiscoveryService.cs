using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Trakt;

/// <summary>
///     Default <see cref="ITraktDiscoveryService"/>: fetches Trakt personal recommendations (OAuth) and global
///     trending (client id), maps them to TMDb candidates, and scores them through the shared discovery seam.
/// </summary>
public sealed class TraktDiscoveryService : ITraktDiscoveryService
{
    private const string LogSource = "Trakt";
    private const string MediaTypeMovie = "movie";
    private const string MediaTypeTv = "tv";

    // Items fetched per Trakt list. A fixed value, not configurable: the ceiling is never reached in practice
    // and there is no UI to set it, so a serialized config field would be dead weight.
    private const int TraktLimit = 20;
    private static readonly byte[] SourceIdentityKey = RandomNumberGenerator.GetBytes(32);

    // Caches are warmed by the scheduled task; request-time serves a fresh entry or does a lazy live fetch.
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(12);

    // Overall ceiling on one shared fetch (personal or trending). A hung Trakt socket must not pin the
    // in-flight slot forever and starve every subsequent request for that user.
    private static readonly TimeSpan PersonalFetchTimeout = TimeSpan.FromSeconds(120);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ITraktPersonalSourceService _personalSources;
    private readonly ISeerrDiscoveryService _discoveryService;
    private readonly TraktCacheService _cache;
    private readonly IPluginLogService _pluginLog;
    private readonly IUserManager _userManager;
    private readonly ILogger<TraktDiscoveryService> _logger;

    // Per-user single-flight for personal fetches: concurrent requests for the same user (for example the same
    // account open on two devices) share one live fetch instead of each firing their own. The slot is published
    // and cleared under _personalFlightLock, and cleared only by a continuation on the shared task (not an
    // awaiting caller's finally), so a waiter cancelling cannot strand or re-spawn the shared fetch. A fetch
    // checks slot membership and writes to the cache/backoff under the same lock, so an invalidation (switch-off
    // or unlink on a concurrent call) that removed the slot bars the stale write with no check-then-act gap.
    // Trending is pool-backed on the fetch, but its per-user scoring is just as expensive and gets its own
    // single-flight.
    private readonly ConcurrentDictionary<Guid, PersonalFlight> _inflightPersonal = new();
    private readonly ConcurrentDictionary<(Guid User, object Pool), Task<DiscoveryResult?>> _inflightTrending = new(new TrendingFlightComparer());
    private readonly Lock _personalFlightLock = new();
    private readonly Lock _trendingFlightLock = new();

    // Users currently in an empty "Trakt for you" outcome. The transition into empty logs once at Info; staying
    // empty logs at Debug so opening the tab repeatedly does not spam the admin log for the whole empty cohort.
    // A user is removed when they next produce a non-empty result, so a later recurrence is reported again.
    private readonly ConcurrentDictionary<Guid, byte> _loggedEmptyUsers = new();
    private Task<IReadOnlyList<ExternalDiscoveryCandidate>>? _inflightTrendingPool;

    /// <summary>
    ///     Initializes a new instance of the <see cref="TraktDiscoveryService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory (uses the hardened "Trakt" client).</param>
    /// <param name="personalSources">The per-user personal-source lifecycle (official Trakt plugin token, read-only).</param>
    /// <param name="discoveryService">The discovery service exposing the external-candidate scoring seam.</param>
    /// <param name="cache">The Trakt result cache.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="userManager">The Jellyfin user manager, used only to resolve a username for diagnostic logs.</param>
    /// <param name="logger">The logger.</param>
    public TraktDiscoveryService(
        IHttpClientFactory httpClientFactory,
        ITraktPersonalSourceService personalSources,
        ISeerrDiscoveryService discoveryService,
        TraktCacheService cache,
        IPluginLogService pluginLog,
        IUserManager userManager,
        ILogger<TraktDiscoveryService> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _personalSources = personalSources ?? throw new ArgumentNullException(nameof(personalSources));
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    ///     Gets or sets the clock used to resolve an HTTP-date Retry-After header. Tests substitute a fixed clock;
    ///     production uses the system UTC clock. Kept off the constructor so dependency injection stays at seven arguments.
    /// </summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Gets or sets the caller-wait clock without changing the shared producer's deadline.</summary>
    internal TimeProvider RequestTimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Gets optional shared provider metadata persistence configured by the registration factory.</summary>
    internal Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.TitleMetadataCache? MetadataCache { get; init; }

    // The official plugin exposes no stable account id. Renewal therefore revokes the old lease too;
    // hashing with a process-local key keeps cache producer identities opaque without retaining credentials.
    internal static string CurrentSourceBinding(TraktPersonalSource source)
        => Convert.ToHexString(HMACSHA256.HashData(SourceIdentityKey, Encoding.UTF8.GetBytes(source.ClientId + "\0" + source.AccessToken)));

    /// <inheritdoc />
    public Task<DiscoveryResult?> GetPersonalAsync(Guid userId, CancellationToken cancellationToken)
        => GetPersonalCoreAsync(userId, limitCallerWait: true, cancellationToken);

    private async Task<DiscoveryResult?> GetPersonalCoreAsync(Guid userId, bool limitCallerWait, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = GetConfig();
        if (config is null || !config.TraktSourcingEnabled)
        {
            // Master switch off: source nothing from either own creds or the official plugin, and drop any warm
            // pool so flipping the switch takes effect immediately rather than on the 12h TTL. Route through the
            // service-level invalidation so a concurrent in-flight fetch is cancelled too, not just the cache
            // dropped, or that fetch could write a stale result after this returns.
            InvalidatePersonal(userId);
            return null;
        }

        // One authoritative read per boundary avoids duplicate foreign-config I/O.
        // The transition gate independently revalidates before revoking any owner.
        var expectedSource = await _personalSources.ResolveAsync(userId, config, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedSource is null)
        {
            InvalidateConfirmedUnlink(userId, config, cancellationToken);
            LogPersonalOutcome(userId, Stopwatch.GetTimestamp(), fetched: 0, final: 0, "source unresolvable at fetch time");
            return null;
        }

        var binding = CurrentSourceBinding(expectedSource);
        if (!TryBindPersonalSource(userId, config, expectedSource, cancellationToken))
        {
            return null;
        }

        var cached = _cache.GetPredictionLease(userId, personal: true, CacheTtl);
        if (cached is not null)
        {
            if (cached.ProducerIdentity != binding)
            {
                return null;
            }

            return await ServeCachedPostersAsync(userId, cached, config, expectedSource, personal: true, cancellationToken).ConfigureAwait(false);
        }

        // Negative-cache gate: a recent failure or empty result backs off further live fetches, so a rate-limited
        // or down Trakt is not re-hit on every tab load and duplicate loads coalesce onto the first outcome.
        if (_cache.IsPersonalBackoffActive(userId))
        {
            // Log the gated skip so an admin seeing an empty tab can tell a backoff from a genuine empty result;
            // Debug because it is per tab load and expected during the backoff window.
            _pluginLog.LogDebug(LogSource, $"Personal fetch suppressed by active backoff for {DescribeUser(userId)}.", _logger);
            return await ServeRetainedAsync(userId, config, expectedSource, personal: true, cancellationToken).ConfigureAwait(false);
        }

        // Single-flight the live fetch per user so two concurrent requests (e.g. two devices) share one fetch.
        // The shared work runs on an independent, time-boxed token so one caller cancelling cannot abort the
        // others; each caller still observes its own cancellation on the WaitAsync below.
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryGetOrStartPersonalFlight(userId, config, expectedSource, binding, cancellationToken, out var fetch))
        {
            return null;
        }

        PersonalScoredResult? result;
        try
        {
            result = await WaitForPersonalFlightAsync(fetch, config, limitCallerWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) when (limitCallerWait)
        {
            return await HandlePersonalCallerTimeoutAsync(userId, config, expectedSource, cancellationToken).ConfigureAwait(false);
        }

        if (result is not null && result.Lease.ProducerIdentity != binding)
        {
            return null;
        }

        if (result is null)
        {
            return await ServeRetainedAsync(userId, config, expectedSource, personal: true, cancellationToken).ConfigureAwait(false);
        }

        if (!await IsCurrentSourceAsync(userId, config, expectedSource, personal: true, cancellationToken, finalPersonalCheck: true).ConfigureAwait(false))
        {
            _cache.InvalidatePrediction(userId, personal: true, result.Lease);
            InvalidateRejectedSource(userId, personal: true, result.Lease, config, cancellationToken);
            return null;
        }

        var response = BindResponsePosterPolicy(userId, personal: true, result.Lease, result.Response);
        if (!_cache.IsCurrentPrediction(userId, personal: true, result.Lease, CacheTtl))
        {
            _cache.InvalidatePrediction(userId, personal: true, result.Lease);
            return null;
        }

        return response;
    }

    private Task<PersonalScoredResult?> WaitForPersonalFlightAsync(Task<PersonalScoredResult?> fetch, PluginConfiguration config, bool limitCallerWait, CancellationToken cancellationToken)
    {
        // A tab request must not wait for the entire shared production budget.
        // Timing out this waiter leaves the producer and its reservation untouched.
        var callerWait = TimeSpan.FromSeconds(Math.Min(config.TraktTimeoutSeconds, 30));
        return limitCallerWait
            ? fetch.WaitAsync(callerWait, RequestTimeProvider, cancellationToken)
            : fetch.WaitAsync(cancellationToken);
    }

    private async Task<DiscoveryResult?> HandlePersonalCallerTimeoutAsync(Guid userId, PluginConfiguration config, TraktPersonalSource expectedSource, CancellationToken cancellationToken)
    {
        if (!await IsCurrentSourceAsync(userId, config, expectedSource, personal: true, cancellationToken, finalPersonalCheck: true).ConfigureAwait(false))
        {
            return null;
        }

        var retained = await ServeRetainedAsync(userId, config, expectedSource, personal: true, cancellationToken).ConfigureAwait(false);
        if (retained is not null)
        {
            return retained;
        }

        return await IsCurrentSourceAsync(userId, config, expectedSource, personal: true, cancellationToken, finalPersonalCheck: true).ConfigureAwait(false)
            ? new DiscoveryResult { UserId = userId, GeneratedAt = DateTime.UnixEpoch, RefreshDeferred = true }
            : null;
    }

    private void InvalidateConfirmedUnlink(Guid userId, PluginConfiguration config, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_personalSources.IsConfirmedUnlinked(userId, config))
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvalidatePersonal(userId);
        }
    }

    private bool TryBindPersonalSource(Guid userId, PluginConfiguration config, TraktPersonalSource expectedSource, CancellationToken cancellationToken)
    {
        lock (_personalFlightLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = _personalSources.IsCurrentSource(userId, config, expectedSource);
            cancellationToken.ThrowIfCancellationRequested();
            if (!current)
            {
                return false;
            }

            var binding = CurrentSourceBinding(expectedSource);
            if (_inflightPersonal.TryGetValue(userId, out var previous) && previous.SourceIdentity != binding)
            {
                RevokePersonalFlight(userId, previous);
            }

            _cache.InvalidateMismatchedPersonalSource(userId, binding);
            return true;
        }
    }

    private bool TryGetOrStartPersonalFlight(Guid userId, PluginConfiguration config, TraktPersonalSource expectedSource, string binding, CancellationToken cancellationToken, [NotNullWhen(true)] out Task<PersonalScoredResult?>? fetch)
    {
        fetch = null;
        lock (_personalFlightLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = _personalSources.IsCurrentSource(userId, config, expectedSource);
            cancellationToken.ThrowIfCancellationRequested();
            if (!current)
            {
                return false;
            }

            if (_inflightPersonal.TryGetValue(userId, out var currentFlight) && !currentFlight.Task.IsCompleted && currentFlight.SourceIdentity != binding)
            {
                return false;
            }

            // Reuse only an in-flight (not completed) task; start one otherwise. GetOrAdd could run the factory
            // more than once under contention, double-fetching the same user; the lock plus this check makes the
            // start exactly-once per burst.
            if (!_inflightPersonal.TryGetValue(userId, out var existing) || existing.Task.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_cache.ReservePersonal(userId) is not { } reservation)
                {
                    _pluginLog.LogDebug(LogSource, "Personal discovery deferred: bounded active-fetch/backoff capacity is full.", _logger);
                    return false;
                }

                // The flight's own cancellation source represents its validity: an invalidation cancels it so the
                // surviving fetch skips its cache/backoff write. The completion continuation (wired below under
                // this same lock) owns and disposes the source once the shared task settles.
                var flightCts = new CancellationTokenSource();
                fetch = FetchAndScorePersonalAsync(userId, config, expectedSource, flightCts);

                // Publish the slot and wire the cleanup continuation while still holding the lock. The continuation
                // also takes this lock, so even a synchronously-completing fetch cannot run its slot-cleanup until
                // this block releases the lock, by which point the slot is published.
                _inflightPersonal[userId] = new PersonalFlight(flightCts, fetch, binding);
                WirePersonalFlightCleanup(userId, fetch, flightCts, reservation);
            }
            else
            {
                fetch = existing.Task;
            }
        }

        return true;
    }

    private void RevokePersonalFlight(Guid userId, PersonalFlight previous)
    {
        _inflightPersonal.TryRemove(userId, out _);
        previous.Cts.Cancel();
    }

    // Clears the flight's slot and disposes its cancellation source once the shared task settles, mirroring the
    // Seerr exclusion-build single-flight. The cleanup is a continuation (not an awaiting caller's finally) so a
    // waiter that cancels never strands the fetch or lets a later caller spawn a second live fetch. Everything
    // touching flightCts (this dispose and InvalidatePersonal's cancel) runs under _personalFlightLock, so a
    // cancel never hits a disposed source; the ReferenceEquals guard leaves a replacement slot untouched.
    private void WirePersonalFlightCleanup(Guid userId, Task<PersonalScoredResult?> fetch, CancellationTokenSource flightCts, Guid reservation)
    {
        _ = fetch.ContinueWith(
            _ =>
            {
                lock (_personalFlightLock)
                {
                    if (_inflightPersonal.TryGetValue(userId, out var current) && ReferenceEquals(current.Cts, flightCts))
                    {
                        _inflightPersonal.TryRemove(userId, out PersonalFlight? _);
                    }

                    flightCts.Dispose();
                    _cache.ReleasePersonal(reservation);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    // Cache/backoff writes from a fetch go through these so a flight invalidated (switch-off or unlink on a
    // concurrent call) never persists a stale result or a backoff against a user who may since have re-linked.
    // The cancellation check and the write run under _personalFlightLock, the same lock InvalidatePersonal takes
    // to cancel the flight, so a cancel cannot land between the check and the write. The lock is reentrant, so a
    // synchronously-completing fetch that writes while GetPersonalAsync still holds the lock is fine. Logging is
    // intentionally not guarded: an outcome line is always recorded.
    private TraktCacheService.PredictionLease? CachePersonalIfValid(Guid userId, CancellationTokenSource flightCts, DiscoveryResult result, string sourceIdentity, bool posterPolicy)
    {
        lock (_personalFlightLock)
        {
            if (!flightCts.IsCancellationRequested)
            {
                return _cache.SetPersonalWithLease(userId, result, sourceIdentity, posterPolicy);
            }

            return null;
        }
    }

    private void MarkPersonalFailedIfValid(Guid userId, CancellationTokenSource flightCts, TimeSpan? retryAfter, string sourceIdentity)
    {
        lock (_personalFlightLock)
        {
            if (!flightCts.IsCancellationRequested)
            {
                _cache.MarkPersonalFailed(userId, retryAfter, sourceIdentity);
            }
        }
    }

    private void DeferPersonalIfValid(Guid userId, CancellationTokenSource flightCts, TimeSpan retryAfter, string sourceIdentity)
    {
        lock (_personalFlightLock)
        {
            if (!flightCts.IsCancellationRequested)
            {
                _cache.DeferPersonal(userId, retryAfter, sourceIdentity);
            }
        }
    }

    private void MarkPersonalEmptyIfValid(Guid userId, CancellationTokenSource flightCts, string sourceIdentity)
    {
        lock (_personalFlightLock)
        {
            if (!flightCts.IsCancellationRequested)
            {
                _cache.MarkPersonalEmpty(userId, sourceIdentity);
            }
        }
    }

    // The live personal fetch and scoring, shared across concurrent callers for one user. Runs on a token that
    // links the flight's validity source with an overall timeout, so no single caller's cancellation aborts the
    // shared work, a hung Trakt socket cannot pin the slot past the timeout, and an invalidation cancels every
    // pending write. A non-fatal fault or the timeout degrades to null for every waiter (never a 500) and marks a
    // short failure backoff (unless the flight was cancelled, so a re-linked user is not suppressed).
    // Explicit local deferrals are not failures and retain only their own retry deadline.
    private async Task<PersonalScoredResult?> FetchAndScorePersonalAsync(Guid userId, PluginConfiguration config, TraktPersonalSource expectedSource, CancellationTokenSource flightCts)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(flightCts.Token);
        linked.CancelAfter(PersonalFetchTimeout);
        try
        {
            return await FetchAndScorePersonalCoreAsync(userId, config, expectedSource, flightCts, linked.Token).ConfigureAwait(false);
        }
        catch (ProviderDeferredException exception)
        {
            DeferPersonalIfValid(userId, flightCts, exception.RetryAfter, CurrentSourceBinding(expectedSource));
            _pluginLog.LogDebug(LogSource, $"Personal discovery deferred for {DescribeUser(userId)}; local retry in {Math.Max(0, exception.RetryAfter.TotalSeconds):0.###}s.", _logger);
            return null;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // Covers the overall-timeout cancellation and any non-fatal fault from resolve/fetch/scoring. Waiters
            // get null, not an exception; a short backoff absorbs the retry storm the failure would otherwise draw.
            // The guarded write skips the backoff if the flight was invalidated, so a re-linked user is not suppressed.
            MarkPersonalFailedIfValid(userId, flightCts, null, CurrentSourceBinding(expectedSource));
            _pluginLog.LogWarning(LogSource, $"Personal fetch failed for {DescribeUser(userId)}.", ex, _logger);
            return null;
        }
    }

    private async Task<PersonalScoredResult?> FetchAndScorePersonalCoreAsync(Guid userId, PluginConfiguration config, TraktPersonalSource expectedSource, CancellationTokenSource flightCts, CancellationToken cancellationToken)
    {
        // Resolve this user's personal source from the official Trakt plugin's token (strictly read-only;
        // the sole Trakt source). Resolution is per user, not cached globally.
        var startedAt = Stopwatch.GetTimestamp();
        var source = await _personalSources.ResolveAsync(userId, config, cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            LogPersonalOutcome(userId, startedAt, fetched: 0, final: 0, "source unresolvable at fetch time");
            return null;
        }

        if (source != expectedSource)
        {
            return null;
        }

        var sourceIdentity = CurrentSourceBinding(source);
        var candidates = new List<ExternalDiscoveryCandidate>();
        var movieFetch = await FetchPersonalAsync("/recommendations/movies", MediaTypeMovie, source, TraktLimit, rankOffset: 0, userId, cancellationToken).ConfigureAwait(false);
        candidates.AddRange(movieFetch.Items);

        // A revoked/stale official token fails the movies call and would fail the shows call identically (same
        // dead token, same app). Stop here instead of firing a second doomed request; only the official plugin
        // can re-link this user. A failure backoff is set below so the next request waits rather than re-hitting
        // the dead token on every tab load.
        if (!movieFetch.Succeeded)
        {
            var reason = PersonalFailureReason(movieFetch);
            // A failed fetch backs off further live attempts (Retry-After when given, else the default) so a
            // dead token or a rate limit is not re-hit on every tab load.
            MarkPersonalHttpOutcome(userId, flightCts, movieFetch, sourceIdentity);
            LogPersonalOutcome(userId, startedAt, candidates.Count, final: 0, reason);
            return null;
        }

        // Re-resolve before the shows fetch so a token that went away between the two calls is caught.
        var showsSource = await _personalSources.ResolveAsync(userId, config, cancellationToken).ConfigureAwait(false);
        if (showsSource is null)
        {
            // No cache entry exists to drop here (a hit would have returned earlier), and this failing fetch
            // never writes one, so a plain failure backoff is enough.
            MarkPersonalFailedIfValid(userId, flightCts, null, sourceIdentity);
            LogPersonalOutcome(userId, startedAt, candidates.Count, final: 0, "source lost before shows fetch");
            return null;
        }

        if (showsSource != source)
        {
            return null;
        }

        // Continue the ranking after the movies so personal shows rank below personal movies, matching
        // the fetch order.
        var showFetch = await FetchPersonalAsync("/recommendations/shows", MediaTypeTv, showsSource, TraktLimit, TraktMapper.NextRankOffset(candidates), userId, cancellationToken).ConfigureAwait(false);
        if (!showFetch.Succeeded)
        {
            MarkPersonalHttpOutcome(userId, flightCts, showFetch, sourceIdentity);
            LogPersonalOutcome(userId, startedAt, candidates.Count, final: 0, $"shows fetch unavailable (HTTP {(int)showFetch.Status}); incomplete result not published");
            return null;
        }

        candidates.AddRange(showFetch.Items);
        foreach (var candidate in candidates)
        {
            candidate.PredictionOrigin = PredictionOrigin.TraktPersonal;
        }

        if (candidates.Count == 0)
        {
            // Trakt itself returned nothing: a stable empty result, so a short dampener absorbs duplicate tab
            // loads. The ambiguous scoring-null path below sets no backoff; only this definite emptiness does.
            MarkPersonalEmptyIfValid(userId, flightCts, sourceIdentity);
            LogPersonalOutcome(userId, startedAt, fetched: 0, final: 0, "Trakt returned no personal recommendations");
            return null;
        }

        var result = await _discoveryService.ScoreExternalCandidatesAsync(userId, candidates, cancellationToken).ConfigureAwait(false);
        if (result is not null)
        {
            if (!await IsCurrentSourceAsync(userId, config, source, personal: true, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var posterPolicy = config.SeerrSkipCertificateValidation;
            result = BindAcquiredPosters(result, posterPolicy);
            var lease = CachePersonalIfValid(userId, flightCts, result, sourceIdentity, posterPolicy);
            if (lease is null)
            {
                return null;
            }

            var filtered = _discoveryService.FilterConsumedItems(userId, result);
            LogPersonalOutcome(userId, startedAt, candidates.Count, filtered.Recommendations.Count, "ok");
            return new PersonalScoredResult(filtered, lease);
        }

        // Scoring returned nothing. This is ambiguous: it can mean every candidate was already owned, but also
        // that the user has no watch profile or Seerr is unconfigured yet. Those "not ready" states resolve on
        // their own, so this path sets no backoff. A backoff here would hide a genuine result the moment the
        // profile grows or Seerr is configured, which is exactly what broke "Trakt for you" for a fresh user.
        // The reason stays factual (no guessed cause); the Seerr Debug stage-count line carries the detail.
        LogPersonalOutcome(userId, startedAt, candidates.Count, final: 0, "scoring returned no result");
        return null;
    }

    private void MarkPersonalHttpOutcome(Guid userId, CancellationTokenSource flightCts, PersonalFetchResult fetch, string sourceIdentity)
    {
        lock (_personalFlightLock)
        {
            if (flightCts.IsCancellationRequested)
            {
                return;
            }

            if (!IsTransientFailure(fetch.Status))
            {
                _cache.MarkPersonalRejected(userId, fetch.RetryAfter, sourceIdentity);
                return;
            }

            MarkPersonalFailedIfValid(userId, flightCts, fetch.RetryAfter, sourceIdentity);
        }
    }

    private static bool IsTransientFailure(HttpStatusCode status) => (int)status is 408 or 420 or 429 or >= 500;

    /// <inheritdoc />
    public Task<bool> IsLinkedForAsync(Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = GetConfig();
        if (config is null || !config.TraktSourcingEnabled)
        {
            return Task.FromResult(false);
        }

        // Answer "is this user linked?" WITHOUT forcing a token refresh. A link-status check runs on every tab
        // load / status poll; refreshing just to answer a boolean would hit the network and rotate the
        // single-use refresh token. The source service reads link state cheaply (store + file read).
        return Task.FromResult(_personalSources.IsLinked(userId, config));
    }

    /// <inheritdoc />
    public Task<bool?> GetLinkStatusAsync(Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = GetConfig();
        if (config is null || !config.TraktSourcingEnabled)
        {
            return Task.FromResult<bool?>(false);
        }

        return Task.FromResult(_personalSources.GetLinkStatus(userId, config));
    }

    /// <inheritdoc />
    public void InvalidatePersonal(Guid userId)
    {
        // Cancel the in-flight fetch BEFORE dropping the cache. Cancelling first means a surviving fetch either
        // already wrote (then the cache drop below removes it) or sees the cancelled token and skips its write;
        // dropping first would leave a window where the fetch writes a stale entry after the drop but before the
        // cancel. Cancel under the lock so it never races the continuation's dispose of the same source.
        lock (_personalFlightLock)
        {
            if (_inflightPersonal.TryRemove(userId, out var flight))
            {
                flight.Cts.Cancel();
            }
        }

        _cache.InvalidatePersonal(userId);
    }

    /// <inheritdoc />
    public async Task<DiscoveryResult?> GetTrendingAsync(Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = GetConfig();

        // Trending is sourceable when the master switch is on AND the official Trakt plugin is present. Trending
        // needs only a client id (no bearer), so the official app id is used.
        if (config is null || !config.TraktSourcingEnabled || !_personalSources.IsAvailable(config))
        {
            _cache.InvalidateTrendingPool();
            return null;
        }

        // Serve each user's scored trending result from the cache; scoring replays the full
        // Seerr enrichment per candidate, so without this every tab load repeats it.
        var cached = _cache.GetPredictionLease(userId, personal: false, CacheTtl);
        if (cached is not null)
        {
            return await ServeCachedPostersAsync(userId, cached, config, expectedSource: null, personal: false, cancellationToken).ConfigureAwait(false);
        }

        var (pool, retainedResult) = await ResolveTrendingPoolAsync(userId, config, cancellationToken).ConfigureAwait(false);
        if (pool is null)
        {
            return retainedResult;
        }

        // The raw pool is shared; the per-user scoring replays the full Seerr enrichment (~seconds), so a preload
        // and a near-simultaneous click would run it twice. Single-flight the scoring step per user so they share
        // one scoring pass. The shared pass runs on its own time-boxed token and never faults a waiter.
        var scored = await ScoreTrendingSingleFlightAsync(userId, pool, cancellationToken).ConfigureAwait(false);
        if (scored?.RefreshDeferred == true)
        {
            var retained = await ServeRetainedAsync(userId, config, expectedSource: null, personal: false, cancellationToken).ConfigureAwait(false);
            if (retained is not null)
            {
                return retained;
            }

            var sourceCurrent = await IsCurrentSourceAsync(userId, config, expectedSource: null, personal: false, cancellationToken).ConfigureAwait(false);
            return sourceCurrent && ReferenceEquals(_cache.GetLastGoodTrendingPool(CacheTtl), pool) ? scored : null;
        }

        if (scored is null)
        {
            return await ServeRetainedAsync(userId, config, expectedSource: null, personal: false, cancellationToken).ConfigureAwait(false);
        }

        return await ServeScoredTrendingAsync(userId, pool, scored, config, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<ExternalDiscoveryCandidate>? Pool, DiscoveryResult? Retained)> ResolveTrendingPoolAsync(Guid userId, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var pool = _cache.GetTrendingPool(CacheTtl);
        if (_cache.IsTrendingBackoffActive())
        {
            return await ResolveTrendingFailureFallbackAsync(userId, config, cancellationToken).ConfigureAwait(false);
        }

        if (pool is not null)
        {
            return (pool, null);
        }

        var candidates = await FetchTrendingPoolSingleFlightAsync(cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            _pluginLog.LogDebug(LogSource, "Trending fetch returned no candidates.", _logger);
            return await ResolveTrendingFailureFallbackAsync(userId, config, cancellationToken).ConfigureAwait(false);
        }

        return (candidates, null);
    }

    private async Task<(IReadOnlyList<ExternalDiscoveryCandidate>? Pool, DiscoveryResult? Retained)> ResolveTrendingFailureFallbackAsync(Guid userId, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var retained = await ServeRetainedAsync(userId, config, expectedSource: null, personal: false, cancellationToken).ConfigureAwait(false);
        if (retained is not null)
        {
            return (null, retained);
        }

        return (_cache.GetTrendingFailureFallback(CacheTtl), null);
    }

    private async Task<DiscoveryResult?> ServeScoredTrendingAsync(Guid userId, IReadOnlyList<ExternalDiscoveryCandidate> pool, DiscoveryResult scored, PluginConfiguration config, CancellationToken cancellationToken)
    {
        var response = _discoveryService.FilterConsumedItems(userId, scored);
        if (!await IsCurrentSourceAsync(userId, config, expectedSource: null, personal: false, cancellationToken).ConfigureAwait(false))
        {
            _cache.InvalidatePrediction(userId, personal: false, scored);
            return null;
        }

        var scoredLease = _cache.GetLastGoodTrendingLease(userId, CacheTtl, pool);
        if (scoredLease is null || !_cache.IsCurrentPrediction(userId, personal: false, scored, CacheTtl))
        {
            return null;
        }

        response = BindResponsePosterPolicy(userId, personal: false, scoredLease, response);
        if (!_cache.IsCurrentPrediction(userId, personal: false, scoredLease, CacheTtl))
        {
            return null;
        }

        return response;
    }

    private async Task<DiscoveryResult?> ServeCachedPostersAsync(Guid userId, TraktCacheService.PredictionLease lease, PluginConfiguration config, TraktPersonalSource? expectedSource, bool personal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (lease.Result.UserId != userId)
        {
            return null;
        }

        // Personal credentials were just bound synchronously; re-read them after an asynchronous boundary only.
        if (!IsLiveSourceConfiguration(config))
        {
            InvalidateRejectedSource(userId, personal, lease, config, cancellationToken);
            return null;
        }

        var posterPolicy = config.SeerrSkipCertificateValidation;
        var policyChanged = lease.PosterPolicy != posterPolicy;
        var policyLease = _cache.BindPosterPolicy(userId, personal, lease, posterPolicy);
        if (policyLease is null)
        {
            return null;
        }

        lease = policyLease;
        var cached = lease.Result;
        var visible = _discoveryService.FilterConsumedItems(userId, cached);
        if (!lease.Retained && !policyChanged && visible.Recommendations.Any(item => string.IsNullOrEmpty(item.PosterPath)))
        {
            cached = await _cache.HydratePostersAsync(
                userId,
                personal,
                lease,
                async (prediction, token) =>
                {
                    var hydrated = await _discoveryService.HydratePosterPathsAsync(userId, prediction, posterPolicy, token).ConfigureAwait(false);
                    if (!await IsCurrentSourceAsync(userId, config, expectedSource, personal, token).ConfigureAwait(false)
                        || !_cache.IsCurrentPrediction(userId, personal, lease, CacheTtl))
                    {
                        _cache.InvalidatePrediction(userId, personal, lease);
                    }
                    else if (GetConfig()?.SeerrSkipCertificateValidation is { } currentPolicy && currentPolicy != posterPolicy)
                    {
                        _cache.BindPosterPolicy(userId, personal, lease, currentPolicy);
                    }

                    return BindAcquiredPosters(hydrated, posterPolicy);
                },
                cancellationToken).ConfigureAwait(false);
        }

        var response = _discoveryService.FilterConsumedItems(userId, cached);
        if (!await IsCurrentSourceAsync(userId, config, expectedSource, personal, cancellationToken, finalPersonalCheck: true).ConfigureAwait(false))
        {
            InvalidateRejectedSource(userId, personal, lease, config, cancellationToken);
            return null;
        }

        response = BindResponsePosterPolicy(userId, personal, lease, response);
        if (!_cache.IsCurrentPrediction(userId, personal, lease, CacheTtl))
        {
            _cache.InvalidatePrediction(userId, personal, lease);
            return null;
        }

        if (lease.Retained)
        {
            response = response.Clone();
            response.RefreshDeferred = true;
        }

        return response;
    }

    private async Task<DiscoveryResult?> ServeRetainedAsync(Guid userId, PluginConfiguration config, TraktPersonalSource? expectedSource, bool personal, CancellationToken cancellationToken)
    {
        var binding = expectedSource is null ? null : CurrentSourceBinding(expectedSource);
        var retained = _cache.GetRetainedPredictionLease(userId, personal, binding);
        if (retained is not null)
        {
            return await ServeCachedPostersAsync(userId, retained, config, expectedSource, personal, cancellationToken).ConfigureAwait(false);
        }

        if (_cache.IsTransientRefreshUnavailable(userId, personal, binding)
            && await IsCurrentSourceAsync(userId, config, expectedSource, personal, cancellationToken, finalPersonalCheck: true).ConfigureAwait(false))
        {
            return new DiscoveryResult { UserId = userId, GeneratedAt = DateTime.UnixEpoch, RefreshDeferred = true };
        }

        return null;
    }

    private void InvalidateRejectedSource(Guid userId, bool personal, TraktCacheService.PredictionLease lease, PluginConfiguration config, CancellationToken cancellationToken)
    {
        if (personal)
        {
            InvalidateConfirmedUnlink(userId, config, cancellationToken);
        }
        else
        {
            _cache.InvalidatePrediction(userId, personal, lease);
        }
    }

    private DiscoveryResult BindResponsePosterPolicy(Guid userId, bool personal, TraktCacheService.PredictionLease lease, DiscoveryResult response)
    {
        var policy = GetConfig()?.SeerrSkipCertificateValidation;
        if (policy == lease.PosterPolicy && policy.HasValue)
        {
            return BindAcquiredPosters(response, policy.Value);
        }

        if (policy is { } currentPolicy)
        {
            _cache.BindPosterPolicy(userId, personal, lease, currentPolicy);
        }

        var detached = response.Clone();
        foreach (var item in detached.Recommendations)
        {
            item.PosterPath = null;
        }

        detached.ActualPosterSkipCertificateValidation = null;

        return detached;
    }

    private static DiscoveryResult BindAcquiredPosters(DiscoveryResult result, bool expectedPolicy)
    {
        if (result.ActualPosterSkipCertificateValidation == expectedPolicy || !result.Recommendations.Any(item => !string.IsNullOrEmpty(item.PosterPath)))
        {
            return result;
        }

        var detached = result.Clone();
        foreach (var item in detached.Recommendations)
        {
            item.PosterPath = null;
        }

        detached.ActualPosterSkipCertificateValidation = null;
        return detached;
    }

    private async Task<bool> IsCurrentSourceAsync(Guid userId, PluginConfiguration originalConfig, TraktPersonalSource? expectedSource, bool personal, CancellationToken cancellationToken, bool finalPersonalCheck = false)
    {
        if (!IsLiveSourceConfiguration(originalConfig))
        {
            return false;
        }

        if (personal && (expectedSource is null || await _personalSources.ResolveAsync(userId, originalConfig, cancellationToken).ConfigureAwait(false) != expectedSource))
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return IsLiveSourceConfiguration(originalConfig)
            && (!personal || !finalPersonalCheck || _personalSources.IsCurrentSource(userId, originalConfig, expectedSource!));
    }

    private bool IsLiveSourceConfiguration(PluginConfiguration expected)
    {
        var current = GetConfig();
        return current is not null && ReferenceEquals(current, expected) && current.TraktSourcingEnabled
            && _personalSources.IsAvailable(current);
    }

    // Single-flights the per-user trending scoring, mirroring the personal single-flight: publish/clear the slot
    // under a lock, reuse only an in-flight (not completed) task, and clear via a continuation (not a waiter's
    // finally) so a cancelling waiter cannot strand or re-spawn the shared scoring.
    private async Task<DiscoveryResult?> ScoreTrendingSingleFlightAsync(Guid userId, IReadOnlyList<ExternalDiscoveryCandidate> pool, CancellationToken cancellationToken)
    {
        Task<DiscoveryResult?> scoring;
        var key = (User: userId, Pool: (object)pool);
        lock (_trendingFlightLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_inflightTrending.TryGetValue(key, out var existing) || existing.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var completed in _inflightTrending.Where(pair => pair.Value.IsCompleted).ToArray())
                {
                    _inflightTrending.TryRemove(completed.Key, out _);
                }

                // Keep at most 512 active flights plus 512 advisory cooldowns, without evicting live work.
                scoring = _inflightTrending.Count >= _cache.MaximumUserEntries
                    ? Task.FromResult<DiscoveryResult?>(TrendingDeferred(userId))
                    : StartTrendingScoring(userId, pool);
            }
            else
            {
                scoring = existing;
            }
        }

        return await scoring.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<DiscoveryResult?> StartTrendingScoring(Guid userId, IReadOnlyList<ExternalDiscoveryCandidate> pool)
    {
        var key = (User: userId, Pool: (object)pool);
        Task<DiscoveryResult?> scoring = ScoreAndCacheTrendingAsync(userId, pool);
        _inflightTrending[key] = scoring; // Publish before a synchronous completion can release the pool reference.
        _ = scoring.ContinueWith(
            completed =>
            {
                lock (_trendingFlightLock)
                {
                    if (_inflightTrending.TryGetValue(key, out var current) && ReferenceEquals(current, completed))
                    {
                        _inflightTrending.TryRemove(key, out _);
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return scoring;
    }

    // Scores the shared pool for one user and caches the ranking. Runs on its own time-boxed token so no single
    // caller's cancellation aborts the shared scoring, and a non-fatal fault or the timeout degrades to null for
    // every waiter rather than surfacing as a 500.
    private async Task<DiscoveryResult?> ScoreAndCacheTrendingAsync(Guid userId, IReadOnlyList<ExternalDiscoveryCandidate> pool)
    {
        using var timeout = new CancellationTokenSource(PersonalFetchTimeout);
        var revision = _cache.BeginTrendingScoring(userId, pool, CacheTtl);
        var config = GetConfig();
        if (revision is null || config is null)
        {
            return null;
        }

        try
        {
            if (!IsLiveSourceConfiguration(config))
            {
                return null;
            }

            var scored = await _discoveryService.ScoreExternalCandidatesAsync(userId, pool, timeout.Token).ConfigureAwait(false);
            if (scored is null)
            {
                _pluginLog.LogDebug(LogSource, $"Trending scoring produced no result for {DescribeUser(userId)}.", _logger);
                return null;
            }

            if (!await IsCurrentSourceAsync(userId, config, expectedSource: null, personal: false, timeout.Token).ConfigureAwait(false))
            {
                return null;
            }

            // The scored ranking is cached per user and never served across users.
            var posterPolicy = config.SeerrSkipCertificateValidation;
            scored = BindAcquiredPosters(scored, posterPolicy);
            return _cache.TrySetTrending(userId, scored, pool, CacheTtl, posterPolicy, revision.Value) ? scored : null;
        }
        catch (ProviderDeferredException exception)
        {
            _cache.TryMarkTrendingScoringBackoff(userId, pool, revision.Value, exception.RetryAfter, () => IsLiveSourceConfiguration(config), deferred: true);
            _pluginLog.LogDebug(LogSource, $"Trending scoring deferred for {DescribeUser(userId)}.", _logger);
            return IsLiveSourceConfiguration(config) && _cache.IsCurrentTrendingPool(pool, revision.Value, CacheTtl)
                ? TrendingDeferred(userId)
                : null;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(LogSource, $"Trending scoring failed for {DescribeUser(userId)}.", ex, _logger);
            _cache.TryMarkTrendingScoringBackoff(userId, pool, revision.Value, retryAfter: null, () => IsLiveSourceConfiguration(config));
            return null;
        }
    }

    private static DiscoveryResult TrendingDeferred(Guid userId)
        => new() { UserId = userId, GeneratedAt = DateTime.UnixEpoch, RefreshDeferred = true };

    /// <inheritdoc />
    public async Task RefreshAllAsync(CancellationToken cancellationToken)
        => await RefreshAllCoreAsync(null, cancellationToken).ConfigureAwait(false);

    internal Task RefreshAllForTaskAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => RefreshAllCoreAsync(progress, cancellationToken);

    private async Task RefreshAllCoreAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = GetConfig();
        if (config is null || !config.TraktSourcingEnabled)
        {
            // Master switch off: warm nothing. (The next live request also short-circuits, so no stale pool.)
            return;
        }

        // Run only when the official Trakt plugin is present (the sole Trakt source).
        if (!_personalSources.IsAvailable(config))
        {
            return;
        }

        // Drop the shared trending pool and every per-user trending result derived from it, so the
        // next request re-fetches a fresh pool and rescores; trending is not warmed per user here. Then
        // warm each linked user's personal cache, guarding every user so one failure never aborts the rest.
        // Dry run skips the eviction and warms personal caches only, so a later outage cannot
        // leave users worse off than before the task ran.
        if (config.RecommendationsTaskMode != TaskMode.DryRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _cache.RequestTrendingRefresh();
        }

        // Warm every user the official plugin holds a usable token for. The population comes from the
        // source service, which owns the foreign token store.
        var userIds = _personalSources.GetLinkedUserIds();
        TaskWorkProgress.Report(progress, 5);

        var attempted = 0;
        var warmed = 0;
        foreach (var userId in userIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempted++;
            try
            {
                var result = await GetPersonalCoreAsync(userId, limitCallerWait: false, cancellationToken).ConfigureAwait(false);

                // Count a user as warmed only when a non-empty result was produced. A null or empty outcome
                // (backoff gate, auth failure, or genuinely empty) is not a warm, so the task summary below
                // reports honestly instead of implying every linked user now has personal picks.
                if (result?.Recommendations.Count > 0)
                {
                    warmed++;
                }
            }
            catch (Exception ex) when (!ex.IsFatal() && !cancellationToken.IsCancellationRequested)
            {
                // Any single user's failure (timeout, malformed payload, scoring error) must never abort
                // the remaining users; a requested cancellation still propagates to the caller.
                _pluginLog.LogWarning(LogSource, "Personal refresh failed for a user.", ex, _logger);
            }

            TaskWorkProgress.Report(progress, 5 + ((95.0 * attempted) / Math.Max(1, userIds.Count)));
        }

        // One honest summary line: how many linked users were tried and how many actually got personal picks.
        // The gap is the backoff/auth/empty cohort, so the admin sees the real state rather than a flat "done".
        _pluginLog.LogInfo(LogSource, $"Personal refresh warmed {warmed}/{attempted} linked users.", _logger);
    }

    private async Task<PersonalFetchResult> FetchPersonalAsync(
        string relPath, string mediaType, TraktPersonalSource source, int limit, int rankOffset, Guid userId, CancellationToken cancellationToken)
    {
        using var request = BuildRequest(relPath, source.ClientId, limit, source.AccessToken);
        var (items, status, retryAfter, acquiredAtUtc) = await SendAndReadAsync<List<TraktMediaItem>>(request, relPath, hasBearer: true, userId, cancellationToken).ConfigureAwait(false);

        // A revoked/stale official token answers 401 OR 403 ("unapproved app" when the token predates the current
        // official client id). We are read-only on it (the official plugin owns refresh/re-link), and the next
        // fetch would fail identically, so signal the caller to skip the remaining calls for this user.
        if (!IsSuccessful(status))
        {
            return new([], status, retryAfter);
        }

        var mapped = TraktMapper.MapMediaItems(items, mediaType, out var dropped, rankOffset, acquiredAtUtc);
        PublishMetadata(items ?? [], mediaType, acquiredAtUtc);
        LogDropped(dropped, mediaType, "personal");
        return new(mapped, status, retryAfter);
    }

    private static bool IsSuccessful(HttpStatusCode status) => (int)status is >= 200 and < 300;

    private static string PersonalFailureReason(PersonalFetchResult result)
    {
        if (result.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return result.RetryAfter is { } wait ? $"official token auth failed, rate-limited for {(int)wait.TotalSeconds}s" : "official token auth failed (re-link required)";
        }

        return $"movies fetch unavailable (HTTP {(int)result.Status})";
    }

    private async Task<IReadOnlyList<ExternalDiscoveryCandidate>> FetchTrendingPoolSingleFlightAsync(CancellationToken cancellationToken)
    {
        Task<IReadOnlyList<ExternalDiscoveryCandidate>> fetch;
        lock (_trendingFlightLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_cache.GetTrendingPool(CacheTtl) is { } cached)
            {
                return cached;
            }

            if (_cache.IsTrendingBackoffActive())
            {
                return [];
            }

            if (_cache.GetTrendingPool(CacheTtl) is { } published)
            {
                return published;
            }

            if (_inflightTrendingPool is not { IsCompleted: false } active)
            {
                cancellationToken.ThrowIfCancellationRequested();
                fetch = FetchAndCacheTrendingPoolAsync(_cache.CaptureTrendingRevision());
                _inflightTrendingPool = fetch;
                _ = fetch.ContinueWith(
                    _ =>
                    {
                        lock (_trendingFlightLock)
                        {
                            if (ReferenceEquals(_inflightTrendingPool, fetch))
                            {
                                _inflightTrendingPool = null;
                            }
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                fetch = active;
            }
        }

        return await fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ExternalDiscoveryCandidate>> FetchAndCacheTrendingPoolAsync(long revision)
    {
        var config = GetConfig();
        using var timeout = new CancellationTokenSource(PersonalFetchTimeout);
        try
        {
            var candidates = await FetchTrendingAsync(revision, config, timeout.Token).ConfigureAwait(false);
            lock (_trendingFlightLock)
            {
                // Publish under the same gate as the miss/flight decision. A
                // completed owner cannot leave a fresh pool behind a stale miss.
                if (candidates.Count > 0 && !_cache.TrySetTrendingPool(candidates, revision))
                {
                    return [];
                }

                return candidates;
            }
        }
        catch (ProviderDeferredException exception)
        {
            _cache.TryMarkTrendingBackoff(revision, exception.RetryAfter, empty: false, () => config is not null && IsLiveSourceConfiguration(config), deferred: true);
            _pluginLog.LogDebug(LogSource, "Trending refresh deferred; last-good predictions retained.", _logger);
            return [];
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            MarkTrendingBackoffIfCurrent(revision, config, retryAfter: null, empty: false);
            _pluginLog.LogWarning(LogSource, "Trending refresh unavailable; last-good pool retained.", exception, _logger);
            return [];
        }
    }

    private void MarkTrendingBackoffIfCurrent(long revision, PluginConfiguration? config, TimeSpan? retryAfter, bool empty)
        => _cache.TryMarkTrendingBackoff(revision, retryAfter, empty, () => config is not null && IsLiveSourceConfiguration(config));

    private async Task<List<ExternalDiscoveryCandidate>> FetchTrendingAsync(long revision, PluginConfiguration? config, CancellationToken cancellationToken)
    {
        var all = new List<ExternalDiscoveryCandidate>();

        // Trending is client-id-only (no bearer). Trakt is sourced through the official plugin, so use its public
        // app id rather than an empty trakt-api-key (which Trakt rejects).
        var clientId = External.OfficialTraktPluginReader.OfficialTraktClientId;

        using (var movieReq = BuildRequest("/movies/trending", clientId, TraktLimit, accessToken: null))
        {
            var (movies, status, retryAfter, acquiredAtUtc) = await SendAndReadAsync<List<TraktTrendingItem>>(movieReq, "/movies/trending", hasBearer: false, userId: null, cancellationToken).ConfigureAwait(false);
            if (!IsSuccessful(status))
            {
                MarkTrendingHttpOutcome(revision, config, status, retryAfter);
                return [];
            }

            PublishMetadata((movies ?? []).Select(item => item.Movie).OfType<TraktMediaItem>(), MediaTypeMovie, acquiredAtUtc);
            all.AddRange(TraktMapper.MapTrendingItems(movies, MediaTypeMovie, out var droppedMovies, acquiredAtUtc: acquiredAtUtc));
            LogDropped(droppedMovies, MediaTypeMovie, "trending");
        }

        using (var showReq = BuildRequest("/shows/trending", clientId, TraktLimit, accessToken: null))
        {
            var (shows, status, retryAfter, acquiredAtUtc) = await SendAndReadAsync<List<TraktTrendingItem>>(showReq, "/shows/trending", hasBearer: false, userId: null, cancellationToken).ConfigureAwait(false);
            if (!IsSuccessful(status))
            {
                MarkTrendingHttpOutcome(revision, config, status, retryAfter);
                return [];
            }

            PublishMetadata((shows ?? []).Select(item => item.Show).OfType<TraktMediaItem>(), MediaTypeTv, acquiredAtUtc);

            // Continue the ranking after the movies so trending shows rank below trending movies, matching
            // the fetch order the user sees.
            all.AddRange(TraktMapper.MapTrendingItems(shows, MediaTypeTv, out var droppedShows, TraktMapper.NextRankOffset(all), acquiredAtUtc));
            LogDropped(droppedShows, MediaTypeTv, "trending");
        }

        foreach (var candidate in all)
        {
            candidate.PredictionOrigin = PredictionOrigin.TraktTrending;
        }

        if (all.Count == 0)
        {
            _cache.RejectTrendingRefresh(revision, () => config is not null && IsLiveSourceConfiguration(config));
        }

        return all;
    }

    private void MarkTrendingHttpOutcome(long revision, PluginConfiguration? config, HttpStatusCode status, TimeSpan? retryAfter)
    {
        if (IsTransientFailure(status))
        {
            MarkTrendingBackoffIfCurrent(revision, config, retryAfter, empty: false);
        }
        else
        {
            _cache.RejectTrendingRefresh(revision, () => config is not null && IsLiveSourceConfiguration(config), retryAfter);
        }
    }

    private void PublishMetadata(IEnumerable<TraktMediaItem> items, string mediaType, DateTime acquiredAtUtc)
    {
        var config = Plugin.Instance?.Configuration;
        if (MetadataCache is null || config is null || !config.TraktSourcingEnabled || !_personalSources.IsAvailable(config))
        {
            return;
        }

        foreach (var item in items.OfType<TraktMediaItem>())
        {
            MetadataCache.StoreSupplemental(config, TraktMapper.Metadata(item, mediaType, acquiredAtUtc), new("trakt", "https://api.trakt.tv", "public-metadata"), language: null);
        }
    }

    private async Task<(T? Data, HttpStatusCode Status, TimeSpan? RetryAfter, DateTime AcquiredAtUtc)> SendAndReadAsync<T>(
        HttpRequestMessage request, string relPath, bool hasBearer, Guid? userId, CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(GetConfig()?.TraktTimeoutSeconds ?? 30));
            request.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, cancellationToken);
            using var response = await _httpClientFactory.CreateClient("Trakt")
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var retryAfter = ExtractRetryAfter(response);
                LogFetchFailure(relPath, hasBearer, userId, response, retryAfter);
                return (default, response.StatusCode, retryAfter, default);
            }

            var data = await HttpResponseReader.ReadJsonAsync<T>(response.Content, JsonDefaults.Options, deadline.Token).ConfigureAwait(false);
            if (data is null)
            {
                return (default, HttpStatusCode.ServiceUnavailable, null, default);
            }

            if (data is System.Collections.ICollection rows && rows.Count > TraktLimit)
            {
                throw new JsonException("Trakt list exceeds the requested bounded item limit; incomplete result not published.");
            }

            var acquiredAtUtc = UtcNow().UtcDateTime;
            return (data, response.StatusCode, null, acquiredAtUtc);
        }
        catch (ProviderDeferredException exception)
        {
            _pluginLog.LogDebug(LogSource, $"Trakt request deferred: {exception.Message}", _logger);
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal() && !cancellationToken.IsCancellationRequested)
        {
            // Network, timeout, size-limit, and malformed-payload failures degrade to an empty
            // fetch (ServiceUnavailable is never treated as Unauthorized, so the link survives).
            _pluginLog.LogWarning(LogSource, $"Trakt fetch failed ({relPath}).", ex, _logger);
            return (default, HttpStatusCode.ServiceUnavailable, null, default);
        }
    }

    // Reads a Retry-After header into a non-negative delay. Trakt sends a delta-seconds value on rate limits
    // (420 "enhance your calm" / 429); an HTTP-date form is resolved against the injected clock. A past date or
    // malformed value yields null so the caller falls back to its default backoff.
    private TimeSpan? ExtractRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;

        // RetryConditionHeaderValue always carries exactly one of Delta or Date; resolve a date against the
        // injected clock. Only a strictly positive remaining delay is a usable backoff hint.
        var delay = header?.Delta ?? (header?.Date is { } date ? date - UtcNow() : (TimeSpan?)null);
        return delay > TimeSpan.Zero ? delay : null;
    }

    // Summarizes one personal fetch outcome so an empty "Trakt for you" is explainable without enabling Debug.
    // A non-empty result is Debug (routine). An empty result logs Info only on the FIRST transition into empty
    // for a user; a repeated empty (the same user opening the tab again) stays at Debug so the empty cohort does
    // not spam the admin log on every load. A later non-empty result clears the flag so a recurrence is reported.
    private void LogPersonalOutcome(Guid userId, long startedAt, int fetched, int final, string reason)
    {
        var elapsedMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        var message = $"Personal discovery for {DescribeUser(userId)}: {fetched} fetched → {final} final ({reason}) in {elapsedMs} ms.";

        if (final > 0)
        {
            _loggedEmptyUsers.TryRemove(userId, out _);
            _pluginLog.LogDebug(LogSource, message, _logger);
            return;
        }

        // First time this user falls into an empty outcome: surface it at Info. TryAdd returns false if the user
        // was already flagged empty, so subsequent empties for the same user stay at Debug.
        if (_loggedEmptyUsers.TryAdd(userId, 0))
        {
            _pluginLog.LogInfo(LogSource, message, _logger);
        }
        else
        {
            _pluginLog.LogDebug(LogSource, message, _logger);
        }
    }

    // Logs an HTTP failure with the endpoint, plus the VIP header for diagnosis. A 401/403 on a bearer (personal)
    // call means the official plugin's token is stale/revoked - expected, unactionable here (read-only; only the
    // official plugin can re-link), and noisy, so it is logged at DEBUG rather than as a repeated WARN burst.
    // The affected user is named so the admin knows WHO to re-link (the plugin log is admin-only). Trending (no
    // bearer) and all other failures stay WARN. No token value is ever logged.
    private void LogFetchFailure(string relPath, bool hasBearer, Guid? userId, HttpResponseMessage response, TimeSpan? retryAfter)
    {
        var code = (int)response.StatusCode;
        var authFailure = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

        var detail = $"Trakt fetch failed: {code} ({relPath}).";
        if (response.Headers.TryGetValues("X-VIP-User", out var vip))
        {
            detail += $" X-VIP-User={string.Join(",", vip)}";
        }

        if (retryAfter is { } wait)
        {
            detail += $" Retry-After={(int)wait.TotalSeconds}s.";
        }

        if (authFailure && hasBearer)
        {
            var who = DescribeUser(userId);
            _pluginLog.LogDebug(LogSource, detail + $" The official Trakt plugin must re-link {who}.", _logger);
            return;
        }

        _pluginLog.LogWarning(LogSource, detail, logger: _logger);
    }

    // Resolves a user-facing identity for diagnostic logs: the username when it can be looked up, falling back to
    // the raw id (then "this user") so a missing/renamed account never throws or blanks the message.
    private string DescribeUser(Guid? userId)
    {
        if (userId is null || userId.Value.Equals(Guid.Empty))
        {
            return "this user";
        }

        try
        {
            var name = _userManager.GetUserById(userId.Value)?.Username;
            return string.IsNullOrWhiteSpace(name) ? $"user {userId.Value:N}" : $"user '{name}'";
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            return $"user {userId.Value:N}";
        }
    }

    private static HttpRequestMessage BuildRequest(string relPath, string clientId, int limit, string? accessToken)
    {
        // extended=full is load-bearing: without it Trakt omits rating (mapped to 0 downstream), and the
        // minimum-vote filter would then empty the candidate pool.
        var uri = new Uri($"{TraktApi.BaseUrl}{relPath}?limit={limit}&extended=full", UriKind.Absolute);
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("trakt-api-version", "2");
        request.Headers.TryAddWithoutValidation("trakt-api-key", clientId);
        if (!string.IsNullOrEmpty(accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        return request;
    }

    private void LogDropped(int dropped, string mediaType, string list)
    {
        if (dropped > 0)
        {
            _pluginLog.LogDebug(LogSource, $"Dropped {dropped} {mediaType} {list} item(s) with no TMDb id.", _logger);
        }
    }

    private static PluginConfiguration? GetConfig() => Plugin.Instance?.Configuration;

    private sealed class TrendingFlightComparer : IEqualityComparer<(Guid User, object Pool)>
    {
        /// <inheritdoc />
        public bool Equals((Guid User, object Pool) left, (Guid User, object Pool) right)
            => left.User == right.User && ReferenceEquals(left.Pool, right.Pool);

        /// <inheritdoc />
        public int GetHashCode((Guid User, object Pool) key)
            => HashCode.Combine(key.User, RuntimeHelpers.GetHashCode(key.Pool));
    }

    private sealed record PersonalFetchResult(List<ExternalDiscoveryCandidate> Items, HttpStatusCode Status, TimeSpan? RetryAfter)
    {
        internal bool Succeeded => IsSuccessful(Status);
    }

    private sealed record PersonalScoredResult(DiscoveryResult Response, TraktCacheService.PredictionLease Lease);

    // A personal single-flight slot: the shared fetch task plus the cancellation source that represents its
    // validity. Invalidation (switch-off or unlink on a concurrent call) cancels the source, so the surviving
    // fetch sees cancellation and skips its stale cache/backoff write without depending on slot-publish timing.
    private sealed record PersonalFlight(CancellationTokenSource Cts, Task<PersonalScoredResult?> Task, string SourceIdentity);
}
