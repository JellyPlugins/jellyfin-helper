using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

using ConfirmedCompletionEvidence = (System.DateTime CompletedAtUtc, System.Guid Epoch, long Sequence);

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

/// <summary>
///     Recommendation engine orchestrator. Delegates to specialized components.
/// </summary>
public sealed class RecommendationEngine : IRecommendationEngine, IRecommendationTaskEngine, IDisposable
{
    // File name for the persisted batch-generation counter. Sits in the plugin data folder.
    private const string BatchGenerationFileName = "jellyfin-helper-batch-generation.txt";

    private const string LogCategory = "Recommendations";

    // Language affinity returns this when there is no stream data or no profile match; a reason anchor must exceed it to claim a language match.
    private const double NeutralLanguageAffinity = 0.5;

    private readonly ILibraryManager _libraryManager;
    private readonly ILinkedChildrenService? _linkedChildren;
    private readonly IPluginConfigurationService _configService;
    private readonly ILogger<RecommendationEngine> _logger;
    private readonly IPluginLogService _pluginLog;
    private readonly SimilarityComputer _similarityComputer;
    private readonly IScoringStrategy _strategy;
    private readonly IStrategySelector _strategySelector;
    private readonly IPerUserEnsembleRegistry _perUserRegistry;
    private readonly TrainingService _trainingService;
    private readonly IWatchHistoryService _watchHistoryService;
    private readonly IDiscoveryFeedbackStore _discoveryFeedbackStore;
    private readonly TitleMetadataCache? _titleMetadataCache;

    // Short-lived candidate-metadata cache (NOT a result cache): the expensive-to-rebuild library working set (candidate BaseItems, people/BoxSet lookups, episode counts).
    private readonly Lock _snapshotRefreshLock = new();

    // Stored as a single immutable snapshot to prevent concurrent readers from mixing data across batches.
    private volatile CandidateSnapshot? _cachedSnapshot;

    private static readonly TimeSpan CandidateSnapshotMaxAge = TimeSpan.FromMinutes(30);

    // Monotonic counter incremented once per GetAllRecommendations invocation. Snapshotted before the parallel scoring loop so every user in the same batch shares the same batchGeneration value, making the exploration seed deterministic per (user, batch) pair.
    private int _batchGeneration;

    // Monotonic publish-order counter, incremented before EVERY snapshot publish (batch or live-refresh).
    private long _publicationSequence;

    /// <summary>Initializes a new instance of the <see cref="RecommendationEngine" /> class.</summary>
    /// <param name="library">Library and watch-history inputs, with optional captured metadata.</param>
    /// <param name="scoring">Scoring and per-user model selection.</param>
    /// <param name="feedback">Configuration and observed training feedback.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger instance.</param>
    public RecommendationEngine(
        (IWatchHistoryService WatchHistory, ILibraryManager LibraryManager, ILinkedChildrenService? LinkedChildren, TitleMetadataCache? TitleMetadataCache) library,
        (IScoringStrategy Strategy, IStrategySelector Selector, IPerUserEnsembleRegistry Registry) scoring,
        (IPluginConfigurationService Configuration, IDiscoveryFeedbackStore DiscoveryFeedback) feedback,
        IPluginLogService pluginLog,
        ILogger<RecommendationEngine> logger)
    {
        _watchHistoryService = library.WatchHistory ?? throw new ArgumentNullException(nameof(library));
        _libraryManager = library.LibraryManager ?? throw new ArgumentNullException(nameof(library));
        _linkedChildren = library.LinkedChildren;
        _titleMetadataCache = library.TitleMetadataCache;
        _configService = feedback.Configuration ?? throw new ArgumentNullException(nameof(feedback));
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _strategy = scoring.Strategy ?? throw new ArgumentNullException(nameof(scoring));
        _strategySelector = scoring.Selector ?? throw new ArgumentNullException(nameof(scoring));
        _perUserRegistry = scoring.Registry ?? throw new ArgumentNullException(nameof(scoring));
        _discoveryFeedbackStore = feedback.DiscoveryFeedback ?? throw new ArgumentNullException(nameof(feedback));
        _similarityComputer = new SimilarityComputer(_libraryManager, _pluginLog, _logger);
        _trainingService = new TrainingService(_watchHistoryService, _discoveryFeedbackStore, _pluginLog, _logger);

        // Seed the batch counter from disk so the first post-reload batch does not reuse
        // the exploration seed the very first batch ever produced.
        _batchGeneration = LoadPersistedBatchGeneration();
    }

    /// <summary>Gets or initializes scheduled-only observed choice replay, never recommendation-time metadata.</summary>
    internal RecommendationChoiceHistory? ChoiceHistory
    {
        get => _trainingService.ChoiceHistory;
        init => _trainingService.ChoiceHistory = value;
    }

    /// <summary>Gets or initializes permanent scheduled-training alias bindings; inference never writes them.</summary>
    internal TrainingObservationIdentityStore? ObservationIdentities
    {
        get => _trainingService.ObservationIdentities;
        init => _trainingService.ObservationIdentities = value;
    }

    /// <summary>Gets the shared detector for plugin stubs and virtual library entries, configured by registration.</summary>
    internal VirtualItemDetector? VirtualItems { get; init; }

    /// <summary>Gets actual publication snapshots for scheduled feedback only; ordinary recommendation reads never access it.</summary>
    internal PlaylistExposureHistory? PublicationHistory { get; init; }

    /// <summary>Gets shared admission for new full-population computation; no candidate truncation or data deletion.</summary>
    internal ResourceBudget Resources { get; init; } = new();

    /// <summary>Gets optional process-local selection-input diagnostics, never historical precision storage.</summary>
    internal MetadataCoverage? Coverage { get; init; }

    /// <inheritdoc />
    public RecommendationResult? GetRecommendations(
        Guid userId,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Resources.RequireCapacity();
        maxResults = Math.Clamp(maxResults, 1, EngineConstants.MaxRecommendationsPerUserLimit);

        var userProfile = _watchHistoryService.GetUserWatchProfile(userId);
        if (userProfile is null)
        {
            // User not found in any watch profile - return null so the controller can 404.
            return null;
        }

        // Live requests get an exploration seed keyed to (userId, current UTC day). This keeps successive same-day requests deterministic without freezing exploration across days.
        var liveSeed = ComputeStableSeed(userId, DateOnly.FromDateTime(DateTime.UtcNow).DayNumber);
        var coverageSelections = new List<(IReadOnlyList<CandidateFeatures> Features, IScoringStrategy? Strategy)>();
        void ObserveSelection(RecommendationResult result, IScoringStrategy? scorer)
            => coverageSelections.Add((result.Recommendations.Select(item => item.ScoringFeatures).OfType<CandidateFeatures>().ToArray(), scorer));

        // Read once; library-scope changes invalidate immediately, while ordinary metadata refreshes
        // and additions remain bounded by CandidateSnapshotMaxAge.
        var snapshot = GetOrRefreshLiveSnapshot();

        if (!userProfile.WatchedItems.Any(w => w.HasMeaningfulInteraction()) && !HasOperatingUserPrior(userId))
        {
            // Cold-start: user exists but has no watch history - return popular/trending items, reusing the batch candidates to avoid redundant library queries.
            var communityPopularity = GetOrBuildCommunityPopularity(snapshot);
            var cold = GenerateColdStartRecommendations(
                new ColdStartUser(userId, userProfile.UserName, userProfile.MaxParentalRating, userProfile),
                maxResults,
                new ColdStartInputs(snapshot.Candidates, snapshot.ContentAffinityLookup, snapshot.CandidateBoxSetLookup, communityPopularity),
                selectionContext: new GenerationSelectionContext(liveSeed, ObserveSelection: ObserveSelection),
                cancellationToken: cancellationToken);
            RequireCurrentGeneration(snapshot);
            Coverage?.RecordLibrarySelections(coverageSelections);
            return cold;
        }

        var allProfiles = _watchHistoryService.GetAllUserWatchProfiles();

        // Live path always sees a valid published snapshot (batch or single-flight refresh above),
        // so the fall-back "load fresh" branches are unnecessary.
        var candidates = snapshot.Candidates;
        var seriesEpisodeCounts = snapshot.SeriesEpisodeCounts;
        var peopleLookup = snapshot.PeopleLookup;
        var boxSetLookup = snapshot.CandidateBoxSetLookup;
        var contentAffinityLookup = snapshot.ContentAffinityLookup;
        var alphaOffset = _strategySelector.GetAlphaOffset(userProfile.UserId);
        // Per-user model when the user has one; else the global ensemble (cold-start). The returned instance
        // is always an EnsembleScoringStrategy, so the alpha-offset fast path in ScoreCandidate still applies.
        var userStrategy = _perUserRegistry.GetScoringStrategyForUser(userProfile.UserId);
        // Live single-user path: no batch-scoped CollaborativeContext exists, so pass null and let GenerateForUser derive aggregates locally from precomputedUserSets (also null here).
        var generated = GenerateForUser(
            userProfile,
            new GenerationLibrary(candidates, peopleLookup, boxSetLookup, contentAffinityLookup, snapshot.GenreStudioIdf, seriesEpisodeCounts),
            new GenerationCollaboration(allProfiles, null, null, new CollectionSelectionContext(snapshot.Continuation, snapshot.BoxSetProviderIds)),
            new GenerationScoring(maxResults, userStrategy, alphaOffset, new GenerationSelectionContext(liveSeed, ObserveSelection: ObserveSelection)),
            ct: cancellationToken);
        RequireCurrentGeneration(snapshot);
        Coverage?.RecordLibrarySelections(coverageSelections);
        return generated;
    }

    /// <inheritdoc />
    public bool TrainStrategy(
        IReadOnlyList<RecommendationResult> previousResults,
        bool incremental = false,
        CancellationToken cancellationToken = default)
        => TrainStrategyCore(previousResults, incremental, null, cancellationToken);

    bool IRecommendationTaskEngine.TrainForTask(IReadOnlyList<RecommendationResult> previous, IProgress<double> progress, CancellationToken cancellationToken)
        => TrainStrategyCore(previous, true, progress, cancellationToken);

    private bool TrainStrategyCore(IReadOnlyList<RecommendationResult> previousResults, bool incremental, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previousResults);

        if (!UpdateDiscoveryWatchedStatus(cancellationToken))
        {
            // Preserve serving incumbents and retry next cycle. Do not fit any blend
            // against a known-incomplete requested/watched reconciliation this run.
            _pluginLog.LogInfo(LogCategory, "Training deferred: discovery watched-state reconciliation is incomplete; existing models retained.", _logger);
            return false;
        }

        // With no previous results there is nothing to train on, so return before the expensive library scan
        // below. TrainPerUser would reject the empty set anyway; exiting here avoids a full movie/series/episode
        // load on an initial or empty run. Per-user reconciliation (orphan pruning and idle retirement) is not
        // done here: it runs in RetireStalePerUserModels so it happens on every active run, not only when there
        // are cached results to train on.
        if (previousResults.Count == 0)
        {
            _pluginLog.LogInfo(LogCategory, "Training skipped - no previous recommendations available.", logger: _logger);
            return false;
        }

        previousResults = ResolvePublishedTrainingSources(previousResults);

        // Use live library data so training and inference share the same progression and rarity tables.
        // Load the library once here and reuse it for the IDF prior and the studio/tag/BoxSet maps, so the
        // rarity prior is built over the exact population the serve path scores (train/serve parity) and the
        // scoped content metadata is not queried again. An active exclusion scope also
        // captures global title identities only, to suppress formerly cached inputs.
        var trainingScope = GetCandidateLibraryScope();
        var (candidatesForTraining, seriesEpisodeCounts) = LoadCandidateItems(trainingScope, out var allMovies, out var allSeries);

        // Rarity prior built over the exact population the serve path scores (train/serve parity).
        // Training does not publish a snapshot, so this stays a local and is threaded straight into the trainer.
        // Training must resolve each watched item's studios/tags from the live library, identical to the
        // serve-time candidateLookup, or StudioMatch/TagSimilarity (and the ContentNearestNeighbor /
        // CollectionProgression signals that read the same metadata) differ between train and serve for any
        // watched item that was never previously recommended.
        var libraryItemMetadata = BuildTrainingLibraryMetadata(allMovies, allSeries);
        var genreStudioIdf = BuildGenreStudioIdfTable(
            candidatesForTraining,
            item => ResolveEffectiveGenres(item, CachedTitleMetadata(item)),
            item => libraryItemMetadata.ProducerMetadata?.GetValueOrDefault(item.Id));
        if (trainingScope.ExcludedNames.Count > 0 || VirtualItems is not null)
        {
            libraryItemMetadata = ScopeTrainingLibraryMetadata(libraryItemMetadata, allMovies.Concat(allSeries).ToArray(), trainingScope, cancellationToken);
            previousResults = TrainingService.ScopePreviousResults(previousResults, libraryItemMetadata.AllowedItemIds
                ?? throw new InvalidOperationException("Current training library scope is unavailable."));
        }

        // Train the global model (learned + neural + global blend) once, then a per-user learned model for
        // every user above the example threshold, warm-started from the global fit.
        TaskWorkProgress.Report(progress, 10);
        var trained = _trainingService.TrainPerUserWithProgress(_perUserRegistry, previousResults, seriesEpisodeCounts, incremental, genreStudioIdf, libraryItemMetadata, new(progress, cancellationToken));

        // Adjust learning speed based on cohort watch rates. Cohort A/B calibration stays global. It tunes
        // the shared sigmoid midpoint from aggregate cohort watch-rates, which would be meaningless per user.
        if (trained && previousResults.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApplyGlobalCohortFeedback(previousResults);
        }

