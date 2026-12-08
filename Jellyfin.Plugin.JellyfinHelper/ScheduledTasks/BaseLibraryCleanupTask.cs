using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;

/// <summary>
///     Abstract base class for library cleanup tasks that follow a common execution pattern: load config -> log start -> iterate library locations -> process each location -> log summary -> record cleanup.
/// </summary>
public abstract class BaseLibraryCleanupTask
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="BaseLibraryCleanupTask" /> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="configHelper">The cleanup configuration helper.</param>
    /// <param name="trackingService">The cleanup tracking service.</param>
    /// <param name="trashService">The trash service.</param>
    protected BaseLibraryCleanupTask(
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        IPluginLogService pluginLog,
        ILogger logger,
        ICleanupConfigHelper configHelper,
        ICleanupTrackingService trackingService,
        ITrashService trashService)
    {
        LibraryManager = libraryManager;
        FileSystem = fileSystem;
        PluginLog = pluginLog;
        Logger = logger;
        ConfigHelper = configHelper;
        TrackingService = trackingService;
        TrashService = trashService;
    }

    /// <summary>
    ///     Gets the library manager.
    /// </summary>
    private ILibraryManager LibraryManager { get; }

    /// <summary>
    ///     Gets the file system abstraction.
    /// </summary>
    protected IFileSystem FileSystem { get; }

    /// <summary>
    ///     Gets the plugin log service.
    /// </summary>
    protected IPluginLogService PluginLog { get; }

    /// <summary>
    ///     Gets the logger instance.
    /// </summary>
    protected ILogger Logger { get; }

    /// <summary>
    ///     Gets the cleanup configuration helper.
    /// </summary>
    protected ICleanupConfigHelper ConfigHelper { get; }

    /// <summary>
    ///     Gets the cleanup tracking service.
    /// </summary>
    private ICleanupTrackingService TrackingService { get; }

    /// <summary>
    ///     Gets the trash service.
    /// </summary>
    protected ITrashService TrashService { get; }

    /// <summary>
    ///     Gets the task name used as log prefix (e.g. "TrickplayCleaner", "EmptyFolderCleaner").
    /// </summary>
    protected abstract string TaskName { get; }

    /// <summary>
    ///     Gets the label for deleted items (e.g. "folders", "files") used in summary messages.
    /// </summary>
    protected abstract string ItemLabel { get; }

    /// <summary>
    ///     Gets the current task mode (Activate / DryRun / Deactivate).
    /// </summary>
    /// <returns>The configured <see cref="TaskMode" />.</returns>
    protected abstract TaskMode GetTaskMode();

    /// <summary>
    ///     Determines whether this task is currently in dry-run mode. Returns true only when GetTaskMode returns DryRun.
    /// </summary>
    /// <returns>True if dry-run mode is active; otherwise false.</returns>
    protected bool IsDryRun() => CleanupConfigHelper.IsDryRun(GetTaskMode());

    /// <summary>
    ///     Processes a single library location, scanning for orphaned items and deleting/trashing them.
    /// </summary>
    /// <param name="libraryPath">The path to the library location.</param>
    /// <param name="dryRun">Whether this is a dry run (no actual deletions).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A tuple of (items deleted, bytes freed).</returns>
    protected abstract (int Deleted, long BytesFreed) ProcessLocation(
        string libraryPath,
        bool dryRun,
        CancellationToken cancellationToken);

    /// <summary>Tracks confirmations independently of a location returning normally.</summary>
    /// <param name="libraryPath">The library root.</param>
    /// <param name="dryRun">Whether actions are previews only.</param>
    /// <param name="totals">The run-local confirmations.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The location summary.</returns>
    protected virtual (int Deleted, long BytesFreed) ProcessLocationWithTracking(string libraryPath, bool dryRun, CleanupTotals totals, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(totals);
        var result = ProcessLocation(libraryPath, dryRun, cancellationToken);
        totals.Add(result.Deleted, result.BytesFreed);
        return result;
    }

    /// <summary>
    ///     Executes the cleanup task using the Template Method pattern. Orchestrates: config loading, start logging, library iteration, summary logging, and cleanup recording.
    /// </summary>
    /// <param name="progress">Progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the cleanup finishes.</returns>
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        if (GetTaskMode() == TaskMode.Deactivate)
        {
            progress.Report(100);
            return Task.CompletedTask;
        }

        return Task.Run(() => RunCleanup(progress, cancellationToken), cancellationToken);
    }

    /// <summary>
    ///     Contains the synchronous scan logic executed on a thread-pool thread by <see cref="ExecuteAsync" />.
    /// </summary>
    private void RunCleanup(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var dryRun = IsDryRun();
        var config = ConfigHelper.GetConfig();

        PluginLog.LogInfo(
            TaskName,
            dryRun ? $"Task started (Dry Run). No {ItemLabel} will be deleted." : "Task started.",
            Logger);

        // Log orphan age if configured
        if (config.OrphanMinAgeDays > 0)
        {
            PluginLog.LogInfo(TaskName, $"Orphan minimum age: {config.OrphanMinAgeDays} days", Logger);
        }

        // Log trash mode if active
        if (config.UseTrash && !dryRun)
        {
            PluginLog.LogInfo(
                TaskName,
                "Trash mode enabled. Items will be moved to trash instead of permanent deletion.",
                Logger);
        }

        var libraryFolders = ConfigHelper.GetFilteredLibraryLocations(LibraryManager);
        if (libraryFolders.Count == 0)
        {
            PluginLog.LogInfo(TaskName, "No library folders configured. Nothing to do.", Logger);
            progress.Report(100);
            return;
        }

        var totals = new CleanupTotals();
        try
        {
            for (var i = 0; i < libraryFolders.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = libraryFolders[i];
                PluginLog.LogDebug(TaskName, $"Scanning library folder: {folder}", Logger);
                ProcessLocationWithTracking(folder, dryRun, totals, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                progress.Report((double)(i + 1) / libraryFolders.Count * 100);
            }
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // Already-confirmed filesystem actions cannot be rolled back by cancellation.
            RecordBeforeRethrow(totals, dryRun);
            throw;
        }

        PluginLog.LogInfo(
            TaskName,
            dryRun
                ? $"Task finished (Dry Run). Would have deleted {totals.Deleted} {ItemLabel}."
                : $"Task finished. Deleted {totals.Deleted} {ItemLabel}, freed {totals.BytesFreed} bytes.",
            Logger);

        // Record cleanup statistics
        if (!dryRun && totals.Deleted > 0)
        {
            TrackingService.RecordCleanup(totals.BytesFreed, totals.Deleted, Logger);
        }
    }

    private void RecordBeforeRethrow(CleanupTotals totals, bool dryRun)
    {
        if (dryRun || totals.Deleted == 0)
        {
            return;
        }

        try
        {
            TrackingService.RecordCleanup(totals.BytesFreed, totals.Deleted, Logger);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            PluginLog.LogError(TaskName, "Could not record confirmed cleanup actions before aborting.", ex, Logger);
        }
    }

    // Filesystem seams (overridable for tests). The symlink/junction guards in the concrete tasks read reparse-point attributes with real System.IO calls, which the mocked IFileSystem model can never trigger.

    /// <summary>
    ///     Determines whether <paramref name="path" /> is an existing reparse point
    ///     (symbolic link or junction).
    /// </summary>
    /// <param name="path">The directory path to inspect.</param>
    /// <returns><see langword="true" /> if the path is a reparse point; otherwise <see langword="false" />.</returns>
    protected virtual bool IsReparsePoint(string path) =>
        ReparsePointGuard.IsReparsePoint(path);

    /// <summary>
    ///     Determines whether path is a reparse point (symbolic link or junction) irrespective of whether the filesystem classifies the entry as a file or a directory.
    /// </summary>
    /// <param name="path">The file or directory path to inspect.</param>
    /// <returns><see langword="true" /> if the path is a reparse point; otherwise <see langword="false" />.</returns>
    protected virtual bool IsReparsePointAnyType(string path) =>
        ReparsePointGuard.IsReparsePointAnyType(path);

    /// <summary>Run-local confirmations; never shared between simultaneous executions.</summary>
    protected sealed class CleanupTotals
    {
        /// <summary>Gets the confirmed item count.</summary>
        public int Deleted { get; private set; }

        /// <summary>Gets the confirmed byte count.</summary>
        public long BytesFreed { get; private set; }

        /// <summary>Accumulates a confirmed action without overflowing lifetime counters.</summary>
        /// <param name="deleted">The confirmed item delta.</param>
        /// <param name="bytesFreed">The confirmed byte delta.</param>
        public void Add(int deleted, long bytesFreed)
        {
            Deleted = deleted > int.MaxValue - Deleted ? int.MaxValue : Deleted + deleted;
            BytesFreed = bytesFreed > long.MaxValue - BytesFreed ? long.MaxValue : BytesFreed + bytesFreed;
        }
    }
}
