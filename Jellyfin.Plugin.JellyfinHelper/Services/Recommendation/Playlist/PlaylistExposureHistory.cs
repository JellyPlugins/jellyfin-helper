using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;

/// <summary>Bounded publication history for selection only; a playlist is neither a watch nor a dislike.</summary>
internal sealed class PlaylistExposureHistory
{
    internal const int RepeatWindowDays = 14;
    private const int MaximumOwners = 4096;
    private const int MaximumEntries = 4096;
    private const int MaximumBytes = 2 * 1024 * 1024;
    private const int RetentionDays = 90;
    private readonly Lock _gate = new();
    private readonly string? _directory;
    private readonly IFileSystem _files;
    private readonly Action<string, string> _write;
    private readonly Action<string> _delete;
    private readonly int _maximumEntries;
    private readonly int _maximumBytes;
    private readonly Dictionary<Guid, OwnerState> _owners = [];

    internal PlaylistExposureHistory(string? directory = null, IFileSystem? files = null, Action<string, string>? write = null, int maximumEntries = MaximumEntries, int maximumBytes = MaximumBytes, Action<string>? delete = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        if (directory is not null && !Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("The playlist exposure directory must be fully qualified.", nameof(directory));
        }

        _directory = directory;
        _files = files ?? new FileSystem();
        _write = write ?? ((path, text) => AtomicFile.WriteAllText(path, text));
        _delete = delete ?? _files.File.Delete;
        _maximumEntries = Math.Min(maximumEntries, MaximumEntries);
        _maximumBytes = Math.Min(maximumBytes, MaximumBytes);
    }

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Gets verified current managed playlists for first-load recovery, never manual playlists or undated guesses.</summary>
    internal Func<Guid, IReadOnlyList<Publication>>? RecoverPublished { get; init; }

    internal IReadOnlyDictionary<Guid, double> CapturePenalties(Guid owner, IReadOnlyList<Title> current)
    {
        lock (_gate)
        {
            var state = Load(owner);
            var now = Clock.GetUtcNow().UtcDateTime;
            var titles = current.Where(IsValid).DistinctBy(title => title.LibraryId).ToDictionary(title => title.LibraryId);
            var lastByAlias = new Dictionary<Guid, DateTime>();
            foreach (var entry in state.Entries.Values.Where(entry => now - entry.PublishedAtUtc <= TimeSpan.FromDays(RetentionDays)))
            {
                // Current metadata corrects a physical copy's provider identity. A label
                // correction cannot make the same published file an unseen candidate.
                var identity = titles.GetValueOrDefault(entry.Item.LibraryId, entry.Item);
                foreach (var alias in Aliases(owner, identity))
                {
                    var previous = lastByAlias.GetValueOrDefault(alias);
                    if (entry.PublishedAtUtc > previous)
                    {
                        lastByAlias[alias] = entry.PublishedAtUtc;
                    }
                }
            }

            return titles.Values.ToDictionary(title => title.LibraryId, title => Penalty(Aliases(owner, title).Select(alias => lastByAlias.GetValueOrDefault(alias)).Max(), now));
        }
    }

    /// <summary>Closes pending persistence before any new host-side playlist creation.</summary>
    /// <param name="owner">The current verified owner.</param>
    internal void EnsureReady(Guid owner)
    {
        lock (_gate)
        {
            Load(owner);
        }
    }

    internal void RecordPublished(Guid owner, Guid playlist, IReadOnlyList<Title> actualTitles, DateTime? publishedAtUtc = null)
        => Record(owner, playlist, actualTitles, publishedAtUtc, committedReceipt: false);

    /// <summary>Replays an owner-verified durable publication receipt, preserving its time even after clock correction.</summary>
    /// <param name="owner">The verified publication owner.</param>
    /// <param name="receipt">The durable verified publication.</param>
    internal void ReplayPublished(Guid owner, Publication receipt)
        => Record(owner, receipt.Playlist, receipt.Titles, receipt.PublishedAtUtc, committedReceipt: true, receipt.Selection);

    /// <summary>Gets the latest actual playlist prediction inputs, never the generic API candidate pool.</summary>
    /// <param name="owner">The current verified owner.</param>
    /// <returns>A detached published selection or null when no prediction snapshot exists.</returns>
    internal RecommendationResult? LastPublishedSelection(Guid owner)
    {
        lock (_gate)
        {
            var selection = Load(owner).LastSelection;
            return selection is null ? null : CloneSelection(selection);
        }
    }

