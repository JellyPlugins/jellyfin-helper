using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Admin-only read of process health/coverage; never fetches, fits, persists or cleans up data.</summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("JellyfinHelper/Recommendations/Diagnostics/Metadata")]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
public sealed class MetadataDiagnosticsController : ControllerBase
{
    private readonly ResourceBudget _resources;
    private readonly ProviderRequestCoordinator _requests;
    private readonly TitleMetadataCache _titles;
    private readonly TraktCacheService _trakt;
    private readonly IPerUserEnsembleRegistry _models;
    private readonly MetadataCoverage _coverage;
    private readonly ISeerrDiscoveryService _seerr;

    /// <summary>Initializes a new instance of the <see cref="MetadataDiagnosticsController"/> class.</summary>
    /// <param name="resources">Shared runtime pressure admission.</param>
    /// <param name="requests">Shared HTTP response/cooldown admission.</param>
    /// <param name="titles">Bounded title observation storage.</param>
    /// <param name="trakt">Bounded process-local Trakt caches.</param>
    /// <param name="models">Existing model registry, read without materializing models.</param>
    /// <param name="coverage">Process-local last-selection imputation coverage.</param>
    /// <param name="seerr">Existing optional detail cache/acquisition implementation.</param>
    public MetadataDiagnosticsController(ResourceBudget resources, ProviderRequestCoordinator requests, TitleMetadataCache titles, TraktCacheService trakt, IPerUserEnsembleRegistry models, MetadataCoverage coverage, ISeerrDiscoveryService seerr)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(trakt);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(coverage);
        ArgumentNullException.ThrowIfNull(seerr);
        _resources = resources;
        _requests = requests;
        _titles = titles;
        _trakt = trakt;
        _models = models;
        _coverage = coverage;
        _seerr = seerr;
    }

    /// <summary>Gets truthful bounded cache/provider/feature coverage without changing precision or history data.</summary>
    /// <returns>The current read-only diagnostics.</returns>
    [HttpGet]
    [ProducesResponseType(typeof(MetadataDiagnosticsResponse), StatusCodes.Status200OK)]
    public ActionResult<MetadataDiagnosticsResponse> Get()
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var models = _models as PerUserEnsembleRegistry;
        var provider = _requests.CaptureStatistics();
        var title = _titles.CaptureStatistics();
        var observed = _titles.CaptureObservationCoverage(configuration);
        var trakt = _trakt.CaptureStatistics();
        var detail = (_seerr as SeerrDiscoveryService)?.CaptureMetadataStatistics();
        return Ok(new MetadataDiagnosticsResponse
        {
            CapturedAtUtc = DateTime.UtcNow,
            Runtime = new(_resources.Capture(), _resources.Deferrals, models?.ResidentModelCount ?? 0, models?.MaximumResidentModels ?? 0, _resources.WorkerLimit),
            Providers = new(provider.ActiveRequests, provider.QueuedRequests, provider.ScopeEntries, provider.DeferredRequests, provider.Scopes.Select(scope => new MetadataProviderScope(scope.Provider, scope.Scope, scope.References, scope.RetryAtUtc, scope.LastStatus, new(scope.Counters.Requests, scope.Counters.Successes, scope.Counters.Failures, scope.Counters.RateLimited))).ToArray()),
            TitleCache = new(title.Entries, title.SupplementalEntries, title.SerializedBytes, title.CapacityRejections, title.Evictions, new(title.Activity.Hits, title.Activity.Misses, title.Activity.LastPersistenceSucceeded), new(title.Limits.EntryCapacity, title.Limits.SupplementalCapacity, title.Limits.FileByteCapacity, title.Limits.EntryByteCapacity)),
            TraktCache = new(trakt.PersonalEntries, trakt.TrendingEntries, trakt.BackoffEntries, trakt.ActivePersonalReservations, trakt.UserEntryCapacity, trakt.CapacityDeferrals),
            SeerrDetails = detail is null ? null : new(detail.CachedDetails, detail.CachedBytes, detail.ActiveFlights, detail.FailedFetches, detail.CacheByteCapacity, detail.EntryByteCapacity),
            ActiveObservations = observed.ActiveObservations,
            ObservationCoverage = observed.Fields.Select(field => new MetadataObservationField(field.Field, field.KnownOrExplicitlyEmpty, field.StaleWithinFallback, field.Expired)).ToArray(),
            FeatureCoverage = _coverage.Capture().Select(frame => new MetadataFeatureFrame(frame.Stage, frame.Vectors, frame.LegacyVectors, frame.CapturedAtUtc, Enumerable.Range(0, CandidateFeatures.FeatureCount).Select(index => new MetadataFeatureCount(index, ((FeatureIndex)index).ToString(), frame.Raw[index], frame.Imputed[index])).ToArray())).ToArray(),
            SourceConfiguration = new Dictionary<string, bool>
            {
                ["SeerrConfigured"] = !string.IsNullOrWhiteSpace(configuration.SeerrUrl) && !string.IsNullOrWhiteSpace(configuration.SeerrApiKey),
                ["RadarrConfigured"] = configuration.GetEffectiveRadarrInstances().Count > 0,
                ["SonarrConfigured"] = configuration.GetEffectiveSonarrInstances().Count > 0,
                ["TraktEnabled"] = configuration.TraktSourcingEnabled,
                ["TraktMetadataAvailable"] = _titles.TraktMetadataAvailable(configuration)
            },
            SourceCapabilities = new Dictionary<string, IReadOnlyList<string>>
            {
                ["Jellyfin"] = ["title metadata", "ratings/year/premiere", "local addition", "credits", "playback", "audio/subtitle availability"],
                ["Seerr"] = ["typed IDs", "genres", "keywords", "producer identities", "credits", "ratings/year/premiere", "series lifecycle", "certifications", "collection", "localized overview"],
                ["Trakt"] = ["typed IDs", "genre labels", "rating", "year", "original language", "country", "overview"],
                ["Arr"] = ["typed IDs", "genre labels", "rating/year/premiere", "overview", "Sonarr parsing mode/lifecycle"]
            },
            Limits = new Dictionary<string, long>
            {
                ["FeatureCount"] = CandidateFeatures.FeatureCount,
                ["FeatureDerivationVersion"] = CandidateFeatures.CurrentFeatureDerivationVersion,
                ["ActiveResponseCapacity"] = _requests.ConcurrentResponseLimit,
                ["QueuedRequestCapacity"] = _requests.QueueCapacity,
                ["ProviderScopeCapacity"] = _requests.ScopeCapacity,
                ["MetadataBodyBytes"] = HttpResponseReader.MetadataMaxBytes,
                ["CatalogBodyBytes"] = HttpResponseReader.CatalogMaxBytes,
                ["CatalogItems"] = 0, // No arbitrary row cap; wire bytes and current memory pressure bound admission.
                ["WarmupTitlesPerPass"] = SeerrDiscoveryService.TitleWarmupMaximum,
                ["WarmupSeconds"] = SeerrDiscoveryService.TitleWarmupBudgetSeconds,
                ["OptionalDetailsPerUser"] = SeerrDiscoveryService.CreditsEnrichmentBudget,
                ["DetailRequestMilliseconds"] = SeerrDiscoveryService.MetadataEnrichmentTimeoutMs,
                ["OptionalDetailPassMilliseconds"] = SeerrDiscoveryService.OptionalMetadataBudgetMs,
                ["RequiredCertificationPassMilliseconds"] = SeerrDiscoveryService.RequiredMetadataBudgetMs,
                ["StatusVerificationPassMilliseconds"] = SeerrDiscoveryService.RequiredMetadataBudgetMs,
                ["MetadataRefreshDays"] = TitleMetadataCache.MetadataFreshDays,
                ["MetadataFallbackDays"] = TitleMetadataCache.MetadataFallbackDays
            }
        });
    }
}
