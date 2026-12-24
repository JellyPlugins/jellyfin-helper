using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Net.Http;
using System.Xml.Linq;
using Jellyfin.Database.Implementations;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Activity;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.Backup;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.FolderBrowser;
using Jellyfin.Plugin.JellyfinHelper.Services.Link;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Security;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Statistics;
using Jellyfin.Plugin.JellyfinHelper.Services.Timeline;
using Jellyfin.Plugin.JellyfinHelper.Services.WebInjection;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper;

/// <summary>
/// Registers services for dependency injection.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    private const string PluginApplicationName = "Jellyfin.Plugin.JellyfinHelper";
    private const string PluginsDirectoryName = "plugins";

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        _ = applicationHost; // Required by interface but unused

        // Normal responses have the small metadata buffer budget. Bulk ARR catalogs
        // bypass buffering with ResponseHeadersRead and enforce their own streamed cap.
        const long maxResponseBytes = HttpResponseReader.MetadataMaxBytes;

        serviceCollection.AddSingleton<ResourceBudget>();
        serviceCollection.AddSingleton<ProviderRequestCoordinator>();
        serviceCollection.AddSingleton<MetadataCoverage>();

        static HttpMessageHandler NoRedirectHandler() =>
            new SocketsHttpHandler { AllowAutoRedirect = false };

        // Same hardening as the strict client, except TLS certificate validation: opt-in per Arr
        // instance (or single Seerr connection) for reverse proxies with a private CA, self-signed, or
        // IP certificate. Only the insecure named clients use this handler; every default path keeps
        // full validation.
#pragma warning disable S4830 // Justification: intentional admin opt-in bypass, never the default; strict client unchanged.
        static HttpMessageHandler NoRedirectInsecureHandler() =>
            new HttpClientHandler
            {
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
            };
