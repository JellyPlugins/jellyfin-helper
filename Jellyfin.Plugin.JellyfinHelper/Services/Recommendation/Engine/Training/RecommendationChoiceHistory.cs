using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;

/// <summary>Bounded observed-choice replay across playlist generations; publication never creates or renews evidence.</summary>
internal sealed class RecommendationChoiceHistory
{
    private const int MaximumEntries = 4096;
    private const int MaximumPerUser = 1024;
    private const int MaximumFileBytes = 64 * 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly Lock _persistenceGate = new();
    private readonly Lock _writerGate = new();
    private readonly Dictionary<(Guid User, Guid Title), TrainingExample> _entries = [];
    private readonly IFileSystem? _fileSystem;
    private readonly string? _path;
    private TrainingExample[] _unprovenCaptures = [];
    private Task<bool>? _pendingSave;
    private long _generation;
    private long _savedGeneration;

    internal RecommendationChoiceHistory(IFileSystem? fileSystem = null, string? path = null)
    {
        _fileSystem = fileSystem;
        _path = path is not null && Path.IsPathFullyQualified(path) ? path : null;
        Load();
    }

    internal TimeProvider WaitTimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the live, network-free native source qualifier supplied by DI; original captures are never stamped from it.</summary>
    internal Func<Guid?>? CompletionSourceEpoch { get; init; }

    internal List<TrainingExample> Merge(
        IReadOnlyList<TrainingExample> current,
        IReadOnlySet<Guid> activeUsers,
        DateTime referenceTime,
        IReadOnlySet<(Guid User, Guid Title)>? engagedTitles = null,
        ReplayScope? scope = null,
        IReadOnlySet<Guid>? unavailableIdentities = null,
        IReadOnlyList<TrainingExample>? originalCaptures = null)
    {
        var eligibleTitles = scope?.EligibleTitles;
        var canUseLibraryItem = scope?.CanUseLibraryItem;
        var canUseCapturedItem = scope?.CanUseCapturedItem;
        var sourceEpoch = CompletionSourceEpoch?.Invoke();
        var originalRows = originalCaptures ?? current;
        bool UnknownSource(TrainingExample row) => HasUnknownCompletionSource(row, CompletionSourceEpoch is not null, sourceEpoch);
        TrainingExample Qualify(TrainingExample row) => UnknownSource(row) ? row.WithUncertifiedCompletion() : row;
        var unqualifiedOriginals = originalRows.Where(row => UnknownSource(row) || HasUncertifiedChoice(row))
            .Select(row => row.Copy()).ToArray();
        current = current.Select(Qualify).ToArray();
        var engaged = current.Where(row => row.IsObserved && row.HasStableObservationId).Select(Key).ToHashSet();
        engaged.UnionWith(engagedTitles ?? new HashSet<(Guid, Guid)>());
        var captures = originalRows.Select(row => PrepareStoredChoice(Qualify(row), engaged, referenceTime, eligibleTitles, canUseLibraryItem, canUseCapturedItem, unavailableIdentities)).ToArray();
        // Withdraw comparisons from both fitting and admission. LastPlayedDate cannot
        // recover an alternative's first engagement, and a later watch must not revive
        // a prior unobserved comparison on the next publication or restart.
        current = current.Where(row => !row.IsContrastSample || (!engaged.Contains(Key(row)) && (eligibleTitles is null || eligibleTitles.Contains(Key(row)))))
            .Select(row => WithoutEngagedAlternatives(WithoutUnavailableIdentities(row, unavailableIdentities, referenceTime), engaged, referenceTime, eligibleTitles, canUseLibraryItem, canUseCapturedItem)).ToArray();
        var observed = current.Where(row => row.IsObserved && row.HasStableObservationId)
            .GroupBy(Key).ToDictionary(group => group.Key, group => group.OrderByDescending(row => row.GeneratedAtUtc).First());
        var result = current.ToList();
        var replayed = new List<TrainingExample>();
        lock (_gate)
        {
            var restored = RestoreProvenCaptures(sourceEpoch, referenceTime);

            _unprovenCaptures = _unprovenCaptures.Except(restored).Concat(unqualifiedOriginals)
                .Concat(_entries.Values.Where(UnknownSource).Select(row => row.Copy()))
                .GroupBy(row => (row.UserId, row.ObservationId, PredictionTime(row), Opportunity(row)?.ChosenAtUtc, row.CompletionEpoch))
                .Select(group => group.First()).Take(MaximumEntries).ToArray();
            foreach (var key in _entries.Keys.Where(key => activeUsers.Contains(key.User)).ToArray())
            {
                _entries[key] = PrepareStoredChoice(Qualify(_entries[key]), engaged, referenceTime, eligibleTitles, canUseLibraryItem, canUseCapturedItem, unavailableIdentities);
            }

            PruneInvalidChoices(activeUsers, observed, referenceTime, unavailableIdentities);
            CaptureCurrentChoices(captures, activeUsers, observed, referenceTime, unavailableIdentities);

            var retained = BalancedEntries();
            _entries.Clear();
            foreach (var row in retained)
            {
                _entries[Key(row)] = row;
                var replay = WithoutEngagedAlternatives(WithoutUnavailableIdentities(row, unavailableIdentities, referenceTime), engaged, referenceTime, eligibleTitles, canUseLibraryItem, canUseCapturedItem);
                if (!current.Any(item => Key(item) == Key(row) && Opportunity(item)?.IsValid(item.ObservationId, referenceTime) == true)
                    && Valid(replay, referenceTime) && AddChoiceView(result, replay, referenceTime))
                {
                    replayed.Add(result[^1]);
                }
            }

            _generation++;
        }

        ApplyOpportunityContrasts(result, referenceTime, engaged, replayed);
        return result;
    }