        return trained;
    }

    private Training.LibraryItemMetadata ScopeTrainingLibraryMetadata(Training.LibraryItemMetadata metadata, IReadOnlyList<BaseItem> allowedItems, CandidateLibraryScope scope, CancellationToken cancellationToken)
    {
        var excludedItems = (_libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series], Recursive = true }) ?? [])
            .Where(item => item.IsVirtualItem || VirtualItems?.IsVirtual(item) == true
                || (scope.ExcludedNames.Count > 0 && !LibraryPathResolver.IsAllowed(item.Path, scope.Roots))).ToArray();
        var configuration = _configService.GetConfiguration();
        var excludedTitles = TitleProviderIdentity.ResolveTmdbKeys(excludedItems, _titleMetadataCache, configuration, cancellationToken);
        var titleKeysByItem = TitleProviderIdentity.ResolveTmdbKeysByItem(allowedItems, _titleMetadataCache, configuration, cancellationToken);
        var allowedTitles = titleKeysByItem.Values.ToHashSet();
        excludedTitles.ExceptWith(allowedTitles);
        return metadata with
        {
            AllowedItemIds = allowedItems.Select(item => item.Id).ToHashSet(),
            ExcludedItemIds = excludedItems.Select(item => item.Id).ToHashSet(),
            ExcludedTitleKeys = excludedTitles,
            AllowedTitleKeys = allowedTitles,
            TitleKeysByItemId = titleKeysByItem
        };
    }

    private IReadOnlyList<RecommendationResult> ResolvePublishedTrainingSources(IReadOnlyList<RecommendationResult> previous)
    {
        if (PublicationHistory is null || !_configService.GetConfiguration().SyncRecommendationsToPlaylist)
        {
            return previous;
        }

        var sources = new List<RecommendationResult>(previous.Count);
        foreach (var result in previous)
        {
            try
            {
                // The generic API pool is not the final, rotated playlist. Retain the
                // exact actually published prediction inputs without changing their scores.
                sources.Add(PublicationHistory.LastPublishedSelection(result.UserId) ?? WithoutPublicationInputs(result));
            }
            catch (Exception exception) when (!exception.IsFatal() && exception is not OperationCanceledException)
            {
                _pluginLog.LogWarning(LogCategory, $"Owner publication inputs unavailable; retaining other feedback without synthetic playlist outcomes. (HResult 0x{exception.HResult:X8})", null, _logger);
                sources.Add(WithoutPublicationInputs(result));
            }
        }

        return sources;
    }

    private static RecommendationResult WithoutPublicationInputs(RecommendationResult result)
        => new() { UserId = result.UserId, UserName = result.UserName, GeneratedAt = result.GeneratedAt };

    /// <inheritdoc />
    public int RetireStalePerUserModels()
    {
        // Reconcile per-user model files against the live user list first, so a model belonging to a removed
        // user is pruned rather than merely aged out. Both steps run here, independent of training, so they
        // happen on every active run even when there are no cached results to train on.
        _perUserRegistry.PruneOrphans([.. _watchHistoryService.GetAllUserIds()]);
        return _trainingService.RetireStaleModels(_perUserRegistry);
    }

    private bool HasOperatingUserPrior(Guid userId)
        => _perUserRegistry.GetScoringStrategyForUser(userId) is EnsembleScoringStrategy ensemble
            && ensemble.GetOperatingPrior()?.FeatureDerivationVersion == CandidateFeatures.CurrentFeatureDerivationVersion;

    private void ApplyGlobalCohortFeedback(IReadOnlyList<RecommendationResult> previousResults)
    {
        var ensemble = _perUserRegistry.GlobalEnsemble;

        // Fetched here rather than up front so a skipped or empty-results training run does not pay for a
        // profile build it never uses.
        var allProfiles = _watchHistoryService.GetAllUserWatchProfiles();
        var liveUsers = _watchHistoryService.GetAllUserIds().ToHashSet();
        var profiledUsers = allProfiles.Select(profile => profile.UserId).ToHashSet();
        if (liveUsers.Any(user => !profiledUsers.Contains(user)))
        {
            // An unavailable enabled profile cannot authorize a partial cohort
            // comparison after fitting; retain the current calibration instead.
            return;
        }

        allProfiles = new Collection<UserWatchProfile>(allProfiles.Where(profile => liveUsers.Contains(profile.UserId)).ToList());
        previousResults = TrainingService.ScopePreviousResultsByUser(previousResults, allProfiles);
        var watchedItemLookup = new Dictionary<Guid, HashSet<Guid>>(allProfiles.Count);
        foreach (var profile in allProfiles)
        {
            var watched = new HashSet<Guid>(
                profile.WatchedItems
                    .Where(w => w.HasPlaybackActivity() || w.IsFavorite)
                    .Select(w => w.ItemId));

            foreach (var w in profile.WatchedItems.Where(w => w.SeriesId.HasValue && (w.HasPlaybackActivity() || w.IsFavorite)))
            {
                watched.Add(w.SeriesId!.Value);
            }

            foreach (var favSeriesId in profile.FavoriteSeriesIds)
            {
                watched.Add(favSeriesId);
            }

            watchedItemLookup[profile.UserId] = watched;
        }

        ensemble.ApplyCohortFeedback(previousResults, watchedItemLookup);
    }

    /// <inheritdoc />
    public EnsembleDiagnostics? GetEnsembleDiagnostics() =>
        _strategy is EnsembleScoringStrategy ensemble ? ensemble.GetDiagnosticsSnapshot(CandidateFeatures.CurrentFeatureDerivationVersion) : null;

    /// <inheritdoc />
    public (EnsembleDiagnostics? Diagnostics, bool IsPerUser) GetUserEnsembleDiagnostics(Guid userId)
    {
        if (_strategy is not EnsembleScoringStrategy)
        {
            return (null, false);
        }

        var (diagnostics, isPerUser) = _perUserRegistry.GetUserModelDiagnostics(userId);
        diagnostics = diagnostics.ForCurrentInputs();
        return (diagnostics with { AlphaOffset = _strategySelector.GetAlphaOffset(userId, diagnostics) }, isPerUser);
    }

    /// <inheritdoc />
    public IReadOnlyList<RecommendationResult> GetAllRecommendations(
        int maxResultsPerUser = 20,
        CancellationToken cancellationToken = default)
        => GenerateRecommendationsCore(maxResultsPerUser, true, null, cancellationToken);

    IReadOnlyList<RecommendationResult> IRecommendationTaskEngine.GenerateForTask(int maximum, bool persistGeneration, IProgress<double> progress, CancellationToken cancellationToken)
        => GenerateRecommendationsCore(maximum, persistGeneration, progress, cancellationToken);

    private Collection<RecommendationResult> GenerateRecommendationsCore(int maxResultsPerUser, bool persistGeneration, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Resources.RequireCapacity();
        maxResultsPerUser = Math.Clamp(maxResultsPerUser, 1, EngineConstants.MaxRecommendationsPerUserLimit);

        // Bump the batch counter once per invocation and snapshot it so every user in this batch shares the same exploration seed context.
        var batchGeneration = persistGeneration ? Interlocked.Increment(ref _batchGeneration) : unchecked(Volatile.Read(ref _batchGeneration) + 1);
        if (persistGeneration)
        {
            PersistBatchGeneration(batchGeneration);
        }

        TaskWorkProgress.Report(progress, 5);

        // Freshness watermark for the stale-publish guard: read the publication sequence NOW, before the slow candidate build, so if a live-refresh publishes a newer snapshot while this batch assembles, TryPublishSnapshot can drop this write instead of clobbering the fresher one.
        var observedSequence = Interlocked.Read(ref _publicationSequence);

        var allProfiles = _watchHistoryService.GetAllUserWatchProfiles();
        var profiledUsers = allProfiles.Select(profile => profile.UserId).ToHashSet();
        var enabledUsers = (_watchHistoryService.GetAllUserIds() ?? throw new InvalidOperationException("The enabled user roster is unavailable; recommendation batch publication is deferred.")).ToHashSet();
        if (enabledUsers.Any(user => !profiledUsers.Contains(user)))
        {
            // Returning a partial batch would overwrite the last valid cache and
            // erase recommendations for an enabled user whose profile merely failed.
            throw new InvalidOperationException("An enabled user's watch profile is unavailable; recommendation batch publication is deferred.");
        }

        allProfiles = new Collection<UserWatchProfile>(allProfiles.Where(profile => enabledUsers.Contains(profile.UserId)).ToList());

        var libraryScope = GetCandidateLibraryScope();
        var (candidates, seriesEpisodeCounts) = LoadCandidateItems(libraryScope, out var allMovies, out _);
        var peopleLookup = _similarityComputer.BuildCandidatePeopleLookup(candidates);
        var boxSetProviderIds = new Dictionary<Guid, int>();
        var candidateBoxSetLookup = BuildCollectionLookup(candidates, out var collectionIds, out _, out var continuation, allMovies, boxSetProviderIds);
        var producerState = CaptureProviderLookup();
        var contentAffinityLookup = BuildCandidateContentAffinityLookup(candidates, collectionIds, producerState);

        // Refresh the library-wide genre/studio IDF rarity table once per batch (shared across users).
        // Kept as a local and handed to the snapshot ctor so the table travels atomically with the
        // candidate population it was built over, even if the stale-publish guard drops this write.
        var genreStudioIdf = BuildGenreStudioIdfTable(candidates, item => contentAffinityLookup.GetValueOrDefault(item.Id)?.EffectiveGenres ?? [], item => contentAffinityLookup.GetValueOrDefault(item.Id)?.TitleMetadata);

        // Pre-compute BoxSet membership for all candidates once (shared across users), avoiding
        // redundant parent-hierarchy traversals in ScoreCandidate / BuildWatchedBoxSetCounts.
        // Pre-compute all user watched-item sets ONCE for collaborative filtering (O(U²×M) -> O(U×M)).
        var precomputedUserSets = CollaborativeFilter.PrecomputeUserWatchSets(allProfiles);

        // Wrap the user sets in a CollaborativeContext so the itemPopularity map (O(U×M)) and the trust-gate decision (O(U)) are shared across every per-user BuildCollaborativeMap call.
        var collaborativeContext = CollaborativeFilter.PrecomputeCollaborativeContext(precomputedUserSets);

        // Cold-start prior: community popularity map (itemId -> watch count) from the precomputed user sets, passed to cold-start scoring so new users benefit from "wisdom of the crowd" rather than only static metadata.
        var communityPopularity = BuildCommunityPopularityMap(precomputedUserSets);

        // Publish the snapshot once, community-popularity map already included.
        TryPublishSnapshot(new CandidateSnapshot(
            candidates,
            peopleLookup,
            candidateBoxSetLookup,
            seriesEpisodeCounts,
            communityPopularity,
            CommunityPopularityComputed: true, // batch path has executed the O(U×M) scan
            BatchGeneration: batchGeneration,
            PublicationSequence: 0, // assigned atomically inside TryPublishSnapshot
            ObservedSequence: observedSequence, // watermark captured before the build began
            DateTime.UtcNow,
            contentAffinityLookup,
            genreStudioIdf,
            libraryScope,
            continuation) { ProducerScope = producerState.Scope, ProducerLanguage = producerState.Language, ProducerStamp = producerState.Stamp, BoxSetProviderIds = boxSetProviderIds });

        _pluginLog.LogInfo(
            LogCategory,
            $"Starting recommendation generation for {allProfiles.Count} users using strategy '{_strategy.Name}'...",
            _logger);

        // Process users in parallel - each user's scoring is CPU-bound and independent. ConcurrentBag collects results safely; shared read-only data (candidates, peopleLookup, precomputedUserSets) is never mutated, so no locking.
        TaskWorkProgress.Report(progress, 35);
        var concurrentResults = new ConcurrentBag<RecommendationResult>();
        var coverageSelections = new ConcurrentBag<(IReadOnlyList<CandidateFeatures> Features, IScoringStrategy? Strategy)>();
        void ObserveSelection(RecommendationResult result, IScoringStrategy? scorer)
            => coverageSelections.Add((result.Recommendations.Select(item => item.ScoringFeatures).OfType<CandidateFeatures>().ToArray(), scorer));
        var completedUsers = 0;
        var includePlaylistPool = _configService.GetConfiguration().SyncRecommendationsToPlaylist;

        Parallel.ForEach(
            allProfiles,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Resources.WorkerLimit
            },
            profile =>
            {
                try
                {
                    Resources.RequireCapacity();
                    // Combine per-user id with the shared batch generation counter for a fresh but user-stable exploration seed.
                    var batchSeed = ComputeStableSeed(profile.UserId, batchGeneration);
                    var result = !profile.WatchedItems.Any(w => w.HasMeaningfulInteraction()) && !HasOperatingUserPrior(profile.UserId)
                        ? GenerateColdStartRecommendations(
                            new ColdStartUser(profile.UserId, profile.UserName, profile.MaxParentalRating, profile),
                            maxResultsPerUser,
                            new ColdStartInputs(candidates, contentAffinityLookup, candidateBoxSetLookup, communityPopularity),
                            selectionContext: new GenerationSelectionContext(batchSeed, includePlaylistPool, ObserveSelection),
                            cancellationToken: cancellationToken)
                        : GenerateForUser(
                            profile,
                            new GenerationLibrary(candidates, peopleLookup, candidateBoxSetLookup, contentAffinityLookup, genreStudioIdf, seriesEpisodeCounts),
                            new GenerationCollaboration(allProfiles, precomputedUserSets, collaborativeContext, new CollectionSelectionContext(continuation, boxSetProviderIds)),
                            new GenerationScoring(maxResultsPerUser, _perUserRegistry.GetScoringStrategyForUser(profile.UserId), _strategySelector.GetAlphaOffset(profile.UserId), new GenerationSelectionContext(batchSeed, includePlaylistPool, ObserveSelection)),
                            cancellationToken);
                    concurrentResults.Add(result);
                    var completed = Interlocked.Increment(ref completedUsers);
                    TaskWorkProgress.Report(progress, 35 + ((65.0 * completed) / Math.Max(1, allProfiles.Count)));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (!ex.IsFatal())
                {
                    _pluginLog.LogWarning(
                        LogCategory,
                        $"Failed to generate recommendations for user '{profile.UserName}'",
                        ex,
                        _logger);
                }
            });

        var results = new Collection<RecommendationResult>(concurrentResults.ToList());
        if (results.Count != allProfiles.Count)
        {
            throw new InvalidOperationException("A user's recommendation generation failed; incomplete batch publication is deferred.");
        }

        if (!ProducerStateCurrent(producerState.Scope, producerState.Stamp, producerState.Language) || !libraryScope.Matches(GetCandidateLibraryScope()))
        {
            throw new InvalidOperationException("Recommendation source changed; batch publication is deferred.");
        }

        Coverage?.RecordLibrarySelections(coverageSelections);

        _pluginLog.LogInfo(
            LogCategory,
            $"Finished: {results.Count} users, {results.Sum(r => r.Recommendations.Count)} total recommendations.",
            _logger);
        return results;
    }

    /// <summary>
    ///     Generates cold-start recommendations for users with no watch history. Uses community ratings and recency as proxy signals since no personal preferences exist.
    /// </summary>
    /// <param name="user">Captured user identity, rating, and personal scope.</param>
    /// <param name="maxResults">Maximum recommendations to return.</param>
    /// <param name="inputs">Candidate population, detached title/collection metadata and optional community popularity from one generation.</param>
    /// <param name="selectionContext">
    ///     Stable exploration seed and explicit admission of a bounded scheduled publication pool.
    /// </param>
    /// <param name="cancellationToken">Token for cooperative cancellation during large candidate scans.</param>
    /// <returns>A recommendation result with popular/trending items.</returns>
    private RecommendationResult GenerateColdStartRecommendations(
        ColdStartUser user,
        int maxResults,
        ColdStartInputs inputs,
        GenerationSelectionContext selectionContext = default,
        CancellationToken cancellationToken = default)
    {
        var (userId, userName, maxParentalRating, userProfile) = user;
        var (preloadedCandidates, contentAffinityLookup, candidateBoxSetLookup, communityPopularity) = inputs;
        // Cold start does not need SeriesEpisodeCounts (progression signals require watch history,
        // which cold-start users lack). Discard it explicitly.
        var candidates = preloadedCandidates ?? LoadCandidateItems().Candidates;

        // Pre-compute the max community-popularity to normalize to [0, 1]. log1p compression keeps a single item watched by 100 users from overshadowing items watched by 5-10 (smooth gradient, not winner-take-all).
        var useCommunityPrior = communityPopularity is { Count: > 0 };
        var maxLogPopularity = 0.0;
        if (useCommunityPrior)
        {
            maxLogPopularity = communityPopularity!.Values
                .Select(count => Math.Log(1.0 + count))
                .Where(logValue => logValue > 0.0)
                .DefaultIfEmpty(0.0)
                .Max();
        }

        var scored = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>();
        var numericSnapshots = new Dictionary<Guid, TitleScoringMetadataSnapshot>();
        var candidateIndex = 0;
        foreach (var candidate in candidates)
        {
            // Periodically check cancellation to stay responsive for large libraries
            if (++candidateIndex % EngineConstants.CancellationCheckBatchSize == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            // Parental rating filter - skip items the user is not allowed to see
            if (userProfile?.AccessibleItemIds?.Contains(candidate.Id) == false || ExceedsMaxRating(candidate, maxParentalRating))
            {
                continue;
            }

            var numeric = TitleScoringMetadataSnapshot.Capture(candidate, DateTime.UtcNow).WithSupplement(GetCapturedOrLiveContent(candidate, contentAffinityLookup).TitleMetadata);
            numericSnapshots[candidate.Id] = numeric;
            var score = ComputeColdStartScore(numeric, useCommunityPrior, maxLogPopularity, communityPopularity);
            scored.Add((candidate, score, "Popular and highly rated", "reasonPopular", null));
        }

        RecommendedItem CaptureCold((BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem) s)
            => new()
            {
                ItemId = s.Item.Id,
                TmdbId = GetCapturedOrLiveContent(s.Item, contentAffinityLookup).TitleMetadata?.TmdbId is > 0 and var titleId ? titleId : ResolveTitleTmdbId(s.Item),
                Name = s.Item.Name ?? string.Empty,
                ItemType = s.Item.GetType().Name,
                Score = Math.Round(s.Score, 4),
                Reason = s.Reason,
                ReasonKey = s.ReasonKey,
                Genres = GetCapturedOrLiveContent(s.Item, contentAffinityLookup).EffectiveGenres.ToArray(),
                TitleMetadata = GetCapturedOrLiveContent(s.Item, contentAffinityLookup).TitleMetadata,
                Year = numericSnapshots[s.Item.Id].ObservedYear(numericSnapshots[s.Item.Id].AcquiredAtUtc),
                CommunityRating = numericSnapshots[s.Item.Id].ObservedCommunityRating(numericSnapshots[s.Item.Id].AcquiredAtUtc),
                CriticRating = numericSnapshots[s.Item.Id].CriticRating,
                ScoringMetadata = numericSnapshots[s.Item.Id],
                OfficialRating = s.Item.OfficialRating,
                PremiereDate = numericSnapshots[s.Item.Id].ObservedPremiere(numericSnapshots[s.Item.Id].AcquiredAtUtc),
                PrimaryImageTag = s.Item.HasImage(ImageType.Primary) ? s.Item.Id.ToString("N") : null,
                PeopleNames = [],
                Studios = s.Item.Studios ?? [],
                Tags = GetCapturedOrLiveContent(s.Item, contentAffinityLookup).OwnTags,
                AudioLanguages = ResolveAudioLanguages(s.Item),
                SubtitleLanguages = ResolveSubtitleLanguages(s.Item),
                BoxSetIds = candidateBoxSetLookup.GetValueOrDefault(s.Item.Id) ?? [],
                DateCreated = numericSnapshots[s.Item.Id].DateCreated,
                TmdbCollectionName = ContentAffinityResolver.ResolveTmdbCollectionName(s.Item),
                TmdbCollectionId = GetCapturedOrLiveContent(s.Item, contentAffinityLookup).TmdbCollectionId,
                ProductionCountries = ContentAffinityResolver.ResolveProductionCountries(s.Item),
                InheritedTags = ContentAffinityResolver.ResolveInheritedTags(s.Item),
                SeriesStatus = GetCapturedOrLiveContent(s.Item, contentAffinityLookup).SeriesStatus,
                EndDate = GetCapturedOrLiveContent(s.Item, contentAffinityLookup).SeriesEndDate,
                WriterNames = ResolveWriterNames(s.Item),
                PeopleWeights = []
            };

        scored = DiversityReranker.DeduplicateSeries(scored, item => GetCapturedOrLiveContent(item, contentAffinityLookup).TitleMetadata?.TmdbId ?? ResolveTitleTmdbId(item));
        var sequenceIdentity = new MovieSequencePolicy.SelectionIdentity(item => GetCapturedOrLiveContent(item, contentAffinityLookup).TmdbCollectionId, item => GetCapturedOrLiveContent(item, contentAffinityLookup).TitleMetadata?.TmdbId ?? 0);
        var selected = DiversityReranker.ApplyDiversityWithMetadata(scored, maxResults, new DiversityReranker.SelectionMetadata(selectionContext.Seed, ProducerMetadata: item => GetCapturedOrLiveContent(item, contentAffinityLookup).TitleMetadata));
        selected = MovieSequencePolicy.Apply(selected, scored, userProfile, maxResults, sequenceIdentity, cancellationToken);
        var topItems = selected.Select(CaptureCold).OrderByDescending(item => item.Score).ThenBy(item => item.ItemType, StringComparer.Ordinal).ThenBy(item => item.TmdbId).ThenBy(item => item.ItemId).ToList();
        var publicationPool = selectionContext.IncludePlaylistPool
            ? CapturePlaylistCandidates(
                MovieSequencePolicy.Apply(
                    selected,
                    scored,
                    userProfile,
                    Math.Min(EngineConstants.MaximumRankingTraceCandidates, maxResults * DiversityReranker.MmrPoolFactor),
                    sequenceIdentity,
                    cancellationToken),
                topItems,
                CaptureCold)
            : null;

        _pluginLog.LogInfo(
            LogCategory,
            $"Generated {topItems.Count} cold-start recommendations for user '{userId}' (no watch history)",
            _logger);

        var result = new RecommendationResult
        {
            UserId = userId,
            UserName = userName ?? string.Empty,
            Profile = userProfile is not null ? ReasonResolver.StripWatchedItemsForResponse(userProfile) : null,
            Recommendations = new Collection<RecommendedItem>(topItems),
            PlaylistCandidates = publicationPool,
            PlaylistSelectionSeed = selectionContext.Seed,
            GeneratedAt = DateTime.UtcNow,
            ScoringStrategy = "Cold Start (Popular + Recent)",
            ScoringStrategyKey = "strategyColdStart"
        };
        var admitted = AdmitDelivery(result, candidates);
        selectionContext.ObserveSelection?.Invoke(admitted, null);
        return admitted;
    }

    /// <summary>
    ///     Computes the cold-start relevance score for a single candidate, blending a rating term, a recency term and (when community data is available) a log1p-compressed popularity term.
    /// </summary>
    /// <param name="candidate">The already captured candidate numeric metadata.</param>
    /// <param name="useCommunityPrior">Whether community-popularity data is available.</param>
    /// <param name="maxLogPopularity">The pre-computed max log1p popularity used to normalize.</param>
    /// <param name="communityPopularity">Per-item community watch counts, or <c>null</c>.</param>
    /// <returns>The cold-start score for the candidate.</returns>
    private static double ComputeColdStartScore(
        TitleScoringMetadataSnapshot candidate,
        bool useCommunityPrior,
        double maxLogPopularity,
        IReadOnlyDictionary<Guid, int>? communityPopularity)
    {
        // Cold-start rating term.
        var community = candidate.ObservedCommunityRating(candidate.AcquiredAtUtc);
        var isUnrated = !HasUsableRating(community) && !HasUsableRating(candidate.CriticRating);
        var ratingScore = isUnrated
            ? EngineConstants.ColdStartUnratedRatingPrior
            : ContentScoring.ComputeCombinedCriticScore(community, candidate.CriticRating);
        var recencyScore = ContentScoring.ComputeRecencyScore(candidate.ObservedPremiere(candidate.AcquiredAtUtc) ?? candidate.DateCreated ?? DateTime.UnixEpoch, candidate.RecencyReferenceAtUtc);

        if (useCommunityPrior && maxLogPopularity > 0.0)
        {
            // Enhanced cold-start formula: 40% rating (quality), 30% recency (freshness),
            // 30% community-popularity (social proof, log1p-compressed for the long tail).
            var communityScore = 0.0;
            if (communityPopularity!.TryGetValue(candidate.SourceItemId, out var watchCount) && watchCount > 0)
            {
                communityScore = Math.Clamp(Math.Log(1.0 + watchCount) / maxLogPopularity, 0.0, 1.0);
            }

            return EngineConstants.ComputeColdStartPrior(ratingScore, recencyScore, communityScore);
        }

        // Classic formula (single-user deployments or on-demand path).
        return EngineConstants.ComputeColdStartPrior(ratingScore, recencyScore);
    }

    /// <summary>
    ///     Returns true when a rating value is present and usable (finite and non-negative), matching the exact validity predicate ComputeCombinedCriticScore uses to decide "rated vs.
    /// </summary>
    /// <param name="rating">The candidate's community or critic rating.</param>
    /// <returns><c>true</c> if the rating is present, finite and >= 0.</returns>
    private static bool HasUsableRating(float? rating)
        => rating.HasValue && float.IsFinite(rating.Value) && rating.Value >= 0;

    /// <summary>
    ///     Loads all candidate items (movies and series) from the library, together with a per-series episode count map derived from the same episode query used for the empty-series filter (no extra DB round-trip).
    /// </summary>
    /// <param name="allMovies">Receives every allowed movie before the empty-placeholder filter, so a caller that also needs studio/tag metadata can reuse this load instead of re-querying the library.</param>
    /// <param name="allSeries">Receives every allowed series before the empty-series filter, for the same reuse.</param>
    /// <returns>
    ///     Candidates and a <c>seriesId -> totalEpisodeCount</c> map. The map only contains
    ///     series with at least one playable episode; consumers must treat missing keys as
    ///     "no progression signal available".
    /// </returns>
    private (List<BaseItem> Candidates, Dictionary<Guid, int> SeriesEpisodeCounts) LoadCandidateItems(
        out IReadOnlyList<BaseItem> allMovies,
        out IReadOnlyList<BaseItem> allSeries)
        => LoadCandidateItems(GetCandidateLibraryScope(), out allMovies, out allSeries);

    private (List<BaseItem> Candidates, Dictionary<Guid, int> SeriesEpisodeCounts) LoadCandidateItems(
        CandidateLibraryScope libraryScope,
        out IReadOnlyList<BaseItem> allMovies,
        out IReadOnlyList<BaseItem> allSeries)
    {
        var scope = libraryScope.ExcludedNames.Count == 0 ? null : libraryScope.Roots;

        var movies = QueryAllowedItems(BaseItemKind.Movie, isFolder: false, scope);
        var series = QueryAllowedItems(BaseItemKind.Series, isFolder: true, scope);
        allMovies = movies;
        allSeries = series;

        var candidates = new List<BaseItem>(movies.Count + series.Count);

        // Filter out placeholder movies with no media file on disk. Arr stacks (Radarr/Sonarr) may create library entries with metadata before the file is downloaded, yielding unplayable items with no Path.
        var skippedMovies = 0;
        foreach (var movie in movies)
        {
            if (string.IsNullOrEmpty(movie.Path))
            {
                skippedMovies++;
                continue;
            }

            candidates.Add(movie);
        }

        // Filter out empty series with no episodes indexed yet (Arr stacks may create series folders before episodes exist).
        var allEpisodes = QueryAllowedItems(BaseItemKind.Episode, isFolder: false, scope);

        // Single pass building both the "series has episodes" filter set and the per-series total episode count for PreferenceBuilder's progression multiplier.
        var seriesEpisodeCounts = CountPlayableEpisodesPerSeries(allEpisodes);

        var skippedSeries = 0;
        foreach (var s in series)
        {
            if (!seriesEpisodeCounts.ContainsKey(s.Id))
            {
                skippedSeries++;
                continue;
            }

            candidates.Add(s);
        }

        if (skippedMovies > 0 || skippedSeries > 0)
        {
            _pluginLog.LogInfo(
                LogCategory,
                $"Filtered {skippedMovies} empty movies and {skippedSeries} empty series from candidate pool.",
                _logger);
        }

        if (candidates.Count > EngineConstants.CandidateCountWarningThreshold)
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Large candidate set: {candidates.Count} items. Consider using the scheduled task.",
                logger: _logger);
        }

        return (candidates, seriesEpisodeCounts);
    }

    private (List<BaseItem> Candidates, Dictionary<Guid, int> SeriesEpisodeCounts) LoadCandidateItems()
        => LoadCandidateItems(out _, out _);

    // Capture roots even without exclusions so library removals/location changes invalidate the
    // live snapshot. The query filter remains a no-op when no libraries are excluded.
    private CandidateLibraryScope GetCandidateLibraryScope()
    {
        var excluded = CleanupConfigHelper.ParseCommaSeparated(_configService.GetConfiguration().ExcludedLibraries);
        return new CandidateLibraryScope(excluded, LibraryPathResolver.GetLibraryRootScope(_libraryManager, excluded));
    }

    // Queries the library for one item kind and drops anything outside the allowed roots. A null
    // scope disables only the root filter; virtual stubs remain ineligible.
    // The same filter is applied to training-history loading (WatchHistoryService) to keep train/serve parity.
    private List<BaseItem> QueryAllowedItems(
        BaseItemKind kind,
        bool isFolder,
        LibraryRootScope? scope)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [kind],
            IsFolder = isFolder
        });

        var kept = items.Where(item => !item.IsVirtualItem && VirtualItems?.IsVirtual(item) != true
            && (scope is null || LibraryPathResolver.IsAllowed(item.Path, scope))).DistinctBy(item => item.Id).ToList();

        // Items with an empty path cannot be placed under any root, so the scope drops them. Surface
        // the count so an operator can tell an excluded-library drop apart from missing metadata,
        // matching the same log in WatchHistoryService's training-side filter.
        var droppedEmptyPath = scope is null ? 0 : items.Count(item => string.IsNullOrEmpty(item.Path));
        if (droppedEmptyPath > 0)
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Excluded-library filter dropped {droppedEmptyPath} item(s) with no path.",
                _logger);
        }

        return kept;
    }

    /// <summary>
    ///     Produces the item -> (studios / tags / BoxSet ids) maps used at training time from the movies
    ///     and series the caller already loaded via <see cref="LoadCandidateItems(out IReadOnlyList{BaseItem}, out IReadOnlyList{BaseItem})"/>.
    ///     Reuses <see cref="ResolveBoxSetIds"/> so BoxSet resolution is byte-identical to the serve-time
    ///     <c>candidateBoxSetLookup</c>, letting watched-item studios/tags resolve from the same source the
    ///     serve path reads.
    /// </summary>
    /// <returns>The per-item studios, tags and BoxSet id maps, keyed by item id.</returns>
    /// <param name="movies">The allowed movies, already loaded by the caller.</param>
    /// <param name="series">The allowed series, already loaded by the caller.</param>
    private static Training.LibraryItemMetadata BuildLibraryItemMetadata(
        IReadOnlyList<BaseItem> movies,
        IReadOnlyList<BaseItem> series)
    {
        var studios = new Dictionary<Guid, IReadOnlyList<string>>(movies.Count + series.Count);
        var tags = new Dictionary<Guid, IReadOnlyList<string>>(movies.Count + series.Count);
        var boxSetIds = new Dictionary<Guid, IReadOnlyList<Guid>>();
        var tmdbIds = new Dictionary<Guid, int>();

        foreach (var item in movies.Concat(series))
        {
            AddLibraryItemMetadata(item, studios, tags, boxSetIds);
            var tmdbId = ResolveTitleTmdbId(item);
            if (tmdbId > 0)
            {
                tmdbIds[item.Id] = tmdbId;
            }
        }

        return new Training.LibraryItemMetadata(studios, tags, boxSetIds, tmdbIds);
    }

    /// <summary>Captures known live metadata, distinguishing removed memberships from failed membership queries.</summary>
    /// <param name="movies">Already-loaded library movies.</param>
    /// <param name="series">Already-loaded library series.</param>
    /// <returns>Training overlays with explicit empty values only for metadata that was successfully observed.</returns>
    internal Training.LibraryItemMetadata BuildTrainingLibraryMetadata(IReadOnlyList<BaseItem> movies, IReadOnlyList<BaseItem> series)
    {
        var metadata = BuildLibraryItemMetadata(movies, series);
        var items = movies.Concat(series).ToList();
        var identities = TitleProviderIdentity.ResolveTmdbKeysByItem(items, _titleMetadataCache, _configService.GetConfiguration());
        var boxSetProviderIds = new Dictionary<Guid, int>();
        var linkedCollections = BuildCollectionLookup(items, out var collectionIds, out var membershipsComplete, out var continuation, boxSetProviderIds: boxSetProviderIds);
        return metadata with
        {
            TmdbIds = identities.ToDictionary(pair => pair.Key, pair => pair.Value.TmdbId),
            ProducerMetadata = items.ToDictionary(item => item.Id, CachedTitleMetadata),
            BoxSetIds = membershipsComplete
                ? items.ToDictionary(item => item.Id, item => (IReadOnlyList<Guid>)(linkedCollections.GetValueOrDefault(item.Id) ?? []))
                : linkedCollections.Where(entry => entry.Value.Count > 0).ToDictionary(entry => entry.Key, entry => (IReadOnlyList<Guid>)entry.Value),
            BoxSetMembershipsComplete = membershipsComplete,
            BoxSetProviderIds = boxSetProviderIds,
            Continuation = continuation,
            TmdbCollectionIds = items
                .Where(item => membershipsComplete || !ContentAffinityResolver.NeedsCollectionCorroboration(item) || collectionIds.GetValueOrDefault(item.Id) > 0)
                .ToDictionary(item => item.Id, item => collectionIds.GetValueOrDefault(item.Id)),
            Credits = items.ToDictionary(item => item.Id, CaptureCreditMetadata)
        };
    }

    /// <summary>
    ///     Extracts known library metadata, retaining explicit empty studios/tags to clear stale cached values.
    /// </summary>
    private static void AddLibraryItemMetadata(
        BaseItem item,
        Dictionary<Guid, IReadOnlyList<string>> studios,
        Dictionary<Guid, IReadOnlyList<string>> tags,
        Dictionary<Guid, IReadOnlyList<Guid>> boxSetIds)
    {
        studios[item.Id] = (item.Studios ?? []).Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
        tags[item.Id] = (item.Tags ?? []).Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();

        // Same parent-hierarchy resolution the serve path uses to build candidateBoxSetLookup, so BoxSet
        // membership matches between train and serve.
        var itemBoxSets = ResolveBoxSetIds(item);
        if (itemBoxSets.Count > 0)
        {
            boxSetIds[item.Id] = itemBoxSets;
        }
    }

    private static int ResolveTitleTmdbId(BaseItem item)
        => int.TryParse(item.ProviderIds.GetValueOrDefault("Tmdb"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0 ? id : 0;

    /// <summary>
    ///     Collapses a flat episode list into a per-series playable-episode count. Only episodes with a non-empty Path and a valid SeriesId are counted, matching the candidate-filtering rule so the progression ratio (watched / total) stays meaningful.
    /// </summary>
    private static Dictionary<Guid, int> CountPlayableEpisodesPerSeries(IReadOnlyList<BaseItem> episodes)
    {
        var seriesEpisodeCounts = new Dictionary<Guid, int>();
        foreach (var episode in episodes.OfType<Episode>())
        {
            if (string.IsNullOrEmpty(episode.Path) || episode.SeriesId == Guid.Empty)
            {
                continue;
            }

            seriesEpisodeCounts.TryGetValue(episode.SeriesId, out var count);
            seriesEpisodeCounts[episode.SeriesId] = count + 1;
        }

        return seriesEpisodeCounts;
    }

    /// <summary>
    ///     Generates recommendations for a single user by scoring all unwatched items.
    /// </summary>
    /// <param name="userProfile">The target user's watch profile.</param>
    /// <param name="library">Candidate population, metadata and rarity inputs from one snapshot.</param>
    /// <param name="collaboration">Captured profiles, optional batch aggregates and collection identities.</param>
    /// <param name="scoring">Strategy, cohort offset, result limit and deterministic selection settings.</param>
    /// <param name="ct">Cancellation token for cooperative cancellation. Kept last to satisfy CA1068.</param>
    /// <returns>A recommendation result for the user.</returns>
    private RecommendationResult GenerateForUser(
        UserWatchProfile userProfile,
        GenerationLibrary library,
        GenerationCollaboration collaboration,
        GenerationScoring scoring,
        CancellationToken ct = default)
    {
        var (allCandidates, peopleLookup, candidateBoxSetLookup, contentAffinityLookup, genreStudioIdf, seriesEpisodeCounts) = library;
        var (allProfiles, precomputedUserSets, collaborativeContext, collectionContext) = collaboration;
        var (maxResults, strategy, alphaOffset, selectionContext) = scoring;
        var scoringAt = DateTime.UtcNow;
        var continuation = collectionContext?.Continuation;
        var boxSetProviderIds = collectionContext?.BoxSetProviderIds;
        // Exclude played, favorited, AND started items - the user already knows them. Started items (PlayCount > 0 or PlaybackPositionTicks > 0) appear in Jellyfin's "Continue Watching" and should not waste a slot.
        var watchedIds = new HashSet<Guid>(
            userProfile.WatchedItems
                .Where(w => w.HasMeaningfulInteraction())
                .Select(w => w.ItemId));
        var watchedSeriesIds = new HashSet<Guid>(
            userProfile.WatchedItems
                .Where(w => w.HasMeaningfulInteraction() && w.SeriesId.HasValue)
                .Select(w => w.SeriesId!.Value));

        // Also include series-level favorites (user favorited the series itself, not individual episodes)
        watchedSeriesIds.UnionWith(userProfile.FavoriteSeriesIds);

        // Provider-id (TMDb) keys of watched titles. The Guid checks above miss the case where the
        // same title exists as two library items (re-added, or duplicated across libraries) with
        // different Jellyfin ids; matching on the shared TMDb id closes that duplicate-title gap.
        var watchedTmdbKeys = BuildWatchedTmdbKeys(userProfile);

        // seriesEpisodeCounts is forwarded so PreferenceBuilder can weight each episode row by the fraction of the series the user has actually watched.
        var genrePreferences = PreferenceBuilder.BuildGenrePreferenceVector(userProfile, seriesEpisodeCounts);

        // Build O(1) candidate lookup by ID - shared across studio/tag preference building
        var candidateLookup = allCandidates.GroupBy(candidate => candidate.Id).ToDictionary(group => group.Key, group => group.First());

        // Build the collaborative co-occurrence map. • Batch mode: use the precomputed CollaborativeContext (itemPopularity + trust-gate read from the shared record rather than redone).
        var coOccurrence = collaborativeContext is not null
            ? CollaborativeFilter.BuildCollaborativeMap(userProfile, allProfiles, collaborativeContext)
            : CollaborativeFilter.BuildCollaborativeMap(userProfile, allProfiles, precomputedUserSets);
        // NaN-safe collaborative-score ceiling.
        var collaborativeMax = ComputeCollaborativeMax(coOccurrence);

        var averageYear = ContentScoring.ComputeAverageYear(userProfile);
        var producerMetadata = contentAffinityLookup.ToDictionary(entry => entry.Key, entry => entry.Value.TitleMetadata);
        var preferredStudios = PreferenceBuilder.BuildStudioPreferenceSet(userProfile, candidateLookup, producerMetadata);
        // preferredPeople (HashSet): used by ReasonResolver to surface a concrete matched-person name
        // in recommendation reasons. Kept as an unweighted set for readable UI output.
        var preferredPeople = PreferenceBuilder.BuildPeoplePreferenceSet(userProfile, peopleLookup);
        // preferredPeopleWeights: Frequency-aware weighting for the ML PeopleSimilarity feature.
        var preferredPeopleWeights = PreferenceBuilder.BuildPeoplePreferenceWeights(userProfile, peopleLookup, seriesEpisodeCounts);
        // Precompute the top-K average preferred weight ONCE per user so the O(P log P) sort inside
        // ComputePeopleSimilarity does not re-run per candidate.
        var averagePreferredPeopleWeight = SimilarityComputer.ComputeAveragePreferredWeight(preferredPeopleWeights);
        var creditLookup = contentAffinityLookup.Where(pair => pair.Value.Credits is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Credits!);
        var creditPreferences = CreditPreferenceProfile.Create(userProfile, creditLookup, scoringAt);
        var preferredTags = PreferenceBuilder.BuildMetadataPreferenceSet(
            userProfile,
            id => contentAffinityLookup.TryGetValue(id, out var content) ? content.OwnTags : null,
            row => (row.Tags, row.OwnTags, row.SeriesTags));
        var genreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genrePreferences, userProfile);

        // Per-user preference maps for the content-affinity signals. Built once per user from the watch profile (empty when the user has no history / no items carrying the field), then passed to every ScoreCandidate call.
        var preferredFranchises = PreferenceBuilder.BuildFranchisePreferenceVector(userProfile, scoringAt);
        var preferredCountries = PreferenceBuilder.BuildProductionCountryPreferenceVector(userProfile, scoringAt);
        var preferredInheritedTags = PreferenceBuilder.BuildInheritedTagPreferenceSet(userProfile);
        var preferredWriterWeights = PreferenceBuilder.BuildWriterPreferenceWeights(userProfile, scoringAt);
        // Precompute the top-K average writer weight ONCE per user (mirrors averagePreferredPeopleWeight)
        // so the O(W log W) sort inside ComputeWriterAffinity does not re-run per candidate.
        var averageWriterWeight = SimilarityComputer.ComputeAveragePreferredWeight(preferredWriterWeights);
        var userGenreNormSq = ComputeUserGenreNormSq(genrePreferences);

        // Scope physical copies before counting canonical movie/TV titles. Episodes contribute only their parent title.
        var allowedCollectionTitles = candidateLookup.Keys.Where(id => userProfile.AccessibleItemIds?.Contains(id) != false).ToHashSet();
        var watchedBoxSetCounts = BuildWatchedBoxSetCounts(
            userProfile.WatchedItems.Where(row => userProfile.AccessibleItemIds?.Contains(row.ItemId) != false),
            candidateBoxSetLookup,
            boxSetProviderIds,
            allowedCollectionTitles);

        // Pre-compute per-item genre, people, and studio sets for watched items. Used by ContentNearestNeighborScore to find the most similar watched item for each candidate.
        BuildWatchedNeighborSets(
            userProfile,
            peopleLookup,
            out var watchedGenreSets,
            out var watchedPeopleSets,
            out var watchedStudioSets,
            producerMetadata);
        watchedPeopleSets = userProfile.WatchedItems.Where(row => row.HasMeaningfulInteraction())
            .Select(row => creditPreferences.Keys(CreditPreferenceProfile.Resolve(row, creditLookup))).ToList();

        // Pre-compute series-affinity inputs once per user (watched-series lookup + progressing list).
        // This avoids rebuilding these O(watchHistory) structures inside the per-candidate ScoreCandidate loop.
        var seriesAffinityCtx = ContentScoring.BuildSeriesAffinityContext(userProfile, seriesEpisodeCounts);

        // Pre-compute genre-engagement inputs once per user (meaningful watches + their completion
        // ratios). The candidate loop only varies the candidate genres, so this avoids a full
        // WatchedItems rescan and completion-ratio recompute for every candidate.
        var genreEngagementCtx = ContentScoring.BuildGenreEngagementContext(userProfile);
        var mediaSampleAccess = allCandidates.Any(candidate => candidate is Series) ? CaptureMediaSampleAccess(userProfile) : null;

        // Score each unwatched candidate through the shared per-pass ranking state.
        var ranking = new CandidateRankingState();
        var servingStrategy = strategy is EnsembleScoringStrategy ensembleStrategy ? ensembleStrategy.CaptureServingSnapshot(alphaOffset).Strategy : strategy;
        // Capture native identity once, including unknown, before scoring can refresh provider IDs.
        var nativeTitleIdentities = allCandidates.DistinctBy(item => item.Id).ToDictionary(item => item.Id, ResolveTitleTmdbId);
        var titleIdentities = BuildCapturedTitleIdentities(allCandidates, contentAffinityLookup, nativeTitleIdentities);
        var titleKeys = allCandidates.DistinctBy(item => item.Id).ToDictionary(item => item.Id, item => DiversityReranker.StableTitleKey(item, titleIdentities[item.Id], useNativeFallback: false));
        var scoringContext = new UserScoringContext
        {
            Profile = userProfile,
            Strategy = servingStrategy,
            AlphaOffset = strategy is EnsembleScoringStrategy ? 0 : alphaOffset,
            GenrePreferences = genrePreferences,
            GenreNormSq = userGenreNormSq,
            CoOccurrence = coOccurrence,
            CollaborativeMax = collaborativeMax,
            AverageYear = averageYear,
            PreferredStudios = preferredStudios,
            ProducerPreferences = ProducerPreferenceProfile.Create(userProfile, producerMetadata, scoringAt),
            PreferredPeople = preferredPeople,
            PreferredPeopleWeights = preferredPeopleWeights,
            CreditPreferences = creditPreferences,
            TypedPeopleLookup = creditLookup.ToDictionary(pair => pair.Key, pair => creditPreferences.Keys(pair.Value)),
            AveragePreferredPeopleWeight = averagePreferredPeopleWeight,
            PreferredTags = preferredTags,
            ContentFit = ContentFitProfile.Create(userProfile, id => contentAffinityLookup.TryGetValue(id, out var content) ? content.OwnTags : null),
            PeopleLookup = peopleLookup,
            GenreExposure = genreExposure,
            WatchedGenreSets = watchedGenreSets,
            WatchedPeopleSets = watchedPeopleSets,
            WatchedStudioSets = watchedStudioSets,
            WatchedBoxSetCounts = watchedBoxSetCounts,
            CandidateBoxSetLookup = candidateBoxSetLookup,
            ContentAffinityLookup = contentAffinityLookup,
            NativeTitleIdentities = nativeTitleIdentities,
            PreferredFranchises = preferredFranchises,
            PreferredCountries = preferredCountries,
            PreferredInheritedTags = preferredInheritedTags,
            PreferredWriterWeights = preferredWriterWeights,
            AverageWriterWeight = averageWriterWeight,
            GenreStudioIdf = genreStudioIdf,
            SeriesAffinity = seriesAffinityCtx,
            GenreEngagement = genreEngagementCtx,
            MediaSampleAccess = mediaSampleAccess,
            CollectionContinuation = (continuation ?? CollectionContinuationCatalog.Empty).BuildSupport(userProfile),
            ScoringAt = scoringAt
        };
        CandidateFeatureSnapshot BuildFeatures(BaseItem candidate) => BuildCandidateFeatures(candidate, scoringContext, ct);
        RecommendedItem CaptureSelected(BaseItem candidate, bool explain)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = BuildFeatures(candidate);
            // BaseItem metadata can refresh during ranking. Score the selected snapshot itself,
            // so retained evidence always matches the final displayed score rather than a later reconstruction.
            var scoredItem = explain ? ScoreCandidate(candidate, snapshot, scoringContext) : RankCandidate(candidate, snapshot, scoringContext);
            return BuildRecommendedItem(scoredItem, peopleLookup, candidateBoxSetLookup, snapshot, titleIdentities[candidate.Id]);
        }

        string CapturedTitleKey(BaseItem item) => titleKeys[item.Id];

        ScoreCandidatesAgainstContext(
            allCandidates,
            userProfile,
            scoringContext,
            new WatchedCandidateKeys(watchedIds, watchedSeriesIds, watchedTmdbKeys),
            ranking,
            ct);

        var scored = ranking.Scored;
        var rankingTrace = ranking.RankingTrace;
        var contentEligible = ranking.ContentEligible;
        var contentSupported = ranking.ContentSupported;
        var tasteLanes = ranking.TasteLanes;
        var retainedInterests = ranking.RetainedInterests;

        // A canonical title must not lose its eligible copy to an ineligible physical representative.
        var selectionPool = DiversityReranker.DeduplicateSeries(scored.Where(candidate => contentEligible.Contains(candidate.Item.Id)).ToList(), titleKey: CapturedTitleKey);
        scored = DiversityReranker.DeduplicateSeries(scored, titleKey: CapturedTitleKey);
        var sequenceIdentity = new MovieSequencePolicy.SelectionIdentity(item => GetCapturedOrLiveContent(item, contentAffinityLookup).TmdbCollectionId, item => titleIdentities[item.Id], CapturedTitleKey);
        var targetSeriesShare = MediaTypeBalance.TargetSeriesShare(userProfile, scoringAt);
        var selected = DiversityReranker.ApplyDiversityWithMetadata(selectionPool, maxResults, new DiversityReranker.SelectionMetadata(selectionContext.Seed, contentSupported, tasteLanes, targetSeriesShare, retainedInterests, item => GetCapturedOrLiveContent(item, contentAffinityLookup).TitleMetadata, TitleKey: CapturedTitleKey));
        selected = MovieSequencePolicy.Apply(selected, selectionPool, userProfile, maxResults, sequenceIdentity, ct);
        var selectedIds = selected.Select(item => item.Item.Id).ToHashSet();
        ReserveSelectedRankingTrace(rankingTrace, selected, selectedIds, titleIdentities);
        var topItems = selected
            .Select(s => CaptureSelected(s.Item, explain: true))
            .OrderByDescending(item => item.Score)
            .ThenBy(item => titleKeys[item.ItemId], StringComparer.Ordinal).ThenBy(item => item.ItemId)
            .ToList();

        var contrastSeed = (selectionContext.Seed ?? ComputeStableSeed(userProfile.UserId, maxResults)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var selectedTvTitles = selected.Where(item => item.Item is Series).Select(item => CapturedTitleKey(item.Item)).ToHashSet(StringComparer.Ordinal);
        // Stable hash priorities keep the sample reproducible without an insecure random generator.
        var contrasts = new Collection<RecommendedItem>(scored.Where(item => !selectedIds.Contains(item.Item.Id) && (item.Item is not Series || !selectedTvTitles.Contains(CapturedTitleKey(item.Item))))
            .OrderBy(item => TrainingExample.CreateObservationId(userProfile.UserId, $"contrast:{contrastSeed}:{item.Item.Id:N}"))
            .Take(EngineConstants.RandomNegativeSamplesPerUser)
            .Select(item => CaptureSelected(item.Item, explain: false)).ToList());

        _pluginLog.LogInfo(
            LogCategory,
            $"Generated {topItems.Count} recommendations for user '{userProfile.UserName}' using strategy '{strategy.Name}'",
            _logger);

        var result = new RecommendationResult
        {
            UserId = userProfile.UserId,
            UserName = userProfile.UserName,
            Profile = ReasonResolver.StripWatchedItemsForResponse(userProfile),
            Recommendations = new Collection<RecommendedItem>(topItems),
            PlaylistCandidates = selectionContext.IncludePlaylistPool
                ? CapturePlaylistCandidates(
                    MovieSequencePolicy.Apply(
                        selected,
                        selectionPool,
                        userProfile,
                        Math.Min(EngineConstants.MaximumRankingTraceCandidates, maxResults * DiversityReranker.MmrPoolFactor),
                        sequenceIdentity,
                        ct),
                    topItems.Concat(contrasts),
                    item => CaptureSelected(item.Item, explain: false))
                : null,
            PlaylistTargetSeriesShare = targetSeriesShare,
            PlaylistSelectionSeed = selectionContext.Seed,
            TrainingContrasts = contrasts,
            RankingDiagnostics = BuildRankingDiagnostics(ranking.Scored, selectionPool, rankingTrace, selectedIds, maxResults, CapturedTitleKey),
            GeneratedAt = DateTime.UtcNow,
            ScoringStrategy = strategy.Name,
            ScoringStrategyKey = strategy.NameKey,
            Cohort = _strategySelector.GetCohortName(userProfile.UserId)
        };
        var admitted = AdmitDelivery(result, allCandidates);
        selectionContext.ObserveSelection?.Invoke(admitted, servingStrategy);
        return admitted;
    }

    private static Dictionary<Guid, int> BuildCapturedTitleIdentities(
        List<BaseItem> candidates,
        Dictionary<Guid, CandidateContentAffinity> content,
        Dictionary<Guid, int> nativeTitleIdentities)
        => candidates.DistinctBy(item => item.Id).ToDictionary(item => item.Id, item => content.GetValueOrDefault(item.Id)?.TitleMetadata?.TmdbId is > 0 and var titleId ? titleId : nativeTitleIdentities[item.Id]);

    private RecommendationResult AdmitDelivery(RecommendationResult result, IEnumerable<BaseItem> candidates)
    {
        var (policy, accessible) = CaptureDeliveryAccess(result.UserId);
        var scope = GetCandidateLibraryScope();
        var current = candidates.DistinctBy(item => item.Id).ToDictionary(item => item.Id);
        bool Allowed(Guid id) => policy.Available && accessible?.Contains(id) == true
            && current.TryGetValue(id, out var item) && !ExceedsMaxRating(item, policy.MaximumRating)
            && !item.IsVirtualItem && VirtualItems?.IsVirtual(item) != true
            && (scope.ExcludedNames.Count == 0 || LibraryPathResolver.IsAllowed(item.Path, scope.Roots));
        return new RecommendationResult
        {
            UserId = result.UserId, UserName = result.UserName, Profile = policy.Available ? result.Profile : null,
            Recommendations = new Collection<RecommendedItem>(result.Recommendations.Where(item => Allowed(item.ItemId)).ToList()),
            PlaylistCandidates = result.PlaylistCandidates?.Where(item => Allowed(item.ItemId)).ToArray(),
            PlaylistTargetSeriesShare = result.PlaylistTargetSeriesShare, PlaylistSelectionSeed = result.PlaylistSelectionSeed,
            TrainingContrasts = result.TrainingContrasts is null ? null : new Collection<RecommendedItem>(result.TrainingContrasts.Where(item => Allowed(item.ItemId)).ToList()),
            RankingDiagnostics = AdmitRankingDiagnostics(result.RankingDiagnostics, Allowed),
            GeneratedAt = result.GeneratedAt, ScoringStrategy = result.ScoringStrategy, ScoringStrategyKey = result.ScoringStrategyKey, Cohort = result.Cohort
        };
    }

    private ((bool Available, int? MaximumRating) Policy, IReadOnlySet<Guid>? ItemIds) CaptureDeliveryAccess(Guid userId)
    {
        try
        {
            var policy = _watchHistoryService.GetUserParentalPolicy(userId);
            var accessible = policy.Available ? _watchHistoryService.GetCurrentAccessibleItemIds(userId) : null;
            return (policy, accessible);
        }
        catch (Exception exception) when (!exception.IsFatal() && exception is IOException or UnauthorizedAccessException)
        {
            _pluginLog.LogWarning(LogCategory, $"Current recommendation delivery eligibility unavailable. (HResult 0x{exception.HResult:X8})", null, _logger);
            // A transient lookup failure is not an empty library; fail generation to defer batch publication.
            throw new InvalidOperationException("Current recommendation delivery eligibility could not be observed; generation is deferred.");
        }
    }

    private static CandidateRankingDiagnostics? AdmitRankingDiagnostics(CandidateRankingDiagnostics? diagnostics, Func<Guid, bool> allowed)
    {
        if (diagnostics is null)
        {
            return null;
        }

        var entries = diagnostics.Entries.Where(item => allowed(item.ItemId)).ToArray();
        return diagnostics with { Entries = entries, IsComplete = diagnostics.IsComplete && entries.Length == diagnostics.Entries.Count };
    }

    private static RecommendedItem[] CapturePlaylistCandidates(
        IReadOnlyList<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> pool,
        IEnumerable<RecommendedItem> captured,
        Func<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem), RecommendedItem> capture)
    {
        // Reuse each selected/contrast prediction exactly; publication must not rescore
        // the same input, mutate the API tuple or retain the entire candidate population.
        var byId = captured.DistinctBy(item => item.ItemId).ToDictionary(item => item.ItemId);
        return pool.Select(item => byId.GetValueOrDefault(item.Item.Id) ?? capture(item)).ToArray();
    }

    /// <summary>
    ///     Scores every candidate against one pinned user context and accumulates the eligibility, retained-interest and ranking-trace evidence. Extracted from GenerateForUser to keep the ranking pass within the cognitive-complexity budget while preserving the batch cancellation cadence.
    /// </summary>
    /// <param name="candidates">The candidate population to score.</param>
    /// <param name="userProfile">The target user's watch profile.</param>
    /// <param name="scoringContext">The pinned prediction context shared by the whole ranking pass.</param>
    /// <param name="watched">The target user's watched identifiers applied by the skip rules.</param>
    /// <param name="ranking">The per-pass ranking accumulators written while scoring.</param>
    /// <param name="ct">Cancellation token for cooperative cancellation.</param>
    private void ScoreCandidatesAgainstContext(
        IEnumerable<BaseItem> candidates,
        UserWatchProfile userProfile,
        UserScoringContext scoringContext,
        WatchedCandidateKeys watched,
        CandidateRankingState ranking,
        CancellationToken ct)
    {
        var candidateIndex = 0;
        foreach (var candidate in candidates)
        {
            // Periodically check cancellation to stay responsive for large libraries
            if (++candidateIndex % EngineConstants.CancellationCheckBatchSize == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (userProfile.AccessibleItemIds?.Contains(candidate.Id) == false || ShouldSkipCandidate(candidate, userProfile.MaxParentalRating, watched.WatchedIds, watched.WatchedSeriesIds, watched.WatchedTmdbKeys))
            {
                continue;
            }

            var snapshot = BuildCandidateFeatures(candidate, scoringContext, ct);
            var ranked = RankCandidate(candidate, snapshot, scoringContext);
            ranking.Scored.Add(ranked);
            CaptureContentSelectionEvidence(candidate.Id, snapshot.Features, ranking.ContentEligible, ranking.ContentSupported, ranking.TasteLanes);
            CaptureRetainedInterest(candidate.Id, snapshot.Features, ranking.RetainedInterests);
            CaptureRankingTrace(ranking.RankingTrace, candidate, snapshot, ranked.Score, scoringContext.Strategy);
        }
    }

    private static void CaptureContentSelectionEvidence(Guid candidateId, CandidateFeatures features, HashSet<Guid> eligible, HashSet<Guid> supported, Dictionary<Guid, Guid> tasteLanes)
    {
        if (!ScoringHelper.IsContentEligible(features))
        {
            return;
        }

        eligible.Add(candidateId);
        if (ScoringHelper.HasCoherentContentSupport(features))
        {
            supported.Add(candidateId);
            tasteLanes[candidateId] = features.ContentTasteKey ?? candidateId;
        }
    }

    private static void CaptureRetainedInterest(Guid itemId, CandidateFeatures features, HashSet<Guid> retainedInterests)
    {
        if (features.ContentTasteKey.HasValue && features.ContentFitSupport is >= 0.05 and < 0.5)
        {
            retainedInterests.Add(itemId);
        }
    }

    private static void CaptureRankingTrace(Dictionary<Guid, CandidateRankingEntry> trace, BaseItem candidate, CandidateFeatureSnapshot snapshot, double score, IScoringStrategy strategy)
    {
        if (trace.Count >= EngineConstants.MaximumRankingTraceCandidates)
        {
            return;
        }

        var features = snapshot.Features;
        trace[candidate.Id] = new CandidateRankingEntry
        {
            ItemId = candidate.Id,
            Name = candidate.Name ?? string.Empty,
            TmdbId = snapshot.Content.TitleMetadata?.TmdbId is > 0 and var titleId ? titleId : snapshot.ScoringMetadata.TmdbId,
            ItemType = candidate.GetType().Name,
            InitialScore = double.IsFinite(score) ? score : null,
            PreContentScore = strategy is EnsembleScoringStrategy or EnsembleScoringStrategy.ServingScorer or HeuristicScoringStrategy
                ? ScoringHelper.RecoverPreContentScore(score, features)
                : null,
            ContentFitSupport = features.ContentFitSupport,
            AudienceMismatch = features.AudienceMismatch,
            ContentFamilyMismatch = features.ContentFamilyMismatch,
            CollectionContinuationSupport = features.CollectionContinuationSupport
        };
    }

    private static CandidateRankingDiagnostics BuildRankingDiagnostics(
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> scored,
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> selectionPool,
        Dictionary<Guid, CandidateRankingEntry> trace,
        HashSet<Guid> selected,
        int count,
        Func<BaseItem, string> titleKey)
    {
        var poolRanks = selectionPool.OrderByDescending(item => item.Score)
            .ThenBy(item => titleKey(item.Item), StringComparer.Ordinal).ThenBy(item => item.Item.Id)
            .Select((item, index) => (item.Item, Rank: index + 1)).ToDictionary(item => item.Item.Id, item => item.Rank);
        var seriesRanks = selectionPool.Where(item => item.Item is Series)
            .ToDictionary(item => titleKey(item.Item), item => poolRanks[item.Item.Id], StringComparer.Ordinal);
        var entries = new List<CandidateRankingEntry>(trace.Count);
        var rank = 0;
        foreach (var item in scored.OrderByDescending(item => item.Score).ThenBy(item => titleKey(item.Item), StringComparer.Ordinal).ThenBy(item => item.Item.Id).Select(candidate => candidate.Item))
        {
            var itemId = item.Id;
            rank++;
            if (trace.TryGetValue(itemId, out var entry))
            {
                // Physical ranks describe the full trace; pool membership follows eligible canonical selection.
                var poolRank = item is Series
                    ? seriesRanks.GetValueOrDefault(titleKey(item), int.MaxValue)
                    : poolRanks.GetValueOrDefault(itemId, int.MaxValue);
                entries.Add(entry with
                {
                    InitialRank = rank,
                    SelectionStage = entry.ContentFamilyMismatch is >= 0.5 ? "NotSelectedContentFamilyMismatch" : ResolveSelectionStage(selected.Contains(itemId), poolRank, count)
                });
            }
        }

        return new CandidateRankingDiagnostics
        {
            ScoredCandidateCount = scored.Count,
            IsComplete = entries.Count == scored.Count,
            Entries = entries.ToArray()
        };
    }

    private static void ReserveSelectedRankingTrace(
        Dictionary<Guid, CandidateRankingEntry> trace,
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> selected,
        HashSet<Guid> selectedIds,
        Dictionary<Guid, int> titleIdentities)
    {
        foreach (var item in selected)
        {
            if (trace.ContainsKey(item.Item.Id))
            {
                continue;
            }

            if (trace.Count >= EngineConstants.MaximumRankingTraceCandidates)
            {
                trace.Remove(trace.Keys.First(id => !selectedIds.Contains(id)));
            }

            // Keep the real initial score from ranking. Overflow context was not captured;
            // leave it unknown instead of reconstructing it from possibly refreshed metadata.
            trace[item.Item.Id] = new CandidateRankingEntry
            {
                ItemId = item.Item.Id,
                Name = item.Item.Name ?? string.Empty,
                TmdbId = titleIdentities[item.Item.Id],
                ItemType = item.Item.GetType().Name,
                InitialScore = double.IsFinite(item.Score) ? item.Score : null
            };
        }
    }

    private static string ResolveSelectionStage(bool selected, int rank, int count)
    {
        if (selected)
        {
            return "Selected";
        }

        if (rank <= count * DiversityReranker.MmrPoolFactor)
        {
            return "NotSelectedInMmrPool";
        }

        return rank <= count * DiversityReranker.ExplorationPoolFactor ? "NotSelectedInExplorationPool" : "BelowSelectionPools";
    }

    /// <summary>
    ///     Computes the NaN-safe maximum of the collaborative co-occurrence values. Extracted verbatim from GenerateForUser; the finite-only filtering and comparison are unchanged.
    /// </summary>
    /// <param name="coOccurrence">The collaborative co-occurrence map.</param>
    /// <returns>The largest finite value, or 0.0 when none exceed it.</returns>
    private static double ComputeCollaborativeMax(IReadOnlyDictionary<Guid, double> coOccurrence)
    {
        var collaborativeMax = 0.0;
        foreach (var v in coOccurrence.Values.Where(value => double.IsFinite(value) && value > collaborativeMax))
        {
            collaborativeMax = v;
        }

        return collaborativeMax;
    }

    /// <summary>
    ///     Computes the squared L2 norm of the user's genre-preference weights. Extracted verbatim from GenerateForUser; the accumulation order and arithmetic are unchanged.
    /// </summary>
    /// <param name="genrePreferences">The user's genre-preference vector.</param>
    /// <returns>The sum of squared genre weights.</returns>
    private static double ComputeUserGenreNormSq(IReadOnlyDictionary<string, double> genrePreferences)
    {
        var userGenreNormSq = 0.0;
        foreach (var w in genrePreferences.Values)
        {
            userGenreNormSq += w * w;
        }

        return userGenreNormSq;
    }

    /// <summary>
    ///     Projects a scored candidate tuple into a RecommendedItem DTO. Extracted verbatim from the top-N projection in GenerateForUser; field resolution and the content-affinity fallback are unchanged.
    /// </summary>
    /// <param name="s">The scored candidate tuple.</param>
    /// <param name="peopleLookup">Item id -> person name set lookup.</param>
    /// <param name="candidateBoxSetLookup">Item id -> containing BoxSet ids lookup.</param>
    /// <param name="snapshot">Signals reconstructed only for this selected item from the pinned prediction context.</param>
    /// <param name="titleId">The same captured title identity used by selection and ordering.</param>
    /// <returns>The populated recommendation DTO.</returns>
    private static RecommendedItem BuildRecommendedItem(
        (BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem) s,
        Dictionary<Guid, HashSet<string>> peopleLookup,
        Dictionary<Guid, List<Guid>> candidateBoxSetLookup,
        CandidateFeatureSnapshot snapshot,
        int titleId)
    {
        // Resolve the candidate's content-affinity source data ONCE from the per-snapshot precompute (fallback to a live resolve only for a just-added candidate), then reuse it for all seven cached DTO fields below - no per-field GetPeople/GetInheritedTags.
        var content = snapshot.Content;
        return new RecommendedItem
        {
            ItemId = s.Item.Id,
            TmdbId = titleId,
            Name = s.Item.Name ?? string.Empty,
            ItemType = s.Item.GetType().Name,
            Score = Math.Round(s.Score, 4),
            ScoringFeatures = snapshot.Features.Copy(),
            Reason = s.Reason,
            ReasonKey = s.ReasonKey,
            RelatedItemName = s.RelatedItem,
            Genres = content.EffectiveGenres,
            Year = snapshot.ScoringMetadata.ObservedYear(snapshot.ScoringMetadata.AcquiredAtUtc),
            CommunityRating = snapshot.ScoringMetadata.ObservedCommunityRating(snapshot.ScoringMetadata.AcquiredAtUtc),
            CriticRating = snapshot.ScoringMetadata.CriticRating,
            ScoringMetadata = snapshot.ScoringMetadata,
            OfficialRating = s.Item.OfficialRating,
            PremiereDate = snapshot.ScoringMetadata.ObservedPremiere(snapshot.ScoringMetadata.AcquiredAtUtc),
            PrimaryImageTag = s.Item.HasImage(ImageType.Primary) ? s.Item.Id.ToString("N") : null,
            PeopleNames = peopleLookup.TryGetValue(s.Item.Id, out var people) ? [.. people] : [],
            Studios = s.Item.Studios ?? [],
            Tags = content.OwnTags,
            AudioLanguages = snapshot.AudioLanguages,
            SubtitleLanguages = snapshot.SubtitleLanguages,
            BoxSetIds = candidateBoxSetLookup.TryGetValue(s.Item.Id, out var bsIds) ? bsIds : [],
            DateCreated = snapshot.ScoringMetadata.DateCreated,
            // Content-affinity fields for the top-N result DTO come from the per-snapshot precompute (resolved once into `content` above) rather than a fresh GetInheritedTags()/GetPeople per top-N item per user.
            TmdbCollectionName = content.TmdbCollectionName,
            TitleMetadata = content.TitleMetadata,
            Credits = content.Credits,
            TmdbCollectionId = content.TmdbCollectionId,
            ProductionCountries = content.ProductionCountries,
            InheritedTags = content.InheritedTags,
            SeriesStatus = content.SeriesStatus,
            EndDate = content.SeriesEndDate,
            WriterNames = content.Writers,
            PeopleWeights = AlignBillingToNames(
                content.Billing,
                peopleLookup.TryGetValue(s.Item.Id, out var pw) ? pw : null)
        };
    }

    /// <summary>
    ///     Determines whether a candidate should be skipped during per-user scoring: it exceeds the user's parental rating, is already watched, or is a series the user has interacted with.
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <param name="userMaxRating">The user's max allowed parental rating, or <c>null</c>.</param>
    /// <param name="watchedIds">Item ids the user has meaningfully interacted with.</param>
    /// <param name="watchedSeriesIds">Series ids the user has interacted with or favorited.</param>
    /// <param name="watchedTmdbKeys">TMDb keys of watched titles, used to catch duplicate library entries.</param>
    /// <returns><c>true</c> when the candidate must be excluded from recommendations.</returns>
    private static bool ShouldSkipCandidate(
        BaseItem candidate,
        int? userMaxRating,
        HashSet<Guid> watchedIds,
        HashSet<Guid> watchedSeriesIds,
        HashSet<(int TmdbId, string MediaType)> watchedTmdbKeys)
    {
        // Parental rating filter - skip items the user is not allowed to see. Uses Jellyfin's InheritedParentalRatingValue which cascades from parents (a series rating applies to its episodes), so restricted profiles only get age-appropriate recommendations.
        if (ExceedsMaxRating(candidate, userMaxRating))
        {
            return true;
        }

        if (watchedIds.Contains(candidate.Id))
        {
            return true;
        }

        // Skip series with any interaction (Played, IsFavorite, PlayCount > 0, or PlaybackPositionTicks > 0 on an episode, or the series favorited).
        if (candidate is Series && watchedSeriesIds.Contains(candidate.Id))
        {
            return true;
        }

        // Provider-id fallback: a different library item that shares this title's TMDb id was watched.
        if (watchedTmdbKeys.Count > 0
            && TmdbLibraryMapper.TryGetTmdbId(candidate, out var candidateTmdbId))
        {
            var mediaType = candidate is Series ? TmdbLibraryMapper.TvMediaType : TmdbLibraryMapper.MovieMediaType;
            if (watchedTmdbKeys.Contains((candidateTmdbId, mediaType)))
            {
                return true;
            }
        }

        return false;
    }

    // Collects the (TmdbId, MediaType) keys of the user's watched items so recommendations can skip a
    // duplicate library entry of something already watched. A watched series contributes its own TMDb
    // id under the "tv" key; a watched episode contributes its parent series' TMDb id under "tv", so a
    // duplicate Series entry of a show the user has watched episodes of is also excluded; everything
    // else is keyed as a movie.
    private static HashSet<(int TmdbId, string MediaType)> BuildWatchedTmdbKeys(UserWatchProfile userProfile)
    {
        var keys = new HashSet<(int TmdbId, string MediaType)>();
        foreach (var watched in userProfile.WatchedItems)
        {
            if (!watched.HasMeaningfulInteraction())
            {
                continue;
            }

            if (string.Equals(watched.ItemType, nameof(Episode), StringComparison.Ordinal))
            {
                // Episodes rarely carry a useful TMDb id of their own; the series-level id is what a
                // duplicate Series candidate would match on.
                if (watched.SeriesTmdbId > 0)
                {
                    keys.Add((watched.SeriesTmdbId, TmdbLibraryMapper.TvMediaType));
                }

                continue;
            }

            if (watched.TmdbId <= 0)
            {
                continue;
            }

            var mediaType = string.Equals(watched.ItemType, nameof(Series), StringComparison.Ordinal)
                ? TmdbLibraryMapper.TvMediaType
                : TmdbLibraryMapper.MovieMediaType;
            keys.Add((watched.TmdbId, mediaType));
        }

        return keys;
    }

    /// <summary>
    ///     Builds the parallel per-watched-item genre/people/studio sets used by ContentNearestNeighborScore.
    /// </summary>
    /// <param name="userProfile">The user's watch profile.</param>
    /// <param name="peopleLookup">Item id -> person name set lookup.</param>
    /// <param name="watchedGenreSets">Receives the per-watched-item genre sets.</param>
    /// <param name="watchedPeopleSets">Receives the per-watched-item people sets.</param>
    /// <param name="watchedStudioSets">Receives the per-watched-item studio sets.</param>
    /// <param name="producerMetadata">Current scoped producer observations, including explicit unknown values.</param>
    private static void BuildWatchedNeighborSets(
        UserWatchProfile userProfile,
        Dictionary<Guid, HashSet<string>> peopleLookup,
        out List<HashSet<string>> watchedGenreSets,
        out List<HashSet<string>> watchedPeopleSets,
        out List<HashSet<string>> watchedStudioSets,
        IReadOnlyDictionary<Guid, TitleMetadataSnapshot?> producerMetadata)
    {
        watchedGenreSets = new List<HashSet<string>>();
        watchedPeopleSets = new List<HashSet<string>>();
        watchedStudioSets = new List<HashSet<string>>();
        foreach (var w in userProfile.WatchedItems.Where(w => w.HasMeaningfulInteraction()))
        {
            watchedGenreSets.Add(
                w.Genres is { Count: > 0 }
                    ? GenreNormalizer.Set(w.Genres)
                    : []);

            // People: resolve from peopleLookup (which maps item IDs to person name sets)
            peopleLookup.TryGetValue(w.ItemId, out var wp);
            if (wp == null && w.SeriesId.HasValue)
            {
                peopleLookup.TryGetValue(w.SeriesId.Value, out wp);
            }

            watchedPeopleSets.Add(wp != null ? new HashSet<string>(wp, StringComparer.OrdinalIgnoreCase) : []);

            watchedStudioSets.Add(new HashSet<string>(ProducerEvidence.ForWatch(w, producerMetadata, completeCurrentScope: true) ?? [], StringComparer.Ordinal));
        }
    }

    /// <summary>
    ///     Builds candidate signals against one prediction-time context without retaining every candidate's feature object.
    /// </summary>
    private CandidateFeatureSnapshot BuildCandidateFeatures(
        BaseItem candidate,
        UserScoringContext context,
        CancellationToken cancellationToken = default)
    {
        var content = GetCapturedOrLiveContent(candidate, context.ContentAffinityLookup);
        var native = TitleScoringMetadataSnapshot.Capture(candidate, DateTime.UtcNow, context.ScoringAt);
        var numeric = (native with { TmdbId = context.NativeTitleIdentities.GetValueOrDefault(candidate.Id, native.TmdbId) }).WithSupplement(content.TitleMetadata);
        var observedRating = numeric.ObservedCommunityRating(numeric.AcquiredAtUtc);
        var observedYear = numeric.ObservedYear(numeric.AcquiredAtUtc);
        var observedPremiere = numeric.ObservedPremiere(numeric.AcquiredAtUtc);
        var genres = content.EffectiveGenres;
        var genreScore = SimilarityComputer.ComputeGenreSimilarity(genres, context.GenrePreferences, context.GenreNormSq);
        var collabScore = ContentScoring.ComputeCollaborativeScore(candidate.Id, context.CoOccurrence, context.CollaborativeMax);
        var combinedCriticScore =
            ContentScoring.ComputeCombinedCriticScore(observedRating, numeric.CriticRating);
        var release = observedPremiere ?? numeric.DateCreated;
        var recencyScore = release.HasValue ? ContentScoring.ComputeRecencyScore(release.Value, context.ScoringAt) : .5;
        var libraryAddedRecency = numeric.DateCreated.HasValue ? ContentScoring.ComputeRecencyScore(numeric.DateCreated.Value, context.ScoringAt) : .5;
        var yearScore = ContentScoring.ComputeYearProximity(observedYear, context.AverageYear);

        // Genre level engagement package for the three interaction features.
        var candidateGenresForEngagement = genres;
        var (familiarity, genreAvgCompletion, genreAbandonRate) = ContentScoring.ComputeGenreEngagement(candidateGenresForEngagement, context.GenreEngagement);
        var hasUserInteraction = familiarity > 0.0;
        var completionRatio = genreAvgCompletion;
        var isAbandoned = genreAbandonRate;

        // Genre-level user rating: the user's average rating across items in the candidate's genres.
        // A scored candidate is unwatched, so a per-item rating is always absent here; the genre-level
        // aggregate is the discriminative signal, computed from the same per-user context as engagement.
        var userRatingScore = ContentScoring.ComputeGenreRatingScore(candidateGenresForEngagement, context.GenreEngagement);

        // Aliases onto the precomputed sets; reused for studioMatch and ContentNearestNeighborScore.
        var candidateGenreSet = content.GenreSet;
        var candidateStudioSet = content.StudioSet;

        var studioMatch = candidateStudioSet is not null && candidateStudioSet.Any(context.PreferredStudios.Contains);

        // Weighted overload so a candidate carrying the user's heavy-hitter collaborators (e.g. a director watched 8 times) drives similarity more than one-off cameos that the unweighted HashSet and the old overlap coefficient treated identically.
        var peopleSimilarity = context.PeopleLookup.TryGetValue(candidate.Id, out var candidatePeople)
            ? SimilarityComputer.ComputePeopleSimilarity(candidatePeople, context.PreferredPeopleWeights, context.AveragePreferredPeopleWeight)
            : 0.0;

        var seriesAffinity = ContentScoring.ComputeSeriesAffinity(candidate, context.SeriesAffinity, context.TypedPeopleLookup);

        // Popularity proxy from collaborative scores (centralized formula)
        var popularityScore = ContentScoring.ComputePopularityScore(collabScore, combinedCriticScore);

        // Language affinity: resolve media streams ONCE per candidate to avoid two GetMediaStreams() calls (audio + subtitle).
        var languageAffinity = ComputeLanguageAffinityFromStreams(context, candidate, cancellationToken, out var candidateMediaLanguages);

        // New content-affinity signals. All seven read their candidate-side source from the per-snapshot `content` precompute (built once per candidate), so this hot path does no GetInheritedTags() traversal and no GetPeople round-trip.
        var franchiseAffinity = SimilarityComputer.ComputeFranchiseAffinity(
            content.TmdbCollectionId, content.TmdbCollectionName, context.PreferredFranchises);
        var productionLocationAffinity = SimilarityComputer.ComputeProductionLocationAffinity(
            content.ProductionCountries, context.PreferredCountries);
        var inheritedTagSimilarity = SimilarityComputer.ComputeInheritedTagSimilarity(
            content.InheritedTags, context.PreferredInheritedTags);
        var seriesCompletability = EngineConstants.ComputeSeriesCompletability(
            candidate is Series, content.SeriesStatus, content.SeriesEndDate.HasValue);
        var writerAffinity = SimilarityComputer.ComputeWriterAffinity(
            content.Writers, context.PreferredWriterWeights, context.AverageWriterWeight);
        var billingWeightedPeople = SimilarityComputer.ComputeBillingWeightedPeople(
            content.Billing, context.PreferredPeopleWeights);
        var genreStudioIdfPrior = SimilarityComputer.ComputeGenreStudioIdfPrior(
            genres, content.StudioSet?.ToArray(), context.GenreStudioIdf);

        // Build feature vector and delegate scoring to strategy
        var features = new CandidateFeatures
        {
            FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion,
            GenreSimilarity = genreScore,
            HasGenreEvidence = content.GenreSet.Count > 0 && context.GenrePreferences.Count > 0,
            CollaborativeScore = collabScore,
            CombinedCriticScore = combinedCriticScore,
            HasRatingMetadata = observedRating.HasValue || numeric.CriticRating.HasValue,
            HasRecencyMetadata = observedPremiere.HasValue || numeric.DateCreated.HasValue,
            HasLibraryAddedMetadata = numeric.DateCreated.HasValue,
            HasYearMetadata = observedYear.HasValue,
            RecencyScore = recencyScore,
            YearProximityScore = yearScore,
            GenreCount = content.GenreSet.Count,
            IsSeries = candidate is Series,
            UserRatingScore = userRatingScore,
            HasUserInteraction = hasUserInteraction,
            CompletionRatio = completionRatio,
            IsAbandoned = isAbandoned,
            PeopleSimilarity = peopleSimilarity,
            StudioMatch = studioMatch,
            ProducerAffinity = context.ProducerPreferences.Affinity(content.TitleMetadata, context.ScoringAt, genres, content.OwnTags),
            SeriesAffinity = seriesAffinity,
            PopularityScore = popularityScore,
            HasPopularityMetadata = true,
            DayOfWeekAffinity = TemporalFeatures.ComputeDayOfWeekAffinity(genres, context.Profile, context.ScoringAt, candidate.Id, candidate is Series ? candidate.Id : null),
            HourOfDayAffinity = TemporalFeatures.ComputeHourOfDayAffinity(genres, context.Profile, context.ScoringAt, candidate.Id, candidate is Series ? candidate.Id : null),
            IsWeekend = TemporalFeatures.ResolveIsWeekend(context.Profile, context.ScoringAt),
            TagSimilarity = SimilarityComputer.ComputeJaccardFromSets(new HashSet<string>(content.OwnTags, StringComparer.OrdinalIgnoreCase), context.PreferredTags),
            LibraryAddedRecency = libraryAddedRecency,
            ContentNearestNeighborScore = ContentScoring.ComputeContentNearestNeighborScore(
                candidateGenreSet,
                context.CreditPreferences.Keys(content.Credits),
                candidateStudioSet,
                context.WatchedGenreSets,
                context.WatchedPeopleSets,
                context.WatchedStudioSets),
            LanguageAffinity = languageAffinity,
            HasAudioLanguageEvidence = Training.TrainingFeatureComputer.HasLanguageEvidence(candidateMediaLanguages.Audio, context.Profile.LanguageProfile, candidateMediaLanguages.AudioKnown),
            CollectionProgressionBoost = ComputeCollectionProgressionBoostLive(
                context.CandidateBoxSetLookup.TryGetValue(candidate.Id, out var candidateBoxSets) ? candidateBoxSets : [],
                context.WatchedBoxSetCounts),
            // Subtitle language affinity: reuses the already-resolved subtitle languages
            // from the single ResolveMediaLanguages() call above (no second stream scan).
            SubtitleLanguageAffinity = ComputeSubtitleLanguageAffinityFromStreams(context.Profile, candidateMediaLanguages.Subtitles),
            HasSubtitleLanguageEvidence = Training.TrainingFeatureComputer.HasLanguageEvidence(candidateMediaLanguages.Subtitles, context.Profile.SubtitleLanguageProfile, candidateMediaLanguages.SubtitlesKnown),
            MediaLanguageSampleItemId = candidateMediaLanguages.SampleItemId,
            MediaLanguageSampledAtUtc = candidateMediaLanguages.AcquiredAtUtc,
            MediaLanguageIsEpisodeSample = candidateMediaLanguages.IsEpisodeSample,
            FranchiseAffinity = franchiseAffinity,
            ProductionLocationAffinity = productionLocationAffinity,
            InheritedTagSimilarity = inheritedTagSimilarity,
            SeriesCompletability = seriesCompletability,
            WriterAffinity = writerAffinity,
            BillingWeightedPeople = billingWeightedPeople,
            GenreStudioIdfPrior = genreStudioIdfPrior
        };

        // Genre exposure features: soft signals for genre distribution awareness
        // Computed once per user (genreExposure), applied per candidate (O(genres) per item)
        var (underexposure, dominanceRatio, affinityGap) =
            PreferenceBuilder.ComputeGenreExposureFeatures(genres, context.GenreExposure);
        features.GenreUnderexposure = underexposure;
        features.GenreDominanceRatio = dominanceRatio;
        features.GenreAffinityGap = affinityGap;
        features.HasProducerMetadata = features.ProducerAffinity.HasValue;
        context.CreditPreferences.Apply(features, content.Credits, genres, content.TitleMetadata, content.OwnTags);

        context.ContentFit.Apply(features, genres, content.OwnTags, content.OfficialRating, context.GenrePreferences, content.TitleMetadata);
        features.CollectionContinuationSupport = context.CollectionContinuation.TryGetValue(candidate.Id, out var continuationSupport) ? continuationSupport : null;

        return new CandidateFeatureSnapshot(features, content, candidateMediaLanguages.Audio, candidateMediaLanguages.Subtitles, numeric);
    }

    private static (BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem) RankCandidate(
        BaseItem candidate,
        CandidateFeatureSnapshot snapshot,
        UserScoringContext context)
    {
        var score = Math.Abs(context.AlphaOffset) > 1e-10 && context.Strategy is EnsembleScoringStrategy ensemble
            ? ensemble.ScoreWithOffset(snapshot.Features, context.AlphaOffset)
            : context.Strategy.Score(snapshot.Features);
        return (candidate, score, string.Empty, string.Empty, null);
    }

    private (BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem) ScoreCandidate(
        BaseItem candidate,
        CandidateFeatureSnapshot snapshot,
        UserScoringContext context)
    {
        var features = snapshot.Features;
        var content = snapshot.Content;

        // Apply alpha offset for cohort exploration when the strategy supports it.
        // For control cohort (offset≈0), this is a zero-cost fast path via the standard method.
        var explanation = Math.Abs(context.AlphaOffset) > 1e-10 && context.Strategy is EnsembleScoringStrategy ensemble
            ? ensemble.ScoreWithExplanationAndOffset(features, context.AlphaOffset)
            : context.Strategy.ScoreWithExplanation(features);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _pluginLog.LogDebug(LogCategory, $"Score for '{candidate.Name}': {explanation}", _logger);
        }

        var anchors = BuildReasonAnchors(
            candidate,
            features,
            content,
            context.CandidateBoxSetLookup.TryGetValue(candidate.Id, out var anchorBoxSets) ? anchorBoxSets : [],
            context.WatchedBoxSetCounts,
            new ReasonAnchorSources(
                context.PreferredCountries,
                context.CreditPreferences.MatchedDisplayWeights(content.Credits, writers: true),
                context.PreferredInheritedTags,
                snapshot.AudioLanguages,
                context.Profile));

        var matchedCredits = context.CreditPreferences.MatchedDisplayWeights(content.Credits);
        var (reason, reasonKey, relatedItem) = ReasonResolver.DetermineReason(
            candidate,
            explanation,
            context.GenrePreferences,
            anchors,
            new ReasonResolver.ReasonPeopleContext(
                new HashSet<string>(matchedCredits.Keys, StringComparer.OrdinalIgnoreCase),
                context.PreferredStudios,
                context.PeopleLookup,
                matchedCredits,
                content.TitleMetadata,
                content.EffectiveGenres));

        return (candidate, explanation.FinalScore, reason, reasonKey, relatedItem);
    }

    /// <summary>
    ///     Computes audio language affinity between a candidate's available audio languages and the user's language profile.
    /// </summary>
    /// <param name="userProfile">The user's watch profile with language preferences.</param>
    /// <param name="candidate">The candidate item to evaluate.</param>
    /// <returns>A language affinity score between 0.1 and 1.0, or 0.5 if no data available.</returns>
    internal static double ComputeLanguageAffinity(UserWatchProfile userProfile, BaseItem candidate)
    {
        // No language profile -> neutral (monolingual library or new user)
        if (userProfile.LanguageProfile.Count == 0)
        {
            return 0.5;
        }

        // Reuse the same stream-resolution logic as ResolveAudioLanguages (returns empty on error/null)
        var candidateLanguages = ResolveAudioLanguages(candidate);
        if (candidateLanguages.Count == 0)
        {
            return 0.5; // No audio stream info -> neutral
        }

        return Training.TrainingFeatureComputer.ComputeBestLanguageAffinity(
            candidateLanguages,
            userProfile.PrimaryLanguage,
            userProfile.PreferredLanguages,
            userProfile.ToleratedLanguages,
            userProfile.LanguageProfile);
    }

    /// <summary>
    ///     Resolves the normalized audio language codes available for a candidate item. Delegates to a static stream scan (no series fallback).
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <returns>A list of distinct, normalized ISO 639 language codes.</returns>
    private static List<string> ResolveAudioLanguages(BaseItem candidate)
    {
        return ResolveStreamsLanguages(candidate).Audio;
    }

    /// <summary>
    ///     Resolves the normalized subtitle language codes available for a candidate item. Delegates to a static stream scan (no series fallback).
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <returns>A list of distinct, normalized ISO 639 subtitle language codes.</returns>
    private static List<string> ResolveSubtitleLanguages(BaseItem candidate)
    {
        return ResolveStreamsLanguages(candidate).Subtitles;
    }

    /// <summary>
    ///     Resolves both audio and subtitle language codes from a candidate item's media streams in a single pass, without a series child-episode fallback.
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <returns>A tuple of (Audio languages, Subtitle languages) as distinct, normalized ISO 639 codes.</returns>
    private static (List<string> Audio, List<string> Subtitles) ResolveStreamsLanguages(BaseItem candidate)
    {
        try
        {
            var streams = candidate.GetMediaStreams();
            if (streams is null)
            {
                return ([], []);
            }

            return ParseLanguagesFromStreams(streams);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            return ([], []); // Graceful: no stream data available
        }
    }

    /// <summary>
    ///     Resolves both audio and subtitle language codes from a candidate item's media streams in a single pass.
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <param name="context">Prediction-scoped current owner access and administrative root restrictions.</param>
    /// <param name="cancellationToken">Cooperative cancellation for bounded episode sampling.</param>
    /// <returns>Observed track languages and the exact permitted physical sample, or unavailable evidence.</returns>
    private ResolvedMediaLanguages ResolveMediaLanguages(BaseItem candidate, UserScoringContext context, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var streams = candidate.GetMediaStreams();
            BaseItem sample = candidate;

            if ((streams is null || streams.Count == 0) && candidate is Series series)
            {
                var selected = ResolveEligibleEpisodeLanguages(series, context.MediaSampleAccess, cancellationToken);
                if (selected.Item is null)
                {
                    return new([], [], false, false, null, null, false);
                }

                sample = selected.Item;
                streams = selected.Streams;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (streams is null || streams.Count == 0)
            {
                return new([], [], false, false, null, null, false);
            }

            var (audio, subtitles) = ParseLanguagesFromStreams(streams);
            return new(
                audio,
                subtitles,
                streams.Where(stream => stream.Type == MediaStreamType.Audio).All(stream => LanguageIdentity.GetIso6391Code(stream.Language) is not null),
                streams.Where(stream => stream.Type == MediaStreamType.Subtitle).All(stream => LanguageIdentity.GetIso6391Code(stream.Language) is not null),
                sample.Id,
                DateTime.UtcNow,
                sample is Episode && candidate is Series);
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            return new([], [], false, false, null, null, false);
        }
    }

    private MediaSampleAccess? CaptureMediaSampleAccess(UserWatchProfile profile)
    {
        try
        {
            var policy = _watchHistoryService.GetUserParentalPolicy(profile.UserId);
            var current = policy.Available ? _watchHistoryService.GetCurrentAccessibleItemIds(profile.UserId) : null;
            if (current is null)
            {
                return null;
            }

            var allowed = current.ToHashSet();
            if (profile.AccessibleItemIds is not null)
            {
                allowed.IntersectWith(profile.AccessibleItemIds);
            }

            return new(allowed, GetCandidateLibraryScope(), policy.MaximumRating);
        }
        catch (Exception ex) when (!ex.IsFatal() && ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private (BaseItem? Item, IReadOnlyList<MediaStream>? Streams) ResolveEligibleEpisodeLanguages(Series series, MediaSampleAccess? access, CancellationToken cancellationToken)
    {
        if (access is null || !access.ItemIds.Contains(series.Id))
        {
            return (null, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var episodes = _libraryManager.GetItemList(new InternalItemsQuery
        {
            ParentId = series.Id,
            Recursive = true,
            ItemIds = access.ItemIds.ToArray(),
            IncludeItemTypes = [BaseItemKind.Episode],
            IsFolder = false,
            GroupByPresentationUniqueKey = false,
            Limit = 128
        });
        foreach (var episode in episodes.Take(128).OfType<Episode>().OrderBy(item => item.ParentIndexNumber).ThenBy(item => item.IndexNumber).ThenBy(item => item.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (episode.SeriesId != series.Id || !access.ItemIds.Contains(episode.Id) || string.IsNullOrWhiteSpace(episode.Path)
                || episode.IsVirtualItem || VirtualItems?.IsVirtual(episode) == true || ExceedsMaxRating(episode, access.MaximumRating)
                || (access.LibraryScope.ExcludedNames.Count > 0 && !LibraryPathResolver.IsAllowed(episode.Path, access.LibraryScope.Roots)))
            {
                continue;
            }

            var streams = episode.GetMediaStreams();
            cancellationToken.ThrowIfCancellationRequested();
            if (streams is { Count: > 0 })
            {
                return (episode, streams);
            }
        }

        return (null, null);
    }

    /// <summary>
    ///     Parses distinct, normalized audio and subtitle language codes from a list of media streams.
    /// </summary>
    /// <param name="streams">The media streams to parse.</param>
    /// <returns>A tuple of (Audio languages, Subtitle languages).</returns>
    private static (List<string> Audio, List<string> Subtitles) ParseLanguagesFromStreams(IReadOnlyList<MediaStream> streams)
    {
        var audioLanguages = new List<string>();
        var audioSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subtitleLanguages = new List<string>();
        var subtitleSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in streams)
        {
            var normalized = WatchHistoryService.NormalizeLanguage(s.Language);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            switch (s.Type)
            {
                case MediaStreamType.Audio when audioSeen.Add(normalized):
                    audioLanguages.Add(normalized);
                    break;
                case MediaStreamType.Subtitle when subtitleSeen.Add(normalized):
                    subtitleLanguages.Add(normalized);
                    break;
            }
        }

        return (audioLanguages, subtitleLanguages);
    }

    /// <summary>
    ///     Resolves the BoxSet (collection) IDs that a candidate item belongs to. Uses Jellyfin's parent hierarchy to find BoxSet containers.
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <returns>A list of BoxSet IDs the item belongs to.</returns>
    private static List<Guid> ResolveBoxSetIds(BaseItem candidate)
    {
        const int maxTraversalDepth = 20;

        try
        {
            var boxSetIds = new List<Guid>();

            // Traverse the parent hierarchy to find BoxSet containers.
            // Depth limit guards against corrupted metadata with circular parent references.
            var parent = candidate.GetParent();
            var depth = 0;
            while (parent is not null && depth < maxTraversalDepth)
            {
                if (parent is MediaBrowser.Controller.Entities.Movies.BoxSet)
                {
                    boxSetIds.Add(parent.Id);
                }

                parent = parent.GetParent();
                depth++;
            }

            return boxSetIds;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            return []; // Graceful fallback
        }
    }

    /// <summary>
    ///     Resolves the writer (screenplay/creator) names of an item via the library people index. Returns an empty list when unavailable.
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <returns>The distinct writer names, or an empty list.</returns>
    private List<string> ResolveWriterNames(BaseItem candidate)
    {
        try
        {
            return ContentAffinityResolver.ExtractWriterNames(_libraryManager.GetPeople(candidate));
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            return []; // Graceful fallback
        }
    }

    /// <summary>
    ///     Extracts a name -> billing-weight map from an already-fetched people list (no library call).
    /// </summary>
    /// <param name="people">The item's people, or null.</param>
    /// <returns>A name -> billing-weight map (empty when no billed cast/directors).</returns>
    private static Dictionary<string, double> ExtractBillingWeightMap(IReadOnlyList<PersonInfo>? people)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (people is null || people.Count == 0)
        {
            return map;
        }

        var fallbackOrder = 0;
        foreach (var person in people)
        {
            if ((person.Type != PersonKind.Actor && person.Type != PersonKind.Director)
                || string.IsNullOrWhiteSpace(person.Name))
            {
                continue;
            }

            // SortOrder is ascending (0 = top-billed). Missing -> use encounter order as a proxy.
            var order = person.SortOrder ?? fallbackOrder;
            var weight = EngineConstants.ComputeBillingWeight(order);
            if (!map.TryGetValue(person.Name, out var existing) || weight > existing)
            {
                map[person.Name] = weight;
            }

            fallbackOrder++;
        }

        return map;
    }

    /// <summary>
    ///     Pre-computes, once per candidate snapshot, ALL candidate-invariant content-affinity source data for every candidate: five metadata fields (TMDb collection, production countries, inherited tags, series status, series end date) plus writer names and the.
    /// </summary>
    /// <param name="candidates">The candidate items in the snapshot.</param>
    /// <param name="collectionIds">Collection identities corroborated by the same query used for progression.</param>
    /// <param name="provider">Detached lookup sources and the captured metadata boundary.</param>
    /// <returns>Per-item content-affinity source data keyed by item id (dense over readable candidates).</returns>
    private Dictionary<Guid, CandidateContentAffinity> BuildCandidateContentAffinityLookup(List<BaseItem> candidates, Dictionary<Guid, int> collectionIds, ProviderLookup provider)
    {
        var lookup = new Dictionary<Guid, CandidateContentAffinity>(candidates.Count);

        foreach (var candidate in candidates)
        {
            if ((lookup.Count & 255) == 0)
            {
                Resources.RequireCapacity();
            }

            var titleMetadata = _titleMetadataCache?.GetForLanguage(provider.Configuration, ResolveTitleTmdbId(candidate), candidate is Series ? "tv" : TmdbLibraryMapper.MovieMediaType, TitleProviderIdentity.Tvdb(candidate), TitleProviderIdentity.Imdb(candidate), provider.Language, provider.ReferenceTimeUtc);
            var effectiveGenres = ResolveEffectiveGenres(candidate, titleMetadata);
            IReadOnlyList<PersonInfo>? people;
            try
            {
                people = _libraryManager.GetPeople(candidate);
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                people = null; // People unreadable - still cache the metadata fields below.
            }

            var credits = CreditMetadataCapture.WithAvailableTitleMetadata(candidate, CreditMetadataCapture.Native(candidate, people, DateTime.UtcNow), titleMetadata);
            lookup[candidate.Id] = new CandidateContentAffinity(
                ContentAffinityResolver.ResolveTmdbCollectionName(candidate),
                credits.ProductionCountries?.ToList() ?? [],
                ContentAffinityResolver.ResolveInheritedTags(candidate),
                ContentAffinityResolver.ResolveSeriesStatus(candidate, titleMetadata),
                ContentAffinityResolver.ResolveSeriesEndDate(candidate),
                ContentAffinityResolver.ExtractWriterNames(people),
                ExtractBillingWeightMap(people),
                GenreNormalizer.Set(effectiveGenres),
                BuildStudioSet(titleMetadata))
            {
                TmdbCollectionId = collectionIds.GetValueOrDefault(candidate.Id),
                Credits = credits,
                OwnTags = candidate.Tags?.ToArray() ?? [],
                OfficialRating = candidate.OfficialRating,
                TitleMetadata = titleMetadata,
                EffectiveGenres = effectiveGenres
            };
        }

        return lookup;
    }

    /// <summary>
    ///     Builds the case-insensitive genre set for a candidate. Extracted so the per-snapshot
    ///     precompute and the live fallback build it identically.
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <param name="metadata">Optional captured provider genres, used only when local genres are missing.</param>
    /// <returns>A case-insensitive set of the candidate's genres (never null; possibly empty).</returns>
    private static IReadOnlyList<string> ResolveEffectiveGenres(BaseItem candidate, TitleMetadataSnapshot? metadata)
    {
        if (candidate.Genres is { Length: > 0 } existing)
        {
            return existing.ToArray();
        }

        var supplied = metadata?.GenreIds is { } ids ? TmdbGenreMap.ToJellyfinGenres(ids) : [];
        return supplied.Count > 0 ? supplied : metadata?.SourceGenres?.ToArray() ?? [];
    }

    /// <summary>
    ///     Builds the case-insensitive studio set for a candidate, or null when it has no studios.
    /// </summary>
    /// <param name="metadata">Captured provider-scoped production metadata.</param>
    /// <returns>Qualified producer identities; null is unavailable and empty is observed absence.</returns>
    private static HashSet<string>? BuildStudioSet(TitleMetadataSnapshot? metadata)
        => ProducerEvidence.Keys(metadata) is { } studios
            ? new HashSet<string>(studios, StringComparer.Ordinal)
            : null;

    /// <summary>
    ///     Live fallback that builds a single CandidateContentAffinity for a candidate not present in the per-snapshot lookup (e.g.
    /// </summary>
    /// <param name="candidate">The candidate item.</param>
    /// <returns>The candidate's content-affinity source data.</returns>
    private CandidateContentAffinity ResolveContentAffinity(BaseItem candidate)
    {
        var titleMetadata = CachedTitleMetadata(candidate);
        var effectiveGenres = ResolveEffectiveGenres(candidate, titleMetadata);
        IReadOnlyList<PersonInfo>? people;
        try
        {
            people = _libraryManager.GetPeople(candidate);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            people = null;
        }

        var credits = CreditMetadataCapture.WithAvailableTitleMetadata(candidate, CreditMetadataCapture.Native(candidate, people, DateTime.UtcNow), titleMetadata);
        return new CandidateContentAffinity(
            ContentAffinityResolver.ResolveTmdbCollectionName(candidate),
            credits.ProductionCountries?.ToList() ?? [],
            ContentAffinityResolver.ResolveInheritedTags(candidate),
            ContentAffinityResolver.ResolveSeriesStatus(candidate, titleMetadata),
            ContentAffinityResolver.ResolveSeriesEndDate(candidate),
            ContentAffinityResolver.ExtractWriterNames(people),
            ExtractBillingWeightMap(people),
            GenreNormalizer.Set(effectiveGenres),
            BuildStudioSet(titleMetadata))
        {
            TmdbCollectionId = LoadCollectionIds([candidate]).GetValueOrDefault(candidate.Id),
            Credits = credits,
            OwnTags = candidate.Tags?.ToArray() ?? [],
            OfficialRating = candidate.OfficialRating,
            TitleMetadata = titleMetadata,
            EffectiveGenres = effectiveGenres
        };
    }

    private CandidateContentAffinity GetCapturedOrLiveContent(BaseItem candidate, IReadOnlyDictionary<Guid, CandidateContentAffinity> captured)
        => captured.TryGetValue(candidate.Id, out var content) ? content : ResolveContentAffinity(candidate);

    private CreditMetadataSnapshot CaptureCreditMetadata(BaseItem item)
    {
        IReadOnlyList<PersonInfo>? people;
        try
        {
            people = _libraryManager.GetPeople(item);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            people = null;
        }

        return CreditMetadataCapture.WithAvailableTitleMetadata(item, CreditMetadataCapture.Native(item, people, DateTime.UtcNow), CachedTitleMetadata(item));
    }

    private TitleMetadataSnapshot? CachedTitleMetadata(BaseItem candidate)
        => _titleMetadataCache?.Get(_configService.GetConfiguration(), ResolveTitleTmdbId(candidate), candidate is Series ? "tv" : TmdbLibraryMapper.MovieMediaType, TitleProviderIdentity.Tvdb(candidate), TitleProviderIdentity.Imdb(candidate));

    private Dictionary<Guid, int> LoadCollectionIds(IEnumerable<BaseItem> candidates)
    {
        var items = candidates.ToArray();
        if (!items.Any(ContentAffinityResolver.NeedsCollectionEvidence))
        {
            return items.ToDictionary(item => item.Id, item => ContentAffinityResolver.ResolveTmdbCollectionId(item));
        }

        try
        {
            var collections = (_libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.BoxSet], Recursive = true }) ?? [])
                .OfType<MediaBrowser.Controller.Entities.Movies.BoxSet>().ToArray();
            return CollectionMembershipResolver.CollectionIds(items, collections, _linkedChildren is null ? null : id => _linkedChildren.GetLinkedChildrenIds(id, (int)LinkedChildType.Manual));
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            return items.ToDictionary(item => item.Id, item => ContentAffinityResolver.ResolveTmdbCollectionId(item));
        }
    }

    /// <summary>
    ///     Aligns a pre-resolved billing-weight map to a people-name set (the same set cached as PeopleNames), producing an index-aligned weight list for parity-safe consumption at training time.
    /// </summary>
    /// <param name="billing">The candidate's pre-resolved name -> billing-weight map.</param>
    /// <param name="alignedNames">The people names the weights must align to; null/empty -> empty result.</param>
    /// <returns>Billing weights aligned to <paramref name="alignedNames"/> in enumeration order.</returns>
    private static List<double> AlignBillingToNames(Dictionary<string, double> billing, HashSet<string>? alignedNames)
    {
        if (alignedNames is null || alignedNames.Count == 0)
        {
            return [];
        }

        var weights = new List<double>(alignedNames.Count);
        foreach (var name in alignedNames)
        {
            weights.Add(billing.TryGetValue(name, out var w) ? w : 0.0);
        }

        return weights;
    }

    /// <summary>
    ///     Builds a library-wide genre/studio IDF (inverse document frequency) rarity table, normalized to [0, 1], where ubiquitous genres/studios score near 0 and rare ones near 1.
    /// </summary>
    /// <param name="items">The candidate Movie/Series items to count over, already scoped to the allowed libraries.</param>
    /// <returns>A case-insensitive genre/studio -> normalized-IDF map (empty when unavailable).</returns>
    internal Dictionary<string, double> BuildGenreStudioIdfTable(IReadOnlyList<BaseItem> items)
        => BuildGenreStudioIdfTable(items, item => ResolveEffectiveGenres(item, CachedTitleMetadata(item)));

    private Dictionary<string, double> BuildGenreStudioIdfTable(IReadOnlyList<BaseItem> items, Func<BaseItem, IReadOnlyList<string>> genresOf, Func<BaseItem, TitleMetadataSnapshot?>? producerMetadata = null)
    {
        var table = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // Count genres and studios from the candidate items already loaded for scoring, which are
            // scoped to the allowed libraries by path. The repository facet aggregation counts by
            // ancestor chain instead, so an excluded library nested under an allowed root would slip
            // into the counts, and it would also re-scan the library a second time. Candidates are only
            // ever movies and series, so counting the population the prior actually scores also keeps
            // episodes (which inherit their series' genres) from deflating the rarity.
            var rawIdf = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var maxIdf = 0.0;

            // Fold each facet's per-term IDF into the shared table. Keep the higher IDF when a term appears in
            // both facets (defensive; keys rarely collide) and track the running maximum for normalization.
            foreach (var facet in new[] { ComputeFacetIdf(items, item => GenreNormalizer.Set(genresOf(item)).ToArray()), ComputeFacetIdf(items, item => ProducerEvidence.Keys(producerMetadata is null ? CachedTitleMetadata(item) : producerMetadata(item))) })
            {
                foreach (var (name, idf) in facet)
                {
                    if (!rawIdf.TryGetValue(name, out var existing) || idf > existing)
                    {
                        rawIdf[name] = idf;
                    }

                    if (idf > maxIdf)
                    {
                        maxIdf = idf;
                    }
                }
            }

            if (rawIdf.Count == 0 || maxIdf <= 0.0)
            {
                return table; // empty -> neutral 0.0 downstream (no division by zero)
            }

            // Normalize to [0,1] so the prior is comparable to the other bounded features.
            foreach (var (name, idf) in rawIdf)
            {
                table[name] = Math.Clamp(idf / maxIdf, 0.0, 1.0);
            }

            return table;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(
                LogCategory,
                $"Failed to build genre/studio IDF table; GenreStudioIdfPrior will be neutral. {ex.Message}",
                logger: _logger);
            return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    ///     Computes the per-term IDF for one facet (genres or studios) over the candidate items. N is the number
    ///     of candidate documents and df the number of items carrying a term, with add-one smoothing so log(N/0)
    ///     never occurs and every IDF is finite and non-negative. A term present on every candidate is common,
    ///     not rare, so its IDF is near zero; a term on one candidate among many is rare and scores high.
    /// </summary>
    /// <param name="items">The candidate items to count over.</param>
    /// <param name="termsOf">Selects a single item's terms for this facet.</param>
    /// <returns>A case-insensitive term -> IDF map for the facet.</returns>
    private static Dictionary<string, double> ComputeFacetIdf(
        IReadOnlyList<BaseItem> items,
        Func<BaseItem, IReadOnlyList<string>?> termsOf)
    {
        var documentFrequency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (termsOf(item) is not { Count: > 0 } terms)
            {
                continue;
            }

            // A term counts once per item even if it repeats, so df stays a document frequency.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var term in terms.Where(term => !string.IsNullOrWhiteSpace(term) && seen.Add(term)))
            {
                documentFrequency[term] = documentFrequency.GetValueOrDefault(term) + 1;
            }
        }

        var idfByTerm = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        // N is the number of candidate documents. Using the distinct-term count instead would let a genre
        // present on every candidate score as rare whenever the library also carries many one-off terms.
        var n = items.Count;
        if (n == 0)
        {
            return idfByTerm;
        }

        foreach (var (name, df) in documentFrequency)
        {
            // add-one smoothing on the document frequency -> never log(N/0); df>=0 always.
            var idf = Math.Log((double)(n + 1) / (df + 1));
            if (!double.IsFinite(idf) || idf < 0.0)
            {
                idf = 0.0;
            }

            idfByTerm[name] = idf;
        }

        return idfByTerm;
    }

    /// <summary>
    ///     Computes subtitle language affinity between a candidate's available subtitle languages and the user's subtitle language profile.
    /// </summary>
    /// <param name="userProfile">The user's watch profile with subtitle language preferences.</param>
    /// <param name="candidate">The candidate item to evaluate.</param>
    /// <returns>A subtitle language affinity score between 0.1 and 1.0, or 0.5 if no data available.</returns>
    internal static double ComputeSubtitleLanguageAffinity(UserWatchProfile userProfile, BaseItem candidate)
    {
        // No subtitle language profile -> neutral
        if (userProfile.SubtitleLanguageProfile.Count == 0)
        {
            return 0.5;
        }

        var candidateLanguages = ResolveSubtitleLanguages(candidate);
        if (candidateLanguages.Count == 0)
        {
            return 0.5; // No subtitle stream info -> neutral
        }

        return Training.TrainingFeatureComputer.ComputeBestLanguageAffinity(
            candidateLanguages,
            userProfile.PrimarySubtitleLanguage,
            userProfile.PreferredSubtitleLanguages,
            userProfile.ToleratedSubtitleLanguages,
            userProfile.SubtitleLanguageProfile);
    }

    /// <summary>
    ///     Computes audio language affinity with a single-pass stream resolution. Resolves both audio and subtitle streams in one call to ResolveMediaLanguages, outputs the full result so the caller can reuse the subtitle portion without a second scan.
    /// </summary>
    /// <param name="context">The current user, access snapshot and language preferences.</param>
    /// <param name="candidate">The candidate item to evaluate.</param>
    /// <param name="cancellationToken">Cooperative cancellation during bounded episode sampling.</param>
    /// <param name="mediaLanguages">
    ///     Outputs the resolved media languages tuple so subtitle affinity can be computed
    ///     from the same data without a second stream scan.
    /// </param>
    /// <returns>A language affinity score between 0.1 and 1.0, or 0.5 if no data available.</returns>
    private double ComputeLanguageAffinityFromStreams(
        UserScoringContext context,
        BaseItem candidate,
        CancellationToken cancellationToken,
        out ResolvedMediaLanguages mediaLanguages)
    {
        var userProfile = context.Profile;
        mediaLanguages = ResolveMediaLanguages(candidate, context, cancellationToken);

        // No language profile -> neutral (monolingual library or new user)
        if (userProfile.LanguageProfile.Count == 0 || mediaLanguages.Audio.Count == 0)
        {
            return 0.5;
        }

        return Training.TrainingFeatureComputer.ComputeBestLanguageAffinity(
            mediaLanguages.Audio,
            userProfile.PrimaryLanguage,
            userProfile.PreferredLanguages,
            userProfile.ToleratedLanguages,
            userProfile.LanguageProfile);
    }

    /// <summary>
    ///     Computes subtitle language affinity from pre-resolved subtitle language codes. Companion to ComputeLanguageAffinityFromStreams - reuses the subtitle portion of the already-resolved media streams to avoid a second GetMediaStreams() call.
    /// </summary>
    /// <param name="userProfile">The user's watch profile with subtitle language preferences.</param>
    /// <param name="subtitleLanguages">Pre-resolved subtitle language codes from ResolveMediaLanguages().</param>
    /// <returns>A subtitle language affinity score between 0.1 and 1.0, or 0.5 if no data available.</returns>
    private static double ComputeSubtitleLanguageAffinityFromStreams(
        UserWatchProfile userProfile,
        List<string> subtitleLanguages)
    {
        if (userProfile.SubtitleLanguageProfile.Count == 0 || subtitleLanguages.Count == 0)
        {
            return 0.5;
        }

        return Training.TrainingFeatureComputer.ComputeBestLanguageAffinity(
            subtitleLanguages,
            userProfile.PrimarySubtitleLanguage,
            userProfile.PreferredSubtitleLanguages,
            userProfile.ToleratedSubtitleLanguages,
            userProfile.SubtitleLanguageProfile);
    }

    /// <summary>
    ///     Pre-computes BoxSet membership counts for the user's watched items using the pre-resolved candidateBoxSetLookup.
    /// </summary>
    /// <param name="history">Already-allowed captured watch rows.</param>
    /// <param name="candidateBoxSetLookup">Pre-resolved BoxSet IDs per candidate (sparse).</param>
    /// <param name="providerIds">Detached provider identities for verified BoxSet aliases.</param>
    /// <param name="allowedItems">Current permitted physical title IDs.</param>
    /// <returns>A dictionary mapping BoxSet ID to distinct engaged titles.</returns>
    internal static Dictionary<Guid, int> BuildWatchedBoxSetCounts(
        IEnumerable<WatchedItemInfo> history,
        Dictionary<Guid, List<Guid>> candidateBoxSetLookup,
        IReadOnlyDictionary<Guid, int>? providerIds = null,
        IReadOnlySet<Guid>? allowedItems = null)
        => CollectionMembershipResolver.WatchedCounts(history, candidateBoxSetLookup, providerIds, allowedItems);

    /// <summary>
    ///     Builds the candidateBoxSetLookup on-demand (for the single-user path when no cached snapshot exists).
    /// </summary>
    private static Dictionary<Guid, List<Guid>> BuildCandidateBoxSetLookupFresh(List<BaseItem> candidates)
    {
        var lookup = new Dictionary<Guid, List<Guid>>();
        foreach (var c in candidates)
        {
            var boxSets = ResolveBoxSetIds(c);
            if (boxSets.Count > 0)
            {
                lookup[c.Id] = boxSets;
            }
        }

        return lookup;
    }

    private Dictionary<Guid, List<Guid>> BuildCollectionLookup(
        List<BaseItem> candidates,
        out Dictionary<Guid, int> collectionIds,
        out bool membershipsComplete,
        out CollectionContinuationCatalog continuation,
        IReadOnlyList<BaseItem>? continuationTitles = null,
        Dictionary<Guid, int>? boxSetProviderIds = null)
    {
        var candidateIds = candidates.Select(candidate => candidate.Id).ToHashSet();
        var allTitles = candidates.Concat(continuationTitles ?? []).DistinctBy(item => item.Id).ToList();
        var lookup = BuildCandidateBoxSetLookupFresh(allTitles);
        continuation = CollectionContinuationCatalog.Empty;
        collectionIds = candidates.ToDictionary(item => item.Id, item => ContentAffinityResolver.ResolveTmdbCollectionId(item));
        membershipsComplete = candidates.Count == 0;
        if (candidates.Count == 0)
        {
            return [];
        }

        try
        {
            var queried = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.BoxSet],
                Recursive = true
            });
            if (queried is null)
            {
                return lookup.Where(pair => candidateIds.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
            }

            var collections = queried.OfType<MediaBrowser.Controller.Entities.Movies.BoxSet>().ToArray();
            if (boxSetProviderIds is not null)
            {
                foreach (var collection in collections)
                {
                    if (collection.Id != Guid.Empty && int.TryParse(collection.ProviderIds.GetValueOrDefault("Tmdb"), out var providerId) && providerId > 0)
                    {
                        boxSetProviderIds[collection.Id] = providerId;
                    }
                }
            }

            var incompleteSequences = new HashSet<Guid>();
            var complete = CollectionMembershipResolver.Merge(
                lookup,
                allTitles.Select(candidate => candidate.Id).ToHashSet(),
                collections,
                _linkedChildren is null ? null : id => _linkedChildren.GetLinkedChildrenIds(id, (int)LinkedChildType.Manual),
                ex => _pluginLog.LogWarning(LogCategory, "Collection relationship query failed; retaining linked-item and parent fallbacks.", ex, _logger),
                incompleteSequences);
            membershipsComplete = complete;
            collectionIds = candidates.ToDictionary(item => item.Id, item => ContentAffinityResolver.ResolveTmdbCollectionId(item, collections, lookup, complete));
            // A known member removed by path scope (or absent altogether) must not become an invisible gap.
            // Keep its collection neutral without importing excluded titles into serving or training.
            var sequenced = collections.Where(collection => !incompleteSequences.Contains(collection.Id)
                && int.TryParse(collection.ProviderIds.GetValueOrDefault("Tmdb"), out var id) && id > 0).Select(collection => collection.Id).ToHashSet();
            continuation = CollectionContinuationCatalog.Create(allTitles, lookup, sequenced, membershipsComplete);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(LogCategory, "Collection lookup failed; retaining parent memberships.", ex, _logger);
        }

        return lookup.Where(pair => candidateIds.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>
    ///     Returns the current candidate snapshot, refreshing under a single-flight gate when empty,
    ///     expired or built for a different current library scope.
    /// </summary>
    /// <returns>A fresh (or still-valid) snapshot. Never returns null.</returns>
    private CandidateSnapshot GetOrRefreshLiveSnapshot()
    {
        var libraryScope = GetCandidateLibraryScope();
        var snapshot = _cachedSnapshot;
        if (IsCurrentCandidateSnapshot(snapshot, libraryScope))
        {
            return snapshot!;
        }

        lock (_snapshotRefreshLock)
        {
            // Re-check under the lock: a competing thread may have completed a refresh while we waited.
            // Publishing the winner's snapshot makes the rest of the batch a no-op.
            snapshot = _cachedSnapshot;
            libraryScope = GetCandidateLibraryScope();
            if (IsCurrentCandidateSnapshot(snapshot, libraryScope))
            {
                return snapshot!;
            }

            var (candidates, seriesEpisodeCounts) = LoadCandidateItems(libraryScope, out var allMovies, out _);
            var peopleLookup = _similarityComputer.BuildCandidatePeopleLookup(candidates);
            var boxSetProviderIds = new Dictionary<Guid, int>();
            var boxSetLookup = BuildCollectionLookup(candidates, out var collectionIds, out _, out var continuation, allMovies, boxSetProviderIds);
            var producerState = CaptureProviderLookup();
            var contentAffinityLookup = BuildCandidateContentAffinityLookup(candidates, collectionIds, producerState);

            // Build the library-wide genre/studio IDF rarity table over these candidates and hand it to the
            // snapshot ctor so the table travels atomically with the candidate population it describes.
            var genreStudioIdf = BuildGenreStudioIdfTable(candidates, item => contentAffinityLookup.GetValueOrDefault(item.Id)?.EffectiveGenres ?? [], item => contentAffinityLookup.GetValueOrDefault(item.Id)?.TitleMetadata);

            // Increment inside the lock so the sequence is assigned atomically with the cache write,
            // preventing a race with the batch path's TryPublishSnapshot.
            var seq = Interlocked.Increment(ref _publicationSequence);
            var fresh = new CandidateSnapshot(
                candidates,
                peopleLookup,
                boxSetLookup,
                seriesEpisodeCounts,
                null,
                CommunityPopularityComputed: false, // live rebuild has no all-user data yet - first cold-start hit fills this in
                BatchGeneration: 0, // live-refresh writes carry BatchGeneration=0; for exploration-seed semantics only
                PublicationSequence: seq,
                ObservedSequence: seq, // built and published under the same lock; the guard never applies here
                DateTime.UtcNow,
                contentAffinityLookup,
                genreStudioIdf,
                libraryScope,
                continuation) { ProducerScope = producerState.Scope, ProducerLanguage = producerState.Language, ProducerStamp = producerState.Stamp, BoxSetProviderIds = boxSetProviderIds };

            // Republish so subsequent live requests hit the fresh cache without re-entering the slow path. Already inside the refresh lock, so a direct assignment is safe.
            RequireCurrentGeneration(fresh);
            _cachedSnapshot = fresh;
            return fresh;
        }
    }

    private bool IsCurrentCandidateSnapshot(CandidateSnapshot? snapshot, CandidateLibraryScope scope)
        => snapshot is not null && DateTime.UtcNow - snapshot.CreatedAtUtc <= CandidateSnapshotMaxAge && snapshot.LibraryScope.Matches(scope)
            && ProducerStateCurrent(snapshot.ProducerScope, snapshot.ProducerStamp, snapshot.ProducerLanguage);

    private ProviderLookup CaptureProviderLookup()
    {
        var source = _configService.GetConfiguration();
        static ArrInstanceConfig Copy(ArrInstanceConfig instance) => new() { Name = instance.Name, Url = instance.Url, ApiKey = instance.ApiKey, Libraries = instance.Libraries, SkipCertificateValidation = instance.SkipCertificateValidation };
        var configuration = new PluginConfiguration
        {
            SeerrUrl = source.SeerrUrl, SeerrApiKey = source.SeerrApiKey, SeerrSkipCertificateValidation = source.SeerrSkipCertificateValidation, TraktSourcingEnabled = source.TraktSourcingEnabled, SimklSourcingEnabled = source.SimklSourcingEnabled,
            RadarrInstances = source.GetEffectiveRadarrInstances().Select(Copy).ToList(),
            SonarrInstances = source.GetEffectiveSonarrInstances().Select(Copy).ToList()
        };
        var referenceTimeUtc = DateTime.UtcNow;
        var language = _titleMetadataCache?.MetadataLanguage;
        return new(configuration, language, referenceTimeUtc, _titleMetadataCache?.ProducerScope(configuration, language), _titleMetadataCache?.CaptureExclusionStamp());
    }

    private bool ProducerStateCurrent(string? scope, (long Revision, DateTime CapturedAtUtc, DateTime ValidUntilUtc)? stamp, string? language)
    {
        var currentLanguage = _titleMetadataCache?.MetadataLanguage;
        return language == currentLanguage && scope == _titleMetadataCache?.ProducerScope(_configService.GetConfiguration(), currentLanguage)
            && (stamp is null || _titleMetadataCache?.IsExclusionStampCurrent(stamp.Value) == true);
    }

    private void RequireCurrentGeneration(CandidateSnapshot snapshot)
    {
        if (!IsCurrentCandidateSnapshot(snapshot, GetCandidateLibraryScope()))
        {
            throw new InvalidOperationException("Recommendation source changed; delivery is deferred.");
        }
    }

    /// <summary>
    ///     Publishes a snapshot to _cachedSnapshot while enforcing monotonic ordering by PublicationSequence.
    /// </summary>
    /// <param name="candidate">The snapshot the caller would like to publish.</param>
    private void TryPublishSnapshot(CandidateSnapshot candidate)
    {
        lock (_snapshotRefreshLock)
        {
            if (!IsCurrentCandidateSnapshot(candidate, GetCandidateLibraryScope()))
            {
                return;
            }

            // Stale-guard: reject if a strictly-newer snapshot was published AFTER this candidate's builder observed the sequence counter (candidate.ObservedSequence, captured at build-start before the slow load).
            var current = _cachedSnapshot;
            if (current is not null && current.PublicationSequence > candidate.ObservedSequence)
            {
                return;
            }

            // Assign the sequence and write atomically under the lock so the batch path (which builds
            // outside the lock) cannot race a concurrent live-refresh into an out-of-order sequence.
            var seq = Interlocked.Increment(ref _publicationSequence);
            _cachedSnapshot = candidate with { PublicationSequence = seq };
        }
    }

    /// <summary>
    ///     Test seam: directly publishes a snapshot with the given sequence number, bypassing the auto-increment inside TryPublishSnapshot.
    /// </summary>
    /// <param name="publicationSequence">The exact sequence number to stamp on the snapshot.</param>
    /// <returns><c>true</c> if the snapshot was published; <c>false</c> if a newer one was already present.</returns>
    internal bool TryPublishSnapshotForTest(long publicationSequence)
    {
        var snapshot = new CandidateSnapshot(
            [], [], [], [], null, false, 0, publicationSequence, publicationSequence, DateTime.UtcNow, [], null, GetCandidateLibraryScope(), CollectionContinuationCatalog.Empty);

        lock (_snapshotRefreshLock)
        {
            var current = _cachedSnapshot;
            if (current is not null && current.PublicationSequence > snapshot.PublicationSequence)
            {
                return false;
            }

            _cachedSnapshot = snapshot;
            return true;
        }
    }

    /// <summary>
    ///     Reads the community-popularity map from the snapshot, computing it on-demand when the snapshot has none and caching the result back onto _cachedSnapshot so subsequent cold-start hits get an O(1) hand-off.
    /// </summary>
    /// <param name="snapshot">The snapshot returned by <see cref="GetOrRefreshLiveSnapshot"/>.</param>
    /// <returns>
    ///     The community-popularity map, or <c>null</c> when fewer than two users have any watch
    ///     history (callers fall back to rating + recency).
    /// </returns>
    private Dictionary<Guid, int>? GetOrBuildCommunityPopularity(CandidateSnapshot snapshot)
    {
        if (snapshot.CommunityPopularityComputed)
        {
            // Already computed (may legitimately be null in single-user deployments). Reuse verbatim.
            return snapshot.CommunityPopularity;
        }

        var built = BuildCommunityPopularityForColdStart();

        // Publish the result back so subsequent cold-start requests on this snapshot skip the O(U×M) scan.
        lock (_snapshotRefreshLock)
        {
            if (ReferenceEquals(_cachedSnapshot, snapshot))
            {
                _cachedSnapshot = snapshot with
                {
                    CommunityPopularity = built,
                    CommunityPopularityComputed = true
                };
            }
        }

        return built;
    }

    /// <summary>
    ///     Computes the CollectionProgressionBoost for a candidate during live inference. Uses the pre-computed watchedBoxSetCounts for O(1) lookup instead of per-candidate parent traversal.
    /// </summary>
    /// <param name="candidateBoxSetIds">Pre-resolved BoxSet IDs for the candidate (from ResolveBoxSetIds).</param>
    /// <param name="watchedBoxSetCounts">Pre-computed BoxSet ID -> watched member count mapping.</param>
    /// <returns>A boost value between 0.0 and 1.0, or 0.0 if not in any collection.</returns>
    private static double ComputeCollectionProgressionBoostLive(
        List<Guid> candidateBoxSetIds,
        Dictionary<Guid, int> watchedBoxSetCounts)
    {
        if (watchedBoxSetCounts.Count == 0 || candidateBoxSetIds.Count == 0)
        {
            return 0.0;
        }

        // Find the best progression signal across the candidate's BoxSets. The formula is delegated
        // to EngineConstants so the training path uses the same implementation (train/serve parity).
        var bestBoost = 0.0;
        foreach (var boxSetId in candidateBoxSetIds)
        {
            if (!watchedBoxSetCounts.TryGetValue(boxSetId, out var watchedCount))
            {
                continue;
            }

            var boost = EngineConstants.ComputeCollectionProgressionBoost(watchedCount);
            if (boost > bestBoost)
            {
                bestBoost = boost;
            }
        }

        return bestBoost;
    }

    /// <summary>
    ///     Returns the highest watched-sibling count across the candidate's box-sets, used only as a reason anchor (not scoring). The boost in <see cref="ComputeCollectionProgressionBoostLive"/> is monotonic non-decreasing in the count, so the max-count box-set is always a max-boost box-set: the displayed count can never come from a different box-set than the one that drove the score. The count intentionally includes played, started, and favorited siblings (so the reason says "explored", not "watched"), and is a lower bound because only box-sets present in the candidate lookup are counted.
    /// </summary>
    private static int ResolveWatchedSiblingCount(
        List<Guid> candidateBoxSetIds,
        Dictionary<Guid, int> watchedBoxSetCounts)
    {
        var best = 0;
        foreach (var boxSetId in candidateBoxSetIds)
        {
            if (watchedBoxSetCounts.TryGetValue(boxSetId, out var count) && count > best)
            {
                best = count;
            }
        }

        return best;
    }

    /// <summary>
    ///     Builds the concrete anchors that let the reason resolver name a signal (collection, country, writer, tag, language, era). Each named anchor is populated only when its own feature fired positively, so the resolver never claims a signal that did not contribute to the score. Pure read of already-resolved per-candidate data; no library calls.
    /// </summary>
    private static ReasonAnchorContext BuildReasonAnchors(
        BaseItem candidate,
        CandidateFeatures features,
        CandidateContentAffinity content,
        List<Guid> candidateBoxSetIds,
        Dictionary<Guid, int> watchedBoxSetCounts,
        ReasonAnchorSources sources)
    {
        return new ReasonAnchorContext(
            CollectionName: features.FranchiseAffinity > 0.0 ? content.TmdbCollectionName : null,
            WatchedSiblingCount: ResolveWatchedSiblingCount(candidateBoxSetIds, watchedBoxSetCounts),
            MatchedCountry: features.ProductionLocationAffinity > 0.0
                ? CountryIdentity.FirstPreferred(content.ProductionCountries, sources.PreferredCountries)
                : null,
            MatchedWriter: features.WriterAffinity > 0.0
                ? FirstPreferred(content.Writers, sources.PreferredWriterWeights)
                : null,
            MatchedTag: features.InheritedTagSimilarity > 0.0
                ? content.InheritedTags.FirstOrDefault(sources.PreferredInheritedTags.Contains)
                : null,
            MatchedLanguage: features.LanguageAffinity > NeutralLanguageAffinity
                ? FirstPreferredLanguage(sources.CandidateAudioLanguages, sources.UserProfile)
                : null,
            ReleaseEra: ResolveReleaseEra(candidate.ProductionYear));
    }

    /// <summary>Returns the first candidate value present in a preference-weight map, or null.</summary>
    private static string? FirstPreferred(
        IReadOnlyList<string> candidateValues,
        IReadOnlyDictionary<string, double> preferred)
    {
        return preferred.Count == 0
            ? null
            : candidateValues.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && preferred.ContainsKey(v));
    }

    /// <summary>Returns the first candidate audio language at the user's primary or preferred tier, or null.</summary>
    /// <param name="candidateAudioLanguages">The candidate's audio language codes.</param>
    /// <param name="userProfile">The user's watch profile supplying primary and preferred language tiers.</param>
    /// <returns>The first candidate language at the primary or preferred tier, or <c>null</c>.</returns>
    internal static string? FirstPreferredLanguage(List<string> candidateAudioLanguages, UserWatchProfile userProfile)
    {
        if (userProfile.LanguageProfile.Count == 0)
        {
            return null;
        }

        // Descriptive primary usage can be forced. Only an actual active choice
        // may explain a positive preference tier; tolerated availability is not taste.
        return candidateAudioLanguages.FirstOrDefault(l =>
            !string.IsNullOrWhiteSpace(l)
            && userProfile.PreferredLanguages.Contains(l)
            && userProfile.LanguageProfile.TryGetValue(l, out var entry) && entry is { ChosenCount: > 0 });
    }

    /// <summary>Formats a production year as a decade era label (e.g. "2010s"), or null when unknown.</summary>
    private static string? ResolveReleaseEra(int? productionYear)
    {
        if (productionYear is not { } year || year < 1900)
        {
            return null;
        }

        var decade = year - (year % 10);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{decade}s");
    }

    /// <summary>
    ///     Updates "Requested + Watched" status in the discovery feedback store.
    /// </summary>
    /// <param name="cancellationToken">Token for cooperative cancellation.</param>
    private bool UpdateDiscoveryWatchedStatus(CancellationToken cancellationToken)
    {
        try
        {
            Collection<UserWatchProfile>? recoveryProfiles = null;
            IReadOnlyList<DiscoveryFeedbackResult> allFeedback;
            try
            {
                allFeedback = _discoveryFeedbackStore.LoadAll();
            }
            catch (IOException)
            {
                // Training reads correctly withhold incomplete outcomes. Recovery must
                // still be able to resubmit Jellyfin-confirmed watches from the serving
                // snapshot; otherwise one rejected watch would prevent its own retry.
                recoveryProfiles = _watchHistoryService.GetAllUserWatchProfiles();
                allFeedback = recoveryProfiles.Select(profile => _discoveryFeedbackStore.LoadForUser(profile.UserId))
                    .OfType<DiscoveryFeedbackResult>().ToArray();
            }

            if (allFeedback.Count == 0)
            {
                _discoveryFeedbackStore.LoadAll();
                return true;
            }

            // Build a TMDb ID -> watched set per user.
            // Query library items once and resolve their TMDb provider IDs,
            // then cross-reference with each user's watched items.
            var allProfiles = recoveryProfiles ?? _watchHistoryService.GetAllUserWatchProfiles();
            var profileById = new Dictionary<Guid, UserWatchProfile>(allProfiles.Count);
            foreach (var p in allProfiles)
            {
                profileById.TryAdd(p.UserId, p);
            }

            // Build Jellyfin ItemId -> TMDb ID and ItemId -> MediaType mappings from library items.
            // Only load movies + series (same as LoadCandidateItems) to avoid excessive queries.
            var libraryItems = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series]
            });

            BuildTmdbMappings(libraryItems, cancellationToken, out var tmdbIdByItemId, out var mediaTypeByItemId);

            if (tmdbIdByItemId.Count == 0)
            {
                _discoveryFeedbackStore.LoadAll();
                return true;
            }

            // For each user in the feedback store, resolve which (TmdbId, MediaType) they've watched
            foreach (var feedback in allFeedback.Where(f => f.Entries.Any(e => e.RequestedAtUtc.HasValue && !e.HasCertifiedPostRequestPlayback)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var requested = feedback.Entries.Where(entry => entry.RequestedAtUtc.HasValue && !entry.HasCertifiedPostRequestPlayback)
                    .GroupBy(entry => (entry.TmdbId, MediaType: string.Equals(entry.MediaType, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : TmdbLibraryMapper.MovieMediaType))
                    .ToDictionary(group => group.Key, group => group.OrderByDescending(entry => entry.RequestedAtUtc).First());
                if (!UpdateWatchedStatusForUser(feedback.UserId, profileById, tmdbIdByItemId, mediaTypeByItemId, requested, cancellationToken))
                {
                    return false;
                }
            }

            // A successful individual watch cannot certify unrelated rejected receipts.
            // Fitting proceeds only after the store supplies a complete training view.
            _discoveryFeedbackStore.LoadAll();
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Discovery watched-status update failed (non-critical; HResult: {ex.HResult}).",
                _logger);
            return false;
        }
    }

    /// <summary>
    ///     Builds the Jellyfin ItemId -> TMDb ID and ItemId -> MediaType mappings from the loaded library items.
    /// </summary>
    /// <param name="libraryItems">The movie + series library items.</param>
    /// <param name="cancellationToken">Token for cooperative cancellation.</param>
    /// <param name="tmdbIdByItemId">Receives the ItemId -> TMDb ID mapping.</param>
    /// <param name="mediaTypeByItemId">Receives the ItemId -> media type ("tv"/"movie") mapping.</param>
    private static void BuildTmdbMappings(
        IReadOnlyList<BaseItem> libraryItems,
        CancellationToken cancellationToken,
        out Dictionary<Guid, int> tmdbIdByItemId,
        out Dictionary<Guid, string> mediaTypeByItemId)
    {
        tmdbIdByItemId = new Dictionary<Guid, int>();
        mediaTypeByItemId = new Dictionary<Guid, string>();
        foreach (var item in libraryItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (TmdbLibraryMapper.TryGetTmdbId(item, out var tmdbId))
            {
                tmdbIdByItemId.TryAdd(item.Id, tmdbId);
                mediaTypeByItemId.TryAdd(item.Id, item is Series ? "tv" : TmdbLibraryMapper.MovieMediaType);
            }
        }
    }

    /// <summary>
    ///     Resolves the (TmdbId, MediaType) set a single user has watched and marks matching discovery feedback entries as watched.
    /// </summary>
    /// <param name="userId">The user id to update.</param>
    /// <param name="profileById">Watch profiles keyed by user id.</param>
    /// <param name="tmdbIdByItemId">ItemId -> TMDb ID mapping.</param>
    /// <param name="mediaTypeByItemId">ItemId -> media type mapping.</param>
    /// <param name="requestedItems">This user's confirmed, not-yet-watched feedback titles; unrelated library watches cannot become rejected receipts.</param>
    /// <param name="cancellationToken">Scheduled-task cancellation for the bounded feedback wait.</param>
    private bool UpdateWatchedStatusForUser(
        Guid userId,
        Dictionary<Guid, UserWatchProfile> profileById,
        Dictionary<Guid, int> tmdbIdByItemId,
        Dictionary<Guid, string> mediaTypeByItemId,
        Dictionary<(int TmdbId, string MediaType), DiscoveryFeedbackEntry> requestedItems,
        CancellationToken cancellationToken)
    {
        try
        {
            // Find the user's watch profile via O(1) dictionary lookup
            if (!profileById.TryGetValue(userId, out var userProfile))
            {
                return true;
            }

            // Collect composite (TmdbId, MediaType) keys of items this user has watched.
            // MediaType resolved from library item type (Movie -> "movie", Series -> "tv").
            var referenceTime = DateTime.UtcNow;
            var watchedItems = CollectWatchedTmdbKeys(userProfile, tmdbIdByItemId, mediaTypeByItemId, requestedItems, referenceTime);
            // No-op watches are not lost discovery outcomes. Restrict receipts to
            // this user's requested titles so large libraries cannot saturate the
            // bounded rejection ledger with unrelated played movie/TV identities.
            watchedItems = watchedItems.Where(item => requestedItems.ContainsKey(item.Key)).ToDictionary(item => item.Key, item => item.Value);

            if (watchedItems.Count > 0)
            {
                // Snapshot membership preserves consumed-title exclusions, but only a separate completion event can certify chronology.
                var saved = _discoveryFeedbackStore.MarkWatchedAsync(userId, watchedItems.Keys.ToHashSet(), cancellationToken).GetAwaiter().GetResult();
                if (!saved)
                {
                    _pluginLog.LogWarning(LogCategory, "Discovery watched membership reconciliation is incomplete; completion and fitting deferred.", null, _logger);
                    return false;
                }

                var completed = watchedItems.Where(item => item.Value is { } completion && completion.CompletedAtUtc <= referenceTime).ToDictionary(item => item.Key, item => item.Value!.Value);
                if (completed.Count > 0)
                {
                    saved = _discoveryFeedbackStore.MarkWatchedAsync(userId, completed, cancellationToken).GetAwaiter().GetResult();
                }

                if (!saved)
                {
                    _pluginLog.LogWarning(LogCategory, "Discovery watched-state reconciliation is incomplete; fitting deferred.", null, _logger);
                }

                return saved;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Could not update discovery watched status (HResult: {ex.HResult}).",
                _logger);
            return false;
        }
    }

    /// <summary>
    ///     Retains actual dates for Jellyfin-confirmed played titles; undated membership, favorites and partial episodes cannot certify chronology.
    /// </summary>
    private static Dictionary<(int TmdbId, string MediaType), ConfirmedCompletionEvidence?> CollectWatchedTmdbKeys(
        UserWatchProfile userProfile,
        Dictionary<Guid, int> tmdbIdByItemId,
        Dictionary<Guid, string> mediaTypeByItemId,
        Dictionary<(int TmdbId, string MediaType), DiscoveryFeedbackEntry> requests,
        DateTime referenceTime)
    {
        var watchedItems = new Dictionary<(int TmdbId, string MediaType), ConfirmedCompletionEvidence?>();
        foreach (var w in userProfile.WatchedItems.Where(w => w.Played))
        {
            var played = w.ConfirmedCompletion;
            if (tmdbIdByItemId.TryGetValue(w.ItemId, out var tmdbId))
            {
                var mt = mediaTypeByItemId.TryGetValue(w.ItemId, out var resolved) ? resolved : TmdbLibraryMapper.MovieMediaType;
                var key = (tmdbId, mt);
                RetainLatestCompletion(watchedItems, key, played, requests.GetValueOrDefault(key), referenceTime);
            }

            // Also check series-level TMDb IDs (for TV shows)
            if (w.SeriesId.HasValue && tmdbIdByItemId.TryGetValue(w.SeriesId.Value, out var seriesTmdbId))
            {
                var key = (seriesTmdbId, "tv");
                RetainLatestCompletion(watchedItems, key, played, requests.GetValueOrDefault(key), referenceTime);
            }
        }

        return watchedItems;
    }

    private static void RetainLatestCompletion(
        Dictionary<(int TmdbId, string MediaType), ConfirmedCompletionEvidence?> watchedItems,
        (int TmdbId, string MediaType) key,
        ConfirmedCompletionEvidence? played,
        DiscoveryFeedbackEntry? request,
        DateTime referenceTime)
    {
        if (!watchedItems.TryGetValue(key, out var previous) || (played.HasValue && (!previous.HasValue || IsLaterCompletion(played.Value, previous.Value, request, referenceTime))))
        {
            watchedItems[key] = played;
        }
    }

    private static bool IsLaterCompletion(ConfirmedCompletionEvidence candidate, ConfirmedCompletionEvidence previous, DiscoveryFeedbackEntry? request, DateTime referenceTime)
    {
        var candidateEligible = IsPostRequestCompletion(candidate, request, referenceTime);
        var previousEligible = IsPostRequestCompletion(previous, request, referenceTime);
        if (candidateEligible != previousEligible)
        {
            return candidateEligible;
        }

        if (candidate.Epoch == previous.Epoch)
        {
            return candidate.Sequence > previous.Sequence;
        }

        // Sequences only order one epoch. A request's own source proof takes priority over stale retained episodes.
        var requestEpoch = request?.RequestCompletionBaseline?.Epoch;
        if (requestEpoch.HasValue && (candidate.Epoch == requestEpoch || previous.Epoch == requestEpoch))
        {
            return candidate.Epoch == requestEpoch;
        }

        return candidate.CompletedAtUtc > previous.CompletedAtUtc
            || (candidate.CompletedAtUtc == previous.CompletedAtUtc && candidate.Epoch.CompareTo(previous.Epoch) > 0);
    }

    private static bool IsPostRequestCompletion(ConfirmedCompletionEvidence completion, DiscoveryFeedbackEntry? request, DateTime referenceTime)
        => request?.RequestedAtUtc is { } requestedAt && request.RequestCompletionBaseline is { } baseline
            && completion.Epoch == baseline.Epoch && completion.Sequence > baseline.Sequence
            && completion.CompletedAtUtc > requestedAt && completion.CompletedAtUtc <= referenceTime;

    /// <summary>
    ///     Builds the community-popularity map (itemId -> number of users who have watched it) used by GenerateColdStartRecommendations from the current watch profiles.
    /// </summary>
    private Dictionary<Guid, int>? BuildCommunityPopularityForColdStart()
    {
        var allProfiles = _watchHistoryService.GetAllUserWatchProfiles();
        if (allProfiles.Count < 2)
        {
            return null;
        }

        var userSets = CollaborativeFilter.PrecomputeUserWatchSets(allProfiles);
        return BuildCommunityPopularityMap(userSets);
    }

    /// <summary>
    ///     Shared community-popularity computation used by both the batch path (GetAllRecommendations) and the live cold-start path (BuildCommunityPopularityForColdStart).
    /// </summary>
    /// <param name="userSets">Precomputed user watch sets (from <see cref="CollaborativeFilter.PrecomputeUserWatchSets"/>).</param>
    /// <returns>
    ///     The community-popularity map, or <c>null</c> when fewer than two users have any
    ///     watch history. Callers treat <c>null</c> as "fall back to the classic rating +
    ///     recency cold-start formula".
    /// </returns>
    private static Dictionary<Guid, int>? BuildCommunityPopularityMap(
        IReadOnlyDictionary<Guid, HashSet<Guid>> userSets)
    {
        // Require at least two users with actual watch data: PrecomputeUserWatchSets keeps empty profiles, so a plain Count > 1 on the outer dictionary would enable the prior when only one user has data (that user's own set would be "the community").
        var usersWithHistory = 0;
        foreach (var userSet in userSets.Values)
        {
            if (userSet.Count > 0 && ++usersWithHistory >= 2)
            {
                break;
            }
        }

        if (usersWithHistory < 2)
        {
            return null;
        }

        var popularity = new Dictionary<Guid, int>();
        foreach (var userSet in userSets.Values)
        {
            foreach (var itemId in userSet)
            {
                popularity.TryGetValue(itemId, out var count);
                popularity[itemId] = count + 1;
            }
        }

        return popularity;
    }

    /// <summary>
    ///     Deterministic, process-independent seed from a Guid and an integer suffix (e.g. UTC day number).
    /// </summary>
    /// <param name="id">The user (or entity) identifier.</param>
    /// <param name="suffix">A secondary integer key (UTC day number, batch generation, ...).</param>
    /// <returns>A deterministic 32-bit seed for RNG consumers.</returns>
    internal static int ComputeStableSeed(Guid id, int suffix)
    {
        // FNV-1a over the raw Guid bytes: process-stable (no hash randomisation), cheap, no external dependency.
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        unchecked
        {
            var hash = (int)2166136261u;
            foreach (var b in bytes)
            {
                hash ^= b;
                hash *= 16777619;
            }

            return hash ^ suffix;
        }
    }

    /// <summary>
    ///     Reads the persisted batch-generation counter from disk. Best-effort: missing file, bad content, or IO trouble all fall back to 0 so the engine still boots.
    /// </summary>
    private int LoadPersistedBatchGeneration()
    {
        try
        {
            var path = ResolveBatchGenerationFilePath();
            if (path is null || !File.Exists(path))
            {
                return 0;
            }

            var raw = File.ReadAllText(path);
            return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
                ? value
                : 0;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Could not load persisted batch generation, starting at 0: {ex.Message}",
                _logger);
            return 0;
        }
    }

    /// <summary>
    ///     Writes the current batch-generation counter to disk. Best-effort: a failure here never blocks the batch - worst case is a repeated seed after the next reload, which is the state we started from.
    /// </summary>
    private void PersistBatchGeneration(int value)
    {
        try
        {
            var path = ResolveBatchGenerationFilePath();
            if (path is null)
            {
                return;
            }

            AtomicFile.WriteAllText(path, value.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogDebug(
                LogCategory,
                $"Could not persist batch generation {value}: {ex.Message}",
                _logger);
        }
    }

    private static string? ResolveBatchGenerationFilePath()
    {
        // DataFolderPath accessed from Plugin.Instance; cached in constructor to be considered.
        var dataFolder = Plugin.Instance?.DataFolderPath;
        return string.IsNullOrEmpty(dataFolder) ? null : Path.Join(dataFolder, BatchGenerationFileName);
    }

    /// <summary>
    ///     Returns true when the candidate's parental rating exceeds the user's maximum, or when the candidate has no rating at all.
    /// </summary>
    private static bool ExceedsMaxRating(BaseItem candidate, int? maxRating)
    {
        if (!maxRating.HasValue)
        {
            return false;
        }

        return !candidate.InheritedParentalRatingValue.HasValue
               || candidate.InheritedParentalRatingValue.Value > maxRating.Value;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_strategy is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _trainingService.Dispose();
    }

    private readonly record struct GenerationSelectionContext(int? Seed = null, bool IncludePlaylistPool = false, Action<RecommendationResult, IScoringStrategy?>? ObserveSelection = null);

    /// <summary>Per-pass ranking accumulators populated while scoring candidates against a pinned user context.</summary>
    private sealed class CandidateRankingState
    {
        /// <summary>Gets or sets the accumulating scored-candidate list.</summary>
        public List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> Scored { get; set; } = new();

        /// <summary>Gets or sets the set of candidates with coherent content eligibility.</summary>
        public HashSet<Guid> ContentEligible { get; set; } = new();

        /// <summary>Gets or sets the set of eligible candidates with coherent content support.</summary>
        public HashSet<Guid> ContentSupported { get; set; } = new();

        /// <summary>Gets or sets the taste-lane mapping for supported candidates.</summary>
        public Dictionary<Guid, Guid> TasteLanes { get; set; } = new();

        /// <summary>Gets or sets the set of candidates retained as interests.</summary>
        public HashSet<Guid> RetainedInterests { get; set; } = new();

        /// <summary>Gets or sets the accumulating ranking-trace entries.</summary>
        public Dictionary<Guid, CandidateRankingEntry> RankingTrace { get; set; } = new();
    }

    /// <summary>Watched identifiers applied by the candidate skip rules during one scoring pass.</summary>
    private sealed record WatchedCandidateKeys(
        HashSet<Guid> WatchedIds,
        HashSet<Guid> WatchedSeriesIds,
        HashSet<(int TmdbId, string MediaType)> WatchedTmdbKeys);

    /// <summary>
    ///     Init-only prediction context shared by initial ranking and selected-snapshot scoring. Prepared
    ///     maps are reused by reference: this context is allocated once per user, never per candidate.
    /// </summary>
    private sealed class UserScoringContext
    {
        /// <summary>Gets the current user's watch profile.</summary>
        public required UserWatchProfile Profile { get; init; }

        /// <summary>Gets the strategy used for this prediction.</summary>
        public required IScoringStrategy Strategy { get; init; }

        /// <summary>Gets the user's exploration offset.</summary>
        public required double AlphaOffset { get; init; }

        /// <summary>Gets the prepared genre preference vector.</summary>
        public required Dictionary<string, double> GenrePreferences { get; init; }

        /// <summary>Gets the squared genre-vector norm.</summary>
        public required double GenreNormSq { get; init; }

        /// <summary>Gets the user's collaborative item scores.</summary>
        public required Dictionary<Guid, double> CoOccurrence { get; init; }

        /// <summary>Gets the finite collaborative-score ceiling.</summary>
        public required double CollaborativeMax { get; init; }

        /// <summary>Gets the user's average preferred production year.</summary>
        public required double AverageYear { get; init; }

        /// <summary>Gets the preferred studios used by features and reasons.</summary>
        public required HashSet<string> PreferredStudios { get; init; }

        /// <summary>Gets captured, title-balanced production-company and content-context evidence.</summary>
        public ProducerPreferenceProfile ProducerPreferences { get; init; } = ProducerPreferenceProfile.Empty;

        /// <summary>Gets the preferred people used by readable reasons.</summary>
        public required HashSet<string> PreferredPeople { get; init; }

        /// <summary>Gets the shared weighted people preferences used by similarity and billing.</summary>
        public required IReadOnlyDictionary<string, double> PreferredPeopleWeights { get; init; }

        /// <summary>Gets typed credit affinity and conflict-aware display evidence from this same boundary.</summary>
        public required CreditPreferenceProfile CreditPreferences { get; init; }

        /// <summary>Gets person identity keys for shared series-affinity derivation without changing its formula.</summary>
        public required Dictionary<Guid, HashSet<string>> TypedPeopleLookup { get; init; }

        /// <summary>Gets the prepared top-K average people weight.</summary>
        public required double AveragePreferredPeopleWeight { get; init; }

        /// <summary>Gets the preferred tags.</summary>
        public required HashSet<string> PreferredTags { get; init; }

        /// <summary>Gets the detached thematic and weak audience context for this user only.</summary>
        public ContentFitProfile ContentFit { get; init; } = ContentFitProfile.Empty;

        /// <summary>Gets next unfinished movie titles from verified collection release sequences for this user only.</summary>
        public Dictionary<Guid, double> CollectionContinuation { get; init; } = [];

        /// <summary>Gets the candidate snapshot's people lookup.</summary>
        public required Dictionary<Guid, HashSet<string>> PeopleLookup { get; init; }

        /// <summary>Gets the prepared genre-exposure analysis.</summary>
        public required PreferenceBuilder.GenreExposureAnalysis GenreExposure { get; init; }

        /// <summary>Gets the watched-item genre sets for neighbour similarity.</summary>
        public required List<HashSet<string>> WatchedGenreSets { get; init; }

        /// <summary>Gets the watched-item people sets for neighbour similarity.</summary>
        public required List<HashSet<string>> WatchedPeopleSets { get; init; }

        /// <summary>Gets the watched-item studio sets for neighbour similarity.</summary>
        public required List<HashSet<string>> WatchedStudioSets { get; init; }

        /// <summary>Gets the watched-item counts per BoxSet.</summary>
        public required Dictionary<Guid, int> WatchedBoxSetCounts { get; init; }

        /// <summary>Gets the candidate snapshot's BoxSet membership lookup.</summary>
        public required Dictionary<Guid, List<Guid>> CandidateBoxSetLookup { get; init; }

        /// <summary>Gets the candidate snapshot's prepared content metadata.</summary>
        public required Dictionary<Guid, CandidateContentAffinity> ContentAffinityLookup { get; init; }

        /// <summary>Gets native title IDs captured before ranking, retaining actual unknown identities.</summary>
        public IReadOnlyDictionary<Guid, int> NativeTitleIdentities { get; init; } = new Dictionary<Guid, int>();

        /// <summary>Gets the user's franchise preferences.</summary>
        public required IReadOnlyDictionary<string, double> PreferredFranchises { get; init; }

        /// <summary>Gets the user's production-country preferences.</summary>
        public required IReadOnlyDictionary<string, double> PreferredCountries { get; init; }

        /// <summary>Gets the user's inherited-tag preferences.</summary>
        public required HashSet<string> PreferredInheritedTags { get; init; }

        /// <summary>Gets the user's weighted writer preferences.</summary>
        public required IReadOnlyDictionary<string, double> PreferredWriterWeights { get; init; }

        /// <summary>Gets the prepared top-K average writer weight.</summary>
        public required double AverageWriterWeight { get; init; }

        /// <summary>Gets the optional library-wide genre/studio rarity table.</summary>
        public required IReadOnlyDictionary<string, double>? GenreStudioIdf { get; init; }

        /// <summary>Gets the prepared series-affinity inputs.</summary>
        public required ContentScoring.SeriesAffinityContext SeriesAffinity { get; init; }

        /// <summary>Gets the prepared genre-engagement inputs.</summary>
        public required ContentScoring.GenreEngagementContext GenreEngagement { get; init; }

        /// <summary>Gets current permitted media IDs and root/rating policy used only for bounded physical episode sampling.</summary>
        public MediaSampleAccess? MediaSampleAccess { get; init; }

        /// <summary>Gets the captured clock shared by every candidate and retained snapshot.</summary>
        public required DateTime ScoringAt { get; init; }
    }

    private sealed record CandidateFeatureSnapshot(CandidateFeatures Features, CandidateContentAffinity Content, List<string> AudioLanguages, List<string> SubtitleLanguages, TitleScoringMetadataSnapshot ScoringMetadata);

    private sealed record CollectionSelectionContext(CollectionContinuationCatalog? Continuation, IReadOnlyDictionary<Guid, int>? BoxSetProviderIds);

    private sealed record ColdStartUser(Guid UserId, string? UserName, int? MaximumRating, UserWatchProfile? Profile);

    private sealed record ColdStartInputs(List<BaseItem>? Candidates, Dictionary<Guid, CandidateContentAffinity> Content, Dictionary<Guid, List<Guid>> BoxSets, IReadOnlyDictionary<Guid, int>? CommunityPopularity);

    private sealed record GenerationLibrary(List<BaseItem> Candidates, Dictionary<Guid, HashSet<string>> People, Dictionary<Guid, List<Guid>> BoxSets, Dictionary<Guid, CandidateContentAffinity> Content, IReadOnlyDictionary<string, double>? Idf, IReadOnlyDictionary<Guid, int> EpisodeCounts);

    private sealed record GenerationCollaboration(Collection<UserWatchProfile> Profiles, Dictionary<Guid, HashSet<Guid>>? UserSets, CollaborativeFilter.CollaborativeContext? Collaborative, CollectionSelectionContext? Collections);

    private sealed record GenerationScoring(int MaximumResults, IScoringStrategy Strategy, double AlphaOffset, GenerationSelectionContext Selection);

    private sealed record MediaSampleAccess(IReadOnlySet<Guid> ItemIds, CandidateLibraryScope LibraryScope, int? MaximumRating);

    private sealed record ProviderLookup(PluginConfiguration Configuration, string? Language, DateTime ReferenceTimeUtc, string? Scope, (long Revision, DateTime CapturedAtUtc, DateTime ValidUntilUtc)? Stamp);

    private sealed record ResolvedMediaLanguages(List<string> Audio, List<string> Subtitles, bool AudioKnown, bool SubtitlesKnown, Guid? SampleItemId, DateTime? AcquiredAtUtc, bool IsEpisodeSample);

    /// <summary>
    ///     Per-candidate, user-invariant content-affinity source data, pre-computed once per snapshot by BuildCandidateContentAffinityLookup.
    /// </summary>
    /// <param name="TmdbCollectionName">The candidate's TMDb collection (franchise) name, or null.</param>
    /// <param name="ProductionCountries">The candidate's production countries (never null; possibly empty).</param>
    /// <param name="InheritedTags">The candidate's inherited tags (never null; possibly empty).</param>
    /// <param name="SeriesStatus">The candidate's series lifecycle status, or null for non-series.</param>
    /// <param name="SeriesEndDate">The candidate's series end date, or null.</param>
    /// <param name="Writers">Distinct writer names (never null; possibly empty).</param>
    /// <param name="Billing">Billed cast/director name -> billing weight (never null; possibly empty).</param>
    /// <param name="GenreSet">
    ///     Case-insensitive set of the candidate's genres, pre-built once per candidate. Candidate-invariant
    ///     (independent of the user), so hoisting it here removes a per-(candidate × user) HashSet
    ///     allocation from the <see cref="ScoreCandidate"/> hot path. Never null; possibly empty.
    /// </param>
    /// <param name="StudioSet">
    ///     Case-insensitive set of the candidate's studios, pre-built once per candidate, or null when the
    ///     candidate has no studios. Same hoisting rationale as <paramref name="GenreSet"/>.
    /// </param>
    private sealed record CandidateContentAffinity(
        string? TmdbCollectionName,
        List<string> ProductionCountries,
        List<string> InheritedTags,
        string? SeriesStatus,
        DateTime? SeriesEndDate,
        List<string> Writers,
        Dictionary<string, double> Billing,
        HashSet<string> GenreSet,
        HashSet<string>? StudioSet)
    {
        /// <summary>Gets the language-independent collection identity used for both scoring and cached training metadata.</summary>
        public int TmdbCollectionId { get; init; }

        /// <summary>Gets detached own candidate credits and their actual field acquisition times.</summary>
        public CreditMetadataSnapshot? Credits { get; init; }

        /// <summary>Gets own provider keywords detached at the same candidate snapshot boundary.</summary>
        public IReadOnlyList<string> OwnTags { get; init; } = [];

        /// <summary>Gets provider certification metadata, separate from permission checks and explicit user ratings.</summary>
        public string? OfficialRating { get; init; }

        /// <summary>Gets immutable structured provider metadata from the same candidate boundary.</summary>
        public TitleMetadataSnapshot? TitleMetadata { get; init; }

        /// <summary>Gets existing Jellyfin genres, with provider genres only filling a missing local list.</summary>
        public IReadOnlyList<string> EffectiveGenres { get; init; } = [];
    }

    /// <summary>
    ///     Immutable snapshot of candidate items and their people lookup. Published/read as a single reference so concurrent readers always see a consistent pair (candidates from the same batch as the people lookup).
    /// </summary>
    /// <param name="Candidates">All candidate items from the library.</param>
    /// <param name="PeopleLookup">Item ID -> person name set mapping.</param>
    /// <param name="CandidateBoxSetLookup">
    ///     Pre-resolved BoxSet IDs per candidate. Built once during batch generation
    ///     to avoid redundant parent-hierarchy traversals across multiple users.
    ///     Only candidates that belong to at least one BoxSet are stored (sparse).
    /// </param>
    /// <param name="SeriesEpisodeCounts">
    ///     Per-series total episode count derived from the same episode query used for the
    ///     empty-series filter. Consumed by <see cref="PreferenceBuilder"/> to weight
    ///     watched-episode signals by the fraction of the series the user has actually seen.
    /// </param>
    /// <param name="CommunityPopularity">
    ///     Optional community-popularity map (itemId -> user watch count) computed once per batch and
    ///     republished onto the snapshot so live cold-start requests reuse it instead of re-scanning.
    ///     Null in two cases the <see cref="CommunityPopularityComputed"/> flag disambiguates: (1) the
    ///     compute step has not run on this snapshot yet (e.g. the live path rebuilt it without all-user
    ///     data); (2) the compute step ran and legitimately produced no map (fewer than two users with
    ///     watch history). The flag distinguishes "compute now" from "already null, do NOT recompute".
    /// </param>
    /// <param name="CommunityPopularityComputed">
    ///     True once <see cref="CommunityPopularity"/> has been derived from the current profiles. When
    ///     true and the map is null, the compute legitimately produced nothing (fewer than two users);
    ///     callers MUST NOT retry the O(U×M) scan for this snapshot's lifetime. When false, the first
    ///     cold-start hit fills it in via <see cref="GetOrBuildCommunityPopularity"/>, which republishes
    ///     onto <see cref="_cachedSnapshot"/> so subsequent hits short-circuit.
    /// </param>
    /// <param name="BatchGeneration">
    ///     The <see cref="_batchGeneration"/> value at publication, or <c>0</c> for live-refresh
    ///     snapshots (not part of any batch lineage). Consumed by the exploration-seed derivation
    ///     (<see cref="ComputeStableSeed"/>) to keep per-user seeds stable across a batch. NOT used for
    ///     publish-ordering - see <see cref="PublicationSequence"/>.
    /// </param>
    /// <param name="PublicationSequence">
    ///     Monotonic counter incremented before every publish (batch or live-refresh). Used by
    ///     <see cref="TryPublishSnapshot"/> to reject out-of-order writes. Unlike
    ///     <see cref="BatchGeneration"/> (0 for live-refresh, letting a slow batch overwrite a newer
    ///     live-refresh).
    /// </param>
    /// <param name="ObservedSequence">
    ///     Value of <see cref="_publicationSequence"/> read when this builder STARTED assembling
    ///     candidates (before the slow load, outside the publish lock). The freshness watermark the
    ///     stale-guard in <see cref="TryPublishSnapshot"/> compares against: if a concurrent publish
    ///     landed a strictly-newer sequence after this builder observed the counter, the batch is stale
    ///     and dropped. Capturing at build-start (rather than re-reading inside the lock, where it would
    ///     equal the cached value and make the guard unreachable) is what gives the guard teeth.
    /// </param>
    /// <param name="CreatedAtUtc">
    ///     UTC publish timestamp. With <see cref="CandidateSnapshotMaxAge"/> it bounds the reuse window
    ///     for the on-demand <see cref="GetRecommendations(Guid, int, CancellationToken)"/> path so
    ///     library mutations between batches do not leave the live path serving stale candidates.
    /// </param>
    /// <param name="ContentAffinityLookup">Item ID -> per-candidate content-affinity source data (5 metadata fields + writers + billing), pre-computed once per snapshot.</param>
    /// <param name="GenreStudioIdf">Library-wide genre/studio IDF rarity table built over exactly these Candidates. It travels with the snapshot so scoring always reads the table that describes the same candidate population being scored, even when a stale-publish guard rejects a competing snapshot write. Null degrades the GenreStudioIdfPrior feature to a neutral 0.0.</param>
    /// <param name="LibraryScope">Detached exclusions and roots used to load this population; any change invalidates live reuse immediately.</param>
    /// <param name="Continuation">Detached membership/order metadata from the same allowed population, including known unplayable gaps.</param>
    private sealed record CandidateSnapshot(
        List<BaseItem> Candidates,
        Dictionary<Guid, HashSet<string>> PeopleLookup,
        Dictionary<Guid, List<Guid>> CandidateBoxSetLookup,
        Dictionary<Guid, int> SeriesEpisodeCounts,
        Dictionary<Guid, int>? CommunityPopularity,
        bool CommunityPopularityComputed,
        int BatchGeneration,
        long PublicationSequence,
        long ObservedSequence,
        DateTime CreatedAtUtc,
        Dictionary<Guid, CandidateContentAffinity> ContentAffinityLookup,
        IReadOnlyDictionary<string, double>? GenreStudioIdf,
        CandidateLibraryScope LibraryScope,
        CollectionContinuationCatalog Continuation)
    {
        public string? ProducerScope { get; init; }

        public string? ProducerLanguage { get; init; }

        public (long Revision, DateTime CapturedAtUtc, DateTime ValidUntilUtc)? ProducerStamp { get; init; }
        public IReadOnlyDictionary<Guid, int>? BoxSetProviderIds { get; init; }
    }

    private sealed record CandidateLibraryScope(IReadOnlySet<string> ExcludedNames, LibraryRootScope Roots)
    {
        internal bool Matches(CandidateLibraryScope other)
            => ExcludedNames.SetEquals(other.ExcludedNames)
                && Roots.AllowedRoots.ToHashSet(PathComparison.Comparer).SetEquals(other.Roots.AllowedRoots)
                && Roots.ExcludedRoots.ToHashSet(PathComparison.Comparer).SetEquals(other.Roots.ExcludedRoots);
    }

    /// <summary>
    ///     Preference sources needed to resolve concrete reason anchors, bundled to keep the anchor builder's
    ///     signature small. The user-side fields (countries, writer weights, inherited tags, profile) are built
    ///     once per user before the candidate loop; <see cref="ReasonAnchorSources.CandidateAudioLanguages"/> is
    ///     per-candidate, so this record is constructed once per candidate.
    /// </summary>
    /// <param name="PreferredCountries">The user's normalized production-country preference map.</param>
    /// <param name="PreferredWriterWeights">The user's writer preference weights.</param>
    /// <param name="PreferredInheritedTags">The user's preferred inherited tags.</param>
    /// <param name="CandidateAudioLanguages">The candidate's resolved audio languages.</param>
    /// <param name="UserProfile">The user's watch profile (for the language profile).</param>
    private sealed record ReasonAnchorSources(
        IReadOnlyDictionary<string, double> PreferredCountries,
        IReadOnlyDictionary<string, double> PreferredWriterWeights,
        HashSet<string> PreferredInheritedTags,
        List<string> CandidateAudioLanguages,
        UserWatchProfile UserProfile);
}