#pragma warning restore S4830

        void AddHardenedClient(string name, TimeSpan timeout) =>
            serviceCollection.AddHttpClient(name, client =>
            {
                client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = maxResponseBytes;
            }).ConfigurePrimaryHttpMessageHandler(NoRedirectHandler)
                .AddHttpMessageHandler(sp => new ProviderResilienceHandler(sp.GetRequiredService<ProviderRequestCoordinator>(), name.StartsWith("Arr", StringComparison.Ordinal) ? "arr" : "seerr", () => timeout));

        AddHardenedClient("ArrIntegration", TimeSpan.FromSeconds(ArrIntegrationService.CatalogTimeoutSeconds));
        serviceCollection.AddHttpClient("ArrIntegrationInsecure", client =>
        {
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = maxResponseBytes;
        }).ConfigurePrimaryHttpMessageHandler(NoRedirectInsecureHandler)
            .AddHttpMessageHandler(sp => new ProviderResilienceHandler(sp.GetRequiredService<ProviderRequestCoordinator>(), "arr", () => TimeSpan.FromSeconds(ArrIntegrationService.CatalogTimeoutSeconds)));
        AddHardenedClient("SeerrIntegration", TimeSpan.FromSeconds(30));
        AddHardenedClient("SeerrDiscovery", TimeSpan.FromSeconds(30));
        serviceCollection.AddHttpClient("SeerrIntegrationInsecure", client =>
        {
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = maxResponseBytes;
        }).ConfigurePrimaryHttpMessageHandler(NoRedirectInsecureHandler)
            .AddHttpMessageHandler(sp => new ProviderResilienceHandler(sp.GetRequiredService<ProviderRequestCoordinator>(), "seerr", () => TimeSpan.FromSeconds(30)));
        serviceCollection.AddHttpClient("SeerrDiscoveryInsecure", client =>
        {
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = maxResponseBytes;
        }).ConfigurePrimaryHttpMessageHandler(NoRedirectInsecureHandler)
            .AddHttpMessageHandler(sp => new ProviderResilienceHandler(sp.GetRequiredService<ProviderRequestCoordinator>(), "seerr", () => TimeSpan.FromSeconds(30)));

        // Trakt timeout is admin-configurable (already clamped by the config setter). The delegate runs on
        // every request, so a saved change applies without a restart; falls back to
        // the default when the plugin instance is not yet available during early DI construction.
        serviceCollection.AddHttpClient("Trakt", client =>
        {
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = maxResponseBytes;
            // Trakt sits behind Cloudflare, which 403s requests that carry no User-Agent. HttpClient sends none
            // by default, so every Trakt call failed with 403 regardless of a valid token/client id. Send an
            // explicit identifying UA so Cloudflare lets the request through.
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                $"JellyfinHelper/{Plugin.Instance?.Version?.ToString() ?? "3.0"} (+https://github.com/JellyPlugins/jellyfin-helper)");
        }).ConfigurePrimaryHttpMessageHandler(NoRedirectHandler)
            .AddHttpMessageHandler(sp => new ProviderResilienceHandler(sp.GetRequiredService<ProviderRequestCoordinator>(), "trakt", () => TimeSpan.FromSeconds(Plugin.Instance?.Configuration?.TraktTimeoutSeconds ?? 30)));

        // Order matters: the rate-limit handler sits inside the resilience handler, so the coordinator sees the
        // corrected wait. Imports get their own client because a large library takes minutes to build.
        void AddSimklClient(string name, TimeSpan timeout, long responseBytes) =>
            serviceCollection.AddHttpClient(name, client =>
            {
                client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = responseBytes;
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"{Services.Simkl.SimklApi.AppName}/{Services.Simkl.SimklApi.AppVersion}");
            }).ConfigurePrimaryHttpMessageHandler(NoRedirectHandler)
                .AddHttpMessageHandler(sp => new ProviderResilienceHandler(sp.GetRequiredService<ProviderRequestCoordinator>(), "simkl", () => timeout))
                .AddHttpMessageHandler(() => new Services.Simkl.SimklRateLimitHandler());

        AddSimklClient(Services.Simkl.SimklApiClient.ClientName, TimeSpan.FromSeconds(30), maxResponseBytes);
        AddSimklClient(Services.Simkl.SimklApiClient.ImportClientName, TimeSpan.FromSeconds(300), HttpResponseReader.CatalogMaxBytes);

        // The provider stays private to this plugin so keyrings can neither affect nor be affected by
        // Jellyfin's or other plugins' providers. Ring files are unencrypted at rest on Linux, locked
        // down to the service account (0700) - same trust boundary as Jellyfin's own config and database.
        serviceCollection.AddSingleton<ISecretProtector>(CreateSecretProtector);

        serviceCollection.AddSingleton<Services.Trakt.External.IOfficialTraktPluginReader>(CreateOfficialTraktPluginReader);
        serviceCollection.AddSingleton<Services.Simkl.External.IOfficialSimklPluginReader>(CreateOfficialSimklPluginReader);

        serviceCollection.AddSingleton<Services.Simkl.ISimklApiClient, Services.Simkl.SimklApiClient>();
        serviceCollection.AddSingleton(CreateSimklHistoryStore);
        serviceCollection.AddSingleton<Services.Simkl.ISimklHistoryStore>(sp => sp.GetRequiredService<Services.Simkl.SimklHistoryStore>());
        serviceCollection.AddSingleton<Services.Simkl.ISimklWatchedTitles>(sp => sp.GetRequiredService<Services.Simkl.SimklHistoryStore>());
        serviceCollection.AddSingleton<Services.Simkl.ISimklHistorySyncService>(sp => new Services.Simkl.SimklHistorySyncService(
            sp.GetRequiredService<Services.Simkl.External.IOfficialSimklPluginReader>(),
            sp.GetRequiredService<Services.Simkl.ISimklApiClient>(),
            sp.GetRequiredService<Services.Simkl.ISimklHistoryStore>(),
            () => Plugin.Instance?.Configuration?.SimklSourcingEnabled ?? false,
            TimeProvider.System,
            sp.GetRequiredService<IPluginLogService>(),
            sp.GetRequiredService<ILogger<Services.Simkl.SimklHistorySyncService>>()));
        serviceCollection.AddSingleton<Services.Simkl.ISimklDiscoveryService>(sp => new Services.Simkl.SimklDiscoveryService(
            sp.GetRequiredService<Services.Simkl.External.IOfficialSimklPluginReader>(),
            sp.GetRequiredService<Services.Simkl.ISimklApiClient>(),
            sp.GetRequiredService<Services.Simkl.ISimklHistoryStore>(),
            sp.GetRequiredService<ISeerrDiscoveryService>(),
            TimeProvider.System,
            sp.GetRequiredService<IPluginLogService>(),
            sp.GetRequiredService<ILogger<Services.Simkl.SimklDiscoveryService>>())
        {
            MetadataCache = sp.GetRequiredService<TitleMetadataCache>()
        });

        serviceCollection.AddSingleton<Services.Trakt.TraktCacheService>();
        serviceCollection.AddSingleton<Services.Trakt.ITraktPersonalSourceService>(sp =>
            new Services.Trakt.TraktPersonalSourceService(
                sp.GetRequiredService<Services.Trakt.External.IOfficialTraktPluginReader>()));
        serviceCollection.AddSingleton<Services.Trakt.ITraktDiscoveryService>(sp => new Services.Trakt.TraktDiscoveryService(
            sp.GetRequiredService<System.Net.Http.IHttpClientFactory>(),
            sp.GetRequiredService<Services.Trakt.ITraktPersonalSourceService>(),
            sp.GetRequiredService<ISeerrDiscoveryService>(),
            sp.GetRequiredService<Services.Trakt.TraktCacheService>(),
            sp.GetRequiredService<IPluginLogService>(),
            sp.GetRequiredService<IUserManager>(),
            sp.GetRequiredService<ILogger<Services.Trakt.TraktDiscoveryService>>())
        {
            MetadataCache = sp.GetRequiredService<TitleMetadataCache>()
        });
        serviceCollection.AddSingleton<ICleanupConfigHelper, CleanupConfigHelper>();
        serviceCollection.AddSingleton<ICleanupTrackingService, CleanupTrackingService>();
        serviceCollection.AddSingleton<ITrashService, TrashService>();
        serviceCollection.AddSingleton<IPluginConfigurationService, PluginConfigurationService>();
        serviceCollection.AddSingleton<IPluginLogService, PluginLogService>();
        serviceCollection.AddSingleton<MediaStatisticsUserDataSource>();
        serviceCollection.AddSingleton<IMediaStatisticsService, MediaStatisticsService>();
        serviceCollection.AddSingleton<IArrOrphanProtectionService, ArrOrphanProtectionService>();
        serviceCollection.AddSingleton<IStatisticsCacheService, StatisticsCacheService>();
        serviceCollection.AddSingleton<IGrowthTimelineService, GrowthTimelineService>();
        serviceCollection.AddSingleton<ILibraryInsightsService, LibraryInsightsService>();
        serviceCollection.AddSingleton<IBackupService, BackupService>();
        serviceCollection.AddSingleton<IFileSystem, FileSystem>();
        serviceCollection.AddSingleton<ISymlinkHelper, SymlinkHelper>();
        serviceCollection.AddSingleton<ILinkHandler, StrmLinkHandler>();
        serviceCollection.AddSingleton<ILinkHandler, SymlinkHandler>();
        serviceCollection.AddSingleton<ILinkRepairService, LinkRepairService>();
        serviceCollection.AddSingleton<IArrIntegrationService, ArrIntegrationService>();
        serviceCollection.AddSingleton<ISeerrIntegrationService, SeerrIntegrationService>();
        serviceCollection.AddSingleton<IFolderBrowserService, FolderBrowserService>();
        serviceCollection.AddSingleton<IWatchHistoryService>(sp => new WatchHistoryService(
            sp.GetRequiredService<ILibraryManager>(),
            sp.GetRequiredService<IPluginConfigurationService>(),
            sp.GetRequiredService<IUserManager>(),
            sp.GetRequiredService<IUserDataManager>(),
            sp.GetRequiredService<IPluginLogService>(),
            sp.GetRequiredService<ILogger<WatchHistoryService>>(),
            (sp.GetService<ILinkedChildrenService>(),
                sp.GetService<MediaBrowser.Controller.Session.ISessionManager>(),
                Path.Join(Plugin.Instance?.DataFolderPath ?? Path.Join(sp.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().DataPath, PluginsDirectoryName, PluginApplicationName), "confirmed-completions-v2.json")))
        {
            TitleMetadataCache = sp.GetRequiredService<TitleMetadataCache>(),
            VirtualItems = sp.GetRequiredService<VirtualItemDetector>(),
            UseUserAccessQueries = true
        });
        serviceCollection.AddSingleton(sp => new TitleMetadataCache(
            sp.GetService<MediaBrowser.Controller.Configuration.IServerConfigurationManager>(),
            sp.GetRequiredService<IFileSystem>(),
            string.IsNullOrEmpty(Plugin.Instance?.DataFolderPath) ? null : Path.Join(Plugin.Instance.DataFolderPath, "title-metadata-v1.json"))
        {
            TraktMetadataAvailable = config => sp.GetRequiredService<Services.Trakt.ITraktPersonalSourceService>().IsAvailable(config),
            SimklMetadataAvailable = config => config.SimklSourcingEnabled && sp.GetRequiredService<Services.Simkl.External.IOfficialSimklPluginReader>().IsPresent()
        });
        serviceCollection.AddSingleton(sp =>
        {
            var dataPath = Plugin.Instance?.DataFolderPath;
            string? weightsPath = null;
            if (!string.IsNullOrEmpty(dataPath))
            {
                weightsPath = Path.Join(dataPath, "ml_weights.json");
            }

            var logger = sp.GetRequiredService<ILogger<LearnedScoringStrategy>>();
            return new LearnedScoringStrategy(weightsPath, logger);
        });
        serviceCollection.AddSingleton(sp =>
        {
            var dataPath = Plugin.Instance?.DataFolderPath;
            string? neuralWeightsPath = null;
            if (!string.IsNullOrEmpty(dataPath))
            {
                neuralWeightsPath = Path.Join(dataPath, "neural_weights.json");
            }

            var logger = sp.GetRequiredService<ILogger<NeuralScoringStrategy>>();
            return new NeuralScoringStrategy(neuralWeightsPath, logger);
        });
        serviceCollection.AddSingleton(_ =>
        {
            // The heuristic sub-strategy inside EnsembleScoringStrategy MUST have its genre penalty disabled (floor = 1.0).
            return new HeuristicScoringStrategy(genrePenaltyFloor: 1.0);
        });
        serviceCollection.AddSingleton(sp =>
        {
            var dataPath = Plugin.Instance?.DataFolderPath;
            string? statePath = null;
            if (!string.IsNullOrEmpty(dataPath))
            {
                statePath = Path.Join(dataPath, "ensemble_state.json");
            }

            var config = Plugin.Instance?.Configuration;
            var alphaMin = config?.EnsembleAlphaMin ?? EnsembleScoringStrategy.DefaultAlphaMin;
            var alphaMax = config?.EnsembleAlphaMax ?? EnsembleScoringStrategy.DefaultAlphaMax;
            var genrePenaltyFloor = config?.EnsembleGenrePenaltyFloor ?? EnsembleScoringStrategy.DefaultGenrePenaltyFloor;

            var learned = sp.GetRequiredService<LearnedScoringStrategy>();
            var heuristic = sp.GetRequiredService<HeuristicScoringStrategy>();
            var neural = sp.GetRequiredService<NeuralScoringStrategy>();
            var logger = sp.GetRequiredService<ILogger<EnsembleScoringStrategy>>();

            return new EnsembleScoringStrategy(learned, heuristic, neural, statePath, new(alphaMin, alphaMax, genrePenaltyFloor), logger);
        });
        // Always use Ensemble strategy - no user-selectable strategy choice.
        // Ensemble combines all methods (Heuristic + Learned + Neural) for best results.
        serviceCollection.AddSingleton<IScoringStrategy>(sp => sp.GetRequiredService<EnsembleScoringStrategy>());
        serviceCollection.AddSingleton<IStrategySelector>(sp =>
        {
            var ensemble = sp.GetRequiredService<EnsembleScoringStrategy>();
            return new StrategySelector(ensemble, sp.GetRequiredService<IPerUserEnsembleRegistry>());
        });
        serviceCollection.AddSingleton<IPerUserEnsembleRegistry>(sp =>
        {
            var dataPath = Plugin.Instance?.DataFolderPath;
            var blendBounds = EnsembleBlendBounds.FromConfiguration(Plugin.Instance?.Configuration);

            var globalEnsemble = sp.GetRequiredService<EnsembleScoringStrategy>();
            var sharedNeural = sp.GetRequiredService<NeuralScoringStrategy>();
            var pluginLog = sp.GetRequiredService<IPluginLogService>();
            var fileSystem = sp.GetRequiredService<IFileSystem>();
            var logger = sp.GetRequiredService<ILogger<PerUserEnsembleRegistry>>();

            return new PerUserEnsembleRegistry(
                globalEnsemble,
                sharedNeural,
                string.IsNullOrEmpty(dataPath) ? null : dataPath,
                blendBounds,
                pluginLog,
                logger,
                fileSystem)
            {
                Resources = sp.GetRequiredService<ResourceBudget>()
            };
        });
        serviceCollection.AddSingleton<RecommendationChoiceHistory>(CreateRecommendationChoiceHistory);
        serviceCollection.AddSingleton(sp => new TrainingObservationIdentityStore(
            Path.Join(Plugin.Instance?.DataFolderPath ?? Path.Join(sp.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().DataPath, PluginsDirectoryName, PluginApplicationName), "training-observation-identities.json"),
            sp.GetRequiredService<IFileSystem>()));
        serviceCollection.AddSingleton<IRecommendationEngine>(sp => new RecommendationEngine(
            (sp.GetRequiredService<IWatchHistoryService>(), sp.GetRequiredService<ILibraryManager>(), sp.GetService<ILinkedChildrenService>(), sp.GetRequiredService<TitleMetadataCache>()),
            (sp.GetRequiredService<IScoringStrategy>(), sp.GetRequiredService<IStrategySelector>(), sp.GetRequiredService<IPerUserEnsembleRegistry>()),
            (sp.GetRequiredService<IPluginConfigurationService>(), sp.GetRequiredService<IDiscoveryFeedbackStore>()),
            sp.GetRequiredService<IPluginLogService>(),
            sp.GetRequiredService<ILogger<RecommendationEngine>>())
        {
            ChoiceHistory = sp.GetRequiredService<RecommendationChoiceHistory>(),
            ObservationIdentities = sp.GetRequiredService<TrainingObservationIdentityStore>(),
            PublicationHistory = sp.GetRequiredService<PlaylistExposureHistory>(),
            VirtualItems = sp.GetRequiredService<VirtualItemDetector>(),
            Resources = sp.GetRequiredService<ResourceBudget>(),
            Coverage = sp.GetRequiredService<MetadataCoverage>()
        });
        serviceCollection.AddSingleton<IRecommendationCacheService, RecommendationCacheService>();
        serviceCollection.AddSingleton<IUserActivityInsightsService, UserActivityInsightsService>();
        serviceCollection.AddSingleton<IUserActivityCacheService, UserActivityCacheService>();
        serviceCollection.AddSingleton(sp => new HostedPlaylistInventory(sp.GetRequiredService<ILibraryManager>(), sp.GetRequiredService<IDbContextFactory<JellyfinDbContext>>()));
        serviceCollection.AddSingleton(sp => new PlaylistExposureHistory(
            Path.Join(Plugin.Instance?.DataFolderPath ?? Path.Join(sp.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().DataPath, PluginsDirectoryName, PluginApplicationName), "playlist-exposures-v1"),
            sp.GetRequiredService<IFileSystem>())
        {
            RecoverPublished = owner => RecommendationPlaylistService.RecoverExposures(owner, sp.GetRequiredService<HostedPlaylistInventory>().LoadOwned(owner))
        });
        serviceCollection.AddSingleton(sp => new PlaylistLibraryServices(sp.GetRequiredService<IPluginConfigurationService>(), sp.GetRequiredService<VirtualItemDetector>())
        {
            LinkedChildren = sp.GetService<ILinkedChildrenService>(),
            ExposureHistory = sp.GetRequiredService<PlaylistExposureHistory>(),
            OwnedPlaylists = sp.GetRequiredService<HostedPlaylistInventory>().LoadOwned,
            RecoveryDirectory = Path.Join(Plugin.Instance?.DataFolderPath ?? Path.Join(sp.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().DataPath, PluginsDirectoryName, PluginApplicationName), "jellyfin-helper-playlist-recovery")
        });
        serviceCollection.AddSingleton<IRecommendationPlaylistService, RecommendationPlaylistService>();
        serviceCollection.AddSingleton<DiscoveryCacheService>();
        serviceCollection.AddSingleton<IDiscoveryFeedbackStore>(sp => new DiscoveryFeedbackStore(sp.GetRequiredService<IPluginLogService>(), sp.GetRequiredService<ILogger<DiscoveryFeedbackStore>>())
        {
            CompletionHistory = sp.GetRequiredService<IWatchHistoryService>()
        });
        serviceCollection.AddSingleton<VirtualItemDetector>();
        serviceCollection.AddSingleton(sp => new SupplementaryTitleMetadataService(
            sp.GetRequiredService<IArrIntegrationService>(),
            sp.GetRequiredService<TitleMetadataCache>(),
            sp.GetRequiredService<Services.Security.ISecretProtector>(),
            sp.GetRequiredService<IPluginLogService>(),
            sp.GetRequiredService<ILogger<SupplementaryTitleMetadataService>>())
        {
            MetadataLanguage = () => sp.GetService<MediaBrowser.Controller.Configuration.IServerConfigurationManager>()?.Configuration?.PreferredMetadataLanguage
        });
        serviceCollection.AddSingleton<ISeerrDiscoveryService>(sp => new SeerrDiscoveryService(
            new(sp.GetRequiredService<System.Net.Http.IHttpClientFactory>(), sp.GetRequiredService<IWatchHistoryService>(), sp.GetRequiredService<IArrIntegrationService>(), sp.GetRequiredService<ILibraryManager>()),
            new(sp.GetRequiredService<IPerUserEnsembleRegistry>(), sp.GetRequiredService<DiscoveryCacheService>(), sp.GetRequiredService<IDiscoveryFeedbackStore>()),
            new(sp.GetRequiredService<IPluginLogService>(), sp.GetRequiredService<Services.Security.ISecretProtector>(), sp.GetRequiredService<VirtualItemDetector>(), sp.GetRequiredService<ILogger<SeerrDiscoveryService>>()),
            new(Localization: sp.GetService<MediaBrowser.Model.Globalization.ILocalizationManager>(), ServerConfiguration: sp.GetService<MediaBrowser.Controller.Configuration.IServerConfigurationManager>(), LinkedChildren: sp.GetService<ILinkedChildrenService>(), TitleMetadataCache: sp.GetRequiredService<TitleMetadataCache>()))
        {
            SupplementalMetadata = sp.GetRequiredService<SupplementaryTitleMetadataService>(),
            Resources = sp.GetRequiredService<ResourceBudget>(),
            Coverage = sp.GetRequiredService<MetadataCoverage>(),
            SimklWatched = sp.GetRequiredService<Services.Simkl.ISimklWatchedTitles>()
        });

        serviceCollection.AddSingleton(sp => new ScheduledTasks.HelperCleanupHostServices(
            sp.GetRequiredService<ILibraryManager>(),
            sp.GetRequiredService<MediaBrowser.Model.IO.IFileSystem>(),
            sp.GetRequiredService<IPluginLogService>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<IMediaStatisticsService>(),
            sp.GetRequiredService<IStatisticsCacheService>(),
            sp.GetRequiredService<IGrowthTimelineService>()));
        serviceCollection.AddSingleton(sp => new ScheduledTasks.HelperCleanupExecutionServices(
            sp.GetRequiredService<ICleanupConfigHelper>(),
            sp.GetRequiredService<ICleanupTrackingService>(),
            sp.GetRequiredService<ITrashService>(),
            sp.GetRequiredService<ILinkRepairService>(),
            sp.GetRequiredService<ISeerrIntegrationService>(),
            sp.GetRequiredService<Services.Security.ISecretProtector>()));
        serviceCollection.AddSingleton(sp => new ScheduledTasks.HelperCleanupActivityServices(sp.GetRequiredService<IUserActivityInsightsService>(), sp.GetRequiredService<IUserActivityCacheService>()));
        serviceCollection.AddSingleton(sp => new ScheduledTasks.HelperCleanupRecommendationServices(
            sp.GetRequiredService<IRecommendationEngine>(),
            sp.GetRequiredService<IRecommendationCacheService>(),
            sp.GetRequiredService<IRecommendationPlaylistService>(),
            sp.GetRequiredService<ISeerrDiscoveryService>(),
            sp.GetRequiredService<Services.Trakt.ITraktDiscoveryService>(),
            sp.GetRequiredService<Services.Simkl.ISimklDiscoveryService>()));

        // Action filter for surfacing model-binding failures into the plugin log before [ApiController]'s auto-400 short-circuits the request.
        serviceCollection.AddScoped<ModelBindingLogFilter>();

        // Rewrites the served index.html so the Discovery script loads without touching the web directory.
        serviceCollection.AddSingleton<IStartupFilter, ScriptInjectionStartupFilter>();
    }

    private static ISecretProtector CreateSecretProtector(IServiceProvider serviceProvider)
    {
        // Registration precedes plugin creation in Jellyfin 12; the persisted path
        // must be resolved lazily rather than accidentally selecting ephemeral keys.
        var plugin = Plugin.Instance;
        using var mutation = plugin?.DataLifecycle.Enter();
        var keyRingDirectory = ResolveKeyRingDirectory(plugin?.DataFolderPath);
        var logger = serviceProvider.GetRequiredService<ILogger<SecretProtector>>();
        if (keyRingDirectory is null)
        {
            logger.LogWarning(
                "[DataProtection] No usable keyring directory under the plugin data path - encrypted secrets will not survive restarts until this is fixed.");
        }

        IDataProtectionProvider provider = keyRingDirectory is null
            ? new EphemeralDataProtectionProvider()
            : DataProtectionProvider.Create(
                keyRingDirectory,
                builder =>
                {
                    builder.SetApplicationName(PluginApplicationName);
                    builder.Services.Configure<KeyManagementOptions>(options => options.XmlRepository = new LifecycleKeyRepository(
                        new FileSystemXmlRepository(keyRingDirectory, serviceProvider.GetRequiredService<ILoggerFactory>()), plugin?.DataLifecycle));
                });

        return new SecretProtector(provider, logger);
    }

    /// <summary>Creates bounded observed-choice replay without depending on external providers.</summary>
    /// <param name="serviceProvider">The plugin's service provider.</param>
    /// <returns>The scheduled training replay store.</returns>
    private static RecommendationChoiceHistory CreateRecommendationChoiceHistory(IServiceProvider serviceProvider)
    {
        var dataPath = Plugin.Instance?.DataFolderPath;
        return new RecommendationChoiceHistory(
            serviceProvider.GetRequiredService<IFileSystem>(),
            string.IsNullOrEmpty(dataPath) ? null : Path.Join(dataPath, "recommendation-choice-history-v1.json"))
        {
            CompletionSourceEpoch = () => serviceProvider.GetRequiredService<IWatchHistoryService>().GetCompletionSourceEpoch()
        };
    }

    /// <summary>
    ///     Builds the reader for the OFFICIAL Trakt plugin's persisted config so the Helper can source
    ///     recommendations through its single app on a free Trakt account (one connected app per account).
    ///     Host services are resolved lazily and nullably: a Jellyfin without IPluginManager/IApplicationPaths
    ///     must not break DI, it must simply report the official plugin as absent so the Helper surfaces Trakt
    ///     as unavailable. Extracted from <see cref="RegisterServices"/> to keep that method's complexity
    ///     within budget.
    /// </summary>
    /// <param name="serviceProvider">The service provider to resolve host and plugin services from.</param>
    /// <returns>The configured reader.</returns>
    private static Services.Trakt.External.OfficialTraktPluginReader CreateOfficialTraktPluginReader(IServiceProvider serviceProvider)
    {
        var pluginManager = serviceProvider.GetService<MediaBrowser.Common.Plugins.IPluginManager>();
        var appPaths = serviceProvider.GetService<MediaBrowser.Common.Configuration.IApplicationPaths>();
        var configurationsPath = appPaths?.PluginConfigurationsPath;

        // Only hand the reader a fully-qualified path. A relative/empty value would make File.Exists resolve
        // against the process CWD (not the config dir), so treat it as "no config" and let the reader report
        // the plugin absent rather than probing an unexpected location.
        var configPath = !string.IsNullOrEmpty(configurationsPath) && Path.IsPathFullyQualified(configurationsPath)
            ? Path.Join(configurationsPath, Services.Trakt.External.OfficialTraktPluginGuids.ConfigFileName)
            : null;

        // Presence means installed AND active: GetPlugin returns disabled, malfunctioned, or superseded
        // plugins too, and sourcing through a plugin that is not running would serve a stale token.
        bool IsPresent() =>
            pluginManager?.GetPlugin(Services.Trakt.External.OfficialTraktPluginGuids.PluginId) is { } plugin
            && plugin.Manifest.Status == MediaBrowser.Model.Plugins.PluginStatus.Active;

        return new Services.Trakt.External.OfficialTraktPluginReader(
            IsPresent,
            configPath,
            serviceProvider.GetRequiredService<IPluginLogService>(),
            serviceProvider.GetRequiredService<ILogger<Services.Trakt.External.OfficialTraktPluginReader>>());
    }

    private static Services.Simkl.External.OfficialSimklPluginReader CreateOfficialSimklPluginReader(IServiceProvider serviceProvider)
    {
        var pluginManager = serviceProvider.GetService<MediaBrowser.Common.Plugins.IPluginManager>();
        var appPaths = serviceProvider.GetService<MediaBrowser.Common.Configuration.IApplicationPaths>();
        var configurationsPath = appPaths?.PluginConfigurationsPath;

        // As for Trakt: a relative path would resolve against the process CWD, and only an active plugin counts.
        var configPath = !string.IsNullOrEmpty(configurationsPath) && Path.IsPathFullyQualified(configurationsPath)
            ? Path.Join(configurationsPath, Services.Simkl.External.OfficialSimklPluginReader.ConfigFileName)
            : null;

        bool IsPresent() =>
            pluginManager?.GetPlugin(Services.Simkl.External.OfficialSimklPluginReader.PluginId) is { } plugin
            && plugin.Manifest.Status == MediaBrowser.Model.Plugins.PluginStatus.Active;

        return new Services.Simkl.External.OfficialSimklPluginReader(
            IsPresent,
            configPath,
            serviceProvider.GetRequiredService<IPluginLogService>(),
            serviceProvider.GetRequiredService<ILogger<Services.Simkl.External.OfficialSimklPluginReader>>());
    }

    private static Services.Simkl.SimklHistoryStore CreateSimklHistoryStore(IServiceProvider serviceProvider)
    {
        var dataFolder = Plugin.Instance?.DataFolderPath
            ?? Path.Join(serviceProvider.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().DataPath, PluginsDirectoryName, PluginApplicationName);

        return new Services.Simkl.SimklHistoryStore(
            Path.Join(dataFolder, Services.Simkl.SimklHistoryStore.DirectoryName),
            () => Plugin.Instance?.Configuration?.SimklSourcingEnabled ?? false,
            TimeProvider.System,
            serviceProvider.GetRequiredService<IPluginLogService>(),
            serviceProvider.GetRequiredService<ILogger<Services.Simkl.SimklHistoryStore>>());
    }

    /// <summary>
    ///     Resolves the Data Protection keyring directory under the plugin data path, creating it when needed.
    ///     Path.Join never discards the base path, and a relative base is rejected outright so the ring can
    ///     never land in the process working directory.
    /// </summary>
    /// <param name="dataFolderPath">The plugin data path, or null when the plugin instance is unavailable.</param>
    /// <returns>The ready keyring directory, or null when no usable directory could be resolved.</returns>
    internal static DirectoryInfo? ResolveKeyRingDirectory(string? dataFolderPath)
    {
        const string keyRingSubdirectory = "keys";
        if (string.IsNullOrWhiteSpace(dataFolderPath) || !Path.IsPathFullyQualified(dataFolderPath))
        {
            return null;
        }

        DirectoryInfo directory;
        try
        {
            using var mutation = Plugin.Instance?.EnterDataMutation(Path.Join(dataFolderPath, keyRingSubdirectory, ".key-operation"));
            directory = new DirectoryInfo(Path.Join(dataFolderPath, keyRingSubdirectory));
            directory.Create();
        }
        catch (Exception ex) when (ex is IOException
                                        or UnauthorizedAccessException
                                        or NotSupportedException
                                        or ArgumentException
                                        or System.Security.SecurityException)
        {
            return null;
        }

        // Best effort: lock the ring down to the service account. A failure here must not fail startup
        // AND must not discard the ring: the directory is already created and writable, so returning null
        // would needlessly drop to ephemeral keys and lose every secret on restart over a cosmetic
        // permission-tightening failure. Owner-only mode is defense-in-depth on top of the data path's
        // existing trust boundary (same as Jellyfin's own config/database), so proceeding without it is safe.
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                File.SetUnixFileMode(
                    directory.FullName,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException
                                            or UnauthorizedAccessException
                                            or ArgumentException
                                            or NotSupportedException
                                            or PlatformNotSupportedException)
            {
                // Swallowed by design: keep the usable ring (see comment above). The failure is a
                // permission-tightening miss, not a loss of the directory itself.
            }
        }

        return directory;
    }

    internal sealed class LifecycleKeyRepository(IDeletableXmlRepository inner, PluginDataLifecycle? lifecycle) : IDeletableXmlRepository
    {
        /// <inheritdoc />
        public IReadOnlyCollection<XElement> GetAllElements()
        {
            // FileSystemXmlRepository also creates its directory during a read.
            using var mutation = lifecycle?.Enter();
            return inner.GetAllElements();
        }

        /// <inheritdoc />
        public void StoreElement(XElement element, string friendlyName)
        {
            using var mutation = lifecycle?.Enter();
            inner.StoreElement(element, friendlyName);
        }

        /// <inheritdoc />
        public bool DeleteElements(Action<IReadOnlyCollection<IDeletableElement>> chooseElements)
        {
            using var mutation = lifecycle?.Enter();
            return inner.DeleteElements(chooseElements);
        }
    }
}