    private TrainingExample[] RestoreProvenCaptures(Guid? sourceEpoch, DateTime referenceTime)
    {
        var restored = _unprovenCaptures.Where(row => CompletionSourceEpoch is not null && sourceEpoch.HasValue
            && row.CompletionEpoch == sourceEpoch && Valid(row, referenceTime)).ToArray();
        foreach (var row in restored)
        {
            _entries.TryAdd(Key(row), row.Copy());
        }

        return restored;
    }

    private static bool HasUnknownCompletionSource(TrainingExample row, bool hasSource, Guid? sourceEpoch)
        => hasSource && row.CompletionProofVersion == 1 && (!sourceEpoch.HasValue || row.CompletionEpoch != sourceEpoch);

    private static bool HasUnavailableIdentity(TrainingExample row, IReadOnlySet<Guid>? unavailable)
        => unavailable is { Count: > 0 } && (HasUnavailableSource(row.UserId, row.ObservationId, Opportunity(row)?.ChosenItemId, unavailable)
            || row.ObservationAliases?.Any(unavailable.Contains) == true
            || (Opportunity(row)?.Alternatives is { IsDefaultOrEmpty: false } alternatives
                && alternatives.OfType<RecommendationChoiceAlternative>().Any(alternative => HasUnavailableSource(row.UserId, alternative.ObservationId, alternative.LibraryItemId, unavailable))));

    private static bool HasUnavailableSource(Guid user, Guid observation, Guid? item, IReadOnlySet<Guid> unavailable)
        => unavailable.Contains(observation) || (item is { } source && source != Guid.Empty && unavailable.Contains(TrainingExample.CreateLibraryObservationId(user, source)));

