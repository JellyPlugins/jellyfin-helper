using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

/// <summary>
///     Handles training of scoring strategies using implicit feedback
///     from previous recommendation results and current watch data.
/// </summary>
internal sealed class TrainingService : IDisposable
{
    private const string LogSource = "Recommendations";

    /// <summary>
    ///     Non-blocking gate to prevent concurrent Train() invocations. The scheduled task serializes calls, but this guard ensures correctness if Train() is ever invoked from multiple paths simultaneously.
    /// </summary>
    private readonly SemaphoreSlim _trainGate = new(1, 1);

    private readonly IPluginLogService _pluginLog;
    private readonly ILogger _logger;
    private readonly IWatchHistoryService _watchHistoryService;
    private readonly IDiscoveryFeedbackStore? _discoveryFeedbackStore;

    internal TrainingService(
        IWatchHistoryService watchHistoryService,
        IPluginLogService pluginLog,
        ILogger logger)
        : this(watchHistoryService, discoveryFeedbackStore: null, pluginLog, logger)
    {
    }

    internal TrainingService(
        IWatchHistoryService watchHistoryService,
        IDiscoveryFeedbackStore? discoveryFeedbackStore,
        IPluginLogService pluginLog,
        ILogger logger)
    {
        _watchHistoryService = watchHistoryService;
        _discoveryFeedbackStore = discoveryFeedbackStore;
        _pluginLog = pluginLog;
        _logger = logger;
    }

    internal RecommendationChoiceHistory? ChoiceHistory { get; set; }

    internal TrainingObservationIdentityStore? ObservationIdentities { get; set; }

    /// <inheritdoc />
    public void Dispose()
    {
        _trainGate.Dispose();
    }

    /// <summary>
    ///     Trains the active scoring strategy using implicit feedback from previous recommendations.
    /// </summary>
    /// <param name="strategy">The scoring strategy to train.</param>
    /// <param name="previousResults">The recommendation results from the previous run.</param>
    /// <param name="seriesEpisodeCounts">
    ///     Per-series total-episode-count map (SeriesId to playable episodes in the library), built
    ///     by the caller from the live library. Threaded into <see cref="TrainingDataBuilder"/> so
    ///     the training-time genre/people preference vectors apply the identical progression
    ///     multiplier used at inference, eliminating train/serve skew. May be null/empty, in which
    ///     case the builder falls back to the neutral (unweighted) path.
    /// </param>
    /// <param name="incremental">When true, subsample older examples for efficiency.</param>
    /// <param name="genreStudioIdf">
    ///     Library-wide genre/studio IDF rarity table (the SAME table used at inference), threaded in so
    ///     the GenreStudioIdfPrior feature is identical between train and serve. Null -> neutral 0.0 both sides.
    /// </param>
    /// <param name="libraryItemMetadata">
    ///     Item -> (studios/tags/BoxSet ids) map built from the live library, threaded in so watched-item
    ///     studios/tags resolve from the same source the serve path reads. Null -> cache-only behaviour
    ///     (byte-identical to before this parameter existed).
    /// </param>
    /// <param name="cancellationToken">Token to cancel the training operation.</param>
    /// <returns>True if training was performed, false if skipped.</returns>
    internal bool Train(
        IScoringStrategy strategy,
        IReadOnlyList<RecommendationResult> previousResults,
        IReadOnlyDictionary<Guid, int>? seriesEpisodeCounts = null,
        bool incremental = false,
        IReadOnlyDictionary<string, double>? genreStudioIdf = null,
        LibraryItemMetadata? libraryItemMetadata = null,
        CancellationToken cancellationToken = default)
    {
        if (previousResults.Count == 0)
        {
            _pluginLog.LogInfo(LogSource, "Training skipped - no previous recommendations available.", _logger);
            return false;
        }

        // Non-blocking guard: skip if another training run is already in progress.
        // Timeout=0 means non-blocking; CancellationToken not applicable for a zero-wait.
        if (!_trainGate.Wait(0, CancellationToken.None))
        {
            _pluginLog.LogInfo(
                LogSource,
                "Training skipped - another training run is already in progress.",
                _logger);
            return false;
        }

        try
        {
            return TrainCore(strategy, previousResults, seriesEpisodeCounts, incremental, genreStudioIdf, libraryItemMetadata, cancellationToken);
        }
        finally
        {
            _trainGate.Release();
        }
    }

    /// <summary>
    ///     Trains the global model once on the pooled examples (learned + neural + global blend state), then
    ///     trains a dedicated per-user learned model for every user with enough examples, warm-started from
    ///     the global model. The neural MLP is fit only in the global pass; per-user ensembles reuse it by
    ///     reference and only dose it via their own β.
    /// </summary>
    /// <param name="registry">The per-user ensemble registry (owns the global ensemble + per-user models).</param>
    /// <param name="previousResults">The previous-run recommendation results.</param>
    /// <param name="seriesEpisodeCounts">Per-series episode counts for progression parity.</param>
    /// <param name="incremental">When true, subsample older examples for efficiency.</param>
    /// <param name="genreStudioIdf">Library-wide genre/studio IDF rarity table.</param>
    /// <param name="libraryItemMetadata">Item metadata map from the live library.</param>
    /// <param name="cancellationToken">Token to cancel the training operation.</param>
    /// <returns>True if the global training pass was performed, false if skipped.</returns>
    internal bool TrainPerUser(
        IPerUserEnsembleRegistry registry,
        IReadOnlyList<RecommendationResult> previousResults,
        IReadOnlyDictionary<Guid, int>? seriesEpisodeCounts = null,
        bool incremental = false,
        IReadOnlyDictionary<string, double>? genreStudioIdf = null,
        LibraryItemMetadata? libraryItemMetadata = null,
        CancellationToken cancellationToken = default)
        => TrainPerUserWithProgress(registry, previousResults, seriesEpisodeCounts, incremental, genreStudioIdf, libraryItemMetadata, new(null, cancellationToken));

    internal bool TrainPerUserWithProgress(
        IPerUserEnsembleRegistry registry,
        IReadOnlyList<RecommendationResult> previousResults,
        IReadOnlyDictionary<Guid, int>? seriesEpisodeCounts,
        bool incremental,
        IReadOnlyDictionary<string, double>? genreStudioIdf,
        LibraryItemMetadata? libraryItemMetadata,
        TrainingObservation observation)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var (progress, cancellationToken) = observation;

        if (previousResults.Count == 0)
        {
            _pluginLog.LogInfo(LogSource, "Training skipped - no previous recommendations available.", _logger);
            return false;
        }

