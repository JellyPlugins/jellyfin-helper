using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Activity;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Link;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Security;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Services.Statistics;
using Jellyfin.Plugin.JellyfinHelper.Services.Timeline;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;

/// <summary>
///     A single master scheduled task that orchestrates all cleanup sub-tasks sequentially.
/// </summary>
public class HelperCleanupTask : IScheduledTask
{
    private const string LogSource = "HelperCleanup";
    private const string SeerrCleanupLogSource = "SeerrCleanup";
    private const string SeerrDiscoveryLogSource = "SeerrDiscovery";
    private const string TraktDiscoveryLogSource = "TraktDiscovery";
    private const string SimklDiscoveryLogSource = "SimklDiscovery";

    private readonly IStatisticsCacheService _cacheService;
    private readonly ICleanupConfigHelper _configHelper;
    private readonly IFileSystem _fileSystem;
    private readonly IGrowthTimelineService _growthService;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<HelperCleanupTask> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IPluginLogService _pluginLog;
    private readonly IRecommendationCacheService _recsCacheService;
    private readonly IRecommendationEngine _recsEngine;
    private readonly IMediaStatisticsService _statisticsService;
    private readonly IRecommendationPlaylistService _playlistService;
    private readonly ILinkRepairService _linkRepairService;
    private readonly ISeerrIntegrationService _seerrService;
    private readonly ISecretProtector _secretProtector;
    private readonly ICleanupTrackingService _trackingService;
    private readonly ITrashService _trashService;
    private readonly IUserActivityCacheService _userActivityCacheService;
    private readonly ISeerrDiscoveryService _seerrDiscoveryService;
    private readonly ITraktDiscoveryService _traktDiscoveryService;
    private readonly ISimklDiscoveryService _simklDiscoveryService;
    private readonly IUserActivityInsightsService _userActivityInsightsService;

