using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;

/// <summary>
///     Creates and manages per-user recommendation playlists in Jellyfin. Playlists are identified by a well-known name prefix so they can be found and replaced on each scheduled run.
/// </summary>
public sealed class RecommendationPlaylistService : IRecommendationPlaylistService
{
    /// <summary>
    ///     The prefix used to identify recommendation playlists managed by this plugin. This prefix is used for searching existing playlists to delete before recreation.
    /// </summary>
    internal const string PlaylistNamePrefix = "🎬 Recommended";

    /// <summary>Durable provenance for identifying managed playlists after an owner's rename or deletion.</summary>
    internal const string ManagedOwnerProviderKey = "JellyfinHelperPlaylistOwner";

    /// <summary>Durable negative provenance for administrator-preserved ambiguous IDs, independent of playlist names.</summary>
    internal const string PreservedPlaylistProviderKey = "JellyfinHelperPreservedPlaylist";

    /// <summary>Attempt-specific creation provenance; a reused ID and owner do not carry this marker.</summary>
    internal const string CreationAttemptProviderKey = "JellyfinHelperPlaylistAttempt";

    private const string LogCategory = "PlaylistSync";
    private const int MaximumCreationRecoveryPasses = 4;
    private const int MaximumDeliveryAdmissionPasses = 3;
    private static readonly HashSet<string> UninstallPlaylistArtifacts = new(StringComparer.Ordinal)
    {
        "playlist.xml", "playlist.nfo", "folder.jpg", "folder.png", "folder.webp",
        "poster.jpg", "poster.png", "poster.webp", "backdrop.jpg", "backdrop.png", "backdrop.webp"
    };

    private readonly IPlaylistManager _playlistManager;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IPluginLogService _pluginLog;
    private readonly ILogger<RecommendationPlaylistService> _logger;
    private readonly IUserDataManager? _userDataManager;
    private readonly IPluginConfigurationService? _configService;
    private readonly VirtualItemDetector? _virtualItems;
    private readonly ILinkedChildrenService? _linkedChildren;
    private readonly Func<Guid, IReadOnlyList<BaseItem>>? _ownedPlaylists;
    private readonly ConcurrentDictionary<Guid, Guid> _unmarkedReplacements = new();
    private readonly ConcurrentDictionary<Guid, CreationProof> _creationProofs = new();
    private readonly AsyncLocal<Guid?> _creationExecution = new();
    private readonly AsyncLocal<CancellationToken> _recoveryCancellation = new();
    private readonly ConcurrentDictionary<Guid, HashSet<Guid>> _uncertainCreations = new();
    private readonly PlaylistOwnerOperations _ownerOperations = new();
    private readonly Lock _recoveryInitializationGate = new();
    private readonly Lock _recoveryWaitGate = new();
    private readonly PlaylistExposureHistory? _exposureHistory;
    private TaskCompletionSource _recoveryGateReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PlaylistCreationJournal? _creationJournal;

    /// <summary>
    ///     Initializes a new instance of the <see cref="RecommendationPlaylistService"/> class.
    /// </summary>
    /// <param name="playlistManager">The Jellyfin playlist manager.</param>
    /// <param name="userManager">The Jellyfin user manager.</param>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="userDataManager">Current Jellyfin playback state for final delivery checks.</param>
    /// <param name="libraryServices">Current library configuration and virtual-media services.</param>
    public RecommendationPlaylistService(
        IPlaylistManager playlistManager,
        IUserManager userManager,
        ILibraryManager libraryManager,
        IPluginLogService pluginLog,
        ILogger<RecommendationPlaylistService> logger,
        IUserDataManager? userDataManager = null,
        PlaylistLibraryServices? libraryServices = null)
    {
        _playlistManager = playlistManager;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _pluginLog = pluginLog;
        _logger = logger;
        _userDataManager = userDataManager;
        _configService = libraryServices?.Configuration;
        _virtualItems = libraryServices?.VirtualItems;
        _linkedChildren = libraryServices?.LinkedChildren;
        _ownedPlaylists = libraryServices?.OwnedPlaylists;
        _exposureHistory = libraryServices?.ExposureHistory;
        RecoveryDirectory = libraryServices?.RecoveryDirectory ?? (Plugin.Instance?.DataFolderPath is { } data ? Path.Join(data, "jellyfin-helper-playlist-recovery") : null);
    }

    private bool VerifyLiveDelivery => _userDataManager is not null || _configService is not null || _virtualItems is not null;

    /// <summary>Gets the durable attempt directory; tests provide a per-fixture path rather than shared plugin state.</summary>
    internal string? RecoveryDirectory { get; init; }

    /// <summary>Gets the durable creation-evidence write boundary.</summary>
    internal Action<string, string> WriteCreationState { get; init; } = (path, contents) => AtomicFile.WriteAllText(path, contents);

    /// <summary>Gets the durable creation-evidence completion boundary.</summary>
    internal Action<string> DeleteCreationState { get; init; } = File.Delete;

    /// <summary>Gets the detached recovery inventory boundary without adding filesystem work.</summary>
    internal Func<PlaylistCreationJournal.Attempt[], PlaylistCreationJournal.Attempt[]> ReadCreationInventory { get; init; } = static inventory => inventory;

    /// <summary>Gets the fully reserved creation budget; smaller overrides exercise admission boundaries.</summary>
    internal long CreationJournalByteBudget { get; init; } = PlaylistCreationJournal.MaximumJournalBytes;

    /// <summary>Gets or sets the checkpoint after a recovery-gate acquisition encounters contention.</summary>
    internal Action? RecoveryGateContended { get; set; }

    private PlaylistCreationJournal EnsureCreationRecovery()
    {
        if (_recoveryInitializationGate.IsHeldByCurrentThread)
        {
            return EnsureCreationRecoveryCore();
        }

        while (true)
        {
            _recoveryCancellation.Value.ThrowIfCancellationRequested();
            var released = RecoveryGateReleaseTask();
            if (_recoveryInitializationGate.TryEnter())
            {
                break;
            }

            RecoveryGateContended?.Invoke();
            released.WaitAsync(_recoveryCancellation.Value).GetAwaiter().GetResult();
        }

        try
        {
            _recoveryCancellation.Value.ThrowIfCancellationRequested();
            return EnsureCreationRecoveryCore();
        }
        finally
        {
            ReleaseRecoveryGate();
        }
    }

    private PlaylistCreationJournal EnsureCreationRecoveryCore()
    {
        var directory = RecoveryDirectory ?? throw new IOException("A durable playlist creation recovery directory is required.");
        var initialLoad = _creationJournal is null;
        var journal = _creationJournal ?? new PlaylistCreationJournal(directory, WriteCreationState, DeleteCreationState, byteBudget: CreationJournalByteBudget);
        if (!journal.TryRefreshInitialAbsence(out var restored))
        {
            // A synchronous save callback must not wait on its own write or import its reservation.
            return journal;
        }

        if (!initialLoad && restored is null)
        {
            return journal;
        }

        foreach (var attempt in ReadCreationInventory(restored ?? journal.Pending()))
        {
            var current = journal.Get(attempt.Owner);
            if (current is null || current.Id != attempt.Id)
            {
                continue;
            }

            _uncertainCreations.TryAdd(current.Owner, current.BeforeIds.ToHashSet());
            if (current.ReturnedId is { } id && !current.Marked)
            {
                _unmarkedReplacements.TryAdd(id, current.Owner);
            }
        }

        if (restored is not null)
        {
            journal.AcknowledgeRestoredInventory(restored);
        }

        _creationJournal = journal;
        return journal;
    }

    private Task RecoveryGateReleaseTask()
    {
        lock (_recoveryWaitGate)
        {
            return _recoveryGateReleased.Task;
        }
    }

    private void ReleaseRecoveryGate()
    {
        lock (_recoveryWaitGate)
        {
            _recoveryInitializationGate.Exit();
            var released = _recoveryGateReleased;
            _recoveryGateReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
            released.TrySetResult();
        }
    }

    private async Task<PlaylistCreationJournal> EnsureCreationRecoveryAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var released = RecoveryGateReleaseTask();
            if (!_recoveryInitializationGate.TryEnter())
            {
                RecoveryGateContended?.Invoke();
                await released.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            PlaylistCreationJournal journal;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                journal = EnsureCreationRecoveryCore();
            }
            finally
            {
                ReleaseRecoveryGate();
            }

            var completion = journal.InitialWriteCompletion;
            if (completion.IsCompleted)
            {
                return journal;
            }

            RecoveryGateContended?.Invoke();
            await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<PlaylistSyncResult> UpdatePlaylistsForAllUsersAsync(
        IReadOnlyList<RecommendationResult> results,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        cancellationToken.ThrowIfCancellationRequested();
        using var recoveryCancellation = new RecoveryCancellationScope(_recoveryCancellation, cancellationToken);
        using var mutation = RecoveryDirectory is { } root ? Plugin.Instance?.EnterDataMutation(Path.Join(root, ".playlist-operation")) : null;
        await EnsureCreationRecoveryAsync(cancellationToken).ConfigureAwait(false);

        var syncResult = new PlaylistSyncResult();

        _pluginLog.LogInfo(
            LogCategory,
            $"Starting playlist sync for {results.Count} users.",
            _logger);

        // Disabled users are treated as if they do not exist: never create playlists for them and
        // remove any stale ones from previous runs. A null roster means the user list was
        // unavailable, which must stay distinct from "no disabled users" so stale results
        // cannot create playlists for users who are disabled at sync time.
        var disabledUserIds = GetDisabledUserIds(cancellationToken, out var liveUserIds);
        var handledDisabledUserIds = new HashSet<Guid>();

        foreach (var result in results)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await SyncOneOwnerAsync(result, syncResult, disabledUserIds, handledDisabledUserIds, cancellationToken).ConfigureAwait(false);
        }

        disabledUserIds ??= [];

        RemoveStalePlaylistsForDisabledUsers(disabledUserIds, handledDisabledUserIds, syncResult, cancellationToken);
        if (liveUserIds is not null)
        {
            ClearInactiveUnmarkedReplacements(liveUserIds, disabledUserIds, cancellationToken);
            syncResult.OldPlaylistsRemoved += RemoveIdentifiedInactivePlaylists(liveUserIds, disabledUserIds, cancellationToken);
            PruneInactiveExposures(liveUserIds.Except(disabledUserIds).ToHashSet());
        }

        _pluginLog.LogInfo(
            LogCategory,
            $"Playlist sync complete: {syncResult.PlaylistsCreated} created, {syncResult.OldPlaylistsRemoved} old removed, {syncResult.PlaylistsFailed} failed, {syncResult.TotalItemsAdded} total items.",
            _logger);