    private static TrainingExample WithoutUnavailableIdentities(TrainingExample row, IReadOnlySet<Guid>? unavailable, DateTime referenceTime)
    {
        if (unavailable is null || !HasUnavailableIdentity(row, unavailable) || Opportunity(row) is not { } choice || !choice.IsValid(row.ObservationId, referenceTime))
        {
            return row;
        }

        // A bounded publication failure is not evidence that a past choice disappeared.
        // Keep the original capture in the registry; only the detached fitting view loses
        // comparisons whose chosen/alternative identities are unavailable this cycle.
        var chosenUnavailable = HasUnavailableSource(row.UserId, row.ObservationId, choice.ChosenItemId, unavailable) || row.ObservationAliases?.Any(unavailable.Contains) == true;
        var alternatives = choice.Alternatives.Where(alternative => !chosenUnavailable && !HasUnavailableSource(row.UserId, alternative.ObservationId, alternative.LibraryItemId, unavailable)).ToImmutableArray();
        return WithOpportunity(row, alternatives.IsEmpty ? null : choice with { Alternatives = alternatives });
    }

    private void PruneInvalidChoices(IReadOnlySet<Guid> activeUsers, Dictionary<(Guid User, Guid Title), TrainingExample> observed, DateTime referenceTime, IReadOnlySet<Guid>? unavailable)
    {
        foreach (var key in _entries.Keys.Where(key => !activeUsers.Contains(key.User)
            || (observed.TryGetValue(key, out var row) ? row.Label <= .5 : !HasUnavailableIdentity(_entries[key], unavailable))
            || !Valid(_entries[key], referenceTime)).ToArray())
        {
            _entries.Remove(key);
        }
    }

    private void CaptureCurrentChoices(
        IReadOnlyList<TrainingExample> current,
        IReadOnlySet<Guid> activeUsers,
        Dictionary<(Guid User, Guid Title), TrainingExample> observed,
        DateTime referenceTime,
        IReadOnlySet<Guid>? unavailable)
    {
        foreach (var row in current.Where(row => activeUsers.Contains(row.UserId) && !row.IdentityQuarantined && Valid(row, referenceTime)
            && (observed.TryGetValue(Key(row), out var outcome) ? outcome.Label > .5 : HasUnavailableIdentity(row, unavailable))))
        {
            var key = Key(row);
            if (!_entries.TryGetValue(key, out var previous) || Opportunity(row)!.ChosenAtUtc > Opportunity(previous)!.ChosenAtUtc)
            {
                _entries[key] = row.Copy();
            }
        }
    }

    private static TrainingExample PrepareStoredChoice(TrainingExample stored, HashSet<(Guid User, Guid Title)> engaged, DateTime referenceTime, IReadOnlySet<(Guid User, Guid Title)>? eligibleTitles, Func<Guid, Guid, bool>? canUseLibraryItem, Func<Guid, Guid, Guid, bool>? canUseCapturedItem, IReadOnlySet<Guid>? unavailable)
    {
        // Unavailable identities and legacy rows stay dormant rather than losing evidence
        // through a missing identity/physical proof. Genuine engagement still withdraws
        // its comparisons permanently; the separate fitting view applies current scope.
        if (HasUnavailableIdentity(stored, unavailable)
            || ((canUseLibraryItem is not null || canUseCapturedItem is not null) && !HasPhysicalProvenance(Opportunity(stored))))
        {
            return WithoutEngagedAlternatives(stored, engaged, referenceTime, null, null, null);
        }

        return WithoutEngagedAlternatives(stored, engaged, referenceTime, eligibleTitles, canUseLibraryItem, canUseCapturedItem);
    }

    /// <summary>Checks only referenced replay identities against the current catalog, keeping memory bounded by the stored comparisons.</summary>
    /// <param name="current">This run's current outcomes and choices.</param>
    /// <param name="activeUsers">Users whose current profiles were available.</param>
    /// <param name="canUseLibraryItem">The separate current physical-copy permission check.</param>
    /// <param name="canUseCapturedItem">Current typed identity validation for this referenced copy.</param>
    /// <param name="cancellationToken">Cooperative cancellation during catalog matching.</param>
    /// <returns>Eligible referenced identities; missing/removed titles never become implicit engagement.</returns>
    internal HashSet<(Guid User, Guid Title)> CaptureEligibleReplayTitles(
        IReadOnlyList<TrainingExample> current,
        IReadOnlySet<Guid> activeUsers,
        Func<Guid, Guid, bool> canUseLibraryItem,
        Func<Guid, Guid, Guid, bool> canUseCapturedItem,
        CancellationToken cancellationToken)
    {
        var needed = CaptureNeededReplayReferences(current, activeUsers);
        var eligible = new HashSet<(Guid User, Guid Title)>();
        foreach (var reference in needed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference.Item is { } item && item != Guid.Empty && reference.Title != Guid.Empty
                && canUseLibraryItem(reference.User, item) && canUseCapturedItem(reference.User, item, reference.Title))
            {
                eligible.Add((reference.User, reference.Title));
            }
        }

