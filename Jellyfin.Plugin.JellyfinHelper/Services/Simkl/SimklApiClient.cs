using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     All SIMKL HTTP calls. SIMKL suspends client ids that call carelessly, so API calls run one at a time and
///     spaced out across all users, account and detail calls each in their own line so that a long library
///     download does not stall lookups. The instance must therefore be a singleton.
/// </summary>
public sealed class SimklApiClient : ISimklApiClient, IDisposable
{
    /// <summary>The named client for ordinary calls.</summary>
    internal const string ClientName = "Simkl";

    /// <summary>The named client for library and rating downloads, which can take minutes and be large.</summary>
    internal const string ImportClientName = "SimklImport";

    private const string LogSource = "Simkl";
    private const string CatalogScope = "catalog";
    private const string CdnScope = "cdn";

    private static readonly TimeSpan MinimumSpacing = TimeSpan.FromMilliseconds(110);

    // Slightly over the second the coordinator cools down for, so the retry is not refused locally.
    private static readonly TimeSpan RateLimitPause = TimeSpan.FromMilliseconds(1100);

    // Used when a daily limit comes without Retry-After.
    private static readonly TimeSpan DefaultDailyWait = TimeSpan.FromHours(1);

    // SIMKL answers 412 for a suspended client id or an active throttling block and says not to retry.
    private static readonly TimeSpan BlockedPause = TimeSpan.FromHours(1);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IPluginLogService _pluginLog;
    private readonly ILogger<SimklApiClient> _logger;
    private readonly TimeProvider _clock;
    private readonly Gate _accountGate;
    private readonly Gate _catalogGate;
    private long _apiBlockedUntilTicks;

    /// <summary>Initializes a new instance of the <see cref="SimklApiClient"/> class.</summary>
    /// <param name="httpClientFactory">Supplies the named SIMKL clients.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger. Never receives a token or a title.</param>
    /// <param name="timeProvider">Controls the waits; defaults to the system clock.</param>
    public SimklApiClient(
        IHttpClientFactory httpClientFactory,
        IPluginLogService pluginLog,
        ILogger<SimklApiClient> logger,
        TimeProvider? timeProvider = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = timeProvider ?? TimeProvider.System;
        _accountGate = new Gate(_clock);
        _catalogGate = new Gate(_clock);
    }

    /// <inheritdoc />
    public Task<SimklResult<SimklActivities>> GetActivitiesAsync(Guid userId, string token, CancellationToken ct)
        => SendAsync(Account(userId, token, "/sync/activities"), SimklJson.Activities, ct);

    /// <inheritdoc />
    public Task<SimklResult<SimklLibrary>> GetLibraryAsync(Guid userId, string token, SimklType type, string? status, CancellationToken ct)
    {
        var path = "/sync/all-items/" + type switch
        {
            SimklType.Movie => "movies",
            SimklType.Show => "shows",
            _ => "anime",
        };
        if (!string.IsNullOrEmpty(status))
        {
            path += "/" + Uri.EscapeDataString(status);
        }

        return SendAsync(Import(userId, token, path), SimklJson.LibraryOrNull, ct);
    }

    /// <inheritdoc />
    public Task<SimklResult<SimklLibrary>> GetLibraryChangesAsync(Guid userId, string token, string dateFrom, CancellationToken ct)
        => SendAsync(Import(userId, token, "/sync/all-items", DateFrom(dateFrom)), SimklJson.LibraryOrNull, ct);

    /// <inheritdoc />
    public Task<SimklResult<SimklLibrary>> GetLibraryIdsAsync(Guid userId, string token, CancellationToken ct)

        // A bare null is refused here: a wrong "empty" would read as every title having been removed.
        => SendAsync(Import(userId, token, "/sync/all-items", "extended=simkl_ids_only"), SimklJson.Library, ct);

    /// <inheritdoc />
    public Task<SimklResult<SimklLibrary>> GetRatingChangesAsync(Guid userId, string token, string dateFrom, CancellationToken ct)
        => SendAsync(Import(userId, token, "/sync/ratings", DateFrom(dateFrom)), SimklJson.LibraryOrNull, ct);

    /// <inheritdoc />
    public Task<SimklResult<long>> GetAccountIdAsync(Guid userId, string token, CancellationToken ct)
        => SendAsync(Account(userId, token, "/users/settings"), SimklJson.AccountId, ct);

