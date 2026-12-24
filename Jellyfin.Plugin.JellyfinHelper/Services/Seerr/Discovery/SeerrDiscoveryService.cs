using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Security;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>
///     Generates personalized content discovery recommendations by querying the configured Overseerr/Jellyseerr instance, scoring candidates against user watch profiles, and persisting results for frontend consumption.
/// </summary>
public sealed class SeerrDiscoveryService : ISeerrDiscoveryService
{
    /// <summary>
    ///     Minimum vote average below which candidates are filtered out (quality floor).
    /// </summary>
    private const double MinVoteAverage = 5.0;

    /// <summary>
    ///     Minimum vote average for child-safe content (higher floor to ensure quality children's content).
    /// </summary>
    private const double MinVoteAverageChild = 5.5;

    /// <summary>
    ///     Maximum number of visible discovery recommendations served to the frontend per user.
    ///     The API layer filters the persisted pool down to this count.
    /// </summary>
    internal const int MaxVisiblePerUser = 10;

    /// <summary>
    ///     Total number of discovery recommendations generated and persisted per user (backfill pool).
    /// </summary>
    private const int MaxPoolPerUser = 20;

    /// <summary>
    ///     Maximum optional detail requests per user. Own-source pre-scores and personal/type/genre lanes share this limit; Trakt retains source order.
    /// </summary>
    internal const int CreditsEnrichmentBudget = 20;

    /// <summary>
    ///     Maximum number of cast members to extract per candidate during credits enrichment.
    ///     Only top-billed actors (by order) and directors are included.
    /// </summary>
    private const int MaxCastPerCandidate = 10;

    /// <summary>
    ///     Maximum degree of parallelism for credits enrichment fetches.
    ///     3 concurrent requests balances throughput against Seerr/TMDb rate limits.
    /// </summary>
    private const int CreditsEnrichmentParallelism = 3;

    /// <summary>
    ///     Per-request timeout for credits enrichment calls, in milliseconds.
    ///     A single slow Seerr response must not stall the entire enrichment pass.
    /// </summary>
    private const int CreditsEnrichmentTimeoutMs = 12_000;

    /// <summary>
    ///     Maximum degree of parallelism for metadata enrichment fetches.
    ///     Same budget as credits enrichment: bounded Seerr detail calls per candidate.
    /// </summary>
    private const int MetadataEnrichmentParallelism = 3;

    /// <summary>
    ///     Per-request timeout for metadata enrichment calls, in milliseconds.
    /// </summary>
    internal const int MetadataEnrichmentTimeoutMs = 12_000;

    /// <summary>One shared optional deadline per user for up to twenty details at three-way parallelism.</summary>
    internal const int OptionalMetadataBudgetMs = 25_000;

    /// <summary>One separate deadline for mandatory certification metadata; partial results stay fail-closed.</summary>
    internal const int RequiredMetadataBudgetMs = 40_000;
    internal const int TitleWarmupMaximum = 200;
    internal const int TitleWarmupBudgetSeconds = 60;
    private const int MaximumDetailCacheBytes = 8 * 1024 * 1024;
    private const int MaximumDetailEntryBytes = 256 * 1024;
    private const int MaximumMetadataFlights = 64;

    /// <summary>
    ///     Maximum Jellyfin parental rating value that triggers the child-account discovery path.
    /// </summary>
    private const int ChildAccountMaxParentalRating = 6;

    /// <summary>
    ///     Page size for the requestedBy-scoped request enumeration used by reconciliation.
    /// </summary>
    private const int ReconcilePageSize = 50;

    /// <summary>
    ///     Safety cap on the number of request pages fetched during reconciliation to bound a single user's enumeration.
    /// </summary>
    private const int ReconcileMaxPages = 20;

    /// <summary>TMDb genre ID for Family content (movies and TV).</summary>
    private const int TmdbGenreFamily = 10751;

    /// <summary>TMDb genre ID for Animation (movies).</summary>
    private const int TmdbGenreAnimation = 16;

    /// <summary>TMDb genre ID for Kids TV.</summary>
    private const int TmdbGenreTvKids = 10762;

    /// <summary>Minimum people-similarity before a Discovery suggestion is attributed to a matched person.</summary>
    private const double ReasonPeopleThreshold = 0.3;

    /// <summary>Minimum genre-similarity before a Discovery suggestion is attributed to a genre.</summary>
    private const double ReasonGenreThreshold = 0.7;

    /// <summary>Minimum recency before a Discovery suggestion can be called "trending" (paired with the critic threshold).</summary>
    private const double ReasonRecencyThreshold = 0.8;

    /// <summary>Minimum popularity before a Discovery suggestion is attributed to crowd popularity.</summary>
    private const double ReasonPopularityThreshold = 0.7;

    /// <summary>Minimum combined critic score before a Discovery suggestion is attributed to critical acclaim.</summary>
    private const double ReasonCriticThreshold = 0.7;

    private const string LogCategory = "SeerrDiscovery";

    private const string PluginInstanceUnavailableMessage = "Plugin instance is not available; skipping.";

    private const string MediaTypeMovie = "movie";
    private const string SeerrMetadataSource = "seerr";
    private const string RadarrServiceType = "radarr";
    private const string SonarrServiceType = "sonarr";

    private static readonly JsonSerializerOptions JsonOptions = JsonDefaults.Options;
    private static readonly JsonSerializerOptions DetailCacheOptions = new(JsonDefaults.Options) { WriteIndented = false };

    /// <summary>
    ///     Delay between TMDb discovery queries via Seerr to respect rate limits.
    /// </summary>
    private static readonly TimeSpan InterQueryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    ///     TTL for the cached Seerr user list used by ResolveSeerrUserIdAsync. Avoids re-fetching the full paginated user roster on every request submission.
    /// </summary>
    private static readonly TimeSpan SeerrUserCacheTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     TTL for the cached shared exclusion set (library + Arr titles). Scoring runs per user and per
    ///     view, but the underlying library and Arr rosters barely move within minutes.
    /// </summary>
    private static readonly TimeSpan ExclusionCacheTtl = TimeSpan.FromMinutes(5);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IWatchHistoryService _watchHistoryService;
    private readonly IArrIntegrationService _arrIntegration;
    private readonly ILibraryManager _libraryManager;
    private readonly VirtualItemDetector _virtualItemDetector;
    private readonly IPerUserEnsembleRegistry _perUserRegistry;
    private readonly DiscoveryCacheService _cache;
    private readonly IDiscoveryFeedbackStore _feedbackStore;
    private readonly IPluginLogService _pluginLog;
    private readonly ISecretProtector _secretProtector;
    private readonly ILogger _logger;
    private readonly ILocalizationManager? _localization;
    private readonly IServerConfigurationManager? _serverConfiguration;
    private readonly ILinkedChildrenService? _linkedChildren;
    private readonly TitleMetadataCache? _titleMetadataCache;
    private readonly ConditionalWeakTable<TmdbDiscoverItem, TitleMetadataSnapshot> _serverMetadataAcquisitions = new();
    private readonly ConditionalWeakTable<TmdbDiscoverItem, ScoringReference> _scoringReferences = new();
    private readonly ConditionalWeakTable<HttpClient, MetadataTransportPolicy> _metadataTransportPolicies = new();

    /// <summary>
    ///     Cached Seerr user list to avoid re-fetching the full paginated roster on every ResolveSeerrUserIdAsync call (e.g., every frontend request).
    /// </summary>
    private readonly Lock _userCacheLock = new();
    private readonly Lock _exclusionCacheLock = new();
    private readonly Lock _metadataCacheLock = new();
    private readonly Dictionary<string, CachedMediaDetail> _metadataCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _detailBytes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MetadataDetailFlight> _detailFlights = new(StringComparer.Ordinal);
    private readonly Channel<byte> _metadataSlots = CreateMetadataSlots();
    private readonly SeerrRequestCoordinator _requestCoordinator = new();
    private long _detailCacheBytes;
    private long _detailFetchFailures;
    private IReadOnlyList<SeerrUser>? _cachedSeerrUsers;
    private DateTime _cachedSeerrUsersExpiry = DateTime.MinValue;
    private string? _cachedSeerrUsersScope;
    private string? _inflightUserScope;

    // Holds the in-flight roster fetch so concurrent callers coalesce onto a single Seerr request
    // instead of each launching their own. Cleared when the fetch completes so the next miss refreshes.
    private Task<(IReadOnlyList<SeerrUser> Users, bool Complete)>? _inflightUserFetch;

    private HashSet<(int TmdbId, string MediaType)>? _cachedExclusions;
    private DateTime _exclusionsExpiry = DateTime.MinValue;
    private string? _cachedExclusionsScope;
    private string? _inflightExclusionScope;

