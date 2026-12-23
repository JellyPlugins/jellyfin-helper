using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>
///     User-facing API controller for Seerr Discovery. Does NOT require admin elevation - any authenticated Jellyfin user can access these endpoints (gated by the DiscoveryUserAccessEnabled configuration toggle).
/// </summary>
[ApiController]
[Authorize]
[Route("JellyfinHelper/Discovery/My")]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
public sealed class UserDiscoveryController : ControllerBase
{
    private const string DiscoveryAccessDisabledMessage = "Discovery user access is disabled by the administrator.";
    private const string TraktDisabledMessage = "Trakt is not enabled by the administrator.";
    private const string SimklDisabledMessage = "SIMKL is not enabled by the administrator.";
    private const string MovieMediaType = "movie";
    private const string RadarrServiceType = "radarr";
    private const string ActionDeliveryUnavailableMessage = "No matching recent discovery delivery for this action.";
    // Six complete visible responses retain the previous 60-card budget without merging generations or tabs.
    private const int MaxRecentDeliveries = 6;
    private static readonly TimeSpan RequestRateLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Minimum interval between out-of-band request reconciliations for a single user on the view-load path. Matches the Seerr user-roster cache TTL, below which a re-fetch cannot surface fresher data.
    /// </summary>
    private static readonly TimeSpan ReconcileTtl = TimeSpan.FromMinutes(5);

    // Guards the rate-limit check-and-update so it is atomic. The controller is instantiated per request, so an instance lock would not serialize concurrent requests; a shared static lock does.
    private static readonly object RateLimitGate = new();

    // Generation counter folded into every rate-limit cache key.
    private static long _rateLimitGeneration;

    private readonly IMemoryCache _memoryCache;
    private readonly DiscoveryCacheService _cache;
    private readonly ISeerrDiscoveryService _discovery;
    private readonly IDiscoveryFeedbackStore _feedbackStore;
    private readonly IPluginConfigurationService _configurationService;
    private readonly ITraktDiscoveryService _traktDiscovery;
    private readonly Services.Trakt.External.IOfficialTraktPluginReader _officialTraktPlugin;
    private readonly ISimklDiscoveryService _simklDiscovery;
    private readonly ISimklHistorySyncService _simklHistorySync;
    private readonly Services.Simkl.External.IOfficialSimklPluginReader _officialSimklPlugin;
    private readonly ISimklHistoryStore _simklHistories;
    private readonly ILogger<UserDiscoveryController> _logger;

    /// <summary>
    ///     Initializes a new instance of the <see cref="UserDiscoveryController"/> class.
    /// </summary>
    /// <param name="cache">The discovery cache service.</param>
    /// <param name="discovery">The discovery service.</param>
    /// <param name="feedbackStore">The discovery feedback store for training data collection.</param>
    /// <param name="configurationService">The plugin configuration service.</param>
    /// <param name="memoryCache">The memory cache used for per-user rate limiting.</param>
    /// <param name="traktDiscovery">The Trakt discovery service (personal + trending).</param>
    /// <param name="officialTraktPlugin">Reader reporting whether the official Trakt plugin can source Trakt.</param>
    /// <param name="simklDiscovery">The SIMKL discovery service (personal + trending).</param>
    /// <param name="simklHistorySync">Keeps the saved SIMKL histories up to date.</param>
    /// <param name="officialSimklPlugin">Reader reporting whether the official SIMKL plugin can source SIMKL.</param>
    /// <param name="simklHistories">The saved SIMKL histories.</param>
    /// <param name="logger">The logger instance.</param>
    public UserDiscoveryController(
        DiscoveryCacheService cache,
        ISeerrDiscoveryService discovery,
        IDiscoveryFeedbackStore feedbackStore,
        IPluginConfigurationService configurationService,
        IMemoryCache memoryCache,
        ITraktDiscoveryService traktDiscovery,
        Services.Trakt.External.IOfficialTraktPluginReader officialTraktPlugin,
        ISimklDiscoveryService simklDiscovery,
        ISimklHistorySyncService simklHistorySync,
        Services.Simkl.External.IOfficialSimklPluginReader officialSimklPlugin,
        ISimklHistoryStore simklHistories,
        ILogger<UserDiscoveryController> logger)
    {
        _cache = cache;
        _discovery = discovery;
        _feedbackStore = feedbackStore;
        _configurationService = configurationService;
        _memoryCache = memoryCache;
        _traktDiscovery = traktDiscovery;
        _officialTraktPlugin = officialTraktPlugin;
        _simklDiscovery = simklDiscovery;
        _simklHistorySync = simklHistorySync;
        _officialSimklPlugin = officialSimklPlugin;
        _simklHistories = simklHistories;
        _logger = logger;
    }

    /// <summary>
    ///     Returns the cached discovery recommendations for the currently authenticated user.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the reconciliation fetch.</param>
    /// <returns>The discovery result for the current user, or null if not available.</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<DiscoveryResult?>> GetMyDiscoveryResults(CancellationToken cancellationToken)
    {
        if (!IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = DiscoveryAccessDisabledMessage });
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        var currentUserId = userId.Value;

        // Fold in any out-of-band Seerr requests before reading the pool so an item the user
        // already requested elsewhere leaves the view and the next backfill item takes its slot.
        await MaybeReconcileAsync(currentUserId, cancellationToken).ConfigureAwait(false);

        // Read the persisted pool without the request token: reconcile above already absorbs a
        // client disconnect, and this endpoint's contract is to still render the cached view rather
        // than fail it. The read only touches the in-memory cache after the first load, so it is cheap.
        var results = await _cache.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        var userResult = results.FirstOrDefault(r => r.UserId.Equals(currentUserId));
        if (userResult == null)
        {
            return Ok(null);
        }

        // Exclusion membership is the complete current pool, not only its ten delivered cards.
        var ownPoolKeys = userResult.Recommendations.Select(DiscoveryItemKey)
            .Select(key => string.Create(CultureInfo.InvariantCulture, $"{key.MediaType}-{key.TmdbId}")).Distinct().ToArray();
        var originalPool = userResult;
        var filtered = _discovery.FilterConsumedItems(currentUserId, originalPool);
        if (!originalPool.RefreshDeferred && originalPool.Recommendations.Count > 0
            && filtered is { RefreshDeferred: true, Recommendations.Count: 0 })
        {
            // A concurrent feedback handoff may settle immediately. Revalidate the full
            // original pool once, never substitute its unchecked cards for a held view.
            filtered = _discovery.FilterConsumedItems(currentUserId, originalPool);
        }

        userResult = filtered ?? new DiscoveryResult { UserId = currentUserId, GeneratedAt = originalPool.GeneratedAt, RefreshDeferred = true };