    /// <inheritdoc />
    public Task<SimklResult<SimklDetail>> GetDetailAsync(SimklType type, long simklId, CancellationToken ct)
    {
        if (simklId <= 0)
        {
            return Task.FromResult(new SimklResult<SimklDetail>(SimklOutcome.Failed));
        }

        var segment = type switch
        {
            SimklType.Movie => "movies",
            SimklType.Show => "tv",
            _ => "anime",
        };
        var request = new ApiRequest(
            ClientName,
            Url(SimklApi.BaseUrl, string.Create(CultureInfo.InvariantCulture, $"/{segment}/{simklId}")),
            $"/{segment}/{{id}}", // The id would tell the log what someone watched.
            CatalogScope);
        return SendAsync(request, root => SimklJson.Detail(root, type), ct);
    }

    /// <inheritdoc />
    public Task<SimklResult<IReadOnlyList<SimklTrendingItem>>> GetTrendingAsync(SimklType type, string? etag, CancellationToken ct)
    {
        var path = "/discover/trending/" + type switch
        {
            SimklType.Movie => "movies",
            SimklType.Show => "tv",
            _ => "anime",
        } + "/week_100.json";
        var request = new ApiRequest(ClientName, Url(SimklApi.CdnBaseUrl, path), path, CdnScope, ETag: etag);
        return SendAsync(request, SimklJson.Trending, ct);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _accountGate.Dispose();
        _catalogGate.Dispose();
    }

    private static string DateFrom(string dateFrom) => "date_from=" + Uri.EscapeDataString(dateFrom);

    private static string Url(string baseUrl, string path, string? query = null)
        => $"{baseUrl}{path}?{(query is null ? string.Empty : query + "&")}client_id={OfficialSimklPluginReader.ClientId}"
            + $"&app-name={SimklApi.AppName}&app-version={Uri.EscapeDataString(SimklApi.AppVersion)}";

    // Token-carrying requests are built here only, always against the API host and never the CDN.
    private static ApiRequest Account(Guid userId, string token, string path, string? query = null)
        => new(ClientName, Url(SimklApi.BaseUrl, path, query), path, $"account:{userId:N}", token);

    private static ApiRequest Import(Guid userId, string token, string path, string? query = null)
        => Account(userId, token, path, query) with { Client = ImportClientName, MaxBytes = HttpResponseReader.CatalogMaxBytes };

    private async Task<SimklResult<T>> SendAsync<T>(ApiRequest request, Func<JsonElement, T> parse, CancellationToken ct)
    {
        var (result, burstLimited) = await SendOnceAsync(request, parse, ct).ConfigureAwait(false);
        if (!burstLimited)
        {
            return result;
        }

        // Waited outside the gate, so other calls are not held up.
        await Task.Delay(RateLimitPause, _clock, ct).ConfigureAwait(false);
        (result, _) = await SendOnceAsync(request, parse, ct).ConfigureAwait(false);
        return result;
    }

    private Task<(SimklResult<T> Result, bool BurstLimited)> SendOnceAsync<T>(
        ApiRequest request,
        Func<JsonElement, T> parse,
        CancellationToken ct)
    {
        // Public CDN files are not API calls and take no turn.
        if (request.Scope == CdnScope)
        {
            return ExchangeAsync(request, parse, ct);
        }

        var gate = request.Token is null ? _catalogGate : _accountGate;
        return gate.RunAsync(() => ExchangeUnlessBlockedAsync(request, parse, ct), ct);
    }

    // Checked inside the gate, so a call queued behind a 412 is stopped too.
    private async Task<(SimklResult<T> Result, bool BurstLimited)> ExchangeUnlessBlockedAsync<T>(
        ApiRequest request,
        Func<JsonElement, T> parse,
        CancellationToken ct)
    {
        if (Interlocked.Read(ref _apiBlockedUntilTicks) - _clock.GetUtcNow().UtcTicks is var remaining and > 0)
        {
            return (new SimklResult<T>(SimklOutcome.Failed, RetryAfter: TimeSpan.FromTicks(remaining)), false);
        }

        return await ExchangeAsync(request, parse, ct).ConfigureAwait(false);
    }

    private void BlockApiCalls()
    {
        var now = _clock.GetUtcNow();
        if (Interlocked.Exchange(ref _apiBlockedUntilTicks, (now + BlockedPause).UtcTicks) <= now.UtcTicks)
        {
            Warn("SIMKL refused a request (HTTP 412); pausing all SIMKL API calls for one hour.");
        }
    }