    // Holds the in-flight exclusion build so concurrent cache misses coalesce onto a single library
    // scan plus Arr roster download instead of each launching their own. Cleared when the build
    // settles so the next miss refreshes.
    private Task<HashSet<(int TmdbId, string MediaType)>>? _inflightExclusionBuild;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SeerrDiscoveryService"/> class.
    /// </summary>
    /// <param name="core">Captured transport, watch and library services.</param>
    /// <param name="models">User-scoped model and feedback persistence.</param>
    /// <param name="runtime">Logging, secret protection and virtual-item admission.</param>
    /// <param name="options">Optional rating, server, membership and metadata services.</param>
    public SeerrDiscoveryService(
        SeerrDiscoveryCoreServices core,
        SeerrDiscoveryModelServices models,
        SeerrDiscoveryRuntimeServices runtime,
        SeerrDiscoveryOptionalServices? options = null)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(runtime);
        var httpClientFactory = core.HttpClientFactory;
        var watchHistoryService = core.WatchHistoryService;
        var arrIntegration = core.ArrIntegration;
        var libraryManager = core.LibraryManager;
        var perUserRegistry = models.PerUserRegistry;
        var cache = models.Cache;
        var feedbackStore = models.FeedbackStore;
        var pluginLog = runtime.PluginLog;
        var secretProtector = runtime.SecretProtector;
        var virtualItemDetector = runtime.VirtualItems;
        var logger = runtime.Logger;
        var localization = options?.Localization;
        var serverConfiguration = options?.ServerConfiguration;
        var linkedChildren = options?.LinkedChildren;
        var titleMetadataCache = options?.TitleMetadataCache;
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(watchHistoryService);
        ArgumentNullException.ThrowIfNull(arrIntegration);
        ArgumentNullException.ThrowIfNull(libraryManager);
        ArgumentNullException.ThrowIfNull(perUserRegistry);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(feedbackStore);
        ArgumentNullException.ThrowIfNull(pluginLog);
        ArgumentNullException.ThrowIfNull(secretProtector);
        ArgumentNullException.ThrowIfNull(virtualItemDetector);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClientFactory = httpClientFactory;
        _watchHistoryService = watchHistoryService;
        _arrIntegration = arrIntegration;
        _libraryManager = libraryManager;
        _perUserRegistry = perUserRegistry;
        _cache = cache;
        _feedbackStore = feedbackStore;
        _pluginLog = pluginLog;
        _secretProtector = secretProtector;
        _virtualItemDetector = virtualItemDetector;
        _logger = logger;
        _localization = localization;
        _serverConfiguration = serverConfiguration;
        _linkedChildren = linkedChildren;
        _titleMetadataCache = titleMetadataCache;
    }

    /// <summary>
    ///     Outcome of inspecting one reconcile request page: the scan is done, must keep paging, or hit an inconsistency that invalidates the whole snapshot.
    /// </summary>
    private enum ReconcilePageDecision
    {
        Continue,
        Complete,
        Incomplete,
    }

    /// <summary>
    ///     Distinguishes why a per-user discovery generation produced no fresh result. A legitimately empty
    ///     result (no genre preferences, nothing survives filtering) must clear that user's cached pool, but a
    ///     transient failure (a swallowed non-fatal exception) must NOT: overwriting the cache with nothing on a
    ///     transient hiccup silently empties the user's Discovery sidebar until the next successful run.
    /// </summary>
    private enum UserGenerationStatus
    {
        Generated,
        EmptyByDesign,
        TransientFailure,
    }

    /// <inheritdoc />
    int ISeerrDiscoveryService.MaxVisiblePerUser => MaxVisiblePerUser;

    /// <summary>Gets the optional configured-provider background metadata collector.</summary>
    internal SupplementaryTitleMetadataService? SupplementalMetadata { get; init; }

    /// <summary>Gets admission for new metadata/scoring work without deleting historical data.</summary>
    internal ResourceBudget Resources { get; init; } = new();

    /// <summary>Gets optional process-local selection-input diagnostics, separate from historical feedback.</summary>
    internal MetadataCoverage? Coverage { get; init; }

    /// <summary>Gets the lookup of titles each user has watched according to SIMKL.</summary>
    internal ISimklWatchedTitles SimklWatched { get; init; } = new NoSimklHistory();

    /// <summary>Gets the test handoff hook between source capture and coherent roster-cache selection.</summary>
    internal Action? BeforeRosterCacheSelection { get; init; }

    /// <summary>Gets the internal race-test handoff after a caller joins an existing metadata flight.</summary>
    internal Action? AfterMetadataFlightJoin { get; init; }

    internal Action<string, ExternalCandidateFeatureBuilder.Context, IReadOnlyList<TmdbDiscoverItem>>? ObserveScoringStage { get; init; }

    internal Func<IReadOnlyList<TmdbDiscoverItem>, CancellationToken, Task>? EnrichmentFixture { get; init; }

    /// <inheritdoc />
    public async Task WarmTitleMetadataAsync(CancellationToken cancellationToken)
        => await WarmTitleMetadataCoreAsync(null, cancellationToken).ConfigureAwait(false);

    internal Task WarmTitleMetadataForTaskAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => WarmTitleMetadataCoreAsync(progress, cancellationToken);

    private async Task WarmTitleMetadataCoreAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var current = Plugin.Instance?.Configuration;
        if (_titleMetadataCache is null || current is null || current.RecommendationsTaskMode == TaskMode.Deactivate)
        {
            return;
        }

        var hasSeerr = !string.IsNullOrWhiteSpace(current.SeerrUrl) && !string.IsNullOrWhiteSpace(current.SeerrApiKey);
        var hasArr = SupplementalMetadata is not null && (current.GetEffectiveRadarrInstances().Count > 0 || current.GetEffectiveSonarrInstances().Count > 0);
        if (!hasSeerr && !hasArr)
        {
            return;
        }

        Resources.RequireCapacity();

        var config = new PluginConfiguration
        {
            SeerrUrl = current.SeerrUrl,
            SeerrApiKey = current.SeerrApiKey,
            SeerrSkipCertificateValidation = current.SeerrSkipCertificateValidation,
            RecommendationsTaskMode = current.RecommendationsTaskMode,
            ExcludedLibraries = current.ExcludedLibraries,
            RadarrInstances = CaptureInstances(current.GetEffectiveRadarrInstances()),
            SonarrInstances = CaptureInstances(current.GetEffectiveSonarrInstances()),
            TraktSourcingEnabled = current.TraktSourcingEnabled,
            SimklSourcingEnabled = current.SimklSourcingEnabled
        };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(TitleWarmupBudgetSeconds));
        try
        {
            var supplemental = hasArr ? WarmSupplementalMetadataAsync(config, budget.Token) : Task.CompletedTask;
            var seerr = hasSeerr ? WarmSeerrTitleMetadataAsync(config, progress, budget.Token) : Task.CompletedTask;
            await Task.WhenAll(supplemental, seerr).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogDebug(LogCategory, "Optional title metadata refresh incomplete; using local or cached metadata.", _logger);
        }

        if (config.RecommendationsTaskMode == TaskMode.Activate && !await _titleMetadataCache.SaveAsync(cancellationToken).ConfigureAwait(false))
        {
            _pluginLog.LogDebug(LogCategory, "Title metadata stays in memory; optional persistence was unavailable.", _logger);
        }

        TaskWorkProgress.Report(progress, 100);
    }

    private static List<ArrInstanceConfig> CaptureInstances(IReadOnlyList<ArrInstanceConfig> instances)
        => instances.Select(instance => new ArrInstanceConfig { Url = instance.Url, ApiKey = instance.ApiKey, SkipCertificateValidation = instance.SkipCertificateValidation }).ToList();

    private async Task WarmSupplementalMetadataAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var eligible = CaptureMetadataEligibility(config, cancellationToken);
        await SupplementalMetadata!.WarmAsync(config, eligible, cancellationToken).ConfigureAwait(false);
    }

    private Func<TitleMetadataSnapshot, bool> CaptureMetadataEligibility(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var excluded = CleanupConfigHelper.ParseCommaSeparated(config.ExcludedLibraries);
        var scope = excluded.Count == 0 ? null : LibraryPathResolver.GetLibraryRootScope(_libraryManager, excluded);
        var index = new Dictionary<string, List<(TitleMetadataSnapshot Identity, bool Allowed)>>(StringComparer.Ordinal);
        foreach (var item in (_libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series], Recursive = true }) ?? [])
            .Where(item => item is Movie or Series))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allowed = !_virtualItemDetector.IsVirtual(item) && (scope is null || LibraryPathResolver.IsAllowed(item.Path, scope));
            var identity = new TitleMetadataSnapshot
            {
                TmdbId = TmdbLibraryMapper.TryGetTmdbId(item, out var id) ? id : 0,
                MediaType = item is Series ? "tv" : MediaTypeMovie, TvdbId = TitleProviderIdentity.Tvdb(item), ImdbId = TitleProviderIdentity.Imdb(item)
            };
            IndexMetadataIdentity(index, identity, allowed);
        }

        return snapshot =>
        {
            var matches = MetadataIdentityKeys(snapshot).Where(index.ContainsKey).SelectMany(key => index[key])
                .Where(entry => IsLocalMetadataIdentity(entry.Identity, snapshot)).ToArray();
            // Non-local ARR titles still belong to the optional provider catalog. Only
            // excluded-only local identities are blocked; a permitted copy wins.
            return matches.Length == 0 || matches.Any(entry => entry.Allowed);
        };
    }

    private static IEnumerable<string> MetadataIdentityKeys(TitleMetadataSnapshot snapshot)
    {
        if (snapshot.TmdbId > 0)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{snapshot.MediaType}:tmdb:{snapshot.TmdbId}");
        }

        if (snapshot.MediaType == "tv" && snapshot.TvdbId > 0)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"tv:tvdb:{snapshot.TvdbId}");
        }

        if (TitleProviderIdentity.NormalizeImdb(snapshot.ImdbId) is { } imdb)
        {
            yield return $"{snapshot.MediaType}:imdb:{imdb}";
        }
    }

    private static void IndexMetadataIdentity(Dictionary<string, List<(TitleMetadataSnapshot Identity, bool Allowed)>> index, TitleMetadataSnapshot identity, bool allowed)
    {
        foreach (var key in MetadataIdentityKeys(identity))
        {
            if (!index.TryGetValue(key, out var entries))
            {
                entries = [];
                index[key] = entries;
            }

            entries.Add((identity, allowed));
        }
    }

    private static bool IsLocalMetadataIdentity(TitleMetadataSnapshot local, TitleMetadataSnapshot incoming)
        => (local.MediaType == incoming.MediaType && local.TmdbId > 0 && local.TmdbId == incoming.TmdbId)
            || (TitleProviderIdentity.Compatible(local, incoming) && TitleProviderIdentity.SharesIdentity(local, incoming));

    private async Task WarmSeerrTitleMetadataAsync(PluginConfiguration config, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var (baseUri, apiKey) = ValidateSeerrConfig(config.SeerrUrl, _secretProtector.Unprotect(config.SeerrApiKey));
        var client = GetSeerrClient(config.SeerrSkipCertificateValidation);
        var language = _titleMetadataCache!.MetadataLanguage;
        var history = MetadataHistoryKeys(_watchHistoryService.GetAllUserWatchProfiles());
        var excludedLibraries = CleanupConfigHelper.ParseCommaSeparated(config.ExcludedLibraries);
        var scope = excludedLibraries.Count == 0 ? null : LibraryPathResolver.GetLibraryRootScope(_libraryManager, excludedLibraries);
        var libraryItems = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series], Recursive = true
        }) ?? []).Where(item => item is Movie or Series && !_virtualItemDetector.IsVirtual(item)
                && (scope is null || LibraryPathResolver.IsAllowed(item.Path, scope))).ToArray();
        var library = TitleProviderIdentity.ResolveTmdbKeys(libraryItems, _titleMetadataCache, config, cancellationToken);
        var pending = _titleMetadataCache.ReserveRefreshes(config, history.Concat(library), TitleWarmupMaximum, language);
        TaskWorkProgress.Report(progress, 10);
        var completed = 0;
        var unclaimed = new ConcurrentDictionary<(int TmdbId, string MediaType), byte>(pending.Select(key => new KeyValuePair<(int, string), byte>(key, 0)));
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = MetadataEnrichmentParallelism, CancellationToken = cancellationToken
        };
        try
        {
            await Parallel.ForEachAsync(pending, options, async (key, token) =>
            {
                var candidate = new TmdbDiscoverItem { Id = key.TmdbId, MediaType = key.MediaType };
                var attemptedAt = default(DateTime);
                var request = new MetadataRequestContext(
                    language,
                    () => _titleMetadataCache.DispatchRefresh(config, key.TmdbId, key.MediaType, language, out attemptedAt),
                    () => _titleMetadataCache.ReleaseDeferredAttempt(config, key.TmdbId, key.MediaType, language, attemptedAt),
                    () => unclaimed.TryRemove(key, out _),
                    () => _titleMetadataCache.ReleaseRefreshes(config, [key], language),
                    () => _titleMetadataCache.DispatchRefresh(config, key.TmdbId, key.MediaType, language, out attemptedAt, requireScoringRefresh: false));
                await EnrichMetadataRequestAsync(client, baseUri, apiKey, candidate, token, false, request).ConfigureAwait(false);
                var finished = Interlocked.Increment(ref completed);
                TaskWorkProgress.Report(progress, 10 + ((80.0 * finished) / Math.Max(1, pending.Length)));
            }).ConfigureAwait(false);
        }
        finally
        {
            // Once an owner flight claims a reservation, caller cancellation may
            // release only its wait. A joined scoring caller still needs dispatch.
            _titleMetadataCache.ReleaseRefreshes(config, unclaimed.Keys, language);
        }
    }

    private static (int TmdbId, string MediaType) HistoryTitleKey(WatchedItemInfo row)
    {
        if (row.SeriesId is { } parent && parent != Guid.Empty)
        {
            return (row.SeriesTmdbId, "tv");
        }

        if (string.Equals(row.ItemType, "Episode", StringComparison.OrdinalIgnoreCase))
        {
            return (0, "tv");
        }

        return (row.TmdbId, string.Equals(row.ItemType, "Series", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie");
    }

    private static IEnumerable<(int TmdbId, string MediaType)> MetadataHistoryKeys(IEnumerable<UserWatchProfile> profiles)
    {
        var lanes = profiles.Select(profile => profile.WatchedItems.Where(PreferenceBuilder.IsEligibleForPreferenceWeighting)
            .OrderByDescending(row => row.LastPlayedDate).Select(HistoryTitleKey).Where(key => key.TmdbId > 0).Distinct().ToArray()).ToArray();
        var maximum = lanes.Select(lane => lane.Length).DefaultIfEmpty(0).Max();
        for (var rank = 0; rank < maximum; rank++)
        {
            foreach (var lane in lanes.Where(lane => lane.Length > rank))
            {
                yield return lane[rank];
            }
        }
    }

    /// <inheritdoc />
    public async Task GenerateDiscoveryRecommendationsAsync(CancellationToken cancellationToken)
        => await GenerateDiscoveryCoreAsync(null, cancellationToken).ConfigureAwait(false);

    internal Task GenerateDiscoveryForTaskAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => GenerateDiscoveryCoreAsync(progress, cancellationToken);

    private async Task GenerateDiscoveryCoreAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            _pluginLog.LogWarning(LogCategory, PluginInstanceUnavailableMessage, null, _logger);
            return;
        }

        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            _pluginLog.LogInfo(LogCategory, "Seerr not configured. Skipping discovery.", _logger);
            return;
        }

        if (config.RecommendationsTaskMode == TaskMode.Deactivate)
        {
            _pluginLog.LogInfo(LogCategory, "Discovery task is deactivated. Skipping.", _logger);
            return;
        }

        var dryRun = config.RecommendationsTaskMode == TaskMode.DryRun;
        var connection = new GenerationConnection(config.SeerrUrl, config.SeerrApiKey, config.SeerrSkipCertificateValidation);
        var generationSourceScope = UserSourceScope(connection.Configuration);

        _pluginLog.LogInfo(
            LogCategory,
            dryRun
                ? "Starting discovery generation (Dry Run - will not persist)."
                : $"Starting discovery generation (pool={MaxPoolPerUser}, visible={MaxVisiblePerUser} per user).",
            _logger);

        // The live provider excludes deleted/disabled accounts. Enabled users without history
        // still need a metadata-only cold-start pool, not fabricated personal preferences.
        var policyEpoch = (_watchHistoryService as WatchHistoryService)?.PolicyEpoch;
        var activeProfiles = _watchHistoryService.GetAllUserWatchProfiles().ToList();
        var enabledUsers = _watchHistoryService.GetAllUserIds();
        if (enabledUsers is null)
        {
            _pluginLog.LogWarning(LogCategory, "Discovery roster is unavailable; retaining cached pools without generating partial results.", null, _logger);
            return;
        }

        var enabled = enabledUsers.ToHashSet();
        activeProfiles.RemoveAll(profile => !enabled.Contains(profile.UserId));

        if (activeProfiles.Count == 0)
        {
            await ReconcileZeroProfilePoolsAsync(enabledUsers, policyEpoch, dryRun, cancellationToken).ConfigureAwait(false);
            return;
        }

        var profiledUsers = activeProfiles.Select(profile => profile.UserId).ToHashSet();
        var unavailableProfiles = enabledUsers.Where(user => !profiledUsers.Contains(user)).Distinct().ToArray();

        // Build exclusion set from the Jellyfin library plus the configured Arr instances
        ExclusionCommitStamp? exclusionScope = null;
        var excludedTmdbIds = await GetScopedCachedExclusionsCoreAsync(config, includeLibrary: true, scope => exclusionScope = scope, cancellationToken).ConfigureAwait(false);
        _pluginLog.LogDebug(
            LogCategory,
            $"Built exclusion set with {excludedTmdbIds.Count} TMDb IDs (library + Arr - per-user dismissed/requested merged later).",
            _logger);

        // Per-series total-episode-count map, built ONCE per discovery run and shared across all users.
        var seriesEpisodeCounts = _watchHistoryService.GetSeriesEpisodeCounts();
        var collectionMemberships = new Lazy<CollectionMembershipResolver.Snapshot?>(() => LoadCollectionMemberships(activeProfiles.SelectMany(profile => profile.WatchedItems)));

        // Process each user
        var allResults = new List<DiscoveryResult>(activeProfiles.Count);

        // Snapshot the previously-persisted pools once so a transient per-user failure can carry the user's
        // last-known-good pool forward instead of being wiped by the full-overwrite Save below. Keyed by user.
        var previousByUser = (await _cache.LoadAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(r => r.UserId);

        // Users whose pool in allResults is a carried-forward snapshot, not freshly generated this run. Their
        // items were already shown in a prior run, so they must be excluded from feedback recording to avoid
        // double-counting training signal.
        var carriedForwardUsers = new HashSet<Guid>();

        foreach (var user in unavailableProfiles)
        {
            if (previousByUser.TryGetValue(user, out var priorPool))
            {
                allResults.Add(priorPool.Clone());
                carriedForwardUsers.Add(user);
            }
        }

        var completedProfiles = 0;
        TaskWorkProgress.Report(progress, 10);
        foreach (var profile in activeProfiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var outcome = await TryGenerateForUserAsync(
                profile, config, connection, excludedTmdbIds, seriesEpisodeCounts, collectionMemberships, cancellationToken).ConfigureAwait(false);

            switch (outcome.Status)
            {
                case UserGenerationStatus.Generated:
                    allResults.Add(outcome.Result!);
                    break;

                case UserGenerationStatus.TransientFailure
                    when previousByUser.TryGetValue(profile.UserId, out var priorPool):
                    // Preserve the user's last-known-good pool; a transient hiccup must not empty their sidebar.
                    allResults.Add(priorPool.Clone());
                    carriedForwardUsers.Add(profile.UserId);
                    _pluginLog.LogDebug(
                        LogCategory,
                        $"Retained previous pool for user {profile.UserName} after a transient generation failure ({priorPool.Recommendations.Count} recommendations).",
                        _logger);
                    break;

                case UserGenerationStatus.TransientFailure:
                case UserGenerationStatus.EmptyByDesign:
                default:
                    // TransientFailure with no prior pool: nothing to lose. EmptyByDesign: correct to clear.
                    break;
            }

            TaskWorkProgress.Report(progress, 10 + ((80.0 * ++completedProfiles) / activeProfiles.Count));
        }

        await PersistGenerationOutcomeAsync(dryRun, allResults, carriedForwardUsers, excludedTmdbIds, exclusionScope, generationSourceScope, cancellationToken).ConfigureAwait(false);
        TaskWorkProgress.Report(progress, 100);
    }

    private async Task PersistGenerationOutcomeAsync(bool dryRun, List<DiscoveryResult> allResults, HashSet<Guid> carriedForwardUsers, HashSet<(int TmdbId, string MediaType)> excludedTmdbIds, ExclusionCommitStamp? exclusionScope, string? generationSourceScope, CancellationToken cancellationToken)
    {
        if (dryRun)
        {
            _pluginLog.LogInfo(
                LogCategory,
                $"[Dry Run] Would persist {allResults.Count} user results with {allResults.Sum(r => r.Recommendations.Count)} total recommendations.",
                _logger);
        }
        else
        {
            await PersistValidatedResultsAsync(
                allResults,
                carriedForwardUsers,
                snapshots =>
                {
                    if (UserSourceScope(Plugin.Instance?.Configuration) != generationSourceScope)
                    {
                        throw new IOException("The Seerr source changed before Discovery generation could commit.");
                    }

                    FilterCarriedPoolsAtCommit(snapshots, carriedForwardUsers, excludedTmdbIds, exclusionScope);
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void FilterCarriedPoolsAtCommit(IReadOnlyList<DiscoveryResult> snapshots, HashSet<Guid> carriedUsers, HashSet<(int TmdbId, string MediaType)> excluded, ExclusionCommitStamp? sourceScope)
    {
        if (sourceScope is null)
        {
            return;
        }

        var current = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var effective = excluded;
        if (!IsExclusionCommitStampCurrent(sourceScope))
        {
            effective = ExclusionSourceScope(current) == sourceScope.ArrScope ? sourceScope.ArrExclusions : [];
        }

        // A metadata revision/expiry can invalidate library aliases without
        // withdrawing still-configured Arr ownership. Never discard both together.
        foreach (var pool in snapshots.Where(pool => carriedUsers.Contains(pool.UserId)))
        {
            pool.Recommendations.RemoveAll(item => effective.Contains((item.TmdbId, NormalizeReconcileMediaType(item.MediaType))));
        }
    }

    private async Task ReconcileZeroProfilePoolsAsync(IReadOnlyCollection<Guid>? enabledUsers, long? policyEpoch, bool dryRun, CancellationToken cancellationToken)
    {
        if (enabledUsers is null)
        {
            _pluginLog.LogWarning(LogCategory, "Discovery roster is unavailable; retaining cached pools while all profiles are deferred.", null, _logger);
            return;
        }

        var previous = await _cache.LoadAsync(cancellationToken).ConfigureAwait(false);
        var enabled = enabledUsers.ToHashSet();
        var retained = previous.Where(pool => enabled.Contains(pool.UserId)).ToArray();
        if (dryRun || retained.Length == previous.Count)
        {
            return;
        }

        await _cache.SaveValidatedWithCompletionAsync(
            retained,
            _ => Task.CompletedTask,
            _ =>
            {
                if (policyEpoch != (_watchHistoryService as WatchHistoryService)?.PolicyEpoch)
                {
                    throw new IOException("The roster changed before zero-profile pool reconciliation could commit.");
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private ExclusionCommitStamp CaptureExclusionCommitStamp(string arrScope, PluginConfiguration config, HashSet<(int TmdbId, string MediaType)> arrExclusions)
        => new(arrScope, UserSourceScope(config), _titleMetadataCache?.MetadataLanguage, IsTraktAliasSourceAvailable(config), IsSimklAliasSourceAvailable(config), (_watchHistoryService as WatchHistoryService)?.LibraryEpoch, _titleMetadataCache?.CaptureExclusionStamp(), arrExclusions);

    private ExclusionCommitStamp? CaptureExclusionCommitStampIfNeeded(Action<ExclusionCommitStamp>? capture, string arrScope, PluginConfiguration config, HashSet<(int TmdbId, string MediaType)> arrExclusions)
        => capture is null ? null : CaptureExclusionCommitStamp(arrScope, config, arrExclusions.ToHashSet());

    private static void PublishExclusionCommitStamp(Action<ExclusionCommitStamp>? capture, ExclusionCommitStamp? stamp)
    {
        if (stamp is not null)
        {
            capture?.Invoke(stamp);
        }
    }

    private bool IsTraktAliasSourceAvailable(PluginConfiguration config)
        => config.TraktSourcingEnabled && (_titleMetadataCache?.TraktMetadataAvailable(config) ?? false);

    private bool IsSimklAliasSourceAvailable(PluginConfiguration config)
        => config.SimklSourcingEnabled && (_titleMetadataCache?.SimklMetadataAvailable(config) ?? false);

    private bool IsExclusionCommitStampCurrent(ExclusionCommitStamp stamp)
    {
        var current = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return ExclusionSourceScope(current) == stamp.ArrScope && UserSourceScope(current) == stamp.SeerrScope
            && _titleMetadataCache?.MetadataLanguage == stamp.Language && IsTraktAliasSourceAvailable(current) == stamp.TraktAvailable
            && IsSimklAliasSourceAvailable(current) == stamp.SimklAvailable
            && (_watchHistoryService as WatchHistoryService)?.LibraryEpoch == stamp.LibraryEpoch
            && (_titleMetadataCache?.IsExclusionStampCurrent(stamp.Metadata.GetValueOrDefault()) ?? true);
    }

    /// <inheritdoc />
    public Task<int> ReconcileRequestedItemsAsync(Guid jellyfinUserId, CancellationToken cancellationToken)
        => ReconcileRequestedItemsAsync(jellyfinUserId, CaptureSeerrConfiguration(Plugin.Instance?.Configuration), cancellationToken);

    private async Task<int> ReconcileRequestedItemsAsync(Guid jellyfinUserId, PluginConfiguration? config, CancellationToken cancellationToken)
    {
        if (jellyfinUserId == Guid.Empty)
        {
            return 0;
        }

        if (config == null
            || string.IsNullOrWhiteSpace(config.SeerrUrl)
            || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return 0;
        }

        var seerrUserId = await ResolveSeerrUserIdAsync(jellyfinUserId, config, cancellationToken).ConfigureAwait(false);
        if (seerrUserId is not > 0)
        {
            return 0;
        }

        var requestedKeys = await FetchRequestedKeysForSeerrUserAsync(
            config, seerrUserId.Value, cancellationToken).ConfigureAwait(false);
        if (requestedKeys is null || UserSourceScope(Plugin.Instance?.Configuration) != UserSourceScope(config))
        {
            return 0;
        }

        return await ApplyReconciliationAsync(jellyfinUserId, requestedKeys, UserSourceScope(config), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Records the intersection of a user's Seerr-requested keys with their cached recommendations as a positive feedback signal and marks each match as requested in the cache. Items already recorded as requested are skipped so repeated reconciliation does not rewrite the feedback file.
    /// </summary>
    /// <param name="jellyfinUserId">The Jellyfin user whose cache and feedback are updated.</param>
    /// <param name="requestedKeys">The user's requested (TmdbId, MediaType) keys fetched from Seerr.</param>
    /// <param name="sourceScope">The captured Seerr source whose feedback may be admitted.</param>
    /// <param name="cancellationToken">Scheduled-task cancellation, including cache-lock waits.</param>
    /// <returns>The number of cached recommendations newly reconciled.</returns>
    private async Task<int> ApplyReconciliationAsync(
        Guid jellyfinUserId,
        HashSet<(int TmdbId, string MediaType)> requestedKeys,
        string? sourceScope,
        CancellationToken cancellationToken)
    {
        var userResult = (await _cache.LoadAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(r => r.UserId.Equals(jellyfinUserId));
        if (UserSourceScope(Plugin.Instance?.Configuration) != sourceScope)
        {
            return 0;
        }

        ObservePreparedRequestSnapshot(jellyfinUserId, requestedKeys, sourceScope);

        var candidates = (userResult?.Recommendations ?? []).Where(rec => rec.TmdbId > 0)
            .Select(rec => (rec.TmdbId, MediaType: NormalizeReconcileMediaType(rec.MediaType))).ToHashSet();
        // A rejected receipt remains confirmed work even after fresh generation drops
        // its card. Retry only against this user's complete current Seerr request set.
        HashSet<(int TmdbId, string MediaType)> pendingRequests;
        try
        {
            pendingRequests = (_feedbackStore.GetPendingRequestedItems(jellyfinUserId) ?? new HashSet<(int, string)>()).ToHashSet();
            if (_feedbackStore is DiscoveryFeedbackStore durable)
            {
                pendingRequests.UnionWith(durable.GetPreparedRequestItems(jellyfinUserId, sourceScope));
            }
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            LogDiscoveryFailure("load pending requested items", ex);
            pendingRequests = new HashSet<(int, string)>();
        }

        candidates.UnionWith(pendingRequests);

        HashSet<(int TmdbId, string MediaType)> alreadyRecorded;
        try
        {
            alreadyRecorded = new HashSet<(int, string)>(_feedbackStore.GetRequestedItems(jellyfinUserId));
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            LogDiscoveryFailure("load already-requested items", ex);
            alreadyRecorded = [];
        }

        var reconciled = 0;
        foreach (var key in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (UserSourceScope(Plugin.Instance?.Configuration) != sourceScope)
            {
                break;
            }

            if (key.TmdbId <= 0 || (alreadyRecorded.Contains(key) && !pendingRequests.Contains(key)) || !requestedKeys.Contains(key))
            {
                continue;
            }

            if (await ReconcileSingleItemAsync(jellyfinUserId, key.TmdbId, key.MediaType, sourceScope, cancellationToken).ConfigureAwait(false))
            {
                reconciled++;
            }
        }

        if (reconciled > 0)
        {
            _pluginLog.LogInfo(
                LogCategory,
                $"Reconciled {reconciled} out-of-band Seerr request(s) into discovery for user {jellyfinUserId}.",
                _logger);
        }

        return reconciled;
    }

    private void ObservePreparedRequestSnapshot(Guid jellyfinUserId, IReadOnlySet<(int TmdbId, string MediaType)> requestedKeys, string? sourceScope)
    {
        if (_feedbackStore is not DiscoveryFeedbackStore originalStore)
        {
            return;
        }

        try
        {
            originalStore.ObserveCompleteRequestSnapshot(jellyfinUserId, requestedKeys, sourceScope);
        }
        catch (Exception exception) when (!exception.IsFatal() && exception is not OperationCanceledException)
        {
            LogDiscoveryFailure("retain unresolved request originals", exception);
        }
    }

    /// <summary>
    ///     Records durable feedback before marking the cache. Cancellation between the two
    ///     leaves the authoritative requested set intact; later delivery filters still exclude it.
    /// </summary>
    /// <param name="jellyfinUserId">The owning Jellyfin user.</param>
    /// <param name="tmdbId">The TMDb ID of the item.</param>
    /// <param name="mediaType">The normalized media type.</param>
    /// <param name="sourceScope">Captured Seerr provenance, rechecked before admitting a receipt.</param>
    /// <param name="cancellationToken">Scheduled-task cancellation honored by both persistence waits.</param>
    /// <returns><see langword="true"/> when the item was recorded without a fatal failure.</returns>
    private async Task<bool> ReconcileSingleItemAsync(Guid jellyfinUserId, int tmdbId, string mediaType, string? sourceScope, CancellationToken cancellationToken)
    {
        try
        {
            if (UserSourceScope(Plugin.Instance?.Configuration) != sourceScope)
            {
                return false;
            }

            // Record the durable feedback signal before touching the cache. The training signal is
            // the point of reconciliation, and GetRequestedItems reads only the feedback store, so a
            // later cache failure still leaves the item excluded from the view and from regeneration.
            // The reverse order would risk stamping the cache while the durable signal is lost.
            if (_feedbackStore is DiscoveryFeedbackStore durable
                && !await durable.ConfirmPreparedForTitleAsync(jellyfinUserId, tmdbId, mediaType, sourceScope, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            if (UserSourceScope(Plugin.Instance?.Configuration) != sourceScope)
            {
                return false;
            }

            var recorded = _feedbackStore is DiscoveryFeedbackStore original
                ? await original.RecordRequestedForSourceAsync(jellyfinUserId, tmdbId, mediaType, sourceScope, cancellationToken).ConfigureAwait(false)
                : await _feedbackStore.RecordRequestedAsync(jellyfinUserId, tmdbId, mediaType, cancellationToken).ConfigureAwait(false);
            if (!recorded)
            {
                return false;
            }

            if (UserSourceScope(Plugin.Instance?.Configuration) != sourceScope)
            {
                return false;
            }

            await _cache.MarkAsRequestedAsync(tmdbId, mediaType, jellyfinUserId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ex.IsFatal() && !cancellationToken.IsCancellationRequested)
        {
            LogDiscoveryFailure("record requested item", ex);
            return false;
        }
    }

    /// <summary>
    ///     Fetches the set of (TmdbId, MediaType) keys the given Seerr user has requested, paginating the requestedBy-scoped request endpoint. Returns null on any failure or incomplete fetch so callers treat a partial snapshot as "do nothing" rather than acting on truncated data.
    /// </summary>
    /// <param name="config">The plugin configuration providing the Seerr endpoint and key.</param>
    /// <param name="seerrUserId">The resolved Seerr user ID to scope the query to.</param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    /// <returns>The requested keys, or null when the fetch could not complete.</returns>
    private async Task<HashSet<(int TmdbId, string MediaType)>?> FetchRequestedKeysForSeerrUserAsync(
        PluginConfiguration config,
        int seerrUserId,
        CancellationToken cancellationToken)
    {
        Uri baseUri;
        string apiKey;
        try
        {
            (baseUri, apiKey) = ValidateSeerrConfig(config.SeerrUrl, _secretProtector.Unprotect(config.SeerrApiKey));
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            LogDiscoveryFailure("validate Seerr configuration", ex);
            return null;
        }

        var client = GetSeerrClient(config.SeerrSkipCertificateValidation);

        try
        {
            return await AccumulateRequestedKeysAsync(client, baseUri, apiKey, seerrUserId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException or ResponseTooLargeException)
        {
            LogDiscoveryFailure("fetch requested items", ex);
            return null;
        }
    }

    private void LogDiscoveryFailure(string operation, Exception exception)
        => _pluginLog.LogWarning(LogCategory, $"Seerr discovery: {operation} failed (HResult={exception.HResult}). Existing state remains retained.", null, _logger);

    /// <summary>
    ///     Pages through the requestedBy-scoped request endpoint, accumulating (TmdbId, MediaType) keys until the scan completes. Returns null when a page fetch fails or pagination metadata is inconsistent so the caller treats a partial snapshot as "do nothing".
    /// </summary>
    private async Task<HashSet<(int TmdbId, string MediaType)>?> AccumulateRequestedKeysAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        int seerrUserId,
        CancellationToken cancellationToken)
    {
        var keys = new HashSet<(int TmdbId, string MediaType)>();
        var skip = 0;

        for (var page = 0; page < ReconcileMaxPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pageResult = await FetchRequestedPageAsync(
                client, baseUri, apiKey, seerrUserId, skip, cancellationToken).ConfigureAwait(false);
            if (pageResult is null)
            {
                return null;
            }

            var results = pageResult.Results;
            if (results.Count == 0)
            {
                return keys;
            }

            AddRequestedKeys(keys, results);

            skip += ReconcilePageSize;
            var pageDecision = DecideReconcilePagination(results.Count, skip, pageResult.PageInfo.Results, page, seerrUserId);
            if (pageDecision == ReconcilePageDecision.Complete)
            {
                return keys;
            }

            if (pageDecision == ReconcilePageDecision.Incomplete)
            {
                return null;
            }
        }

        return keys;
    }

    /// <summary>
    ///     Adds the normalized (TmdbId, MediaType) key of each row with usable media to the accumulator.
    /// </summary>
    private static void AddRequestedKeys(HashSet<(int TmdbId, string MediaType)> keys, List<SeerrRequest> results)
    {
        foreach (var key in results
            .Select(item => item.Media)
            .Where(media => media != null && media.TmdbId > 0)
            .Select(media => (media!.TmdbId, NormalizeReconcileMediaType(media.MediaType))))
        {
            keys.Add(key);
        }
    }

    /// <summary>
    ///     Fetches and deserializes a single requestedBy-scoped request page. Returns null on any non-success status or unparseable body so the caller treats the whole snapshot as incomplete.
    /// </summary>
    private async Task<SeerrRequestPage?> FetchRequestedPageAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        int seerrUserId,
        int skip,
        CancellationToken cancellationToken)
    {
        var relPath = $"api/v1/request?take={ReconcilePageSize}&skip={skip}&sort=added&filter=all&requestedBy={seerrUserId}";
        using var request = BuildRequest(HttpMethod.Get, baseUri, relPath, apiKey);
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Reconcile: request page returned HTTP {(int)response.StatusCode} for Seerr user #{seerrUserId}.",
                _logger);
            return null;
        }

        var json = await HttpResponseReader.ReadLimitedAsync(response.Content, cancellationToken, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SeerrRequestPage>(json, JsonOptions);
    }

    /// <summary>
    ///     Decides whether pagination is done, must continue, or is inconsistent. A short page ends the scan. When the reported total is usable, exceeding it is an inconsistency the caller rejects; when the total is missing or zero we keep paging on a full page rather than trusting a bogus total and returning a truncated snapshot.
    /// </summary>
    private ReconcilePageDecision DecideReconcilePagination(int pageCount, int skip, int reportedTotal, int page, int seerrUserId)
    {
        if (pageCount < ReconcilePageSize)
        {
            return ReconcilePageDecision.Complete;
        }

        if (reportedTotal > 0)
        {
            if (skip == reportedTotal)
            {
                return ReconcilePageDecision.Complete;
            }

            if (skip > reportedTotal)
            {
                return ReconcilePageDecision.Incomplete;
            }
        }

        if (page == ReconcileMaxPages - 1)
        {
            // Hit the page cap without exhausting the result set; the snapshot is incomplete.
            _pluginLog.LogWarning(
                LogCategory,
                $"Reconcile: request pagination hit the {ReconcileMaxPages}-page cap for Seerr user #{seerrUserId}; skipping to avoid acting on a partial snapshot.",
                null,
                _logger);
            return ReconcilePageDecision.Incomplete;
        }

        return ReconcilePageDecision.Continue;
    }

    /// <summary>
    ///     Normalizes a media type to the lowercase "movie"/"tv" form used as the composite key across the feedback store and cache. Unknown or empty values collapse to "movie" to match DiscoveryFeedbackStore.
    /// </summary>
    private static string NormalizeReconcileMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return MediaTypeMovie;
        }

        var normalized = mediaType.Trim().ToLowerInvariant();
        return normalized == "tv" ? "tv" : MediaTypeMovie;
    }

    /// <summary>
    ///     Generates discovery recommendations for a single user, converting any non-fatal, non-cancellation failure into a logged warning and a <see cref="UserGenerationStatus.TransientFailure"/> outcome so one user's failure does not abort the whole run nor discard their last-known-good cached pool. A legitimately empty generation maps to <see cref="UserGenerationStatus.EmptyByDesign"/>.
    /// </summary>
    private async Task<UserGenerationOutcome> TryGenerateForUserAsync(
        UserWatchProfile profile,
        PluginConfiguration config,
        GenerationConnection connection,
        HashSet<(int TmdbId, string MediaType)> excludedTmdbIds,
        IReadOnlyDictionary<Guid, int> seriesEpisodeCounts,
        Lazy<CollectionMembershipResolver.Snapshot?> collectionMemberships,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await GenerateForUserAsync(
                profile, config, connection, excludedTmdbIds, seriesEpisodeCounts, collectionMemberships, cancellationToken).ConfigureAwait(false);

            return result != null
                ? new UserGenerationOutcome(UserGenerationStatus.Generated, result)
                : new UserGenerationOutcome(UserGenerationStatus.EmptyByDesign, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to generate discovery for user {profile.UserName}: {ex.Message}",
                ex,
                _logger);
            return new UserGenerationOutcome(UserGenerationStatus.TransientFailure, null);
        }
    }

    private async Task PersistValidatedResultsAsync(List<DiscoveryResult> allResults, HashSet<Guid> carriedForwardUsers, Action<IReadOnlyList<DiscoveryResult>>? beforeCommit, CancellationToken cancellationToken)
    {
        var retained = carriedForwardUsers.ToHashSet();
        var persisted = await _cache.SaveValidatedWithCompletionAsync(
            allResults,
            snapshot => CompletePersistedResultsAsync(snapshot, retained),
            beforeCommit ?? (_ => { }),
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!persisted)
        {
            _pluginLog.LogInfo(
                LogCategory,
                $"Discovery persistence/follow-up for {allResults.Count} user results was not confirmed within the wait budget. Admitted writes retain their own completion; rejected or failed writes produce no generation feedback.",
                _logger);
        }
    }

    private async Task CompletePersistedResultsAsync(IReadOnlyList<DiscoveryResult> allResults, HashSet<Guid> carriedForwardUsers)
    {
        // Completion belongs to the admitted cache writer, not the scheduled caller.
        // Both optional stores retain their existing bounded waits and writer limits.
        if (_titleMetadataCache is not null)
        {
            await _titleMetadataCache.SaveAsync(CancellationToken.None).ConfigureAwait(false);
        }

        _pluginLog.LogInfo(
            LogCategory,
            $"Persisted {allResults.Count} user results with {allResults.Sum(r => r.Recommendations.Count)} total recommendations.",
            _logger);

        // Record shown items in the feedback store for training data collection. Only record after successful persistence to prevent feedback/training state from referencing recommendations that never actually reached disk. Skip carried-forward pools: they were already recorded when first generated.
        foreach (var result in allResults)
        {
            if (carriedForwardUsers.Contains(result.UserId))
            {
                continue;
            }

            try
            {
                // Keep the established store contract; RecordShown is now explicitly a generation alias,
                // never evidence of a viewport impression. The displayed response supplies the exact generation time.
                if (!await _feedbackStore.RecordGeneratedAsync(result.UserId, result.UserName, result.Recommendations, result.GeneratedAt, CancellationToken.None).ConfigureAwait(false))
                {
                    _pluginLog.LogDebug(LogCategory, $"Optional generation feedback for {result.UserName} was not confirmed within the persistence budget.", _logger);
                }
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                _pluginLog.LogDebug(
                    LogCategory,
                    $"Failed to record feedback for user {result.UserName}: {ex.Message}",
                    _logger);
            }
        }
    }

    /// <inheritdoc />
    public Task<SeerrRequestResult> SubmitRequestAsync(
        int tmdbId,
        string mediaType,
        int? seerrUserId,
        int? serverId,
        int? profileId,
        string? rootFolder,
        CancellationToken cancellationToken)
        => SubmitCapturedRequestAsync(new CapturedSubmission(tmdbId, mediaType, seerrUserId, serverId, profileId, rootFolder, RequestSourceScope(Plugin.Instance?.Configuration)), cancellationToken);

    internal static string? RequestSourceScope(PluginConfiguration? configuration) => UserSourceScope(configuration);

    internal async Task<SeerrRequestResult> SubmitCapturedRequestAsync(CapturedSubmission submission, CancellationToken cancellationToken)
    {
        var tmdbId = submission.TmdbId;
        var mediaType = submission.MediaType;
        var seerrUserId = submission.SeerrUserId;
        var serverId = submission.ServerId;
        var profileId = submission.ProfileId;
        var rootFolder = submission.RootFolder;
        if (tmdbId <= 0)
        {
            return new(false, "Invalid TMDb ID.");
        }

        mediaType = mediaType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (mediaType is not (MediaTypeMovie or "tv"))
        {
            return new(false, "mediaType must be 'movie' or 'tv'.");
        }

        var config = CaptureSeerrConfiguration(Plugin.Instance?.Configuration);
        if (UserSourceScope(config) != submission.SourceScope)
        {
            return new(false, "Seerr configuration changed while the request was being validated. Please retry.");
        }

        if (config == null)
        {
            _pluginLog.LogWarning(LogCategory, PluginInstanceUnavailableMessage, null, _logger);
            return new(false, "Seerr is not configured.");
        }

        if (string.IsNullOrWhiteSpace(config.SeerrUrl)
            || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return new(false, "Seerr is not configured.");
        }

        var boundaryError = ValidateSubmitBoundaries(serverId, profileId, rootFolder);
        if (boundaryError != null)
        {
            return new(false, boundaryError);
        }

        Uri baseUri;
        string apiKey;
        try
        {
            (baseUri, apiKey) = ValidateSeerrConfig(config.SeerrUrl, _secretProtector.Unprotect(config.SeerrApiKey));
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Invalid Seerr configuration: {ex.Message}",
                ex,
                _logger);
            return new(false, "Invalid Seerr configuration.");
        }

        var client = GetSeerrClient(config.SeerrSkipCertificateValidation);
        var requestParams = new SeerrRequestParams(tmdbId, mediaType, seerrUserId, serverId, profileId, rootFolder, submission.SourceScope)
        {
            CheckAdmission = submission.CheckAdmission,
            BeforeSend = submission.BeforeSend,
            SendStarted = submission.SendStarted
        };
        var key = MetadataCacheKey(baseUri, apiKey, $"api/v1/{mediaType}/{tmdbId}");
        return await _requestCoordinator.ExecuteAsync(
            key,
            submittedWhileWaiting => VerifyAndSubmitRequestAsync(client, baseUri, apiKey, requestParams, submittedWhileWaiting, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<SeerrRequestResult> VerifyAndSubmitRequestAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        SeerrRequestParams requestParams,
        bool submittedWhileWaiting,
        CancellationToken cancellationToken)
    {
        if (UserSourceScope(Plugin.Instance?.Configuration) != requestParams.SourceScope)
        {
            return new(false, "Seerr configuration changed before request submission. Please retry.");
        }

        if (requestParams.CheckAdmission?.Invoke() is { } admissionError)
        {
            return admissionError;
        }

        SeerrTitleStatus status;
        try
        {
            status = await FetchTitleStatusAsync(client, (baseUri, apiKey), requestParams.TmdbId, requestParams.MediaType, null, cancellationToken, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderDeferredException)
        {
            return new SeerrRequestResult(false, "Seerr status check temporarily deferred. Please try again later.");
        }

        if (!status.Verified)
        {
            return new SeerrRequestResult(false, status.ErrorMessage ?? "Seerr status check failed. Please try again later.");
        }

        if (UserSourceScope(Plugin.Instance?.Configuration) != requestParams.SourceScope)
        {
            return new(false, "Seerr configuration changed during request verification. Please retry.");
        }

        if (requestParams.CheckAdmission?.Invoke() is { } currentAdmissionError)
        {
            return currentAdmissionError;
        }

        // A successful in-flight POST also proves the duplicate when Seerr's detail projection lags.
        // A failed status fetch never becomes success, even for a queued caller.
        var isMovie = requestParams.MediaType == MediaTypeMovie;
        if (submittedWhileWaiting || (isMovie && status.AlreadyRequested))
        {
            return SeerrRequestResult.ExistingRequest();
        }

        if (isMovie && status.AlreadyAvailable)
        {
            return new SeerrRequestResult(false, "This title is already available in Seerr.");
        }

        // TV title status cannot tell whether every season is covered. Seerr filters the
        // "all" payload per season and reports 202 only when no new season remains.
        return await SendSubmitRequestAsync(client, baseUri, apiKey, requestParams, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Serializes and POSTs the Seerr request payload, then maps the HTTP outcome to a result.
    /// </summary>
    /// <param name="client">The Seerr HTTP client.</param>
    /// <param name="baseUri">The validated Seerr base URI.</param>
    /// <param name="apiKey">The validated Seerr API key.</param>
    /// <param name="p">The cohesive Seerr request field group (TMDb ID, media type, and optional targeting).</param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    /// <returns>A success flag and a client-safe message.</returns>
    private async Task<SeerrRequestResult> SendSubmitRequestAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        SeerrRequestParams p,
        CancellationToken cancellationToken)
    {
        var tmdbId = p.TmdbId;
        var mediaType = p.MediaType;
        var seerrUserId = p.SeerrUserId;
        try
        {
            var payloadDict = BuildRequestPayload(tmdbId, mediaType, seerrUserId, p.ServerId, p.ProfileId, p.RootFolder);

            using var content = new StringContent(
                JsonSerializer.Serialize(payloadDict, JsonOptions),
                Encoding.UTF8,
                "application/json");

            using var request = BuildRequest(HttpMethod.Post, baseUri, "api/v1/request", apiKey, content);
            if (ValidateSubmitAdmission(p, cancellationToken) is { } admissionError)
            {
                return admissionError;
            }

            p.SendStarted?.Invoke();
            var (statusCode, body) = await ReadSubmissionResponseAsync(client, request, cancellationToken).ConfigureAwait(false);

            // Seerr reports duplicate creates as 409, and TV requests with no new seasons as 202.
            // Neither status alone proves a successful intent; confirm the same title freshly.
            var confirmation = string.Empty;
            if (statusCode is HttpStatusCode.Conflict or HttpStatusCode.Accepted)
            {
                var status = await FetchTitleStatusAsync(client, (baseUri, apiKey), tmdbId, mediaType, null, cancellationToken, cancellationToken).ConfigureAwait(false);
                if (status.Verified && status.AlreadyRequested)
                {
                    return SeerrRequestResult.ExistingRequest();
                }

                confirmation = ExistingRequestDiagnostic(status.Verified);
            }
            else if ((int)statusCode is >= 200 and < 300)
            {
                var userInfo = seerrUserId is > 0 ? $" (as user #{seerrUserId})" : string.Empty;
                _pluginLog.LogInfo(
                    LogCategory,
                    $"Request submitted: {mediaType} TMDb#{tmdbId}{userInfo}",
                    _logger);
                return new(true, "Request submitted successfully.");
            }

            _pluginLog.LogWarning(
                LogCategory,
                $"Request failed for TMDb#{tmdbId}: HTTP {(int)statusCode} - {confirmation}{body}",
                null,
                _logger);

            // Duplicate diagnostics use the confirmation outcome, not an unread
            // response body. Provider details never become a client-facing error.
            return new(false, $"Seerr returned HTTP {(int)statusCode}. Check the plugin log for details.")
            {
                SubmissionUncertain = (int)statusCode >= 500 || statusCode == HttpStatusCode.Accepted
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Request timed out for TMDb#{tmdbId}",
                ex,
                _logger);
            return new(false, "Request timed out.") { SubmissionUncertain = true };
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or ResponseTooLargeException)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Request failed for TMDb#{tmdbId}: {ex.Message}",
                ex,
                _logger);
            return new(false, "Request failed.") { SubmissionUncertain = true };
        }
    }

    private static SeerrRequestResult? ValidateSubmitAdmission(SeerrRequestParams request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.CheckAdmission?.Invoke() is { } admissionError)
        {
            return admissionError;
        }

        request.BeforeSend?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        if (UserSourceScope(Plugin.Instance?.Configuration) != request.SourceScope)
        {
            return new(false, "Seerr configuration changed while original submission evidence was being persisted. Please retry.");
        }

        return request.CheckAdmission?.Invoke();
    }

    private static string ExistingRequestDiagnostic(bool verified)
        => verified ? "Title status verified, but no existing request was confirmed." : "Existing-request confirmation could not be verified.";

    private static async Task<(HttpStatusCode Status, string Body)> ReadSubmissionResponseAsync(HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Accepted
            ? string.Empty
            : await ReadRequestErrorBodyAsync(response, cancellationToken).ConfigureAwait(false);
        // This scope releases exactly once before the independent confirmation GET.
        return (response.StatusCode, body);
    }

    private static Task<string> ReadRequestErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Accepted)
        {
            return Task.FromResult(string.Empty);
        }

        return HttpResponseReader.ReadLimitedAsync(response.Content, cancellationToken, HttpResponseReader.MetadataMaxBytes);
    }

    /// <summary>
    ///     Validates the numeric and path boundary constraints for a submit request. Returns an error message for a rejected numeric ID, or null when valid.
    /// </summary>
    private static string? ValidateSubmitBoundaries(int? serverId, int? profileId, string? rootFolder)
    {
        // Defensive boundary guard: reject negative IDs at the service boundary. DTO validation covers the controller path, but this method is public and may be called from other contexts (e.g., admin controller, future internal callers).
        if (serverId.HasValue && serverId.Value < 0)
        {
            return "serverId must be 0 or greater.";
        }

        if (profileId.HasValue && profileId.Value < 0)
        {
            return "profileId must be 0 or greater.";
        }

        if (!string.IsNullOrWhiteSpace(rootFolder)
            && (rootFolder.Contains("..", StringComparison.Ordinal)
                || rootFolder.StartsWith('~')
                || rootFolder.Any(c => char.IsControl(c))
                || rootFolder.Length > 512))
        {
            throw new ArgumentException("rootFolder contains invalid path content.", nameof(rootFolder));
        }

        return null;
    }

    /// <summary>
    ///     Builds the Overseerr/Jellyseerr request payload dictionary, including only the optional fields (seasons, userId, serverId, profileId, rootFolder) that apply.
    /// </summary>
    private static Dictionary<string, object> BuildRequestPayload(
        int tmdbId,
        string mediaType,
        int? seerrUserId,
        int? serverId,
        int? profileId,
        string? rootFolder)
    {
        var payloadDict = new Dictionary<string, object>
        {
            ["mediaType"] = mediaType,
            ["mediaId"] = tmdbId,
            ["is4k"] = false
        };

        // For TV requests, include "seasons": "all" to request all available seasons.
        if (mediaType == "tv")
        {
            payloadDict["seasons"] = "all";
        }

        if (seerrUserId is > 0)
        {
            payloadDict["userId"] = seerrUserId.Value;
        }

        if (serverId.HasValue)
        {
            payloadDict["serverId"] = serverId.Value;
        }

        if (profileId.HasValue)
        {
            payloadDict["profileId"] = profileId.Value;
        }

        if (!string.IsNullOrWhiteSpace(rootFolder))
        {
            payloadDict["rootFolder"] = rootFolder;
        }

        return payloadDict;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SeerrUser>> GetSeerrUsersAsync(CancellationToken cancellationToken)
    {
        return await GetCachedSeerrUsersAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Fetches the paginated Seerr user list and returns both the user roster and a flag indicating whether all pages were fetched successfully.
    /// </summary>
    private async Task<(IReadOnlyList<SeerrUser> Users, bool Complete)> FetchSeerrUsersInternalAsync(
        PluginConfiguration? config,
        CancellationToken cancellationToken)
    {
        if (config == null)
        {
            _pluginLog.LogWarning(LogCategory, PluginInstanceUnavailableMessage, null, _logger);
            return ([], false);
        }

        if (string.IsNullOrWhiteSpace(config.SeerrUrl)
            || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return ([], false);
        }

        Uri baseUri;
        string apiKey;
        try
        {
            (baseUri, apiKey) = ValidateSeerrConfig(config.SeerrUrl, _secretProtector.Unprotect(config.SeerrApiKey));
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            LogDiscoveryFailure("validate user roster configuration", ex);
            return ([], false);
        }

        var client = GetSeerrClient(config.SeerrSkipCertificateValidation);
        try
        {
            return await FetchAllUserPagesAsync(client, baseUri, apiKey, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            LogDiscoveryFailure("fetch user roster", ex);
            return ([], false);
        }
    }

    /// <summary>
    ///     Fetches the bounded roster without treating a partial population as a completed lookup.
    /// </summary>
    /// <param name="client">The Seerr HTTP client.</param>
    /// <param name="baseUri">The validated Seerr base URI.</param>
    /// <param name="apiKey">The validated Seerr API key.</param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    /// <returns>The accumulated users and whether all pages were fetched.</returns>
    private async Task<(IReadOnlyList<SeerrUser> Users, bool Complete)> FetchAllUserPagesAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var allUsers = new List<SeerrUser>();
        var skip = 0;
        const int take = 50;
        const int maxPages = 20; // Safety limit to prevent infinite loops
        var fetchComplete = true;
        var maximumReportedTotal = 0;

        for (var page = 0; page < maxPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (ok, pageResult) = await FetchUserPageAsync(
                client, baseUri, apiKey, take, skip, allUsers.Count, cancellationToken).ConfigureAwait(false);

            if (!ok || pageResult?.Results == null)
            {
                fetchComplete = false;
                break;
            }

            allUsers.AddRange(pageResult.Results);
            maximumReportedTotal = Math.Max(maximumReportedTotal, pageResult.PageInfo?.Results ?? 0);
            if (pageResult.Results.Count == 0 && allUsers.Count < maximumReportedTotal)
            {
                fetchComplete = false;
                break;
            }

            var completion = UserRosterPageCompletion(pageResult, allUsers.Count, take, skip);
            if (completion.Stop)
            {
                fetchComplete = completion.Complete;
                break;
            }

            skip += take;

            // Safety: if this is the last allowed iteration, mark as incomplete
            if (page == maxPages - 1)
            {
                _pluginLog.LogWarning(
                    LogCategory,
                    $"User list pagination hit the {maxPages}-page safety cap ({allUsers.Count} users fetched). Returning partial result.",
                    null,
                    _logger);
                fetchComplete = false;
            }
        }

        return (allUsers, fetchComplete);
    }

    private static (bool Stop, bool Complete) UserRosterPageCompletion(SeerrUserPage page, int fetched, int take, int skip)
    {
        var info = page.PageInfo;
        if (page.Results.Count == 0)
        {
            return (true, info is null || info.Results <= fetched);
        }

        var currentPage = (skip / take) + 1;
        if (info is not null && (info.Results < fetched || info.Pages < currentPage
            || info.Pages != (info.Results + take - 1) / take))
        {
            return (true, false);
        }

        if (page.Results.Count < take)
        {
            return (true, info is null || info.Results == fetched);
        }

        if (info is null)
        {
            return (true, false);
        }

        return (currentPage == info.Pages && info.Results == fetched, true);
    }

    /// <summary>
    ///     Fetches a single page of the Seerr user roster. Returns Ok = false on a non-success HTTP status (logged as a partial-result warning); otherwise returns the deserialized page.
    /// </summary>
    private async Task<(bool Ok, SeerrUserPage? Page)> FetchUserPageAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        int take,
        int skip,
        int fetchedSoFar,
        CancellationToken cancellationToken)
    {
        using var userRequest = BuildRequest(
            HttpMethod.Get,
            baseUri,
            $"api/v1/user?take={take}&skip={skip}&sort=displayname",
            apiKey,
            content: null);
        using var response = await client.SendAsync(userRequest, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"User list pagination failed at skip={skip}: HTTP {(int)response.StatusCode}. Returning partial result ({fetchedSoFar} users fetched so far).",
                null,
                _logger);
            return (false, null);
        }

        var json = await HttpResponseReader.ReadLimitedAsync(response.Content, cancellationToken, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
        var pageResult = JsonSerializer.Deserialize<SeerrUserPage>(json, JsonOptions);
        return (true, pageResult);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SeerrServiceInfo>> GetServiceInfoAsync(
        string serviceType,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(serviceType, RadarrServiceType, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(serviceType, SonarrServiceType, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unsupported service type '{serviceType}'. Expected 'radarr' or 'sonarr'.", nameof(serviceType));
        }

        var (services, _) = await GetServiceInfoWithStatusAsync(serviceType, cancellationToken).ConfigureAwait(false);
        return services;
    }

    /// <summary>
    ///     Internal variant of GetServiceInfoAsync that also returns a success flag indicating whether the fetch completed without errors.
    /// </summary>
    private async Task<(IReadOnlyList<SeerrServiceInfo> Services, bool Success)> GetServiceInfoWithStatusAsync(
        string serviceType,
        CancellationToken cancellationToken)
    {
        if (serviceType is not (RadarrServiceType or SonarrServiceType))
        {
            return ([], true);
        }

        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            _pluginLog.LogWarning(LogCategory, PluginInstanceUnavailableMessage, null, _logger);
            return ([], true);
        }

        if (string.IsNullOrWhiteSpace(config.SeerrUrl)
            || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            // Not configured is a valid state (not a transient failure)
            return ([], true);
        }

        Uri baseUri;
        string apiKey;
        try
        {
            (baseUri, apiKey) = ValidateSeerrConfig(config.SeerrUrl, _secretProtector.Unprotect(config.SeerrApiKey));
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Invalid Seerr configuration for service info ({serviceType}): {ex.Message}",
                ex,
                _logger);
            return ([], false);
        }

        var client = GetSeerrClient(config.SeerrSkipCertificateValidation);
        try
        {
            List<SeerrServiceInfo>? servers;
            using (var listRequest = BuildRequest(HttpMethod.Get, baseUri, $"api/v1/service/{serviceType}", apiKey))
            using (var listResponse = await client.SendAsync(listRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (!listResponse.IsSuccessStatusCode)
                {
                    _pluginLog.LogWarning(
                        LogCategory,
                        $"Failed to fetch Seerr {serviceType} services: HTTP {(int)listResponse.StatusCode}.",
                        null,
                        _logger);
                    return ([], false);
                }

                var listJson = await HttpResponseReader.ReadLimitedAsync(listResponse.Content, cancellationToken, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
                servers = JsonSerializer.Deserialize<List<SeerrServiceInfo>>(listJson, JsonOptions);
            }

            if (servers == null || servers.Count == 0)
            {
                // Successfully fetched but no servers configured
                return ([], true);
            }

            const int maxServerIterations = 10;
            var enrichedServers = new List<SeerrServiceInfo>();
            foreach (var server in servers.Take(maxServerIterations))
            {
                await EnrichServerDetailAsync(
                    client, baseUri, apiKey, serviceType, server, cancellationToken).ConfigureAwait(false);
                enrichedServers.Add(server);
            }

            return (enrichedServers, true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to fetch Seerr {serviceType} service info: {ex.Message}",
                ex,
                _logger);
            return ([], false);
        }
    }

    /// <summary>
    ///     Fetches the detail payload for a single Seerr service server and merges the profiles, root folders and active selections into .
    /// </summary>
    private async Task EnrichServerDetailAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        string serviceType,
        SeerrServiceInfo server,
        CancellationToken cancellationToken)
    {
        try
        {
            using var detailRequest = BuildRequest(
                HttpMethod.Get, baseUri, $"api/v1/service/{serviceType}/{server.Id}", apiKey);
            using var detailResponse = await client.SendAsync(detailRequest, cancellationToken).ConfigureAwait(false);

            if (detailResponse.IsSuccessStatusCode)
            {
                var detailJson = await HttpResponseReader.ReadLimitedAsync(detailResponse.Content, cancellationToken, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
                var detail = JsonSerializer.Deserialize<SeerrServiceInfo>(detailJson, JsonOptions);
                if (detail != null)
                {
                    server.Profiles = detail.Profiles ?? server.Profiles;
                    server.RootFolders = detail.RootFolders ?? server.RootFolders;
                    server.ActiveProfileId = detail.ActiveProfileId;
                    server.ActiveDirectory = detail.ActiveDirectory;
                }
            }
            else
            {
                _pluginLog.LogDebug(
                    LogCategory,
                    $"Failed to fetch profiles for {serviceType} server #{server.Id}: HTTP {(int)detailResponse.StatusCode}.",
                    _logger);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or TimeoutException or ResponseTooLargeException)
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Failed to fetch profiles for {serviceType} server #{server.Id}: {ex.Message}",
                _logger);
        }
    }

    /// <inheritdoc />
    public Task<int?> ResolveSeerrUserIdAsync(Guid jellyfinUserId, CancellationToken cancellationToken)
        => ResolveSeerrUserIdAsync(jellyfinUserId, CaptureSeerrConfiguration(Plugin.Instance?.Configuration), cancellationToken);

    private async Task<int?> ResolveSeerrUserIdAsync(Guid jellyfinUserId, PluginConfiguration? configuration, CancellationToken cancellationToken)
    {
        if (jellyfinUserId == Guid.Empty)
        {
            return null;
        }

        try
        {
            var seerrUsers = await GetCachedSeerrUsersAsync(configuration, cancellationToken).ConfigureAwait(false);
            if (seerrUsers.Count == 0)
            {
                // Empty list means either Seerr is unavailable or a partial fetch occurred. Return null - callers on the admin request path (DiscoveryController) treat this as "omit userId" which falls back to the API-key owner.
                return null;
            }

            var match = FindSeerrUserByJellyfinId(seerrUsers, jellyfinUserId);
            if (match != null)
            {
                _pluginLog.LogDebug(
                    LogCategory,
                    $"Resolved Jellyfin user {jellyfinUserId} to Seerr user #{match.Id} ({match.DisplayName}).",
                    _logger);
                return match.Id;
            }

            _pluginLog.LogDebug(
                LogCategory,
                $"No Seerr user found for Jellyfin user {jellyfinUserId}. Request will use API key owner.",
                _logger);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            LogDiscoveryFailure("resolve user from roster", ex);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<UserRequestPermissionResult> GetUserRequestPermissionsAsync(
        Guid jellyfinUserId,
        string mediaType,
        string serviceType,
        CancellationToken cancellationToken)
    {
        // Normalize inputs at the boundary to prevent case/whitespace mismatches
        // from silently falling into wrong permission paths or bypassing validation.
        mediaType = mediaType?.Trim().ToLowerInvariant() ?? string.Empty;
        serviceType = serviceType?.Trim().ToLowerInvariant() ?? string.Empty;

        if (mediaType is not (MediaTypeMovie or "tv"))
        {
            return new UserRequestPermissionResult
            {
                CanRequest = false,
                DeniedReason = "Invalid media type."
            };
        }

        if (serviceType is not (RadarrServiceType or SonarrServiceType))
        {
            return new UserRequestPermissionResult
            {
                CanRequest = false,
                DeniedReason = "Invalid service type."
            };
        }

        // Resolve the Jellyfin user to their Seerr account
        var seerrUsers = await GetCachedSeerrUsersAsync(cancellationToken).ConfigureAwait(false);
        var seerrUser = FindSeerrUserByJellyfinId(seerrUsers, jellyfinUserId);

        if (seerrUser == null)
        {
            // Distinguish between "no users fetched" (likely transient failure) and "user not found"
            var isTransient = seerrUsers.Count == 0;
            var deniedReason = isTransient
                ? "Could not verify your Seerr account. The Seerr server may be temporarily unavailable. Please try again."
                : "Your Jellyfin account is not linked to a Seerr account.";

            _pluginLog.LogDebug(
                LogCategory,
                $"Permission check: Jellyfin user {jellyfinUserId} - {deniedReason}",
                _logger);

            return new UserRequestPermissionResult
            {
                CanRequest = false,
                DeniedReason = deniedReason,
                IsTransient = isTransient
            };
        }

        // Check if the user has request permission for this media type
        if (!seerrUser.CanRequest(mediaType))
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Permission check: Seerr user #{seerrUser.Id} ({seerrUser.DisplayName}) lacks request permission for {mediaType}.",
                _logger);

            return new UserRequestPermissionResult
            {
                CanRequest = false,
                DeniedReason = "You do not have permission to submit requests."
            };
        }

        // Determine which quality profiles to expose. Distinguish between "no services configured" (empty result from a successful lookup) and "service lookup failed" (transient error).
        var (services, servicesFetchSucceeded) = await GetServiceInfoWithStatusAsync(serviceType, cancellationToken).ConfigureAwait(false);

        if (services.Count == 0)
        {
            if (!servicesFetchSucceeded)
            {
                // Transient failure: allow request with Seerr defaults (no profile selection).
                // Log for admin diagnostics but don't block the user.
                _pluginLog.LogDebug(
                    LogCategory,
                    $"Permission check: Service info lookup failed for {serviceType}. Allowing request with server defaults.",
                    _logger);
            }

            // No services configured or transient failure - user can still request with server defaults
            return new UserRequestPermissionResult
            {
                CanRequest = true,
                Profiles = []
            };
        }

        // Expose quality profiles: all profiles for advanced users, default only for normal users.
        var filterToDefault = !seerrUser.CanSelectQualityProfile();
        var profiles = BuildAllowedProfileList(services, filterToDefault);
        return new UserRequestPermissionResult
        {
            CanRequest = true,
            Profiles = profiles
        };
    }

    /// <summary>
    ///     Finds the <see cref="SeerrUser"/> matching the given Jellyfin user ID
    ///     using normalized GUID comparison (no hyphens, case-insensitive).
    /// </summary>
    private static SeerrUser? FindSeerrUserByJellyfinId(
        IReadOnlyList<SeerrUser> seerrUsers,
        Guid jellyfinUserId)
    {
        if (jellyfinUserId == Guid.Empty || seerrUsers.Count == 0)
        {
            return null;
        }

        // ToString("N") produces a 32-char lowercase hex string without hyphens.
        // This is the canonical format we compare against.
        var normalizedJellyfinId = jellyfinUserId.ToString("N");

        foreach (var user in seerrUsers)
        {
            if (string.IsNullOrWhiteSpace(user.JellyfinUserId))
            {
                continue;
            }

            // Fast path: if the Seerr ID is already 32 chars (no hyphens), compare directly without allocating a new string.
            var seerrId = user.JellyfinUserId;
            if (seerrId.Length == 32)
            {
                if (string.Equals(normalizedJellyfinId, seerrId, StringComparison.OrdinalIgnoreCase))
                {
                    return user;
                }
            }
            else if (seerrId.Length == 36)
            {
                // Has hyphens - must normalize (allocates, but only for 36-char IDs)
                var normalized = seerrId.Replace("-", string.Empty, StringComparison.Ordinal);
                if (string.Equals(normalizedJellyfinId, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return user;
                }
            }
        }

        return null;
    }

    /// <summary>
    ///     Builds the list of AllowedQualityProfile entries from the service info. When is true, only the server's active (default) profile is included per server - this is the path for normal users without advanced permissions.
    /// </summary>
    private static List<AllowedQualityProfile> BuildAllowedProfileList(
        IReadOnlyList<SeerrServiceInfo> services,
        bool filterToDefault)
    {
        var result = new List<AllowedQualityProfile>();

        foreach (var server in services)
        {
            if (filterToDefault)
            {
                AddDefaultProfileForServer(result, server);
            }
            else
            {
                AddAllProfilesForServer(result, server);
            }
        }

        return result;
    }

    /// <summary>
    ///     Adds only the server's active/default quality profile to . If Seerr does not report a resolvable active/default profile, nothing is added and the request path falls back to Seerr's own server defaults.
    /// </summary>
    private static void AddDefaultProfileForServer(List<AllowedQualityProfile> result, SeerrServiceInfo server)
    {
        // Normal users: only the server's active/default profile
        var defaultProfile = server.Profiles.FirstOrDefault(p => p.Id == server.ActiveProfileId);
        if (defaultProfile != null)
        {
            result.Add(new AllowedQualityProfile
            {
                ServerId = server.Id,
                ServerName = server.Name,
                ProfileId = defaultProfile.Id,
                ProfileName = defaultProfile.Name,
                IsDefault = true,
                RootFolder = server.ActiveDirectory
            });
        }

        // If Seerr does not report a resolvable active/default profile for this server, do not synthesize one from Profiles[0].
    }

    /// <summary>
    ///     Adds every profile on the server to , emitting one entry per allowed root folder so the controller's exact-match (ServerId, ProfileId, RootFolder) triple validation can accept any valid combination.
    /// </summary>
    private static void AddAllProfilesForServer(List<AllowedQualityProfile> result, SeerrServiceInfo server)
    {
        // Advanced users: all profiles on all servers. Expose each available root folder per profile so the user can select any valid combination.
        var rootFolderPaths = server.RootFolders
            .Where(rf => !string.IsNullOrEmpty(rf.Path))
            .Select(rf => rf.Path)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // If the server has no root folders reported (e.g., detail fetch failed),
        // fall back to ActiveDirectory to maintain backward compatibility.
        if (rootFolderPaths.Count == 0 && !string.IsNullOrEmpty(server.ActiveDirectory))
        {
            rootFolderPaths.Add(server.ActiveDirectory);
        }

        foreach (var profile in server.Profiles)
        {
            if (rootFolderPaths.Count > 0)
            {
                foreach (var rootPath in rootFolderPaths)
                {
                    result.Add(new AllowedQualityProfile
                    {
                        ServerId = server.Id,
                        ServerName = server.Name,
                        ProfileId = profile.Id,
                        ProfileName = profile.Name,
                        IsDefault = profile.Id == server.ActiveProfileId
                                    && string.Equals(rootPath, server.ActiveDirectory, StringComparison.Ordinal),
                        RootFolder = rootPath
                    });
                }
            }
            else
            {
                // No root folders at all - emit with empty RootFolder. SubmitMyRequest will reject any client-specified rootFolder for this profile, and the request falls back to Seerr's server-configured default.
                result.Add(new AllowedQualityProfile
                {
                    ServerId = server.Id,
                    ServerName = server.Name,
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    IsDefault = profile.Id == server.ActiveProfileId,
                    RootFolder = string.Empty
                });
            }
        }
    }

    /// <summary>
    ///     Returns the Seerr user list from the in-memory TTL cache, refreshing it from the Seerr API if the cache is expired or empty.
    /// </summary>
    private Task<IReadOnlyList<SeerrUser>> GetCachedSeerrUsersAsync(CancellationToken cancellationToken)
        => GetCachedSeerrUsersAsync(CaptureSeerrConfiguration(Plugin.Instance?.Configuration), cancellationToken);

    private async Task<IReadOnlyList<SeerrUser>> GetCachedSeerrUsersAsync(PluginConfiguration? config, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (config is null || string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey)
            || UserSourceScope(Plugin.Instance?.Configuration) != UserSourceScope(config))
        {
            return [];
        }

        var scope = UserSourceScope(config);
        BeforeRosterCacheSelection?.Invoke();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<(IReadOnlyList<SeerrUser> Users, bool Complete)> fetch;
            string? fetchScope;
            lock (_userCacheLock)
            {
                if (UserSourceScope(Plugin.Instance?.Configuration) != scope)
                {
                    return [];
                }

                if (_cachedSeerrUsers is not null && _cachedSeerrUsersScope == scope && DateTime.UtcNow < _cachedSeerrUsersExpiry)
                {
                    return _cachedSeerrUsers;
                }

                // Source changes also share the one background slot. Wait for an older scope
                // to settle, then retry this scope, rather than launching unbounded old workers.
                if (_inflightUserFetch is not { IsCompleted: false })
                {
                    _inflightUserScope = scope;
                    _inflightUserFetch = StartSeerrUserFetchAsync(config, scope);
                }

                fetch = _inflightUserFetch;
                fetchScope = _inflightUserScope;
            }

            var (users, complete) = await fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (fetchScope == scope)
            {
                return SelectCurrentRoster(scope, users, complete);
            }
        }
    }

    private static string? UserSourceScope(PluginConfiguration? config)
        => config is null ? null : TitleMetadataCache.SourceDigest(new MetadataSourceScope("seerr-roster", config.SeerrUrl, config.SeerrApiKey), config.SeerrSkipCertificateValidation.ToString());

    private static IReadOnlyList<SeerrUser> SelectCurrentRoster(string? scope, IReadOnlyList<SeerrUser> users, bool complete)
        => complete && UserSourceScope(Plugin.Instance?.Configuration) == scope ? users : [];

    private static PluginConfiguration? CaptureSeerrConfiguration(PluginConfiguration? config)
    {
        if (config is null)
        {
            return null;
        }

        return new PluginConfiguration
        {
            SeerrUrl = config.SeerrUrl, SeerrApiKey = config.SeerrApiKey, SeerrSkipCertificateValidation = config.SeerrSkipCertificateValidation
        };
    }

    // Starts a single shared roster fetch, publishes a successful complete result to the cache before the
    // task completes, and clears the in-flight slot once it settles. Publishing inside the task closes the
    // window where a caller arriving after the fetch settled but before the cache was written would start a
    // second fetch: by the time the task is observably complete the cache is already warm. An incomplete or
    // failed fetch writes nothing, so it stays on the retriable path and is never replayed from a settled task.
    // Runs on its own token so it is not cancelled by any one caller's token.
    private Task<(IReadOnlyList<SeerrUser> Users, bool Complete)> StartSeerrUserFetchAsync(PluginConfiguration config, string? scope)
    {
        Task<(IReadOnlyList<SeerrUser> Users, bool Complete)> fetch = FetchAndCacheSeerrUsersAsync(config, scope);
        _ = fetch.ContinueWith(
            _ =>
            {
                lock (_userCacheLock)
                {
                    // Clear only our own slot. A caller arriving after this fetch settles but before this
                    // continuation runs may have already installed a replacement fetch; wiping it would
                    // strand that fresh request and force the next caller to start a third one.
                    if (ReferenceEquals(_inflightUserFetch, fetch))
                    {
                        _inflightUserFetch = null;
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return fetch;
    }

    // Fetches the roster and, on a successful complete read, writes it to the cache before returning, so the
    // cache is warm the instant the shared task is observably complete.
    private async Task<(IReadOnlyList<SeerrUser> Users, bool Complete)> FetchAndCacheSeerrUsersAsync(PluginConfiguration config, string? scope)
    {
        (IReadOnlyList<SeerrUser> users, bool complete) = await FetchSeerrUsersInternalAsync(config, CancellationToken.None).ConfigureAwait(false);

        // Only cache complete, non-empty results to allow retry on the next call when Seerr is temporarily
        // unavailable or returns partial data.
        if (users.Count > 0 && complete)
        {
            lock (_userCacheLock)
            {
                if (UserSourceScope(Plugin.Instance?.Configuration) == scope)
                {
                    _cachedSeerrUsers = users;
                    _cachedSeerrUsersExpiry = DateTime.UtcNow.Add(SeerrUserCacheTtl);
                    _cachedSeerrUsersScope = scope;
                }
            }
        }

        return (users, complete);
    }

    private async Task<DiscoveryResult?> GenerateForUserAsync(
        UserWatchProfile profile,
        PluginConfiguration config,
        GenerationConnection connection,
        HashSet<(int TmdbId, string MediaType)> excludedTmdbIds,
        IReadOnlyDictionary<Guid, int> seriesEpisodeCounts,
        Lazy<CollectionMembershipResolver.Snapshot?> collectionMemberships,
        CancellationToken cancellationToken)
    {
        var referenceTimeUtc = DateTime.UtcNow;
        // Fold in any requests the user made outside discovery before building the exclusion set, so the fresh signal both excludes those items from this run and reaches training.
        if (config.RecommendationsTaskMode != TaskMode.DryRun)
        {
            await ReconcileRequestedItemsAsync(profile.UserId, connection.Configuration, cancellationToken).ConfigureAwait(false);
        }

        var genreCatalogVersion = GenreNormalizer.CatalogVersion;
        var genrePreferences = PreferenceBuilder.BuildGenrePreferenceVector(profile, seriesEpisodeCounts);

        var topGenres = genrePreferences
            .OrderByDescending(kv => kv.Value)
            .Take(3)
            .Select(kv => kv.Key)
            .ToList();

        var avgYear = ContentScoring.ComputeAverageYear(profile);
        var preferredPeople = BuildPreferredPeopleSet(profile);

        // Pre-build the genre exposure analysis ONCE per user.
        var genreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genrePreferences, profile);

        var isChildAccount = profile.MaxParentalRating.HasValue && profile.MaxParentalRating.Value <= ChildAccountMaxParentalRating;

        // Determine user's primary language for language-based discovery
        var primaryLanguage = GetPrimaryLanguageForDiscovery(profile);
        IReadOnlyDictionary<string, int> personalSeeds = isChildAccount ? new Dictionary<string, int>() : PersonalDiscoveryRetrieval.Seeds(profile, referenceTimeUtc);

        // An invalid Seerr configuration is not "no recommendations". We could not even try. Let it
        // propagate so TryGenerateForUserAsync classifies it as a transient failure and preserves the
        // user's last-known-good pool rather than clearing it. (In practice the global config check at the
        // top of GenerateDiscoveryRecommendationsAsync already guards the common blank-config case.)
        var (baseUri, apiKey) = ValidateSeerrConfig(connection.Url, _secretProtector.Unprotect(connection.ApiKey));

        var client = GetSeerrClient(connection.SkipCertificateValidation);
        var allCandidates = new List<TmdbDiscoverItem>();

        // Correct: /api/v1/discover/movies/genre/{genreId}?page=1 Correct: /api/v1/discover/movies/language/{language}?page=1 WRONG: /api/v1/discover/movies?genre=16&sortBy=...

        // Children retain the age-appropriate retrieval routes; certifications remain authoritative.
        if (isChildAccount)
        {
            await GatherChildCandidatesAsync(client, baseUri, apiKey, allCandidates, cancellationToken, requireSuccess: true).ConfigureAwait(false);
        }
        else if (topGenres.Count > 0 || personalSeeds.Count > 0)
        {
            await GatherNormalCandidatesAsync(client, baseUri, apiKey, topGenres, new PersonalRetrievalContext(primaryLanguage, personalSeeds), allCandidates, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await GatherColdStartCandidatesAsync(client, baseUri, apiKey, allCandidates, cancellationToken).ConfigureAwait(false);
        }

        // Add user-specific dismissed and previously requested items to the exclusion set.
        // Best-effort: failures don't break generation.
        var userExcluded = BuildUserExclusionSet(profile, excludedTmdbIds);
        var watched = GetSimklWatched(profile.UserId);
        AddSimklWatched(watched, allCandidates.Select(item => new DiscoveryRecommendation { TmdbId = item.Id, MediaType = item.MediaType, TitleMetadata = item.TitleMetadata }), userExcluded);

        // Deduplicate and filter (includes parental rating + year + quality post-filtering)
        var minVote = isChildAccount ? MinVoteAverageChild : MinVoteAverage;
        var uniqueCandidates = DeduplicateAndFilterAt(allCandidates, userExcluded, maxParentalRating: null, minVote, avgYear, isChildAccount, referenceTimeUtc);
        foreach (var candidate in uniqueCandidates)
        {
            candidate.PredictionOrigin = PredictionOrigin.SeerrPersonal;
            ExternalCandidateFeatureBuilder.CaptureSupplierInputs(candidate);
            _scoringReferences.AddOrUpdate(candidate, new(referenceTimeUtc));
        }

        await EnrichAndFilterRestrictedCandidatesAsync(client, baseUri, apiKey, uniqueCandidates, profile.MaxParentalRating, cancellationToken).ConfigureAwait(false);

        if (uniqueCandidates.Count == 0)
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"No viable candidates for user {profile.UserName} after filtering (parental={profile.MaxParentalRating}).",
                _logger);
            return null;
        }

        _pluginLog.LogDebug(
            LogCategory,
            $"User {profile.UserName}: {allCandidates.Count} raw candidates → {uniqueCandidates.Count} after filtering.",
            _logger);

        var recommendations = await ScoreCandidatesForUserAsync(
            new CandidateScoringContext
            {
                Profile = profile,
                ReferenceTimeUtc = referenceTimeUtc,
                CaptureLiveMetadataAcquisitions = true,
                Candidates = uniqueCandidates,
                TopGenres = topGenres,
                GenrePreferences = genrePreferences,
                GenreCatalogVersion = genreCatalogVersion,
                PreferredPeople = preferredPeople,
                AvgYear = avgYear,
                GenreExposure = genreExposure,
                SeriesEpisodeCounts = seriesEpisodeCounts,
                CollectionMemberships = collectionMemberships,
                Client = client,
                BaseUri = baseUri,
                ApiKey = apiKey,
                SimklWatched = watched,
            },
            cancellationToken).ConfigureAwait(false);

        return new DiscoveryResult
        {
            UserId = profile.UserId,
            UserName = profile.UserName,
            Recommendations = recommendations,
            GeneratedAt = referenceTimeUtc,
            TargetSeriesShare = MediaTypeBalance.TargetSeriesShare(profile)
        };
    }

    private async Task EnrichAndFilterRestrictedCandidatesAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        List<TmdbDiscoverItem> candidates,
        int? maximumRating,
        CancellationToken cancellationToken)
    {
        if (!maximumRating.HasValue || maximumRating.Value >= ParentalRatingHelper.UnrestrictedThreshold)
        {
            return;
        }

        if (_localization is null)
        {
            throw new InvalidOperationException("Jellyfin certification mapping is unavailable.");
        }

        var fetched = await EnrichRequiredMetadataAsync(client, baseUri, apiKey, candidates, cancellationToken).ConfigureAwait(false);
        RequireCompleteLocalAdmission(fetched);
        if (candidates.Count > 0 && fetched.EnrichedKeys.Count == 0)
        {
            throw new HttpRequestException("No provider certification metadata could be fetched.");
        }

        candidates.RemoveAll(candidate => candidate.IsAlreadyAvailable || ParentalRatingHelper.ShouldExclude(candidate, maximumRating));
        if (!fetched.Complete && candidates.Count == 0)
        {
            throw new HttpRequestException("Certification enrichment was incomplete; no safe replacement pool could be verified.");
        }
    }

    /// <summary>
    ///     Validates the configured Seerr connection used by external candidate scoring, returning the
    ///     reachable base URL and API key or null when the configuration cannot produce a valid connection.
    /// </summary>
    /// <param name="config">The Seerr configuration whose connection must be validated.</param>
    /// <returns>The validated connection coordinates, or null when validation failed.</returns>
    private (Uri BaseUri, string ApiKey)? TryResolveExternalSeerrCredentials(PluginConfiguration config)
    {
        try
        {
            return ValidateSeerrConfig(config.SeerrUrl, _secretProtector.Unprotect(config.SeerrApiKey));
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            _pluginLog.LogWarning(LogCategory, $"External scoring: invalid Seerr configuration: {ex.Message}", logger: _logger);
            return null;
        }
    }

    private (Uri BaseUri, string ApiKey)? ResolveConfiguredExternalSeerrCredentials(PluginConfiguration config)
        => !string.IsNullOrWhiteSpace(config.SeerrUrl) && !string.IsNullOrWhiteSpace(config.SeerrApiKey)
            ? TryResolveExternalSeerrCredentials(config)
            : null;

    /// <inheritdoc />
    public async Task<DiscoveryResult?> ScoreExternalCandidatesAsync(
        Guid jellyfinUserId,
        IReadOnlyList<ExternalDiscoveryCandidate> candidates,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        cancellationToken.ThrowIfCancellationRequested();
        if (candidates.Count == 0)
        {
            return null;
        }

        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            _pluginLog.LogDebug(LogCategory, "External scoring skipped: plugin configuration is unavailable.", _logger);
            return null;
        }

        RequireExternalScoringCapacity();

        var profile = _watchHistoryService.GetUserWatchProfile(jellyfinUserId);
        if (profile is null)
        {
            _pluginLog.LogDebug(LogCategory, "External scoring skipped: no watch profile for the user.", _logger);
            return null;
        }

        var referenceTimeUtc = DateTime.UtcNow;
        var seriesEpisodeCounts = _watchHistoryService.GetSeriesEpisodeCounts();
        var genreCatalogVersion = GenreNormalizer.CatalogVersion;
        var genrePreferences = PreferenceBuilder.BuildGenrePreferenceVector(profile, seriesEpisodeCounts);
        var topGenres = genrePreferences
            .OrderByDescending(kv => kv.Value)
            .Take(3)
            .Select(kv => kv.Key)
            .ToList();

        var avgYear = ContentScoring.ComputeAverageYear(profile);
        var preferredPeople = BuildPreferredPeopleSet(profile);
        var genreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genrePreferences, profile);
        var isChildAccount = profile.MaxParentalRating.HasValue && profile.MaxParentalRating.Value <= ChildAccountMaxParentalRating;

        var credentials = ResolveConfiguredExternalSeerrCredentials(config);
        var baseUri = credentials?.BaseUri;
        var apiKey = credentials?.ApiKey;

        // Score external candidates through the same exclusion + parental + quality filter as local
        // ones, so owned titles are never suggested or offered for duplicate requests.
        var mapped = candidates.Select(ToTmdbItem).ToList();
        foreach (var candidate in mapped)
        {
            _scoringReferences.AddOrUpdate(candidate, new(referenceTimeUtc));
        }

        ApplyExternalCandidateMetadata(mapped, config, referenceTimeUtc);

        var mappedCount = mapped.Count;
        mapped = ConsolidateCandidates(mapped);
        bool? actualPosterPolicy = credentials.HasValue ? config.SeerrSkipCertificateValidation : null;
        var client = actualPosterPolicy.HasValue ? GetSeerrClient(actualPosterPolicy.Value) : null;
        var enrichedKeys = new HashSet<(int TmdbId, string MediaType)>();
        if (profile.MaxParentalRating.HasValue && profile.MaxParentalRating.Value < ParentalRatingHelper.UnrestrictedThreshold)
        {
            if (client is null || baseUri is null || apiKey is null)
            {
                _pluginLog.LogDebug(LogCategory, "Restricted external discovery withheld: authoritative certification source is unavailable.", _logger);
                return null;
            }

            var required = await EnrichRequiredMetadataAsync(client, baseUri, apiKey, mapped, cancellationToken, rankBasedOrdering: true).ConfigureAwait(false);
            RequireCompleteLocalAdmission(required);
            enrichedKeys = required.EnrichedKeys;
            // Fail closed for restricted profiles: without enriched genres the parental blacklist cannot
            // judge, so drop items the enrichment could not reach rather than risk restricted titles.
            mapped.RemoveAll(c => !enrichedKeys.Contains((c.Id, c.MediaType)));
        }

        var watched = GetSimklWatched(jellyfinUserId);
        var identities = mapped.Select(item => new DiscoveryRecommendation { TmdbId = item.Id, MediaType = item.MediaType, TitleMetadata = item.TitleMetadata }).ToList();
        var userExcluded = await CollectUnavailableTitlesAsync(profile, config, identities, watched, cancellationToken).ConfigureAwait(false);
        if (userExcluded is null)
        {
            return null;
        }

        // Mapping can discard the source's own IMDb and TVDB ids, so the original candidates are matched as well.
        AddSimklWatched(watched, candidates.Select(ToIdentity), userExcluded);

        // The Trakt tab preserves Trakt's own ranking, so our soft quality floors (minimum rating, minimum
        // year) must not silently prune what Trakt deliberately surfaced. Disable both for this path by passing
        // 0 - ComputeMinYear returns 0 when avgYear is 0. The real avgYear still flows into the scoring context
        // below as a feature input; only the filter thresholds are relaxed. Hard filters (parental, owned,
        // excluded set, dedup) stay fully active.
        var uniqueCandidates = DeduplicateAndFilterAt(mapped, userExcluded, profile.MaxParentalRating, minVoteAverage: 0, avgYear: 0, isChildAccount, referenceTimeUtc);
        if (uniqueCandidates.Count == 0)
        {
            // The stage counts make an ownership-exclusion collapse (every candidate already owned) distinguishable
            // from an empty input, an enrichment drop, or the parental/dedup filter. mappedCount is the raw total
            // before the restricted-profile enrichment gate (RemoveAll above), so the real candidate count stays
            // visible even when the enrichment gate removed everything. The parental and dedup pruning happens
            // inside DeduplicateAndFilter, so it is folded into the "after filter" count, not the enrichment delta.
            _pluginLog.LogDebug(
                LogCategory,
                $"External scoring: {mappedCount} mapped, {mapped.Count} after enrichment → 0 after filter (exclusions={userExcluded.Count}, enriched={enrichedKeys.Count}, parental={profile.MaxParentalRating}).",
                _logger);
            return null;
        }

        _pluginLog.LogDebug(
            LogCategory,
            $"External scoring: {mapped.Count} mapped → {uniqueCandidates.Count} after filter (exclusions={userExcluded.Count}).",
            _logger);

        var recommendations = await ScoreCandidatesForUserAsync(
            new CandidateScoringContext
            {
                Profile = profile,
                Candidates = uniqueCandidates,
                ReferenceTimeUtc = referenceTimeUtc,
                CaptureLiveMetadataAcquisitions = true,
                TopGenres = topGenres,
                GenrePreferences = genrePreferences,
                GenreCatalogVersion = genreCatalogVersion,
                PreferredPeople = preferredPeople,
                AvgYear = avgYear,
                GenreExposure = genreExposure,
                SeriesEpisodeCounts = seriesEpisodeCounts,
                Client = client,
                BaseUri = baseUri,
                ApiKey = apiKey,

                // Preserve the external source's own ranking (e.g. Trakt's recommendation order) instead of
                // re-ranking by our local score; the score still shows on the card as supporting info.
                RankBasedOrdering = true,
                SimklWatched = watched,
            },
            cancellationToken).ConfigureAwait(false);

        if (recommendations.Count == 0)
        {
            return null;
        }

        // Keep the per-item feature reason that BuildRecommendation computed (e.g. "reasonGenre: Sci-Fi") so the
        // card explains WHY this title fits the user. The Trakt tab itself signals the source, so no generic
        // source stamp is layered on top (that would clobber the feature reason the card now shows).

        return new DiscoveryResult
        {
            UserId = profile.UserId,
            UserName = profile.UserName,
            Recommendations = recommendations,
            GeneratedAt = referenceTimeUtc,
            ActualPosterSkipCertificateValidation = actualPosterPolicy
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<(int TmdbId, string MediaType)>?> GetUnavailableTitlesAsync(Guid jellyfinUserId, IReadOnlyList<ExternalDiscoveryCandidate> candidates, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        cancellationToken.ThrowIfCancellationRequested();
        var profile = new UserWatchProfile { UserId = jellyfinUserId, UserName = jellyfinUserId.ToString() };
        return await CollectUnavailableTitlesAsync(
            profile,
            Plugin.Instance?.Configuration ?? new PluginConfiguration(),
            candidates.Select(ToIdentity).ToList(),
            GetSimklWatched(jellyfinUserId),
            cancellationToken).ConfigureAwait(false);
    }

    private static DiscoveryRecommendation ToIdentity(ExternalDiscoveryCandidate candidate)
        => new() { TmdbId = candidate.TmdbId, MediaType = NormalizeReconcileMediaType(candidate.MediaType), TitleMetadata = candidate.TitleMetadata };

    // Null when the user's feedback cannot be read.
    private async Task<HashSet<(int TmdbId, string MediaType)>?> CollectUnavailableTitlesAsync(
        UserWatchProfile profile,
        PluginConfiguration config,
        List<DiscoveryRecommendation> titles,
        SimklWatchedSet watched,
        CancellationToken cancellationToken)
    {
        var sharedExclusions = await GetCachedExclusionsCoreAsync(config, includeLibrary: false, cancellationToken).ConfigureAwait(false);
        AddCurrentLibraryOwnership(titles, sharedExclusions, cancellationToken);
        var unavailable = TryBuildExternalExclusionSet(profile, sharedExclusions);
        if (unavailable is null)
        {
            return null;
        }

        // Drop anything our own local discovery already recommends to this user, so an external tab never
        // duplicates a title the "For you" tab is already showing. Best-effort: a cache miss or read failure
        // must not break external scoring.
        await AddOwnRecommendationExclusionsAsync(profile.UserId, unavailable, cancellationToken).ConfigureAwait(false);
        AddSimklWatched(watched, titles, unavailable);
        return unavailable;
    }

    private SimklWatchedSet GetSimklWatched(Guid jellyfinUserId)
    {
        try
        {
            return SimklWatched.Get(jellyfinUserId);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // Only the type is logged: a message could quote the history.
            _pluginLog.LogWarning(LogCategory, $"SIMKL history unavailable ({ex.GetType().Name}); continuing with the other filters.", logger: _logger);
            return SimklWatchedSet.Empty;
        }
    }

    // Titles are added under their own TMDb id, also when only their IMDb or TVDB id is in the history.
    private void AddSimklWatched(SimklWatchedSet watched, IEnumerable<DiscoveryRecommendation> titles, HashSet<(int TmdbId, string MediaType)> excluded)
    {
        if (ReferenceEquals(watched, SimklWatchedSet.Empty))
        {
            return;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        foreach (var title in titles)
        {
            var mediaType = NormalizeReconcileMediaType(title.MediaType);
            if (watched.Contains(title.TmdbId, mediaType, title.ImdbId, title.TvdbId ?? 0)
                || IsSimklWatched(watched, title.TmdbId, mediaType, title.TitleMetadata)
                || IsSimklWatched(watched, title.TmdbId, mediaType, _titleMetadataCache?.Get(config, title.TmdbId, mediaType)))
            {
                excluded.Add((title.TmdbId, mediaType));
            }
        }
    }

    private static bool IsSimklWatched(SimklWatchedSet watched, int tmdbId, string mediaType, TitleMetadataSnapshot? metadata)
    {
        // Metadata of another title must not lend its ids to this one.
        var links = metadata is not null && metadata.MediaType == mediaType && (metadata.TmdbId <= 0 || metadata.TmdbId == tmdbId) ? metadata : null;
        return watched.Contains(tmdbId, mediaType, TitleProviderIdentity.NormalizeImdb(links?.ImdbId), links?.TvdbId ?? 0);
    }

    /// <inheritdoc />
    public DiscoveryResult FilterConsumedItems(Guid jellyfinUserId, DiscoveryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var policy = CurrentParentalPolicy(jellyfinUserId);
        var certificationCountry = CurrentCertificationCountry();
        if (!policy.Available)
        {
            return new DiscoveryResult { UserId = jellyfinUserId, GeneratedAt = result.GeneratedAt, RefreshDeferred = true };
        }

        var excluded = ConsumedItemKeys(jellyfinUserId, out var feedbackAvailable) ?? [];
        if (!feedbackAvailable)
        {
            // Keep the persisted pool intact, but unknown durable exclusions cannot
            // authorize an unfiltered delivery while the initial read is unavailable.
            return new DiscoveryResult { UserId = jellyfinUserId, UserName = result.UserName, GeneratedAt = result.GeneratedAt, RefreshDeferred = true };
        }

        var libraryEpoch = (_watchHistoryService as WatchHistoryService)?.LibraryEpoch;
        var ownershipConfig = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var ownershipStamp = CaptureExclusionCommitStamp(ExclusionSourceScope(ownershipConfig), ownershipConfig, []);
        AddCurrentLibraryOwnership(result.Recommendations, excluded);
        var targetSeriesShare = result.TargetSeriesShare.HasValue ? CurrentMediaTarget(jellyfinUserId) : null;
        var feedbackRevision = (_feedbackStore as DiscoveryFeedbackStore)?.ServingRevision;
        var policyEpoch = (_watchHistoryService as WatchHistoryService)?.PolicyEpoch;
        var currentFeedback = ConsumedItemKeys(jellyfinUserId, out feedbackAvailable);
        if (!feedbackAvailable)
        {
            return new DiscoveryResult { UserId = jellyfinUserId, UserName = result.UserName, GeneratedAt = result.GeneratedAt, RefreshDeferred = true };
        }

        excluded.UnionWith(currentFeedback ?? []);
        AddSimklWatched(GetSimklWatched(jellyfinUserId), result.Recommendations, excluded);

        policy = CurrentParentalPolicy(jellyfinUserId);
        if (!policy.Available)
        {
            return new DiscoveryResult { UserId = jellyfinUserId, UserName = result.UserName, GeneratedAt = result.GeneratedAt, RefreshDeferred = true };
        }

        if (feedbackRevision != (_feedbackStore as DiscoveryFeedbackStore)?.ServingRevision
            || policyEpoch != (_watchHistoryService as WatchHistoryService)?.PolicyEpoch
            || libraryEpoch != (_watchHistoryService as WatchHistoryService)?.LibraryEpoch
            || !IsExclusionCommitStampCurrent(ownershipStamp))
        {
            // These cheap versions close the last cross-lookup handoff. A changed
            // view defers delivery instead of alternating unbounded rereads.
            return new DiscoveryResult { UserId = jellyfinUserId, UserName = result.UserName, GeneratedAt = result.GeneratedAt, RefreshDeferred = true };
        }

        var filtered = new DiscoveryResult
        {
            UserId = result.UserId,
            UserName = result.UserName,
            ActualPosterSkipCertificateValidation = result.ActualPosterSkipCertificateValidation,
            Recommendations = result.Recommendations.Where(recommendation =>
                IsCertifiedForPolicy(recommendation, policy.MaximumRating, certificationCountry) && !IsConsumed(recommendation, excluded)).ToList(),
            TargetSeriesShare = targetSeriesShare,
            GeneratedAt = result.GeneratedAt,
            RefreshDeferred = result.RefreshDeferred
        };
        if (policy.MaximumRating.HasValue && policy.MaximumRating.Value < ParentalRatingHelper.UnrestrictedThreshold
            && certificationCountry != CurrentCertificationCountry())
        {
            filtered.Recommendations = [];
            filtered.RefreshDeferred = true;
        }

        if (filtered.TargetSeriesShare.HasValue)
        {
            // Balance the visible prefix after current policy/request filtering. Pool
            // sorting alone would lose the mix when the controllers take their first page.
            var visible = DiscoverySelection.Select(filtered.Recommendations, MaxVisiblePerUser, targetSeriesShare: filtered.TargetSeriesShare);
            var keys = visible.Select(item => (item.TmdbId, item.MediaType)).ToHashSet();
            filtered.Recommendations = visible.Concat(filtered.Recommendations.Where(item => !keys.Contains((item.TmdbId, item.MediaType))
                && ScoringHelper.IsContentEligible(item.ScoringFeatures) && (!item.IsPersonalized || item.Score >= DiscoverySelection.MinimumPersonalScore))).ToList();
        }

        return filtered;
    }

    private double? CurrentMediaTarget(Guid jellyfinUserId)
    {
        try
        {
            // Reuse the authoritative current library/user boundary. A persisted
            // generation's profile cannot certify exclusions or taste changes today.
            return _watchHistoryService.GetCurrentMediaTarget(jellyfinUserId);
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            _pluginLog.LogDebug(LogCategory, "Current media preference unavailable; retaining eligible candidates without a stale format target.", _logger);
            return null;
        }
    }

    private void AddCurrentLibraryOwnership(List<DiscoveryRecommendation> candidates, HashSet<(int TmdbId, string MediaType)> excluded, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (candidates.Count == 0)
        {
            return;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var requested = candidates.Select(item => (item.TmdbId, MediaType: NormalizeReconcileMediaType(item.MediaType))).ToHashSet();
        var identities = candidates.Select(item => CandidateOwnershipIdentity(item, config)).ToArray();
        var providerIds = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(string provider, string id)
        {
            if (!providerIds.TryGetValue(provider, out var ids))
            {
                ids = [];
                providerIds[provider] = ids;
            }

            ids.Add(id);
        }

        foreach (var metadata in identities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Add("Tmdb", metadata.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (metadata.TvdbId > 0)
            {
                Add("Tvdb", metadata.TvdbId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (metadata.ImdbId is { } imdb)
            {
                Add("Imdb", imdb);
            }
        }

        try
        {
            // Ownership deliberately spans hidden/admin-excluded libraries, but only
            // identity metadata is read; virtual stubs do not establish ownership.
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series], Recursive = true,
                HasAnyProviderIds = providerIds.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray())
            });
            excluded.UnionWith(TitleProviderIdentity.ResolveTmdbKeys(items.Where(item => !_virtualItemDetector.IsVirtual(item)), _titleMetadataCache, config, cancellationToken).Where(requested.Contains));
            AddCandidateAliasOwnership(items, identities, excluded, config, cancellationToken);
        }
        catch (Exception exception) when (!exception.IsFatal() && exception is not OperationCanceledException)
        {
            _pluginLog.LogDebug(LogCategory, "Current Discovery ownership verification unavailable; retaining known request exclusions.", _logger);
        }
    }

    private void AddCandidateAliasOwnership(IEnumerable<BaseItem> items, TitleMetadataSnapshot[] identities, HashSet<(int TmdbId, string MediaType)> excluded, PluginConfiguration config, CancellationToken cancellationToken)
    {
        foreach (var item in items.Where(item => item is Movie or Series && !_virtualItemDetector.IsVirtual(item)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TmdbLibraryMapper.TryGetTmdbId(item, out _))
            {
                continue;
            }

            var alias = new TitleMetadataSnapshot { MediaType = item is Series ? "tv" : MediaTypeMovie, TvdbId = TitleProviderIdentity.Tvdb(item), ImdbId = TitleProviderIdentity.Imdb(item) };
            var matches = identities.Where(identity => TitleProviderIdentity.Compatible(identity, alias) && TitleProviderIdentity.SharesIdentity(identity, alias))
                .Select(identity => (identity.TmdbId, identity.MediaType)).Distinct().Take(2).ToArray();
            if (matches.Length != 1)
            {
                continue;
            }

            // Retained card metadata can locate a copy, but only a unique current
            // configured alias may establish ownership of its typed title.
            var current = _titleMetadataCache?.Get(config, 0, alias.MediaType, alias.TvdbId, alias.ImdbId);
            if (current is not null && (current.TmdbId, current.MediaType) == matches[0])
            {
                excluded.Add(matches[0]);
            }
        }
    }

    private TitleMetadataSnapshot CandidateOwnershipIdentity(DiscoveryRecommendation item, PluginConfiguration config)
    {
        var type = NormalizeReconcileMediaType(item.MediaType);
        var exact = _titleMetadataCache?.Get(config, item.TmdbId, type);
        var supplied = item.TitleMetadata is { } original ? TitleMetadataCache.FreshProjection(original, DateTime.UtcNow) : null;
        var compatible = supplied is not null && supplied.MediaType == type && (supplied.TmdbId <= 0 || supplied.TmdbId == item.TmdbId)
            && (exact is null || TitleProviderIdentity.Compatible(exact, supplied));
        var metadata = exact;
        if (compatible)
        {
            metadata = TitleMetadataMerger.CombineCurrentObservations(exact is null ? [supplied!] : [exact, supplied!], DateTime.UtcNow);
        }

        return new TitleMetadataSnapshot { TmdbId = item.TmdbId, MediaType = type, TvdbId = metadata?.TvdbId ?? 0, ImdbId = metadata?.ImdbId };
    }

    private HashSet<(int TmdbId, string MediaType)>? ConsumedItemKeys(Guid jellyfinUserId, out bool available)
    {
        available = true;
        HashSet<(int TmdbId, string MediaType)>? excluded = null;
        try
        {
            // Pending first preserves a receipt across its later durable handoff.
            var pending = _feedbackStore.GetPendingRequestedItems(jellyfinUserId);
            if (pending is { Count: > 0 })
            {
                excluded = new HashSet<(int TmdbId, string MediaType)>(pending);
            }

            var dismissed = _feedbackStore.GetDismissedItems(jellyfinUserId);
            var requested = _feedbackStore.GetRequestedItems(jellyfinUserId);
            if ((dismissed?.Count ?? 0) > 0 || (requested?.Count ?? 0) > 0)
            {
                excluded ??= new HashSet<(int TmdbId, string MediaType)>();
                if (dismissed is not null)
                {
                    excluded.UnionWith(dismissed);
                }

                if (requested is not null)
                {
                    excluded.UnionWith(requested);
                }
            }
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // This read failed even if another reader recovered the snapshot before
            // this catch runs. Never reinterpret that failure as a completed read.
            available = _feedbackStore is not DiscoveryFeedbackStore;
            var response = available ? "using already collected exclusions" : "withholding this delivery";
            _pluginLog.LogDebug(
                LogCategory,
                $"Consumed-item snapshot unavailable for user {jellyfinUserId}; {response}: {ex.Message}",
                _logger);
        }

        return excluded;
    }

    private static bool IsCertifiedForPolicy(DiscoveryRecommendation recommendation, int? maximumRating, string country)
        => !maximumRating.HasValue || maximumRating.Value >= ParentalRatingHelper.UnrestrictedThreshold
            || (recommendation.CertificationPolicyCountry == country && recommendation.CertificationScore.HasValue
                && recommendation.CertificationScore.Value >= 0 && recommendation.CertificationScore.Value <= maximumRating.Value);

    private static bool IsConsumed(DiscoveryRecommendation recommendation, HashSet<(int TmdbId, string MediaType)>? excluded)
    {
        var mediaType = string.IsNullOrWhiteSpace(recommendation.MediaType) ? MediaTypeMovie : recommendation.MediaType.Trim().ToLowerInvariant();
        return recommendation.AlreadyRequested || (excluded is not null && excluded.Contains((recommendation.TmdbId, mediaType)));
    }

    private string CurrentCertificationCountry()
    {
        var country = _serverConfiguration?.Configuration?.MetadataCountryCode;
        return string.IsNullOrWhiteSpace(country) ? "*" : country.Trim().ToUpperInvariant();
    }

    private (bool Available, int? MaximumRating) CurrentParentalPolicy(Guid userId)
    {
        try
        {
            // The interface's default implementation already supports legacy providers.
            // An explicit unavailable policy must never be overridden by a stale profile.
            return _watchHistoryService.GetUserParentalPolicy(userId);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _logger.LogWarning(ex, "Could not verify current discovery parental policy for user {UserId}", userId);
            return (false, null);
        }
    }

    /// <inheritdoc />
    public async Task<(bool Allowed, bool Verified)> VerifyRequestForUserAsync(Guid userId, int tmdbId, string mediaType, CancellationToken cancellationToken)
    {
        var certification = await CaptureRequestCertificationAsync(userId, tmdbId, mediaType, cancellationToken).ConfigureAwait(false);
        return (certification.Allowed, certification.Verified);
    }

    internal async Task<RequestCertification> CaptureRequestCertificationAsync(Guid userId, int tmdbId, string mediaType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var certification = new RequestCertification(false, false, userId, tmdbId, mediaType, null, null, UserSourceScope(Plugin.Instance?.Configuration));
        if (tmdbId <= 0 || mediaType is not (MediaTypeMovie or "tv"))
        {
            return certification;
        }

        var policy = CurrentParentalPolicy(userId);
        if (!policy.Available)
        {
            return certification with { Verified = true };
        }

        if (!policy.MaximumRating.HasValue || policy.MaximumRating.Value >= ParentalRatingHelper.UnrestrictedThreshold)
        {
            return certification with { Allowed = true, Verified = true };
        }

        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return certification;
        }

        return await FetchRequestCertificationAsync(certification, config, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RequestCertification> FetchRequestCertificationAsync(RequestCertification certification, PluginConfiguration config, CancellationToken cancellationToken)
    {
        try
        {
            var (baseUri, apiKey) = ValidateSeerrConfig(config.SeerrUrl, _secretProtector.Unprotect(config.SeerrApiKey));
            var candidate = new TmdbDiscoverItem { Id = certification.TmdbId, MediaType = certification.MediaType };
            var fetched = await EnrichCandidateWithMetadataAsync(GetSeerrClient(config.SeerrSkipCertificateValidation), baseUri, apiKey, candidate, cancellationToken, forceRefresh: true).ConfigureAwait(false);
            // The provider round-trip can outlive a parental-policy change or account disablement.
            var policy = CurrentParentalPolicy(certification.Owner);
            if (!policy.Available)
            {
                return certification with { Verified = true };
            }

            if (!policy.MaximumRating.HasValue || policy.MaximumRating.Value >= ParentalRatingHelper.UnrestrictedThreshold)
            {
                return certification with { Allowed = true, Verified = true };
            }

            var currentCountry = candidate.CertificationPolicyCountry == CurrentCertificationCountry();
            return certification with
            {
                Allowed = fetched && currentCountry && !ParentalRatingHelper.ShouldExclude(candidate, policy.MaximumRating),
                Verified = fetched && currentCountry && candidate.CertificationScore.HasValue,
                Score = fetched ? candidate.CertificationScore : null,
                Country = fetched ? candidate.CertificationPolicyCountry : null
            };
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            _logger.LogWarning(ex, "Could not validate discovery certification endpoint");
            return certification;
        }
    }

    internal (bool Allowed, bool Verified) RevalidateRequestCertification(RequestCertification certification)
    {
        if (!certification.Allowed || !certification.Verified)
        {
            return (false, certification.Verified);
        }

        var policy = CurrentParentalPolicy(certification.Owner);
        if (!policy.Available)
        {
            return (false, true);
        }

        if (certification.SourceScope != UserSourceScope(Plugin.Instance?.Configuration))
        {
            return (false, false);
        }

        if (!policy.MaximumRating.HasValue || policy.MaximumRating.Value >= ParentalRatingHelper.UnrestrictedThreshold)
        {
            return (true, true);
        }

        // An unrestricted admission has no provider certification to reuse when the policy tightens.
        if (!certification.Score.HasValue || certification.Country != CurrentCertificationCountry())
        {
            return (false, false);
        }

        return (certification.Score.Value >= 0 && certification.Score.Value <= policy.MaximumRating.Value, true);
    }

    // Projects a public external candidate onto the internal TMDb candidate shape the scorer consumes.
    private static TmdbDiscoverItem ToTmdbItem(ExternalDiscoveryCandidate c)
    {
        var isTv = string.Equals(c.MediaType, "tv", StringComparison.OrdinalIgnoreCase);

        // Only build a date from a year the DateTime constructor accepts: an external candidate can carry a
        // 0 / negative / >9999 year, and letting that reach the constructor would throw and sink the whole
        // list. An out-of-range year is treated as no date, so the rest of the item still scores.
        var yearForDate = c.Year is >= 1 and <= 9999 ? c.Year : null;
        var item = new TmdbDiscoverItem
        {
            Id = c.TmdbId,
            MediaType = isTv ? "tv" : MediaTypeMovie,
            Title = isTv ? null : c.Title,
            Name = isTv ? c.Title : null,
            GenreIds = [.. c.GenreIds],
            SourceGenres = c.SourceGenresFromMetadata ? null : c.SourceGenres?.ToArray(),
            TitleMetadata = c.TitleMetadata,
            VoteAverageValue = c.VoteAverageValue,
            PredictionOrigin = c.PredictionOrigin,
            PopularityValue = c.PopularityValue,
            PosterPath = c.PosterPath,
            Overview = c.Overview,
            Adult = c.Adult,
            ReleaseDate = !isTv && yearForDate.HasValue ? new DateTime(yearForDate.Value, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null,
            FirstAirDate = isTv && yearForDate.HasValue ? new DateTime(yearForDate.Value, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null,
            ReleaseDateFromYear = yearForDate.HasValue,
            SourceYear = yearForDate,
            TraktSlug = c.TraktSlug,
            SimklPath = c.SimklPath,
            RequiredImdbId = c.RequiredImdbId,
            SourceRank = c.SourceRank,
        };
        ExternalCandidateFeatureBuilder.CaptureSupplierInputs(item);
        if (c.SourceGenresFromMetadata)
        {
            item.ProjectSourceGenres(c.SourceGenres);
        }

        return item;
    }

    /// <summary>
    ///     Runs the shared three-phase scoring pipeline: pre-score with the user's ensemble, enrich under
    ///     the shared detail budget, then score eligible candidates and project recommendations. Ranked
    ///     sources additionally require verified availability for every selected replacement. Extracted from
    ///     GenerateForUserAsync so the Trakt external source scores candidates through the exact same path.
    /// </summary>
    private async Task<List<DiscoveryRecommendation>> ScoreCandidatesForUserAsync(
        CandidateScoringContext context,
        CancellationToken cancellationToken)
    {
        foreach (var candidate in context.Candidates)
        {
            ExternalCandidateFeatureBuilder.CaptureSupplierInputs(candidate);
            _scoringReferences.AddOrUpdate(candidate, new(context.ReferenceTimeUtc));
        }

        ApplyCachedCandidateMetadata(context);
        // The user's own ensemble (per-user blend when they have enough history, else the global fallback),
        // so discovery scores a candidate exactly as the recommendations tab would for this user. Resolve it
        // once per user and read the feature means from the SAME instance that scores, so a per-user model
        // materializing mid-run cannot leave scoring and feature means on two different models.
        var catalogVersion = GenreNormalizer.CatalogVersion;
        var userContext = ExternalCandidateFeatureBuilder.PrepareUserContext(context.Profile, context.ReferenceTimeUtc);
        var featureContext = WithMetadataAcquisitions(context, PrepareFeatureContext(context, userContext, null, catalogVersion));
        var isPersonalized = HasPersonalPreferences(context, userContext) || featureContext.WatchedCollections is { Count: > 0 };
        if (!isPersonalized)
        {
            _pluginLog.LogDebug(LogCategory, $"External scoring uses a metadata-only cold-start prior for {context.Profile.UserName}.", _logger);
        }

        var userStrategy = isPersonalized ? ResolveUserScoringEnsemble(context.Profile.UserId) : null;
        var serving = userStrategy?.CaptureServingSnapshot();
        featureContext = featureContext with { FeatureMeans = serving?.FeatureMeans };
        var preScored = PreScoreCandidates(context, featureContext, serving?.Strategy);
        ObserveScoringStage?.Invoke("pre", featureContext, preScored);
        if (EnrichmentFixture is { } fixture)
        {
            await fixture(preScored, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await EnrichOptionalCandidatesAsync(context, preScored, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        featureContext = WithMetadataAcquisitions(context, featureContext);
        if (GenreNormalizer.CatalogVersion != catalogVersion)
        {
            var genres = PreferenceBuilder.BuildGenrePreferenceVector(context.Profile, context.SeriesEpisodeCounts);
            featureContext = featureContext with
            {
                GenrePreferences = genres,
                GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, context.Profile),
                User = userContext with
                {
                    Engagement = ContentScoring.BuildGenreEngagementContext(context.Profile),
                    ContentFit = ContentFitProfile.Create(context.Profile, referenceTimeUtc: context.ReferenceTimeUtc)
                }
            };
        }

        // An IMDb or TVDB id can arrive only with the details, so the history is matched again before the final cut.
        context.Candidates.RemoveAll(candidate => IsSimklWatched(context.SimklWatched, candidate.Id, NormalizeReconcileMediaType(candidate.MediaType), candidate.TitleMetadata));
        context.Candidates.RemoveAll(candidate => !HasRequiredImdbId(candidate));
        ObserveScoringStage?.Invoke("final", featureContext, preScored);
        var recommendations = FinalScoreCandidates(context, featureContext, serving?.Strategy);
        var verified = await VerifySelectedTitlesAsync(context, recommendations, cancellationToken).ConfigureAwait(false);
        Coverage?.RecordDiscoverySelections(verified.Where(item => item.ScoringFeatures is not null)
            .GroupBy(item => item.IsPersonalized)
            .Select(group => ((IReadOnlyList<CandidateFeatures>)group.Select(item => item.ScoringFeatures!).ToArray(), group.Key ? serving?.Strategy : null)));
        return verified;
    }

    // Only Seerr's own record counts: merged metadata can contain what the source itself claims.
    private static bool HasRequiredImdbId(TmdbDiscoverItem candidate)
        => candidate.RequiredImdbId is null
            || (candidate.MetadataFetchSucceeded
                && string.Equals(candidate.SeerrTitleMetadata?.ImdbId, candidate.RequiredImdbId, StringComparison.OrdinalIgnoreCase));

    private EnsembleScoringStrategy ResolveUserScoringEnsemble(Guid userId)
    {
        try
        {
            return _perUserRegistry.GetEnsembleForUser(userId);
        }
        catch (RuntimeMemoryPressureException exception)
        {
            throw new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, exception.Message, exception);
        }
    }

    private async Task<List<DiscoveryRecommendation>> VerifySelectedTitlesAsync(
        CandidateScoringContext context, List<DiscoveryRecommendation> candidates, CancellationToken cancellationToken)
    {
        if (context.Client is not { } client || context.BaseUri is not { } baseUri || context.ApiKey is not { } apiKey)
        {
            // Library/ARR ownership and parental filtering already ran. An external-only
            // result remains explicitly unverified by Seerr and cannot authorize a request.
            return DiscoverySelection.Select(candidates, MaxPoolPerUser, context.RankBasedOrdering, context.RankBasedOrdering ? null : MediaTypeBalance.TargetSeriesShare(context.Profile));
        }

        var inspected = new HashSet<(int, string)>();
        var language = _serverConfiguration?.Configuration?.PreferredMetadataLanguage;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var deadline = Environment.TickCount64 + RequiredMetadataBudgetMs;
        budget.CancelAfter(TimeSpan.FromMilliseconds(RequiredMetadataBudgetMs));
        using var semaphore = new SemaphoreSlim(MetadataEnrichmentParallelism, MetadataEnrichmentParallelism);
        var targetSeriesShare = context.RankBasedOrdering ? null : MediaTypeBalance.TargetSeriesShare(context.Profile);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = DiscoverySelection.Select(candidates, MaxPoolPerUser, context.RankBasedOrdering, targetSeriesShare);
            var pending = selected.Where(item => inspected.Add((item.TmdbId, item.MediaType))).ToList();
            if (pending.Count == 0)
            {
                return selected;
            }

            var checks = await Task.WhenAll(pending.Select(async item =>
            {
                try
                {
                    ThrowIfStatusBudgetExpired(budget, deadline);
                    await semaphore.WaitAsync(budget.Token).ConfigureAwait(false);
                    try
                    {
                        ThrowIfStatusBudgetExpired(budget, deadline);
                        var status = await FetchTitleStatusAsync(client, (baseUri, apiKey), item.TmdbId, item.MediaType, language, cancellationToken, budget.Token).ConfigureAwait(false);
                        return (Item: item, Status: status);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return (Item: item, Status: default(SeerrTitleStatus));
                }
            })).ConfigureAwait(false);

            foreach (var (item, status) in checks)
            {
                if (ApplyVerifiedTitleStatus(item, status, context.RankBasedOrdering)
                    || (status.Verified && context.SimklWatched.Contains(item.TmdbId, item.MediaType, item.ImdbId, item.TvdbId ?? 0)))
                {
                    candidates.Remove(item);
                }
            }

            // Re-select and check any replacements under the same bounded generation deadline.
        }
    }

    private static bool ApplyVerifiedTitleStatus(DiscoveryRecommendation item, SeerrTitleStatus status, bool rankBasedOrdering)
    {
        // Late display images may fill a blank card, but never rewrite prediction evidence.
        item.AvailabilityVerified = status.Verified;
        if (status.Verified)
        {
            item.ImdbId = status.ImdbId;
            item.TvdbId = status.TvdbId > 0 ? status.TvdbId : null;
        }

        if (status.Verified && string.IsNullOrEmpty(item.PosterPath) && status.PosterPath is not null)
        {
            item.PosterPath = status.PosterPath;
        }

        return status.AlreadyAvailable || status.AlreadyRequested || (rankBasedOrdering && !status.Verified);
    }

    private static void ThrowIfStatusBudgetExpired(CancellationTokenSource budget, long deadline)
    {
        // Timer callbacks can be delayed under CI/coverage load. Never start another queued
        // HTTP request after the actual shared deadline while waiting for CancelAfter to run.
        if (Environment.TickCount64 >= deadline)
        {
            budget.Cancel();
        }

        budget.Token.ThrowIfCancellationRequested();
    }

    private async Task<SeerrTitleStatus> FetchTitleStatusAsync(
        HttpClient client,
        (Uri BaseUri, string ApiKey) credentials,
        int tmdbId,
        string mediaType,
        string? language,
        CancellationToken callerCancellation,
        CancellationToken cancellationToken)
    {
        var (baseUri, apiKey) = credentials;
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(MetadataEnrichmentTimeoutMs));
        var admitted = false;
        try
        {
            await _metadataSlots.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
            admitted = true;
            // Status-only authorization callers use the provider default; published images use the captured metadata language.
            var path = MetadataPath(new TmdbDiscoverItem { Id = tmdbId, MediaType = mediaType }, language);
            using var request = BuildRequest(HttpMethod.Get, baseUri, path, apiKey);
            request.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, callerCancellation);
            timeout.Token.ThrowIfCancellationRequested();
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new SeerrTitleStatus { ErrorMessage = $"Seerr status check failed: HTTP {(int)response.StatusCode}. Please try again later." };
            }

            var json = await HttpResponseReader.ReadLimitedAsync(response.Content, timeout.Token, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
            return SeerrTitleStatus.Parse(json, tmdbId, mediaType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ProviderDeferredException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or TimeoutException or ResponseTooLargeException)
        {
            _pluginLog.LogDebug(LogCategory, $"Seerr status check failed for {mediaType}#{tmdbId}: {ex.Message}", _logger);
            return new SeerrTitleStatus
            {
                ErrorMessage = ex is OperationCanceledException or TimeoutException
                    ? "Seerr status check timed out. Please try again later."
                    : "Seerr status check failed. Please try again later."
            };
        }
        finally
        {
            if (admitted)
            {
                _metadataSlots.Writer.TryWrite(0);
            }
        }
    }

    /// <inheritdoc />
    public Task<DiscoveryResult> HydratePosterPathsAsync(Guid jellyfinUserId, DiscoveryResult result, CancellationToken cancellationToken)
        => HydratePosterPathsCoreAsync(jellyfinUserId, result, null, cancellationToken);

    /// <inheritdoc />
    public Task<DiscoveryResult> HydratePosterPathsAsync(Guid jellyfinUserId, DiscoveryResult result, bool expectedSkipCertificateValidation, CancellationToken cancellationToken)
        => HydratePosterPathsCoreAsync(jellyfinUserId, result, expectedSkipCertificateValidation, cancellationToken);

    private async Task<DiscoveryResult> HydratePosterPathsCoreAsync(Guid jellyfinUserId, DiscoveryResult result, bool? expectedSkipCertificateValidation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        cancellationToken.ThrowIfCancellationRequested();
        var response = result.Clone();
        var config = CaptureCurrentSeerrConfiguration();
        if (expectedSkipCertificateValidation.HasValue && config?.SeerrSkipCertificateValidation != expectedSkipCertificateValidation.Value)
        {
            return response;
        }

        if (result.UserId != jellyfinUserId || config is null || string.IsNullOrWhiteSpace(config.SeerrUrl)
            || string.IsNullOrWhiteSpace(config.SeerrApiKey) || TryResolveExternalSeerrCredentials(config) is not { } credentials)
        {
            return response;
        }

        var language = _serverConfiguration?.Configuration?.PreferredMetadataLanguage;
        var scope = PosterScope(config, language);
        var own = new HashSet<(int TmdbId, string MediaType)>();
        await AddOwnRecommendationExclusionsAsync(jellyfinUserId, own, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsPosterScopeCurrent(scope))
        {
            return result.Clone();
        }

        var eligible = FilterConsumedItems(jellyfinUserId, response).Recommendations
            .Where(item => !own.Contains((item.TmdbId, item.MediaType))).Take(MaxVisiblePerUser)
            .Where(item => string.IsNullOrEmpty(item.PosterPath)).ToList();
        if (eligible.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return response;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(MetadataEnrichmentTimeoutMs));
        using var semaphore = new SemaphoreSlim(MetadataEnrichmentParallelism, MetadataEnrichmentParallelism);
        var client = GetSeerrClient(config.SeerrSkipCertificateValidation);
        var hydration = new PosterHydrationContext(client, credentials, language, scope, config.SeerrSkipCertificateValidation);
        response.ActualPosterSkipCertificateValidation = config.SeerrSkipCertificateValidation;
        await Task.WhenAll(eligible.Select(item => HydrateEligiblePosterAsync(item, hydration, semaphore, cancellationToken, budget.Token))).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return IsPosterScopeCurrent(scope) ? response : result.Clone();
    }

    private async Task HydrateEligiblePosterAsync(DiscoveryRecommendation item, PosterHydrationContext hydration, SemaphoreSlim semaphore, CancellationToken cancellationToken, CancellationToken budgetToken)
    {
        try
        {
            await semaphore.WaitAsync(budgetToken).ConfigureAwait(false);
            try
            {
                if (!IsPosterScopeCurrent(hydration.Scope))
                {
                    return;
                }

                var candidate = new TmdbDiscoverItem { Id = item.TmdbId, MediaType = item.MediaType };
                var cached = CachedDetail(MetadataPolicyCacheKey(hydration.Credentials.BaseUri, hydration.Credentials.ApiKey, MetadataPath(candidate, hydration.Language), hydration.SkipCertificateValidation));
                var status = cached?.ValidatedStatus ?? default;
                if (status.PosterPath is null)
                {
                    status = await FetchTitleStatusAsync(hydration.Client, hydration.Credentials, item.TmdbId, item.MediaType, hydration.Language, cancellationToken, budgetToken).ConfigureAwait(false);
                }

                if (status.Verified && !status.AlreadyAvailable && !status.AlreadyRequested && status.PosterPath is not null)
                {
                    item.PosterPath = status.PosterPath;
                }
            }
            finally
            {
                semaphore.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            // Image recovery is optional; timeout or provider failure leaves the original prediction usable.
        }
    }

    private bool IsPosterScopeCurrent(string scope)
        => CaptureCurrentSeerrConfiguration() is { } current && PosterScope(current, _serverConfiguration?.Configuration?.PreferredMetadataLanguage) == scope;

    private static string PosterScope(PluginConfiguration config, string? language)
        => TitleMetadataCache.SeerrScope(config, language) + ":tls:" + config.SeerrSkipCertificateValidation;

    private static PluginConfiguration? CaptureCurrentSeerrConfiguration()
        => CaptureSeerrConfiguration(Plugin.Instance?.Configuration);

    private static bool HasPersonalPreferences(CandidateScoringContext context, ExternalCandidateFeatureBuilder.UserContext user)
        => context.GenrePreferences.Count > 0 || context.PreferredPeople.Count > 0
            || user.Franchises.Count > 0 || user.Tags.Count > 0 || user.Studios.Count > 0
            || user.HasPeoplePreferences || user.HasWriterPreferences || user.Countries.Count > 0;

    private ExternalCandidateFeatureBuilder.Context PrepareFeatureContext(CandidateScoringContext context, ExternalCandidateFeatureBuilder.UserContext user, IReadOnlyList<double>? means, int catalogVersion)
    {
        var genres = context.GenreCatalogVersion == catalogVersion
            ? GenreNormalizer.Preferences(context.GenrePreferences)
            : PreferenceBuilder.BuildGenrePreferenceVector(context.Profile, context.SeriesEpisodeCounts);
        return new ExternalCandidateFeatureBuilder.Context
        {
            GenrePreferences = genres,
            PreferredPeople = context.PreferredPeople,
            AverageYear = context.AvgYear,
            GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, context.Profile),
            User = user,
            ReferenceTimeUtc = context.ReferenceTimeUtc,
            MetadataCutoffUtc = context.Profile.CreditMetadataCutoffUtc,
            MetadataAtReference = context.Candidates.GroupBy(candidate => (candidate.Id, candidate.MediaType))
                .ToDictionary(group => group.Key, group => group.First().TitleMetadata?.At(context.ReferenceTimeUtc, context.ReferenceTimeUtc.AddDays(-30))),
            IsWeekend = TemporalFeatures.ResolveIsWeekend(context.Profile, context.ReferenceTimeUtc),
            FeatureMeans = means,
            WatchedCollections = GetWatchedCollections(context.Profile, context.CollectionMemberships)
        };
    }

    private ExternalCandidateFeatureBuilder.Context WithMetadataAcquisitions(CandidateScoringContext context, ExternalCandidateFeatureBuilder.Context features)
    {
        var observedThrough = context.CaptureLiveMetadataAcquisitions ? DateTime.UtcNow : context.ReferenceTimeUtc;
        var configuration = context.BaseUri is not null && context.ApiKey is not null ? CurrentMetadataConfiguration(context.BaseUri, context.ApiKey, CapturedTransportPolicy(context.Client)) : null;
        var scope = configuration is null ? null : TitleMetadataCache.SeerrScope(configuration, _serverConfiguration?.Configuration?.PreferredMetadataLanguage);
        var receipts = new HashSet<TitleMetadataSnapshot>();
        foreach (var candidate in context.Candidates)
        {
            if (scope is null || !_serverMetadataAcquisitions.TryGetValue(candidate, out var observation)
                || observation.TmdbId != candidate.Id || observation.MediaType != candidate.MediaType
                || observation.Source != SeerrMetadataSource || observation.ObservationScope != scope
                || observation.FetchedAtUtc > observedThrough || observation.FetchedAtUtc < context.ReferenceTimeUtc
                || (features.MetadataCutoffUtc is { } cutoff && observation.FetchedAtUtc > cutoff))
            {
                continue;
            }

            receipts.Add(observation);
        }

        return features with { MetadataObservedThroughUtc = observedThrough, MetadataObservationScope = scope, MetadataAcquisitions = receipts };
    }

    private void ApplyCachedCandidateMetadata(CandidateScoringContext context)
    {
        var baseUri = context.BaseUri;
        var apiKey = context.ApiKey;
        var config = CachedCandidateConfiguration(baseUri, apiKey);
        if (config is not null && context.Client is not null && config.SeerrSkipCertificateValidation != CapturedTransportPolicy(context.Client))
        {
            config = null;
        }

        var language = _serverConfiguration?.Configuration?.PreferredMetadataLanguage;
        var scopeConfig = baseUri is not null && apiKey is not null ? config ?? CurrentMetadataConfiguration(baseUri, apiKey, CapturedTransportPolicy(context.Client)) : null;
        var scope = scopeConfig is null ? null : TitleMetadataCache.SeerrScope(scopeConfig, language);
        foreach (var candidate in context.Candidates)
        {
            if (_titleMetadataCache is not null && config is not null)
            {
                ApplySharedCandidateMetadataAt(candidate, config, language, context.ReferenceTimeUtc);
            }

            var detail = candidate.MetadataFetchAttempted || baseUri is null || apiKey is null ? null : CachedDetail(MetadataPolicyCacheKey(baseUri, apiKey, MetadataPath(candidate, language), CapturedTransportPolicy(context.Client)));
            if (detail is not null && detail.ExpiresAtUtc.Subtract(SeerrUserCacheTtl) <= context.ReferenceTimeUtc)
            {
                candidate.MetadataFetchAttempted = true;
                candidate.MetadataFetchSucceeded = ApplyCachedDetail(candidate, detail, scope);
            }
        }
    }

    private PluginConfiguration? CachedCandidateConfiguration(Uri? baseUri, string? apiKey)
    {
        if (_titleMetadataCache is null)
        {
            return null;
        }

        if (baseUri is not null && apiKey is not null)
        {
            return CurrentMetadataConfiguration(baseUri, apiKey);
        }

        return Plugin.Instance?.Configuration;
    }

    private void ApplyExternalCandidateMetadata(IReadOnlyList<TmdbDiscoverItem> candidates, PluginConfiguration configuration, DateTime referenceTimeUtc)
    {
        if (_titleMetadataCache is null)
        {
            return;
        }

        var language = _serverConfiguration?.Configuration?.PreferredMetadataLanguage;
        foreach (var candidate in candidates)
        {
            ApplySharedCandidateMetadataAt(candidate, configuration, language, referenceTimeUtc);
        }
    }

    private void ApplySharedCandidateMetadataAt(TmdbDiscoverItem candidate, PluginConfiguration config, string? language, DateTime referenceTimeUtc)
    {
        var original = candidate.TitleMetadata;
        var alias = _titleMetadataCache!.CurrentProjection(config, original, language, referenceTimeUtc);
        candidate.TitleMetadata = alias;
        var cached = _titleMetadataCache.GetForLanguage(config, candidate.Id, candidate.MediaType, 0, null, language, referenceTimeUtc);
        var compatible = alias is not null && alias.MediaType == candidate.MediaType && (alias.TmdbId <= 0 || alias.TmdbId == candidate.Id)
            && (cached is null || TitleProviderIdentity.Compatible(cached, alias));
        if (original is not null && !compatible)
        {
            candidate.ProjectSourceGenres(null);
            candidate.TitleMetadata = null;
            candidate.KnownKeywords = null;
        }

        if (compatible)
        {
            var supplement = _titleMetadataCache.GetForLanguage(config, candidate.Id, candidate.MediaType, alias!.TvdbId, alias.ImdbId, language, referenceTimeUtc);
            if (supplement is not null)
            {
                cached = TitleMetadataMerger.CombineCurrentObservations(cached is null ? [supplement] : [cached, supplement], referenceTimeUtc);
            }
        }

        ApplyCachedSnapshotAt(candidate, cached, referenceTimeUtc);
    }

    private static void ApplyCachedSnapshotAt(TmdbDiscoverItem candidate, TitleMetadataSnapshot? cached, DateTime referenceTimeUtc)
    {
        candidate.TitleMetadata = TitleMetadataMerger.CombineCurrentObservations(new[] { cached, candidate.TitleMetadata }.OfType<TitleMetadataSnapshot>().ToArray(), referenceTimeUtc);
        if (candidate.TitleMetadata?.Credits is { } credits && credits.TmdbId == candidate.Id && credits.MediaType == candidate.MediaType)
        {
            SetCandidateCredits(candidate, credits);
        }
        else
        {
            SetCandidateCredits(candidate, null);
        }

        TitleMetadataSnapshot? seerr = null;
        if (candidate.TitleMetadata is { } metadata)
        {
            seerr = TitleMetadataMerger.Observations(metadata).FirstOrDefault(observation => observation.Source == SeerrMetadataSource);
        }

        var projected = seerr is not null && ProjectWinningSeerrGenres(candidate, seerr.ObservationScope);
        if (!projected)
        {
            candidate.ProjectGenreIds(!candidate.HasIndependentGenreIds && candidate.TitleMetadata?.GenreIds is { } genreIds ? genreIds : null);
        }

        // Projection is authoritative even when a formerly present field expired.
        // Only independently supplied input labels survive a missing projection.
        candidate.ProjectSourceGenres(candidate.TitleMetadata?.SourceGenres is { } labels ? labels : null);

        if (seerr is null || !ProjectWinningSeerrKeywords(candidate, seerr.ObservationScope))
        {
            candidate.KnownKeywords = candidate.TitleMetadata?.Keywords?.ToList();
        }
    }

    private static List<TmdbDiscoverItem> PreScoreCandidates(CandidateScoringContext context, ExternalCandidateFeatureBuilder.Context features, IScoringStrategy? strategy)
    {
        // Phase 1: pre-score all candidates, including any reusable provider metadata already in cache.
        var preScored = new List<(TmdbDiscoverItem Item, double Score)>(context.Candidates.Count);
        foreach (var candidate in context.Candidates)
        {
            var vector = ExternalCandidateFeatureBuilder.Build(candidate, features);
            var score = ScoreExternalCandidate(vector, HasCandidatePersonalEvidence(candidate, vector, features) ? strategy : null);
            preScored.Add((candidate, score));
        }

        // Sort for enrichment selection: by source rank when the source supplies its own ordering (Trakt),
        // otherwise by pre-score. Sorting before the Take is load-bearing. A score-based Take would drop
        // low-score-but-high-rank items the rank-based path must keep.
        if (context.RankBasedOrdering)
        {
            preScored.Sort((a, b) => CompareBySourceRank(a.Item, b.Item));
        }
        else
        {
            preScored.Sort((a, b) => CompareByScore(a.Item, a.Score, b.Item, b.Score));
        }

        return preScored.Select(row => row.Item).ToList();
    }

    private async Task EnrichOptionalCandidatesAsync(CandidateScoringContext context, List<TmdbDiscoverItem> ordered, CancellationToken cancellationToken)
    {
        if (context.Client is null || context.BaseUri is null || context.ApiKey is null)
        {
            return;
        }

        var inspected = context.RankBasedOrdering
            ? ordered.Where(candidate => CanFinalScore(context, candidate)).Take(CreditsEnrichmentBudget).ToList()
            : PersonalDiscoveryRetrieval.DetailFrontier(ordered.Where(candidate => CanFinalScore(context, candidate)), CreditsEnrichmentBudget);
        // Phase 2: one bounded shared detail pass for top candidates. Credits, collection, keywords,
        // studios and certifications come from the same response; failed required fetches are not retried here.
        using (var enrichmentBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            enrichmentBudget.CancelAfter(TimeSpan.FromMilliseconds(OptionalMetadataBudgetMs));
            try
            {
                if (context.RankBasedOrdering)
                {
                    await EnrichRankedCandidatesAsync(context, ordered, enrichmentBudget.Token).ConfigureAwait(false);
                }
                else
                {
                    await FetchOptionalDetailsAsync(context, inspected, enrichmentBudget.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Optional metadata times out as one pass, not one timeout per batch/user candidate.
            }

            var enrichedCount = inspected.Count(c => c.KnownPeople != null);
            _pluginLog.LogDebug(
                LogCategory,
                $"User {context.Profile.UserName}: Enriched {enrichedCount}/{inspected.Count} candidates with credits data.",
                _logger);
        }
    }

    private async Task FetchOptionalDetailsAsync(CandidateScoringContext context, List<TmdbDiscoverItem> candidates, CancellationToken cancellationToken)
    {
        if (context.Client is not { } client || context.BaseUri is not { } baseUri || context.ApiKey is not { } apiKey)
        {
            return;
        }

        if (context.PreferredPeople.Count > 0)
        {
            await EnrichTopCandidatesWithCreditsAsync(client, baseUri, apiKey, candidates, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await EnrichCandidatesWithMetadataAsync(client, baseUri, apiKey, candidates, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnrichRankedCandidatesAsync(CandidateScoringContext context, List<TmdbDiscoverItem> ordered, CancellationToken cancellationToken)
    {
        if (context.Client is not { } client || context.BaseUri is not { } baseUri || context.ApiKey is not { } apiKey)
        {
            return;
        }

        var requests = 0;
        while (requests < CreditsEnrichmentBudget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = PendingRankedCandidates(
                ordered,
                context.Profile.MaxParentalRating,
                Math.Min(MetadataEnrichmentParallelism, CreditsEnrichmentBudget - requests));
            if (pending.Count == 0)
            {
                break;
            }

            requests += pending.Count;
            await EnrichCandidatesWithMetadataAsync(client, baseUri, apiKey, pending, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsVerifiedRankedCandidate(TmdbDiscoverItem candidate, int? maximumRating)
        => candidate.MetadataFetchSucceeded && !candidate.IsAlreadyAvailable && !ParentalRatingHelper.ShouldExclude(candidate, maximumRating);

    private static List<TmdbDiscoverItem> PendingRankedCandidates(List<TmdbDiscoverItem> ordered, int? maximumRating, int limit)
    {
        var pending = new List<TmdbDiscoverItem>(limit);
        var verified = 0;
        foreach (var candidate in ordered)
        {
            if (!candidate.MetadataFetchAttempted)
            {
                pending.Add(candidate);
            }
            else if (IsVerifiedRankedCandidate(candidate, maximumRating))
            {
                verified++;
            }

            // A cached lower-ranked pool is sufficient only after every candidate ahead of
            // its last title has been inspected. Never fetch lower-ranked extras past that frontier.
            if (verified >= MaxPoolPerUser || pending.Count >= limit)
            {
                break;
            }
        }

        return pending;
    }

    private static List<DiscoveryRecommendation> FinalScoreCandidates(CandidateScoringContext context, ExternalCandidateFeatureBuilder.Context featureContext, IScoringStrategy? userStrategy)
    {
        // Phase 3: score all age-eligible candidates, including those outside optional enrichment.
        // Only the selected pool is checked for current Seerr status afterward.
        var scored = new List<(TmdbDiscoverItem Item, CandidateFeatures Features, double Score, bool Personalized)>(context.Candidates.Count);
        var minimumYear = context.RankBasedOrdering ? 0 : ComputeMinYear(context.AvgYear, context.Profile.MaxParentalRating is <= ChildAccountMaxParentalRating, context.ReferenceTimeUtc);
        foreach (var candidate in context.Candidates)
        {
            candidate.VoteAverageValue ??= ExternalCandidateFeatureBuilder.CurrentMetadata(candidate, featureContext)?.CommunityRating;
            if (!CanFinalScore(context, candidate) || !PassesYearFilter(candidate, minimumYear) || !PassesFinalQualityFloor(candidate, context.RankBasedOrdering, context.Profile.MaxParentalRating is <= ChildAccountMaxParentalRating))
            {
                continue;
            }

            var features = ExternalCandidateFeatureBuilder.Build(candidate, featureContext);
            var personalized = userStrategy is not null && HasCandidatePersonalEvidence(candidate, features, featureContext);
            var score = ScoreExternalCandidate(features, personalized ? userStrategy : null);
            scored.Add((candidate, features, score, personalized));
        }

        // Final ordering: honor the source rank for a rank-based source, else rank by score.
        if (context.RankBasedOrdering)
        {
            scored.Sort((a, b) => CompareBySourceRank(a.Item, b.Item));
        }
        else
        {
            scored.Sort((a, b) => CompareByScore(a.Item, a.Score, b.Item, b.Score));
        }

        var topN = scored;

        // Build recommendations
        var recommendations = new List<DiscoveryRecommendation>(topN.Count);
        var reasonPeople = userStrategy is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : context.PreferredPeople;
        foreach (var (item, features, score, personalized) in topN)
        {
            var recommendation = BuildRecommendationCore(item, features, score, context.TopGenres, reasonPeople, personalized ? featureContext.User : null, featureContext);
            recommendation.IsPersonalized = personalized;
            recommendation.TmdbCollectionId = item.CollectionId;
            if (recommendation.ReasonKey == "reasonGenre" && recommendation.RelatedInfo is { } genre)
            {
                recommendation.RelatedInfo = GenreNormalizer.DisplayName(genre, context.Profile.GenreDistribution.Keys);
            }

            recommendations.Add(recommendation);
        }

        return recommendations;
    }

    private static bool HasCandidatePersonalEvidence(TmdbDiscoverItem candidate, CandidateFeatures features, ExternalCandidateFeatureBuilder.Context context)
        => features.HasGenreEvidence
            || (context.PreferredPeople.Count > 0 && candidate.KnownPeople is not null)
            || (context.User.HasPeoplePreferences && features.HasPeopleMetadata == true && features.IsExternalFeatureKnown(FeatureIndex.PeopleSimilarity))
            || (context.User.HasPeoplePreferences && features.HasBillingMetadata == true && features.IsExternalFeatureKnown(FeatureIndex.BillingWeightedPeople))
            || (context.User.HasWriterPreferences && features.HasWriterMetadata == true && features.IsExternalFeatureKnown(FeatureIndex.WriterAffinity))
            || (context.User.Countries.Count > 0 && features.IsExternalFeatureKnown(FeatureIndex.ProductionLocationAffinity))
            || (context.User.Tags.Count > 0 && features.IsExternalFeatureKnown(FeatureIndex.TagSimilarity))
            || (context.User.Studios.Count > 0 && features.IsExternalFeatureKnown(FeatureIndex.StudioMatch))
            || (HasCollectionPreference(context) && features.IsExternalFeatureKnown(FeatureIndex.FranchiseAffinity));

    private static bool HasCollectionPreference(ExternalCandidateFeatureBuilder.Context context)
        => context.User.Franchises.Count > 0 || context.WatchedCollections is { Count: > 0 };

    private static bool CanFinalScore(CandidateScoringContext context, TmdbDiscoverItem candidate)
        => !candidate.IsAlreadyAvailable && !ParentalRatingHelper.ShouldExclude(candidate, context.Profile.MaxParentalRating);

    private Dictionary<int, int>? GetWatchedCollections(UserWatchProfile profile, Lazy<CollectionMembershipResolver.Snapshot?>? shared)
    {
        if (!profile.WatchedItems.Any(item => item.HasMeaningfulInteraction()))
        {
            return [];
        }

        var snapshot = shared is null ? LoadCollectionMemberships(profile.WatchedItems) : shared.Value;
        return snapshot is null ? null : CollectionMembershipResolver.ExternalCounts(profile.WatchedItems, snapshot);
    }

    private CollectionMembershipResolver.Snapshot? LoadCollectionMemberships(IEnumerable<WatchedItemInfo> history)
    {
        try
        {
            var queried = _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.BoxSet], Recursive = true });
            if (queried is null)
            {
                return null;
            }

            var collections = queried.OfType<MediaBrowser.Controller.Entities.Movies.BoxSet>();
            return CollectionMembershipResolver.CaptureMemberships(collections, CollectionMembershipResolver.EngagedItemIds(history), _linkedChildren is null ? null : id => _linkedChildren.GetLinkedChildrenIds(id, (int)LinkedChildType.Manual));
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogDebug(LogCategory, "External collection lookup unavailable; retaining unknown-metadata priors.", _logger);
            return null;
        }
    }

    private static double ScoreExternalCandidate(CandidateFeatures features, IScoringStrategy? strategy)
    {
        if (strategy is not null)
        {
            return strategy.Score(features);
        }

        double? popularity = features.HasPopularityMetadata == true ? features.PopularityScore : null;
        return EngineConstants.ComputeColdStartPrior(features.CombinedCriticScore, features.RecencyScore, popularity);
    }

    /// <summary>Retrieves public popular/trending titles without requiring personal history or changing account filters.</summary>
    private async Task GatherColdStartCandidatesAsync(HttpClient client, Uri baseUri, string apiKey, List<TmdbDiscoverItem> candidates, CancellationToken cancellationToken)
    {
        var queries = new[]
        {
            (Path: "api/v1/discover/movies?page=1", MediaType: (string?)MediaTypeMovie),
            (Path: "api/v1/discover/tv?page=1", MediaType: (string?)"tv"),
            (Path: "api/v1/discover/trending?mediaType=all&timeWindow=week&page=1", MediaType: (string?)null)
        };
        foreach (var query in queries)
        {
            var items = await ExecuteDiscoverQueryAsync(client, baseUri, apiKey, query.Path, cancellationToken, requireSuccess: true).ConfigureAwait(false);
            if (query.MediaType is not null)
            {
                StampMediaType(items, query.MediaType);
            }

            candidates.AddRange(items);
        }
    }

    // Identity breaks ties before budget truncation, so response ordering cannot change enrichment membership.
    private static int CompareBySourceRank(TmdbDiscoverItem a, TmdbDiscoverItem b)
    {
        if (a.SourceRank == b.SourceRank)
        {
            return CompareIdentity(a, b);
        }

        if (a.SourceRank is null)
        {
            return 1;
        }

        if (b.SourceRank is null)
        {
            return -1;
        }

        return a.SourceRank.Value.CompareTo(b.SourceRank.Value);
    }

    private static int CompareIdentity(TmdbDiscoverItem a, TmdbDiscoverItem b)
    {
        var type = StringComparer.Ordinal.Compare(a.MediaType, b.MediaType);
        return type != 0 ? type : a.Id.CompareTo(b.Id);
    }

    private static int CompareByScore(TmdbDiscoverItem a, double aScore, TmdbDiscoverItem b, double bScore)
    {
        var score = bScore.CompareTo(aScore);
        return score != 0 ? score : CompareIdentity(a, b);
    }

    private static bool PassesFinalQualityFloor(TmdbDiscoverItem candidate, bool rankBasedOrdering, bool child)
        => rankBasedOrdering || (candidate.VoteAverageValue is { } rating && rating >= (child ? MinVoteAverageChild : MinVoteAverage));

    /// <summary>
    ///     Projects a scored, enriched candidate into a <see cref="DiscoveryRecommendation"/>.
    /// </summary>
    private static DiscoveryRecommendation BuildRecommendation(
        TmdbDiscoverItem item,
        CandidateFeatures features,
        double score,
        List<string> topGenres,
        HashSet<string> preferredPeople,
        Dictionary<string, double>? genrePreferences = null,
        ExternalCandidateFeatureBuilder.UserContext? userContext = null)
    {
        var genres = TmdbGenreMap.ToJellyfinGenres(item.GenreIds);
        if (genres.Count == 0 && item.SourceGenres is { } sourceGenres)
        {
            genres = GenreNormalizer.Set(sourceGenres).ToList();
        }

        var (reasonKey, relatedInfo) = genrePreferences is null
            ? DetermineReason(features, item, topGenres, preferredPeople)
            : DetermineReasonFromPreferences(features, item, genrePreferences, preferredPeople);

        var recommendation = new DiscoveryRecommendation
        {
            TmdbId = item.Id,
            MediaType = string.Equals(item.MediaType, "tv", StringComparison.OrdinalIgnoreCase)
                ? "tv"
                : MediaTypeMovie,
            Title = item.DisplayTitle,
            Year = item.EffectiveReleaseDate?.Year ?? item.SourceYear,
            Score = score,
            ScoringFeatures = features.Copy(),
            TitleMetadata = item.TitleMetadata,
            CertificationScore = item.CertificationScore,
            CertificationPolicyCountry = item.CertificationPolicyCountry,
            ReasonKey = reasonKey,
            Reason = relatedInfo != null ? $"{reasonKey}: {relatedInfo}" : reasonKey,
            RelatedInfo = relatedInfo,
            Genres = genres,
            TmdbRating = item.VoteAverage,
            PredictionOrigin = item.PredictionOrigin,
            HasRatingMetadata = item.HasRatingMetadata,
            // Raw TMDb popularity carried through so RecordShown can persist it for training.
            Popularity = item.Popularity,
            HasPopularityMetadata = item.HasPopularityMetadata,
            PosterPath = item.PosterPath,
            Overview = item.Overview,
            AlreadyRequested = false,
            KnownPeople = item.KnownPeople,
            TraktSlug = item.TraktSlug,
            SimklPath = item.SimklPath,
            SourceRank = item.SourceRank
        };

        ApplyRecommendationMetadataReason(recommendation, item, features, userContext, null);
        return recommendation;
    }

    private static DiscoveryRecommendation BuildRecommendationCore(
        TmdbDiscoverItem item,
        CandidateFeatures features,
        double score,
        List<string> topGenres,
        HashSet<string> preferredPeople,
        ExternalCandidateFeatureBuilder.UserContext? userContext,
        ExternalCandidateFeatureBuilder.Context featureContext)
    {
        // Base projection must not inspect metadata before the captured scoring context is applied.
        var recommendation = BuildRecommendation(item, features, score, topGenres, preferredPeople, featureContext.GenrePreferences, userContext: null);
        recommendation.Genres = ExternalCandidateFeatureBuilder.ResolveScoringGenres(item, featureContext, ExternalCandidateFeatureBuilder.CurrentMetadata(item, featureContext));
        var reason = DetermineReasonFromResolvedGenres(features, item, featureContext.GenrePreferences, preferredPeople, recommendation.Genres);
        recommendation.ReasonKey = reason.ReasonKey;
        recommendation.RelatedInfo = reason.RelatedInfo;
        recommendation.Reason = reason.RelatedInfo is { } related ? $"{reason.ReasonKey}: {related}" : reason.ReasonKey;
        ApplyRecommendationMetadataReason(recommendation, item, features, userContext, featureContext);
        return recommendation;
    }

    private static void ApplyRecommendationMetadataReason(
        DiscoveryRecommendation recommendation,
        TmdbDiscoverItem item,
        CandidateFeatures features,
        ExternalCandidateFeatureBuilder.UserContext? userContext,
        ExternalCandidateFeatureBuilder.Context? featureContext)
    {
        if (userContext is null || recommendation.ReasonKey == "reasonPersonNamed")
        {
            return;
        }

        if (DetermineMetadataReasonCore(features, item, userContext, featureContext) is { } metadataReason)
        {
            recommendation.ReasonKey = metadataReason.ReasonKey;
            recommendation.RelatedInfo = metadataReason.RelatedInfo;
            recommendation.Reason = metadataReason.RelatedInfo is { } relatedInfo ? $"{metadataReason.ReasonKey}: {relatedInfo}" : metadataReason.ReasonKey;
        }
    }

    /// <summary>
    ///     Runs the child-account discovery queries (Family/Animation/Kids genres for movies and TV) and appends the results to .
    /// </summary>
    private async Task GatherChildCandidatesAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        List<TmdbDiscoverItem> allCandidates,
        CancellationToken cancellationToken,
        bool requireSuccess = false)
    {
        // For child accounts: query Family genre for movies, Kids for TV
        var familyItems = await ExecuteDiscoverQueryAsync(
            client, baseUri, apiKey, $"api/v1/discover/movies/genre/{TmdbGenreFamily}?page=1", cancellationToken, requireSuccess).ConfigureAwait(false);
        allCandidates.AddRange(familyItems);

        var familyItems2 = await ExecuteDiscoverQueryAsync(
            client, baseUri, apiKey, $"api/v1/discover/movies/genre/{TmdbGenreFamily}?page=2", cancellationToken, requireSuccess).ConfigureAwait(false);
        allCandidates.AddRange(familyItems2);

        // Animation + Family for movies (children's animation)
        var animItems = await ExecuteDiscoverQueryAsync(
            client, baseUri, apiKey, $"api/v1/discover/movies/genre/{TmdbGenreAnimation}?page=1", cancellationToken, requireSuccess).ConfigureAwait(false);
        allCandidates.AddRange(animItems);

        // Kids TV genre
        var kidsItems = await ExecuteDiscoverQueryAsync(
            client, baseUri, apiKey, $"api/v1/discover/tv/genre/{TmdbGenreTvKids}?page=1", cancellationToken, requireSuccess).ConfigureAwait(false);
        StampMediaType(kidsItems, "tv");
        allCandidates.AddRange(kidsItems);

        var kidsItems2 = await ExecuteDiscoverQueryAsync(
            client, baseUri, apiKey, $"api/v1/discover/tv/genre/{TmdbGenreTvKids}?page=2", cancellationToken, requireSuccess).ConfigureAwait(false);
        StampMediaType(kidsItems2, "tv");
        allCandidates.AddRange(kidsItems2);

        // Family TV genre
        var familyTvItems = await ExecuteDiscoverQueryAsync(
            client, baseUri, apiKey, $"api/v1/discover/tv/genre/{TmdbGenreFamily}?page=1", cancellationToken, requireSuccess).ConfigureAwait(false);
        StampMediaType(familyTvItems, "tv");
        allCandidates.AddRange(familyTvItems);
    }

    /// <summary>
    ///     Runs bounded genre/language retrieval plus at most two supported family lanes beyond the ordinary theme seeds.
    /// </summary>
    private async Task GatherNormalCandidatesAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        List<string> topGenres,
        PersonalRetrievalContext personal,
        List<TmdbDiscoverItem> allCandidates,
        CancellationToken cancellationToken)
    {
        var primaryLanguage = personal.PrimaryLanguage;
        // Normal users: query their top-3 preferred genres
        var movieGenreIds = BuildGenreIdList(topGenres, TmdbGenreMap.ToMovieTmdbId);
        foreach (var genreId in movieGenreIds)
        {
            var items = await ExecuteDiscoverQueryAsync(
                client, baseUri, apiKey, $"api/v1/discover/movies/genre/{genreId}?page=1", cancellationToken, requireSuccess: true).ConfigureAwait(false);
            allCandidates.AddRange(items);
        }

        var tvGenreIds = BuildGenreIdList(topGenres, TmdbGenreMap.ToTvTmdbId);
        if (movieGenreIds.Count == 0 && tvGenreIds.Count == 0 && string.IsNullOrEmpty(primaryLanguage))
        {
            // Custom or newly localized genres must not leave retrieval empty; metadata can resolve new aliases before scoring.
            await GatherColdStartCandidatesAsync(client, baseUri, apiKey, allCandidates, cancellationToken).ConfigureAwait(false);
        }

        foreach (var genreId in tvGenreIds)
        {
            var items = await ExecuteDiscoverQueryAsync(
                client, baseUri, apiKey, $"api/v1/discover/tv/genre/{genreId}?page=1", cancellationToken, requireSuccess: true).ConfigureAwait(false);
            StampMediaType(items, "tv");
            allCandidates.AddRange(items);
        }

        // Query B: personal title recommendations when supported by real history; otherwise page-2 variety.
        if (movieGenreIds.Count > 0)
        {
            await GatherVarietyCandidatesAsync(client, baseUri, apiKey, (MediaTypeMovie, movieGenreIds[0]), personal.Seeds, allCandidates, cancellationToken).ConfigureAwait(false);
        }
        else if (personal.Seeds.TryGetValue(MediaTypeMovie, out var movieSeed))
        {
            await GatherSeedCandidatesAsync(client, baseUri, apiKey, MediaTypeMovie, movieSeed, allCandidates, cancellationToken).ConfigureAwait(false);
        }

        if (tvGenreIds.Count > 0)
        {
            await GatherVarietyCandidatesAsync(client, baseUri, apiKey, ("tv", tvGenreIds[0]), personal.Seeds, allCandidates, cancellationToken).ConfigureAwait(false);
        }
        else if (personal.Seeds.TryGetValue("tv", out var tvSeed))
        {
            await GatherSeedCandidatesAsync(client, baseUri, apiKey, "tv", tvSeed, allCandidates, cancellationToken).ConfigureAwait(false);
        }

        foreach (var lane in personal.Seeds.Where(pair => pair.Key.Contains(':', StringComparison.Ordinal)).OrderBy(pair => pair.Key, StringComparer.Ordinal).Take(2))
        {
            var type = lane.Key.Split(':')[0];
            await GatherSeedCandidatesAsync(client, baseUri, apiKey, type, lane.Value, allCandidates, cancellationToken).ConfigureAwait(false);
        }

        // Query C: Language-based discovery if user has clear preference.
        // primaryLanguage is already validated as ISO 639-1 by GetPrimaryLanguageForDiscovery.
        if (!string.IsNullOrEmpty(primaryLanguage))
        {
            var langMovies = await ExecuteDiscoverQueryAsync(
                client, baseUri, apiKey, $"api/v1/discover/movies/language/{primaryLanguage}?page=1", cancellationToken, requireSuccess: true).ConfigureAwait(false);
            allCandidates.AddRange(langMovies);

            var langTv = await ExecuteDiscoverQueryAsync(
                client, baseUri, apiKey, $"api/v1/discover/tv/language/{primaryLanguage}?page=1", cancellationToken, requireSuccess: true).ConfigureAwait(false);
            StampMediaType(langTv, "tv");
            allCandidates.AddRange(langTv);
        }
    }

    private async Task GatherVarietyCandidatesAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        (string MediaType, string GenreId) route,
        IReadOnlyDictionary<string, int> seeds,
        List<TmdbDiscoverItem> candidates,
        CancellationToken cancellationToken)
    {
        var (mediaType, genreId) = route;
        var seed = seeds.GetValueOrDefault(mediaType);
        var collection = mediaType == MediaTypeMovie ? "movies" : "tv";
        // Verified Seerr GET routes: /api/v1/movie/{id}/recommendations and /api/v1/tv/{id}/recommendations.
        var path = seed > 0
            ? $"api/v1/{mediaType}/{seed}/recommendations?page=1"
            : $"api/v1/discover/{collection}/genre/{genreId}?page=2";
        var items = await ExecuteDiscoverQueryAsync(client, baseUri, apiKey, path, cancellationToken).ConfigureAwait(false);
        if (seed > 0 && items.Count == 0)
        {
            // Only a conclusive empty/404 supplier reaches here; auth, throttle and deferral errors propagate.
            // Reuse the existing alternative once, never invent another lane or retry the failed supplier.
            items = await ExecuteDiscoverQueryAsync(client, baseUri, apiKey, $"api/v1/discover/{collection}/genre/{genreId}?page=2", cancellationToken, requireSuccess: true).ConfigureAwait(false);
            seed = 0;
        }

        StampMediaType(items, mediaType);
        foreach (var item in items)
        {
            item.PersonalSeedKey = seed > 0 ? $"{mediaType}:{seed}" : null;
        }

        candidates.AddRange(items);
    }

    private async Task GatherSeedCandidatesAsync(HttpClient client, Uri baseUri, string apiKey, string mediaType, int seed, List<TmdbDiscoverItem> candidates, CancellationToken cancellationToken)
    {
        List<TmdbDiscoverItem> items;
        try
        {
            items = await ExecuteDiscoverQueryAsync(client, baseUri, apiKey, $"api/v1/{mediaType}/{seed}/recommendations?page=1", cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception) when (exception is not ProviderDeferredException && exception.StatusCode is >= HttpStatusCode.InternalServerError && candidates.Count > 0)
        {
            // A supplemental seed cannot invalidate successful public retrieval; throttle and caller cancellation still propagate.
            return;
        }

        StampMediaType(items, mediaType);
        foreach (var item in items)
        {
            item.PersonalSeedKey = $"{mediaType}:{seed}";
        }

        candidates.AddRange(items);
    }

    /// <summary>
    ///     Builds the per-user exclusion set by merging the shared library exclusions with the user's dismissed and previously requested items (best-effort; failures are logged).
    /// </summary>
    private HashSet<(int TmdbId, string MediaType)> BuildUserExclusionSet(
        UserWatchProfile profile,
        HashSet<(int TmdbId, string MediaType)> excludedTmdbIds)
    {
        var userExcluded = new HashSet<(int TmdbId, string MediaType)>(excludedTmdbIds);
        try
        {
            var pending = _feedbackStore.GetPendingRequestedItems(profile.UserId);
            if (pending is not null)
            {
                userExcluded.UnionWith(pending);
            }

            var dismissed = _feedbackStore.GetDismissedItems(profile.UserId);
            var requested = _feedbackStore.GetRequestedItems(profile.UserId);
            if (dismissed.Count > 0 || requested.Count > 0)
            {
                userExcluded.UnionWith(dismissed);
                userExcluded.UnionWith(requested);
            }
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            if (_feedbackStore is DiscoveryFeedbackStore)
            {
                // The outer generation boundary retains the previous pool. Never
                // publish fresh candidates against an unknown existing feedback file.
                throw;
            }

            _pluginLog.LogDebug(
                LogCategory,
                $"Could not load dismissed/requested items for user {profile.UserName}: {ex.Message}",
                _logger);
        }

        return userExcluded;
    }

    private HashSet<(int TmdbId, string MediaType)>? TryBuildExternalExclusionSet(UserWatchProfile profile, HashSet<(int TmdbId, string MediaType)> shared)
    {
        try
        {
            return BuildUserExclusionSet(profile, shared);
        }
        catch (IOException ex) when (_feedbackStore is DiscoveryFeedbackStore)
        {
            // Provider fetches succeeded. Local evidence unavailability is retryable
            // here and must not poison Trakt's shared provider-failure backoff.
            _pluginLog.LogWarning(LogCategory, "External scoring deferred: local feedback evidence is unavailable.", ex, _logger);
            return null;
        }
    }

    // Folds the user's own currently-cached local discovery recommendations into an exclusion set, so an
    // external source (Trakt) never surfaces a title the "For you" tab already shows. Keyed on
    // (TmdbId, lowercased MediaType) to match DeduplicateAndFilter's exclusion lookup. Best-effort: any read
    // failure leaves the set untouched rather than aborting external scoring.
    private async Task AddOwnRecommendationExclusionsAsync(Guid jellyfinUserId, HashSet<(int TmdbId, string MediaType)> userExcluded, CancellationToken cancellationToken)
    {
        try
        {
            var ownResult = (await _cache.LoadAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(r => r.UserId.Equals(jellyfinUserId));
            if (ownResult is null)
            {
                return;
            }

            foreach (var rec in ownResult.Recommendations)
            {
                var mediaType = string.IsNullOrWhiteSpace(rec.MediaType) ? MediaTypeMovie : rec.MediaType.Trim().ToLowerInvariant();
                userExcluded.Add((rec.TmdbId, mediaType));
            }
        }
        catch (Exception ex) when (!ex.IsFatal() && !cancellationToken.IsCancellationRequested)
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Could not load own recommendations to exclude for user {jellyfinUserId}: {ex.Message}",
                _logger);
        }
    }

    private async Task<List<TmdbDiscoverItem>> ExecuteDiscoverQueryAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        string queryPath,
        CancellationToken cancellationToken,
        bool requireSuccess = false)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var delayAfter = false;
        try
        {
            using var request = BuildRequest(HttpMethod.Get, baseUri, queryPath, apiKey);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _pluginLog.LogDebug(
                    LogCategory,
                    $"Query returned HTTP {(int)response.StatusCode}: {queryPath}",
                    _logger);
                if (requireSuccess || response.StatusCode != HttpStatusCode.NotFound)
                {
                    response.EnsureSuccessStatusCode();
                }

                return [];
            }

            var json = await HttpResponseReader.ReadLimitedAsync(response.Content, cancellationToken, HttpResponseReader.MetadataMaxBytes).ConfigureAwait(false);
            var page = JsonSerializer.Deserialize<TmdbDiscoverResponse>(json, JsonOptions);
            if (page?.Results is not { } results)
            {
                throw new JsonException("Provider discovery response or its results were null.");
            }

            delayAfter = true;
            return results;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _pluginLog.LogWarning(LogCategory, $"Query timed out: {queryPath}", ex, _logger);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or ResponseTooLargeException)
        {
            _pluginLog.LogWarning(LogCategory, $"Query failed: {queryPath} - {ex.Message}", ex, _logger);
            throw;
        }
        finally
        {
            if (delayAfter && !cancellationToken.IsCancellationRequested)
            {
                await ApplyInterQueryDelayAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Applies the inter-query rate-limit delay, swallowing the benign cancellation
    ///     of the delay itself.
    /// </summary>
    private static async Task ApplyInterQueryDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(InterQueryDelay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // intentionally empty: cancellation of the inter-query delay is expected and benign.
        }
    }

    private Task<HashSet<(int TmdbId, string MediaType)>> GetCachedExclusionsCoreAsync(PluginConfiguration config, bool includeLibrary, CancellationToken cancellationToken)
        => GetScopedCachedExclusionsCoreAsync(config, includeLibrary, null, cancellationToken);

    private async Task<HashSet<(int TmdbId, string MediaType)>> GetScopedCachedExclusionsCoreAsync(
        PluginConfiguration config,
        bool includeLibrary,
        Action<ExclusionCommitStamp>? captureScope,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var live = Plugin.Instance?.Configuration ?? config;
            var captured = new PluginConfiguration
            {
                RadarrInstances = CaptureInstances(live.GetEffectiveRadarrInstances()),
                SonarrInstances = CaptureInstances(live.GetEffectiveSonarrInstances())
            };
            var scope = ExclusionSourceScope(captured);
            Task<HashSet<(int TmdbId, string MediaType)>>? build;
            HashSet<(int TmdbId, string MediaType)>? cached = null;
            string? buildScope;
            lock (_exclusionCacheLock)
            {
                if (_cachedExclusions is not null && _cachedExclusionsScope == scope && DateTime.UtcNow < _exclusionsExpiry)
                {
                    cached = new HashSet<(int TmdbId, string MediaType)>(_cachedExclusions);
                }

                if (cached is null && _inflightExclusionBuild is not { IsCompleted: false })
                {
                    _inflightExclusionScope = scope;
                    _inflightExclusionBuild = StartExclusionBuildAsync(captured, scope);
                }

                build = _inflightExclusionBuild;
                buildScope = _inflightExclusionScope;
            }

            if (cached is null)
            {
                var fresh = await build!.WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (buildScope != scope)
                {
                    continue;
                }

                cached = new HashSet<(int TmdbId, string MediaType)>(fresh);
            }

            var commitStamp = CaptureExclusionCommitStampIfNeeded(captureScope, scope, Plugin.Instance?.Configuration ?? config, cached);
            AddOptionalLibraryExclusions(cached, includeLibrary, cancellationToken);
            if (ExclusionSourceScope(Plugin.Instance?.Configuration ?? config) == scope)
            {
                PublishExclusionCommitStamp(captureScope, commitStamp);
                return cached;
            }
        }
    }

    private void AddOptionalLibraryExclusions(HashSet<(int TmdbId, string MediaType)> excluded, bool includeLibrary, CancellationToken cancellationToken)
    {
        if (includeLibrary)
        {
            AddLibraryExclusions(excluded, cancellationToken);
        }
    }

    private static string ExclusionSourceScope(PluginConfiguration config)
    {
        static string Scope(string source, ArrInstanceConfig instance)
            => TitleMetadataCache.SourceDigest(new MetadataSourceScope(source, instance.Url, instance.ApiKey), instance.SkipCertificateValidation.ToString());
        return string.Join(':', config.GetEffectiveRadarrInstances().Select(instance => Scope(RadarrServiceType, instance))
            .Concat(config.GetEffectiveSonarrInstances().Select(instance => Scope(SonarrServiceType, instance))).OrderBy(value => value, StringComparer.Ordinal));
    }

    // Starts a single shared exclusion build, publishes the result to the cache before the task
    // completes, and clears the in-flight slot once it settles. Publishing inside the task closes
    // the window where a caller arriving after the build settled but before the cache was written
    // would start a second build. Runs on its own token so it is not cancelled by any one caller's
    // token; a failed build writes nothing, so it stays on the retriable path.
    private Task<HashSet<(int TmdbId, string MediaType)>> StartExclusionBuildAsync(PluginConfiguration config, string scope)
    {
        Task<HashSet<(int TmdbId, string MediaType)>> build = BuildAndCacheExclusionSetAsync(config, scope);
        _ = build.ContinueWith(
            _ =>
            {
                lock (_exclusionCacheLock)
                {
                    // Clear only our own slot. A caller arriving after this build settles but before
                    // this continuation runs may have already installed a replacement build; wiping it
                    // would strand that fresh request and force yet another build.
                    if (ReferenceEquals(_inflightExclusionBuild, build))
                    {
                        _inflightExclusionBuild = null;
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return build;
    }

    private async Task<HashSet<(int TmdbId, string MediaType)>> BuildAndCacheExclusionSetAsync(PluginConfiguration config, string scope)
    {
        var fresh = await BuildArrExclusionsAsync(config, CancellationToken.None).ConfigureAwait(false);
        lock (_exclusionCacheLock)
        {
            _cachedExclusions = fresh;
            _exclusionsExpiry = DateTime.UtcNow.Add(ExclusionCacheTtl);
            _cachedExclusionsScope = scope;
        }

        return fresh;
    }

    private async Task<HashSet<(int TmdbId, string MediaType)>> BuildArrExclusionsAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        // Cache only ARR ownership. Resolve physical library identities afresh so
        // withdrawn alias sources or expired mappings cannot outlive their evidence.
        var excluded = new HashSet<(int TmdbId, string MediaType)>();
        await AddRadarrExclusionsAsync(config, excluded, cancellationToken).ConfigureAwait(false);

        // Exclude TV series already in Sonarr (Sonarr v4+ provides tmdbId; v3 entries are skipped via TmdbId > 0 guard)
        await AddSonarrExclusionsAsync(config, excluded, cancellationToken).ConfigureAwait(false);

        return excluded;
    }

    /// <summary>
    ///     Adds the TMDb IDs of movies and series already present in the Jellyfin library to the exclusion set.
    /// </summary>
    /// <remarks>
    ///     This scans the whole library and deliberately ignores the recommendation ExcludedLibraries
    ///     setting. Discovery surfaces titles the user does not yet own, so anything already in any
    ///     library, even one excluded from recommendation scoring, must not be suggested for a new
    ///     request. Excluding a library hides its titles from recommendations; it does not make
    ///     Discovery offer to acquire copies the user already has.
    /// </remarks>
    /// <param name="excluded">The exclusion set to add library entries into.</param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    private void AddLibraryExclusions(HashSet<(int TmdbId, string MediaType)> excluded, CancellationToken cancellationToken)
    {
        // A library-query failure is non-fatal to discovery: the Radarr and Sonarr sources still
        // provide exclusions, so a broken library scan must not abort the whole generation before
        // they run. Contain it here the way the Arr fetches contain their own failures.
        try
        {
            var libraryItems = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series]
            });

            // Virtual stub entries carry a real TMDb id but no owned media file, so they must not join the
            // exclusion set. Filtering here keeps TmdbLibraryMapper free of location concerns.
            var ownedItems = libraryItems.Where(item => !_virtualItemDetector.IsVirtual(item)).ToList();

            var before = excluded.Count;
            foreach (var key in TitleProviderIdentity.ResolveTmdbKeys(ownedItems, _titleMetadataCache, Plugin.Instance?.Configuration ?? new PluginConfiguration(), cancellationToken))
            {
                excluded.Add(key);
            }

            _pluginLog.LogDebug(
                LogCategory,
                $"Library exclusions: {libraryItems.Count} scanned, {libraryItems.Count - ownedItems.Count} virtual skipped, {excluded.Count - before} added.",
                _logger);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to read Jellyfin library for discovery exclusions: {ex.Message}. Continuing with Arr sources.",
                ex,
                _logger);
        }
    }

    /// <summary>
    ///     Adds TMDb IDs of movies already present in the configured Radarr instances to the exclusion set.
    /// </summary>
    /// <param name="config">The plugin configuration providing Radarr instances.</param>
    /// <param name="excluded">The exclusion set to add movie entries into.</param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task AddRadarrExclusionsAsync(
        PluginConfiguration config,
        HashSet<(int TmdbId, string MediaType)> excluded,
        CancellationToken cancellationToken)
    {
        await AddArrExclusionsAsync(
            config.GetEffectiveRadarrInstances(),
            (instance, apiKey, ct) => _arrIntegration.GetRadarrMoviesAsync(instance.Url, apiKey, instance.SkipCertificateValidation, ct),
            static m => m.TmdbId,
            MediaTypeMovie,
            "Radarr",
            excluded,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Adds TMDb IDs of series already present in the configured Sonarr instances to the exclusion set.
    /// </summary>
    /// <param name="config">The plugin configuration providing Sonarr instances.</param>
    /// <param name="excluded">The exclusion set to add series entries into.</param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task AddSonarrExclusionsAsync(
        PluginConfiguration config,
        HashSet<(int TmdbId, string MediaType)> excluded,
        CancellationToken cancellationToken)
    {
        await AddArrExclusionsAsync(
            config.GetEffectiveSonarrInstances(),
            (instance, apiKey, ct) => _arrIntegration.GetSonarrSeriesAsync(instance.Url, apiKey, instance.SkipCertificateValidation, ct),
            static s => s.TmdbId,
            "tv",
            "Sonarr",
            excluded,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Shared exclusion-set builder for Radarr and Sonarr. Iterates the given Arr instances, fetches each instance's items, and adds the TMDb IDs (filtered by TmdbId &gt; 0) under the supplied media type.
    /// </summary>
    /// <typeparam name="T">The Arr item type (movie or series).</typeparam>
    /// <param name="instances">The effective Arr instances to query.</param>
    /// <param name="fetch">Delegate fetching the items for an instance (instance, unprotected API key, token).</param>
    /// <param name="tmdbSelector">Selects the TMDb ID from an item.</param>
    /// <param name="mediaType">The media type recorded in the exclusion set.</param>
    /// <param name="arrName">The Arr display name used in log messages (Radarr/Sonarr).</param>
    /// <param name="excluded">The exclusion set to add entries into.</param>
    /// <param name="cancellationToken">Cooperative cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task AddArrExclusionsAsync<T>(
        IEnumerable<ArrInstanceConfig> instances,
        Func<ArrInstanceConfig, string, CancellationToken, Task<List<T>?>> fetch,
        Func<T, int> tmdbSelector,
        string mediaType,
        string arrName,
        HashSet<(int TmdbId, string MediaType)> excluded,
        CancellationToken cancellationToken)
    {
        foreach (var instance in instances)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var items = await fetch(
                    instance, _secretProtector.Unprotect(instance.ApiKey), cancellationToken).ConfigureAwait(false);
                if (items != null)
                {
                    foreach (var tmdbId in items.Select(tmdbSelector).Where(tmdbId => tmdbId > 0))
                    {
                        excluded.Add((tmdbId, mediaType));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException or JsonException)
            {
                _pluginLog.LogWarning(
                    LogCategory,
                    $"Failed to fetch {arrName} exclusion data from {instance.Url}: {ex.Message}. Continuing with remaining instances.",
                    ex,
                    _logger);
            }
        }
    }

    /// <summary>
    ///     Deduplicates candidates against the exclusion set, removes low-rated items, applies parental rating filtering, and optionally filters by year relevance.
    /// </summary>
    private static List<TmdbDiscoverItem> DeduplicateAndFilterAt(
        List<TmdbDiscoverItem> candidates,
        HashSet<(int TmdbId, string MediaType)> excludedTmdbIds,
        int? maxParentalRating,
        double minVoteAverage,
        double avgYear,
        bool isChildAccount,
        DateTime referenceTimeUtc)
    {
        var result = new List<TmdbDiscoverItem>();

        // For year-based post-filtering: compute acceptable year range
        var minYear = ComputeMinYear(avgYear, isChildAccount, referenceTimeUtc);

        foreach (var candidate in ConsolidateCandidates(candidates))
        {
            var mediaTypeKey = (candidate.MediaType ?? MediaTypeMovie).ToLowerInvariant();

            if (!PassesPreDedupFilters(candidate, mediaTypeKey, excludedTmdbIds, minVoteAverage))
            {
                continue;
            }

            if (!PassesPostDedupFilters(candidate, maxParentalRating, minYear))
            {
                continue;
            }

            result.Add(candidate);
        }

        return result;
    }

    private static List<TmdbDiscoverItem> ConsolidateCandidates(IEnumerable<TmdbDiscoverItem> candidates)
    {
        // Prefer complete/corrected observations deterministically, but latch authoritative restrictions
        // across every duplicate. A permissive row can repair missing fields, never an actual age denial.
        return candidates.Where(candidate => candidate.Id > 0)
            .GroupBy(candidate => (candidate.Id, Type: (candidate.MediaType ?? MediaTypeMovie).ToLowerInvariant()))
            .OrderBy(group => group.Key.Type, StringComparer.Ordinal).ThenBy(group => group.Key.Id)
            .Select(group =>
            {
                var rows = group.ToArray();
                if (rows.Length == 1)
                {
                    rows[0].MediaType = group.Key.Type;
                    return rows[0];
                }

                var ordered = rows.OrderBy(candidate => candidate.RequiredImdbId is not null)
                    .ThenByDescending(candidate => candidate.MetadataFetchSucceeded)
                    .ThenByDescending(candidate => candidate.TitleMetadata?.FetchedAtUtc)
                    .ThenByDescending(candidate => candidate.EffectiveReleaseDate?.Year ?? candidate.SourceYear)
                    .ThenByDescending(candidate => candidate.VoteAverageValue)
                    .ThenBy(candidate => JsonSerializer.Serialize(candidate), StringComparer.Ordinal)
                    .ThenBy(candidate => JsonSerializer.Serialize(candidate.TitleMetadata), StringComparer.Ordinal)
                    .ThenBy(candidate => JsonSerializer.Serialize(new { candidate.KnownPeople, candidate.Credits, candidate.KnownKeywords, candidate.KnownStudios, candidate.SourceGenres, candidate.CollectionId, candidate.CollectionName, candidate.TraktSlug, candidate.SimklPath, candidate.RequiredImdbId, candidate.PredictionOrigin }), StringComparer.Ordinal)
                    .ToArray();
                var best = ordered[0];
                best.MediaType = group.Key.Type;
                best.VoteAverageValue = rows.OrderByDescending(candidate => candidate.MetadataFetchSucceeded)
                    .ThenByDescending(candidate => candidate.TitleMetadata?.FetchedAtUtc).ThenByDescending(candidate => candidate.VoteAverageValue)
                    .Select(candidate => candidate.VoteAverageValue).FirstOrDefault(value => value.HasValue);
                best.PopularityValue ??= ordered.Select(candidate => candidate.PopularityValue).FirstOrDefault(value => value.HasValue);
                best.Adult = rows.Any(candidate => candidate.Adult);
                var strongest = rows.Where(candidate => candidate.CertificationScore.HasValue)
                    .OrderByDescending(candidate => candidate.CertificationScore).ThenBy(candidate => candidate.CertificationPolicyCountry, StringComparer.Ordinal).FirstOrDefault();
                if (strongest is not null)
                {
                    best.CertificationScore = strongest.CertificationScore;
                    best.CertificationPolicyCountry = strongest.CertificationPolicyCountry;
                }

                best.MediaInfo = ordered.Where(candidate => candidate.IsAlreadyAvailable).Select(candidate => candidate.MediaInfo).FirstOrDefault() ?? best.MediaInfo;
                best.SourceRank = rows.Select(candidate => candidate.SourceRank).Min();
                best.PersonalSeedKey = rows.Select(candidate => candidate.PersonalSeedKey).OfType<string>().Order(StringComparer.Ordinal).FirstOrDefault();
                return best;
            }).ToList();
    }

    /// <summary>
    ///     Filters applied before deduplication: exclusion set, Seerr availability, and minimum rating.
    /// </summary>
    private static bool PassesPreDedupFilters(
        TmdbDiscoverItem candidate,
        string mediaTypeKey,
        HashSet<(int TmdbId, string MediaType)> excludedTmdbIds,
        double minVoteAverage)
    {
        if (excludedTmdbIds.Contains((candidate.Id, mediaTypeKey)))
        {
            return false;
        }

        // Seerr already knows this title is (partially) available in the library, so recommending
        // it would just surface something the user can already watch.
        if (candidate.IsAlreadyAvailable)
        {
            return false;
        }

        // Unknown list scores get one bounded cache/detail opportunity; final selection still requires a rating.
        return !candidate.HasRatingMetadata || candidate.VoteAverage >= minVoteAverage;
    }

    /// <summary>
    ///     Filters applied after deduplication: parental rating and year relevance.
    /// </summary>
    private static bool PassesPostDedupFilters(
        TmdbDiscoverItem candidate,
        int? maxParentalRating,
        int minYear)
    {
        // Parental rating filter: exclude adult content and restricted genres
        if (ParentalRatingHelper.ShouldExclude(candidate, maxParentalRating))
        {
            return false;
        }

        return PassesYearFilter(candidate, minYear);
    }

    private static bool PassesYearFilter(TmdbDiscoverItem candidate, int minimumYear)
        => minimumYear <= 0 || (candidate.EffectiveReleaseDate?.Year ?? candidate.SourceYear) is not { } year || year >= minimumYear;

    /// <summary>
    ///     Computes the minimum acceptable release year for year-based post-filtering, or 0 when no year filtering applies (child accounts or no average year signal).
    /// </summary>
    private static int ComputeMinYear(double avgYear, bool isChildAccount, DateTime? referenceTimeUtc = null)
    {
        var currentYear = (referenceTimeUtc ?? DateTime.UtcNow).Year;
        var minYear = 0;
        if (!isChildAccount && avgYear > 0)
        {
            // Users who watch modern content: exclude very old films
            if (avgYear >= currentYear - 6)
            {
                minYear = currentYear - 12; // Last 12 years
            }
            else if (avgYear >= 2000)
            {
                minYear = (int)avgYear - 15; // Wide window around their preference
            }
        }

        return minYear;
    }

    private static List<string> BuildGenreIdList(
        IEnumerable<string> genres,
        Func<string, int?> mapper)
    {
        return genres
            .Select(mapper)
            .Where(id => id.HasValue)
            .Select(id => id!.Value.ToString(CultureInfo.InvariantCulture))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///     Defensively stamps the MediaType on items fetched from typed discover endpoints. Seerr typed endpoints (e.g.
    /// </summary>
    private static void StampMediaType(List<TmdbDiscoverItem> items, string mediaType)
    {
        foreach (var item in items)
        {
            item.MediaType = mediaType;
        }
    }

    /// <summary>
    ///     Gets the primary language code for Seerr language-based discovery endpoints. Returns a 2-letter ISO 639-1 code (e.g.
    /// </summary>
    private static string? GetPrimaryLanguageForDiscovery(UserWatchProfile profile)
    {
        var primaryLang = profile.PrimaryLanguage;
        if (string.IsNullOrWhiteSpace(primaryLang))
        {
            return null;
        }

        // Only use language discovery if the user has actively chosen this language
        // at least 3 times (not just forced because it was the only option)
        if (profile.LanguageProfile.TryGetValue(primaryLang, out var entry) && entry.ChosenCount >= 3)
        {
            var lang = primaryLang.ToLowerInvariant();
            // Validate ISO 639-1 format here - the canonical place that owns the "primary language"
            // decision - so downstream URL-building receives a pre-validated code.
            return lang.Length == 2 && char.IsAsciiLetter(lang[0]) && char.IsAsciiLetter(lang[1]) ? lang : null;
        }

        return null;
    }

    /// <summary>
    ///     Builds the set of preferred people (actors/directors) from the user's watch history.
    /// </summary>
    private static HashSet<string> BuildPreferredPeopleSet(UserWatchProfile profile)
    {
        if (profile.PeopleProfile.Count == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var topPeople = profile.TopPeople;
        return new HashSet<string>(topPeople, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Enriches the top candidates with credits (cast/director) data from Seerr. Fetches /api/v1/movie/{id} or /api/v1/tv/{id} for each candidate and populates the KnownPeople list with top-billed actors and directors.
    /// </summary>
    private async Task EnrichTopCandidatesWithCreditsAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        List<TmdbDiscoverItem> candidates,
        CancellationToken cancellationToken)
    {
        using var semaphore = new SemaphoreSlim(CreditsEnrichmentParallelism, CreditsEnrichmentParallelism);
        var tasks = candidates.Select(async candidate =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnrichCandidateWithCreditsAsync(
                    client, baseUri, apiKey, candidate, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                semaphore.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    ///     Fetches credits for a single candidate and populates its KnownPeople list, bounded by CreditsEnrichmentTimeoutMs.
    /// </summary>
    private async Task EnrichCandidateWithCreditsAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        TmdbDiscoverItem candidate,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(CreditsEnrichmentTimeoutMs));

        try
        {
            await EnrichCandidateWithMetadataAsync(client, baseUri, apiKey, candidate, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or TimeoutException)
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Credits enrichment failed for {candidate.MediaType}#{candidate.Id}: {ex.Message}",
                _logger);
        }
    }

    /// <summary>
    ///     Enriches mapped external candidates with Seerr metadata (genres, adult flag, poster, rating
    ///     fallback, popularity, availability) BEFORE filtering, with bounded parallelism. External sources
    ///     arrive without this data, and restricted accounts require verified certifications. Returns the
    ///     keys that were successfully enriched; failures leave the item untouched for the caller to fail
    ///     closed on. Source-provided values are never overwritten, only missing ones are filled.
    /// </summary>
    private async Task<MetadataEnrichmentResult> EnrichRequiredMetadataAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        List<TmdbDiscoverItem> candidates,
        CancellationToken cancellationToken,
        bool rankBasedOrdering = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(RequiredMetadataBudgetMs));
        try
        {
            var prioritized = rankBasedOrdering
                ? candidates.Order(Comparer<TmdbDiscoverItem>.Create(CompareBySourceRank)).ToList()
                : candidates.OrderByDescending(candidate => candidate.HasRatingMetadata).ToList();
            var enriched = await EnrichCandidatesWithMetadataAsync(client, baseUri, apiKey, prioritized, budget.Token).ConfigureAwait(false);
            return new MetadataEnrichmentResult(enriched, candidates.All(candidate => candidate.MetadataFetchSucceeded), candidates.Any(candidate => candidate.MetadataFetchLocallyDeferred));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var enriched = candidates.Where(candidate => candidate.MetadataFetchSucceeded).Select(candidate => (candidate.Id, candidate.MediaType)).ToHashSet();
            return new MetadataEnrichmentResult(enriched, false, candidates.Any(candidate => candidate.MetadataFetchLocallyDeferred));
        }
    }

    private static void RequireCompleteLocalAdmission(MetadataEnrichmentResult result)
    {
        if (result.LocallyDeferred)
        {
            throw new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "Required certification acquisition was locally deferred; the previous complete pool must be retained.");
        }
    }

    private void RequireExternalScoringCapacity()
    {
        if (!Resources.TryRequireCapacity())
        {
            throw new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "External scoring locally deferred under runtime memory pressure; existing pools and evidence remain retained.");
        }
    }

    private async Task<HashSet<(int TmdbId, string MediaType)>> EnrichCandidatesWithMetadataAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        List<TmdbDiscoverItem> candidates,
        CancellationToken cancellationToken)
    {
        var enriched = new HashSet<(int TmdbId, string MediaType)>();
        using var semaphore = new SemaphoreSlim(MetadataEnrichmentParallelism, MetadataEnrichmentParallelism);
        var tasks = candidates.Select(async candidate =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await EnrichCandidateWithMetadataAsync(
                    client, baseUri, apiKey, candidate, cancellationToken).ConfigureAwait(false))
                {
                    lock (enriched)
                    {
                        enriched.Add((candidate.Id, candidate.MediaType));
                    }
                }
            }
            finally
            {
                semaphore.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        return enriched;
    }

    /// <summary>
    ///     Fetches Seerr metadata for a single candidate and fills missing fields, bounded by MetadataEnrichmentTimeoutMs.
    /// </summary>
    /// <returns>True when the detail fetch succeeded (even if it carried no new fields).</returns>
    private Task<bool> EnrichCandidateWithMetadataAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        TmdbDiscoverItem candidate,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
        => EnrichMetadataRequestAsync(client, baseUri, apiKey, candidate, cancellationToken, forceRefresh, null);

    private async Task<bool> EnrichMetadataRequestAsync(
        HttpClient client,
        Uri baseUri,
        string apiKey,
        TmdbDiscoverItem candidate,
        CancellationToken cancellationToken,
        bool forceRefresh = false,
        MetadataRequestContext? requestContext = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!forceRefresh && candidate.MetadataFetchAttempted)
        {
            return candidate.MetadataFetchSucceeded;
        }

        ExternalCandidateFeatureBuilder.CaptureSupplierInputs(candidate);
        candidate.MetadataFetchAttempted = true;
        candidate.MetadataFetchSucceeded = false;
        candidate.MetadataFetchLocallyDeferred = false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(MetadataEnrichmentTimeoutMs));

        var requestedLanguage = requestContext is null ? _serverConfiguration?.Configuration?.PreferredMetadataLanguage : requestContext.Language;
        var scopeConfig = CurrentMetadataConfiguration(baseUri, apiKey, CapturedTransportPolicy(client));
        var scope = scopeConfig is null ? null : TitleMetadataCache.SeerrScope(scopeConfig, requestedLanguage);
        var mediaPath = MetadataPath(candidate, requestedLanguage);
        var cacheKey = MetadataPolicyCacheKey(baseUri, apiKey, mediaPath, CapturedTransportPolicy(client));
        var cachedDetail = forceRefresh ? null : CachedDetail(cacheKey);
        if (cachedDetail is not null)
        {
            return ApplyCapturedCachedDetail(candidate, cachedDetail, baseUri, apiKey, requestedLanguage, scope);
        }

        try
        {
            cts.Token.ThrowIfCancellationRequested();
            var fetched = await GetMetadataDetailAsync(new(client, baseUri, apiKey, mediaPath, cacheKey, candidate.Id, forceRefresh, requestContext), cts.Token).ConfigureAwait(false);
            return ApplyFetchedCandidateMetadata(candidate, fetched, baseUri, apiKey, requestedLanguage, scope);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ProviderDeferredException)
        {
            candidate.MetadataFetchLocallyDeferred = true;
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or TimeoutException or ResponseTooLargeException)
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Metadata enrichment failed for {candidate.MediaType}#{candidate.Id}: {ex.Message}",
                _logger);
            return false;
        }
    }

    private bool ApplyCapturedCachedDetail(TmdbDiscoverItem candidate, CachedMediaDetail cached, Uri baseUri, string apiKey, string? language, string? scope)
    {
        if (_scoringReferences.TryGetValue(candidate, out var scoring) && cached.ExpiresAtUtc.Subtract(SeerrUserCacheTtl) > scoring.CapturedAtUtc)
        {
            return false;
        }

        candidate.MetadataFetchSucceeded = ApplyDetail(candidate, cached.Detail, cached.ExpiresAtUtc.Subtract(SeerrUserCacheTtl), scope);
        CacheSharedTitleMetadata(baseUri, apiKey, language, candidate);
        return candidate.MetadataFetchSucceeded;
    }

    private bool ApplyFetchedCandidateMetadata(TmdbDiscoverItem candidate, MetadataDetailResponse fetched, Uri baseUri, string apiKey, string? language, string? scope)
    {
        if (!fetched.FromTransport && _scoringReferences.TryGetValue(candidate, out var scoring) && fetched.AcquiredAtUtc > scoring.CapturedAtUtc)
        {
            return false;
        }

        if (fetched.Detail is null || !ApplyDetail(candidate, fetched.Detail, fetched.AcquiredAtUtc, scope))
        {
            return false;
        }

        // The shared cache may add another request's fields. Only the original
        // immutable transport observation can prove acquisition by this pass.
        var observed = candidate.SeerrTitleMetadata;
        CacheSharedTitleMetadata(baseUri, apiKey, language, candidate);
        if (fetched.FromTransport && observed is not null)
        {
            _serverMetadataAcquisitions.AddOrUpdate(candidate, observed);
        }

        candidate.MetadataFetchSucceeded = true;
        return true;
    }

    private async Task<MetadataDetailResponse> GetMetadataDetailAsync(MetadataDetailRequest request, CancellationToken cancellationToken)
    {
        MetadataDetailFlight flight;
        var flightKey = request.ForceRefresh ? request.CacheKey + ":fresh:" + Guid.NewGuid().ToString("N") : request.CacheKey;
        lock (_metadataCacheLock)
        {
            if (!request.ForceRefresh && _metadataCache.TryGetValue(request.CacheKey, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
            {
                return new(cached.Detail, cached.ExpiresAtUtc.Subtract(SeerrUserCacheTtl));
            }

            if (_detailFlights.TryGetValue(flightKey, out var current) && !current.Fetch.IsCompleted)
            {
                flight = current;
                AttachWarmupToFlight(flight, request.Context);
                AfterMetadataFlightJoin?.Invoke();
            }
            else
            {
                flight = StartMetadataDetailFlight(request, flightKey);
            }

            if (request.Context is null)
            {
                flight.ScoringWaiters.Add(cancellationToken);
            }
        }

        try
        {
            return await flight.Fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (request.Context is null)
            {
                lock (_metadataCacheLock)
                {
                    flight.ScoringWaiters.Remove(cancellationToken);
                }
            }
        }
    }

    private MetadataDetailFlight StartMetadataDetailFlight(MetadataDetailRequest request, string flightKey)
    {
        // The caller holds _metadataCacheLock through admission and waiter
        // registration, so a queued owner cannot skip ahead of a joining scorer.
        if (_detailFlights.Count >= MaximumMetadataFlights)
        {
            throw new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "Metadata flight capacity is full.");
        }

        if (!Resources.TryRequireCapacity())
        {
            throw new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "New optional metadata acquisition deferred under runtime memory pressure.");
        }

        var flight = new MetadataDetailFlight(request, flightKey);
        _detailFlights[flightKey] = flight;
        AttachWarmupToFlight(flight, request.Context);
        var fetch = FetchMetadataDetailAsync(request, flight);
        _ = fetch.ContinueWith(
            completed => CompleteMetadataDetailFlight(flight, completed),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return flight;
    }

    private void CompleteMetadataDetailFlight(MetadataDetailFlight flight, Task<MetadataDetailResponse> completed)
    {
        lock (_metadataCacheLock)
        {
            if (_detailFlights.TryGetValue(flight.Key, out var active) && ReferenceEquals(active, flight))
            {
                _detailFlights.Remove(flight.Key);
            }
        }

        if (completed.IsCanceled)
        {
            flight.Completion.TrySetCanceled();
        }
        else if (completed.IsFaulted)
        {
            flight.Completion.TrySetException(completed.Exception.InnerExceptions);
            _ = flight.Fetch.Exception;
        }
        else
        {
            flight.Completion.TrySetResult(completed.Result);
        }
    }

    private static void AttachWarmupToFlight(MetadataDetailFlight flight, MetadataRequestContext? context)
    {
        if (context is null)
        {
            return;
        }

        context.ClaimReservation();
        if (flight.LocallyDeferred)
        {
            context.ReleaseReservation();
            return;
        }

        flight.Warmups.Add(context);
        if (flight.TransportAttempted)
        {
            context.BeginJoinedTransport();
        }
    }

    private bool BeginMetadataTransport(MetadataDetailFlight flight)
    {
        lock (_metadataCacheLock)
        {
            var owner = flight.Request.Context;
            if (owner is not null && !flight.ScoringWaiters.Any(token => !token.IsCancellationRequested))
            {
                if (!owner.BeginRequest())
                {
                    _detailFlights.Remove(flight.Key);
                    return false;
                }
            }
            else
            {
                owner?.BeginJoinedTransport();
            }

            foreach (var warmup in flight.Warmups.Where(context => !ReferenceEquals(context, owner)))
            {
                warmup.BeginJoinedTransport();
            }

            flight.TransportAttempted = true;
            return true;
        }
    }

    private static Channel<byte> CreateMetadataSlots()
    {
        var slots = Channel.CreateBounded<byte>(MetadataEnrichmentParallelism);
        for (var index = 0; index < MetadataEnrichmentParallelism; index++)
        {
            slots.Writer.TryWrite(0);
        }

        return slots;
    }

    private async Task<MetadataDetailResponse> FetchMetadataDetailAsync(MetadataDetailRequest input, MetadataDetailFlight flight)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(MetadataEnrichmentTimeoutMs));
        var admitted = false;
        var dispatchChecked = false;
        try
        {
            await _metadataSlots.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
            admitted = true;
            if (!Resources.TryRequireCapacity())
            {
                throw new ProviderDeferredException(TimeSpan.FromSeconds(30), HttpStatusCode.ServiceUnavailable, "Queued metadata acquisition deferred under runtime memory pressure.");
            }

            dispatchChecked = true;
            if (!BeginMetadataTransport(flight))
            {
                return new(null, default);
            }

            using var request = BuildRequest(HttpMethod.Get, input.BaseUri, input.MediaPath, input.ApiKey);
            request.Options.Set(ProviderRequestCoordinator.CallerCancellationKey, CancellationToken.None);
            using var response = await input.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var document = await HttpResponseReader.ReadJsonAsync<JsonDocument>(response.Content, JsonOptions, timeout.Token).ConfigureAwait(false);
            var detail = document?.RootElement.Deserialize<SeerrMediaDetailResponse>(JsonOptions);
            if (detail is null || detail.Id != input.ExpectedId)
            {
                throw new JsonException("Provider detail does not identify the requested title.");
            }

            var acquired = DateTime.UtcNow;
            var mediaType = input.MediaPath.StartsWith("api/v1/tv/", StringComparison.OrdinalIgnoreCase) ? "tv" : MediaTypeMovie;
            var status = SeerrTitleStatus.Parse(document!.RootElement.GetRawText(), input.ExpectedId, mediaType);
            try
            {
                CacheValidatedDetail(input.CacheKey, detail, acquired, status);
            }
            catch (ResponseTooLargeException)
            {
                // Cache admission is optional. The bounded, validated response
                // still supplies its current caller's evidence and certification.
            }

            return new(detail, acquired) { FromTransport = true };
        }
        catch (ProviderDeferredException)
        {
            // The shared HTTP coordinator rejects before its one transport send.
            // Retire only this locally deferred attempt, never a started request.
            lock (_metadataCacheLock)
            {
                flight.LocallyDeferred = true;
                foreach (var context in flight.Warmups)
                {
                        context.ReleaseUndispatched();
                }
            }

            throw; // Local admission/cooldown is not a failed provider fetch.
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            Interlocked.Increment(ref _detailFetchFailures);
            throw;
        }
        finally
        {
            // Before dispatch, only this flight owns the original reservation.
            // After the dispatch check it has already been consumed; releasing by
            // title then could erase a later reservation after local deferral.
            if (!dispatchChecked)
            {
                lock (_metadataCacheLock)
                {
                    foreach (var context in flight.Warmups)
                    {
                        context.ReleaseReservation();
                    }
                }
            }

            if (admitted)
            {
                _metadataSlots.Writer.TryWrite(0);
            }
        }
    }

    internal MetadataCacheStatistics CaptureMetadataStatistics()
    {
        lock (_metadataCacheLock)
        {
            return new(_metadataCache.Count, _detailCacheBytes, _detailFlights.Count, Interlocked.Read(ref _detailFetchFailures), MaximumDetailCacheBytes, MaximumDetailEntryBytes);
        }
    }

    private void CacheSharedTitleMetadata(Uri baseUri, string apiKey, string? requestedLanguage, TmdbDiscoverItem candidate)
    {
        if (_titleMetadataCache is null || candidate.SeerrTitleMetadata is not { } snapshot)
        {
            return;
        }

        if (CurrentMetadataConfiguration(baseUri, apiKey) is { } config
            && snapshot.ObservationScope == TitleMetadataCache.SeerrScope(config, requestedLanguage))
        {
            var stored = _titleMetadataCache.Store(config, snapshot, requestedLanguage);
            if (stored is null)
            {
                return;
            }

            candidate.SeerrTitleMetadata = stored;
            var alias = candidate.TitleMetadata;
            var compatible = alias is not null && TitleProviderIdentity.Compatible(alias, stored);
            var suppliedTvdb = compatible ? alias!.TvdbId : 0;
            var linkedTvdb = stored.TvdbId > 0 ? stored.TvdbId : suppliedTvdb;
            var complementary = _titleMetadataCache.GetForLanguage(
                config,
                candidate.Id,
                candidate.MediaType,
                linkedTvdb,
                stored.ImdbId ?? (compatible ? alias!.ImdbId : null),
                requestedLanguage);
            var local = TitleMetadataMerger.WithSeerrObservation(stored, candidate.TitleMetadata, DateTime.UtcNow);
            candidate.TitleMetadata = TitleMetadataMerger.CombineCurrentObservations(new[] { stored, complementary, local }.OfType<TitleMetadataSnapshot>().ToArray(), DateTime.UtcNow) ?? stored;
            ProjectWinningSeerrGenres(candidate, stored.ObservationScope);
            ProjectWinningSeerrKeywords(candidate, stored.ObservationScope);
        }
    }

    private PluginConfiguration? CurrentMetadataConfiguration(Uri baseUri, string apiKey, bool? expectedSkipCertificateValidation = null)
    {
        if (Plugin.Instance?.Configuration is not { } current)
        {
            return null;
        }

        var captured = new PluginConfiguration
        {
            SeerrUrl = current.SeerrUrl,
            SeerrApiKey = current.SeerrApiKey,
            SeerrSkipCertificateValidation = current.SeerrSkipCertificateValidation,
            RadarrInstances = CaptureInstances(current.GetEffectiveRadarrInstances()),
            SonarrInstances = CaptureInstances(current.GetEffectiveSonarrInstances()),
            TraktSourcingEnabled = current.TraktSourcingEnabled,
            SimklSourcingEnabled = current.SimklSourcingEnabled
        };

        if (expectedSkipCertificateValidation.HasValue && captured.SeerrSkipCertificateValidation != expectedSkipCertificateValidation.Value)
        {
            return null;
        }

        try
        {
            var (configuredUri, configuredKey) = ValidateSeerrConfig(captured.SeerrUrl, _secretProtector.Unprotect(captured.SeerrApiKey));
            return configuredUri == baseUri && configuredKey == apiKey ? captured : null;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // A configuration change during enrichment must not publish metadata into the new scope.
            return null;
        }
    }

    private static string MetadataPath(TmdbDiscoverItem candidate, string? language)
    {
        var path = string.Equals(candidate.MediaType, "tv", StringComparison.OrdinalIgnoreCase)
            ? $"api/v1/tv/{candidate.Id}"
            : $"api/v1/movie/{candidate.Id}";
        return string.IsNullOrWhiteSpace(language) ? path : path + "?language=" + Uri.EscapeDataString(language);
    }

    private static string MetadataPolicyCacheKey(Uri baseUri, string apiKey, string path, bool skipCertificateValidation)
        => MetadataCacheKey(baseUri, apiKey, path) + (skipCertificateValidation ? ":tls:skip" : string.Empty);

    private static string MetadataCacheKey(Uri baseUri, string apiKey, string mediaPath)
        => baseUri.AbsoluteUri + mediaPath + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));

    private CachedMediaDetail? CachedDetail(string key)
    {
        lock (_metadataCacheLock)
        {
            return _metadataCache.TryGetValue(key, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow ? cached : null;
        }
    }

    private void CacheValidatedDetail(string key, SeerrMediaDetailResponse detail, DateTime acquiredAtUtc, SeerrTitleStatus? status)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(detail, DetailCacheOptions).Length
            + (status is null ? 0 : JsonSerializer.SerializeToUtf8Bytes(status, DetailCacheOptions).Length) + Encoding.UTF8.GetByteCount(key);
        if (bytes > MaximumDetailEntryBytes)
        {
            throw new ResponseTooLargeException();
        }

        lock (_metadataCacheLock)
        {
            if (_metadataCache.TryGetValue(key, out var previous) && previous.ExpiresAtUtc.Subtract(SeerrUserCacheTtl) > acquiredAtUtc)
            {
                return;
            }

            var remainingBytes = _detailCacheBytes - _detailBytes.GetValueOrDefault(key);
            while ((_metadataCache.Count >= 512 && !_metadataCache.ContainsKey(key)) || remainingBytes + bytes > MaximumDetailCacheBytes)
            {
                var oldest = _metadataCache.Where(pair => pair.Key != key).MinBy(pair => pair.Value.ExpiresAtUtc).Key;
                remainingBytes -= _detailBytes[oldest];
                _metadataCache.Remove(oldest);
                _detailBytes.Remove(oldest);
            }

            _metadataCache[key] = new CachedMediaDetail(detail, acquiredAtUtc.Add(SeerrUserCacheTtl)) { ValidatedStatus = status };
            _detailBytes[key] = bytes;
            _detailCacheBytes = remainingBytes + bytes;
        }
    }

    private bool ApplyDetail(TmdbDiscoverItem candidate, SeerrMediaDetailResponse detail, DateTime acquiredAtUtc, string? scope = null)
    {
        if (detail.Id <= 0 || detail.Id != candidate.Id)
        {
            return false;
        }

        var previous = candidate.TitleMetadata;
        var genreTime = LatestSeerrFieldAcquisition(previous, scope, nameof(TitleMetadataSnapshot.GenreIds));
        ApplyEnrichedMetadata(candidate, detail, acquiredAtUtc >= genreTime);
        candidate.SeerrTitleMetadata = TitleMetadataSnapshot.FromDetail(detail, candidate.MediaType, acquiredAtUtc) with { ObservationScope = scope };
        candidate.TitleMetadata = TitleMetadataMerger.WithSeerrObservation(candidate.SeerrTitleMetadata, previous, DateTime.UtcNow);
        ProjectWinningSeerrGenres(candidate, scope);
        RegisterDetailGenres(detail);
        ApplyDetailCollection(candidate, detail);
        ApplyReleaseMetadata(candidate, detail);

        if (candidate.SeerrTitleMetadata.Keywords is { } keywords && acquiredAtUtc >= LatestSeerrFieldAcquisition(previous, scope, nameof(TitleMetadataSnapshot.Keywords)))
        {
            candidate.KnownKeywords = keywords.ToList();
        }

        if (!ProjectWinningSeerrKeywords(candidate, scope))
        {
            candidate.KnownKeywords = candidate.TitleMetadata?.Keywords?.ToList();
        }

        if (detail.ProductionCompanies is not null)
        {
            candidate.KnownStudios = detail.ProductionCompanies.OfType<SeerrMediaDetailResponse.GenreRef>().Select(studio => studio.Name).OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
        }

        var certificationCountry = CurrentCertificationCountry();
        candidate.CertificationScore = CertificationResolver.Resolve(detail, _localization, candidate.Adult, certificationCountry == "*" ? null : certificationCountry);
        candidate.CertificationPolicyCountry = candidate.CertificationScore.HasValue ? certificationCountry : null;
        ApplyDetailCredits(candidate, detail, acquiredAtUtc);
        return true;
    }

    private static void RegisterDetailGenres(SeerrMediaDetailResponse detail)
    {
        foreach (var genre in detail.Genres?.OfType<SeerrMediaDetailResponse.GenreRef>() ?? [])
        {
            GenreNormalizer.RegisterProviderGenre(genre.Id, genre.Name);
        }
    }

    private static void ApplyDetailCollection(TmdbDiscoverItem candidate, SeerrMediaDetailResponse detail)
    {
        if (!detail.HasCollectionMetadata)
        {
            return;
        }

        candidate.HasCollectionMetadata = true;
        candidate.CollectionId = detail.Collection?.Id > 0 ? detail.Collection.Id : 0;
        candidate.CollectionName = detail.Collection?.Name;
    }

    private static void ApplyDetailCredits(TmdbDiscoverItem candidate, SeerrMediaDetailResponse detail, DateTime acquiredAtUtc)
    {
        if (detail.Credits is not null)
        {
            SetCandidateCredits(candidate, CreditMetadataCapture.External(detail.Credits, acquiredAtUtc, candidate.Id, candidate.MediaType).WithFallback(candidate.Credits));
        }
    }

    private static void ApplyReleaseMetadata(TmdbDiscoverItem candidate, SeerrMediaDetailResponse detail)
    {
        var raw = candidate.MediaType == "tv" ? detail.FirstAirDate : detail.ReleaseDate;
        if (raw is null)
        {
            return;
        }

        DateTime? date = null;
        if (DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            date = parsed;
        }
        else if (raw.Length > 0)
        {
            return;
        }

        if (candidate.MediaType == "tv")
        {
            candidate.FirstAirDate = date;
        }
        else
        {
            candidate.ReleaseDate = date;
        }

        candidate.ReleaseDateFromYear = false;
    }

    private static void SetCandidateCredits(TmdbDiscoverItem candidate, CreditMetadataSnapshot? credits)
    {
        candidate.Credits = credits;
        if (credits is null)
        {
            candidate.KnownPeople = null;
            return;
        }

        var names = credits.People().OrderBy(person => person.Kind == PersonKind.Director ? 0 : 1)
            .ThenByDescending(person => person.BillingWeight).Select(person => person.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxCastPerCandidate).ToList();
        candidate.KnownPeople = names.Count > 0 || credits.PeopleComplete ? names : null;
    }

    private bool ApplyCachedDetail(TmdbDiscoverItem candidate, CachedMediaDetail cached, string? scope)
        => ApplyDetail(candidate, cached.Detail, cached.ExpiresAtUtc.Subtract(SeerrUserCacheTtl), scope);

    private static DateTime LatestSeerrFieldAcquisition(TitleMetadataSnapshot? metadata, string? scope, string field)
    {
        if (metadata is null)
        {
            return DateTime.MinValue;
        }

        return TitleMetadataMerger.Observations(metadata)
            .Where(observation => observation.Source == SeerrMetadataSource && observation.ObservationScope == scope
                && (field == nameof(TitleMetadataSnapshot.GenreIds) ? observation.GenreIds.HasValue : observation.Keywords.HasValue))
            .Select(observation => observation.FieldFetchedAtUtc?.GetValueOrDefault(field, observation.FetchedAtUtc) ?? observation.FetchedAtUtc)
            .DefaultIfEmpty(DateTime.MinValue).Max();
    }

    private static bool ProjectWinningSeerrKeywords(TmdbDiscoverItem candidate, string? scope)
    {
        if (candidate.TitleMetadata is not { } metadata)
        {
            return false;
        }

        var observations = TitleMetadataMerger.Observations(metadata)
            .Where(observation => observation.Source == SeerrMetadataSource && observation.ObservationScope == scope
                && observation.TmdbId == candidate.Id && observation.MediaType == candidate.MediaType).ToArray();
        if (observations.Length == 0)
        {
            return false;
        }

        var selected = observations.Where(observation => observation.Keywords.HasValue)
            .MaxBy(observation => observation.FieldFetchedAtUtc?.GetValueOrDefault(nameof(TitleMetadataSnapshot.Keywords), observation.FetchedAtUtc) ?? observation.FetchedAtUtc);
        if (selected is null)
        {
            candidate.KnownKeywords = null;
            return false;
        }

        // Keep independent providers in TitleMetadata. This raw field belongs to
        // Seerr; an explicit clear stays empty and expired evidence becomes unknown.
        candidate.KnownKeywords = selected.Keywords!.Value.ToList();
        return true;
    }

    private static bool ProjectWinningSeerrGenres(TmdbDiscoverItem candidate, string? scope)
    {
        if (candidate.TitleMetadata is not { } metadata)
        {
            return false;
        }

        var selected = TitleMetadataMerger.Observations(metadata)
            .Where(observation => observation.Source == SeerrMetadataSource && observation.ObservationScope == scope
                && observation.TmdbId == candidate.Id && observation.MediaType == candidate.MediaType && observation.GenreIds.HasValue)
            .MaxBy(observation => observation.FieldFetchedAtUtc?.GetValueOrDefault(nameof(TitleMetadataSnapshot.GenreIds), observation.FetchedAtUtc) ?? observation.FetchedAtUtc);
        if (selected is null)
        {
            return false;
        }

        // Project the selected observation, not the discover list that happened to
        // arrive first. A missing field preserves IDs; a winning explicit empty clears.
        candidate.ProjectGenreIds(selected.GenreIds!.Value);
        return true;
    }

    // Omitted fields retain known values. Explicit genre lists replace prior provider
    // IDs, including an authoritative empty list; independent source labels remain separate.
    private static void ApplyEnrichedMetadata(TmdbDiscoverItem candidate, SeerrMediaDetailResponse detail, bool currentGenres)
    {
        if (currentGenres && TitleMetadataSnapshot.CaptureGenreIds(detail.Genres) is { } genres)
        {
            candidate.ProjectGenreIds(genres);
        }

        // Latch-only: a missing flag must never clear what is already known.
        if (detail.Adult == true)
        {
            candidate.Adult = true;
        }

        if (string.IsNullOrEmpty(candidate.PosterPath) && !string.IsNullOrEmpty(detail.PosterPath))
        {
            candidate.PosterPath = detail.PosterPath;
        }

        // Seerr wins over the source's overview whenever it has one: an external source like Trakt
        // supplies English text, while Seerr returns the synopsis in its configured locale. Only an
        // empty Seerr overview falls back to the source value so a card is never blanked.
        if (!string.IsNullOrWhiteSpace(detail.Overview))
        {
            candidate.Overview = detail.Overview;
        }

        if (!candidate.HasRatingMetadata && detail.HasRatingMetadata)
        {
            candidate.VoteAverageValue = detail.VoteAverageValue;
        }

        if (!candidate.HasPopularityMetadata && detail.HasPopularityMetadata)
        {
            candidate.PopularityValue = detail.PopularityValue;
        }

        if (detail.MediaInfo is not null)
        {
            candidate.MediaInfo = detail.MediaInfo;
        }
    }

    /// <summary>
    ///     Determines the primary recommendation reason for an external (TMDb) candidate from the signals that are
    ///     genuinely available for it. Verified collection/franchise/studio reasons are added at projection time.
    ///     Priority: person > genre > trending (new + highly rated) > popular with viewers > highly rated.
    /// </summary>
    private static (string ReasonKey, string? RelatedInfo) DetermineReason(
        CandidateFeatures features,
        TmdbDiscoverItem candidate,
        List<string> topGenres,
        HashSet<string> preferredPeople)
    {
        var preferences = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < topGenres.Count; i++)
        {
            preferences[topGenres[i]] = topGenres.Count - i;
        }

        var result = DetermineReasonFromPreferences(features, candidate, preferences, preferredPeople);
        return result.ReasonKey == "reasonGenre" && result.RelatedInfo is { } genre
            ? (result.ReasonKey, GenreNormalizer.DisplayName(genre, topGenres))
            : result;
    }

    /// <summary>Explains only observed personal metadata, never positive values produced by mean imputation.</summary>
    /// <param name="features">The final candidate features.</param>
    /// <param name="candidate">The actual provider metadata.</param>
    /// <param name="userContext">Prepared preferences for the current user.</param>
    /// <returns>A truthful metadata reason, or null if no observed match exists.</returns>
    internal static (string ReasonKey, string? RelatedInfo)? DetermineMetadataReason(
        CandidateFeatures features,
        TmdbDiscoverItem candidate,
        ExternalCandidateFeatureBuilder.UserContext userContext)
        => DetermineMetadataReasonCore(features, candidate, userContext, null);

    private static (string ReasonKey, string? RelatedInfo)? DetermineMetadataReasonCore(
        CandidateFeatures features,
        TmdbDiscoverItem candidate,
        ExternalCandidateFeatureBuilder.UserContext userContext,
        ExternalCandidateFeatureBuilder.Context? featureContext)
    {
        if (features.IsExternalFeatureKnown(FeatureIndex.CollectionProgressionBoost) && features.CollectionProgressionBoost > 0 && candidate.CollectionId > 0)
        {
            return ("reasonCollectionContinuation", null);
        }

        if (features.IsExternalFeatureKnown(FeatureIndex.FranchiseAffinity) && features.FranchiseAffinity > 0.5)
        {
            return string.IsNullOrWhiteSpace(candidate.CollectionName)
                ? ("reasonFranchise", null)
                : ("reasonFranchiseNamed", candidate.CollectionName);
        }

        if (features.IsExternalFeatureKnown(FeatureIndex.StudioMatch) && features.StudioMatch)
        {
            var metadata = featureContext is null ? candidate.TitleMetadata : ExternalCandidateFeatureBuilder.CurrentMetadata(candidate, featureContext);
            var boundary = featureContext is null ? (DateTime?)null : ExternalCandidateFeatureBuilder.MetadataBoundary(featureContext);
            var studio = ProducerEvidence.MatchedName(metadata, userContext.Studios, boundary, featureContext?.ReferenceTimeUtc);
            if (!string.IsNullOrWhiteSpace(studio))
            {
                return ("reasonStudioNamed", studio);
            }
        }

        return null;
    }

    private static (string ReasonKey, string? RelatedInfo) DetermineReasonFromPreferences(
        CandidateFeatures features,
        TmdbDiscoverItem candidate,
        Dictionary<string, double> genrePreferences,
        HashSet<string> preferredPeople)
        => DetermineReasonFromResolvedGenres(features, candidate, genrePreferences, preferredPeople, ExternalCandidateFeatureBuilder.ResolveGenres(candidate));

    private static (string ReasonKey, string? RelatedInfo) DetermineReasonFromResolvedGenres(
        CandidateFeatures features,
        TmdbDiscoverItem candidate,
        Dictionary<string, double> genrePreferences,
        HashSet<string> preferredPeople,
        IReadOnlyList<string> genres)
    {
        if (features.PeopleSimilarity > ReasonPeopleThreshold && candidate.KnownPeople is { Count: > 0 })
        {
            var matchedPerson = candidate.KnownPeople.FirstOrDefault(preferredPeople.Contains);
            if (matchedPerson != null)
            {
                return ("reasonPersonNamed", matchedPerson);
            }
        }

        var matchedGenre = GenreNormalizer.BestMatch(genres, genrePreferences);
        if (features.GenreSimilarity > ReasonGenreThreshold && matchedGenre is not null)
        {
            return ("reasonGenre", matchedGenre);
        }

        var hasRating = features.HasRatingMetadata ?? candidate.HasRatingMetadata;
        var hasPopularity = features.HasPopularityMetadata ?? candidate.HasPopularityMetadata;
        if (hasRating && features.RecencyScore > ReasonRecencyThreshold && features.CombinedCriticScore > ReasonCriticThreshold)
        {
            return ("reasonTrending", null);
        }

        // Popularity and critic rating are distinct signals. Popularity is checked first by design: when a title
        // is both widely watched and well reviewed, "popular with other viewers" is the more relatable headline
        // and critical acclaim is the secondary note, so popularity dominates the single-line reason.
        if (hasPopularity && features.PopularityScore > ReasonPopularityThreshold)
        {
            return ("reasonPopularAmongViewers", null);
        }

        if (hasRating && features.CombinedCriticScore > ReasonCriticThreshold)
        {
            return ("reasonHighlyRated", null);
        }

        // No signal cleared its threshold: stay honest with a generic reason instead of claiming the candidate
        // is "popular and highly rated" when it is neither.
        return ("reasonDefault", null);
    }

    /// <summary>
    ///     Validates the Seerr base URL and API key and returns a pre-computed base Uri and the sanitised key.
    /// </summary>
    /// <returns>A tuple of (normalised base URI, apiKey).</returns>
    /// <exception cref="UriFormatException">Thrown when the URL is not a valid http/https URI.</exception>
    /// <exception cref="ArgumentException">Thrown when the API key is empty or contains CR/LF.</exception>
    private static (Uri BaseUri, string ApiKey) ValidateSeerrConfig(string baseUrl, string apiKey)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var parsedBaseUrl) ||
            (parsedBaseUrl.Scheme != Uri.UriSchemeHttp && parsedBaseUrl.Scheme != Uri.UriSchemeHttps))
        {
            throw new UriFormatException("Invalid Seerr base URL.");
        }

        // Same central SSRF guard the integration and Arr paths enforce: the discovery path reaches the
        // network with an admin-supplied base URL too, so a cloud-metadata host must be blocked here as well.
        SsrfGuard.ThrowIfCloudMetadataHost(parsedBaseUrl.Host, nameof(baseUrl));

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("API key is required.", nameof(apiKey));
        }

        EnsureApiKeyHeaderSafe(apiKey);

        var baseUri = ProviderUri.AsDirectory(parsedBaseUrl);
        return (baseUri, apiKey);
    }

    /// <summary>
    ///     Returns a non-owning HttpClient from the factory. The client must NOT be disposed - its lifetime is managed by IHttpClientFactory.
    /// </summary>
    private HttpClient GetSeerrClient(bool skipCertificateValidation)
    {
        var client = _httpClientFactory.CreateClient(skipCertificateValidation ? "SeerrDiscoveryInsecure" : "SeerrDiscovery");
        _metadataTransportPolicies.AddOrUpdate(client, new(skipCertificateValidation));
        return client;
    }

    private bool CapturedTransportPolicy(HttpClient? client)
        => client is not null && _metadataTransportPolicies.TryGetValue(client, out var policy) && policy.SkipCertificateValidation;

    /// <summary>
    ///     Builds an HttpRequestMessage with per-request authentication headers.
    /// </summary>
    private static HttpRequestMessage BuildRequest(
        HttpMethod method,
        Uri baseUri,
        string relPath,
        string apiKey,
        HttpContent? content = null)
    {
        var requestUri = new Uri(baseUri, relPath);
        var request = new HttpRequestMessage(method, requestUri);
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (content != null)
        {
            request.Content = content;
        }

        return request;
    }

    /// <summary>
    ///     Throws ArgumentException if contains CR or LF. HttpRequestHeaders.TryAddWithoutValidation tolerates non-ASCII keys but does not strip CRLF sequences, which would allow HTTP header injection.
    /// </summary>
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

    /// <summary>
    ///     Cohesive group of Seerr request fields passed together through the submit pipeline.
    /// </summary>
    /// <param name="TmdbId">The TMDb ID being requested.</param>
    /// <param name="MediaType">The normalized media type ('movie' or 'tv').</param>
    /// <param name="SeerrUserId">Optional Seerr user id to request as.</param>
    /// <param name="ServerId">Optional target server id.</param>
    /// <param name="ProfileId">Optional quality profile id.</param>
    /// <param name="RootFolder">Optional root folder path.</param>
    /// <param name="SourceScope">The Seerr source validated for this request.</param>
    private readonly record struct SeerrRequestParams(
        int TmdbId,
        string MediaType,
        int? SeerrUserId,
        int? ServerId,
        int? ProfileId,
        string? RootFolder,
        string? SourceScope)
    {
        internal Func<SeerrRequestResult?>? CheckAdmission { get; init; }

        internal Action? BeforeSend { get; init; }

        internal Action? SendStarted { get; init; }
    }

    /// <summary>
    ///     Result of generating discovery for a single user: the status plus the fresh result (only set when
    ///     <see cref="UserGenerationStatus.Generated"/>).
    /// </summary>
    private readonly record struct UserGenerationOutcome(UserGenerationStatus Status, DiscoveryResult? Result);

    internal sealed record CapturedSubmission(int TmdbId, string MediaType, int? SeerrUserId, int? ServerId, int? ProfileId, string? RootFolder, string? SourceScope)
    {
        internal RequestCertification? Certification { get; init; }

        internal Func<SeerrRequestResult?>? CheckAdmission { get; init; }

        internal Action? BeforeSend { get; init; }

        internal Action? SendStarted { get; init; }
    }

    internal sealed record RequestCertification(bool Allowed, bool Verified, Guid Owner, int TmdbId, string MediaType, int? Score, string? Country, string? SourceScope);

    private sealed record PosterHydrationContext(HttpClient Client, (Uri BaseUri, string ApiKey) Credentials, string? Language, string Scope, bool SkipCertificateValidation);

    private sealed record ExclusionCommitStamp(string ArrScope, string? SeerrScope, string? Language, bool TraktAvailable, bool SimklAvailable, long? LibraryEpoch, (long Revision, DateTime CapturedAtUtc, DateTime ValidUntilUtc)? Metadata, HashSet<(int TmdbId, string MediaType)> ArrExclusions);

    private sealed record CachedMediaDetail(SeerrMediaDetailResponse Detail, DateTime ExpiresAtUtc)
    {
        internal SeerrTitleStatus? ValidatedStatus { get; init; }
    }

    private sealed record MetadataRequestContext(string? Language, Func<bool> BeginRequest, Action ReleaseUndispatched, Action ClaimReservation, Action ReleaseReservation, Func<bool> BeginJoinedTransport);

    /// <summary>Separates verified detail keys from the completion of the required provider pass.</summary>
    /// <param name="EnrichedKeys">Successfully fetched provider identities.</param>
    /// <param name="Complete">Whether every candidate's detail metadata was available.</param>
    /// <param name="LocallyDeferred">Whether local acquisition admission deferred the required pass.</param>
    private sealed record MetadataEnrichmentResult(HashSet<(int TmdbId, string MediaType)> EnrichedKeys, bool Complete, bool LocallyDeferred);

    private sealed record ScoringReference(DateTime CapturedAtUtc);

    private sealed record MetadataTransportPolicy(bool SkipCertificateValidation);

    private sealed record PersonalRetrievalContext(string? PrimaryLanguage, IReadOnlyDictionary<string, int> Seeds);

    // Separate connection capture: behavioral configuration stays on the original
    // argument and cannot be accidentally replaced by a partial configuration copy.
    private sealed record GenerationConnection(string Url, string ApiKey, bool SkipCertificateValidation)
    {
        internal PluginConfiguration Configuration => new()
        {
            SeerrUrl = Url,
            SeerrApiKey = ApiKey,
            SeerrSkipCertificateValidation = SkipCertificateValidation
        };
    }

    /// <summary>
    ///     Inputs for <see cref="ScoreCandidatesForUserAsync"/>: everything the shared scoring pipeline
    ///     needs for one user. Cancellation stays a separate parameter by convention.
    /// </summary>
    private sealed class CandidateScoringContext
    {
        public DateTime ReferenceTimeUtc { get; init; } = DateTime.UtcNow;

        public bool CaptureLiveMetadataAcquisitions { get; init; }

        public required UserWatchProfile Profile { get; init; }

        public required List<TmdbDiscoverItem> Candidates { get; init; }

        public required List<string> TopGenres { get; init; }

        public required Dictionary<string, double> GenrePreferences { get; init; }

        /// <summary>Gets the provider-alias version used to prepare retrieval preferences.</summary>
        public required int GenreCatalogVersion { get; init; }

        public required HashSet<string> PreferredPeople { get; init; }

        public required double AvgYear { get; init; }

        public required PreferenceBuilder.GenreExposureAnalysis GenreExposure { get; init; }

        /// <summary>Gets the same series totals used to rebuild genre preferences after provider alias updates.</summary>
        public IReadOnlyDictionary<Guid, int>? SeriesEpisodeCounts { get; init; }

        /// <summary>Gets one membership snapshot shared by the complete generation; null keeps live single-user reads on demand.</summary>
        public Lazy<CollectionMembershipResolver.Snapshot?>? CollectionMemberships { get; init; }

        /// <summary>Gets optional Seerr transport; absent transport does not prevent pure external scoring.</summary>
        public HttpClient? Client { get; init; }

        /// <summary>Gets the captured optional enrichment endpoint.</summary>
        public Uri? BaseUri { get; init; }

        /// <summary>Gets the captured optional enrichment credential, never exposed by diagnostics.</summary>
        public string? ApiKey { get; init; }

        /// <summary>
        ///     Gets a value indicating whether to order and truncate by the candidate's
        ///     <see cref="TmdbDiscoverItem.SourceRank"/> (the external source's own ranking) instead of by local
        ///     score. The score is still computed and attached for display; it just does not drive the ordering.
        ///     Default false (local score ordering).
        /// </summary>
        public bool RankBasedOrdering { get; init; }

        /// <summary>Gets the user's SIMKL history as read once for this pass.</summary>
        public SimklWatchedSet SimklWatched { get; init; } = SimklWatchedSet.Empty;
    }

    private sealed class NoSimklHistory : ISimklWatchedTitles
    {
        public SimklWatchedSet Get(Guid userId) => SimklWatchedSet.Empty;
    }

    internal sealed record MetadataCacheStatistics(int CachedDetails, long CachedBytes, int ActiveFlights, long FailedFetches, int CacheByteCapacity, int EntryByteCapacity);

    private sealed record MetadataDetailRequest(HttpClient Client, Uri BaseUri, string ApiKey, string MediaPath, string CacheKey, int ExpectedId, bool ForceRefresh, MetadataRequestContext? Context);

    private sealed class MetadataDetailFlight(MetadataDetailRequest request, string key)
    {
        internal MetadataDetailRequest Request { get; } = request;

        internal string Key { get; } = key;

        internal TaskCompletionSource<MetadataDetailResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<MetadataDetailResponse> Fetch => Completion.Task;

        internal List<CancellationToken> ScoringWaiters { get; } = [];

        internal List<MetadataRequestContext> Warmups { get; } = [];

        internal bool TransportAttempted { get; set; }

        internal bool LocallyDeferred { get; set; }
    }

    private sealed record MetadataDetailResponse(SeerrMediaDetailResponse? Detail, DateTime AcquiredAtUtc)
    {
        public bool FromTransport { get; init; }
    }
}