    private void Record(Guid owner, Guid playlist, IReadOnlyList<Title> actualTitles, DateTime? publishedAtUtc, bool committedReceipt, RecommendationResult? selection = null)
    {
        if (playlist == Guid.Empty)
        {
            throw new ArgumentException("A verified published playlist identity is required.", nameof(playlist));
        }

        lock (_gate)
        {
            var state = Load(owner);
            var now = Clock.GetUtcNow().UtcDateTime;
            var published = publishedAtUtc ?? now;
            if (published <= DateTime.UnixEpoch || (!committedReceipt && published > now) || actualTitles.Any(title => !IsValid(title)))
            {
                throw new ArgumentException("Only dated, verified physical titles can establish playlist exposure.", nameof(actualTitles));
            }

            var next = state.Entries.Where(pair => now - pair.Value.PublishedAtUtc <= TimeSpan.FromDays(RetentionDays)).ToDictionary();
            foreach (var title in actualTitles.DistinctBy(title => title.LibraryId))
            {
                if (!next.TryGetValue(title.LibraryId, out var previous) || (previous.Playlist != playlist && published > previous.PublishedAtUtc))
                {
                    next[title.LibraryId] = new Exposure(title, published, playlist);
                }
            }

            if (selection is not null && (selection.UserId != owner || selection.Recommendations.Count > 100))
            {
                throw new ArgumentException("Publication prediction inputs must belong to their verified owner.", nameof(selection));
            }

            Publish(owner, state, Bounded(next), selection ?? state.LastSelection);
        }
    }

    internal int PruneInactive(IReadOnlySet<Guid> enabled, Func<Guid, bool> isCurrentlyInactive)
    {
        lock (_gate)
        {
            var owners = _owners.Keys.ToHashSet();
            if (_directory is not null && _files.Directory.Exists(_directory))
            {
                var paths = _files.Directory.EnumerateFiles(_directory, "*.json*").Take((MaximumOwners * 4) + 1).ToArray();
                if (paths.Length > MaximumOwners * 4)
                {
                    throw new IOException("The bounded playlist exposure inventory is full.");
                }

                owners.UnionWith(paths.Select(path => Path.GetFileName(path).Split('.')[0]).Where(name => Guid.TryParseExact(name, "N", out _)).Select(Guid.Parse));
            }

            var removed = 0;
            foreach (var owner in owners.Where(owner => !enabled.Contains(owner)))
            {
                // A stale disabled-user roster cannot erase a re-enabled owner's history.
                if (!isCurrentlyInactive(owner))
                {
                    continue;
                }

                if (_directory is not null)
                {
                    _write(OwnerPath(owner) + ".pruning", owner.ToString("N"));
                    if (!isCurrentlyInactive(owner))
                    {
                        _delete(OwnerPath(owner) + ".pruning");
                        continue;
                    }

                    FinishPrune(owner);
                }

                _owners.Remove(owner);
                removed++;
            }

            return removed;
        }
    }

    private OwnerState Load(Guid owner)
    {
        if (owner == Guid.Empty)
        {
            throw new ArgumentException("A playlist exposure owner is required.", nameof(owner));
        }

        RecoverInterruptedPrune(owner);

        if (!_owners.TryGetValue(owner, out var state))
        {
            if (_owners.Count >= MaximumOwners)
            {
                throw new IOException("The bounded playlist exposure owner cache is full.");
            }

            state = CreateOwnerState(owner);
            _owners.Add(owner, state);
        }

        if (_directory is not null && state.Checksum is not null)
        {
            var stored = Read(owner);
            if (stored.Checksum != state.Checksum && stored.Checksum != state.Pending?.Checksum)
            {
                throw new IOException("Committed playlist exposure history changed; it will not be overwritten.");
            }
        }

        if (state.Pending is { } pending)
        {
            Write(owner, state, pending);
        }

        return state;
    }

    private void RecoverInterruptedPrune(Guid owner)
    {
        if (_directory is null || !_files.File.Exists(OwnerPath(owner) + ".pruning"))
        {
            return;
        }

        ValidatePrune(owner);
        if (_files.File.Exists(OwnerPath(owner)))
        {
            // No destructive step completed: a re-enabled owner's valid history wins.
            Read(owner);
            _delete(OwnerPath(owner) + ".pruning");
            return;
        }

        FinishPrune(owner);
        _owners.Remove(owner);
    }