        if (!_trainGate.Wait(0, CancellationToken.None))
        {
            _pluginLog.LogInfo(
                LogSource,
                "Training skipped - another training run is already in progress.",
                _logger);
            return false;
        }

        try
        {
            var globalEnsemble = registry.GlobalEnsemble;

            // Build the full pooled example set once. The global pass may subsample it for efficiency, but
            // the per-user passes must see each user's real example count, so they train on this full set.
            var batch = BuildTrainingExamples(
                globalEnsemble, previousResults, seriesEpisodeCounts, genreStudioIdf, libraryItemMetadata, cancellationToken, registry);
            var pooled = batch.Examples;
            TaskWorkProgress.Report(progress, 25);
            if (pooled.Count == 0)
            {
                return false;
            }

            SplitHeldOut(pooled, out var globalExamples, out var globalHoldout);
            // Pin training-only priors BEFORE this cycle's global promotion. Personal acceptance must not
            // reuse labels that just selected the global seed or shared Neural version.
            var neuralPrior = globalEnsemble.GetAcceptedNeuralPrediction();
            var learnedPrior = globalEnsemble.LearnedStrategy.CreateChallenger();
            var priorAcceptance = globalEnsemble.GetAcceptedObservationIds();
            if (priorAcceptance is null)
            {
                _pluginLog.LogInfo(LogSource, "Training skipped - exact acceptance reuse ledger is unavailable; existing models retained.", _logger);
                return false;
            }

            var priorAcceptanceIds = priorAcceptance.ToHashSet();
            var preparedModels = new Dictionary<Guid, EnsembleScoringStrategy?>();
            foreach (var group in pooled.GroupBy(example => example.UserId).Where(group => group.Key != Guid.Empty))
            {
                SplitHeldOut(group.ToList(), out var personalFit, out var personalHoldout);
                if (personalFit.Where(example => example.IsObserved).Select(example => example.ObservationId).Distinct().Count() < PerUserEnsembleRegistry.PerUserModelThreshold)
                {
                    continue;
                }

                var personal = GetPersonalTrainingModel(registry, group.Key);
                preparedModels[group.Key] = personal;
                if (personal is null)
                {
                    continue;
                }

                personal.InitializeTrainingPrior(learnedPrior, globalEnsemble.GetDiagnosticsSnapshot().ModelFeatureDerivationVersion);
                personal.SetPinnedNeuralTrainingPrior(neuralPrior);
                personal.SetSeedAcceptanceObservations(personalHoldout.Where(row => priorAcceptanceIds.Contains(row.ObservationId)
                    || (row.ObservationAliases?.Any(priorAcceptanceIds.Contains) ?? false)).Select(row => row.ObservationId).Distinct().ToArray());
            }

            if (incremental && globalExamples.Count >= EngineConstants.IncrementalMinExamplesThreshold)
            {
                globalExamples = ApplyIncrementalSampling(globalExamples, batch.PreviousResults);
            }

            // Global pass: trains the learned model, the neural MLP (once), and the global blend state.
            var globalTrained = TrainStrategyOnExamples(globalEnsemble, globalExamples, trainNeural: true, cancellationToken, globalHoldout);
            TaskWorkProgress.Report(progress, 60);

            // Per-user passes train on the full per-user slices so incremental subsampling of the pooled set
            // never drops a user below the threshold or starves their model of their own recent history.
            if (progress is null)
            {
                TrainPerUserModels(registry, pooled, cancellationToken, preparedModels);
            }
            else
            {
                TrainPerUserModelsCore(registry, pooled, preparedModels, progress, cancellationToken);
            }

            return globalTrained;
        }
        finally
        {
            _trainGate.Release();
        }
    }

    /// <summary>
    ///     Retires per-user models that have gone idle beyond the configured window, independently of whether
    ///     there was anything to train on this run. Actual observed play/impression/action timestamps, not
    ///     accepted-model age or generated recommendations, determine inactivity. Unknown activity retains
    ///     the model; regular evaluations do not invent user activity or force another promotion.
    /// </summary>
    /// <param name="registry">The per-user ensemble registry.</param>
    /// <returns>The number of stale per-user models that were confirmed retired.</returns>
    public int RetireStaleModels(IPerUserEnsembleRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        var now = DateTime.UtcNow;
        var activity = _watchHistoryService.GetAllUserWatchProfiles().Where(profile => profile.UserId != Guid.Empty)
            .GroupBy(profile => profile.UserId).ToDictionary(group => group.Key, group => group.SelectMany(profile => new[] { profile.LastActivityDate, profile.LastSessionActivityDate }).Max());
        var feedback = LoadDiscoveryFeedback();
        if (_discoveryFeedbackStore is not null && feedback is null)
        {
            _pluginLog.LogInfo(LogSource, "Inactive-model retirement skipped - observed Discovery activity is unavailable.", _logger);
            return 0;
        }

        foreach (var result in (feedback ?? []).Where(result => activity.ContainsKey(result.UserId)))
        {
            var lastAction = result.Entries.SelectMany(entry => new[] { entry.ImpressionAtUtc, entry.RequestedAtUtc, entry.DismissedAtUtc, entry.WatchedAtUtc })
                .Where(stamp => stamp.HasValue && stamp.Value <= now).Max();
            if (lastAction > activity[result.UserId] || (activity[result.UserId] is null && lastAction.HasValue))
            {
                activity[result.UserId] = lastAction;
            }
        }

        var idleCutoff = now - TimeSpan.FromDays(EngineConstants.PerUserModelMaxIdleDays);
        var staleEvicted = registry.EvictInactiveModels(idleCutoff, activity);
        if (staleEvicted > 0)
        {
            _pluginLog.LogInfo(
                LogSource,
                $"Retired {staleEvicted} per-user model(s) after {EngineConstants.PerUserModelMaxIdleDays} days of observed inactivity; those users fall back to the global model.",
                _logger);
        }

        return staleEvicted;
    }

    /// <summary>
    ///     Trains one dedicated learned model per user whose example count clears the per-user threshold.
    ///     Each per-user pass fits only the linear learned weights (trainNeural: false) on that user's own
    ///     examples, warm-started from the global model on first creation.
    /// </summary>
    /// <param name="registry">The per-user ensemble registry.</param>
    /// <param name="pooled">The full pooled training examples (tagged with UserId, before incremental subsampling).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="preparedModels">Personal models seeded before the global promotion, when prepared by the caller.</param>
    private void TrainPerUserModels(
        IPerUserEnsembleRegistry registry,
        List<TrainingExample> pooled,
        CancellationToken cancellationToken,
        Dictionary<Guid, EnsembleScoringStrategy?>? preparedModels = null)
        => TrainPerUserModelsCore(registry, pooled, preparedModels, null, cancellationToken);

    private void TrainPerUserModelsCore(
        IPerUserEnsembleRegistry registry,
        List<TrainingExample> pooled,
        Dictionary<Guid, EnsembleScoringStrategy?>? preparedModels,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var trainedUsers = 0;
        var skippedUsers = 0;
        var deferredUsers = 0;

        var groups = pooled.GroupBy(e => e.UserId).ToArray();
        var completed = 0;
        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Guid.Empty groups legacy/discovery-only examples with no owning user stay folded into
            // the global model rather than spawning a bogus per-user model.
            if (group.Key == Guid.Empty)
            {
                TaskWorkProgress.Report(progress, 60 + ((40.0 * ++completed) / groups.Length));
                continue;
            }

            var userExamples = group.ToList();
            SplitHeldOut(userExamples, out var userFit, out var userHoldout);
            if (userFit.Where(example => example.IsObserved).Select(example => example.ObservationId).Distinct().Count() < PerUserEnsembleRegistry.PerUserModelThreshold)
            {
                // Insufficient new fitting support is unknown, not counterevidence against an incumbent.
                // Explicit removed-user/idle retirement remains separate from a failed or sparse fit.
                skippedUsers++;
                TaskWorkProgress.Report(progress, 60 + ((40.0 * ++completed) / groups.Length));
                continue;
            }

            var ensemble = preparedModels is not null && preparedModels.TryGetValue(group.Key, out var prepared)
                ? prepared
                : GetPersonalTrainingModel(registry, group.Key);
            if (ensemble is null)
            {
                deferredUsers++;
                TaskWorkProgress.Report(progress, 60 + ((40.0 * ++completed) / groups.Length));
                continue;
            }

            if (TrainStrategyOnExamples(ensemble, userFit, trainNeural: false, cancellationToken, userHoldout))
            {
                trainedUsers++;
            }

            TaskWorkProgress.Report(progress, 60 + ((40.0 * ++completed) / groups.Length));
        }

        _pluginLog.LogInfo(
            LogSource,
            $"Per-user training: {trainedUsers} users trained, {skippedUsers} below the " +
            $"{PerUserEnsembleRegistry.PerUserModelThreshold}-example fitting threshold, {deferredUsers} capacity-deferred; existing incumbents retained on sparse input.",
            _logger);
    }

    private EnsembleScoringStrategy? GetPersonalTrainingModel(IPerUserEnsembleRegistry registry, Guid userId)
    {
        try
        {
            return registry.GetOrCreateTrainableEnsembleForUser(userId);
        }
        catch (ResidentModelCapacityException)
        {
            _pluginLog.LogInfo(LogSource, $"Personal training deferred for user {userId:N}: resident model capacity is full; global training and other users remain eligible.", _logger);
            return null;
        }
    }

    /// <summary>
    ///     Core training logic, called under the <see cref="_trainGate"/> semaphore.
    ///     Delegates example building to <see cref="TrainingDataBuilder"/>.
    /// </summary>
    private bool TrainCore(
        IScoringStrategy strategy,
        IReadOnlyList<RecommendationResult> previousResults,
        IReadOnlyDictionary<Guid, int>? seriesEpisodeCounts,
        bool incremental,
        IReadOnlyDictionary<string, double>? genreStudioIdf,
        LibraryItemMetadata? libraryItemMetadata,
        CancellationToken cancellationToken)
    {
        var batch = BuildTrainingExamples(
            strategy, previousResults, seriesEpisodeCounts, genreStudioIdf, libraryItemMetadata, cancellationToken);
        var trainingExamples = batch.Examples;
        if (trainingExamples.Count == 0)
        {
            return false;
        }

        var sampled = incremental && trainingExamples.Count >= EngineConstants.IncrementalMinExamplesThreshold
            ? ApplyIncrementalSampling(trainingExamples, batch.PreviousResults)
            : trainingExamples;

        cancellationToken.ThrowIfCancellationRequested();

        return TrainStrategyOnExamples(strategy, sampled, trainNeural: true, cancellationToken);
    }

    internal static IReadOnlyList<RecommendationResult> ScopePreviousResults(IReadOnlyList<RecommendationResult> results, IReadOnlySet<Guid> allowed)
        => results.Select(result => new RecommendationResult
        {
            UserId = result.UserId, UserName = result.UserName, Profile = result.Profile, GeneratedAt = result.GeneratedAt,
            ScoringStrategy = result.ScoringStrategy, ScoringStrategyKey = result.ScoringStrategyKey, Cohort = result.Cohort,
            RankingDiagnostics = result.RankingDiagnostics is { } trace
                ? trace with
                {
                    Entries = trace.Entries.Where(entry => allowed.Contains(entry.ItemId)).ToArray(),
                    IsComplete = trace.IsComplete && trace.Entries.All(entry => allowed.Contains(entry.ItemId))
                }
                : null,
            Recommendations = new Collection<RecommendedItem>(result.Recommendations.Where(item => allowed.Contains(item.ItemId)).ToList()),
            TrainingContrasts = result.TrainingContrasts is null ? null : new Collection<RecommendedItem>(result.TrainingContrasts.Where(item => allowed.Contains(item.ItemId)).ToList())
        }).ToArray();

    /// <summary>
    ///     Builds the pooled training examples for this run (all phases + discovery feedback) and logs the
    ///     composition. Shared by the global training path and the per-user path; incremental subsampling is
    ///     applied by the caller so the per-user path can still see each user's full example count.
    /// </summary>
    /// <param name="strategy">The strategy whose feature means impute discovery features.</param>
    /// <param name="previousResults">The previous-run recommendation results.</param>
    /// <param name="seriesEpisodeCounts">Per-series episode counts for progression parity.</param>
    /// <param name="genreStudioIdf">Library-wide genre/studio IDF rarity table.</param>
    /// <param name="libraryItemMetadata">Item metadata map from the live library.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="registry">Optional personal-model resolver for required identity-store integrity.</param>
    /// <returns>The pooled examples and the same live-account recommendation partition used to build them.</returns>
    private TrainingBatch BuildTrainingExamples(
        IScoringStrategy strategy,
        IReadOnlyList<RecommendationResult> previousResults,
        IReadOnlyDictionary<Guid, int>? seriesEpisodeCounts,
        IReadOnlyDictionary<string, double>? genreStudioIdf,
        LibraryItemMetadata? libraryItemMetadata,
        CancellationToken cancellationToken,
        IPerUserEnsembleRegistry? registry = null)
    {
        var inputs = PrepareTrainingInputs(previousResults, libraryItemMetadata, cancellationToken);
        if (inputs is null)
        {
            return new TrainingBatch([], []);
        }

        var (allProfiles, scopedResults) = inputs;
        var profilesByUser = allProfiles.ToDictionary(profile => profile.UserId);
        var loadedFeedback = LoadDiscoveryFeedback();
        if (_discoveryFeedbackStore is not null && loadedFeedback is null)
        {
            _pluginLog.LogInfo(LogSource, "Training deferred: confirmed Discovery feedback is unavailable; existing models and replay retained.", _logger);
            return new TrainingBatch([], []);
        }

        var discoveryFeedback = loadedFeedback?.Where(result => profilesByUser.ContainsKey(result.UserId))
            .Select(result => ScopeDiscoveryFeedback(result, profilesByUser[result.UserId], libraryItemMetadata, cancellationToken)).ToArray();
        var featureMeans = strategy switch
        {
            EnsembleScoringStrategy ensemble => ensemble.LearnedStrategy.GetFeatureMeans(),
            LearnedScoringStrategy learned => learned.GetFeatureMeans(),
            _ => null
        };
        var (examples, organicCount, _, discoveryCount) = TrainingDataBuilder.BuildExamples(scopedResults, allProfiles, discoveryFeedback, seriesEpisodeCounts, genreStudioIdf, (libraryItemMetadata, featureMeans), cancellationToken);
        var captures = examples.Where(row => row.Choice is not null || row.FittingOpportunity is not null).ToArray();
        var deferredIdentities = 0;
        try
        {
            if (ObservationIdentities is not null)
            {
                var required = strategy is EnsembleScoringStrategy scoring && scoring.GetDiagnosticsSnapshot().ModelFeatureDerivationVersion >= 3;
                required |= registry is not null && allProfiles.Any(profile => registry.GetDiagnostics(profile.UserId).ModelFeatureDerivationVersion >= 3);
                examples = ObservationIdentities.Normalize(examples, IdentityReferences(examples, scopedResults, allProfiles, libraryItemMetadata), required);
                captures = ObservationIdentities.NormalizeCapturedChoices(captures).ToArray();
                deferredIdentities += ObservationIdentities.Capacity.DeferredExamples;
            }

            examples = captures.Length == 0
                ? MergeChoiceHistory(examples, scopedResults, allProfiles, libraryItemMetadata, cancellationToken)
                : MergeChoiceHistoryWithCaptures(examples, scopedResults, allProfiles, libraryItemMetadata, captures, cancellationToken);
            if (ObservationIdentities is not null)
            {
                examples = ObservationIdentities.Normalize(examples, IdentityReferences(examples, scopedResults, allProfiles, libraryItemMetadata));
                deferredIdentities += ObservationIdentities.Capacity.DeferredExamples;
                // Older captures remain intact in replay, but cannot pad the new input/binding contract.
                examples = examples.Where(row => row.Features.FeatureDerivationVersion == CandidateFeatures.CurrentFeatureDerivationVersion).ToList();
                RequalifyBoundChoiceContrasts(examples);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            LogTrainingFailure("Training deferred: permanent observation or choice bindings are unavailable; existing models retained", exception.HResult);
            return new TrainingBatch([], scopedResults);
        }

        ReportIdentityCapacity(deferredIdentities);
        examples = TrainingMath.FilterEffectiveExamples(examples, DateTime.UtcNow, LearnedScoringStrategy.MinSampleWeight).ToList();
        var positiveCount = examples.Count(example => example.Label > .5);
        var contrastCount = examples.Count(example => example.IsContrastSample);
        _pluginLog.LogInfo(
            LogSource,
            $"Built {examples.Count} training examples ({positiveCount} positive, {examples.Count - positiveCount} negative) from {scopedResults.Count} users "
            + $"({organicCount} organic, {contrastCount} qualified fitting contrasts, {discoveryCount} discovery).",
            _logger);
        return new TrainingBatch(examples, scopedResults);
    }

    private static void RequalifyBoundChoiceContrasts(List<TrainingExample> examples)
    {
        var engaged = examples.Where(row => row.IsObserved && row.HasStableObservationId)
            .Select(row => (row.UserId, row.ObservationId)).ToHashSet();
        // Binding conflicts can invalidate a replayed choice after its contrasts were built.
        // Such orphaned comparisons must not become a negative-only fitting cohort.
        RecommendationChoiceHistory.ApplyOpportunityContrasts(examples, DateTime.UtcNow, engaged);
    }

    private void ReportIdentityCapacity(int deferred)
    {
        if (ObservationIdentities is { } identities && (identities.Capacity.Limited || deferred > 0))
        {
            _pluginLog.LogWarning(
                LogSource,
                $"Observation identity capacity limited: {deferred} examples withheld, {identities.Capacity.Aliases} aliases retained. Existing bound evidence remains trainable; unused bindings are compacted automatically. Retire obsolete reference-only titles or migrate/increase identity-store capacity without deleting required bindings.",
                logger: _logger);
        }
    }

    private TrainingInputs? PrepareTrainingInputs(IReadOnlyList<RecommendationResult> previousResults, LibraryItemMetadata? metadata, CancellationToken cancellationToken)
    {
        var allProfiles = _watchHistoryService.GetAllUserWatchProfiles();
        cancellationToken.ThrowIfCancellationRequested();
        // The live profile provider excludes deleted/disabled accounts. Cached feedback and
        // recommendation pools must not reintroduce those users into fitting or contrasts.
        var activeUserIds = allProfiles.Select(profile => profile.UserId).ToHashSet();
        var liveUsers = (_watchHistoryService.GetAllUserIds() ?? throw new InvalidOperationException("The enabled user roster is unavailable.")).ToHashSet();
        if (liveUsers.Any(user => !activeUserIds.Contains(user)))
        {
            // A per-user profile read can fail while the account remains enabled.
            // Do not turn that missing snapshot into erased replay or a partial fit.
            _pluginLog.LogInfo(LogSource, "Training deferred: an enabled user's watch profile is unavailable; existing models and choice evidence retained.", _logger);
            return null;
        }

        allProfiles = new Collection<UserWatchProfile>(allProfiles.Where(profile => liveUsers.Contains(profile.UserId)).ToList());
        previousResults = ScopePreviousResultsByUser(previousResults, allProfiles);
        if (metadata?.AllowedItemIds is { } allowed)
        {
            previousResults = ScopePreviousResults(previousResults, allowed);
        }

        return new TrainingInputs(allProfiles, previousResults);
    }

    private TrainingObservationIdentityStore.Reference[] IdentityReferences(IReadOnlyList<TrainingExample> examples, IReadOnlyList<RecommendationResult> previous, Collection<UserWatchProfile> profiles, LibraryItemMetadata? metadata)
    {
        var ids = TrainingDataBuilder.BuildTitleIdLookup(previous, profiles, metadata);
        var references = new HashSet<TrainingObservationIdentityStore.Reference>();
        var chosen = examples.SelectMany(row => ComparisonSnapshots(row).Where(choice => choice.ChosenItemId is { } item && item != Guid.Empty)
            .Select(choice => (Row: row, Choice: choice))).ToArray();
        var archived = ChoiceHistory?.CaptureNeededReplayReferences(examples, profiles.Select(profile => profile.UserId).ToHashSet()) ?? [];
        var needed = chosen.Select(row => (row.Row.UserId, row.Choice.ChosenItemId!.Value)).ToHashSet();
        needed.UnionWith(archived.Where(reference => reference.Item is { } item && item != Guid.Empty).Select(reference => (reference.User, reference.Item!.Value)));
        var selectedSources = new Dictionary<(Guid User, Guid Item), TrainingObservationIdentityStore.Reference>();
        foreach (var profile in profiles)
        {
            foreach (var row in profile.WatchedItems)
            {
                var reference = WatchedIdentityReference(profile.UserId, row, ids);
                references.Add(reference);
                if (needed.Contains((profile.UserId, row.ItemId)))
                {
                    selectedSources.TryAdd((profile.UserId, row.ItemId), reference);
                }
            }
        }

        AddPreviousIdentityReferences(references, previous, ids);

        foreach (var row in chosen)
        {
            var item = row.Choice.ChosenItemId!.Value;
            references.Add(selectedSources.GetValueOrDefault((row.Row.UserId, item), new(row.Row.UserId, item, ids.GetValueOrDefault(item), row.Row.Features.IsSeries)));
        }

        foreach (var row in examples)
        {
            foreach (var alternative in ComparisonSnapshots(row).Where(choice => !choice.Alternatives.IsDefaultOrEmpty).SelectMany(choice => choice.Alternatives).Where(alternative => alternative?.LibraryItemId is { } item && item != Guid.Empty))
            {
                var item = alternative.LibraryItemId!.Value;
                references.Add(new(row.UserId, item, ids.GetValueOrDefault(item), alternative.Features.IsSeries));
            }
        }

        AddArchivedIdentityReferences(references, archived, selectedSources, metadata);

        return references.ToArray();
    }

    private static void AddPreviousIdentityReferences(
        HashSet<TrainingObservationIdentityStore.Reference> references,
        IReadOnlyList<RecommendationResult> previous,
        IReadOnlyDictionary<Guid, int> ids)
    {
        foreach (var result in previous)
        {
            foreach (var item in result.Recommendations.Concat(result.TrainingContrasts ?? []))
            {
                references.Add(new(result.UserId, item.ItemId, ids.GetValueOrDefault(item.ItemId), string.Equals(item.ItemType, "Series", StringComparison.OrdinalIgnoreCase)));
            }
        }
    }

    private static void AddArchivedIdentityReferences(
        HashSet<TrainingObservationIdentityStore.Reference> references,
        IReadOnlyCollection<(Guid User, Guid Title, Guid? Item)> archived,
        IReadOnlyDictionary<(Guid User, Guid Item), TrainingObservationIdentityStore.Reference> selectedSources,
        LibraryItemMetadata? metadata)
    {
        // Archived captures still own physical aliases even when their proof is dormant.
        // Only current typed metadata or a native parent row can identify their provider kind.
        var currentTitles = ReplayTitleKeys(metadata, CancellationToken.None);
        foreach (var reference in archived.Where(reference => reference.Item is { } item && item != Guid.Empty))
        {
            var item = reference.Item!.Value;
            var fallback = currentTitles?.TryGetValue(item, out var title) == true
                ? new TrainingObservationIdentityStore.Reference(reference.User, item, title.TmdbId, string.Equals(title.MediaType, "tv", StringComparison.OrdinalIgnoreCase))
                : new TrainingObservationIdentityStore.Reference(reference.User, item, 0, false);
            references.Add(selectedSources.GetValueOrDefault((reference.User, item), fallback));
        }
    }

    private static IEnumerable<RecommendationChoiceEvidence> ComparisonSnapshots(TrainingExample row)
    {
        if (row.Choice is { } choice)
        {
            yield return choice;
        }

        if (row.FittingOpportunity is { } opportunity)
        {
            yield return opportunity;
        }
    }

    private static TrainingObservationIdentityStore.Reference WatchedIdentityReference(Guid user, WatchedItemInfo row, IReadOnlyDictionary<Guid, int> titleIds)
    {
        var parent = row.SeriesId.GetValueOrDefault();
        var title = parent != Guid.Empty ? parent : row.ItemId;
        var provider = parent == Guid.Empty && string.Equals(row.ItemType, "Episode", StringComparison.OrdinalIgnoreCase) ? 0 : titleIds.GetValueOrDefault(title);
        return new(user, title, provider, parent != Guid.Empty || string.Equals(row.ItemType, "Series", StringComparison.OrdinalIgnoreCase));
    }

    internal static IReadOnlyList<RecommendationResult> ScopePreviousResultsByUser(IReadOnlyList<RecommendationResult> previousResults, Collection<UserWatchProfile> profiles)
    {
        var profilesByUser = profiles.ToDictionary(profile => profile.UserId);
        return previousResults.Where(result => profilesByUser.ContainsKey(result.UserId)).SelectMany(result => profilesByUser[result.UserId].AccessibleItemIds is { } accessible
            ? ScopePreviousResults([result], accessible)
            : new[] { result }).ToArray();
    }

    private List<TrainingExample> MergeChoiceHistory(List<TrainingExample> examples, IReadOnlyList<RecommendationResult> previousResults, Collection<UserWatchProfile> allProfiles, LibraryItemMetadata? libraryItemMetadata, CancellationToken cancellationToken)
        => MergeChoiceHistoryWithCaptures(examples, previousResults, allProfiles, libraryItemMetadata, null, cancellationToken);

    private List<TrainingExample> MergeChoiceHistoryWithCaptures(List<TrainingExample> examples, IReadOnlyList<RecommendationResult> previousResults, Collection<UserWatchProfile> allProfiles, LibraryItemMetadata? libraryItemMetadata, IReadOnlyList<TrainingExample>? captures, CancellationToken cancellationToken)
    {
        if (ChoiceHistory is null)
        {
            return examples;
        }

        var profilesByUser = allProfiles.ToDictionary(profile => profile.UserId);
        var activeUserIds = profilesByUser.Keys.ToHashSet();
        var titleIds = TrainingDataBuilder.BuildTitleIdLookup(previousResults, allProfiles, libraryItemMetadata);
        var engaged = allProfiles.SelectMany(profile => RecommendationChoiceBuilder.EngagedTitles(profile, titleIds)
            .Select(title => (User: profile.UserId, Title: title))).ToHashSet();

        var canUseLibraryItem = ReplayItemPermission(profilesByUser, libraryItemMetadata);
        var originalPermission = CapturedItemPermission(profilesByUser, libraryItemMetadata, cancellationToken);
        var canUseCapturedItem = RetainedCapturedPermission(originalPermission, libraryItemMetadata, cancellationToken);

        var eligible = libraryItemMetadata?.AllowedItemIds is not null && libraryItemMetadata.Value.AllowedTitleKeys is not null
            ? ChoiceHistory.CaptureEligibleReplayTitles(examples, activeUserIds, canUseLibraryItem!, canUseCapturedItem ?? ((user, item, observation) => observation == TrainingExample.CreateLibraryObservationId(user, item)), cancellationToken)
            : null;
        examples = ChoiceHistory.Merge(examples, activeUserIds, DateTime.UtcNow, engaged, new RecommendationChoiceHistory.ReplayScope(eligible, canUseLibraryItem, canUseCapturedItem), ObservationIdentities?.Capacity.WithheldIdentities, captures);
        // Only the bounded caller wait belongs to fitting; atomic I/O remains managed.
        if (!ChoiceHistory.SaveAsync(cancellationToken).GetAwaiter().GetResult())
        {
            _pluginLog.LogDebug(LogSource, "Observed choices remain in memory; optional replay persistence was unavailable.", _logger);
        }

        return examples;
    }

    private Func<Guid, Guid, Guid, bool>? RetainedCapturedPermission(Func<Guid, Guid, Guid, bool>? originalPermission, LibraryItemMetadata? metadata, CancellationToken cancellationToken)
    {
        if (ObservationIdentities is null)
        {
            return originalPermission;
        }

        var currentTitles = ReplayTitleKeys(metadata, cancellationToken);
        return (user, item, observation) => CanUseRetainedCapture(user, item, observation, currentTitles, metadata, originalPermission);
    }

    private bool CanUseRetainedCapture(Guid user, Guid item, Guid observation, IReadOnlyDictionary<Guid, (int TmdbId, string MediaType)>? currentTitles, LibraryItemMetadata? metadata, Func<Guid, Guid, Guid, bool>? originalPermission)
    {
        var currentAlias = TrainingExample.CreateLibraryObservationId(user, item);
        if (currentTitles is not null && currentTitles.TryGetValue(item, out var title))
        {
            if (title.TmdbId <= 0 || title.MediaType is not ("movie" or "tv") || metadata?.ExcludedTitleKeys?.Contains(title) == true)
            {
                return false;
            }

            currentAlias = TrainingExample.CreateProviderObservationId(user, title.TmdbId, title.MediaType);
        }

        // Transient provider absence cannot bypass typed exclusion or separate physical access.
        if (metadata?.ExcludedTitleKeys?.Any(excluded => ObservationIdentities!.Matches(
            user, item, TrainingExample.CreateProviderObservationId(user, excluded.TmdbId, excluded.MediaType), currentAlias)) == true)
        {
            return false;
        }

        return originalPermission?.Invoke(user, item, observation) == true || ObservationIdentities!.Matches(user, item, observation, currentAlias);
    }

    private static Func<Guid, Guid, bool>? ReplayItemPermission(Dictionary<Guid, UserWatchProfile> profiles, LibraryItemMetadata? metadata)
    {
        var libraryIds = metadata?.AllowedItemIds;
        if (libraryIds is null && metadata?.ExcludedItemIds is null && profiles.Values.All(profile => profile.AccessibleItemIds is null))
        {
            return null;
        }

        var watchedIds = profiles.ToDictionary(pair => pair.Key, pair => pair.Value.WatchedItems.Select(item => item.ItemId).ToHashSet());
        return (user, item) => item != Guid.Empty && profiles[user].AccessibleItemIds?.Contains(item) != false
            && metadata?.ExcludedItemIds?.Contains(item) != true && (libraryIds is null || libraryIds.Contains(item) || watchedIds[user].Contains(item));
    }

    private static Func<Guid, Guid, Guid, bool>? CapturedItemPermission(Dictionary<Guid, UserWatchProfile> profiles, LibraryItemMetadata? metadata, CancellationToken cancellationToken)
    {
        if (ReplayTitleKeys(metadata, cancellationToken) is not { } titles)
        {
            return (user, item, observation) => observation == TrainingExample.CreateLibraryObservationId(user, item);
        }

        // Resolve only referenced copies. A permitted duplicate cannot certify the
        // provider identity recorded for another physical item. Parent aliases are
        // build-local and lazy, never guessed from another user's history or a title.
        var parents = profiles.ToDictionary(pair => pair.Key, pair => new Lazy<Dictionary<Guid, Guid>>(() => CaptureParentAliases(pair.Value, cancellationToken)));
        return (user, item, observation) => CapturedIdentityMatches(user, item, observation, titles, metadata?.ExcludedTitleKeys, parents);
    }

    private static IReadOnlyDictionary<Guid, (int TmdbId, string MediaType)>? ReplayTitleKeys(LibraryItemMetadata? metadata, CancellationToken cancellationToken)
    {
        if (metadata?.TitleKeysByItemId is { } typed)
        {
            return typed;
        }

        if (metadata?.TmdbIds is not { } ids || metadata.Value.AllowedTitleKeys is not { } allowed)
        {
            return null;
        }

        // Legacy metadata can certify a type only when its captured typed catalog
        // has one unambiguous namespace. Construct this once, never per user.
        var types = new Dictionary<int, string?>();
        foreach (var title in allowed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (types.TryGetValue(title.TmdbId, out var previous) && previous != title.MediaType)
            {
                types[title.TmdbId] = null;
            }
            else
            {
                types.TryAdd(title.TmdbId, title.MediaType);
            }
        }

        var result = new Dictionary<Guid, (int, string)>();
        foreach (var pair in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pair.Value > 0 && types.GetValueOrDefault(pair.Value) is { } type)
            {
                result[pair.Key] = (pair.Value, type);
            }
        }

        return result;
    }

    private static Dictionary<Guid, Guid> CaptureParentAliases(UserWatchProfile profile, CancellationToken cancellationToken)
    {
        var parents = new Dictionary<Guid, Guid>();
        foreach (var row in profile.WatchedItems.Where(row => row.SeriesId.GetValueOrDefault() != Guid.Empty))
        {
            cancellationToken.ThrowIfCancellationRequested();
            parents[row.ItemId] = row.SeriesId.GetValueOrDefault();
        }

        return parents;
    }

    private static bool CapturedIdentityMatches(Guid user, Guid item, Guid observation, IReadOnlyDictionary<Guid, (int TmdbId, string MediaType)> titles, IReadOnlySet<(int TmdbId, string MediaType)>? excluded, Dictionary<Guid, Lazy<Dictionary<Guid, Guid>>> parents)
    {
        var titleItem = item;
        if (!titles.TryGetValue(titleItem, out var title))
        {
            titleItem = parents[user].Value.GetValueOrDefault(item, item);
            if (!titles.TryGetValue(titleItem, out title))
            {
                // Missing current provider provenance is not proof for a captured
                // provider key, even when an accessible duplicate shares that key.
                return observation == TrainingExample.CreateLibraryObservationId(user, titleItem);
            }
        }

        return excluded?.Contains(title) != true
            && (observation == TrainingExample.CreateProviderObservationId(user, title.TmdbId, title.MediaType)
                || observation == TrainingExample.CreateLibraryObservationId(user, titleItem));
    }

    private static DiscoveryFeedbackResult ScopeDiscoveryFeedback(DiscoveryFeedbackResult result, UserWatchProfile profile, LibraryItemMetadata? metadata, CancellationToken cancellationToken)
    {
        var referenced = result.Entries.Select(DiscoveryKey).ToHashSet();
        var excluded = referenced.Where(key => metadata?.ExcludedTitleKeys?.Contains(key) == true).ToHashSet();
        if (profile.AccessibleItemIds is { } accessible && metadata?.TitleKeysByItemId is { } titles)
        {
            var visible = new HashSet<(int, string)>();
            foreach (var pair in titles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!referenced.Contains(pair.Value))
                {
                    continue;
                }

                if (accessible.Contains(pair.Key) && metadata.Value.AllowedItemIds?.Contains(pair.Key) != false)
                {
                    visible.Add(pair.Value);
                }
                else
                {
                    excluded.Add(pair.Value);
                }
            }

            excluded.ExceptWith(visible);
        }

        return new DiscoveryFeedbackResult
        {
            UserId = result.UserId, UserName = result.UserName,
            Entries = result.Entries.Where(entry => !excluded.Contains(DiscoveryKey(entry))).ToList()
        };
    }

    private static (int TmdbId, string MediaType) DiscoveryKey(DiscoveryFeedbackEntry entry)
        => (entry.TmdbId, string.Equals(entry.MediaType?.Trim(), "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie");

    /// <summary>
    ///     Trains a single strategy on the supplied examples: reserves a held-out validation split, trains,
    ///     and logs ranking metrics. Extracted so the global and per-user paths share identical train + log
    ///     behaviour.
    /// </summary>
    /// <param name="strategy">The strategy to train.</param>
    /// <param name="trainingExamples">The examples to fit on (already sampled).</param>
    /// <param name="trainNeural">
    ///     Whether the ensemble should (re)train its neural sub-strategy. False on per-user passes so the MLP
    ///     is fit only once, globally.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="protectedHoldout">The pre-reserved evaluation partition, or null to split locally.</param>
    /// <returns>True if training was performed, false if insufficient data.</returns>
    private bool TrainStrategyOnExamples(
        IScoringStrategy strategy,
        List<TrainingExample> trainingExamples,
        bool trainNeural,
        CancellationToken cancellationToken,
        List<TrainingExample>? protectedHoldout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Reuse the permanent user/title holdout reserved before replay and global/personal fitting.
        // Ad-hoc examples without stable identities use the legacy local split.
        List<TrainingExample> trainSplit;
        List<TrainingExample> heldOutSplit;
        if (protectedHoldout is not null)
        {
            trainSplit = trainingExamples;
            heldOutSplit = protectedHoldout;
        }
        else
        {
            SplitHeldOut(trainingExamples, out trainSplit, out heldOutSplit);
        }

        // Pass the held-out slice into the strategy so the metrics it publishes (used by the ensemble's quality gate + trend analyser) come from the same out-of-sample set the log line below reports.
        if (trainSplit.Count == 0)
        {
            return false;
        }

        var heldOutForMetrics = heldOutSplit.Count >= 2 ? heldOutSplit : null;
        var trained = strategy switch
        {
            EnsembleScoringStrategy ensemble => ensemble.TrainValidated(trainSplit, heldOutSplit, trainNeural, cancellationToken),
            ITrainableStrategy trainable => trainable.Train(trainSplit, heldOutForMetrics),
            _ => false
        };

        if (trained && strategy is EnsembleScoringStrategy validated)
        {
            // The assessment is already measured and reserved; logging must not examine another holdout row.
            var assessment = validated.LastAdmission;
            _pluginLog.LogInfo(
                LogSource,
                $"Strategy '{strategy.Name}' training completed (validated assessment) - " +
                $"reason: {assessment?.Reason ?? "Unavailable"}, " +
                $"calibration titles: {assessment?.Evidence.CalibrationTitles ?? 0}, " +
                $"acceptance titles: {assessment?.Evidence.AcceptanceTitles ?? 0}, " +
                $"candidate loss: {assessment?.Utility.CandidateLoss}, " +
                $"calibration-only loss: {assessment?.ProvisionalServing?.SelectedCalibration.MixtureLoss} " +
                $"(trained on {trainSplit.Count} examples).",
                _logger);
        }
        else if (trained)
        {
            // Compute ranking metrics on the held-out set for honest generalization assessment.
            // When no held-out split is available (small dataset), fall back to training-set metrics.
            var metricsSource = heldOutSplit.Count >= 2 ? heldOutSplit : trainSplit;
            var metricsLabel = heldOutSplit.Count >= 2 ? "validation-set" : "training-set fit";

            var (precisionAtK, recallAtK, ndcgAtK) = RankingMetrics.ComputeAll(
                metricsSource,
                strategy);

            _pluginLog.LogInfo(
                LogSource,
                $"Strategy '{strategy.Name}' training completed ({metricsLabel}) - " +
                $"P@{RankingMetrics.DefaultK}: {precisionAtK:F3}, " +
                $"R@{RankingMetrics.DefaultK}: {recallAtK:F3}, " +
                $"NDCG@{RankingMetrics.DefaultK}: {ndcgAtK:F3} " +
                $"(trained on {trainSplit.Count}, evaluated on {metricsSource.Count} examples).",
                _logger);
        }
        else
        {
            _pluginLog.LogInfo(
                LogSource,
                $"Strategy '{strategy.Name}' training skipped (insufficient support or unchanged inputs).",
                _logger);
        }

        return trained;
    }

    /// <summary>
    ///     Loads discovery feedback for training, best-effort. Extracted verbatim from TrainCore; returns null when the store is absent or throws.
    /// </summary>
    /// <returns>The discovery feedback results, or <c>null</c>.</returns>
    private IReadOnlyList<DiscoveryFeedbackResult>? LoadDiscoveryFeedback()
    {
        IReadOnlyList<DiscoveryFeedbackResult>? discoveryFeedback = null;
        if (_discoveryFeedbackStore != null)
        {
            try
            {
                discoveryFeedback = _discoveryFeedbackStore.LoadAll();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                LogTrainingFailure("Could not load discovery feedback for training", ex.HResult);
            }
        }

        return discoveryFeedback;
    }

    private void LogTrainingFailure(string operation, int hResult)
        => _pluginLog.LogWarning(LogSource, $"{operation} (HResult: {hResult}).", null, _logger);

    /// <summary>
    ///     Keeps recent examples and deterministically selects a fraction of older ones using cryptographic hash priorities.
    /// </summary>
    /// <param name="examples">All built training examples.</param>
    /// <param name="previousResults">The previous-run recommendation results (for the recency cutoff).</param>
    /// <returns>The selected training examples for the incremental run.</returns>
    private List<TrainingExample> ApplyIncrementalSampling(
        List<TrainingExample> examples,
        IReadOnlyList<RecommendationResult> previousResults)
    {
        var latestGeneratedAt = previousResults.Max(r => (DateTime?)r.GeneratedAt)
            ?? examples.Max(example => (DateTime?)example.GeneratedAtUtc)
            ?? DateTime.UtcNow;
        var cutoff = latestGeneratedAt.AddDays(-1);

        var newExamples = new List<TrainingExample>();
        var oldExamples = new List<TrainingExample>();

        foreach (var ex in examples)
        {
            if (ex.GeneratedAtUtc >= cutoff)
            {
                newExamples.Add(ex);
            }
            else
            {
                oldExamples.Add(ex);
            }
        }

        if (oldExamples.Count == 0)
        {
            return newExamples;
        }

        var batchSeed = unchecked((int)latestGeneratedAt.Ticks ^ (int)(latestGeneratedAt.Ticks >> 32) ^ examples.Count);
        var sampleCount = Math.Clamp(
            (int)(oldExamples.Count * EngineConstants.IncrementalOldSampleRatio),
            1,
            oldExamples.Count);

        var sampledOld = SelectReplayExamples(oldExamples, sampleCount, RecommendationEngine.ComputeStableSeed(Guid.Empty, batchSeed));
        var combined = new List<TrainingExample>(newExamples.Count + sampleCount);
        combined.AddRange(newExamples);
        combined.AddRange(sampledOld);

        _pluginLog.LogInfo(
            LogSource,
            $"Incremental training: {newExamples.Count} new + {sampleCount} sampled old " +
            $"(from {oldExamples.Count} total old) = {combined.Count} examples.",
            _logger);

        return combined;
    }

    /// <summary>Assigns reproducible SHA-256 priorities without using a security-sensitive random generator.</summary>
    /// <param name="examples">Older observations in their existing order.</param>
    /// <param name="sampleCount">Number of distinct rows to retain.</param>
    /// <param name="batchSeed">The established deterministic batch context.</param>
    /// <returns>Selected rows without replacement; input ordering is unchanged.</returns>
    private static List<TrainingExample> SelectReplayExamples(List<TrainingExample> examples, int sampleCount, int batchSeed)
    {
        var priorities = new (ulong Priority, int Index)[examples.Count];
        Span<byte> input = stackalloc byte[24];
        Span<byte> digest = stackalloc byte[32];
        BinaryPrimitives.WriteInt32LittleEndian(input, batchSeed);
        for (var i = 0; i < examples.Count; i++)
        {
            examples[i].ObservationId.TryWriteBytes(input.Slice(4, 16));
            BinaryPrimitives.WriteInt32LittleEndian(input[20..], i);
            SHA256.HashData(input, digest);
            priorities[i] = (BinaryPrimitives.ReadUInt64LittleEndian(digest), i);
        }

        Array.Sort(priorities);
        return priorities.Take(sampleCount).Select(row => examples[row.Index]).ToList();
    }

    /// <summary>
    ///     Splits the training examples into a train split and a most-recent held-out validation split.
    /// </summary>
    /// <param name="trainingExamples">The examples to split.</param>
    /// <param name="trainSplit">Receives the training split.</param>
    /// <param name="heldOutSplit">Receives the held-out validation split.</param>
    private static void SplitHeldOut(
        List<TrainingExample> trainingExamples,
        out List<TrainingExample> trainSplit,
        out List<TrainingExample> heldOutSplit)
    {
        const int minExamplesForHeldOut = 20;
        const double heldOutFraction = 0.10;

        if (trainingExamples.Any(example => example.HasStableObservationId))
        {
            // The same user/title partition is reserved before global fitting, personal warm starts and replay.
            // A later watch/request changes the outcome, not membership; validation titles are never fit as contrasts either.
            trainSplit = trainingExamples.Where(example => !example.IsPermanentHoldout).ToList();
            heldOutSplit = trainingExamples.Where(example => example.IsPermanentHoldout && example.IsObserved)
                .OrderByDescending(example => example.GeneratedAtUtc).ToList();
            return;
        }

        if (trainingExamples.Count >= minExamplesForHeldOut)
        {
            // Sort by GeneratedAtUtc descending to pick the most recent as held-out
            var sorted = trainingExamples.OrderByDescending(e => e.GeneratedAtUtc).ToList();
            var heldOutCount = Math.Max(2, (int)(sorted.Count * heldOutFraction));
            heldOutSplit = sorted.GetRange(0, heldOutCount);
            trainSplit = sorted.GetRange(heldOutCount, sorted.Count - heldOutCount);
        }
        else
        {
            trainSplit = trainingExamples;
            heldOutSplit = [];
        }
    }

    /// <summary>Keeps optional observations and cancellation scoped to one training invocation.</summary>
    internal readonly record struct TrainingObservation(IProgress<double>? Progress, CancellationToken CancellationToken);

    private sealed record TrainingBatch(List<TrainingExample> Examples, IReadOnlyList<RecommendationResult> PreviousResults);

    private sealed record TrainingInputs(Collection<UserWatchProfile> Profiles, IReadOnlyList<RecommendationResult> PreviousResults);
}