        return syncResult;
    }

    private async Task SyncOneOwnerAsync(RecommendationResult result, PlaylistSyncResult syncResult, HashSet<Guid>? disabledUsers, HashSet<Guid> handledDisabledUsers, CancellationToken cancellationToken)
    {
        try
        {
            using var lease = await _ownerOperations.EnterAsync(result.UserId, cancellationToken).ConfigureAwait(false);
            if (disabledUsers?.Contains(result.UserId) == true)
            {
                SyncDisabledUserPlaylist(result, syncResult, handledDisabledUsers, cancellationToken);
            }
            else if (IsVerifiedEnabledUser(result, handledDisabledUsers, syncResult, cancellationToken))
            {
                await SyncEnabledUserPlaylistAsync(result, syncResult, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!exception.IsFatal() && exception is not OperationCanceledException)
        {
            syncResult.PlaylistsFailed++;
            _pluginLog.LogWarning(LogCategory, "Playlist owner lifecycle is unavailable; preserving existing playlists.", exception, _logger);
        }
    }

    /// <inheritdoc />
    public async Task<bool> ResolveDeferredCreationAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A playlist owner identity is required.", nameof(userId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var recoveryCancellation = new RecoveryCancellationScope(_recoveryCancellation, cancellationToken);
            using var mutation = RecoveryDirectory is { } root ? Plugin.Instance?.EnterDataMutation(Path.Join(root, ".playlist-operation")) : null;
            await EnsureCreationRecoveryAsync(cancellationToken).ConfigureAwait(false);
            using var lease = await _ownerOperations.EnterAsync(userId, cancellationToken).ConfigureAwait(false);
            if (!_uncertainCreations.TryGetValue(userId, out var before))
            {
                return false;
            }

            var inspected = before.ToHashSet();
            var attempt = EnsureCreationRecovery().Get(userId);
            if (attempt?.ReturnedId is { } returned && HasCreationProof(returned, userId))
            {
                inspected.Add(returned);
            }

            for (var pass = 0; pass < MaximumCreationRecoveryPasses; pass++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = GetOwnedPlaylistIds(userId);
                if (current.IsSubsetOf(inspected))
                {
                    // The final ownership read has no asynchronous handoff before
                    // conditional release. Newly registered IDs force another pass.
                    return CompleteCreationAttempt(userId, before, current, cancellationToken: cancellationToken);
                }

                if (!await PreserveNewOwnedPlaylistsAsync(userId, current, inspected, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }
            }

            _pluginLog.LogWarning(LogCategory, "Playlist ownership did not stabilize within the recovery budget; retaining the ambiguous creation gate.", logger: _logger);
            return false;
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            _pluginLog.LogWarning(LogCategory, "Ambiguous playlist creation could not be released safely; existing playlists remain preserved.", ex, _logger);
            return false;
        }
    }

    private async Task<bool> PreserveNewOwnedPlaylistsAsync(Guid userId, HashSet<Guid> current, HashSet<Guid> inspected, CancellationToken cancellationToken)
    {
        foreach (var id in current.Except(inspected))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((!_unmarkedReplacements.TryGetValue(id, out var receiptOwner) || receiptOwner != userId || !HasCreationProof(id, userId))
                && !await PreserveAmbiguousPlaylistAsync(id, userId, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            inspected.Add(id);
        }

        return true;
    }

    private async Task<bool> PreserveAmbiguousPlaylistAsync(Guid id, Guid userId, CancellationToken cancellationToken)
    {
        if (_libraryManager.GetItemById(id) is not MediaBrowser.Controller.Playlists.Playlist playlist || playlist.OwnerUserId != userId)
        {
            return false;
        }

        var parent = _playlistManager.GetPlaylistsFolder(userId) ?? _playlistManager.GetPlaylistsFolder();
        if (parent is null)
        {
            return false;
        }

        // Persist the ID-specific no-delete decision before releasing the gate.
        // It survives restarts and cannot be copied to protect a different ID.
        var previous = playlist.ProviderIds.GetValueOrDefault(PreservedPlaylistProviderKey);
        var saved = false;
        try
        {
            playlist.ProviderIds[PreservedPlaylistProviderKey] = id.ToString("N");
            await _libraryManager.UpdateItemAsync(playlist, parent, ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            saved = true;
            return true;
        }
        finally
        {
            if (!saved)
            {
                RestoreProviderId(playlist, PreservedPlaylistProviderKey, previous);
            }
        }
    }

    /// <summary>
    ///     Removes stale playlists for a single disabled user without creating new ones. A per-user
    ///     cleanup failure is logged and swallowed so remaining users are still processed.
    /// </summary>
    /// <param name="result">The recommendation result of the disabled user.</param>
    /// <param name="syncResult">The running sync counters (updated in place).</param>
    /// <param name="handledDisabledUserIds">Accumulator of already-processed disabled user ids.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private void SyncDisabledUserPlaylist(
        RecommendationResult result,
        PlaylistSyncResult syncResult,
        HashSet<Guid> handledDisabledUserIds,
        CancellationToken cancellationToken)
    {
        try
        {
            var removedDisabled = RemoveUserPlaylists(result.UserId, cancellationToken, onlyIfDisabled: true);
            syncResult.OldPlaylistsRemoved += removedDisabled;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to remove stale playlists for disabled user '{result.UserName}'.",
                ex,
                _logger);
        }

        handledDisabledUserIds.Add(result.UserId);

        _pluginLog.LogDebug(
            LogCategory,
            $"Skipping playlist creation for disabled user '{result.UserName}' - stale playlists removed.",
            _logger);
    }

    /// <summary>
    ///     Syncs the recommendation playlist for a single enabled user: creates the new playlist
    ///     before removing old ones so the user is never left without one if creation fails.
    /// </summary>
    /// <param name="result">The recommendation result of the enabled user.</param>
    /// <param name="syncResult">The running sync counters (updated in place).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task SyncEnabledUserPlaylistAsync(
        RecommendationResult result,
        PlaylistSyncResult syncResult,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!PrepareExposurePublication(result.UserId, syncResult, cancellationToken))
            {
                return;
            }

            if (!CanCreateReplacement(result.UserId, cancellationToken))
            {
                syncResult.PlaylistsFailed++;
                return;
            }

            // Skip playlist creation if there are no recommendations
            if (result.Recommendations.Count == 0)
            {
                // Still clean up old playlists when there are no new recommendations
                var removedEmpty = RemoveUserPlaylists(result.UserId, cancellationToken);
                syncResult.OldPlaylistsRemoved += removedEmpty;

                _pluginLog.LogDebug(
                    LogCategory,
                    $"No recommendations for user '{result.UserName}' - skipping playlist creation.",
                    _logger);
                return;
            }

            // Resolve each series to one currently permitted unseen episode before
            // PlaylistManager can expand its container into every child episode.
            var user = GetEnabledOwner(result.UserId);
            if (user is null)
            {
                return;
            }

            var excluded = CleanupConfigHelper.ParseCommaSeparated(_configService?.GetConfiguration().ExcludedLibraries ?? string.Empty);
            var scope = excluded.Count > 0 ? LibraryPathResolver.GetLibraryRootScope(_libraryManager, excluded) : null;
            var originatingItems = new List<(Guid Resolved, Guid Original)>();
            var publication = SelectPublication(result);
            var itemIds = ResolvePlaylistItemIds(DeliveryCandidates(publication), result.Recommendations.Count, user, scope, originatingItems, cancellationToken);

            if (itemIds.Length == 0)
            {
                // Clean up stale playlists when no playable items resolve,
                // so users don't keep seeing outdated recommendations.
                var removedStale = RemoveUserPlaylists(result.UserId, cancellationToken);
                syncResult.OldPlaylistsRemoved += removedStale;

                _pluginLog.LogDebug(
                    LogCategory,
                    $"No playable items resolved for user '{result.UserName}' - skipping playlist creation.",
                    _logger);
                return;
            }

            // Build a personalized playlist name per user to avoid filesystem name collisions
            var playlistName = BuildPlaylistName(result.UserName);

            var request = new PlaylistCreationRequest
            {
                Name = playlistName,
                UserId = result.UserId,
                ItemIdList = itemIds,
                MediaType = MediaType.Unknown, // Mixed content (movies + series)

                // Explicitly private: without this the visibility falls back to the server
                // default, which was public on some Jellyfin versions and made every user see every playlist.
                Users = [],
                Public = false,
            };

            // Create the new playlist BEFORE removing old ones so the user is never left
            // without a recommendation playlist if creation fails.
            cancellationToken.ThrowIfCancellationRequested();
            var beforeCreation = GetOwnedPlaylistIds(result.UserId);
            var legacyCleanupIds = beforeCreation.Where(id => EnsureCreationRecovery().AllowsLegacyDeletion(result.UserId, id)).ToHashSet();
            var ownerAtCreation = GetEnabledOwner(result.UserId);
            if (ownerAtCreation is null)
            {
                return;
            }

            if (VerifyLiveDelivery)
            {
                itemIds = RecheckPublicationDelivery(itemIds, ownerAtCreation, originatingItems, publication, cancellationToken);
            }

            if (itemIds.Length == 0)
            {
                syncResult.OldPlaylistsRemoved += RemoveUserPlaylists(result.UserId, cancellationToken);
                return;
            }

            request.ItemIdList = itemIds;
            var playlistResult = await CreateReplacementAsync(request, beforeCreation, originatingItems, publication, cancellationToken).ConfigureAwait(false);
            if (playlistResult is null)
            {
                syncResult.OldPlaylistsRemoved += RemoveUserPlaylists(result.UserId, cancellationToken);
                return;
            }

            itemIds = request.ItemIdList.ToArray();

            var persistedItems = ReadPersistedReplacementItems(Guid.Parse(playlistResult.Id), result.UserId, itemIds);
            var addedItems = persistedItems.Length;
            if (addedItems == 0)
            {
                syncResult.PlaylistsFailed++;
                RememberUnmarkedReplacement(playlistResult.Id, result.UserId);
                ClearUnmarkedReplacements(result.UserId);
                return;
            }

            var exposure = PreparePublicationReceipt(result.UserId, Guid.Parse(playlistResult.Id), persistedItems, publication);

            // CreateReplacementAsync returns only a verified new identity.
            if (!await MarkReplacementAsync(playlistResult.Id, result.UserId, cancellationToken).ConfigureAwait(false))
            {
                // Keep the incumbent until replacement ownership is durable. Only
                // the returned, owner-verified replacement may be rolled back.
                syncResult.PlaylistsFailed++;
                return;
            }

            PersistReplacementMark(result.UserId, Guid.Parse(playlistResult.Id));
            var cleanup = new ReplacementCleanupGuard(Guid.Parse(playlistResult.Id), EnsureCreationRecovery().Get(result.UserId)!.Id);
            CommitPublicationExposure(result.UserId, exposure);

            if (!FinishPublishedReplacement(result.UserId, cleanup, legacyCleanupIds, syncResult, cancellationToken))
            {
                return;
            }

            _pluginLog.LogDebug(
                LogCategory,
                $"Created playlist '{playlistName}' for user '{result.UserName}' with {cleanup.ItemCount} items.",
                _logger);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            syncResult.PlaylistsFailed++;
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to sync playlist for user '{result.UserName}'.",
                ex,
                _logger);
        }
    }

    private bool FinishPublishedReplacement(Guid owner, ReplacementCleanupGuard cleanup, IReadOnlySet<Guid> legacyCleanupIds, PlaylistSyncResult sync, CancellationToken cancellationToken)
    {
        if (!CanReconcileUncertainCreation(owner, cancellationToken: cancellationToken))
        {
            sync.PlaylistsFailed++;
            return false;
        }

        RemoveUserPlaylistsCore(owner, new CleanupPolicy(cleanup.PlaylistId, LegacyDeletionIds: legacyCleanupIds, Replacement: cleanup, ConfirmedDeletion: () => sync.OldPlaylistsRemoved++), cancellationToken);
        if (cleanup.ItemCount == 0)
        {
            return false;
        }

        sync.PlaylistsCreated++;
        sync.TotalItemsAdded += cleanup.ItemCount;
        return true;
    }

    private bool PrepareExposurePublication(Guid owner, PlaylistSyncResult sync, CancellationToken cancellationToken)
    {
        if (_exposureHistory is null)
        {
            return true;
        }

        if (ResumeExposurePublication(owner, sync, cancellationToken))
        {
            return false;
        }

        _exposureHistory.EnsureReady(owner);
        return true;
    }

    private RecommendationResult SelectPublication(RecommendationResult result)
    {
        if (_exposureHistory is null || result.PlaylistCandidates is null)
        {
            return result;
        }

        var pool = result.PlaylistCandidates.Where(item => ScoringHelper.IsContentEligible(item.ScoringFeatures)).DistinctBy(item => item.ItemId).ToArray();
        var items = pool.ToDictionary(item => item.ItemId);
        var scores = pool.Select(item => (PublicationItem(item), item.Score, item.Reason, item.ReasonKey, item.RelatedItemName)).ToList();
        var penalties = _exposureHistory.CapturePenalties(result.UserId, pool.Select(item => new PlaylistExposureHistory.Title(item.ItemId, item.TmdbId, item.ItemType == "Series")).ToArray());
        var supported = pool.Where(item => ScoringHelper.HasCoherentContentSupport(item.ScoringFeatures)).Select(item => item.ItemId).ToHashSet();
        var tasteLanes = supported.ToDictionary(id => id, id => items[id].ScoringFeatures?.ContentTasteKey ?? id);
        var retained = pool.Where(item => item.ScoringFeatures?.ContentTasteKey is not null && item.ScoringFeatures.ContentFitSupport is >= .05 and < .5)
            .Select(item => item.ItemId).ToHashSet();
        var selected = DiversityReranker.ApplyDiversityWithMetadata(
            scores,
            result.Recommendations.Count,
            new DiversityReranker.SelectionMetadata(result.PlaylistSelectionSeed, supported, tasteLanes, result.PlaylistTargetSeriesShare, retained, item => items[item.Id].TitleMetadata, penalties));
        return PublicationSelection(result, selected.Select(item => items[item.Item.Id]), pool);
    }

    private static RecommendedItem[] DeliveryCandidates(RecommendationResult publication)
        => publication.Recommendations.Concat(publication.PlaylistCandidates ?? [])
            .Where(item => ScoringHelper.IsContentEligible(item.ScoringFeatures)).DistinctBy(item => item.ItemId)
            .Take(EngineConstants.MaximumRankingTraceCandidates).ToArray();

    private static BaseItem PublicationItem(RecommendedItem item)
        => item.ItemType == "Series"
            ? new Series { Id = item.ItemId, Genres = item.Genres.ToArray(), ProductionYear = item.Year }
            : new Movie { Id = item.ItemId, Genres = item.Genres.ToArray(), ProductionYear = item.Year };

    private static RecommendationResult PublicationSelection(RecommendationResult original, IEnumerable<RecommendedItem> selected, IReadOnlyList<RecommendedItem> pool)
    {
        var recommendations = selected.ToArray();
        var ids = recommendations.Select(item => item.ItemId).ToHashSet();
        return new RecommendationResult
        {
            UserId = original.UserId, UserName = original.UserName, GeneratedAt = original.GeneratedAt,
            ScoringStrategy = original.ScoringStrategy, ScoringStrategyKey = original.ScoringStrategyKey, Cohort = original.Cohort,
            Recommendations = new System.Collections.ObjectModel.Collection<RecommendedItem>(recommendations), PlaylistCandidates = pool,
            PlaylistTargetSeriesShare = original.PlaylistTargetSeriesShare, PlaylistSelectionSeed = original.PlaylistSelectionSeed,
            TrainingContrasts = new System.Collections.ObjectModel.Collection<RecommendedItem>(pool.Where(item => !ids.Contains(item.ItemId)).Take(EngineConstants.RandomNegativeSamplesPerUser).ToArray())
        };
    }

    private PlaylistExposureHistory.Publication CapturePublication(Guid owner, Guid playlist, Guid[] persistedItems, RecommendationResult plan)
    {
        if (plan.UserId != owner)
        {
            throw new IOException("Publication prediction inputs do not belong to the verified owner.");
        }

        var titles = CaptureExposureTitles(persistedItems, _libraryManager, _virtualItems);
        var pool = plan.PlaylistCandidates ?? plan.Recommendations.ToArray();
        var predictions = pool.DistinctBy(item => item.ItemId).ToDictionary(item => item.ItemId);
        var actual = PublicationSelection(plan, titles.Select(title => predictions.GetValueOrDefault(title.LibraryId)).OfType<RecommendedItem>(), pool);
        return new PlaylistExposureHistory.Publication(playlist, _exposureHistory!.Clock.GetUtcNow().UtcDateTime, titles, persistedItems, actual);
    }

    private PlaylistExposureHistory.Publication? PreparePublicationReceipt(Guid owner, Guid playlist, Guid[] persistedItems, RecommendationResult plan)
    {
        if (_exposureHistory is null)
        {
            return null;
        }

        var exposure = CapturePublication(owner, playlist, persistedItems, plan);
        var journal = EnsureCreationRecovery();
        return journal.RecordExposure(owner, journal.Get(owner)!.Id, exposure).Exposure;
    }

    private void CommitPublicationExposure(Guid owner, PlaylistExposureHistory.Publication? exposure)
    {
        if (exposure is null)
        {
            return;
        }

        _exposureHistory!.ReplayPublished(owner, exposure);
        var journal = EnsureCreationRecovery();
        journal.RecordExposureCommitted(owner, journal.Get(owner)!.Id);
    }

    private bool ResumeExposurePublication(Guid owner, PlaylistSyncResult sync, CancellationToken cancellationToken)
    {
        var journal = EnsureCreationRecovery();
        var attempt = journal.Get(owner);
        if (attempt is not { Marked: true, ExposureRequired: true })
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var receipt = attempt.Exposure ?? RecoverExposureReceipt(attempt);
        if (attempt.Exposure is null)
        {
            receipt = journal.RecordExposure(owner, attempt.Id, receipt).Exposure!;
        }

        // The durable receipt describes the original publication, not later edits.
        // Current membership must never prevent that history from committing.
        _exposureHistory!.ReplayPublished(owner, receipt);
        if (!attempt.ExposureCommitted)
        {
            journal.RecordExposureCommitted(owner, attempt.Id);
        }

        var item = _libraryManager.GetItemById(receipt.Playlist);
        var retainedReplacement = item is not null && HasCreationProof(receipt.Playlist, owner, item) && HasManagedOwner(item, owner);
        if (retainedReplacement)
        {
            // This is readiness only; journal completion can block and change membership.
            ReadCurrentReplacementItems(receipt.Playlist, owner);
        }

        var legacyCleanupIds = attempt.BeforeIds.Where(id => journal.AllowsLegacyDeletion(owner, id)).ToHashSet();
        if (!CanReconcileUncertainCreation(owner, cancellationToken: cancellationToken))
        {
            sync.PlaylistsFailed++;
            return true;
        }

        if (!retainedReplacement)
        {
            return false;
        }

        var cleanup = new ReplacementCleanupGuard(receipt.Playlist, attempt.Id);
        RemoveUserPlaylistsCore(owner, new CleanupPolicy(receipt.Playlist, LegacyDeletionIds: legacyCleanupIds, Replacement: cleanup, ConfirmedDeletion: () => sync.OldPlaylistsRemoved++), cancellationToken);
        if (cleanup.ItemCount == 0)
        {
            // The old receipt remains committed, but an empty/reidentified replacement
            // cannot supersede the incumbent. A later sync may create a new replacement.
            return true;
        }

        sync.PlaylistsCreated++;
        sync.TotalItemsAdded += cleanup.ItemCount;
        return true;
    }

    private PlaylistExposureHistory.Publication RecoverExposureReceipt(PlaylistCreationJournal.Attempt attempt)
    {
        if (attempt.ReturnedId is not { } id || _libraryManager.GetItemById(id) is not MediaBrowser.Controller.Playlists.Playlist playlist
            || !HasCreationProof(id, attempt.Owner, playlist) || !HasManagedOwner(playlist, attempt.Owner) || playlist.DateCreated <= DateTime.UnixEpoch)
        {
            throw new IOException("Marked playlist exposure has no dated owner-verified receipt; another creation is deferred.");
        }

        return PlaylistPublicationProof.Read(playlist, attempt.Owner)
            ?? throw new IOException("Marked playlist has no original publication membership; current manual links cannot supply it.");
    }

    private void PersistReplacementMark(Guid owner, Guid replacement)
    {
        var journal = EnsureCreationRecovery();
        var attempt = journal.Get(owner) ?? throw new IOException("The marked replacement has no durable creation attempt.");
        try
        {
            journal.RecordMarked(owner, attempt.Id);
        }
        catch
        {
            _unmarkedReplacements.TryAdd(replacement, owner);
            throw;
        }

        ((ICollection<KeyValuePair<Guid, Guid>>)_unmarkedReplacements).Remove(new(replacement, owner));
    }

    /// <summary>
    ///     Removes stale playlists for disabled users that had no fresh results (e.g. excluded from
    ///     generation), so no outdated recommendation playlist survives from previous runs.
    /// </summary>
    /// <param name="disabledUserIds">The ids of all disabled users.</param>
    /// <param name="handledDisabledUserIds">Accumulator of already-processed disabled user ids.</param>
    /// <param name="syncResult">The running sync counters (updated in place).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private void RemoveStalePlaylistsForDisabledUsers(
        HashSet<Guid> disabledUserIds,
        HashSet<Guid> handledDisabledUserIds,
        PlaylistSyncResult syncResult,
        CancellationToken cancellationToken)
    {
        foreach (var disabledUserId in disabledUserIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!handledDisabledUserIds.Add(disabledUserId))
            {
                continue;
            }

            try
            {
                using var lease = _ownerOperations.TryEnter(disabledUserId);
                if (lease is null)
                {
                    continue;
                }

                syncResult.OldPlaylistsRemoved += RemoveUserPlaylists(disabledUserId, cancellationToken, onlyIfDisabled: true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                _pluginLog.LogWarning(
                    LogCategory,
                    $"Failed to remove stale playlists for disabled user {disabledUserId}.",
                    ex,
                    _logger);
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> RemoveAllRecommendationPlaylistsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var recoveryCancellation = new RecoveryCancellationScope(_recoveryCancellation, cancellationToken);
        using var mutation = RecoveryDirectory is { } root ? Plugin.Instance?.EnterDataMutation(Path.Join(root, ".playlist-operation")) : null;
        await EnsureCreationRecoveryAsync(cancellationToken).ConfigureAwait(false);
        var totalRemoved = 0;
        var users = _userManager.GetUsers().ToList();
        foreach (var receipt in _unmarkedReplacements.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var lease = await _ownerOperations.EnterAsync(receipt.Value, cancellationToken).ConfigureAwait(false);
            if (ClearUnmarkedReplacement(receipt).Deleted)
            {
                totalRemoved++;
            }
        }

        _pluginLog.LogInfo(
            LogCategory,
            $"Removing all recommendation playlists for {users.Count} users...",
            _logger);

        foreach (var user in users)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var lease = await _ownerOperations.EnterAsync(user.Id, cancellationToken).ConfigureAwait(false);
                var removed = RemoveUserPlaylists(user.Id, cancellationToken, removeAll: true);
                totalRemoved += removed;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                _pluginLog.LogWarning(
                    LogCategory,
                    $"Failed to remove playlists for user '{user.Username}'.",
                    ex,
                    _logger);
            }
        }

        totalRemoved += RemoveIdentifiedInactivePlaylists(users.Select(user => user.Id).ToHashSet(), [], cancellationToken, removeAll: true);

        _pluginLog.LogInfo(
            LogCategory,
            $"Removed {totalRemoved} recommendation playlists.",
            _logger);

        return totalRemoved;
    }

    /// <summary>Uninstall-only native removal; a name never authorizes deletion and changed identities/paths stop cleanup.</summary>
    /// <param name="cancellationToken">Bounded uninstall owner-lifecycle wait.</param>
    /// <returns>Confirmed removed native playlists.</returns>
    internal async Task<int> RemoveVerifiedForUninstallAsync(CancellationToken cancellationToken)
        => (await RemoveVerifiedForUninstallWithRetentionAsync(cancellationToken).ConfigureAwait(false)).Removed;

    internal async Task<(int Removed, IReadOnlySet<Guid>? RetainedOwners)> RemoveVerifiedForUninstallWithRetentionAsync(CancellationToken cancellationToken)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Playlist], Recursive = true, GroupByPresentationUniqueKey = false })
            ?? throw new IOException("Native uninstall playlist inventory is unavailable.");
        var removed = 0;
        var removedIds = new HashSet<Guid>();
        var retainedOwners = new HashSet<Guid>();
        foreach (var owner in items.OfType<MediaBrowser.Controller.Playlists.Playlist>().GroupBy(playlist => playlist.OwnerUserId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (owner.Key == Guid.Empty)
            {
                continue;
            }

            using var lease = await _ownerOperations.EnterAsync(owner.Key, cancellationToken).ConfigureAwait(false);
            removed += owner.DistinctBy(playlist => playlist.Id).Count(playlist => RemoveUninstallCandidate(playlist, owner.Key, removedIds, retainedOwners, cancellationToken));
        }

        return (removed, RetainedRecoveryOwnersForUninstall(items, removedIds, retainedOwners));
    }

    private bool RemoveUninstallCandidate(MediaBrowser.Controller.Playlists.Playlist playlist, Guid owner, HashSet<Guid> removed, HashSet<Guid> retained, CancellationToken cancellationToken)
    {
        try
        {
            if (!TryRemoveVerifiedForUninstall(playlist, owner, cancellationToken))
            {
                if (HasManagedOwner(playlist, owner))
                {
                    retained.Add(owner);
                }

                return false;
            }

            removed.Add(playlist.Id);
            if (File.Exists(playlist.Path) || Directory.Exists(playlist.Path))
            {
                retained.Add(owner);
            }

            return true;
        }
        catch (Exception exception) when (!exception.IsFatal() && exception is not OperationCanceledException)
        {
            retained.Add(owner);
            _pluginLog.LogWarning(LogCategory, "Uninstall playlist provenance or path is unavailable; that playlist is retained.", exception, _logger);
            return false;
        }
    }

    private HashSet<Guid>? RetainedRecoveryOwnersForUninstall(IReadOnlyList<BaseItem> inventory, HashSet<Guid> removed, HashSet<Guid> retained)
    {
        try
        {
            var directory = RecoveryDirectory ?? (Plugin.Instance?.DataFolderPath is { } root ? Path.Join(root, "jellyfin-helper-playlist-recovery") : null);
            if (directory is null)
            {
                return retained;
            }

            var pending = (_creationJournal ?? new PlaylistCreationJournal(directory)).Pending();
            foreach (var attempt in pending)
            {
                var survivors = inventory.OfType<MediaBrowser.Controller.Playlists.Playlist>().Where(playlist => !removed.Contains(playlist.Id));
                if (survivors.Any(playlist => playlist.Id == attempt.ReturnedId
                    || (!attempt.ReturnedId.HasValue && playlist.OwnerUserId == attempt.Owner && !attempt.BeforeIds.Contains(playlist.Id))))
                {
                    retained.Add(attempt.Owner);
                }
            }

            return retained;
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            _pluginLog.LogWarning(LogCategory, "Uninstall recovery inventory is unavailable; all original playlist evidence is retained.", exception, _logger);
            return null;
        }
    }

    private bool TryRemoveVerifiedForUninstall(MediaBrowser.Controller.Playlists.Playlist playlist, Guid owner, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HasManagedOwner(playlist, owner) || !Guid.TryParseExact(playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey), "N", out var attempt) || attempt == Guid.Empty)
        {
            return false;
        }

        var proof = playlist.ProviderIds.GetValueOrDefault(PlaylistPublicationProof.ProviderKey);
        if (proof is not null)
        {
            PlaylistPublicationProof.Read(playlist, owner);
        }

        var id = playlist.Id;
        var path = playlist.Path;
        bool Guard()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var safePath = IsSafeUninstallPlaylistPath(path, owner);
            return safePath && id != Guid.Empty && ReferenceEquals(_libraryManager.GetItemById(id), playlist) && playlist.Id == id
                && HasManagedOwner(playlist, owner) && playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey) == attempt.ToString("N")
                && playlist.ProviderIds.GetValueOrDefault(PlaylistPublicationProof.ProviderKey) == proof && playlist.Path == path;
        }

        return TryRemovePlaylistCore(playlist, owner, Guard, removeOrphanedFolder: false);
    }

    private bool IsSafeUninstallPlaylistPath(string? path, Guid owner)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true; // No file location: native DB removal has no media target.
        }

        var root = (_playlistManager.GetPlaylistsFolder(owner) ?? _playlistManager.GetPlaylistsFolder())?.Path;
        return root is not null && PluginDataManifest.IsUnder(path, root) && PluginDataManifest.HasNoReparseParents(path, root)
            && IsExclusiveUninstallPlaylistLocation(path, root);
    }

    private static bool IsExclusiveUninstallPlaylistLocation(string path, string root)
    {
        if (Directory.Exists(path))
        {
            return ContainsOnlyPlaylistArtifacts(path);
        }

        var parent = Path.GetDirectoryName(path)!;
        return PluginDataManifest.IsUnder(parent, root) && (!Directory.Exists(parent) || ContainsOnlyPlaylistArtifacts(parent));
    }

    private static bool ContainsOnlyPlaylistArtifacts(string directory)
        // Native folder deletion is recursive too; mixed folders must remain intact.
        => Directory.EnumerateFileSystemEntries(directory).All(path => File.Exists(path)
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && UninstallPlaylistArtifacts.Contains(Path.GetFileName(path)));

    /// <summary>
    ///     Builds the playlist name with the user's display name so each user gets a uniquely named playlist on disk.
    /// </summary>
    /// <param name="userName">The user's display name.</param>
    /// <returns>The full playlist name.</returns>
    internal static string BuildPlaylistName(string userName)
    {
        return PlaylistNamePrefix + " for " + (string.IsNullOrWhiteSpace(userName) ? "you" : userName);
    }

    /// <summary>
    ///     Returns true when the Jellyfin user is disabled. Disabled users are treated as if they do not
    ///     exist: no recommendations are generated and their playlists are removed.
    /// </summary>
    /// <param name="user">The Jellyfin user entity.</param>
    /// <returns><c>true</c> when the user carries the IsDisabled permission.</returns>
    private static bool IsDisabled(Jellyfin.Database.Implementations.Entities.User user) =>
        user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled);

    /// <summary>
    ///     Resolves every result against the live user record, even when an earlier roster was available.
    ///     A resolved disabled user is routed through disabled-user cleanup, a resolved enabled
    ///     user returns true for syncing, and a missing/failed lookup returns false to skip.
    /// </summary>
    private bool IsVerifiedEnabledUser(
        RecommendationResult result,
        HashSet<Guid> handledDisabledUserIds,
        PlaylistSyncResult syncResult,
        CancellationToken cancellationToken)
    {
        try
        {
            var user = _userManager.GetUserById(result.UserId);
            if (user is null)
            {
                _pluginLog.LogDebug(
                    LogCategory,
                    $"Skipping playlist creation for unknown user '{result.UserName}' - user lookup returned null.",
                    _logger);
                return false;
            }

            if (IsDisabled(user))
            {
                SyncDisabledUserPlaylist(result, syncResult, handledDisabledUserIds, cancellationToken);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Skipping playlist creation for user '{result.UserName}' - user lookup failed.",
                ex,
                _logger);
            return false;
        }
    }

    /// <summary>
    ///     Collects the ids of all disabled users. Never throws for non-cancellation failures: a user-list
    ///     failure degrades to null (roster unavailable) so callers resolve each result via GetUserById.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The disabled user ids, or null when the roster is unavailable.</returns>
    /// <param name="liveUserIds">The complete known roster, or null when enumeration was unavailable.</param>
    private HashSet<Guid>? GetDisabledUserIds(CancellationToken cancellationToken, out HashSet<Guid>? liveUserIds)
    {
        liveUserIds = null;
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var users = _userManager.GetUsers();
            if (users is null)
            {
                _pluginLog.LogWarning(
                    LogCategory,
                    "Failed to list disabled users - user roster unavailable, verifying each user individually.",
                    logger: _logger);
                return null;
            }

            var roster = users.Select(user => (user.Id, Disabled: IsDisabled(user))).ToArray();
            liveUserIds = roster.Select(user => user.Id).ToHashSet();
            return roster.Where(user => user.Disabled).Select(user => user.Id).ToHashSet();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(
                LogCategory,
                "Failed to list disabled users - user roster unavailable, verifying each user individually.",
                ex,
                _logger);
            return null;
        }
    }

    /// <summary>
    ///     Resolves recommendation item IDs into playable playlist item IDs. Jellyfin's IPlaylistManager expands container items (Series, Seasons) into all their child episodes when added to a playlist.
    /// </summary>
    /// <param name="recommendations">The score-ranked recommendations to resolve.</param>
    /// <param name="maxItems">Maximum number of playable items to collect.</param>
    /// <returns>An array of playable item IDs suitable for playlist creation.</returns>
    internal Guid[] ResolvePlaylistItemIds(IEnumerable<RecommendedItem> recommendations, int maxItems)
        => ResolvePlaylistItemIds(recommendations, maxItems, null, null, null, CancellationToken.None);

    private Guid[] ResolvePlaylistItemIds(
        IEnumerable<RecommendedItem> recommendations,
        int maxItems,
        Jellyfin.Database.Implementations.Entities.User? user,
        LibraryRootScope? scope,
        List<(Guid Resolved, Guid Original)>? originatingItems,
        CancellationToken cancellationToken)
        => ResolvePlaylistItemIds(recommendations, maxItems, user, scope, originatingItems, null, cancellationToken);

    private Guid[] ResolvePlaylistItemIds(
        IEnumerable<RecommendedItem> recommendations,
        int maxItems,
        Jellyfin.Database.Implementations.Entities.User? user,
        LibraryRootScope? scope,
        List<(Guid Resolved, Guid Original)>? originatingItems,
        HashSet<Guid>? alreadyResolved,
        CancellationToken cancellationToken)
    {
        var resolvedIds = new List<Guid>();
        var uniqueIds = alreadyResolved?.ToHashSet() ?? [];
        var uniqueOrigins = new HashSet<Guid>();
        var skippedCount = 0;
        var snapshot = recommendations.ToArray();
        var verifyLive = VerifyLiveDelivery;
        var permitted = user is not null && verifyLive
            ? LibraryUserAccess.GetAllowedIds(_libraryManager, user, snapshot.Select(item => item.ItemId).Distinct().ToArray())
            : null;
        var sequenceMovies = new Lazy<MovieSequenceSnapshot>(() => LoadSequenceMovies(user!, scope, cancellationToken));

        foreach (var rec in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resolvedIds.Count >= maxItems)
            {
                break;
            }

            if (permitted?.Contains(rec.ItemId) == false)
            {
                skippedCount++;
                continue;
            }

            var resolved = ResolvePlaylistItem(rec, new DeliveryContext(user, scope, verifyLive, sequenceMovies), cancellationToken);
            if (resolved.HasValue && originatingItems is not null && alreadyResolved?.Contains(resolved.Value) != true && uniqueOrigins.Add(rec.ItemId))
            {
                originatingItems.Add((resolved.Value, rec.ItemId));
            }

            if (resolved.HasValue && uniqueIds.Add(resolved.Value))
            {
                resolvedIds.Add(resolved.Value);
            }
            else
            {
                skippedCount++;
            }
        }

        if (skippedCount > 0)
        {
            _pluginLog.LogInfo(
                LogCategory,
                $"Skipped {skippedCount} unresolvable items during playlist resolution. Resolved {resolvedIds.Count}/{maxItems} items.",
                _logger);
        }

        return resolvedIds.ToArray();
    }

    private Guid? ResolvePlaylistItem(RecommendedItem recommendation, DeliveryContext context, CancellationToken cancellationToken)
    {
        var live = context.VerifyLive ? _libraryManager.GetItemById(recommendation.ItemId) : null;
        if (context.VerifyLive && (live is null || !IsEligibleAtDelivery(live, context.User, context.Scope)))
        {
            return null;
        }

        if (string.Equals(recommendation.ItemType, "Series", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveFirstEpisodeForSeries(recommendation.ItemId, context.User, context.Scope, cancellationToken);
        }

        return live is Movie movie ? ResolveMovieAtDelivery(movie, context) : recommendation.ItemId;
    }

    private Guid? ResolveMovieAtDelivery(Movie movie, DeliveryContext context)
    {
        if (context.User is null || _userDataManager is null || !TmdbLibraryMapper.TryGetTmdbId(movie, out var movieId)
            || !MovieSequencePolicy.IsKnownMovieId(movieId))
        {
            return movie.Id;
        }

        var sequence = context.SequenceMovies.Value;
        var required = MovieSequencePolicy.RequiredMovie(movieId, sequence.CollectionIds.GetValueOrDefault(movie.Id), sequence.Completed);
        return required == movieId ? movie.Id : sequence.Unseen.GetValueOrDefault(required)?.Id;
    }

    /// <summary>
    ///     Finds the first episode of a series by querying the library for all episodes belonging to the given series ID, then sorting by season and episode index in memory.
    /// </summary>
    /// <param name="seriesId">The Jellyfin series item ID.</param>
    /// <param name="user">Current user policy and playback owner.</param>
    /// <param name="scope">Captured current excluded-library roots.</param>
    /// <param name="cancellationToken">Cancellation checked before resolution.</param>
    /// <returns>The ID of the first permitted unseen episode, or null if none remains.</returns>
    private Guid? ResolveFirstEpisodeForSeries(Guid seriesId, Jellyfin.Database.Implementations.Entities.User? user, LibraryRootScope? scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var query = user is null ? new InternalItemsQuery() : LibraryUserAccess.CreateQuery(_libraryManager, user);
        query.IncludeItemTypes = [BaseItemKind.Episode];
        query.AncestorIds = [seriesId];
        query.IsFolder = false;

        var episodes = _libraryManager.GetItemList(query);

        // Native delivery requires a numbered regular episode. The legacy
        // unverified resolver keeps its compatibility ordering for old providers.
        var first = episodes
            .OfType<Episode>()
            .Where(e =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (!VerifyLiveDelivery || (e.ParentIndexNumber is > 0 && e.IndexNumber is > 0)) && IsEligibleAtDelivery(e, user, scope);
            })
            .OrderBy(e => e.ParentIndexNumber.GetValueOrDefault() <= 0 ? 1 : 0) // Deprioritize season 0 / specials
            .ThenBy(e => e.ParentIndexNumber.GetValueOrDefault() <= 0 ? int.MaxValue : e.ParentIndexNumber!.Value)
            .ThenBy(e => e.IndexNumber ?? int.MaxValue)
            .FirstOrDefault();

        return first?.Id;
    }

    private bool IsEligibleAtDelivery(BaseItem item, Jellyfin.Database.Implementations.Entities.User? user, LibraryRootScope? scope)
        => IsAccessibleMediaAtDelivery(item, user, scope) && (user is null || _userDataManager is null
            || IsUnseenUserData(_userDataManager.GetUserData(user, item)));

    private static bool IsUnseenUserData(UserItemData? data)
        => data is { Played: false, PlayCount: <= 0, PlaybackPositionTicks: <= 0, IsFavorite: false }
            && !(data.Rating is > 0 && double.IsFinite(data.Rating.Value));

    private Guid[] RecheckResolvedItemsAtCreation(Guid[] itemIds, Jellyfin.Database.Implementations.Entities.User owner, List<(Guid Resolved, Guid Original)> originatingItems, CancellationToken cancellationToken)
    {
        var excluded = CleanupConfigHelper.ParseCommaSeparated(_configService?.GetConfiguration().ExcludedLibraries ?? string.Empty);
        var scope = excluded.Count > 0 ? LibraryPathResolver.GetLibraryRootScope(_libraryManager, excluded) : null;
        var origins = originatingItems.Count > 0 ? originatingItems.ToArray() : itemIds.Select(id => (Resolved: id, Original: id)).ToArray();
        var permitted = LibraryUserAccess.GetAllowedIds(_libraryManager, owner, origins.SelectMany(origin => new[] { origin.Resolved, origin.Original }).Distinct().ToArray());
        var sequence = new Lazy<MovieSequenceSnapshot>(() => LoadSequenceMovies(owner, scope, cancellationToken));
        var context = new DeliveryContext(owner, scope, true, sequence);
        var verified = new List<(Guid Resolved, Guid Original)>();
        var seenOrigins = new HashSet<Guid>();
        foreach (var origin in origins)
        {
            var resolved = RecheckDeliveryItem(origin.Resolved, origin.Original, context, permitted, cancellationToken);
            if (resolved is { } id && seenOrigins.Add(origin.Original))
            {
                verified.Add((id, origin.Original));
            }
        }

        originatingItems.Clear();
        originatingItems.AddRange(verified);
        return verified.Select(origin => origin.Resolved).Distinct().ToArray();
    }

    private Guid[] RecheckPublicationDelivery(Guid[] items, Jellyfin.Database.Implementations.Entities.User owner, List<(Guid Resolved, Guid Original)> origins, RecommendationResult publication, CancellationToken cancellationToken)
    {
        var maximum = publication.Recommendations.Count;
        var verified = RecheckResolvedItemsAtCreation(items, owner, origins, cancellationToken).Take(maximum).ToArray();
        if (publication.PlaylistCandidates is null || verified.Length >= maximum)
        {
            // Legacy results carry no extra alternatives. Do not requery rejected
            // originals or advance episode/sequence state without a publication pool.
            return verified;
        }

        var excluded = CleanupConfigHelper.ParseCommaSeparated(_configService?.GetConfiguration().ExcludedLibraries ?? string.Empty);
        var scope = excluded.Count > 0 ? LibraryPathResolver.GetLibraryRootScope(_libraryManager, excluded) : null;
        var additionalOrigins = new List<(Guid Resolved, Guid Original)>();
        var knownOrigins = origins.Select(origin => origin.Original).ToHashSet();
        var backfill = ResolvePlaylistItemIds(DeliveryCandidates(publication).Where(candidate => !knownOrigins.Contains(candidate.ItemId)), maximum - verified.Length, owner, scope, additionalOrigins, verified.ToHashSet(), cancellationToken);
        foreach (var origin in additionalOrigins.Where(origin => knownOrigins.Add(origin.Original)))
        {
            origins.Add(origin);
        }

        // Valid reranked picks keep their slots; every added alternative passed the
        // same current library, parental, virtual-media and playback checks.
        return verified.Concat(backfill).Distinct().Take(maximum).ToArray();
    }

    private Guid? RecheckDeliveryItem(Guid id, Guid originalId, DeliveryContext context, HashSet<Guid> permitted, CancellationToken cancellationToken)
    {
        var owner = context.User!;
        var scope = context.Scope;
        cancellationToken.ThrowIfCancellationRequested();
        if (!permitted.Contains(originalId))
        {
            return null;
        }

        var original = _libraryManager.GetItemById(originalId);
        if (original is Movie originalMovie)
        {
            return IsEligibleAtDelivery(originalMovie, owner, scope) ? ResolveMovieAtDelivery(originalMovie, context) : null;
        }

        if (!permitted.Contains(id) || _libraryManager.GetItemById(id) is not { } item || !IsEligibleAtDelivery(item, owner, scope))
        {
            return original is Series && IsAccessibleMediaAtDelivery(original, owner, scope)
                ? ResolveFirstEpisodeForSeries(originalId, owner, scope, cancellationToken)
                : (Guid?)null;
        }

        return item is Movie movie ? ResolveMovieAtDelivery(movie, context) : id;
    }

    private bool IsAccessibleMediaAtDelivery(BaseItem item, Jellyfin.Database.Implementations.Entities.User? user, LibraryRootScope? scope)
    {
        if (item.IsVirtualItem || string.IsNullOrEmpty(item.Path) || _virtualItems?.IsVirtual(item) == true
            || (scope is not null && !LibraryPathResolver.IsAllowed(item.Path, scope)))
        {
            return false;
        }

        if (user is null)
        {
            return true;
        }

        if (user.MaxParentalRatingScore is { } maximum && item.InheritedParentalRatingValue > maximum)
        {
            return false;
        }

        return item.InheritedParentalRatingValue.HasValue || item.IsParentalAllowed(user, skipAllowedTagsCheck: false);
    }

    private MovieSequenceSnapshot LoadSequenceMovies(
        Jellyfin.Database.Implementations.Entities.User user,
        LibraryRootScope? scope,
        CancellationToken cancellationToken)
    {
        var query = LibraryUserAccess.CreateQuery(_libraryManager, user);
        query.IncludeItemTypes = [BaseItemKind.Movie];
        var movies = _libraryManager.GetItemList(query);
        var unseen = new Dictionary<int, Movie>();
        var completed = new HashSet<int>();
        var engaged = new HashSet<int>();
        foreach (var movie in movies.OfType<Movie>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TmdbLibraryMapper.TryGetTmdbId(movie, out var id) || !MovieSequencePolicy.IsKnownMovieId(id) || !IsAccessibleMediaAtDelivery(movie, user, scope))
            {
                continue;
            }

            var data = _userDataManager!.GetUserData(user, movie);
            if (data is not null && !IsUnseenUserData(data))
            {
                engaged.Add(id);
            }

            if (data?.Played == true)
            {
                completed.Add(id);
            }
            else if (IsUnseenUserData(data))
            {
                unseen.TryAdd(id, movie);
            }
        }

        foreach (var id in engaged)
        {
            unseen.Remove(id);
        }

        var collectionIds = movies.OfType<Movie>().DistinctBy(movie => movie.Id).ToDictionary(movie => movie.Id, movie => ContentAffinityResolver.ResolveTmdbCollectionId(movie));
        try
        {
            var collectionsQuery = LibraryUserAccess.CreateQuery(_libraryManager, user);
            collectionsQuery.IncludeItemTypes = [BaseItemKind.BoxSet];
            var collections = _libraryManager.GetItemList(collectionsQuery).OfType<BoxSet>();
            collectionIds = CollectionMembershipResolver.CollectionIds(movies.OfType<Movie>(), collections, _linkedChildren is null ? null : id => _linkedChildren.GetLinkedChildrenIds(id, (int)LinkedChildType.Manual));
        }
        catch (Exception exception) when (!exception.IsFatal() && exception is not OperationCanceledException)
        {
            _pluginLog.LogDebug(LogCategory, "Collection membership is unavailable for movie delivery; retaining only directly corroborated identities.", _logger);
        }

        return new MovieSequenceSnapshot(unseen, completed, collectionIds);
    }

    /// <summary>
    ///     Finds and removes all recommendation playlists owned by the specified user. Identifies managed playlists by the PlaylistNamePrefix prefix.
    /// </summary>
    /// <param name="userId">The user ID whose playlists to remove.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of playlists removed.</returns>
    /// <param name="onlyIfDisabled">Rechecks live inactivity for disabled-user sweeps only.</param>
    /// <param name="removeAll">True only for explicit remove-all, retaining the existing legacy-name policy.</param>
    private int RemoveUserPlaylists(Guid userId, CancellationToken cancellationToken, bool onlyIfDisabled = false, bool removeAll = false)
    {
        return RemoveUserPlaylistsExcept(userId, excludePlaylistId: null, cancellationToken, onlyIfDisabled, removeAll: removeAll);
    }

    /// <summary>
    ///     Finds and removes recommendation playlists, optionally excluding one.
    ///     ILibraryManager.DeleteItem is synchronous; no async overload exists.
    /// </summary>
    private int RemoveUserPlaylistsExcept(
        Guid userId,
        string? excludePlaylistId,
        CancellationToken cancellationToken,
        bool onlyIfDisabled = false,
        IReadOnlySet<Guid>? legacyDeletionIds = null,
        bool removeAll = false)
        => RemoveUserPlaylistsCore(userId, new CleanupPolicy(ParseExcludedPlaylistId(excludePlaylistId), onlyIfDisabled, legacyDeletionIds, removeAll), cancellationToken);

    private int RemoveUserPlaylistsCore(Guid userId, CleanupPolicy policy, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = _userManager.GetUserById(userId);
        if (user is null || (policy.OnlyIfDisabled && !IsDisabled(user)))
        {
            return 0;
        }

        if (!CanReconcileUncertainCreation(userId, abandonExposure: policy.RemoveAll, cancellationToken: cancellationToken))
        {
            return 0;
        }

        var expectedName = BuildPlaylistName(user.Username);

        // Load ALL playlists visible to this user without SearchTerm filtering.
        var existingPlaylists = _libraryManager.GetItemList(
            new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Playlist],
                User = user
            });

        Func<bool>? canDelete = policy.Replacement is { } replacement ? () => CheckReplacementAtCleanup(userId, replacement) : null;
        if (canDelete?.Invoke() == false)
        {
            return 0;
        }

        return RemoveMatchingPlaylists(existingPlaylists, userId, expectedName, policy, canDelete, cancellationToken);
    }

    private int RemoveMatchingPlaylists(IReadOnlyList<BaseItem> existingPlaylists, Guid userId, string expectedName, CleanupPolicy policy, Func<bool>? canDelete, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var snapshot in existingPlaylists)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var playlist = ResolveCurrentPlaylistForCleanup(snapshot);
            if (playlist is null || !IsUserManagedPlaylist(playlist, userId, expectedName, policy.LegacyDeletionIds, policy.RemoveAll))
            {
                continue;
            }

            // Skip the just-created replacement playlist
            if (policy.ExcludedPlaylist.HasValue && playlist.Id == policy.ExcludedPlaylist.Value)
            {
                continue;
            }

            if (policy.OnlyIfDisabled && !IsCurrentlyDisabled(userId))
            {
                break;
            }

            if (TryRemovePlaylistCore(playlist, userId, canDelete))
            {
                removed++;
                policy.ConfirmedDeletion?.Invoke();
            }

            if (policy.Replacement?.ItemCount == 0)
            {
                break;
            }
        }

        return removed;
    }

    private BaseItem? ResolveCurrentPlaylistForCleanup(BaseItem snapshot)
    {
        // Jellyfin's repository query deserializes copies; mutation guards must bind the current cached instance.
        var current = snapshot.Id == Guid.Empty ? snapshot : _libraryManager.GetItemById(snapshot.Id) ?? snapshot;
        return current.Id == snapshot.Id && (snapshot is not MediaBrowser.Controller.Playlists.Playlist || current is MediaBrowser.Controller.Playlists.Playlist)
            ? current
            : null;
    }

    private bool CheckReplacementAtCleanup(Guid owner, ReplacementCleanupGuard guard)
    {
        guard.ItemCount = 0;
        if (_libraryManager.GetItemById(guard.PlaylistId) is not MediaBrowser.Controller.Playlists.Playlist playlist
            || playlist.Id != guard.PlaylistId || !HasManagedOwner(playlist, owner) || playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey) != guard.AttemptId.ToString("N"))
        {
            return false;
        }

        var nativeLinks = playlist.LinkedChildren;
        var entries = ReadReplacementMembership(playlist);
        // Membership belongs only to the exact item observed before that read. A
        // reused ID or a new instance with copied markers cannot borrow the observation.
        var current = _libraryManager.GetItemById(guard.PlaylistId);
        if (!ReferenceEquals(current, playlist) || playlist.Id != guard.PlaylistId || !ReferenceEquals(nativeLinks, playlist.LinkedChildren) || !HasManagedOwner(playlist, owner)
            || playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey) != guard.AttemptId.ToString("N"))
        {
            return false;
        }

        guard.ItemCount = entries.Length;
        return guard.ItemCount > 0;
    }

    private bool IsUserManagedPlaylist(BaseItem item, Guid userId, string expectedName, IReadOnlySet<Guid>? legacyDeletionIds, bool removeAll)
        => !IsPreservedPlaylist(item) && !(item is MediaBrowser.Controller.Playlists.Playlist owned && owned.OwnerUserId != Guid.Empty && owned.OwnerUserId != userId)
            && (HasManagedOwner(item, userId) || (IsManagedPlaylistName(item, expectedName)
                && (removeAll || ((legacyDeletionIds is null || legacyDeletionIds.Contains(item.Id))
                    && EnsureCreationRecovery().AllowsLegacyDeletion(userId, item.Id)))));

    private static Guid? ParseExcludedPlaylistId(string? playlistId)
        => Guid.TryParse(playlistId, out var id) ? id : null;

    private bool IsCurrentlyDisabled(Guid userId)
    {
        var owner = _userManager.GetUserById(userId);
        return owner is not null && IsDisabled(owner);
    }

    private Jellyfin.Database.Implementations.Entities.User? GetEnabledOwner(Guid userId)
    {
        var owner = _userManager.GetUserById(userId);
        return owner is not null && !IsDisabled(owner) ? owner : null;
    }

    private async Task<bool> MarkManagedPlaylistAsync(string playlistId, Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            if (!Guid.TryParse(playlistId, out var id) || _libraryManager.GetItemById(id) is not MediaBrowser.Controller.Playlists.Playlist playlist
                || playlist.OwnerUserId != userId || !HasCreationProof(id, userId, playlist))
            {
                return false;
            }

            var parent = _playlistManager.GetPlaylistsFolder(userId) ?? _playlistManager.GetPlaylistsFolder();
            if (parent is null)
            {
                return false;
            }

            var attempt = EnsureCreationRecovery().Get(userId)!;
            var previousOwner = playlist.ProviderIds.GetValueOrDefault(ManagedOwnerProviderKey);
            var previousAttempt = playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey);
            var previousPublication = playlist.ProviderIds.GetValueOrDefault(PlaylistPublicationProof.ProviderKey);
            var saved = false;
            try
            {
                playlist.ProviderIds[ManagedOwnerProviderKey] = userId.ToString("N");
                playlist.ProviderIds[CreationAttemptProviderKey] = attempt.Id.ToString("N");
                if (attempt.Exposure is { } publication)
                {
                    playlist.ProviderIds[PlaylistPublicationProof.ProviderKey] = PlaylistPublicationProof.Capture(userId, attempt.Id, publication);
                }

                await _libraryManager.UpdateItemAsync(playlist, parent, ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                saved = true;
                return true;
            }
            finally
            {
                if (!saved)
                {
                    RestoreProviderId(playlist, ManagedOwnerProviderKey, previousOwner);
                    RestoreProviderId(playlist, CreationAttemptProviderKey, previousAttempt);
                    RestoreProviderId(playlist, PlaylistPublicationProof.ProviderKey, previousPublication);
                }
            }
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            _pluginLog.LogWarning(LogCategory, "Could not persist the recommendation playlist's ownership marker.", ex, _logger);
            return false;
        }
    }

    private async Task<bool> MarkReplacementAsync(string playlistId, Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            if (await MarkManagedPlaylistAsync(playlistId, userId, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            RememberUnmarkedReplacement(playlistId, userId);
            ClearUnmarkedReplacements(userId);
            throw;
        }

        RememberUnmarkedReplacement(playlistId, userId);
        ClearUnmarkedReplacements(userId);
        return false;
    }

    private void RememberUnmarkedReplacement(string playlistId, Guid userId)
    {
        if (Guid.TryParse(playlistId, out var id))
        {
            _unmarkedReplacements.TryAdd(id, userId);
        }
    }

    private bool ClearUnmarkedReplacements(Guid userId)
    {
        var cleared = true;
        foreach (var receipt in _unmarkedReplacements.Where(pair => pair.Value == userId).ToArray())
        {
            cleared &= ClearUnmarkedReplacement(receipt).Cleared;
        }

        return cleared;
    }

    private (bool Cleared, bool Deleted) ClearUnmarkedReplacement(KeyValuePair<Guid, Guid> receipt)
    {
        try
        {
            if (!_unmarkedReplacements.TryGetValue(receipt.Key, out var currentOwner) || currentOwner != receipt.Value)
            {
                return (true, false);
            }

            var item = _libraryManager.GetItemById(receipt.Key);
            var owned = item is MediaBrowser.Controller.Playlists.Playlist playlist && playlist.OwnerUserId == receipt.Value;
            if (owned && !HasCreationProof(receipt.Key, receipt.Value, item))
            {
                // Restored IDs without an attempt marker, or a different current
                // object reusing the ID, are ambiguous. Never delete by owner/name.
                return (false, false);
            }

            if (owned && !TryRemovePlaylist(item!, receipt.Value))
            {
                return (false, false);
            }

            if (!owned && HasRetainedCreation(receipt.Key, receipt.Value))
            {
                return (false, false);
            }

            // Absent or differently owned IDs never authorize deletion. Conditional
            // removal cannot discard a concurrent receipt for another owner.
            ((ICollection<KeyValuePair<Guid, Guid>>)_unmarkedReplacements).Remove(receipt);
            _creationProofs.TryRemove(receipt.Key, out _);
            return (true, owned);
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            _pluginLog.LogWarning(LogCategory, "Unmarked replacement cleanup is unavailable; its receipt and the incumbent remain retained.", ex, _logger);
            return (false, false);
        }
    }

    private bool HasRetainedCreation(Guid id, Guid owner)
    {
        if (!_creationProofs.TryGetValue(id, out var proof))
        {
            return false;
        }

        var root = (_playlistManager.GetPlaylistsFolder(owner) ?? _playlistManager.GetPlaylistsFolder())?.Path;
        return ReferenceEquals(_libraryManager.GetItemById(id), proof.Item)
            || HasNativePlaylistDefinition(proof.Path, proof.NativeRoot, proof.MusicFileLocation)
            || HasNativePlaylistDefinition(proof.Item.Path, proof.NativeRoot, proof.MusicFileLocation)
            || HasNativePlaylistDefinition(proof.Item.Path, root, AllowsMusicPlaylistFile(proof.Item));
    }

    private void ClearInactiveUnmarkedReplacements(HashSet<Guid> liveUsers, HashSet<Guid> disabledUsers, CancellationToken cancellationToken)
    {
        foreach (var receipt in _unmarkedReplacements.Where(pair => !liveUsers.Contains(pair.Value) || disabledUsers.Contains(pair.Value)).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var lease = _ownerOperations.TryEnter(receipt.Value);
            if (lease is null || !IsVerifiedInactiveOwner(receipt.Value))
            {
                continue;
            }

            ClearUnmarkedReplacement(receipt);
        }
    }

    private bool CanCreateReplacement(Guid userId, CancellationToken cancellationToken)
    {
        if (!ClearUnmarkedReplacements(userId))
        {
            return false;
        }

        return CanReconcileUncertainCreation(userId, cancellationToken: cancellationToken);
    }

    private bool CanReconcileUncertainCreation(Guid userId, bool abandonExposure = false, CancellationToken cancellationToken = default)
    {
        if (!_uncertainCreations.TryGetValue(userId, out var before))
        {
            return true;
        }

        try
        {
            var current = GetOwnedPlaylistIds(userId);
            var returned = EnsureCreationRecovery().Get(userId)?.ReturnedId;
            if (current.Any(id => !before.Contains(id) && returned != id && !IsPreservedOwnedId(id, userId)))
            {
                // The host threw before returning an ID. A newly observed owned item
                // may also be a concurrent manual playlist; a name is not provenance.
                // Preserve both it and the incumbent, and bound further creates until
                // reconciliation confirms that no unknown new owned item remains.
                _pluginLog.LogWarning(LogCategory, "A failed playlist creation left unresolved owned items; preserving them and deferring another replacement.", logger: _logger);
                return false;
            }

            return CompleteCreationAttempt(userId, before, current, abandonExposure, cancellationToken);
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            _pluginLog.LogWarning(LogCategory, "Failed playlist creation cannot yet be reconciled; preserving the incumbent.", ex, _logger);
            return false;
        }
    }

    private bool IsPreservedOwnedId(Guid id, Guid owner)
        => _libraryManager.GetItemById(id) is MediaBrowser.Controller.Playlists.Playlist playlist && playlist.OwnerUserId == owner && IsPreservedPlaylist(playlist);

    private bool HasCreationProof(Guid id, Guid owner, BaseItem? item = null)
    {
        var attempt = EnsureCreationRecovery().Get(owner);
        item ??= _libraryManager.GetItemById(id);
        return attempt?.ReturnedId == id && item is MediaBrowser.Controller.Playlists.Playlist playlist && playlist.OwnerUserId == owner
            && (playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey) == attempt.Id.ToString("N")
                || (_creationProofs.TryGetValue(id, out var proof) && proof.Attempt == attempt.Id && ReferenceEquals(proof.Item, item)));
    }

    private static void RestoreProviderId(BaseItem item, string key, string? previous)
    {
        if (previous is null)
        {
            item.ProviderIds.Remove(key);
        }
        else
        {
            item.ProviderIds[key] = previous;
        }
    }

    private Guid[] ReadPersistedReplacementItems(Guid id, Guid owner, IReadOnlyCollection<Guid> requested)
    {
        var entries = ReadCurrentReplacementItems(id, owner);
        var expected = requested.ToHashSet();
        if (entries.Length > expected.Count || entries.Distinct().Count() != entries.Length || entries.Any(entry => !expected.Contains(entry)))
        {
            throw new IOException("The returned playlist contains entries not established by this creation attempt.");
        }

        return entries;
    }

    private Guid[] ReadCurrentReplacementItems(Guid id, Guid owner)
    {
        if (_libraryManager.GetItemById(id) is not MediaBrowser.Controller.Playlists.Playlist playlist || playlist.OwnerUserId != owner || !HasCreationProof(id, owner, playlist))
        {
            throw new IOException("The returned playlist no longer matches its creation receipt.");
        }

        return ReadReplacementMembership(playlist);
    }

    private Guid[] ReadReplacementMembership(MediaBrowser.Controller.Playlists.Playlist playlist)
    {
        var entries = _linkedChildren is null
            ? playlist.LinkedChildren.Where(child => child.Type == LinkedChildType.Manual && child.ItemId.HasValue).Select(child => child.ItemId.GetValueOrDefault()).ToArray()
            : _linkedChildren.GetLinkedChildrenIds(playlist.Id, (int)LinkedChildType.Manual) ?? throw new IOException("Persisted playlist entries are unavailable.");
        if (entries.Count > 4096 || entries.Contains(Guid.Empty))
        {
            throw new IOException("Current playlist entries exceed their bounded identity inventory.");
        }

        return entries.ToArray();
    }

    internal static PlaylistExposureHistory.Title[] CaptureExposureTitles(IEnumerable<Guid> items, ILibraryManager library, VirtualItemDetector? virtualItems)
    {
        var titles = new List<PlaylistExposureHistory.Title>();
        foreach (var id in items.Distinct())
        {
            var item = library.GetItemById(id);
            if (item is null || item.IsVirtualItem || string.IsNullOrEmpty(item.Path) || virtualItems?.IsVirtual(item) == true)
            {
                continue;
            }

            if (item is Episode episode)
            {
                item = episode.SeriesId != Guid.Empty ? library.GetItemById(episode.SeriesId) : null;
            }

            if (item is not (Movie or Series) || item.IsVirtualItem || string.IsNullOrEmpty(item.Path) || virtualItems?.IsVirtual(item) == true)
            {
                continue;
            }

            titles.Add(new(item.Id, TmdbLibraryMapper.TryGetTmdbId(item, out var provider) ? provider : 0, item is Series));
        }

        return titles.Distinct().ToArray();
    }

    internal static IReadOnlyList<PlaylistExposureHistory.Publication> RecoverExposures(Guid owner, IReadOnlyList<BaseItem> owned)
        => owned.OfType<MediaBrowser.Controller.Playlists.Playlist>().Where(playlist => HasManagedOwner(playlist, owner))
            .Select(playlist => PlaylistPublicationProof.Read(playlist, owner)).OfType<PlaylistExposureHistory.Publication>()
            .OrderByDescending(publication => publication.PublishedAtUtc).Take(64).ToArray();

    private void PruneInactiveExposures(IReadOnlySet<Guid> enabled)
    {
        try
        {
            _exposureHistory?.PruneInactive(enabled, owner => GetEnabledOwner(owner) is null);
        }
        catch (Exception exception) when (!exception.IsFatal() && exception is not OperationCanceledException)
        {
            _pluginLog.LogWarning(LogCategory, "Inactive playlist exposure cleanup deferred; existing history retained.", exception, _logger);
        }
    }

    private bool CompleteCreationAttempt(Guid owner, HashSet<Guid> before, HashSet<Guid> current, bool abandonExposure = false, CancellationToken cancellationToken = default)
    {
        // Durable completion and gate release must not be overtaken by a detached recovery import.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var released = RecoveryGateReleaseTask();
            if (_recoveryInitializationGate.TryEnter())
            {
                break;
            }

            RecoveryGateContended?.Invoke();
            released.WaitAsync(cancellationToken).GetAwaiter().GetResult();
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return CompleteCreationAttemptCore(owner, before, current, abandonExposure, cancellationToken);
        }
        finally
        {
            ReleaseRecoveryGate();
        }
    }

    private bool CompleteCreationAttemptCore(Guid owner, HashSet<Guid> before, HashSet<Guid> current, bool abandonExposure, CancellationToken cancellationToken)
    {
        var journal = EnsureCreationRecoveryCore();
        var attempt = journal.Get(owner);
        if (attempt?.ReturnedId is { } returned && !attempt.Marked && (current.Contains(returned) || HasRetainedCreation(returned, owner)) && !IsPreservedOwnedId(returned, owner))
        {
            return false;
        }

        // Clear the matching in-memory gate only after the same durable attempt
        // completed. A changed journal identity must leave that gate untouched.
        if (current.Any(id => !before.Contains(id) && !(attempt?.Marked == true && attempt.ReturnedId == id && HasCreationProof(id, owner)) && !IsPreservedOwnedId(id, owner)))
        {
            return false;
        }

        var inactive = abandonExposure || IsVerifiedInactiveOwner(owner);
        cancellationToken.ThrowIfCancellationRequested();
        var completed = (attempt is null || journal.Complete(owner, attempt.Id, inactive, cancellationToken))
            && ((ICollection<KeyValuePair<Guid, HashSet<Guid>>>)_uncertainCreations).Remove(new(owner, before));
        if (completed && attempt?.ReturnedId is { } completedId)
        {
            ((ICollection<KeyValuePair<Guid, Guid>>)_unmarkedReplacements).Remove(new(completedId, owner));
            _creationProofs.TryRemove(completedId, out _);
        }

        return completed;
    }

    private async Task<PlaylistCreationResult?> CreateReplacementAsync(PlaylistCreationRequest request, HashSet<Guid> before, List<(Guid Resolved, Guid Original)> origins, RecommendationResult publication, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = await EnsureCreationRecoveryAsync(cancellationToken).ConfigureAwait(false);
        var attempt = await journal.BeginAsync(request.UserId, before, _exposureHistory is not null, cancellationToken).ConfigureAwait(false);
        _uncertainCreations.TryAdd(request.UserId, before);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owner = GetEnabledOwner(request.UserId);
            if (owner is null)
            {
                throw new IOException("The playlist owner is unavailable after durable creation admission.");
            }

            if (!PrepareStableDelivery(request, attempt, journal, owner, origins, publication, cancellationToken))
            {
                if (!CanReconcileUncertainCreation(request.UserId, cancellationToken: cancellationToken))
                {
                    throw new IOException("Confirmed-empty creation could not be reconciled safely.");
                }

                return null;
            }

            var registration = await CreateWithRegistrationReceiptAsync(request, attempt, before).ConfigureAwait(false);
            var created = registration.Result;
            if (!Guid.TryParse(created.Id, out var id) || id == Guid.Empty || before.Contains(id))
            {
                throw new IOException("The host did not return a new playlist identity; the failed attempt must be reconciled.");
            }

            _unmarkedReplacements.TryAdd(id, request.UserId);
            if (registration.Registered is { } registered && registered.Item.Id == id)
            {
                // Captured from this host call's registration event, never from
                // a later lookup that might already refer to a reused manual ID.
                _creationProofs.TryAdd(id, registered);
            }

            journal.RecordReturned(request.UserId, attempt.Id, id);
            return created;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // Registration precedes metadata/entry persistence in Jellyfin. Never
            // retry an ID-less failed call without reconciling its ownership snapshot.
            _uncertainCreations.TryAdd(request.UserId, before);
            throw;
        }
    }

    private bool PrepareStableDelivery(PlaylistCreationRequest request, PlaylistCreationJournal.Attempt attempt, PlaylistCreationJournal journal, Jellyfin.Database.Implementations.Entities.User owner, List<(Guid Resolved, Guid Original)> origins, RecommendationResult publication, CancellationToken cancellationToken)
    {
        if (VerifyLiveDelivery)
        {
            request.ItemIdList = RecheckPublicationDelivery(request.ItemIdList.ToArray(), owner, origins, publication, cancellationToken);
        }

        for (var pass = 0; pass < MaximumDeliveryAdmissionPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.ItemIdList.Count == 0)
            {
                return false;
            }

            if (_exposureHistory is null)
            {
                return true;
            }

            var proposed = CapturePublication(request.UserId, attempt.Id, request.ItemIdList.ToArray(), publication);
            journal.CheckExposureSize(request.UserId, attempt.Id, proposed);
            if (!VerifyLiveDelivery)
            {
                return true;
            }

            owner = GetEnabledOwner(request.UserId) ?? throw new IOException("Playlist owner became unavailable during receipt admission.");
            var checkedItems = RecheckPublicationDelivery(request.ItemIdList.ToArray(), owner, origins, publication, cancellationToken);
            if (checkedItems.Length == 0)
            {
                request.ItemIdList = checkedItems;
                return false;
            }

            if (checkedItems.SequenceEqual(request.ItemIdList))
            {
                request.ItemIdList = checkedItems;
                return true;
            }

            request.ItemIdList = checkedItems;
        }

        throw new IOException("Playlist delivery changed throughout bounded receipt admission; incumbent retained.");
    }

    private async Task<(PlaylistCreationResult Result, CreationProof? Registered)> CreateWithRegistrationReceiptAsync(
        PlaylistCreationRequest request,
        PlaylistCreationJournal.Attempt attempt,
        HashSet<Guid> before)
    {
        CreationProof? registered = null;
        var previous = _creationExecution.Value;
        void OnRegistered(object? sender, ItemChangeEventArgs change)
        {
            if (_creationExecution.Value == attempt.Id && change.Item is MediaBrowser.Controller.Playlists.Playlist playlist
                && playlist.OwnerUserId == request.UserId && playlist.Name == request.Name && !before.Contains(playlist.Id))
            {
                var root = (_playlistManager.GetPlaylistsFolder(request.UserId) ?? _playlistManager.GetPlaylistsFolder())?.Path;
                Interlocked.CompareExchange(ref registered, new CreationProof(attempt.Id, playlist, playlist.Path, root, AllowsMusicPlaylistFile(playlist)), null);
            }
        }

        _creationExecution.Value = attempt.Id;
        _libraryManager.ItemAdded += OnRegistered;
        try
        {
            var result = await _playlistManager.CreatePlaylist(request).ConfigureAwait(false);
            return (result, registered);
        }
        finally
        {
            _libraryManager.ItemAdded -= OnRegistered;
            _creationExecution.Value = previous;
        }
    }

    private HashSet<Guid> GetOwnedPlaylistIds(Guid userId)
    {
        // GetPlaylists(userId) is a viewer-policy query in Jellyfin12.4, not an
        // ownership inventory. Hidden owned playlists must remain in both snapshots.
        IReadOnlyList<BaseItem>? playlists;
        if (_ownedPlaylists is { } loadOwned)
        {
            playlists = loadOwned(userId);
        }
        else
        {
            playlists = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Playlist],
                Recursive = true,
                GroupByPresentationUniqueKey = false
            });
        }

        if (playlists is null)
        {
            throw new IOException("Playlist ownership is unavailable.");
        }

        var ids = new HashSet<Guid>();
        foreach (var id in playlists.OfType<MediaBrowser.Controller.Playlists.Playlist>().Where(playlist => playlist.OwnerUserId == userId).Select(playlist => playlist.Id))
        {
            if (id == Guid.Empty)
            {
                throw new IOException("Playlist ownership contains an unresolved identity.");
            }

            ids.Add(id);
            if (ids.Count > 4096)
            {
                throw new IOException("The bounded playlist creation snapshot is full.");
            }
        }

        return ids;
    }

    private int RemoveIdentifiedInactivePlaylists(HashSet<Guid> liveUsers, HashSet<Guid> disabledUsers, CancellationToken cancellationToken, bool removeAll = false)
    {
        var removed = 0;
        try
        {
            var playlists = _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Playlist], Recursive = true });
            foreach (var group in playlists.OfType<MediaBrowser.Controller.Playlists.Playlist>().DistinctBy(item => item.Id).GroupBy(item => item.OwnerUserId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var lease = _ownerOperations.TryEnter(group.Key);
                if (lease is null)
                {
                    continue;
                }

                removed += RemoveEligibleOwnerPlaylists(group, liveUsers, disabledUsers, removeAll, cancellationToken);
            }
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            _pluginLog.LogWarning(LogCategory, "Could not inspect identified recommendation playlists for inactive owners.", ex, _logger);
        }

        return removed;
    }

    private int RemoveEligibleOwnerPlaylists(IEnumerable<MediaBrowser.Controller.Playlists.Playlist> playlists, HashSet<Guid> liveUsers, HashSet<Guid> disabledUsers, bool removeAll, CancellationToken cancellationToken)
    {
        var removed = 0;
        bool? reconciled = null;
        foreach (var snapshot in playlists)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owner = snapshot.OwnerUserId;
            if (ResolveCurrentPlaylistForCleanup(snapshot) is not MediaBrowser.Controller.Playlists.Playlist playlist || playlist.OwnerUserId != owner)
            {
                continue;
            }

            if (!HasManagedOwner(playlist, owner) || !(removeAll || !liveUsers.Contains(owner) || disabledUsers.Contains(owner))
                || !(removeAll || IsVerifiedInactiveOwner(owner)))
            {
                continue;
            }

            reconciled ??= CanReconcileUncertainCreation(owner, cancellationToken: cancellationToken);
            if (reconciled == true && TryRemovePlaylist(playlist, owner))
            {
                removed++;
            }
        }

        return removed;
    }

    private bool IsVerifiedInactiveOwner(Guid owner)
    {
        try
        {
            var user = _userManager.GetUserById(owner);
            return user is null || IsDisabled(user);
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            _pluginLog.LogDebug(LogCategory, "Playlist owner lookup unavailable; preserving that playlist.", _logger);
            return false;
        }
    }

    private static bool HasManagedOwner(BaseItem item, Guid owner)
        => !IsPreservedPlaylist(item) && owner != Guid.Empty && item is MediaBrowser.Controller.Playlists.Playlist playlist && playlist.OwnerUserId == owner
            && playlist.ProviderIds.TryGetValue(ManagedOwnerProviderKey, out var marker) && Guid.TryParse(marker, out var recordedOwner) && recordedOwner == owner;

    private static bool IsPreservedPlaylist(BaseItem item)
        => item.ProviderIds.TryGetValue(PreservedPlaylistProviderKey, out var marker) && marker == item.Id.ToString("N");

    /// <summary>
    ///     Returns true when the playlist name is one of ours: an exact match to , or that name plus a numeric dedupe suffix.
    /// </summary>
    /// <param name="playlist">The candidate playlist item.</param>
    /// <param name="expectedName">The managed playlist name for this user.</param>
    /// <returns><c>true</c> when the playlist is a managed one.</returns>
    private static bool IsManagedPlaylistName(BaseItem playlist, string expectedName)
    {
        // Match our managed playlists by exact name or exact name + numeric dedupe suffix (e.g. "🎬 Recommended for Alice1").
        return playlist.Name is not null
            && (
                string.Equals(playlist.Name, expectedName, StringComparison.Ordinal)
                || (
                    playlist.Name.StartsWith(expectedName, StringComparison.Ordinal)
                    && playlist.Name.Length > expectedName.Length
                    && playlist.Name[expectedName.Length..].All(char.IsDigit)
                )
            );
    }

    /// <summary>
    ///     Deletes a single managed playlist resiliently, falling back to a DB-only delete plus best-effort folder removal when the file-location delete throws.
    /// </summary>
    /// <param name="playlist">The playlist to remove.</param>
    /// <param name="userId">The owning user id (for logging).</param>
    /// <returns><c>true</c> when removal succeeds without leaving a native definition that can restore the playlist.</returns>
    private bool TryRemovePlaylist(BaseItem playlist, Guid userId)
        => TryRemovePlaylistCore(playlist, userId, null);

    private bool TryRemovePlaylistCore(BaseItem playlist, Guid userId, Func<bool>? canDelete, bool removeOrphanedFolder = true)
    {
        var fileDeletionGuard = CaptureFileDeletionGuard(playlist, userId);
        if (canDelete?.Invoke() == false)
        {
            return false;
        }

        var fileDeletionAuthorized = false;
        try
        {
            fileDeletionAuthorized = fileDeletionGuard.Registered();
            if (canDelete?.Invoke() == false)
            {
                return false;
            }

            fileDeletionAuthorized = fileDeletionAuthorized && fileDeletionGuard.Registered();
            if (!fileDeletionGuard.Eligible())
            {
                return false;
            }

            if (removeOrphanedFolder && !fileDeletionAuthorized && fileDeletionGuard.NativeDefinitionRetained())
            {
                LogRetainedPlaylistFolder(playlist);
                return false;
            }

            if (!fileDeletionGuard.Eligible())
            {
                return false;
            }

            _libraryManager.DeleteItem(playlist, new DeleteOptions { DeleteFileLocation = fileDeletionAuthorized });
            if (!fileDeletionAuthorized)
            {
                LogRetainedPlaylistFolder(playlist);
            }

            if (removeOrphanedFolder && fileDeletionGuard.NativeDefinitionRetained())
            {
                LogRetainedPlaylistFolder(playlist);
                return false;
            }

            _pluginLog.LogDebug(
                LogCategory,
                $"Removed old playlist '{playlist.Name}' (ID: {playlist.Id}) for user {userId}.",
                _logger);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            return TryRemovePlaylistFallback(playlist, userId, canDelete, removeOrphanedFolder, fileDeletionGuard, fileDeletionAuthorized, ex);
        }
    }

    private bool TryRemovePlaylistFallback(BaseItem playlist, Guid userId, Func<bool>? canDelete, bool removeOrphanedFolder, PlaylistDeletionGuard fileDeletionGuard, bool fileDeletionAuthorized, Exception exception)
    {
        if (canDelete?.Invoke() == false)
        {
            return false;
        }

        var fellBack = false;
        try
        {
            if (!fileDeletionGuard.Eligible())
            {
                return false;
            }

            _libraryManager.DeleteItem(playlist, new DeleteOptions { DeleteFileLocation = false });
            fellBack = true;
            if (removeOrphanedFolder && fileDeletionAuthorized && canDelete?.Invoke() != false && fileDeletionGuard.AfterDbRemoval())
            {
                RemoveOrphanedPlaylistFolder(playlist, fileDeletionGuard.AfterDbRemoval);
            }
        }
        catch (Exception inner) when (!inner.IsFatal() && inner is not OperationCanceledException)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Fallback delete for playlist '{playlist.Name}' (ID: {playlist.Id}) partially failed.",
                inner,
                _logger);
        }

        if (fellBack)
        {
            if (removeOrphanedFolder && fileDeletionGuard.NativeDefinitionRetained())
            {
                LogRetainedPlaylistFolder(playlist);
                return false;
            }

            _pluginLog.LogInfo(
                LogCategory,
                $"Removed old playlist '{playlist.Name}' (ID: {playlist.Id}) via DB-item fallback (file location was not deletable).",
                _logger);
            return true;
        }

        _pluginLog.LogWarning(
            LogCategory,
            $"Failed to remove playlist '{playlist.Name}' (ID: {playlist.Id}) for user {userId}.",
            exception,
            _logger);
        return false;
    }

    private bool AllowsMusicPlaylistFile(BaseItem item)
    {
        var types = _libraryManager.GetCollectionFolders(item)?.OfType<IHasCollectionType>().Select(folder => folder.CollectionType).ToArray();
        return types is null || types.Length == 0 || types.Any(type => type is null or CollectionType.music);
    }

    private static bool HasNativePlaylistDefinition(string? path, string? root, bool musicFileLocation = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (Directory.Exists(path))
        {
            // Jellyfin 12.4 resolves direct native children and tagged folders even without XML.
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            return name.Contains("[playlist]", StringComparison.OrdinalIgnoreCase)
                || (root is not null && string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)), Path.TrimEndingDirectorySeparator(root), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                || Directory.EnumerateFiles(path).Any(file => file.EndsWith("playlist.xml", StringComparison.OrdinalIgnoreCase));
        }

        return File.Exists(path) && (path.EndsWith("playlist.xml", StringComparison.OrdinalIgnoreCase)
            || (musicFileLocation && MediaBrowser.Controller.Playlists.Playlist.SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)));
    }

    private PlaylistDeletionGuard CaptureFileDeletionGuard(BaseItem playlist, Guid owner)
    {
        var id = playlist.Id;
        var path = playlist.Path;
        var marker = playlist.ProviderIds.GetValueOrDefault(ManagedOwnerProviderKey);
        var attempt = playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey);
        var proof = playlist.ProviderIds.GetValueOrDefault(PlaylistPublicationProof.ProviderKey);
        var receipt = _creationProofs.GetValueOrDefault(id);
        var capturedOwner = (playlist as MediaBrowser.Controller.Playlists.Playlist)?.OwnerUserId;
        var nativeRoot = (_playlistManager.GetPlaylistsFolder(owner) ?? _playlistManager.GetPlaylistsFolder())?.Path;
        var musicFileLocation = AllowsMusicPlaylistFile(playlist);
        bool Eligible()
        {
            var current = _libraryManager.GetItemById(id);
            return playlist.Id == id && (current is null || ReferenceEquals(current, playlist))
                && (playlist as MediaBrowser.Controller.Playlists.Playlist)?.OwnerUserId == capturedOwner
                && !IsPreservedPlaylist(playlist) && playlist.ProviderIds.GetValueOrDefault(ManagedOwnerProviderKey) == marker
                && playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey) == attempt
                && playlist.ProviderIds.GetValueOrDefault(PlaylistPublicationProof.ProviderKey) == proof;
        }

        bool Guard(bool allowRemovedItem)
        {
            if (id == Guid.Empty)
            {
                return false;
            }

            var current = _libraryManager.GetItemById(id);
            return (ReferenceEquals(current, playlist) || (allowRemovedItem && current is null))
                && IsSafeUninstallPlaylistPath(path, owner) && playlist.Id == id && playlist.Path == path
                && (HasManagedOwner(playlist, owner) || (receipt is not null && receipt.Path == path
                    && ReferenceEquals(receipt.Item, playlist) && HasCreationProof(id, owner, playlist)))
                && !IsPreservedPlaylist(playlist) && playlist.ProviderIds.GetValueOrDefault(ManagedOwnerProviderKey) == marker
                && playlist.ProviderIds.GetValueOrDefault(CreationAttemptProviderKey) == attempt
                && playlist.ProviderIds.GetValueOrDefault(PlaylistPublicationProof.ProviderKey) == proof;
        }

        // Only confirmed DB removal releases registration; captured ownership and current file safety remain mandatory.
        return new(Eligible, () => Guard(false), () => Guard(true), () => HasNativePlaylistDefinition(path, nativeRoot, musicFileLocation)
            || (receipt is not null && HasNativePlaylistDefinition(receipt.Path, receipt.NativeRoot, receipt.MusicFileLocation))
            || HasNativePlaylistDefinition(playlist.Path, nativeRoot, musicFileLocation)
            || HasNativePlaylistDefinition(playlist.Path, (_playlistManager.GetPlaylistsFolder(owner) ?? _playlistManager.GetPlaylistsFolder())?.Path, AllowsMusicPlaylistFile(playlist)));
    }

    private void RemoveOrphanedPlaylistFolder(BaseItem playlist, Func<bool> fileDeletionGuard)
    {
        var path = playlist.Path;
        if (Directory.Exists(path) && fileDeletionGuard() && playlist.Path == path)
        {
            Directory.Delete(path, recursive: true);
        }
        else
        {
            LogRetainedPlaylistFolder(playlist);
        }
    }

    private void LogRetainedPlaylistFolder(BaseItem playlist)
    {
        if (Directory.Exists(playlist.Path))
        {
            _pluginLog.LogWarning(LogCategory, "Skipped recursive delete of playlist folder: current exclusive ownership could not be verified.", logger: _logger);
        }
    }

    private sealed class ReplacementCleanupGuard(Guid playlistId, Guid attemptId)
    {
        internal Guid PlaylistId { get; } = playlistId;

        internal Guid AttemptId { get; } = attemptId;

        internal int ItemCount { get; set; }
    }

    private sealed class RecoveryCancellationScope : IDisposable
    {
        private readonly AsyncLocal<CancellationToken> _slot;
        private readonly CancellationToken _previous;

        internal RecoveryCancellationScope(AsyncLocal<CancellationToken> slot, CancellationToken token)
        {
            _slot = slot;
            _previous = slot.Value;
            slot.Value = token;
        }

        public void Dispose() => _slot.Value = _previous;
    }

    private sealed record CleanupPolicy(Guid? ExcludedPlaylist, bool OnlyIfDisabled = false, IReadOnlySet<Guid>? LegacyDeletionIds = null, bool RemoveAll = false, ReplacementCleanupGuard? Replacement = null, Action? ConfirmedDeletion = null);

    private sealed record MovieSequenceSnapshot(Dictionary<int, Movie> Unseen, HashSet<int> Completed, Dictionary<Guid, int> CollectionIds);

    private sealed record CreationProof(Guid Attempt, BaseItem Item, string? Path, string? NativeRoot = null, bool MusicFileLocation = true);

    private sealed record DeliveryContext(Jellyfin.Database.Implementations.Entities.User? User, LibraryRootScope? Scope, bool VerifyLive, Lazy<MovieSequenceSnapshot> SequenceMovies);

    private sealed record PlaylistDeletionGuard(Func<bool> Eligible, Func<bool> Registered, Func<bool> AfterDbRemoval, Func<bool> NativeDefinitionRetained);
}