    private void ValidatePrune(Guid owner)
    {
        var path = OwnerPath(owner) + ".pruning";
        if (!_files.File.Exists(path) || _files.FileInfo.New(path).Length > 128 || _files.File.ReadAllText(path) != owner.ToString("N"))
        {
            throw new IOException("Playlist exposure prune provenance is invalid; history will not be deleted.");
        }
    }

    private void FinishPrune(Guid owner)
    {
        ValidatePrune(owner);
        _delete(OwnerPath(owner));
        _delete(OwnerPath(owner) + ".pending");
        _delete(OwnerPath(owner) + ".required");
        _delete(OwnerPath(owner) + ".pruning");
    }

    private OwnerState CreateOwnerState(Guid owner)
    {
        var state = new OwnerState();
        if (_directory is not null && (_files.File.Exists(OwnerPath(owner)) || _files.File.Exists(OwnerPath(owner) + ".pending")))
        {
            LoadPersisted(owner, state);
        }
        else
        {
            if (_directory is not null && _files.File.Exists(OwnerPath(owner) + ".required"))
            {
                throw new IOException("Required playlist exposure history is missing; existing publication cannot be treated as unseen.");
            }

            Recover(owner, state);
        }

        return state;
    }

    private void Recover(Guid owner, OwnerState state)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        foreach (var publication in (RecoverPublished?.Invoke(owner) ?? []).Where(publication => publication.Playlist != Guid.Empty
            && publication.PublishedAtUtc > DateTime.UnixEpoch && publication.PublishedAtUtc <= now).Take(MaximumEntries))
        {
            foreach (var title in publication.Titles.Where(IsValid).Take(MaximumEntries))
            {
                if (publication.PublishedAtUtc > (state.Entries.GetValueOrDefault(title.LibraryId)?.PublishedAtUtc ?? DateTime.UnixEpoch))
                {
                    state.Entries[title.LibraryId] = new Exposure(title, publication.PublishedAtUtc, publication.Playlist);
                }
            }

            state.Entries = Bounded(state.Entries);
        }
    }

    private void LoadPersisted(Guid owner, OwnerState state)
    {
        var path = OwnerPath(owner);
        var stored = _files.File.Exists(path) ? Read(owner) : null;
        var pending = _files.File.Exists(path + ".pending") ? Read(owner, path + ".pending") : null;
        if (stored is not null && pending is not null && stored.Checksum != pending.PreviousChecksum && stored.Checksum != pending.Checksum)
        {
            throw new IOException("Pending playlist exposure does not match its committed history; neither will be overwritten.");
        }

        state.Entries = stored?.Entries ?? [];
        state.Checksum = stored?.Checksum;
        state.LastSelection = stored?.Selection;
        state.Pending = pending;
    }

    private Dictionary<Guid, Exposure> Bounded(Dictionary<Guid, Exposure> entries)
        => entries.OrderByDescending(pair => pair.Value.PublishedAtUtc).ThenBy(pair => pair.Key).Take(_maximumEntries).ToDictionary();

    private Envelope Read(Guid owner, string? source = null)
    {
        var path = source ?? OwnerPath(owner);
        if (!_files.File.Exists(path) || _files.FileInfo.New(path).Length > _maximumBytes)
        {
            throw new IOException("Required playlist exposure history is missing or exceeds its bounded size.");
        }

        var stored = JsonSerializer.Deserialize<Envelope>(_files.File.ReadAllText(path));
        if (stored is null || stored.Version is not (1 or 2) || stored.Owner != owner || stored.Entries is null || stored.Entries.Count > _maximumEntries
            || (stored.Version == 1 && stored.Selection is not null)
            || stored.Checksum != (stored.Version == 1 ? Digest(stored.Entries) : DigestPublication(stored.Entries, stored.Selection))
            || stored.Entries.Any(pair => pair.Value is null || pair.Key != pair.Value.Item.LibraryId || !IsValid(pair.Value.Item) || pair.Value.Playlist == Guid.Empty
                || pair.Value.PublishedAtUtc <= DateTime.UnixEpoch)
            || (stored.Selection is { } selection && (selection.UserId != owner || selection.Recommendations.Count > 100 || selection.GeneratedAt <= DateTime.UnixEpoch)))
        {
            throw new IOException("Playlist exposure history integrity validation failed.");
        }

        return stored;
    }

    private void Publish(Guid owner, OwnerState state, Dictionary<Guid, Exposure> entries, RecommendationResult? selection)
    {
        if (entries.Count == state.Entries.Count && entries.All(pair => state.Entries.GetValueOrDefault(pair.Key) == pair.Value) && state.Checksum is not null && ReferenceEquals(selection, state.LastSelection))
        {
            return;
        }

        var captured = selection is null ? null : CloneSelection(selection);
        var envelope = new Envelope(2, owner, DigestPublication(entries, captured), entries, state.Checksum, captured);
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope)) > _maximumBytes)
        {
            throw new IOException("Playlist exposure history exceeds the bounded publication budget.");
        }

        state.Pending = envelope;
        Write(owner, state, envelope);
    }

    private void Write(Guid owner, OwnerState state, Envelope envelope)
    {
        if (_directory is not null)
        {
            _files.Directory.CreateDirectory(_directory);
            var path = OwnerPath(owner);
            var stored = _files.File.Exists(path) ? Read(owner) : null;
            if (stored is not null && stored.Checksum != state.Checksum && stored.Checksum != envelope.Checksum)
            {
                throw new IOException("Playlist exposure history changed during publication; it will not be overwritten.");
            }

            if (stored?.Checksum != envelope.Checksum)
            {
                _write(path + ".pending", JsonSerializer.Serialize(envelope));
                if (!_files.File.Exists(path + ".required"))
                {
                    _write(path + ".required", owner.ToString("N"));
                }

                _write(path, JsonSerializer.Serialize(envelope));
            }

            _delete(path + ".pending");
        }

        state.Entries = envelope.Entries;
        state.Checksum = envelope.Checksum;
        state.LastSelection = envelope.Selection;
        state.Pending = null;
    }

    private string OwnerPath(Guid owner) => Path.Join(_directory!, owner.ToString("N") + ".json");

    private static bool IsValid(Title title) => title.LibraryId != Guid.Empty && title.TmdbId >= 0;

    private static IEnumerable<Guid> Aliases(Guid owner, Title title)
    {
        yield return TrainingExample.CreateLibraryObservationId(owner, title.LibraryId);
        if (title.TmdbId > 0)
        {
            yield return TrainingExample.CreateProviderObservationId(owner, title.TmdbId, title.IsSeries ? "tv" : "movie");
        }
    }

    private static double Penalty(DateTime published, DateTime now)
    {
        if (published <= DateTime.UnixEpoch)
        {
            return 0;
        }

        var age = Math.Max(0, (now - published).TotalDays);
        return age < RepeatWindowDays ? .30 - (.25 * age / RepeatWindowDays) : .05 * Math.Pow(.5, (age - RepeatWindowDays) / RepeatWindowDays);
    }

    private static string Digest(Dictionary<Guid, Exposure> entries)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries.OrderBy(pair => pair.Key)))));

    private static string DigestPublication(Dictionary<Guid, Exposure> entries, RecommendationResult? selection)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries.OrderBy(pair => pair.Key)) + JsonSerializer.Serialize(selection, JsonDefaults.Options))));

    private static RecommendationResult CloneSelection(RecommendationResult selection)
        => JsonSerializer.Deserialize<RecommendationResult>(JsonSerializer.Serialize(selection, JsonDefaults.Options), JsonDefaults.Options)!;

    internal readonly record struct Title(Guid LibraryId, int TmdbId, bool IsSeries);

    internal sealed record Publication(Guid Playlist, DateTime PublishedAtUtc, IReadOnlyList<Title> Titles, IReadOnlyList<Guid>? PublishedItems = null, RecommendationResult? Selection = null);

    private sealed record Exposure(Title Item, DateTime PublishedAtUtc, Guid Playlist);

    private sealed record Envelope(int Version, Guid Owner, string Checksum, Dictionary<Guid, Exposure> Entries, string? PreviousChecksum, RecommendationResult? Selection = null);

    private sealed class OwnerState
    {
        internal Dictionary<Guid, Exposure> Entries { get; set; } = [];
        internal string? Checksum { get; set; }
        internal Envelope? Pending { get; set; }
        internal RecommendationResult? LastSelection { get; set; }
    }
}
