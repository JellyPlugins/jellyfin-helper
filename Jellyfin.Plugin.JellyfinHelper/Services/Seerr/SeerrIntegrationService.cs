using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr;

/// <summary>
///     Provides integration with Jellyseerr/Overseerr/Seerr instances for request cleanup.
/// </summary>
public sealed class SeerrIntegrationService : ISeerrIntegrationService
{
    private static readonly JsonSerializerOptions JsonOptions = JsonDefaults.Options;

    /// <summary>
    ///     Number of requests to fetch per page from the Seerr API.
    /// </summary>
    internal const int PageSize = 50;

    private const string LogCategory = "SeerrCleanup";

    private const string UnknownTitle = "Unknown";
    private const int MetadataTimeoutSeconds = 30;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SeerrIntegrationService> _logger;
    private readonly IPluginLogService _pluginLog;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SeerrIntegrationService" /> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory for creating named HTTP clients.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger.</param>
    public SeerrIntegrationService(
        IHttpClientFactory httpClientFactory,
        IPluginLogService pluginLog,
        ILogger<SeerrIntegrationService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _pluginLog = pluginLog;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<(bool Success, string Message)> TestConnectionAsync(
        string baseUrl,
        string apiKey,
        bool skipCertificateValidation = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(apiKey);

        // Validate inputs before entering the catch-all try block so programming-error
        // exceptions (invalid key format) propagate instead of being swallowed as
        // connection failures.
        EnsureApiKeyHeaderSafe(apiKey);

        try
        {
            var (client, baseUri, key) = ValidateAndGetClient(baseUrl, apiKey, skipCertificateValidation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(MetadataTimeoutSeconds));
            using var req = BuildRequest(HttpMethod.Get, baseUri, "api/v1/settings/main", key);
            req.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, cancellationToken);
            using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);

            // A 3xx means the server wants a different URL (commonly a missing trailing slash, http->https,
            // or a canonical host). We intentionally do not follow redirects (SSRF/MITM hardening), so turn
            // the otherwise cryptic "HTTP 301" into actionable guidance instead of a generic failure.
            if (IsRedirect(response.StatusCode))
            {
                return (false, DescribeRedirect(response.StatusCode, response.Headers.Location, baseUri));
            }

            if (!response.IsSuccessStatusCode)
            {
                return (false, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            }

            var json = await HttpResponseReader.ReadLimitedAsync(response.Content, deadline.Token, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
            var settings = JsonSerializer.Deserialize<SeerrMainSettings>(json, JsonOptions);

            var title = !string.IsNullOrWhiteSpace(settings?.ApplicationTitle)
                ? settings.ApplicationTitle
                : "Seerr";

            if (skipCertificateValidation)
            {
                _pluginLog.LogWarning(LogCategory, "Seerr connection test OK, but TLS certificate validation is disabled.", null, _logger);
            }

            return (true, $"Connected to {title}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResponseTooLargeException ex)
        {
            _pluginLog.LogWarning(LogCategory, $"Seerr settings response exceeded the size limit: {ex.Message}", ex, _logger);
            return (false, "Connection failed: the Seerr response was too large.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException or UriFormatException or JsonException or ArgumentException or FormatException)
        {
            if (!skipCertificateValidation && HasCertificateError(ex))
            {
                return (false, "Connection failed: TLS certificate validation failed. If Seerr uses a private CA, self-signed, or IP certificate, enable 'Skip certificate validation' in Settings.");
            }

            return (false, $"Connection failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<SeerrCleanupResult> CleanupExpiredRequestsAsync(
        string baseUrl,
        string apiKey,
        int maxAgeDays,
        bool dryRun,
        bool skipCertificateValidation = false,
        CancellationToken cancellationToken = default)
    {
        if (maxAgeDays < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAgeDays), "maxAgeDays must be at least 1.");
        }

        var result = new SeerrCleanupResult { DryRun = dryRun };
        var cutoffDate = DateTimeOffset.UtcNow.AddDays(-maxAgeDays);

        HttpClient client;
        Uri baseUri;
        string key;
        try
        {
            (client, baseUri, key) = ValidateAndGetClient(baseUrl, apiKey, skipCertificateValidation);
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or FormatException)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Invalid Seerr configuration: {ex.Message}",
                ex,
                _logger);
            result.Failed = 1;
            return result;
        }

        // Phase 1: Paginate through all requests and collect expired ones
        var (expiredRequests, phaseOneFailed) = await CollectExpiredRequestsAsync(
            client,
            baseUri,
            key,
            cutoffDate,
            result,
            cancellationToken).ConfigureAwait(false);

        // Phase 2: skip deletion if Phase 1 did not complete cleanly
        if (phaseOneFailed)
        {
            _pluginLog.LogWarning(
                LogCategory,
                "Phase 1 pagination did not complete successfully; skipping deletion to avoid acting on an incomplete snapshot.",
                logger: _logger);
            return result;
        }

        var titleCache = new Dictionary<string, string>(StringComparer.Ordinal);

        var context = new SeerrExpiredRequestContext(client, baseUri, key, result);

        foreach (var request in expiredRequests)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var breakRequested = await ProcessExpiredRequestAsync(
                context,
                request,
                dryRun,
                titleCache,
                cancellationToken).ConfigureAwait(false);
            if (breakRequested)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>
    ///     Phase 1 of expired-request cleanup: paginates through all Seerr requests and collects the ones that are expired and deletable.
    /// </summary>
    /// <param name="client">The HTTP client to use.</param>
    /// <param name="baseUri">The validated Seerr base URI.</param>
    /// <param name="key">The validated API key.</param>
    /// <param name="cutoffDate">Requests created on or before this date are considered expired.</param>
    /// <param name="result">The running cleanup result to update with counters and failures.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The collected expired requests and whether Phase 1 failed.</returns>
    private async Task<(List<SeerrRequest> ExpiredRequests, bool PhaseOneFailed)> CollectExpiredRequestsAsync(
        HttpClient client,
        Uri baseUri,
        string key,
        DateTimeOffset cutoffDate,
        SeerrCleanupResult result,
        CancellationToken cancellationToken)
    {
        var expiredRequests = new List<SeerrRequest>();
        var skip = 0;
        var hasMore = false;
        var totalResults = 0;
        var phaseOneFailed = false;
        const int MaxPages = 200;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            var requestUrl = $"api/v1/request?take={PageSize}&skip={skip}&sort=added&filter=all";

            var (page, fetchFailed) = await FetchRequestPageAsync(
                client,
                baseUri,
                key,
                requestUrl,
                skip,
                result,
                cancellationToken).ConfigureAwait(false);
            if (fetchFailed)
            {
                phaseOneFailed = true;
                break;
            }

            if (page?.Results == null)
            {
                result.Failed++;
                phaseOneFailed = true;
                _pluginLog.LogWarning(
                    LogCategory,
                    $"Unexpected null response deserializing requests page (skip={skip})",
                    logger: _logger);
                break;
            }

            if (page.PageInfo == null)
            {
                result.Failed++;
                phaseOneFailed = true;
                _pluginLog.LogWarning(
                    LogCategory,
                    "Unexpected API response: missing pageInfo, aborting pagination",
                    logger: _logger);
                break;
            }

            if (page.Results.Count == 0)
            {
                hasMore = skip < Math.Max(totalResults, page.PageInfo.Results);
                break;
            }

            totalResults = page.PageInfo.Results;
            CollectExpiredPageRequests(page.Results, cutoffDate, result, expiredRequests);
            skip += PageSize;
            hasMore = skip < totalResults;
        }
        while (hasMore && (skip / PageSize) < MaxPages);

        if (hasMore && !phaseOneFailed)
        {
            result.Failed++;
            phaseOneFailed = true;
        }

        return (expiredRequests, phaseOneFailed);
    }

    /// <summary>
    ///     Separates item accounting from completion checks so incomplete passes retain their scan counts.
    /// </summary>
    private static void CollectExpiredPageRequests(
        List<SeerrRequest> requests,
        DateTimeOffset cutoffDate,
        SeerrCleanupResult result,
        List<SeerrRequest> expiredRequests)
    {
        foreach (var request in requests)
        {
            result.TotalChecked++;

            if (!IsExpiredAndDeletable(request, cutoffDate))
            {
                continue;
            }

            result.ExpiredFound++;
            expiredRequests.Add(request);
        }
    }

    /// <summary>
    ///     Processes a single expired request in Phase 2: validates its Id, resolves the media title, and either logs (dry run) or deletes it.
    /// </summary>
    private async Task<bool> ProcessExpiredRequestAsync(
        SeerrExpiredRequestContext context,
        SeerrRequest request,
        bool dryRun,
        Dictionary<string, string> titleCache,
        CancellationToken cancellationToken)
    {
        var result = context.Result;

        // Guard against invalid IDs from deserialization failures. request.Id == 0 (default int) when JSON deserialization returns no value, and api/v1/request/0 is a valid but entirely unintended Seerr endpoint.
        if (request.Id <= 0)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Skipping expired request with invalid Id={request.Id} — likely a deserialization issue.",
                logger: _logger);
            result.Failed++;
            return false;
        }

        // Guaranteed non-null: every item in expiredRequests passed the fail-closed age guard above.
        var createdAt = request.CreatedAt!.Value;

        var mediaTitle = await ResolveMediaTitleCachedAsync(context.Client, context.BaseUri, context.Key, request.Media, titleCache, cancellationToken).ConfigureAwait(false);
        var mediaInfo = request.Media != null
            ? $"\"{mediaTitle}\" ({request.Media.MediaType}, TMDB: {request.Media.TmdbId})"
            : $"request #{request.Id}";

        var ageDays = (DateTimeOffset.UtcNow - createdAt).Days;

        if (dryRun)
        {
            _pluginLog.LogInfo(
                LogCategory,
                $"[Dry Run] Would delete expired request #{request.Id} ({mediaInfo}), created {createdAt:O}, age {ageDays} days",
                _logger);
            return false;
        }

        return await DeleteExpiredRequestAsync(
            context,
            request,
            mediaInfo,
            createdAt,
            ageDays,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Issues the DELETE call for a single expired request and applies the inter-call delay.
    /// </summary>
    private async Task<bool> DeleteExpiredRequestAsync(
        SeerrExpiredRequestContext context,
        SeerrRequest request,
        string mediaInfo,
        DateTimeOffset createdAt,
        int ageDays,
        CancellationToken cancellationToken)
    {
        var client = context.Client;
        var result = context.Result;

        try
        {
            using var deleteReq = BuildRequest(HttpMethod.Delete, context.BaseUri, $"api/v1/request/{request.Id}", context.Key);
            using var deleteResponse = await client.SendAsync(deleteReq, cancellationToken).ConfigureAwait(false);

            if (deleteResponse.IsSuccessStatusCode)
            {
                result.Deleted++;
                _pluginLog.LogInfo(
                    LogCategory,
                    $"Deleted expired request #{request.Id} ({mediaInfo}), created {createdAt:O}, age {ageDays} days",
                    _logger);
            }
            else
            {
                result.Failed++;
                _pluginLog.LogWarning(
                    LogCategory,
                    $"Failed to delete request #{request.Id}: HTTP {(int)deleteResponse.StatusCode}",
                    logger: _logger);
            }
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            result.Failed++;
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to delete request #{request.Id}: timeout",
                ex,
                _logger);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            result.Failed++;
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to delete request #{request.Id}: {ex.Message}",
                ex,
                _logger);
        }

        // Small delay between DELETE calls to avoid overwhelming the Seerr API. Break on cancellation so the caller receives partial results with an accurate count rather than silently skipping remaining items without indication.
        try
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    ///     Determines whether a request is both genuinely expired (fail-closed age guard) and of a status that is safe to delete (allowlist of PENDING/DECLINED).
    /// </summary>
    private static bool IsExpiredAndDeletable(SeerrRequest request, DateTimeOffset cutoffDate)
    {
        // Fail CLOSED on unknown creation date: only delete when we have a genuinely parsed, non-default timestamp strictly older than the cutoff.
        var createdAt = request.CreatedAt;
        if (createdAt is null
            || createdAt.Value == default
            || createdAt.Value >= cutoffDate
            || createdAt.Value > DateTimeOffset.UtcNow)
        {
            return false;
        }

        // Allowlist, not denylist: only PENDING (1) and DECLINED (3) requests are ever safe to delete. A denylist ("skip 2/4/5") fails OPEN - a missing status field (deserializes to 0) or a future/unknown Seerr status code would fall through and be deleted.
        return request.Status is (1 or 3);
    }

    /// <summary>
    ///     Fetches and deserializes a single page of Seerr requests, applying the same failure logging and Failed accounting as before.
    /// </summary>
    private async Task<(SeerrRequestPage? Page, bool FetchFailed)> FetchRequestPageAsync(
        HttpClient client,
        Uri baseUri,
        string key,
        string requestUrl,
        int skip,
        SeerrCleanupResult result,
        CancellationToken cancellationToken)
    {
        SeerrRequestPage? page;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(MetadataTimeoutSeconds));
            using var pageReq = BuildRequest(HttpMethod.Get, baseUri, requestUrl, key);
            pageReq.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, cancellationToken);
            using var response = await client.SendAsync(pageReq, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            var json = await HttpResponseReader.ReadLimitedAsync(response.Content, deadline.Token, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
            page = JsonSerializer.Deserialize<SeerrRequestPage>(json, JsonOptions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            result.Failed++;
            _pluginLog.LogWarning(
                LogCategory,
                $"Timed out fetching requests page (skip={skip}): {ex.Message}",
                ex,
                _logger);
            return (null, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or ResponseTooLargeException)
        {
            result.Failed++;
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to fetch requests page (skip={skip}): {ex.Message}",
                ex,
                _logger);
            return (null, true);
        }

        return (page, false);
    }

    /// <summary>
    ///     Resolves the human-readable title for a media item, using a per-run cache to avoid redundant API calls when the same TMDB ID appears in multiple requests.
    /// </summary>
    /// <param name="client">The configured HTTP client.</param>
    /// <param name="baseUri">The normalised base URI of the Seerr instance.</param>
    /// <param name="apiKey">The API key used for per-request authentication.</param>
    /// <param name="media">The media info from the request (may be null).</param>
    /// <param name="titleCache">Cache mapping "mediaType:tmdbId" to resolved titles.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The resolved title, or "Unknown" if resolution fails.</returns>
    internal async Task<string> ResolveMediaTitleCachedAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        SeerrMedia? media,
        Dictionary<string, string> titleCache,
        CancellationToken cancellationToken)
    {
        if (media == null || media.TmdbId <= 0)
        {
            return UnknownTitle;
        }

        var cacheKey = $"{media.MediaType}:{media.TmdbId}";
        if (titleCache.TryGetValue(cacheKey, out var cachedTitle))
        {
            return cachedTitle;
        }

        var title = await ResolveMediaTitleAsync(client, baseUri, apiKey, media, cancellationToken).ConfigureAwait(false);
        titleCache[cacheKey] = title;
        return title;
    }

    /// <summary>
    ///     Resolves the human-readable title for a media item by querying the Seerr movie/TV detail endpoint.
    /// </summary>
    /// <param name="client">The configured HTTP client.</param>
    /// <param name="baseUri">The normalised base URI of the Seerr instance.</param>
    /// <param name="apiKey">The API key used for per-request authentication.</param>
    /// <param name="media">The media info from the request (may be null).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The resolved title, or "Unknown" if resolution fails.</returns>
    internal async Task<string> ResolveMediaTitleAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        SeerrMedia? media,
        CancellationToken cancellationToken)
    {
        if (media == null || media.TmdbId <= 0)
        {
            return UnknownTitle;
        }

        try
        {
            var endpoint = string.Equals(media.MediaType, "tv", StringComparison.OrdinalIgnoreCase)
                ? $"api/v1/tv/{media.TmdbId}"
                : $"api/v1/movie/{media.TmdbId}";

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(MetadataTimeoutSeconds));
            using var req = BuildRequest(HttpMethod.Get, baseUri, endpoint, apiKey);
            req.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, cancellationToken);
            using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return UnknownTitle;
            }

            var json = await HttpResponseReader.ReadLimitedAsync(response.Content, deadline.Token, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
            var details = JsonSerializer.Deserialize<SeerrMediaDetails>(json, JsonOptions);

            return details?.DisplayTitle ?? UnknownTitle;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException or JsonException or ResponseTooLargeException)
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Could not resolve title for TMDB {media.TmdbId}: {ex.Message}",
                _logger);
            return UnknownTitle;
        }
    }

    /// <summary>
    ///     Validates the base URL and API key, returning the factory-managed HTTP client and the normalised base URI.
    /// </summary>
    private (HttpClient Client, Uri BaseUri, string ApiKey) ValidateAndGetClient(string baseUrl, string apiKey, bool skipCertificateValidation = false)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var parsedBaseUrl) ||
            (parsedBaseUrl.Scheme != Uri.UriSchemeHttp && parsedBaseUrl.Scheme != Uri.UriSchemeHttps))
        {
            throw new UriFormatException("Invalid Seerr base URL.");
        }

        // Central SSRF guard: block cloud metadata endpoints on EVERY path that reaches the network, including the configuration-save path which calls TestConnectionAsync directly (bypassing the controller-level check).
        SsrfGuard.ThrowIfCloudMetadataHost(parsedBaseUrl.Host, nameof(baseUrl));

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("API key is required.", nameof(apiKey));
        }

        // Reject keys containing CR, LF, tab, or NUL to prevent header injection via TryAddWithoutValidation.
        EnsureApiKeyHeaderSafe(apiKey);

        var baseUri = ProviderUri.AsDirectory(parsedBaseUrl);
        // Do NOT dispose: IHttpClientFactory manages the underlying handler lifetime. The insecure
        // client is a separate named registration with identical hardening except validation.
        var client = _httpClientFactory.CreateClient(skipCertificateValidation ? "SeerrIntegrationInsecure" : "SeerrIntegration");
        return (client, baseUri, apiKey);
    }

    // Walks the exception chain for a TLS handshake failure (unknown issuer / PartialChain is the
    // reverse-proxy-with-private-CA case) so the test can point at the opt-out instead of a bare message.
    private static bool HasCertificateError(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }

    // True for the 3xx redirect range. We never auto-follow (SSRF/MITM hardening), so the connection test
    // treats a redirect as a URL-configuration hint rather than a success or an opaque failure.
    private static bool IsRedirect(HttpStatusCode status)
        => (int)status is >= 300 and <= 399;

    // Reject keys containing CR, LF, tab, or NUL before they reach TryAddWithoutValidation, where they would
    // otherwise enable header injection. Shared by the test and request-build paths.
    private static void EnsureApiKeyHeaderSafe(string apiKey)
    {
        if (apiKey.Contains('\r', StringComparison.Ordinal)
            || apiKey.Contains('\n', StringComparison.Ordinal)
            || apiKey.Contains('\t', StringComparison.Ordinal)
            || apiKey.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("API key must not contain CR, LF, tab, or NUL characters.", nameof(apiKey));
        }
    }

    // Builds the actionable redirect message, resolving a relative Location against the base and echoing a
    // credential-free label so the admin sees where the server wanted to send the request.
    private static string DescribeRedirect(HttpStatusCode status, Uri? location, Uri baseUri)
    {
        var suffix = string.Empty;
        if (location is not null)
        {
            var absolute = location.IsAbsoluteUri ? location.AbsoluteUri : new Uri(baseUri, location).AbsoluteUri;
            suffix = $" Suggested URL: {SsrfGuard.SafeEndpointLabel(absolute)}";
        }

        return $"The server redirected the request (HTTP {(int)status}). Check the Seerr URL, e.g. add a trailing slash or use https://.{suffix}";
    }

    /// <summary>
    ///     Builds an HttpRequestMessage for the given method and relative path, attaching the API key per-request so the shared factory-managed client is not mutated.
    /// </summary>
    private static HttpRequestMessage BuildRequest(HttpMethod method, Uri baseUri, string relPath, string apiKey)
    {
        var request = new HttpRequestMessage(method, new Uri(baseUri, relPath));
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    /// <summary>
    ///     Groups the connection details and shared result accumulator threaded through the Phase 2 expired-request processing helpers, keeping their parameter counts within bounds without changing behaviour.
    /// </summary>
    /// <param name="Client">The Seerr <see cref="HttpClient" />.</param>
    /// <param name="BaseUri">The normalized Seerr base URI.</param>
    /// <param name="Key">The Seerr API key attached per-request.</param>
    /// <param name="Result">The shared cleanup result accumulator.</param>
    private readonly record struct SeerrExpiredRequestContext(
        HttpClient Client,
        Uri BaseUri,
        string Key,
        SeerrCleanupResult Result);
}
