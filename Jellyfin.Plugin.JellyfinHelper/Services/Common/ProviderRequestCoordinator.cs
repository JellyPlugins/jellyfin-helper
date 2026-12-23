using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Shared provider/app cooldown and bounded response lifetime admission, independent of user bearer tokens.</summary>
public sealed class ProviderRequestCoordinator : IDisposable
{
    internal static readonly HttpRequestOptionsKey<CancellationToken> CallerCancellationKey = new("JellyfinHelper.ProviderCallerCancellation");

    /// <summary>Optional request option that splits a provider's cooldown scope, for example per user.</summary>
    internal static readonly HttpRequestOptionsKey<string> ScopeDiscriminatorKey = new("JellyfinHelper.ProviderScopeDiscriminator");
    private static readonly TimeSpan MaximumCooldown = TimeSpan.FromHours(1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ScopeState> _scopes = new(StringComparer.Ordinal);
    private readonly ResourceBudget _resources;
    private readonly Func<DateTime> _now;
    private readonly SemaphoreSlim _global;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly int _maximumConcurrent;
    private readonly int _maximumQueued;
    private readonly int _maximumScopes;
    private int _admitted;
    private int _active;
    private long _deferred;
    private bool _disposed;
    private bool _shutdownSignaled;
    private bool _resourcesDisposed;

    /// <summary>Initializes a new instance of the <see cref="ProviderRequestCoordinator"/> class with bounded response lifetimes and queued requests.</summary>
    /// <param name="resources">The runtime pressure admission policy.</param>
    public ProviderRequestCoordinator(ResourceBudget resources)
        : this(resources, () => DateTime.UtcNow, resources?.ResponseLimit ?? throw new ArgumentNullException(nameof(resources)), 64, 64)
    {
    }

    internal ProviderRequestCoordinator(ResourceBudget resources, Func<DateTime> now, int maximumConcurrent, int maximumQueued, int maximumScopes)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(now);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConcurrent, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumQueued);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumScopes, 1);
        _resources = resources;
        _now = now;
        _maximumConcurrent = maximumConcurrent;
        _maximumQueued = maximumQueued;
        _maximumScopes = maximumScopes;
        _global = new SemaphoreSlim(maximumConcurrent, maximumConcurrent);
    }

    internal int ConcurrentResponseLimit => _maximumConcurrent;

    internal int QueueCapacity => _maximumQueued;

    internal int ScopeCapacity => _maximumScopes;

    internal async Task<Lease> EnterAsync(HttpRequestMessage request, string provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireProviderCapacity();

        var key = ScopeKey(request, provider);
        ScopeState state;
        CancellationToken shutdown;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_scopes.TryGetValue(key, out state!))
            {
                if (_scopes.Count >= _maximumScopes)
                {
                    var inactive = _scopes.FirstOrDefault(pair => pair.Value.References == 0 && pair.Value.RetryAtUtc <= _now());
                    if (inactive.Value is null)
                    {
                        throw Defer(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "Provider scope capacity is full.");
                    }

                    _scopes.Remove(inactive.Key);
                    inactive.Value.Dispose();
                }

                state = new ScopeState(provider);
                _scopes.Add(key, state);
            }

            CheckCooldown(state);
            if (_admitted >= _maximumConcurrent + _maximumQueued)
            {
                throw Defer(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "Provider request queue is full.");
            }

            state.References++;
            _admitted++;
            shutdown = _shutdown.Token;
        }

        var globalAcquired = false;
        var scopeAcquired = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown);
            await state.Parallelism.WaitAsync(linked.Token).ConfigureAwait(false);
            scopeAcquired = true;
            lock (_gate)
            {
                CheckCooldown(state);
            }

            await _global.WaitAsync(linked.Token).ConfigureAwait(false);
            globalAcquired = true;
            RequireProviderCapacity(); // Queued admission cannot rely on the pre-wait pressure sample.
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                linked.Token.ThrowIfCancellationRequested();
                CheckCooldown(state); // A queued waiter must observe a preceding 429 before sending.
                _active++;
                state.Requests++;
            }

            return new Lease(this, key, state);
        }
        catch
        {
            Release(state, globalAcquired, scopeAcquired, active: false);
            throw;
        }
    }

    internal void Observe(Lease lease, HttpStatusCode status, TimeSpan? retryAfter)
    {
        lock (_gate)
        {
            var state = lease.State;
            state.LastStatus = (int)status;
            if ((int)status is >= 200 and < 300)
            {
                lease.HeaderSucceeded = true;
                state.Successes++;
                return;
            }

            state.Failures++;
            if ((int)status is 420 or 429 || (int)status >= 500)
            {
                state.ConsecutiveFailures = Math.Min(6, state.ConsecutiveFailures + 1);
                var fallback = TimeSpan.FromSeconds(30 * (1 << (state.ConsecutiveFailures - 1)));
                var delay = retryAfter is { } supplied && supplied > TimeSpan.Zero ? supplied : fallback;
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks, MaximumCooldown.Ticks));
                var now = _now();
                var until = delay >= DateTime.MaxValue - now ? DateTime.MaxValue : now + delay;
                if (until > state.RetryAtUtc)
                {
                    state.RetryAtUtc = until;
                    state.CooldownStatus = (int)status;
                }

                if ((int)status is 420 or 429)
                {
                    state.RateLimited++;
                }
            }

            // A user's 401/403 never pauses another user's provider/app scope.
        }
    }

    internal void ObserveReadFailure(Lease lease)
    {
        lock (_gate)
        {
            if (!lease.HeaderSucceeded || lease.BodyFinalized)
            {
                return; // A non-success HTTP response already owns its original failure/cooldown.
            }

            lease.HeaderSucceeded = false;
            lease.BodyFinalized = true;
            lease.State.Successes--;
            Observe(lease, HttpStatusCode.ServiceUnavailable, null);
        }
    }

    internal void ObserveBodyCompletion(Lease lease)
    {
        lock (_gate)
        {
            if (lease.HeaderSucceeded && !lease.BodyFinalized)
            {
                lease.BodyFinalized = true;
                lease.State.ConsecutiveFailures = 0;
            }
        }
    }

    internal TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var delay = header?.Delta ?? (header?.Date is { } date ? date.UtcDateTime - _now() : (TimeSpan?)null);
        return delay > TimeSpan.Zero ? delay : null;
    }

    internal CoordinatorStatistics CaptureStatistics()
    {
        lock (_gate)
        {
            var scopes = _scopes.Select(pair => new ScopeStatistics(pair.Value.Provider, pair.Key, pair.Value.References, pair.Value.RetryAtUtc, new ScopeCounters(pair.Value.Requests, pair.Value.Successes, pair.Value.Failures, pair.Value.RateLimited), pair.Value.LastStatus)).OrderBy(scope => scope.Provider).ThenBy(scope => scope.Scope).ToArray();
            return new(_active, _admitted - _active, _scopes.Count, Interlocked.Read(ref _deferred), scopes);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try
        {
            _shutdown.Cancel();
        }
        finally
        {
            lock (_gate)
            {
                _shutdownSignaled = true;
            }

            DisposeResourcesIfDrained();
        }
    }

    private void DisposeResourcesIfDrained()
    {
        ScopeState[] states;
        lock (_gate)
        {
            if (!_disposed || !_shutdownSignaled || _admitted != _active || _resourcesDisposed)
            {
                return;
            }

            // No pending WaitAsync remains. Active response leases may still be
            // released later, but Release never touches disposed permits after shutdown.
            _resourcesDisposed = true;
            states = _scopes.Values.ToArray();
        }

        foreach (var state in states)
        {
            state.Dispose();
        }

        _global.Dispose();
        _shutdown.Dispose();
    }

    private void RequireProviderCapacity()
    {
        try
        {
            _resources.RequireCapacity();
        }
        catch (InvalidOperationException exception)
        {
            throw Defer(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, exception.Message);
        }
    }

    private static string ScopeKey(HttpRequestMessage request, string provider)
    {
        var uri = request.RequestUri ?? throw new ArgumentException("A provider URI is required.", nameof(request));
        var path = uri.AbsolutePath;
        var api = path.IndexOf("/api/", StringComparison.OrdinalIgnoreCase);
        var prefix = api >= 0 ? path[..api] : string.Empty;
        var key = string.Empty;
        if (request.Headers.TryGetValues("X-Api-Key", out var arr))
        {
            key = string.Join(',', arr);
        }
        else if (request.Headers.TryGetValues("trakt-api-key", out var trakt))
        {
            key = string.Join(',', trakt);
        }

        var scope = string.Join('\n', provider, uri.GetLeftPart(UriPartial.Authority), prefix, key);
        if (request.Options.TryGetValue(ScopeDiscriminatorKey, out var discriminator))
        {
            // Keeps one user's or one kind of call's cooldown from pausing the others.
            scope += "\n" + discriminator;
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

    private ProviderDeferredException Defer(TimeSpan delay, HttpStatusCode status, string reason)
    {
        Interlocked.Increment(ref _deferred);
        return new(delay, status, reason);
    }

    private void CheckCooldown(ScopeState state)
    {
        var remaining = state.RetryAtUtc - _now();
        if (remaining > TimeSpan.Zero)
        {
            throw Defer(remaining, state.CooldownStatus is 420 or 429 ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable, "Provider cooldown is active.");
        }
    }

    private void Release(ScopeState state, bool global, bool scope, bool active)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                if (scope)
                {
                    state.Parallelism.Release();
                }

                if (global)
                {
                    _global.Release();
                }
            }

            state.References--;
            _admitted--;
            if (active)
            {
                _active--;
            }
        }

        DisposeResourcesIfDrained();
    }

    internal sealed class Lease : IDisposable
    {
        private ProviderRequestCoordinator? _owner;
        private int _responseOwned;

        internal Lease(ProviderRequestCoordinator owner, string scope, ScopeState state)
        {
            _owner = owner;
            Scope = scope;
            State = state;
        }

        internal string Scope { get; }

        internal ScopeState State { get; }

        internal bool HeaderSucceeded { get; set; }

        internal bool BodyFinalized { get; set; }

        internal bool IsResponseOwned => Volatile.Read(ref _responseOwned) != 0;

        internal void TransferToResponse() => Volatile.Write(ref _responseOwned, 1);

        internal void ReleaseResponse() => Release();

        public void Dispose()
        {
            if (!IsResponseOwned)
            {
                Release();
            }
        }

        private void Release() => Interlocked.Exchange(ref _owner, null)?.Release(State, global: true, scope: true, active: true);
    }

    internal sealed class ScopeState(string provider) : IDisposable
    {
        internal string Provider { get; } = provider;

        internal SemaphoreSlim Parallelism { get; } = new(3, 3);

        internal int References { get; set; }

        internal DateTime RetryAtUtc { get; set; }

        internal int ConsecutiveFailures { get; set; }

        internal int? LastStatus { get; set; }

        internal int? CooldownStatus { get; set; }

        internal long Requests { get; set; }

        internal long Successes { get; set; }

        internal long Failures { get; set; }

        internal long RateLimited { get; set; }

        public void Dispose() => Parallelism.Dispose();
    }

    internal sealed record CoordinatorStatistics(int ActiveRequests, int QueuedRequests, int ScopeEntries, long DeferredRequests, IReadOnlyList<ScopeStatistics> Scopes);

    internal sealed record ScopeStatistics(string Provider, string Scope, int References, DateTime RetryAtUtc, ScopeCounters Counters, int? LastStatus);

    internal sealed record ScopeCounters(long Requests, long Successes, long Failures, long RateLimited);
}