    private async Task<(SimklResult<T> Result, bool BurstLimited)> ExchangeAsync<T>(
        ApiRequest request,
        Func<JsonElement, T> parse,
        CancellationToken ct)
    {
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, request.Url);
            message.Options.Set(ProviderRequestCoordinator.ScopeDiscriminatorKey, request.Scope);
            message.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, ct);
            if (request.Token is not null)
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.Token);
            }

            if (request.ETag is not null)
            {
                message.Headers.TryAddWithoutValidation("If-None-Match", request.ETag);
            }

            var client = _httpClientFactory.CreateClient(request.Client);
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var etag = response.Headers.ETag?.ToString();
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return (new SimklResult<T>(SimklOutcome.NotModified, ETag: etag ?? request.ETag), false);
            }

            if (response.IsSuccessStatusCode)
            {
                var root = await HttpResponseReader
                    .ReadJsonAsync<JsonElement>(response.Content, JsonSerializerOptions.Default, ct, request.MaxBytes)
                    .ConfigureAwait(false);
                return (new SimklResult<T>(SimklOutcome.Ok, parse(root), ETag: etag), false);
            }

            if (response.StatusCode == HttpStatusCode.PreconditionFailed && request.Scope != CdnScope)
            {
                BlockApiCalls();
                return (new SimklResult<T>(SimklOutcome.Failed, RetryAfter: BlockedPause), false);
            }

            Warn($"SIMKL request {request.LogPath} failed: HTTP {(int)response.StatusCode}.");
            return await FailureAsync<T>(response, ct).ConfigureAwait(false);
        }
        catch (ProviderDeferredException deferred)
        {
            // The shared cooldown refused the call; nothing was sent.
            return (new SimklResult<T>(SimklOutcome.Failed, RetryAfter: deferred.RetryAfter), false);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            ct.ThrowIfCancellationRequested();

            // The exception is not logged: its message can quote a header or the response.
            Warn($"SIMKL request {request.LogPath} failed: {ex.GetType().Name}.");
            return (new SimklResult<T>(SimklOutcome.Failed), false);
        }
    }

    private async Task<(SimklResult<T> Result, bool BurstLimited)> FailureAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return (new SimklResult<T>(SimklOutcome.Unauthorized), false);
        }

        if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.TooManyRequests))
        {
            return (new SimklResult<T>(SimklOutcome.Failed), false);
        }

        var header = response.Headers.RetryAfter;
        var retryAfter = header?.Delta ?? (header?.Date is { } date ? date - _clock.GetUtcNow() : null);
        if (retryAfter <= TimeSpan.Zero)
        {
            retryAfter = null;
        }

        var error = SimklRateLimitHandler.ParseError(
            await HttpResponseReader.ReadLimitedAsync(response.Content, ct, SimklRateLimitHandler.MaxErrorBytes).ConfigureAwait(false));
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            return (new SimklResult<T>(error == "max_items" ? SimklOutcome.TooLarge : SimklOutcome.Failed), false);
        }

        return error switch
        {
            "user_limit_exceeded" or "app_limit_exceeded"
                => (new SimklResult<T>(SimklOutcome.DailyLimit, RetryAfter: retryAfter ?? DefaultDailyWait), false),
            _ => (new SimklResult<T>(SimklOutcome.Failed, RetryAfter: retryAfter), error == "rate_limit"),
        };
    }

    private void Warn(string message) => _pluginLog.LogWarning(LogSource, message, logger: _logger);

    // One call at a time, the next one starting no sooner than the minimum spacing after the last one ended.
    private sealed class Gate(TimeProvider clock) : IDisposable
    {
        private readonly SemaphoreSlim _turn = new(1, 1);
        private long? _lastEnd;

        public async Task<T> RunAsync<T>(Func<Task<T>> call, CancellationToken ct)
        {
            await _turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_lastEnd is { } last && MinimumSpacing - clock.GetElapsedTime(last) is var wait && wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, clock, ct).ConfigureAwait(false);
                }

                return await call().ConfigureAwait(false);
            }
            finally
            {
                // Measured from the end: queueing and connecting can put the real send long after the call began.
                _lastEnd = clock.GetTimestamp();
                _turn.Release();
            }
        }

        public void Dispose() => _turn.Dispose();
    }

    private sealed record ApiRequest(
        string Client,
        string Url,
        string LogPath,
        string Scope,
        string? Token = null,
        long MaxBytes = HttpResponseReader.MetadataMaxBytes,
        string? ETag = null)
    {
        // The generated text would include the token.
        public override string ToString() => LogPath;
    }
}
