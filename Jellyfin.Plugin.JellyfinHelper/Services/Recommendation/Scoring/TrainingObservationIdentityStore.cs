using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

    internal TrainingObservationIdentityStore(string? path = null, IFileSystem? files = null, Action<string, string>? write = null, int maximumAliases = MaximumAliases, int maximumFileBytes = MaximumFileBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumAliases);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFileBytes);
        _path = path is not null && Path.IsPathFullyQualified(path) ? path : null;
        _files = files ?? new FileSystem();
        _write = write ?? ((target, text) => AtomicFile.WriteAllText(target, text));
        _maximumAliases = Math.Min(maximumAliases, MaximumAliases);
        _maximumFileBytes = Math.Min(maximumFileBytes, MaximumFileBytes);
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
            var next = new Dictionary<Guid, Binding>(_bindings!);
            foreach (var reference in references.OrderBy(value => value.User).ThenBy(value => value.Item))
            {
                Bind(next, reference);
            }

            foreach (var row in examples.Where(row => row.HasStableObservationId && row.UserId != Guid.Empty && row.ObservationId != Guid.Empty))
            {
                if (next.TryGetValue(row.ObservationId, out var existing) && existing.User != row.UserId)
                {
                    throw new IOException("Observation alias ownership is inconsistent.");
                }

                next.TryAdd(row.ObservationId, new Binding(row.UserId, row.ObservationId, false, false));
            }

            if (next.Count > _maximumAliases)
            {
                throw new IOException("The observation identity store is full; existing model/evidence bindings are retained.");
            }

            if (!SameBindings(next, _bindings!))
            {
                Save(next);
                _bindings = next;
            }

            var aliases = next.GroupBy(pair => pair.Value.Root).ToDictionary(group => group.Key, group => group.Select(pair => pair.Key).Order().ToArray());
            return examples.Select(row => NormalizeRow(row, next, aliases)).ToList();
        }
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

    private static void Bind(Dictionary<Guid, Binding> bindings, Reference reference)
    {
        if (reference.User == Guid.Empty || reference.Item == Guid.Empty)
        {
            return;
        }

        var library = TrainingExample.CreateLibraryObservationId(reference.User, reference.Item);
        var provider = TrainingExample.CreateTitleObservationId(reference.User, reference.Item, reference.Tmdb, reference.IsSeries);
        bindings.TryGetValue(library, out var physical);
        bindings.TryGetValue(provider, out var known);
        var root = physical?.Root ?? known?.Root ?? provider;
        if ((physical is not null && physical.User != reference.User) || (known is not null && known.User != reference.User))
        {
            throw new IOException("Observation alias ownership is inconsistent.");
        }

        if (physical is not null && known is not null && physical.Root != known.Root)
        {
            // Independently used roots cannot be merged into fabricated independence.
            Quarantine(bindings, physical.Root);
            Quarantine(bindings, known.Root);
            return;
        }

        var conflictingProvider = provider != library && physical is not null && known is null
            && bindings.Any(pair => pair.Value.Root == root && !pair.Value.IsLibrary && pair.Key != provider && pair.Key != library);
        if (provider != library)
        {
            bindings.TryAdd(provider, new Binding(reference.User, root, false, physical?.Quarantined == true || known?.Quarantined == true));
        }

        bindings[library] = new Binding(reference.User, root, true, physical?.Quarantined == true || known?.Quarantined == true);
        if (conflictingProvider)
        {
            Quarantine(bindings, root);
        }
    }

    private static void Quarantine(Dictionary<Guid, Binding> bindings, Guid root)
    {
        foreach (var key in bindings.Where(pair => pair.Value.Root == root).Select(pair => pair.Key).ToArray())
        {
            bindings[key] = bindings[key] with { Quarantined = true };
        }
    }

    private static TrainingExample NormalizeRow(TrainingExample row, Dictionary<Guid, Binding> bindings, Dictionary<Guid, Guid[]> aliases)
    {
        if (!row.HasStableObservationId || row.Features is null || !bindings.TryGetValue(row.ObservationId, out var binding) || binding.User != row.UserId)
        {
            return row;
        }

        var copy = row.WithObservationBinding(binding.Root, aliases[binding.Root], binding.Quarantined);
        if (row.Choice is { } choice && choice.HasCompatibleDerivation(row.Features.FeatureDerivationVersion))
        {
            var alternatives = choice.Alternatives.Where(alternative => alternative is not null && bindings.TryGetValue(alternative.ObservationId, out var other)
                && other.User == row.UserId && !other.Quarantined && other.Root != binding.Root)
                .Select(alternative => alternative with { ObservationId = bindings[alternative.ObservationId].Root, Features = alternative.Features.Copy() })
                .DistinctBy(alternative => alternative.ObservationId).ToImmutableArray();
            copy.Choice = binding.Quarantined || alternatives.IsEmpty ? null : choice with { ChosenObservationId = binding.Root, ChosenFeatures = choice.ChosenFeatures.Copy(), Alternatives = alternatives };
        }

        return copy;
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

        var entries = ReadBindings(_path);
        if (_committed && _bindings is not null && !SameBindings(entries, _bindings))
        {
            throw new IOException("Committed observation identity bindings changed; fitting is deferred without overwriting them.");
        }

        _bindings = entries;
        _committed = true;
    }

    private Dictionary<Guid, Binding> ReadBindings(string path)
    {
        if (_files.FileInfo.New(path).Length > _maximumFileBytes)
        {
            throw new IOException("Observation identity bindings exceed the validated size limit.");
        }

        var envelope = JsonSerializer.Deserialize<Envelope>(_files.File.ReadAllText(path)) ?? throw new IOException("Observation identity bindings are unreadable.");
        var entries = envelope.Entries ?? throw new IOException("Observation identity entries are missing.");
        var payload = Payload(entries);
        if (envelope.Version != 1 || entries.Count > _maximumAliases || envelope.Checksum != Digest(payload)
            || entries.Any(pair => pair.Key == Guid.Empty || pair.Value is null || pair.Value.User == Guid.Empty || pair.Value.Root == Guid.Empty
                || !entries.TryGetValue(pair.Value.Root, out var root) || root is null || root.Root != pair.Value.Root || root.User != pair.Value.User || root.Quarantined != pair.Value.Quarantined))
        {
            throw new IOException("Observation identity binding integrity check failed.");
        }

        return entries;
    }

    private void Save(Dictionary<Guid, Binding> bindings)
    {
        if (_path is null)
        {
            return;
        }

        var payload = Payload(bindings);
        var envelope = JsonSerializer.Serialize(new Envelope(1, Digest(payload), bindings));
        if (Encoding.UTF8.GetByteCount(envelope) > _maximumFileBytes)
        {
            throw new IOException("Observation identity bindings exceed the bounded persistence budget.");
        }

        _pendingBindings = new Dictionary<Guid, Binding>(bindings);
        _pendingEnvelope = envelope;
        PublishPending(_path, _pendingBindings, envelope);
    }

    private void PublishPending(string path, Dictionary<Guid, Binding> bindings, string envelope)
    {
        if (_files.File.Exists(path))
        {
            var persisted = ReadBindings(path);
            if (SameBindings(persisted, bindings))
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
    }

    private void Publish(string path, string envelope)
    {
        _files.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!_files.File.Exists(path + ".required"))
        {
            _write(path + ".required", Marker);
        }

        _write(path, envelope);
    }

    private static string Payload(Dictionary<Guid, Binding> bindings) => JsonSerializer.Serialize(bindings.OrderBy(pair => pair.Key));

    private static string Digest(string payload) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    private static bool SameBindings(Dictionary<Guid, Binding> first, Dictionary<Guid, Binding> second)
        => first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var other) && pair.Value == other);

    internal readonly record struct Reference(Guid User, Guid Item, int Tmdb, bool IsSeries);

    private sealed record Binding(Guid User, Guid Root, bool IsLibrary, bool Quarantined);

    private sealed record Envelope(int Version, string Checksum, Dictionary<Guid, Binding>? Entries);
}