    /// <summary>
    ///     Initializes a new instance of the <see cref="HelperCleanupTask" /> class.
    /// </summary>
    /// <param name="host">Host library, filesystem, logging and statistics services.</param>
    /// <param name="cleanup">Cleanup execution and secret protection.</param>
    /// <param name="activity">Observed user-activity services.</param>
    /// <param name="recommendations">Recommendation, playlist and Discovery services.</param>
    public HelperCleanupTask(
        HelperCleanupHostServices host,
        HelperCleanupExecutionServices cleanup,
        HelperCleanupActivityServices activity,
        HelperCleanupRecommendationServices recommendations)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(recommendations);
        _libraryManager = host.LibraryManager;
        _fileSystem = host.FileSystem;
        _pluginLog = host.PluginLog;
        _loggerFactory = host.LoggerFactory;
        _logger = host.LoggerFactory.CreateLogger<HelperCleanupTask>();
        _statisticsService = host.StatisticsService;
        _cacheService = host.CacheService;
        _growthService = host.GrowthService;
        _configHelper = cleanup.ConfigHelper;
        _trackingService = cleanup.TrackingService;
        _trashService = cleanup.TrashService;
        _linkRepairService = cleanup.LinkRepairService;
        _seerrService = cleanup.SeerrService;
        _secretProtector = cleanup.SecretProtector;
        _userActivityInsightsService = activity.InsightsService;
        _userActivityCacheService = activity.CacheService;
        _recsEngine = recommendations.Engine;
        _recsCacheService = recommendations.Cache;
        _playlistService = recommendations.Playlists;
        _seerrDiscoveryService = recommendations.Seerr;
        _traktDiscoveryService = recommendations.Trakt;
        _simklDiscoveryService = recommendations.Simkl;
    }

    /// <inheritdoc />
    public string Name => "Helper Cleanup";

    /// <inheritdoc />
    public string Key => LogSource;

    /// <inheritdoc />
    public string Description =>
        "Runs all configured cleanup and repair tasks sequentially (Trickplay, Empty Folders, Orphaned Subtitles, Link Repair, Seerr Cleanup, User Activity, Smart Recommendations, Seerr Discovery, Trakt Discovery, SIMKL Discovery).";

    /// <inheritdoc />
    public string Category => "Jellyfin Helper";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var config = _configHelper.GetConfig();
        var reporting = new HelperTaskProgress(progress, exception => _pluginLog.LogDebug(LogSource, $"Progress observer unavailable: {exception.Message}", _logger));

        // RunOnDeactivate: most sub-tasks are true no-ops when Deactivated and are skipped.
        var subTasks = new (string Name, TaskMode Mode, bool RunOnDeactivate, Func<IProgress<double>, CancellationToken, Task> Execute)[]
        {
            ("Trickplay Cleanup", config.TrickplayTaskMode, false, RunTrickplayCleanup),
            ("Empty Media Folder Cleanup", config.EmptyMediaFolderTaskMode, false, RunEmptyMediaFolderCleanup),
            ("Orphaned Subtitle Cleanup", config.OrphanedSubtitleTaskMode, false, RunOrphanedSubtitleCleanup),
            ("Link Repair", config.LinkRepairTaskMode, false, RunLinkRepair),
            ("Seerr Cleanup", config.SeerrCleanupTaskMode, false, (p, ct) => RunSeerrCleanup(config, p, ct)),
            ("User Watch Activity", config.RecommendationsTaskMode, false, (p, ct) => RunUserActivityUpdate(config, p, ct)),
            ("Smart Recommendations", config.RecommendationsTaskMode, true, (p, ct) => RunRecommendationsUpdate(config, p, ct)),
            ("Seerr Discovery", config.RecommendationsTaskMode, false, (p, ct) => RunSeerrDiscovery(config, p, ct)),
            ("Trakt Discovery", config.RecommendationsTaskMode, false, (p, ct) => RunTraktDiscovery(config, p, ct)),
            ("SIMKL Discovery", config.RecommendationsTaskMode, false, (p, ct) => RunSimklDiscovery(config, p, ct))
        };

        var purge = config is { UseTrash: true, TrashRetentionDays: > 0 };
        var totalWeight = subTasks.Select((stage, index) => StageWeight(index, stage.Mode, stage.RunOnDeactivate)).Sum() + (purge ? 3 : 0) + 9;
        var completedWeight = await RunSubTasksAsync(subTasks, reporting, totalWeight, cancellationToken).ConfigureAwait(false);

        if (purge)
        {
            var phase = reporting.BeginPhase(completedWeight / totalWeight * 100, (completedWeight + 3) / totalWeight * 100);
            phase.Report(0);
            RunTrashPurge(config, cancellationToken);
            phase.Report(100);
            completedWeight += 3;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var statistics = reporting.BeginPhase(completedWeight / totalWeight * 100, (completedWeight + 6) / totalWeight * 100);
        statistics.Report(0);
        await RunPostCleanupStatisticsAsync(statistics, cancellationToken).ConfigureAwait(false);
        statistics.Report(100);
        completedWeight += 6;

        cancellationToken.ThrowIfCancellationRequested();
        var timeline = reporting.BeginPhase(completedWeight / totalWeight * 100, 100);
        timeline.Report(0);
        await RunGrowthTimelineAsync(timeline, cancellationToken).ConfigureAwait(false);
        timeline.Report(100);

        _pluginLog.LogInfo(LogSource, "Helper Cleanup finished.", _logger);
        reporting.Complete();
    }

    /// <summary>
    ///     Runs each configured sub-task sequentially, honouring Deactivate/RunOnDeactivate semantics and reporting incremental progress.
    /// </summary>
    private async Task<double> RunSubTasksAsync(
        (string Name, TaskMode Mode, bool RunOnDeactivate, Func<IProgress<double>, CancellationToken, Task> Execute)[] subTasks,
        HelperTaskProgress reporting,
        double totalWeight,
        CancellationToken cancellationToken)
    {
        var totalTasks = subTasks.Length;
        double completedWeight = 0;

        for (var i = 0; i < totalTasks; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (name, mode, runOnDeactivate, execute) = subTasks[i];
            var weight = StageWeight(i, mode, runOnDeactivate);
            var subProgress = reporting.BeginPhase(completedWeight / totalWeight * 100, (completedWeight + weight) / totalWeight * 100);
            subProgress.Report(0);

            if (mode == TaskMode.Deactivate && !runOnDeactivate)
            {
                _pluginLog.LogInfo(LogSource, $"Skipping {name} (deactivated in settings).", _logger);
                subProgress.Report(100);
                continue;
            }

            var modeLabel = mode switch
            {
                TaskMode.DryRun => "Dry Run",
                TaskMode.Deactivate => "Deactivated - cleanup only",
                _ => "Active"
            };
            _pluginLog.LogInfo(LogSource, $"Starting {name} ({modeLabel})...", _logger);

            var succeeded = true;
            try
            {
                await execute(subProgress, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _pluginLog.LogWarning(LogSource, $"Helper Cleanup was cancelled during {name}.", logger: _logger);
                throw;
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                succeeded = false;
                _pluginLog.LogError(LogSource, $"Error executing {name}. Continuing with next task.", ex, _logger);
            }

            _pluginLog.LogInfo(LogSource, succeeded ? $"Finished {name}." : $"Finished {name} (with errors).", _logger);
            subProgress.Report(100);
            completedWeight += weight;
        }

        return completedWeight;
    }

    private static double StageWeight(int index, TaskMode mode, bool runOnDeactivate)
    {
        if (mode == TaskMode.Deactivate)
        {
            return runOnDeactivate ? 4 : 0;
        }

        return index switch { 0 => 4, 1 => 4, 2 => 3, 3 => 3, 4 => 3, 5 => 6, 6 => 44, 7 => 15, _ => 6 };
    }

    /// <summary>
    ///     Purges expired trash across the DISTINCT resolved trash paths of the filtered libraries.
    /// </summary>
    private void RunTrashPurge(PluginConfiguration config, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _pluginLog.LogInfo(LogSource, $"Running trash purge (retention: {config.TrashRetentionDays} days)...", _logger);
            // Purge only the trash of libraries the cleanup actually operates on: GetFilteredLibraryLocations honours ExcludedLibraries and skips music/boxset libraries, so an admin-excluded library's trash is left untouched (matching the contract the cleanup stages themselves follow).
            var libraryLocations = _configHelper.GetFilteredLibraryLocations(_libraryManager);
            long totalBytesFreed = 0;
            var totalItemsPurged = 0;

            // Resolve each library's trash path, then purge the DISTINCT set so a shared absolute TrashFolderPath is purged once.
            var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

            var libraryRoots = new HashSet<string>(pathComparer);
            foreach (var location in libraryLocations)
            {
                libraryRoots.Add(Path.GetFullPath(location).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }

            var purgedPaths = new HashSet<string>(pathComparer);
            foreach (var location in libraryLocations)
            {
                var trashPath = Path.GetFullPath(_configHelper.GetTrashPath(location));
                var trashPathTrimmed = trashPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                // Defense in depth: never purge a library root even if GetTrashPath ever regressed.
                if (libraryRoots.Contains(trashPathTrimmed))
                {
                    _pluginLog.LogWarning(LogSource, $"Trash purge skipped for {location}: resolved trash path {trashPath} is a library root.", logger: _logger);
                    continue;
                }

                // Dedup a shared absolute trash path so it is purged only once.
                if (!purgedPaths.Add(trashPathTrimmed))
                {
                    continue;
                }

                var (bytesFreed, itemsPurged) = _trashService.PurgeExpiredTrash(trashPath, config.TrashRetentionDays, _logger);
                totalBytesFreed += bytesFreed;
                totalItemsPurged += itemsPurged;
            }

            _pluginLog.LogInfo(
                LogSource,
                totalItemsPurged > 0
                    ? $"Trash purge completed: {totalItemsPurged} items removed, {totalBytesFreed} bytes freed."
                    : "Trash purge completed: no expired items found.",
                _logger);
        }
        catch (OperationCanceledException)
        {
            _pluginLog.LogWarning(LogSource, "Helper Cleanup was cancelled during trash purge.", logger: _logger);
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogError(LogSource, "Error during trash purge. Continuing.", ex, _logger);
        }
    }

    /// <summary>
    ///     Runs the post-cleanup statistics scan and persists the latest result. Failures are logged.
    /// </summary>
    private async Task RunPostCleanupStatisticsAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        try
        {
            _pluginLog.LogInfo(LogSource, "Running post-cleanup statistics scan...", _logger);
            var result = _statisticsService is MediaStatisticsService observed
                ? await observed.CalculateStatisticsForTaskAsync(progress, cancellationToken).ConfigureAwait(false)
                : await _statisticsService.CalculateStatisticsAsync(cancellationToken).ConfigureAwait(false);
            if (_cacheService is ICachePersistence<MediaStatisticsResult> persistence)
            {
                if (!persistence.TrySave(result))
                {
                    _pluginLog.LogWarning(LogSource, "Post-cleanup statistics built but not persisted; previous cache retained.", logger: _logger);
                    return;
                }
            }
            else
            {
                _cacheService.SaveLatestResult(result);
            }

            _pluginLog.LogInfo(LogSource, "Post-cleanup statistics scan completed and persisted.", _logger);
        }
        catch (OperationCanceledException)
        {
            _pluginLog.LogWarning(LogSource, "Helper Cleanup was cancelled during post-cleanup statistics scan.", logger: _logger);
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(LogSource, "Failed to run post-cleanup statistics scan.", ex, _logger);
        }
    }

    /// <summary>
    ///     Recomputes and persists the library growth timeline. Failures are logged.
    /// </summary>
    private async Task RunGrowthTimelineAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        try
        {
            _pluginLog.LogInfo(LogSource, "Recomputing growth timeline...", _logger);
            if (_growthService is GrowthTimelineService observed)
            {
                await observed.ComputeTimelineForTaskAsync(progress, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _growthService.ComputeTimelineAsync(cancellationToken).ConfigureAwait(false);
            }

            _pluginLog.LogInfo(LogSource, "Growth timeline recomputed and persisted.", _logger);
        }
        catch (OperationCanceledException)
        {
            _pluginLog.LogWarning(LogSource, "Helper Cleanup was cancelled during growth timeline computation.", logger: _logger);
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(LogSource, "Failed to recompute growth timeline.", ex, _logger);
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.WeeklyTrigger,
                DayOfWeek = DayOfWeek.Sunday,
                TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
            }
        ];
    }

    private Task RunTrickplayCleanup(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var task = new CleanTrickplayTask(
            _libraryManager,
            _fileSystem,
            _pluginLog,
            _loggerFactory.CreateLogger<CleanTrickplayTask>(),
            _configHelper,
            _trackingService,
            _trashService);
        return task.ExecuteAsync(progress, cancellationToken);
    }

    private Task RunEmptyMediaFolderCleanup(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var task = new CleanEmptyMediaFoldersTask(
            _libraryManager,
            _fileSystem,
            _pluginLog,
            _loggerFactory.CreateLogger<CleanEmptyMediaFoldersTask>(),
            _configHelper,
            _trackingService,
            _trashService);
        return task.ExecuteAsync(progress, cancellationToken);
    }

    private Task RunOrphanedSubtitleCleanup(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var task = new CleanOrphanedSubtitlesTask(
            _libraryManager,
            _fileSystem,
            _pluginLog,
            _loggerFactory.CreateLogger<CleanOrphanedSubtitlesTask>(),
            _configHelper,
            _trackingService,
            _trashService);
        return task.ExecuteAsync(progress, cancellationToken);
    }

    private async Task RunSeerrCleanup(PluginConfiguration config, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            _pluginLog.LogInfo(SeerrCleanupLogSource, "Seerr not configured. Skipping.", _logger);
            progress.Report(100);
            return;
        }

        if (config.SeerrCleanupAgeDays <= 0)
        {
            _pluginLog.LogWarning(SeerrCleanupLogSource, $"Invalid Seerr cleanup age '{config.SeerrCleanupAgeDays}'. Skipping.", logger: _logger);
            progress.Report(100);
            return;
        }

        var dryRun = config.SeerrCleanupTaskMode == TaskMode.DryRun;
        _pluginLog.LogInfo(
            SeerrCleanupLogSource,
            dryRun ? "Task started (Dry Run). No requests will be deleted." : "Task started.",
            _logger);
        _pluginLog.LogInfo(SeerrCleanupLogSource, $"Max age: {config.SeerrCleanupAgeDays} days.", _logger);

        var seerrResult = await _seerrService.CleanupExpiredRequestsAsync(
            config.SeerrUrl,
            _secretProtector.Unprotect(config.SeerrApiKey),
            config.SeerrCleanupAgeDays,
            dryRun,
            config.SeerrSkipCertificateValidation,
            cancellationToken).ConfigureAwait(false);
        _pluginLog.LogInfo(
            SeerrCleanupLogSource,
            dryRun
                ? $"Task finished (Dry Run). Checked: {seerrResult.TotalChecked}, Expired: {seerrResult.ExpiredFound}, Would delete: {seerrResult.ExpiredFound}"
                : $"Task finished. Checked: {seerrResult.TotalChecked}, Expired: {seerrResult.ExpiredFound}, Deleted: {seerrResult.Deleted}, Failed: {seerrResult.Failed}",
            _logger);
        progress.Report(100);
    }

    private Task RunUserActivityUpdate(PluginConfiguration config, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var task = new UserActivityUpdateTask(
            _userActivityInsightsService,
            _userActivityCacheService,
            _pluginLog,
            _loggerFactory.CreateLogger<UserActivityUpdateTask>());
        return task.ExecuteAsync(progress, cancellationToken, config.RecommendationsTaskMode);
    }

    private async Task RunRecommendationsUpdate(PluginConfiguration config, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var reporting = new HelperTaskProgress(progress);
        var metadata = reporting.BeginPhase(0, 15);
        metadata.Report(0);
        if (config.RecommendationsTaskMode != TaskMode.Deactivate)
        {
            try
            {
                if (_seerrDiscoveryService is SeerrDiscoveryService observed)
                {
                    await observed.WarmTitleMetadataForTaskAsync(metadata, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _seerrDiscoveryService.WarmTitleMetadataAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                _pluginLog.LogWarning("Recommendations", "Optional metadata refresh failed; generating recommendations with local or cached data.", ex, _logger);
            }
        }

        metadata.Report(100);

        var task = new RecommendationsTask(
            _recsEngine,
            _recsCacheService,
            _pluginLog,
            _playlistService,
            _loggerFactory.CreateLogger<RecommendationsTask>());
        await task.ExecuteAsync(config, reporting.BeginPhase(15, 100), cancellationToken).ConfigureAwait(false);
        reporting.Complete();
    }

    private Task RunLinkRepair(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var task = new RepairLinksTask(
            _loggerFactory.CreateLogger<RepairLinksTask>(),
            _libraryManager,
            _pluginLog,
            _linkRepairService,
            _configHelper);
        return task.ExecuteAsync(progress, cancellationToken);
    }

    private async Task RunSeerrDiscovery(PluginConfiguration config, IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Skip generation with Discovery off. No audience means nothing to generate.
        // Dry run preview without persisting is handled inside the service.
        if (!config.DiscoveryUserAccessEnabled)
        {
            _pluginLog.LogInfo(SeerrDiscoveryLogSource, "Skipping discovery generation (Discovery disabled).", _logger);
            progress.Report(100);
            return;
        }

        _pluginLog.LogInfo(SeerrDiscoveryLogSource, "Generating discovery recommendations...", _logger);
        if (_seerrDiscoveryService is SeerrDiscoveryService observed)
        {
            await observed.GenerateDiscoveryForTaskAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _seerrDiscoveryService.GenerateDiscoveryRecommendationsAsync(cancellationToken).ConfigureAwait(false);
        }

        _pluginLog.LogInfo(SeerrDiscoveryLogSource, "Discovery recommendations generated.", _logger);
        progress.Report(100);
    }

    private async Task RunTraktDiscovery(PluginConfiguration config, IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Skip refresh unless Discovery access and Trakt sourcing are both on. Refreshing
        // only warms caches, so dry run needs no special handling. The plugin check lives
        // in the service and the stored flag is kept for re-enabling Discovery.
        if (!config.DiscoveryUserAccessEnabled || !config.TraktSourcingEnabled)
        {
            _pluginLog.LogInfo(TraktDiscoveryLogSource, "Skipping Trakt refresh (Discovery or sourcing disabled).", _logger);
            progress.Report(100);
            return;
        }

        // Deactivate never reaches here, the orchestrator skips it. Dry run refreshes
        // like Activate, only the log differs since refresh warms caches without persisting.
        var dryRun = config.RecommendationsTaskMode == TaskMode.DryRun;
        _pluginLog.LogInfo(
            TraktDiscoveryLogSource,
            dryRun
                ? "Refreshing Trakt discovery caches (Dry Run - cache only)..."
                : "Refreshing Trakt discovery caches...",
            _logger);
        if (_traktDiscoveryService is TraktDiscoveryService observed)
        {
            await observed.RefreshAllForTaskAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _traktDiscoveryService.RefreshAllAsync(cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }

    private async Task RunSimklDiscovery(PluginConfiguration config, IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Only the public trending files are refreshed. Histories are never synced from here: SIMKL allows that
        // only on user activity. The plugin check lives in the service.
        if (!config.DiscoveryUserAccessEnabled || !config.SimklSourcingEnabled)
        {
            _pluginLog.LogInfo(SimklDiscoveryLogSource, "Skipping SIMKL refresh (Discovery or sourcing disabled).", _logger);
            progress.Report(100);
            return;
        }

        _pluginLog.LogInfo(SimklDiscoveryLogSource, "Refreshing SIMKL trending...", _logger);
        await _simklDiscoveryService.RefreshTrendingAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }
}
