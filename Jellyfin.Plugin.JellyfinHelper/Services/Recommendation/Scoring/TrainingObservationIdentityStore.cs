using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>Freezes user/title aliases before fitting; provider resolution cannot make used evidence fresh.</summary>
internal sealed class TrainingObservationIdentityStore
{
    private const int MaximumAliases = 500000;
    private const int MaximumFileBytes = 64 * 1024 * 1024;
    private const string Marker = "JFH-OBSERVATION-IDENTITIES-1";
    private readonly Lock _gate = new();
    private readonly string? _path;
    private readonly IFileSystem _files;
    private readonly Action<string, string> _write;
    private readonly int _maximumAliases;
    private readonly int _maximumFileBytes;
    private Dictionary<Guid, Binding>? _bindings;
    private Dictionary<Guid, Binding>? _pendingBindings;
    private string? _pendingEnvelope;
    private bool _committed;
    private bool _requiresMigration;
    private CapacityStatus _capacity = new(false, 0, 0, 0);

    internal TrainingObservationIdentityStore(string? path = null, IFileSystem? files = null, Action<string, string>? write = null, int maximumAliases = MaximumAliases, int maximumFileBytes = MaximumFileBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumAliases);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFileBytes);
        if (path is not null && !Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("The identity store path must be fully qualified.", nameof(path));
        }

        _path = path;
        _files = files ?? new FileSystem();
        _write = write ?? ((target, text) => AtomicFile.WriteAllText(target, text));
        _maximumAliases = Math.Min(maximumAliases, MaximumAliases);
        _maximumFileBytes = Math.Min(maximumFileBytes, MaximumFileBytes);
    }

    /// <summary>Gets the last bounded publication outcome; a full registry never releases existing evidence.</summary>
    internal CapacityStatus Capacity
    {
        get
        {
            lock (_gate)
            {
                return _capacity;
            }
        }
    }

    /// <summary>Commits alias bindings before returning any normalized fitting or evaluation inputs.</summary>
    /// <param name="examples">Detached current-contract observations.</param>
    /// <param name="references">Current permitted physical/title bindings.</param>
    /// <param name="required">Whether a working current-contract model already depends on these bindings.</param>
    /// <returns>Copies preserving original features, labels and timestamps, with stable identities.</returns>
    internal List<TrainingExample> Normalize(IReadOnlyList<TrainingExample> examples, IReadOnlyList<Reference> references, bool required = false)
    {
        lock (_gate)
        {
            EnsureLoaded(required);
            var ordered = references.OrderBy(value => value.User).ThenBy(value => value.Item).ToArray();
            var needed = NeededAliases(examples, ordered);
            var next = BuildView(examples, ordered, needed, admitNew: true);
            if (TryCommit(next.Bindings))
            {
                _capacity = new CapacityStatus(false, next.Bindings.Count, 0, next.CompactedAliases);
                return Project(examples, next, limited: false);
            }

            // Capacity selects identities, never labels. Keep the already-bound cohort trainable;
            // rows whose required physical/provider links cannot be published stay withheld.
            var limited = BuildView(examples, ordered, needed, admitNew: false);
            if (!TryCommit(limited.Bindings))
            {
                limited.BlockUncommittedChanges(_bindings!);
                var blocked = limited.Blocked;
                limited = new BindingView(_bindings!);
                limited.Blocked.UnionWith(blocked);
            }

            var retained = Project(examples, limited, limited: true);
            _capacity = new CapacityStatus(true, limited.Bindings.Count, examples.Count - retained.Count, limited.CompactedAliases)
            {
                WithheldIdentities = limited.Blocked.ToImmutableHashSet()
            };
            return retained;
        }
    }

    private BindingView BuildView(IReadOnlyList<TrainingExample> examples, IReadOnlyList<Reference> references, HashSet<Guid> needed, bool admitNew)
    {
        var view = new BindingView(_bindings!);
        view.CompactUnused(needed);
        foreach (var reference in references.Where(reference => reference.User != Guid.Empty && reference.Item != Guid.Empty))
        {
            var library = TrainingExample.CreateLibraryObservationId(reference.User, reference.Item);
            var provider = TrainingExample.CreateTitleObservationId(reference.User, reference.Item, reference.Tmdb, reference.IsSeries);
            if (!admitNew && (!view.Bindings.ContainsKey(library) || !view.Bindings.ContainsKey(provider)))
            {
                view.BlockReference(library, provider);
                continue;
            }

            Bind(view, reference, library, provider);
        }

        RegisterObservations(view, examples, admitNew);
        PinEvidence(view, examples, DateTime.UtcNow);
        return view;
    }

    private static void RegisterObservations(BindingView view, IReadOnlyList<TrainingExample> examples, bool admitNew)
    {
        foreach (var row in examples.Where(IsStable))
        {
            if (view.Bindings.TryGetValue(row.ObservationId, out var existing))
            {
                ValidateOwner(existing, row.UserId);
            }
            else if (admitNew)
            {
                view.Set(row.ObservationId, new Binding(row.UserId, row.ObservationId, false, false));
            }
            else
            {
                view.Blocked.Add(row.ObservationId);
            }
        }
    }

    private static bool IsStable(TrainingExample row)
        => row.HasStableObservationId && row.UserId != Guid.Empty && row.ObservationId != Guid.Empty;

    private static void PinEvidence(BindingView view, IReadOnlyList<TrainingExample> examples, DateTime referenceTime)
    {
        foreach (var row in examples.Where(row => view.HasPublishedSource(row) && !row.IdentityQuarantined
            && row.Features.FeatureDerivationVersion == CandidateFeatures.CurrentFeatureDerivationVersion
            && (row.IsObserved || row.IsContrastSample || row.IsPassiveSample)
            && row.ComputeEffectiveWeight(referenceTime) >= LearnedScoringStrategy.MinSampleWeight))
        {
            view.Pin(row.ObservationId, row.UserId);
            foreach (var choice in ComparisonSnapshots(row).Where(choice => choice.IsValid(row.ObservationId, referenceTime) && choice.HasCompatibleDerivation(CandidateFeatures.CurrentFeatureDerivationVersion)))
            {
                foreach (var alternative in choice.Alternatives)
                {
                    // A retained comparison also owns its aliases, even before the optimizer uses it.
                    view.Pin(alternative.ObservationId, row.UserId, alternative.LibraryItemId);
                }
            }
        }
    }

    private static HashSet<Guid> NeededAliases(IReadOnlyList<TrainingExample> examples, IReadOnlyList<Reference> references)
    {
        var needed = new HashSet<Guid>();
        foreach (var reference in references.Where(reference => reference.User != Guid.Empty && reference.Item != Guid.Empty))
        {
            needed.Add(TrainingExample.CreateLibraryObservationId(reference.User, reference.Item));
            needed.Add(TrainingExample.CreateTitleObservationId(reference.User, reference.Item, reference.Tmdb, reference.IsSeries));
        }

        foreach (var row in examples.Where(IsStable))
        {
            needed.Add(row.ObservationId);
            needed.UnionWith(row.ObservationAliases ?? []);
            foreach (var choice in ComparisonSnapshots(row).Where(choice => !choice.Alternatives.IsDefaultOrEmpty))
            {
                needed.UnionWith(choice.Alternatives.OfType<RecommendationChoiceAlternative>().Select(alternative => alternative.ObservationId));
            }
        }

        return needed;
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

    private static List<TrainingExample> Project(IReadOnlyList<TrainingExample> examples, BindingView view, bool limited)
    {
        var aliases = view.Aliases();
        return examples.Where(row => !limited || view.CanUse(row))
            .Select(row => NormalizeRow(row, view.Bindings, aliases, view.Blocked)).ToList();
    }

    private static bool HasBlockedSource(Guid user, Guid? item, HashSet<Guid> blocked)
        => item is { } source && source != Guid.Empty && blocked.Contains(TrainingExample.CreateLibraryObservationId(user, source));

    /// <summary>Projects full original captures without dropping temporarily unbound alternatives or publishing new aliases.</summary>
    /// <param name="captures">Original certified-choice or inferred fitting-comparison snapshots; projection never upgrades their proof.</param>
    /// <returns>Detached canonical captures with unavailable alternatives retained.</returns>
    internal List<TrainingExample> NormalizeCapturedChoices(IReadOnlyList<TrainingExample> captures)
    {
        lock (_gate)
        {
            var bindings = _bindings ?? throw new IOException("Observation bindings must be normalized before retaining original choices.");
            var aliases = bindings.GroupBy(pair => pair.Value.Root).ToDictionary(group => group.Key, group => group.Select(pair => pair.Key).Order().ToArray());
            return captures.Select(row => ProjectCapturedChoice(row, bindings, aliases)).ToList();
        }
    }

    private static TrainingExample ProjectCapturedChoice(TrainingExample row, Dictionary<Guid, Binding> bindings, Dictionary<Guid, Guid[]> aliases)
    {
        if (!IsStable(row) || row.Features is null || !bindings.TryGetValue(row.ObservationId, out var binding))
        {
            return row;
        }

        ValidateOwner(binding, row.UserId);
        var copy = row.WithObservationBinding(binding.Root, aliases[binding.Root], binding.Quarantined);
        copy.Choice = ProjectCapturedComparison(row.Choice, row, binding, bindings);
        copy.FittingOpportunity = ProjectCapturedComparison(row.FittingOpportunity, row, binding, bindings);

        return copy;
    }

    private static RecommendationChoiceEvidence? ProjectCapturedComparison(RecommendationChoiceEvidence? choice, TrainingExample row, Binding binding, Dictionary<Guid, Binding> bindings)
    {
        if (choice is null || !choice.HasCompatibleDerivation(row.Features.FeatureDerivationVersion))
        {
            return null;
        }

        var alternatives = choice.Alternatives.Select(alternative => ProjectCapturedAlternative(alternative, row.UserId, bindings))
            .Where(alternative => alternative.ObservationId != binding.Root).DistinctBy(alternative => alternative.ObservationId).ToImmutableArray();
        return alternatives.IsEmpty ? null : choice with { ChosenObservationId = binding.Root, ChosenFeatures = choice.ChosenFeatures.Copy(), Alternatives = alternatives };
    }

    private static RecommendationChoiceAlternative ProjectCapturedAlternative(RecommendationChoiceAlternative alternative, Guid user, Dictionary<Guid, Binding> bindings)
    {
        if (!bindings.TryGetValue(alternative.ObservationId, out var binding))
        {
            return alternative with { Features = alternative.Features.Copy() };
        }

        ValidateOwner(binding, user);
        return alternative with { ObservationId = binding.Root, Features = alternative.Features.Copy() };
    }

    /// <summary>Validates a captured physical copy against both its retained root and current provider alias.</summary>
    /// <param name="user">The owning user.</param>
    /// <param name="item">The actual referenced library copy.</param>
    /// <param name="observation">The captured title identity.</param>
    /// <param name="currentAlias">The current raw provider/library identity.</param>
    /// <returns>False for unknown, conflicting or differently owned bindings.</returns>
    internal bool Matches(Guid user, Guid item, Guid observation, Guid currentAlias)
    {
        lock (_gate)
        {
            var library = TrainingExample.CreateLibraryObservationId(user, item);
            return _bindings?.TryGetValue(library, out var physical) == true && physical.User == user && !physical.Quarantined
                && _bindings.TryGetValue(currentAlias, out var current) && current.User == user && !current.Quarantined && current.Root == physical.Root
                && (observation == physical.Root || (_bindings.TryGetValue(observation, out var captured) && captured.User == user && !captured.Quarantined && captured.Root == physical.Root));
        }
    }

    private static void Bind(BindingView view, Reference reference, Guid library, Guid provider)
    {
        view.Bindings.TryGetValue(library, out var physical);
        view.Bindings.TryGetValue(provider, out var known);
        ValidateOwner(physical, reference.User);
        ValidateOwner(known, reference.User);
        if (IsProviderCorrection(view, library, provider, physical, known))
        {
            BindCorrection(view, reference.User, library, provider, physical!, known);
            return;
        }

        var root = physical?.Root ?? known?.Root ?? provider;
        if (physical is not null && known is not null && physical.Root != known.Root)
        {
            root = ResolveRoots(view, physical.Root, known.Root);
            if (root == Guid.Empty)
            {
                return;
            }
        }

        LinkReference(view, reference.User, library, provider, root);
    }

    private static bool IsProviderCorrection(BindingView view, Guid library, Guid provider, Binding? physical, Binding? known)
        => provider != library && physical is not null && known?.Root != physical.Root && view.HasOtherProvider(physical.Root, library, provider);

    private static void ValidateOwner(Binding? binding, Guid user)
    {
        if (binding is not null && binding.User != user)
        {
            throw new IOException("Observation alias ownership is inconsistent.");
        }
    }

    private static Guid ResolveRoots(BindingView view, Guid physical, Guid provider)
    {
        if (view.IsUsed(physical) && view.IsUsed(provider))
        {
            view.Quarantine(physical);
            view.Quarantine(provider);
            return Guid.Empty;
        }

        var root = view.IsUsed(physical) ? physical : provider;
        var unused = root == physical ? provider : physical;
        view.MergeUnused(unused, root);
        return root;
    }

    private static void BindCorrection(BindingView view, Guid user, Guid library, Guid provider, Binding physical, Binding? known)
    {
        if (!view.IsUsed(physical.Root))
        {
            view.RebindUnusedPhysical(user, library, provider);
            return;
        }

        if (known is not null && known.Root != physical.Root)
        {
            if (view.IsUsed(known.Root))
            {
                view.Quarantine(physical.Root);
                view.Quarantine(known.Root);
                return;
            }

            view.MergeUnused(known.Root, physical.Root);
        }

        LinkReference(view, user, library, provider, physical.Root);
        view.Quarantine(physical.Root);
    }

    private static void LinkReference(BindingView view, Guid user, Guid library, Guid provider, Guid root)
    {
        var quarantined = view.Bindings.GetValueOrDefault(root)?.Quarantined == true;
        if (provider != library && !view.Bindings.ContainsKey(provider))
        {
            view.Set(provider, new Binding(user, root, false, quarantined));
        }

        var used = library == root && view.IsUsed(root);
        view.Set(library, new Binding(user, root, true, quarantined, used));
    }

    private static TrainingExample NormalizeRow(TrainingExample row, Dictionary<Guid, Binding> bindings, Dictionary<Guid, Guid[]> aliases, HashSet<Guid> blocked)
    {
        if (!row.HasStableObservationId || row.Features is null || !bindings.TryGetValue(row.ObservationId, out var binding) || binding.User != row.UserId)
        {
            return row;
        }

        var copy = row.WithObservationBinding(binding.Root, aliases[binding.Root], binding.Quarantined);
        copy.Choice = NormalizeComparison(row.Choice, row, binding, bindings, blocked);
        copy.FittingOpportunity = NormalizeComparison(row.FittingOpportunity, row, binding, bindings, blocked);

        return copy;
    }

    private static RecommendationChoiceEvidence? NormalizeComparison(RecommendationChoiceEvidence? choice, TrainingExample row, Binding binding, Dictionary<Guid, Binding> bindings, HashSet<Guid> blocked)
    {
        if (choice is null || !choice.HasCompatibleDerivation(row.Features.FeatureDerivationVersion))
        {
            return null;
        }

        var alternatives = choice.Alternatives.Where(alternative => alternative is not null && bindings.TryGetValue(alternative.ObservationId, out var other)
            && other.User == row.UserId && !other.Quarantined && other.Root != binding.Root && !blocked.Contains(other.Root) && !blocked.Contains(alternative.ObservationId)
            && !HasBlockedSource(row.UserId, alternative.LibraryItemId, blocked))
            .Select(alternative => alternative with { ObservationId = bindings[alternative.ObservationId].Root, Features = alternative.Features.Copy() })
            .DistinctBy(alternative => alternative.ObservationId).ToImmutableArray();
        return binding.Quarantined || alternatives.IsEmpty ? null : choice with { ChosenObservationId = binding.Root, ChosenFeatures = choice.ChosenFeatures.Copy(), Alternatives = alternatives };
    }

    private void EnsureLoaded(bool required)
    {
        if (_path is null)
        {
            _bindings ??= [];
            return;
        }

        if (_pendingBindings is { } pendingBindings && _pendingEnvelope is { } pendingEnvelope)
        {
            PublishPending(_path, pendingBindings, pendingEnvelope);
        }

        if (!_files.File.Exists(_path))
        {
            if (required || _committed || _files.File.Exists(_path + ".required"))
            {
                throw new IOException("Required observation identity bindings are missing; fitting is deferred.");
            }

            _bindings ??= [];
            return;
        }

        var entries = ReadBindings(_path, out var requiresMigration);
        if (_committed && _bindings is not null && !SameBindings(entries, _bindings))
        {
            throw new IOException("Committed observation identity bindings changed; fitting is deferred without overwriting them.");
        }

        _bindings = entries;
        _committed = true;
        _requiresMigration = requiresMigration;
    }

    private Dictionary<Guid, Binding> ReadBindings(string path, out bool requiresMigration)
    {
        if (_files.FileInfo.New(path).Length > _maximumFileBytes)
        {
            throw new IOException("Observation identity bindings exceed the validated size limit.");
        }

        var envelope = JsonSerializer.Deserialize<Envelope>(_files.File.ReadAllText(path)) ?? throw new IOException("Observation identity bindings are unreadable.");
        var entries = envelope.Entries ?? throw new IOException("Observation identity entries are missing.");
        var payload = envelope.Version == 1 ? LegacyPayload(entries) : Payload(entries);
        if (envelope.Version is not (1 or 2) || entries.Count > _maximumAliases || envelope.Checksum != Digest(payload)
            || entries.Any(pair => pair.Key == Guid.Empty || pair.Value is null || pair.Value.User == Guid.Empty || pair.Value.Root == Guid.Empty
                || !entries.TryGetValue(pair.Value.Root, out var root) || root is null || root.Root != pair.Value.Root || root.User != pair.Value.User || root.Quarantined != pair.Value.Quarantined
                || (pair.Value.EvidenceUsed && pair.Key != pair.Value.Root) || (envelope.Version == 2 && root.Quarantined && !root.EvidenceUsed)))
        {
            throw new IOException("Observation identity binding integrity check failed.");
        }

        requiresMigration = envelope.Version == 1;
        if (requiresMigration)
        {
            // V1 never recorded usage. Treat every legacy root as used; never invent unused
            // evidence or release its quarantines merely because a model/replay is absent today.
            foreach (var root in entries.Where(pair => pair.Key == pair.Value.Root).Select(pair => pair.Key).ToArray())
            {
                entries[root] = entries[root] with { EvidenceUsed = true };
            }
        }

        return entries;
    }

    private bool TryCommit(Dictionary<Guid, Binding> bindings)
    {
        if (bindings.Count > _maximumAliases)
        {
            return false;
        }

        if (SameBindings(bindings, _bindings!) && !_requiresMigration)
        {
            return true;
        }

        if (_path is null)
        {
            _bindings = bindings;
            return true;
        }

        var payload = Payload(bindings);
        var envelope = JsonSerializer.Serialize(new Envelope(2, Digest(payload), bindings));
        if (Encoding.UTF8.GetByteCount(envelope) > _maximumFileBytes)
        {
            return false;
        }

        _pendingBindings = new Dictionary<Guid, Binding>(bindings);
        _pendingEnvelope = envelope;
        PublishPending(_path, _pendingBindings, envelope);
        return true;
    }

    private void PublishPending(string path, Dictionary<Guid, Binding> bindings, string envelope)
    {
        if (_files.File.Exists(path))
        {
            var persisted = ReadBindings(path, out var legacy);
            if (!legacy && SameBindings(persisted, bindings))
            {
                // The atomic writer may have published successfully before reporting failure.
                CompletePending(bindings);
                return;
            }

            if (!_committed || _bindings is null || !SameBindings(persisted, _bindings))
            {
                throw new IOException("Observation identity bindings changed during publication; pending evidence is retained without overwriting them.");
            }
        }
        else if (_committed)
        {
            throw new IOException("Committed observation identity bindings are missing; pending updates cannot recreate them.");
        }

        Publish(path, envelope);
        CompletePending(bindings);
    }

    private void CompletePending(Dictionary<Guid, Binding> bindings)
    {
        _bindings = bindings;
        _pendingBindings = null;
        _pendingEnvelope = null;
        _committed = true;
        _requiresMigration = false;
    }

    private void Publish(string path, string envelope)
    {
        using var mutation = Plugin.Instance?.EnterDataMutation(path);
        _files.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!_files.File.Exists(path + ".required"))
        {
            _write(path + ".required", Marker);
        }

        _write(path, envelope);
    }

    private static string Payload(Dictionary<Guid, Binding> bindings) => JsonSerializer.Serialize(bindings.OrderBy(pair => pair.Key));

    private static string LegacyPayload(Dictionary<Guid, Binding> bindings)
        => JsonSerializer.Serialize(bindings.OrderBy(pair => pair.Key).Select(pair => new KeyValuePair<Guid, LegacyBinding>(
            pair.Key,
            pair.Value is null ? null! : new LegacyBinding(pair.Value.User, pair.Value.Root, pair.Value.IsLibrary, pair.Value.Quarantined))));

    private static string Digest(string payload) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    private static bool SameBindings(Dictionary<Guid, Binding> first, Dictionary<Guid, Binding> second)
        => first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var other) && pair.Value == other);

    internal readonly record struct Reference(Guid User, Guid Item, int Tmdb, bool IsSeries);

    internal sealed record CapacityStatus(bool Limited, int Aliases, int DeferredExamples, int CompactedAliases)
    {
        /// <summary>Gets withheld aliases and roots; their replay originals stay dormant, never fabricated or erased.</summary>
        internal IReadOnlySet<Guid> WithheldIdentities { get; init; } = ImmutableHashSet<Guid>.Empty;
    }

    private sealed class BindingView
    {
        private readonly Dictionary<Guid, RootAliases> _roots = [];

        internal BindingView(Dictionary<Guid, Binding> bindings)
        {
            Bindings = new Dictionary<Guid, Binding>(bindings);
            foreach (var pair in Bindings)
            {
                AddMembership(pair.Key, pair.Value);
            }
        }

        internal Dictionary<Guid, Binding> Bindings { get; }
        internal HashSet<Guid> Blocked { get; } = [];
        internal int CompactedAliases { get; private set; }

        internal bool IsUsed(Guid root) => Bindings.GetValueOrDefault(root)?.EvidenceUsed == true;

        internal void Set(Guid alias, Binding binding)
        {
            if (Bindings.TryGetValue(alias, out var old))
            {
                if (old.Root == binding.Root && old.IsLibrary == binding.IsLibrary)
                {
                    Bindings[alias] = binding;
                    return;
                }

                RemoveMembership(alias, old);
            }

            Bindings[alias] = binding;
            AddMembership(alias, binding);
        }

        private void AddMembership(Guid alias, Binding binding)
        {
            if (!_roots.TryGetValue(binding.Root, out var root))
            {
                root = new RootAliases();
                _roots.Add(binding.Root, root);
            }

            root.Members.Add(alias);
            if (!binding.IsLibrary)
            {
                root.NonLibrary.Add(alias);
            }
        }

        private void RemoveMembership(Guid alias, Binding binding)
        {
            var root = _roots[binding.Root];
            root.Members.Remove(alias);
            root.NonLibrary.Remove(alias);
            if (root.Members.Count == 0)
            {
                _roots.Remove(binding.Root);
            }
        }

        internal bool HasOtherProvider(Guid root, Guid library, Guid provider)
        {
            var keys = _roots[root].NonLibrary;
            var ignored = keys.Contains(library) ? 1 : 0;
            ignored += keys.Contains(provider) ? 1 : 0;
            return keys.Count > ignored;
        }

        internal void CompactUnused(HashSet<Guid> needed)
        {
            var unused = _roots.Where(pair => !IsUsed(pair.Key) && !pair.Value.Members.Any(needed.Contains)).Select(pair => pair.Key).ToArray();
            foreach (var root in unused)
            {
                foreach (var key in _roots[root].Members.ToArray())
                {
                    RemoveMembership(key, Bindings[key]);
                    Bindings.Remove(key);
                    CompactedAliases++;
                }
            }
        }

        internal void Pin(Guid observation, Guid user, Guid? physical = null)
        {
            if (!Bindings.TryGetValue(observation, out var binding) || binding.User != user || Blocked.Contains(observation) || Blocked.Contains(binding.Root)
                || HasBlockedSource(user, physical, Blocked))
            {
                return;
            }

            var root = Bindings[binding.Root];
            if (!root.EvidenceUsed)
            {
                Set(binding.Root, root with { EvidenceUsed = true });
            }
        }

        internal void Quarantine(Guid root)
        {
            foreach (var key in _roots[root].Members.ToArray())
            {
                Set(key, Bindings[key] with { Quarantined = true });
            }
        }

        internal void MergeUnused(Guid unused, Guid root)
        {
            if (IsUsed(unused))
            {
                throw new InvalidOperationException("Used observation roots cannot be merged.");
            }

            var quarantined = Bindings[root].Quarantined;
            foreach (var key in _roots[unused].Members.ToArray())
            {
                Set(key, Bindings[key] with { Root = root, Quarantined = quarantined, EvidenceUsed = false });
            }
        }

        internal void RebindUnusedPhysical(Guid user, Guid library, Guid provider)
        {
            var oldRoot = Bindings[library].Root;
            if (oldRoot == library)
            {
                var remaining = _roots[oldRoot].Members.Where(key => key != library).Order().ToArray();
                if (remaining.Length > 0)
                {
                    foreach (var key in remaining)
                    {
                        Set(key, Bindings[key] with { Root = remaining[0] });
                    }
                }
            }

            if (!Bindings.ContainsKey(provider))
            {
                Set(provider, new Binding(user, provider, false, false));
            }

            var root = Bindings[provider].Root;
            Set(library, new Binding(user, root, true, Bindings[root].Quarantined));
        }

        internal Dictionary<Guid, Guid[]> Aliases()
            => _roots.ToDictionary(pair => pair.Key, pair => pair.Value.Members.Order().ToArray());

        internal void BlockReference(Guid library, Guid provider)
        {
            Block(library);
            if (Bindings.ContainsKey(library) || !Bindings.ContainsKey(provider))
            {
                Block(provider);
            }
        }

        private void Block(Guid alias)
        {
            Blocked.Add(alias);
            if (Bindings.TryGetValue(alias, out var binding))
            {
                Blocked.Add(binding.Root);
            }
        }

        internal void BlockUncommittedChanges(Dictionary<Guid, Binding> baseline)
        {
            foreach (var alias in Bindings.Where(pair => !baseline.TryGetValue(pair.Key, out var old) || old != pair.Value).Select(pair => pair.Key))
            {
                Block(alias);
                if (baseline.TryGetValue(alias, out var old))
                {
                    Blocked.Add(old.Root);
                }
            }
        }

        internal bool HasPublishedSource(TrainingExample row)
            => IsStable(row) && row.Features is not null && Bindings.TryGetValue(row.ObservationId, out var binding)
                && binding.User == row.UserId && !binding.Quarantined && !Blocked.Contains(row.ObservationId) && !Blocked.Contains(binding.Root)
                && row.ObservationAliases?.Any(Blocked.Contains) != true && !ComparisonSnapshots(row).Any(choice => HasBlockedSource(row.UserId, choice.ChosenItemId, Blocked));

        internal bool CanUse(TrainingExample row) => HasPublishedSource(row) && IsUsed(Bindings[row.ObservationId].Root);
    }

    private sealed class RootAliases
    {
        internal HashSet<Guid> Members { get; } = [];
        internal HashSet<Guid> NonLibrary { get; } = [];
    }

    private sealed record Binding(
        Guid User,
        Guid Root,
        bool IsLibrary,
        bool Quarantined,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool EvidenceUsed = false);

    private sealed record LegacyBinding(Guid User, Guid Root, bool IsLibrary, bool Quarantined);

    private sealed record Envelope(int Version, string Checksum, Dictionary<Guid, Binding>? Entries);
}
