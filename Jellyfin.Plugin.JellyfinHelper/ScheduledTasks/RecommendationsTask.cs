using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;

/// <summary>
///     Scheduled sub-task that trains the scoring strategy from previous results and generates fresh recommendations for all users.
/// </summary>
public class RecommendationsTask
{
    private const string LogSource = "Recommendations";

    private readonly IRecommendationEngine _recsEngine;
    private readonly IRecommendationCacheService _recsCacheService;
    private readonly IPluginLogService _pluginLog;
    private readonly IRecommendationPlaylistService? _playlistService;
    private readonly ILogger _logger;

    /// <summary>
    ///     Initializes a new instance of the <see cref="RecommendationsTask" /> class.
    /// </summary>
    /// <param name="recsEngine">The recommendation engine.</param>
    /// <param name="recsCacheService">The recommendation cache service.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="playlistService">The recommendation playlist service (optional, null disables playlist sync).</param>
    /// <param name="logger">The logger instance.</param>
    public RecommendationsTask(
        IRecommendationEngine recsEngine,
        IRecommendationCacheService recsCacheService,
        IPluginLogService pluginLog,
        IRecommendationPlaylistService? playlistService,
        ILogger logger)
    {
        _recsEngine = recsEngine;
        _recsCacheService = recsCacheService;
        _pluginLog = pluginLog;
        _playlistService = playlistService;
        _logger = logger;
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="RecommendationsTask" /> class
    ///     without the playlist service (backward compatibility for existing callers and tests).
    /// </summary>
    /// <param name="recsEngine">The recommendation engine.</param>
    /// <param name="recsCacheService">The recommendation cache service.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger instance.</param>
    public RecommendationsTask(
        IRecommendationEngine recsEngine,
        IRecommendationCacheService recsCacheService,
        IPluginLogService pluginLog,
        ILogger logger)
        : this(recsEngine, recsCacheService, pluginLog, null, logger)
    {
    }

    /// <summary>
    ///     Executes the recommendations update task.
    /// </summary>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="progress">Progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A completed task.</returns>
    public async Task ExecuteAsync(PluginConfiguration config, IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(progress);

        // Deactivate mode: true no-op - skip all expensive work. However, clean up any previously created recommendation playlists so users who switch from Activate to Deactivate don't keep stale playlists.
        if (config.RecommendationsTaskMode == TaskMode.Deactivate)
        {
            _pluginLog.LogInfo(LogSource, "Task skipped (Deactivated).", _logger);

            if (_playlistService != null)
            {
                await CleanupOldPlaylistsAsync(_playlistService, cancellationToken).ConfigureAwait(false);
            }

            progress.Report(100);
            return;
        }

        var isActive = config.RecommendationsTaskMode == TaskMode.Activate;
        var isDryRun = config.RecommendationsTaskMode == TaskMode.DryRun;

        _pluginLog.LogInfo(
            LogSource,
            isDryRun
                ? "Task started (Dry Run). Recommendations will be generated but NOT saved to disk. No model training."
                : "Task started (Active). Full training + generation + persistence.",
            _logger);
        progress.Report(5);
        var workProgress = new HelperTaskProgress(progress);

        cancellationToken.ThrowIfCancellationRequested();

        // Train the scoring strategy ONLY when TaskMode is Activate. DryRun must NOT train because training writes ML weights to disk (side effect).
        TrainStrategyIfActive(isActive, workProgress.BeginPhase(5, 30), cancellationToken);

        var generationProgress = workProgress.BeginPhase(30, 85);
        generationProgress.Report(0);
        cancellationToken.ThrowIfCancellationRequested();

        var maxPerUser = config.MaxRecommendationsPerUser;
        IReadOnlyList<RecommendationResult> results;
        try
        {
            results = _recsEngine is IRecommendationTaskEngine taskEngine
                ? taskEngine.GenerateForTask(maxPerUser, isActive, generationProgress, cancellationToken)
                : _recsEngine.GetAllRecommendations(maxPerUser, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            _pluginLog.LogWarning(LogSource, "Recommendation batch deferred; preserving the previous complete cache and playlists instead of publishing a partial batch.", ex, _logger);
            progress.Report(100);
            return;
        }

        var persistenceProgress = workProgress.BeginPhase(85, 100);
        persistenceProgress.Report(0);
        cancellationToken.ThrowIfCancellationRequested();

        await SaveAndReportResultsAsync(config, results, isActive, cancellationToken).ConfigureAwait(false);

        workProgress.Complete();
    }

    /// <summary>
    ///     Trains the scoring strategy incrementally from cached results when the task is in Activate mode. Training is a no-op (and logged) in DryRun mode.
    /// </summary>
    private void TrainStrategyIfActive(bool isActive, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!isActive)
        {
            _pluginLog.LogInfo(LogSource, "Training skipped (DryRun mode - no model updates).", _logger);
            return;
        }

        try
        {
            // Reconcile per-user models before the cached-results guard below. Idle retirement and orphan
            // pruning must run on every active run, not only when there are cached results to train on, or a
            // stale per-user model could stay selected indefinitely on a server whose result cache is empty.
            _recsEngine.RetireStalePerUserModels();

            var previousResults = _recsCacheService.LoadResults();
            if (previousResults is { Count: > 0 })
            {
                _pluginLog.LogInfo(LogSource, $"Training scoring strategy from {previousResults.Count} cached user results (incremental=true)...", _logger);
                var trained = _recsEngine is IRecommendationTaskEngine taskEngine
                    ? taskEngine.TrainForTask(previousResults, progress, cancellationToken)
                    : _recsEngine.TrainStrategy(previousResults, incremental: true, cancellationToken: cancellationToken);
                _pluginLog.LogInfo(
                    LogSource,
                    trained
                        ? "Strategy training completed (incremental)."
                        : "Strategy training skipped (insufficient training data).",
                    _logger);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(LogSource, "Strategy training failed - continuing with current weights.", ex, _logger);
        }
    }

    /// <summary>
    ///     Persists the generated recommendations (Activate only), optionally syncs them to Jellyfin playlists, and logs the task outcome.
    /// </summary>
    private async Task SaveAndReportResultsAsync(
        PluginConfiguration config,
        IReadOnlyList<RecommendationResult> results,
        bool isActive,
        CancellationToken cancellationToken)
    {
        var totalRecs = results.Sum(r => r.Recommendations.Count);

        if (!isActive)
        {
            _pluginLog.LogInfo(
                LogSource,
                $"Task finished (Dry Run). Generated {totalRecs} recommendations for {results.Count} users. NOT saved to disk.",
                _logger);
            return;
        }

        if (!TrySaveResults(results))
        {
            _pluginLog.LogWarning(LogSource, "Recommendation cache persistence failed; no new playlists were published.", logger: _logger);

            if (!config.SyncRecommendationsToPlaylist && _playlistService != null)
            {
                await CleanupOldPlaylistsAsync(_playlistService, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // Sync recommendations to Jellyfin playlists if enabled
        if (config.SyncRecommendationsToPlaylist && _playlistService != null)
        {
            try
            {
                var syncResult = await _playlistService.UpdatePlaylistsForAllUsersAsync(results, cancellationToken).ConfigureAwait(false);
                _pluginLog.LogInfo(
                    LogSource,
                    $"Playlist sync: {syncResult.PlaylistsCreated} created, {syncResult.TotalItemsAdded} items added, {syncResult.OldPlaylistsRemoved} old removed.",
                    _logger);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                _pluginLog.LogWarning(LogSource, "Playlist sync failed - recommendations were saved but playlists could not be updated.", ex, _logger);
            }
        }
        else if (_playlistService != null)
        {
            // Playlist sync was disabled - clean up any existing playlists from previous runs
            await CleanupOldPlaylistsAsync(_playlistService, cancellationToken).ConfigureAwait(false);
        }

        _pluginLog.LogInfo(
            LogSource,
            $"Task finished (Active). Generated {totalRecs} recommendations for {results.Count} users. Saved to cache.",
            _logger);
    }

    private bool TrySaveResults(IReadOnlyList<RecommendationResult> results)
    {
        if (_recsCacheService is ICachePersistence<IReadOnlyList<RecommendationResult>> persistence)
        {
            return persistence.TrySave(results);
        }

        _recsCacheService.SaveResults(results);
        return true;
    }

    /// <summary>
    ///     Attempts to remove all recommendation playlists from a previous run. This is called when playlist sync is disabled or the task is deactivated to clean up stale playlists.
    /// </summary>
    private async Task CleanupOldPlaylistsAsync(IRecommendationPlaylistService playlistService, CancellationToken cancellationToken)
    {
        try
        {
            var removed = await playlistService.RemoveAllRecommendationPlaylistsAsync(cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                _pluginLog.LogInfo(LogSource, $"Cleaned up {removed} old recommendation playlists (sync disabled).", _logger);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(LogSource, "Failed to clean up old recommendation playlists.", ex, _logger);
        }
    }
}