        return eligible;
    }

    /// <summary>Captures physical/title references including dormant proof, without asserting current eligibility or recommendation utility.</summary>
    /// <param name="current">The current detached fitting views.</param>
    /// <param name="activeUsers">Owners whose current profiles were available.</param>
    /// <returns>Bounded referenced identities, including their original physical copies.</returns>
    internal HashSet<(Guid User, Guid Title, Guid? Item)> CaptureNeededReplayReferences(IReadOnlyList<TrainingExample> current, IReadOnlySet<Guid> activeUsers)
    {
        var needed = new HashSet<(Guid User, Guid Title, Guid? Item)>();
        lock (_gate)
        {
            // Dormant proof cannot authorize fitting, but its original physical/title aliases
            // still need identity validation so provider corrections cannot escape quarantine.
            foreach (var row in current.Concat(_entries.Values).Concat(_unprovenCaptures).Where(row => activeUsers.Contains(row.UserId) && (Opportunity(row) is not null || row.IsContrastSample)))
            {
                needed.Add((row.UserId, row.ObservationId, Opportunity(row)?.ChosenItemId));
                if (Opportunity(row)?.Alternatives is { IsDefaultOrEmpty: false } alternatives)
                {
                    foreach (var alternative in alternatives.OfType<RecommendationChoiceAlternative>().Take(RecommendationChoiceEvidence.MaximumAlternatives))
                    {
                        needed.Add((row.UserId, alternative.ObservationId, alternative.LibraryItemId));
                    }
                }
            }
        }

        return needed;
    }

    private static bool HasPhysicalProvenance(RecommendationChoiceEvidence? choice)
        => IsKnownLibraryId(choice?.ChosenItemId) && choice!.Alternatives.All(alternative => IsKnownLibraryId(alternative.LibraryItemId));

    private static bool IsKnownLibraryId(Guid? itemId) => itemId.HasValue && itemId.Value != Guid.Empty;

    private static TrainingExample WithoutEngagedAlternatives(TrainingExample row, HashSet<(Guid User, Guid Title)> engaged, DateTime referenceTime, IReadOnlySet<(Guid User, Guid Title)>? eligibleTitles, Func<Guid, Guid, bool>? canUseLibraryItem, Func<Guid, Guid, Guid, bool>? canUseCapturedItem)
    {
        if (row.Choice is not null && (row.CompletionProofVersion != 1 || !row.OutcomeAtUtc.HasValue))
        {
            return row.WithUncertifiedCompletion();
        }

        if (row.Choice is not null && (!row.HasRecommendationUtilityProof || row.ChoiceProofVersion != 1))
        {
            return row.WithoutUtilityProof();
        }

        if (Opportunity(row) is not { } choice || !choice.IsValid(row.ObservationId, referenceTime))
        {
            return row;
        }

        var chosenEligible = (eligibleTitles is null || eligibleTitles.Contains(Key(row)))
            && IsCapturedReferenceAllowed(row.UserId, choice.ChosenItemId, row.ObservationId, canUseLibraryItem, canUseCapturedItem);
        var alternatives = choice.Alternatives.Where(alternative => chosenEligible && !engaged.Contains((row.UserId, alternative.ObservationId))
            && (eligibleTitles is null || eligibleTitles.Contains((row.UserId, alternative.ObservationId)))
            && IsCapturedReferenceAllowed(row.UserId, alternative.LibraryItemId, alternative.ObservationId, canUseLibraryItem, canUseCapturedItem)).ToImmutableArray();
        if (alternatives.Length == choice.Alternatives.Length)
        {
            return row;
        }

        return WithOpportunity(row, alternatives.IsEmpty ? null : choice with { Alternatives = alternatives });
    }

    private static bool IsCapturedReferenceAllowed(Guid user, Guid? item, Guid observation, Func<Guid, Guid, bool>? physical, Func<Guid, Guid, Guid, bool>? identity)
    {
        if (physical is null && identity is null)
        {
            return true;
        }

        return IsKnownLibraryId(item) && (physical is null || physical(user, item!.Value))
            && (identity is null || identity(user, item!.Value, observation));
    }

    internal static bool AddChoiceView(List<TrainingExample> result, TrainingExample row, DateTime referenceTime)
    {
        // Two feature views remain one observed title, not two watches. Preserve the
        // caller's prediction and labels while sharing its original sample-weight budget.
        var current = result.Select((item, index) => (Item: item, Index: index))
            .Where(item => item.Item.IsObserved && item.Item.HasStableObservationId && Key(item.Item) == Key(row)
                && item.Item.ComputeEffectiveWeight(referenceTime) >= LearnedScoringStrategy.MinSampleWeight).ToArray();
        var budget = current.Sum(item => item.Item.SampleWeight);
        if (budget <= 0)
        {
            return false;
        }

        var scale = budget / (budget + row.SampleWeight);
        if (row.ComputeEffectiveWeight(referenceTime) * scale < LearnedScoringStrategy.MinSampleWeight
            || current.Any(item => item.Item.ComputeEffectiveWeight(referenceTime) * scale < LearnedScoringStrategy.MinSampleWeight))
        {
            // A historical view must never erase an otherwise usable current observation.
            return false;
        }

        foreach (var item in current)
        {
            var copy = item.Item.Copy();
            copy.SampleWeight *= scale;
            result[item.Index] = copy;
        }

        var replay = row.Copy();
        replay.SampleWeight *= scale;
        replay.Label = current.OrderByDescending(item => item.Item.GeneratedAtUtc).First().Item.Label;
        result.Add(replay);
        return true;
    }

    internal static void ApplyOpportunityContrasts(
        List<TrainingExample> result,
        DateTime referenceTime,
        HashSet<(Guid User, Guid Title)> engaged,
        IReadOnlyList<TrainingExample>? replayed = null)
    {
        var opportunities = result.Where(row => Valid(row, referenceTime) && !row.IsPermanentHoldout)
            .GroupBy(row => (row.UserId, Opportunity(row)!.RecommendedAtUtc)).ToArray();
        var qualified = opportunities.SelectMany(opportunity => opportunity.SelectMany(row => Opportunity(row)!.Alternatives)
            .Select(alternative => (opportunity.Key.UserId, opportunity.Key.RecommendedAtUtc, alternative.ObservationId))).ToHashSet();
        // Unshown frontier candidates and other users' recommendations do not establish
        // an independent rejection. Only this user's actual chronological choice can
        // authorize its bounded, explicitly unobserved relative comparisons for fitting.
        result.RemoveAll(row => row.IsContrastSample && !qualified.Contains((row.UserId, PredictionTime(row), row.ObservationId)));
        foreach (var opportunity in opportunities)
        {
            var allowed = opportunity.SelectMany(row => Opportunity(row)!.Alternatives).Select(alternative => alternative.ObservationId).ToHashSet();
            var existing = result.Where(row => row.IsContrastSample && row.UserId == opportunity.Key.UserId
                && PredictionTime(row) == opportunity.Key.RecommendedAtUtc && allowed.Contains(row.ObservationId)).ToArray();
            var added = (replayed ?? []).Where(row => row.UserId == opportunity.Key.UserId && Opportunity(row)!.RecommendedAtUtc == opportunity.Key.RecommendedAtUtc)
                .OrderBy(row => row.ObservationId).SelectMany(row => Opportunity(row)!.Alternatives);
            var alternatives = existing.Select(row => new RecommendationChoiceAlternative(row.ObservationId, row.Features)).Concat(added)
                .Concat(opportunity.Where(row => row.Choice is null).SelectMany(row => Opportunity(row)!.Alternatives))
                .Where(alternative => !engaged.Contains((opportunity.Key.UserId, alternative.ObservationId)))
                .GroupBy(alternative => alternative.ObservationId).Select(group => group.First())
                .OrderBy(alternative => alternative.ObservationId).ToArray();
            result.RemoveAll(row => row.IsContrastSample && row.UserId == opportunity.Key.UserId
                && PredictionTime(row) == opportunity.Key.RecommendedAtUtc && allowed.Contains(row.ObservationId));
            var retained = alternatives.Take(RecommendationChoiceBuilder.FittingAlternativeLimit(opportunity.Key.RecommendedAtUtc, referenceTime)).ToArray();
            foreach (var alternative in retained)
            {
                result.Add(new TrainingExample
                {
                    UserId = opportunity.Key.UserId,
                    ObservationId = alternative.ObservationId,
                    HasStableObservationId = true,
                    IsObserved = false,
                    IsContrastSample = true,
                    IsInferredPlaylistContrast = opportunity.All(row => row.Choice is null),
                    Label = EngineConstants.ExposureLabel,
                    SampleWeight = RecommendationChoiceBuilder.ContrastWeightBudget / retained.Length,
                    GeneratedAtUtc = opportunity.Key.RecommendedAtUtc,
                    PredictionAtUtc = opportunity.Key.RecommendedAtUtc,
                    PredictionOrigin = PredictionOrigin.Library,
                    Features = alternative.Features.Copy()
                });
            }
        }
    }

    private TrainingExample[] BalancedEntries()
    {
        var lanes = _entries.Values.GroupBy(row => row.UserId).OrderBy(group => group.Key)
            .Select(group => new Queue<TrainingExample>(group.OrderByDescending(row => row.IsPermanentHoldout)
                .ThenByDescending(row => Opportunity(row)!.ChosenAtUtc).Take(MaximumPerUser))).ToArray();
        var retained = new List<TrainingExample>();
        while (retained.Count < MaximumEntries && lanes.Any(lane => lane.Count > 0))
        {
            foreach (var lane in lanes.Where(lane => lane.Count > 0))
            {
                retained.Add(lane.Dequeue());
                if (retained.Count == MaximumEntries)
                {
                    break;
                }
            }
        }

        return retained.ToArray();
    }

    internal bool Save()
    {
        if (_fileSystem is null || _path is null)
        {
            return false;
        }

        lock (_persistenceGate)
        {
            try
            {
                using var mutation = Plugin.Instance?.EnterDataMutation(_path);
                TrainingExample[] rows;
                long generation;
                lock (_gate)
                {
                    rows = BalancedEntries().Concat(_unprovenCaptures).Take(MaximumEntries).Select(row => row.Copy()).ToArray();
                    generation = _generation;
                }

                var json = JsonSerializer.SerializeToUtf8Bytes(new StoredChoices(CandidateFeatures.FeatureCount, rows), JsonDefaults.Options);
                while (json.Length > MaximumFileBytes && rows.Length > 0)
                {
                    rows = rows.Take(rows.Length / 2).ToArray();
                    json = JsonSerializer.SerializeToUtf8Bytes(new StoredChoices(CandidateFeatures.FeatureCount, rows), JsonDefaults.Options);
                }

                _fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                _fileSystem.File.WriteAllBytes(_path + ".tmp", json);
                _fileSystem.File.Move(_path + ".tmp", _path, overwrite: true);
                lock (_gate)
                {
                    _savedGeneration = generation;
                }

                return true;
            }
            catch (Exception exception) when (!exception.IsFatal())
            {
                return false;
            }
        }
    }

    internal async Task<bool> SaveAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fileSystem is null || _path is null)
        {
            return false;
        }

        long requested;
        lock (_gate)
        {
            requested = _generation;
        }

        Task<bool> writer;
        lock (_writerGate)
        {
            writer = _pendingSave is { IsCompleted: false } active ? active : Task.Run(Save, CancellationToken.None);
            _pendingSave = writer;
        }

        try
        {
            var saved = await writer.WaitAsync(TimeSpan.FromSeconds(2), WaitTimeProvider, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                return saved && _savedGeneration >= requested;
            }
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private void Load()
    {
        if (_fileSystem is null || _path is null)
        {
            return;
        }

        try
        {
            if (!_fileSystem.File.Exists(_path) || _fileSystem.FileInfo.New(_path).Length > MaximumFileBytes)
            {
                return;
            }

            var saved = JsonSerializer.Deserialize<StoredChoices>(_fileSystem.File.ReadAllText(_path), JsonDefaults.Options);
            if (saved?.FeatureCount != CandidateFeatures.FeatureCount)
            {
                return;
            }

            _unprovenCaptures = (saved.Examples ?? []).Where(row => row is not null && HasUncertifiedChoice(row))
                .Take(MaximumEntries).Select(row => row.Copy()).ToArray();
            foreach (var row in (saved.Examples ?? []).Where(row => row is not null && Valid(row, DateTime.UtcNow)).Take(MaximumEntries))
            {
                _entries[Key(row)] = row.Copy();
            }
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            // Corrupt optional replay is never a reason to discard the current real watches.
        }
    }

    private static bool Valid(TrainingExample row, DateTime referenceTime)
        => row.UserId != Guid.Empty && row.IsObserved && row.HasStableObservationId && row.Label > .5
            && ((row.FittingOpportunity is not null && row.Choice is null)
                || (row.HasRecommendationUtilityProof && row.ChoiceProofVersion == 1
                    && row.CompletionProofVersion == 1 && row.OutcomeAtUtc.HasValue
                    && row.OutcomeAtUtc >= row.Choice?.ChosenAtUtc && row.OutcomeAtUtc <= referenceTime))
            && row.Features is not null && Opportunity(row)?.IsValid(row.ObservationId, referenceTime) == true
            && PredictionTime(row).Kind == DateTimeKind.Utc && PredictionTime(row) == Opportunity(row)!.RecommendedAtUtc
            && row.ComputeEffectiveWeight(referenceTime) >= LearnedScoringStrategy.MinSampleWeight;

    private static RecommendationChoiceEvidence? Opportunity(TrainingExample row) => row.Choice ?? row.FittingOpportunity;

    private static bool HasUncertifiedChoice(TrainingExample row)
        => row.Choice is not null && (row.CompletionProofVersion != 1 || !row.HasRecommendationUtilityProof || row.ChoiceProofVersion != 1);

    private static TrainingExample WithOpportunity(TrainingExample row, RecommendationChoiceEvidence? opportunity)
    {
        var copy = row.Copy();
        copy.Choice = row.Choice is null ? null : opportunity?.Copy();
        copy.FittingOpportunity = row.FittingOpportunity is null ? null : opportunity?.Copy();
        return copy;
    }

    private static (Guid User, Guid Title) Key(TrainingExample row) => (row.UserId, row.ObservationId);

    private static DateTime PredictionTime(TrainingExample row) => row.PredictionAtUtc ?? row.GeneratedAtUtc;

    /// <summary>Current catalog eligibility and physical/typed permission checks travel together; the scope is never persisted as evidence.</summary>
    internal sealed record ReplayScope(IReadOnlySet<(Guid User, Guid Title)>? EligibleTitles = null, Func<Guid, Guid, bool>? CanUseLibraryItem = null, Func<Guid, Guid, Guid, bool>? CanUseCapturedItem = null);

    private sealed record StoredChoices(int FeatureCount, TrainingExample[] Examples);
}