        // Filter persisted pool: exclude dismissed/requested, serve next N. Normalize MediaType
        // like DiscoveryFeedbackStore does so matching is case-insensitive.
        var excluded = BuildExcludedItemKeys(currentUserId);
        var visible = userResult.Recommendations
            .Where(r =>
            {
                var normalizedMediaType = string.IsNullOrWhiteSpace(r.MediaType)
                    ? MovieMediaType
                    : r.MediaType.Trim().ToLowerInvariant();
                return !r.AlreadyRequested && !excluded.Contains((r.TmdbId, normalizedMediaType));
            })
            .Take(_discovery.MaxVisiblePerUser)
            .ToList();

        var response = new DiscoveryResult
        {
            UserId = userResult.UserId,
            UserName = userResult.UserName,
            Recommendations = visible,
            GeneratedAt = userResult.GeneratedAt,
            RefreshDeferred = userResult.RefreshDeferred,
            OwnPoolItemKeys = ownPoolKeys
        };
        return Ok(RememberDelivered(currentUserId, response));
    }

    /// <summary>Records real card visibility without accepting client-supplied scores or other users' candidates.</summary>
    /// <param name="dto">The visible card ids.</param>
    /// <returns>No content on success, or a validation/access/persistence error.</returns>
    [HttpPost("Impressions")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult RecordImpressions([FromBody] DiscoveryImpressionsDto dto)
    {
        if (!IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = DiscoveryAccessDisabledMessage });
        }

        var userId = GetCurrentUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        if (dto?.Items is null || !dto.DeliveryId.HasValue || dto.DeliveryId.Value == Guid.Empty || dto.Items.Count is < 1 or > 20
            || dto.Items.Any(item => item is null || item.TmdbId <= 0 || item.MediaType is not ("movie" or "tv")))
        {
            return BadRequest(new RequestResult { Success = false, Message = "Invalid impression identifiers." });
        }

        var config = _configurationService.GetConfiguration();
        if (config.RecommendationsTaskMode != Configuration.TaskMode.Activate)
        {
            return Ok(new RequestResult { Success = false, Message = "Recommendation feedback is inactive." });
        }

        var trusted = new List<DiscoveryRecommendation>();
        DateTime generatedAt;
        lock (RateLimitGate)
        {
            if (!_memoryCache.TryGetValue<Dictionary<Guid, DeliveredBatch>>(DeliveryKey(userId.Value), out var delivered)
                || delivered is null || !delivered.TryGetValue(dto.DeliveryId.Value, out var batch)
                || DateTime.UtcNow - batch.DeliveredAtUtc > ReconcileTtl)
            {
                return BadRequest(new RequestResult { Success = false, Message = "No matching recent discovery delivery." });
            }

            generatedAt = batch.GeneratedAtUtc;
            foreach (var item in dto.Items.DistinctBy(item => (item.TmdbId, item.MediaType)))
            {
                if (!batch.Items.TryGetValue((item.TmdbId, item.MediaType), out var candidate))
                {
                    return BadRequest(new RequestResult { Success = false, Message = "Only recently delivered own candidates can be confirmed." });
                }

                trusted.Add(candidate.Clone());
            }
        }

        try
        {
            _feedbackStore.RecordImpressions(userId.Value, trusted, generatedAt);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            LogFeedbackFailure("Could not persist discovery impressions", ex.HResult);
            return StatusCode(503, new RequestResult { Success = false, Message = "Feedback persistence is temporarily unavailable. Admitted original evidence is retained by server recovery; expired delivery tokens cannot be resubmitted." });
        }

        return NoContent();
    }

    private DiscoveryResult? RememberDelivered(Guid userId, DiscoveryResult? result)
    {
        if (result is null || result.UserId != userId || (result.RefreshDeferred && result.Recommendations.Count == 0))
        {
            return result;
        }

        // The response and retained evidence are detached from each other and from service caches.
        // Even identical generation timestamps (different sources) receive distinct delivery ids.
        var response = result.Clone();
        response.DeliveryId = Guid.NewGuid();
        lock (RateLimitGate)
        {
            var key = DeliveryKey(userId);
            _memoryCache.TryGetValue<Dictionary<Guid, DeliveredBatch>>(key, out var previous);
            var now = DateTime.UtcNow;
            response.DeliveryExpiresAtUtc = now.Add(ReconcileTtl);
            var current = previous?.Where(pair => now - pair.Value.DeliveredAtUtc <= ReconcileTtl).ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
            var items = new Dictionary<(int, string), DiscoveryRecommendation>();
            foreach (var copy in response.Recommendations.Take(_discovery.MaxVisiblePerUser).Select(item => item.Clone()))
            {
                var mediaType = string.IsNullOrWhiteSpace(copy.MediaType) ? MovieMediaType : copy.MediaType.Trim().ToLowerInvariant();
                items[(copy.TmdbId, mediaType)] = copy;
            }

            foreach (var item in response.Recommendations)
            {
                item.ScoringFeatures = null;
            }

            while (current.Count >= MaxRecentDeliveries)
            {
                current.Remove(current.MinBy(pair => pair.Value.DeliveredAtUtc).Key);
            }

            current[response.DeliveryId.Value] = new DeliveredBatch(items, response.GeneratedAt, now);
            _memoryCache.Set(key, current, ReconcileTtl);
        }

        return response;
    }

    private static string DeliveryKey(Guid userId) => $"JellyfinHelper:discovery:delivery:{_rateLimitGeneration}:{userId:N}";

    /// <summary>Captures action evidence before any provider round-trip; invalid supplied tokens never fall back to a newer pool.</summary>
    private bool TryResolveActionDelivery(Guid userId, Guid? deliveryId, int tmdbId, string mediaType, out DeliveredCandidate? delivery)
    {
        delivery = null;
        if (!deliveryId.HasValue)
        {
            return true; // Compatible non-card requests have no confirmed feature evidence.
        }

        lock (RateLimitGate)
        {
            if (deliveryId.Value == Guid.Empty
                || !_memoryCache.TryGetValue<Dictionary<Guid, DeliveredBatch>>(DeliveryKey(userId), out var batches)
                || batches is null || !batches.TryGetValue(deliveryId.Value, out var batch)
                || DateTime.UtcNow - batch.DeliveredAtUtc > ReconcileTtl
                || !batch.Items.TryGetValue((tmdbId, mediaType), out var candidate))
            {
                return false;
            }

            delivery = new DeliveredCandidate(candidate.Clone(), batch.GeneratedAtUtc);
            return true;
        }
    }

    /// <summary>
    ///     Runs discovery reconciliation for the user at most once per <see cref="ReconcileTtl"/> window. The reconciliation itself is fail-safe; this wrapper additionally guarantees a reconciliation failure never breaks the view render.
    /// </summary>
    /// <param name="userId">The current Jellyfin user id.</param>
    /// <param name="cancellationToken">Cancellation token forwarded to the Seerr fetch.</param>
    /// <returns>A task that completes once the (possibly skipped) reconciliation has finished.</returns>
    private async Task MaybeReconcileAsync(Guid userId, CancellationToken cancellationToken)
    {
        // Claim the per-user window under the shared lock BEFORE the async fetch so concurrent
        // view loads for the same user do not each trigger a Seerr round-trip.
        lock (RateLimitGate)
        {
            var key = BuildReconcileKey(userId);
            if (_memoryCache.TryGetValue(key, out _))
            {
                return;
            }

            _memoryCache.Set(key, true, ReconcileTtl);
        }

        try
        {
            await _discovery.ReconcileRequestedItemsAsync(userId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected mid-reconcile; nothing to render, propagation is harmless here
            // but we swallow to keep the endpoint's contract (never fail on reconcile) uniform.
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            LogFeedbackFailure("Reconciliation failed; serving the cached view unchanged", ex.HResult);
        }
    }

    /// <summary>
    ///     Evaluates the current user's request permissions for a given service type and media type.
    /// </summary>
    /// <param name="serviceType">"radarr" or "sonarr".</param>
    /// <param name="mediaType">"movie" or "tv".</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A permission result indicating what the user can do and which profiles are available.</returns>
    [HttpGet("RequestPermissions/{serviceType}")]
    [ProducesResponseType(typeof(UserRequestPermissionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<UserRequestPermissionResult>> GetMyRequestPermissions(
        [RegularExpression(@"^(radarr|sonarr)$", ErrorMessage = "serviceType must be 'radarr' or 'sonarr'.")] string serviceType,
        [FromQuery] string mediaType,
        CancellationToken cancellationToken)
    {
        if (!IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = DiscoveryAccessDisabledMessage });
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        var currentUserId = userId.Value;
        serviceType = serviceType?.Trim().ToLowerInvariant() ?? string.Empty;
        mediaType = mediaType?.Trim().ToLowerInvariant() ?? string.Empty;

        if (serviceType is not (RadarrServiceType or "sonarr"))
        {
            return BadRequest(new RequestResult { Success = false, Message = "serviceType must be 'radarr' or 'sonarr'." });
        }

        if (mediaType is not (MovieMediaType or "tv"))
        {
            return BadRequest(new RequestResult { Success = false, Message = "mediaType must be 'movie' or 'tv'." });
        }

        var result = await _discovery.GetUserRequestPermissionsAsync(
            currentUserId, mediaType, serviceType, cancellationToken).ConfigureAwait(false);

        return Ok(result);
    }

    /// <summary>
    ///     Returns the configured Radarr or Sonarr service info from Seerr.
    /// </summary>
    /// <param name="serviceType">"radarr" or "sonarr".</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A list of configured services with profiles.</returns>
    [HttpGet("Services/{serviceType}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IReadOnlyList<SeerrServiceInfo>>> GetMyServiceInfo(
        [RegularExpression(@"^(radarr|sonarr)$", ErrorMessage = "serviceType must be 'radarr' or 'sonarr'.")] string serviceType,
        CancellationToken cancellationToken)
    {
        if (!IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = DiscoveryAccessDisabledMessage });
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        serviceType = serviceType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (serviceType is not (RadarrServiceType or "sonarr"))
        {
            return BadRequest(new RequestResult { Success = false, Message = "serviceType must be 'radarr' or 'sonarr'." });
        }

        // Only expose service infrastructure to users who actually have request permission. Prevents information disclosure of Radarr/Sonarr server names, paths, and profiles to users without the Seerr REQUEST permission.
        var mediaType = serviceType == RadarrServiceType ? MovieMediaType : "tv";
        var permissions = await _discovery.GetUserRequestPermissionsAsync(
            userId.Value, mediaType, serviceType, cancellationToken).ConfigureAwait(false);
        if (!permissions.CanRequest)
        {
            // Distinguish transient upstream failures (Seerr temporarily unavailable) from genuine permission denials.
            if (permissions.IsTransient)
            {
                return StatusCode(503, new RequestResult
                {
                    Success = false,
                    Message = permissions.DeniedReason ?? "Could not verify your Seerr account. Please try again."
                });
            }

            return Ok(Array.Empty<SeerrServiceInfo>());
        }

        // GetUserRequestPermissionsAsync already evaluated CanSelectQualityProfile and built the allowed profiles list from GetServiceInfoAsync internally.
        if (permissions.Profiles.Count == 0)
        {
            return Ok(Array.Empty<SeerrServiceInfo>());
        }

        // Reconstruct the filtered service info directly from the permissions result to avoid a redundant second GetServiceInfoAsync HTTP round-trip to Seerr.
        var filteredServices = BuildServiceInfoFromProfiles(permissions.Profiles);
        return Ok(filteredServices);
    }

    /// <summary>
    ///     Returns the external link configuration (Seerr base URL) for constructing
    ///     deep links to TMDB and Seerr from the discovery UI.
    /// </summary>
    /// <returns>An object containing the Seerr base URL.</returns>
    [HttpGet("ExternalLinks")]
    [ProducesResponseType(typeof(SeerrUrlResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult GetExternalLinksConfig()
    {
        if (!IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = DiscoveryAccessDisabledMessage });
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        var config = _configurationService.GetConfiguration();
        var seerrUrl = config.SeerrUrl?.Trim().TrimEnd('/') ?? string.Empty;

        return Ok(new SeerrUrlResponse { SeerrUrl = seerrUrl });
    }

    /// <summary>
    ///     Serves the client scripts as one embedded resource response.
    /// </summary>
    /// <remarks>
    ///     AllowAnonymous is required because the script tag in index.html loads before Jellyfin's authentication context is established.
    ///     The lifecycle is initialized before the tab registry and Discovery subscribe to host changes.
    /// </remarks>
    /// <returns>The shared UI primitives, client lifecycle, native tab registry, and Discovery script content.</returns>
    [HttpGet("script")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetScript()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var buffer = new MemoryStream();
        foreach (var name in new[] { "ui-primitives.js", "client-lifecycle.js", "native-tabs.js", "discovery-sidebar.js" })
        {
            var stream = assembly.GetManifestResourceStream($"Jellyfin.Plugin.JellyfinHelper.js.{name}");
            if (stream is null)
            {
                _logger.LogWarning("[Discovery] Embedded resource '{Name}' could not be loaded. Verify the resource is configured in .csproj with the correct LogicalName", name);
                buffer.Dispose();
                return NotFound();
            }

            using (stream)
            {
                stream.CopyTo(buffer);
            }

            buffer.WriteByte((byte)'\n');
        }

        buffer.Position = 0;
        Response.Headers.CacheControl = "no-cache";
        return new FileStreamResult(buffer, "text/javascript");
    }

    /// <summary>
    ///     Submits a media request to the configured Seerr instance on behalf of the current user.
    /// </summary>
    /// <param name="dto">The request data.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result indicating success or failure.</returns>
    [HttpPost("Request")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<RequestResult>> SubmitMyRequest(
        [FromBody] DiscoveryRequestDto dto,
        CancellationToken cancellationToken)
    {
        if (!IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = DiscoveryAccessDisabledMessage });
        }

        ArgumentNullException.ThrowIfNull(dto);

        var jellyfinUserId = GetCurrentUserId();
        if (!jellyfinUserId.HasValue)
        {
            return Unauthorized();
        }

        var currentJellyfinUserId = jellyfinUserId.Value;
        var mediaType = dto.MediaType.Trim().ToLowerInvariant();
        if (!TryResolveActionDelivery(currentJellyfinUserId, dto.DeliveryId, dto.TmdbId, mediaType, out var delivery))
        {
            return BadRequest(new RequestResult { Success = false, Message = ActionDeliveryUnavailableMessage });
        }

        var requestScope = SeerrDiscoveryService.RequestSourceScope(Plugin.Instance?.Configuration);
        // Normalize RootFolder: trim whitespace and coalesce whitespace-only to null
        // so whitespace-only strings are not forwarded as meaningless overrides to Seerr.
        var rootFolder = string.IsNullOrWhiteSpace(dto.RootFolder) ? null : dto.RootFolder.Trim();

        // Per-user rate limit: prevent a single user from flooding Seerr with requests. IMemoryCache auto-evicts entries after RequestRateLimit, so no manual sweep is needed and the dictionary cannot grow unbounded across plugin restarts.
        if (CheckRateLimit(currentJellyfinUserId, out var retryAfterSeconds))
        {
            Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status429TooManyRequests, new RequestResult
            {
                Success = false,
                Message = "Too many requests. Please wait before submitting another request."
            });
        }

        var serviceType = mediaType == MovieMediaType ? RadarrServiceType : "sonarr";
        var permissions = await _discovery.GetUserRequestPermissionsAsync(
            currentJellyfinUserId, mediaType, serviceType, cancellationToken).ConfigureAwait(false);

        if (!permissions.CanRequest)
        {
            // Use 503 for transient upstream failures (e.g., Seerr temporarily unavailable)
            // so the client knows to retry, and 403 for genuine permission denials.
            var statusCode = permissions.IsTransient ? 503 : 403;
            return StatusCode(statusCode, new RequestResult
            {
                Success = false,
                Message = permissions.DeniedReason ?? "You do not have permission to submit requests."
            });
        }

        var seerrUserId = await _discovery.ResolveSeerrUserIdAsync(
            currentJellyfinUserId, cancellationToken).ConfigureAwait(false);

        if (seerrUserId == null)
        {
            // GetUserRequestPermissionsAsync already confirmed the user exists in Seerr.
            return StatusCode(502, new RequestResult
            {
                Success = false,
                Message = "Could not verify your Seerr account. Please try again."
            });
        }

        var overrideError = ValidateProfileOverride(dto, permissions, rootFolder);
        if (overrideError != null)
        {
            return overrideError;
        }

        var certification = _discovery is SeerrDiscoveryService native
            ? await native.CaptureRequestCertificationAsync(currentJellyfinUserId, dto.TmdbId, mediaType, cancellationToken).ConfigureAwait(false)
            : null;
        var certificationError = certification is null
            ? await ValidateRequestCertificationAsync(currentJellyfinUserId, dto.TmdbId, mediaType, cancellationToken).ConfigureAwait(false)
            : RequestCertificationError(certification.Allowed, certification.Verified);
        if (certificationError is not null)
        {
            return certificationError;
        }

        var submission = new SeerrDiscoveryService.CapturedSubmission(dto.TmdbId, mediaType, seerrUserId, dto.ServerId, dto.ProfileId, rootFolder, requestScope)
        {
            Certification = certification
        };
        return await SubmitValidatedRequestAsync(submission, currentJellyfinUserId, delivery, dto, cancellationToken).ConfigureAwait(false);
    }

    private (DiscoveryFeedbackStore.PreparedRequest? Prepared, ObjectResult? Error) PrepareOriginalRequest(Guid user, DeliveredCandidate? delivery, string? scope)
    {
        if (_feedbackStore is not DiscoveryFeedbackStore durable || delivery is null)
        {
            return (null, null);
        }

        try
        {
            if (scope is null || scope != SeerrDiscoveryService.RequestSourceScope(Plugin.Instance?.Configuration))
            {
                return (null, StatusCode(503, new RequestResult { Success = false, Message = "Seerr configuration changed while request permissions were being verified. Please retry." }));
            }

            return (durable.PrepareRequestedCard(user, delivery.Item, delivery.GeneratedAtUtc, scope), null);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            LogFeedbackFailure("Original request evidence admission failed before Seerr submission", exception.HResult);
            return (null, StatusCode(503, new RequestResult { Success = false, Message = "Original request evidence could not be retained. No Seerr request was submitted; please retry." }));
        }
    }

    private async Task<ActionResult<RequestResult>> SubmitValidatedRequestAsync(SeerrDiscoveryService.CapturedSubmission submission, Guid user, DeliveredCandidate? delivery, DiscoveryRequestDto dto, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var admission = PrepareOriginalRequest(user, delivery, submission.SourceScope);
        if (admission.Error is not null)
        {
            return admission.Error;
        }

        SeerrRequestResult? result = null;
        ObjectResult? localAdmissionError = null;
        var sendStarted = false;
        SeerrRequestResult? CheckAdmission()
        {
            localAdmissionError = ValidateSubmissionAdmission(submission, user);
            return localAdmissionError is null ? null : new SeerrRequestResult(false, ((RequestResult)localAdmissionError.Value!).Message);
        }

        void BeforeSend()
        {
            if (admission.Prepared is { } prepared)
            {
                ((DiscoveryFeedbackStore)_feedbackStore).MarkPreparedSubmission(prepared);
            }
        }

        try
        {
            if (_discovery is SeerrDiscoveryService native)
            {
                result = await native.SubmitCapturedRequestAsync(submission with { CheckAdmission = CheckAdmission, BeforeSend = BeforeSend, SendStarted = () => sendStarted = true }, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // A custom submitter exposes no POST boundary. Preserve possible
                // acceptance once its call begins rather than inventing no-send proof.
                result = CheckAdmission();
                if (result is null)
                {
                    BeforeSend();
                    sendStarted = true;
                    result = await _discovery.SubmitRequestAsync(submission.TmdbId, submission.MediaType, submission.SeerrUserId, submission.ServerId, submission.ProfileId, submission.RootFolder, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!result.Success)
            {
                RetireUnacceptedRequest(admission.Prepared, result);
                if (localAdmissionError is not null)
                {
                    return localAdmissionError;
                }

                return StatusCode(502, new RequestResult { Success = false, Message = result.Message });
            }

            return await CompleteAcceptedSubmissionAsync(submission, user, delivery, dto, admission.Prepared, result).ConfigureAwait(false);
        }
        catch (IOException exception) when (!sendStarted && !cancellationToken.IsCancellationRequested)
        {
            LogFeedbackFailure("Original submission evidence could not be persisted before the POST boundary", exception.HResult);
            return StatusCode(503, new RequestResult { Success = false, Message = "Original request evidence could not be retained. No Seerr request was submitted; please retry." });
        }
        finally
        {
            FinishValidatedAttempt(admission.Prepared, result, sendStarted);
        }
    }

    private ObjectResult? ValidateSubmissionAdmission(SeerrDiscoveryService.CapturedSubmission submission, Guid user)
    {
        if (User.Identity?.IsAuthenticated != true || GetCurrentUserId() != user || !IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = "Discovery request access is no longer permitted. No Seerr request was submitted." });
        }

        if (_discovery is not SeerrDiscoveryService native)
        {
            return null;
        }

        var certification = submission.Certification;
        var current = certification is not null && certification.Owner == user && certification.TmdbId == submission.TmdbId && certification.MediaType == submission.MediaType
            ? native.RevalidateRequestCertification(certification)
            : (Allowed: false, Verified: true);
        return RequestCertificationError(current.Allowed, current.Verified);
    }

    private async Task<ActionResult<RequestResult>> CompleteAcceptedSubmissionAsync(SeerrDiscoveryService.CapturedSubmission submission, Guid user, DeliveredCandidate? delivery, DiscoveryRequestDto dto, DiscoveryFeedbackStore.PreparedRequest? prepared, SeerrRequestResult result)
    {
        var confirmationError = await ConfirmAcceptedRequestAsync(user, prepared, submission.SourceScope).ConfigureAwait(false);
        if (confirmationError is not null)
        {
            await PersistRequestBookkeepingAsync(dto, submission.MediaType, user, delivery, feedbackConfirmed: true).ConfigureAwait(false);
            return confirmationError;
        }

        await PersistRequestBookkeepingAsync(dto, submission.MediaType, user, delivery, prepared is not null).ConfigureAwait(false);
        return StatusCode(
            result.AlreadyRequested ? StatusCodes.Status200OK : StatusCodes.Status201Created,
            new RequestResult { Success = true, AlreadyRequested = result.AlreadyRequested, Message = result.Message });
    }

    private void FinishValidatedAttempt(DiscoveryFeedbackStore.PreparedRequest? prepared, SeerrRequestResult? result, bool sendStarted)
    {
        var definitelyUnaccepted = result is { Success: false, SubmissionUncertain: false }
            || (result is null && _discovery is SeerrDiscoveryService && !sendStarted);
        FinishUpstreamAttempt(prepared, result?.SubmissionUncertain == true || (result is null && sendStarted), definitelyUnaccepted);
    }

    private void FinishUpstreamAttempt(DiscoveryFeedbackStore.PreparedRequest? prepared, bool uncertain, bool definitelyUnaccepted)
    {
        if (prepared is null)
        {
            return;
        }

        try
        {
            ((DiscoveryFeedbackStore)_feedbackStore).FinishPreparedAttempt(prepared, uncertain, definitelyUnaccepted);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            LogFeedbackFailure("Upstream attempt ended; original evidence remains pending safe retirement", exception.HResult);
        }
    }

    private void RetireUnacceptedRequest(DiscoveryFeedbackStore.PreparedRequest? prepared, SeerrRequestResult result)
    {
        if (prepared is null || result.SubmissionUncertain)
        {
            return;
        }

        try
        {
            ((DiscoveryFeedbackStore)_feedbackStore).FinishPreparedAttempt(prepared, submissionUncertain: false, definitelyUnaccepted: true);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            LogFeedbackFailure("Unaccepted prepared request evidence could not yet be retired", exception.HResult);
        }
    }

    private async Task<ObjectResult?> ConfirmAcceptedRequestAsync(Guid user, DiscoveryFeedbackStore.PreparedRequest? prepared, string? scope)
    {
        if (prepared is null)
        {
            return null;
        }

        try
        {
            if (!await ((DiscoveryFeedbackStore)_feedbackStore).ConfirmPreparedRequestAsync(user, prepared, scope, CancellationToken.None).ConfigureAwait(false))
            {
                return StatusCode(503, new RequestResult { Success = false, Message = "Seerr accepted the request, but feedback is still pending. Its original card evidence is retained by server recovery." });
            }

            return null;
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            LogFeedbackFailure("Accepted original request evidence remains pending server recovery", exception.HResult);
            return StatusCode(503, new RequestResult { Success = false, Message = "Seerr accepted the request; original card evidence remains retained for server recovery." });
        }
    }

    private async Task<ObjectResult?> ValidateRequestCertificationAsync(Guid userId, int tmdbId, string mediaType, CancellationToken cancellationToken)
    {
        var certification = await _discovery.VerifyRequestForUserAsync(userId, tmdbId, mediaType, cancellationToken).ConfigureAwait(false);
        return RequestCertificationError(certification.Allowed, certification.Verified);
    }

    private ObjectResult? RequestCertificationError(bool allowed, bool verified)
    {
        if (verified && allowed)
        {
            return null;
        }

        return StatusCode(verified ? 403 : 503, new RequestResult
        {
            Success = false,
            Message = verified ? "This title is not permitted by your Jellyfin parental policy." : "Could not verify this title's age certification. Please try again later."
        });
    }

    /// <summary>
    ///     Atomically checks and claims the current user's per-user rate-limit window.
    /// </summary>
    /// <param name="userId">The current Jellyfin user id.</param>
    /// <param name="retryAfterSeconds">The number of seconds to wait when the limit is exceeded.</param>
    /// <returns><c>true</c> when the request must be rejected as rate limited.</returns>
    private bool CheckRateLimit(Guid userId, out int retryAfterSeconds)
    {
        var now = DateTime.UtcNow;
        var rateLimitExceeded = false;
        retryAfterSeconds = 0;

        // Atomic check-and-update: without the lock, concurrent requests for the same user could all observe a cache miss (or a stale timestamp) and each write `now`, all passing the limit and submitting duplicate upstream requests.
        lock (RateLimitGate)
        {
            var rateLimitKey = BuildRateLimitKey(userId);

            if (_memoryCache.TryGetValue<DateTime>(rateLimitKey, out var lastRequest))
            {
                var elapsed = now - lastRequest;
                if (elapsed < RequestRateLimit)
                {
                    rateLimitExceeded = true;
                    retryAfterSeconds = (int)Math.Ceiling((RequestRateLimit - elapsed).TotalSeconds);
                }
            }

            // Only claim the window when the request is actually allowed through; refreshing the
            // timestamp on a rejected request would extend the block indefinitely under load.
            if (!rateLimitExceeded)
            {
                _memoryCache.Set(rateLimitKey, now, RequestRateLimit);
            }
        }

        return rateLimitExceeded;
    }

    /// <summary>
    ///     Validates a client-supplied server/profile/root-folder override against the permissions the user is actually allowed to use.
    /// </summary>
    private ObjectResult? ValidateProfileOverride(DiscoveryRequestDto dto, UserRequestPermissionResult permissions, string? rootFolder)
    {
        if (!dto.ServerId.HasValue && !dto.ProfileId.HasValue && rootFolder == null)
        {
            return null;
        }

        if (!dto.ServerId.HasValue || !dto.ProfileId.HasValue)
        {
            return BadRequest(new RequestResult { Success = false, Message = "ServerId and ProfileId must be specified together." });
        }

        var serverId = dto.ServerId.Value;
        var profileId = dto.ProfileId.Value;

        if (permissions.Profiles.Count == 0)
        {
            return StatusCode(403, new RequestResult { Success = false, Message = "You are not authorized to override the default quality profile." });
        }

        var matchingProfiles = permissions.Profiles.Where(profile =>
            profile.ServerId == serverId && profile.ProfileId == profileId).ToArray();
        if (matchingProfiles.Length == 0)
        {
            return StatusCode(403, new RequestResult { Success = false, Message = "You are not authorized to use this quality profile." });
        }

        if (!matchingProfiles.Any(profile => string.Equals(rootFolder, string.IsNullOrEmpty(profile.RootFolder) ? null : profile.RootFolder, StringComparison.Ordinal)))
        {
            return StatusCode(403, new RequestResult { Success = false, Message = "You are not authorized to use this root folder." });
        }

        return null;
    }

    /// <summary>
    ///     Performs the best-effort local bookkeeping (cache + feedback store) after Seerr has accepted a request.
    /// </summary>
    private async Task PersistRequestBookkeepingAsync(DiscoveryRequestDto dto, string mediaType, Guid currentJellyfinUserId, DeliveredCandidate? delivery, bool feedbackConfirmed)
    {
        // CancellationToken is DELIBERATELY NOT forwarded to the cache / feedback-store updates below. Once Seerr has accepted the request above, the local bookkeeping MUST run regardless of whether the HTTP client has disconnected - otherwise: 1.
        try
        {
            await _cache.MarkAsRequestedAsync(dto.TmdbId, mediaType, currentJellyfinUserId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // Best-effort cache update - log but do not fail the request.
            LogFeedbackFailure("Failed to mark item as requested in cache", ex.HResult);
        }

        if (feedbackConfirmed)
        {
            return;
        }

        try
        {
            if (delivery is not null)
            {
                _feedbackStore.RecordRequested(currentJellyfinUserId, delivery.Item, delivery.GeneratedAtUtc);
            }
            else
            {
                _feedbackStore.RecordRequested(currentJellyfinUserId, dto.TmdbId, mediaType);
            }
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            LogFeedbackFailure("Failed to record a requested item", ex.HResult);
        }
    }

    /// <summary>
    ///     Records that the current user has explicitly dismissed a discovery recommendation.
    /// </summary>
    /// <param name="dto">The dismiss request containing the TMDb ID and media type.</param>
    /// <returns>A result indicating success.</returns>
    [HttpPost("Dismiss")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<RequestResult> DismissItem([FromBody] DiscoveryDismissDto dto)
    {
        if (!IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = DiscoveryAccessDisabledMessage });
        }

        ArgumentNullException.ThrowIfNull(dto);

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        var currentUserId = userId.Value;
        var mediaType = dto.MediaType.Trim().ToLowerInvariant();
        if (!TryResolveActionDelivery(currentUserId, dto.DeliveryId, dto.TmdbId, mediaType, out var delivery))
        {
            return BadRequest(new RequestResult { Success = false, Message = ActionDeliveryUnavailableMessage });
        }

        try
        {
            if (delivery is not null)
            {
                _feedbackStore.RecordDismissed(currentUserId, delivery.Item, delivery.GeneratedAtUtc);
            }
            else
            {
                _feedbackStore.RecordDismissed(currentUserId, dto.TmdbId, mediaType);
            }
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            LogFeedbackFailure("Failed to record a dismissed item", ex.HResult);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new RequestResult { Success = false, Message = "The dismissal could not be saved permanently. Please try again." });
        }

        return Ok(new RequestResult { Success = true, Message = "Item dismissed." });
    }

    /// <summary>
    ///     Returns the current user's personal Trakt recommendations, scored for them. When the user has not
    ///     linked Trakt in the official plugin the response is {Linked:false} so the UI shows the not-linked
    ///     message; otherwise it is a DiscoveryResult. 403 when Trakt is disabled by the admin.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="statusOnly">Whether to read link status without fetching or delivering recommendations.</param>
    /// <returns>A link-status envelope or a scored discovery result.</returns>
    [HttpGet("Trakt")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<TraktDiscoveryResponse>> GetMyTrakt(CancellationToken cancellationToken, [FromQuery] bool statusOnly = false)
    {
        var accessError = CheckTraktAccess();
        if (accessError is not null)
        {
            return accessError;
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        if (statusOnly)
        {
            var linkStatus = await _traktDiscovery.GetLinkStatusAsync(userId.Value, cancellationToken).ConfigureAwait(false);
            if (linkStatus is null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new RequestResult
                {
                    Success = false,
                    Message = "Trakt link status is temporarily unavailable. Please retry.",
                });
            }

            return Ok(new TraktDiscoveryResponse { Linked = linkStatus.Value, Result = null });
        }

        // Link state is resolved by the discovery service from the official Trakt plugin's token, so a
        // linked user is reported linked and fetched instead of being shown the not-linked message. Without
        // a usable token the fetch is skipped.
        var linked = await _traktDiscovery.IsLinkedForAsync(userId.Value, cancellationToken).ConfigureAwait(false);
        var result = linked
            ? await _traktDiscovery.GetPersonalAsync(userId.Value, cancellationToken).ConfigureAwait(false)
            : null;
        if (linked && result is null)
        {
            // The link lapsed mid-fetch (token went away between the calls); report the current state
            // so the UI shows the not-linked message instead of an empty grid.
            linked = await _traktDiscovery.IsLinkedForAsync(userId.Value, cancellationToken).ConfigureAwait(false);
        }

        var visible = RememberDelivered(userId.Value, await CapToVisibleAsync(result).ConfigureAwait(false));
        return Ok(new TraktDiscoveryResponse { Linked = linked, Result = visible });
    }

    /// <summary>
    ///     Returns the global Trakt trending list, scored for the current user. 403 when Trakt is disabled.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The scored trending result, or an empty result when none survive.</returns>
    [HttpGet("Trakt/Trending")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<DiscoveryResult?>> GetMyTraktTrending(CancellationToken cancellationToken)
    {
        var accessError = CheckTraktAccess();
        if (accessError is not null)
        {
            return accessError;
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        var result = await _traktDiscovery.GetTrendingAsync(userId.Value, cancellationToken).ConfigureAwait(false);
        var visible = RememberDelivered(userId.Value, await CapToVisibleAsync(result).ConfigureAwait(false));
        return Ok(visible);
    }

    /// <summary>
    ///     Returns what SIMKL can offer the current user and, when that is ready, their personal recommendations.
    ///     Never starts a sync. 403 when SIMKL is disabled.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="statusOnly">Whether to read the state without fetching or delivering recommendations.</param>
    /// <returns>The state envelope, with the scored result when one is available.</returns>
    [HttpGet("Simkl")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<SimklDiscoveryResponse>> GetMySimkl(CancellationToken cancellationToken, [FromQuery] bool statusOnly = false)
    {
        var accessError = CheckSimklAccess();
        if (accessError is not null)
        {
            return accessError;
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        var state = _simklHistorySync.GetState(userId.Value);
        var response = BuildSimklResponse(userId.Value, state);
        if (statusOnly || state != SimklUserState.Ready)
        {
            return Ok(response);
        }

        var result = await _simklDiscovery.GetPersonalAsync(userId.Value, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            // The history or the login may have gone mid-fetch; report the current state.
            response = BuildSimklResponse(userId.Value, _simklHistorySync.GetState(userId.Value));
        }

        response.Result = RememberDelivered(userId.Value, await CapToVisibleAsync(result).ConfigureAwait(false));
        return Ok(response);
    }

    /// <summary>
    ///     Asks for a background check of the current user's SIMKL history and returns at once. Call it when the
    ///     user opens Discovery. 403 when SIMKL is disabled.
    /// </summary>
    /// <returns>202 with the state after the request and no result.</returns>
    [HttpPost("Simkl/Sync")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<SimklDiscoveryResponse> SyncMySimkl()
    {
        var accessError = CheckSimklAccess();
        if (accessError is not null)
        {
            return accessError;
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        _simklHistorySync.RequestSync(userId.Value);
        return Accepted(BuildSimklResponse(userId.Value, _simklHistorySync.GetState(userId.Value)));
    }

    /// <summary>
    ///     Returns this week's SIMKL trending list, scored for the current user. 403 when SIMKL is disabled.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The scored trending result, or an empty result when none survive.</returns>
    [HttpGet("Simkl/Trending")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<DiscoveryResult?>> GetMySimklTrending(CancellationToken cancellationToken)
    {
        var accessError = CheckSimklAccess();
        if (accessError is not null)
        {
            return accessError;
        }

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        var result = await _simklDiscovery.GetTrendingAsync(userId.Value, cancellationToken).ConfigureAwait(false);
        var visible = RememberDelivered(userId.Value, await CapToVisibleAsync(result).ConfigureAwait(false));
        return Ok(visible);
    }

    private SimklDiscoveryResponse BuildSimklResponse(Guid userId, SimklUserState state)
        => new()
        {
            Linked = state != SimklUserState.NotLinked,
            State = state switch
            {
                SimklUserState.NotLinked => "notLinked",
                SimklUserState.SignInAgain => "signInAgain",
                SimklUserState.Importing => "importing",
                SimklUserState.Ready => "ready",
                _ => "unavailable",
            },
            Revision = _simklHistories.Get(userId)?.Revision ?? 0,
        };

    /// <summary>
    ///     Caps a Trakt or SIMKL discovery result to the same visible count as the "For you" tab
    ///     (<see cref="ISeerrDiscoveryService.MaxVisiblePerUser"/>). These services return the full scored
    ///     pool. Recheck consumed and current own-pool titles before capping,
    ///     including warm cached results scored before the own pool changed: the user sees at most N, and when
    ///     one is requested or dismissed the next pool item takes its slot on the following load. The pool stays
    ///     uncapped in the service cache so that backfill has something to promote.
    /// </summary>
    /// <param name="result">The scored result, or null when nothing was sourced.</param>
    /// <returns>The result with its recommendations capped, or null when the input was null.</returns>
    private async Task<DiscoveryResult?> CapToVisibleAsync(DiscoveryResult? result)
    {
        if (result is null)
        {
            return null;
        }

        var refreshDeferred = result.RefreshDeferred;
        var ownKeys = new HashSet<(int TmdbId, string MediaType)>();
        if (GetCurrentUserId() is Guid userId)
        {
            var own = (await _cache.LoadAsync(CancellationToken.None).ConfigureAwait(false)).FirstOrDefault(item => item.UserId == userId);
            if (own is not null)
            {
                ownKeys.UnionWith(own.Recommendations.Select(DiscoveryItemKey));
            }

            result = _discovery.FilterConsumedItems(userId, result) ?? new DiscoveryResult { UserId = userId, GeneratedAt = result.GeneratedAt };
        }

        return new DiscoveryResult
        {
            UserId = result.UserId,
            UserName = result.UserName,
            Recommendations = result.Recommendations.Where(item => !ownKeys.Contains(DiscoveryItemKey(item))).Take(_discovery.MaxVisiblePerUser).ToList(),
            GeneratedAt = result.GeneratedAt,
            RefreshDeferred = refreshDeferred || result.RefreshDeferred,
        };
    }

    private static (int TmdbId, string MediaType) DiscoveryItemKey(DiscoveryRecommendation item)
        => (item.TmdbId, string.IsNullOrWhiteSpace(item.MediaType) ? MovieMediaType : item.MediaType.Trim().ToLowerInvariant());

    /// <summary>
    ///     Resets all per-user rate-limit state. Called from Plugin's constructor on every plugin load and from OnUninstalling so stale entries from a previous plugin load do not leak into a subsequent reload.
    /// </summary>
    internal static void ClearRateLimitState()
    {
        lock (RateLimitGate)
        {
            _rateLimitGeneration++;
        }
    }

    /// <summary>
    ///     Builds the per-user rate-limit cache key. The single source of truth for the key format, shared by the controller and its tests so the two can never drift.
    /// </summary>
    /// <param name="jellyfinUserId">The Jellyfin user the request belongs to.</param>
    /// <returns>The fully-qualified, namespaced rate-limit cache key.</returns>
    internal static string BuildRateLimitKey(Guid jellyfinUserId) =>
        $"JellyfinHelper:discovery:ratelimit:{_rateLimitGeneration}:{jellyfinUserId:N}";

    /// <summary>
    ///     Builds the per-user reconciliation-throttle cache key. Shares the rate-limit generation counter so a plugin reload (via ClearRateLimitState) invalidates both throttles at once. The single source of truth for the key format, shared by the controller and its tests so the two can never drift.
    /// </summary>
    /// <param name="jellyfinUserId">The Jellyfin user the reconciliation belongs to.</param>
    /// <returns>The fully-qualified, namespaced reconciliation-throttle cache key.</returns>
    internal static string BuildReconcileKey(Guid jellyfinUserId) =>
        $"JellyfinHelper:discovery:reconcile:{_rateLimitGeneration}:{jellyfinUserId:N}";

    /// <summary>
    ///     Checks whether Trakt can be sourced for the user-facing read endpoints: the master
    ///     <see cref="Configuration.PluginConfiguration.TraktSourcingEnabled"/> switch is on AND the official
    ///     Trakt plugin is present (the only Trakt source. The Helper has no own Trakt app). A stored
    ///     opt-in outlives an uninstalled official plugin (the settings row hides, the gate stays shut),
    ///     so reinstalling resumes without reconfiguration.
    /// </summary>
    private bool IsTraktEnabled()
    {
        var config = _configurationService.GetConfiguration();
        return config.TraktSourcingEnabled && _officialTraktPlugin.IsPresent();
    }

    /// <summary>
    ///     Combined gate for the user-facing Trakt READ endpoints. Trakt tabs are a feature of the Discovery
    ///     sidebar, so they require BOTH that the admin granted user-level discovery access AND that Trakt is
    ///     sourceable. Returns a 403 <see cref="ObjectResult"/> to short-circuit with, or <c>null</c> when access
    ///     is allowed. The 403 contract is what the sidebar probes to decide whether to render the Trakt tabs.
    /// </summary>
    private ObjectResult? CheckTraktAccess() => CheckSourceAccess(IsTraktEnabled(), TraktDisabledMessage);

    /// <summary>The same gate for the SIMKL endpoints: the master switch is on AND the official plugin is present.</summary>
    private ObjectResult? CheckSimklAccess() => CheckSourceAccess(
        _configurationService.GetConfiguration().SimklSourcingEnabled && _officialSimklPlugin.IsPresent(),
        SimklDisabledMessage);

    private ObjectResult? CheckSourceAccess(bool sourceAvailable, string disabledMessage)
    {
        if (!IsDiscoveryUserAccessEnabled())
        {
            return StatusCode(403, new RequestResult { Success = false, Message = DiscoveryAccessDisabledMessage });
        }

        if (!sourceAvailable)
        {
            return StatusCode(403, new RequestResult { Success = false, Message = disabledMessage });
        }

        return null;
    }

    /// <summary>
    ///     Reconstructs SeerrServiceInfo objects directly from the pre-evaluated AllowedQualityProfile list without requiring a second Seerr API call.
    /// </summary>
    /// <param name="allowedProfiles">The user's permitted profiles.</param>
    /// <returns>A list of service info objects grouped by server.</returns>
    private static List<SeerrServiceInfo> BuildServiceInfoFromProfiles(
        IReadOnlyList<AllowedQualityProfile> allowedProfiles)
    {
        // Group profiles by server and reconstruct minimal SeerrServiceInfo objects.
        // This avoids the redundant HTTP round-trip to Seerr that GetServiceInfoAsync would cause.
        return allowedProfiles.GroupBy(p => p.ServerId).Select(serverGroup =>
        {
            var profiles = serverGroup.ToList();
            var firstProfile = profiles[0];
            var defaultProfile = profiles.FirstOrDefault(p => p.IsDefault) ?? firstProfile;

            // Deduplicate quality profiles by ProfileId to prevent duplicates caused by BuildAllowedProfileList emitting one AllowedQualityProfile entry per (ProfileId × RootFolder) combination.
            var qualityProfiles = new System.Collections.ObjectModel.Collection<SeerrQualityProfile>(
                profiles
                    .GroupBy(p => p.ProfileId)
                    .Select(g => new SeerrQualityProfile
                    {
                        Id = g.Key,
                        Name = g.First().ProfileName
                    }).ToList());

            var rootFolders = new System.Collections.ObjectModel.Collection<SeerrRootFolder>(
                profiles
                    .Where(p => !string.IsNullOrEmpty(p.RootFolder))
                    .Select(p => p.RootFolder)
                    .Distinct(StringComparer.Ordinal)
                    .Select(path => new SeerrRootFolder { Path = path })
                    .ToList());

            // IsDefault (server-level Seerr "default server" flag) is intentionally not restored here: AllowedQualityProfile carries only profile-level IsDefault (active profile+directory combination), not the server-level flag.
            return new SeerrServiceInfo
            {
                Id = firstProfile.ServerId,
                Name = firstProfile.ServerName,
                IsDefault = false,
                Is4k = false,
                ActiveProfileId = defaultProfile.ProfileId,
                ActiveDirectory = defaultProfile.RootFolder ?? string.Empty,
                Profiles = qualityProfiles,
                RootFolders = rootFolders
            };
        }).ToList();
    }

    /// <summary>
    ///     Builds the set of item keys excluded from the visible pool for a user.
    /// </summary>
    private HashSet<(int TmdbId, string MediaType)> BuildExcludedItemKeys(Guid userId)
        => DiscoverySupport.BuildExcludedItemKeys(
            _feedbackStore,
            userId,
            ex => LogFeedbackFailure("Failed to load excluded item keys", ex.HResult));

    /// <summary>
    ///     Checks whether the admin has enabled user-level discovery access in plugin settings.
    /// </summary>
    private bool IsDiscoveryUserAccessEnabled()
    {
        return _configurationService.GetConfiguration().DiscoveryUserAccessEnabled;
    }

    /// <summary>
    ///     Extracts the current user's Jellyfin ID from the authentication claims.
    /// </summary>
    private Guid? GetCurrentUserId() => DiscoverySupport.GetCurrentUserId(User);

    private void LogFeedbackFailure(string operation, int hResult)
        => _logger.LogWarning("[Discovery] {Operation} (HResult: {HResult}).", operation, hResult);

    private sealed record DeliveredBatch(Dictionary<(int, string), DiscoveryRecommendation> Items, DateTime GeneratedAtUtc, DateTime DeliveredAtUtc);

    private sealed record DeliveredCandidate(DiscoveryRecommendation Item, DateTime GeneratedAtUtc);
}
