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
    private const string PruningSuffix = ".pruning";
    private const string RetiredSuffix = ".retired";
    private const string PendingSuffix = ".pending";
    private const string RequiredSuffix = ".required";
    private readonly Lock _gate = new();
    private readonly string? _directory;
    private readonly IFileSystem _files;
    private readonly Action<string, string> _write;
    private readonly Action<string> _delete;
    private readonly Action<string, string> _move;
    private readonly int _maximumEntries;
    private readonly int _maximumBytes;
    private readonly Dictionary<Guid, OwnerState> _owners = [];

    internal PlaylistExposureHistory(string? directory = null, IFileSystem? files = null, Action<string, string>? write = null, int maximumEntries = MaximumEntries, int maximumBytes = MaximumBytes, Action<string>? delete = null, Action<string, string>? move = null)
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
        _move = move ?? _files.File.Move;
        _maximumEntries = Math.Min(maximumEntries, MaximumEntries);
        _maximumBytes = Math.Min(maximumBytes, MaximumBytes);
    }

    private enum PruneSource
    {
        Committed,
        Pending,
        Required
    }

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Gets verified current managed playlists for first-load recovery, never manual playlists or undated guesses.</summary>
    internal Func<Guid, IReadOnlyList<Publication>>? RecoverPublished { get; init; }

    internal Action? BeforePredictionEncoding { get; init; }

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
        => Record(owner, receipt.Playlist, receipt.Titles, receipt.PublishedAtUtc, committedReceipt: true, receipt.Prediction);

    /// <summary>Gets the latest actual playlist prediction inputs, never the generic API candidate pool.</summary>
    /// <param name="owner">The current verified owner.</param>
    /// <returns>A detached published selection or null when no prediction snapshot exists.</returns>
    internal RecommendationResult? LastPublishedSelection(Guid owner)
    {
        PlaylistPredictionCodec.PreparedPrediction? selection;
        lock (_gate)
        {
            selection = Load(owner).LastSelection;
        }

        return selection?.CloneSelection();
    }

    /// <summary>Shares prediction-snapshot readability between admission, persistence and readback; committed dates may outlive a clock correction.</summary>
    /// <param name="owner">The verified publication owner.</param>
    /// <param name="selection">The optional prediction snapshot; legacy receipts have none.</param>
    /// <returns>Whether the snapshot can be read back without inventing a prediction date.</returns>
    internal static bool IsReadableSelection(Guid owner, RecommendationResult? selection)
        => selection is null || (selection.UserId == owner && selection.GeneratedAt > DateTime.UnixEpoch
            && selection.Recommendations is { Count: <= 100 } && selection.Recommendations.All(item => item is not null)
            && (selection.TrainingContrasts is null || selection.TrainingContrasts.All(item => item is not null)));

    private void Record(Guid owner, Guid playlist, IReadOnlyList<Title> actualTitles, DateTime? publishedAtUtc, bool committedReceipt, PlaylistPredictionCodec.PreparedPrediction? selection = null)
    {
        if (playlist == Guid.Empty)
        {
            throw new ArgumentException("A verified published playlist identity is required.", nameof(playlist));
        }

        if (selection?.IsReadable(owner) == false)
        {
            throw new ArgumentException("Publication predictions must be dated and readable for their verified owner.", nameof(selection));
        }

        // Encoding belongs to the detached receipt, never the global history gate.
        // Loaded/pending history only reads or writes its already prepared bytes.
        if (selection is not null)
        {
            BeforePredictionEncoding?.Invoke();
        }

        var prepared = selection?.ForStorage();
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

            Publish(owner, state, Bounded(next), prepared ?? state.LastSelection);
        }
    }

    internal int PruneInactive(IReadOnlySet<Guid> enabled, Func<Guid, bool> isCurrentlyInactive)
    {
        lock (_gate)
        {
            var owners = _owners.Keys.ToHashSet();
            if (_directory is not null && _files.Directory.Exists(_directory))
            {
                var paths = _files.Directory.EnumerateFiles(_directory, "*.json*").Take((MaximumOwners * 5) + 1).ToArray();
                if (paths.Length > MaximumOwners * 5)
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

                if (!TryPruneOwner(owner, isCurrentlyInactive))
                {
                    continue;
                }

                _owners.Remove(owner);
                removed++;
            }

            return removed;
        }
    }

    private bool TryPruneOwner(Guid owner, Func<Guid, bool> isCurrentlyInactive)
    {
        if (_directory is null)
        {
            return isCurrentlyInactive(owner);
        }

        RecoverInterruptedPrune(owner);
        var source = PruneSourcePath(owner);
        if (source is null)
        {
            return isCurrentlyInactive(owner);
        }

        var intent = new PruneIntent(owner, Confirmed: false, Source: source.Value);
        _write(OwnerPath(owner) + PruningSuffix, JsonSerializer.Serialize(intent));
        if (!isCurrentlyInactive(owner))
        {
            _delete(OwnerPath(owner) + PruningSuffix);
            return false;
        }

        intent = intent with { Confirmed = true };
        _write(OwnerPath(owner) + PruningSuffix, JsonSerializer.Serialize(intent));
        // Complete every preparatory filesystem read before the last live check.
        // Only the following atomic retirement starts deletion. A confirmed marker
        // without a retired file never authorizes recovery, including veto cleanup failures.
        if (ReadPruneIntent(owner) != intent || _files.File.Exists(OwnerPath(owner) + RetiredSuffix))
        {
            throw new IOException("Playlist prune preparation changed before retirement.");
        }

        if (!isCurrentlyInactive(owner))
        {
            _delete(OwnerPath(owner) + PruningSuffix);
            return false;
        }

        _move(PruneArtifactPath(owner, source.Value), OwnerPath(owner) + RetiredSuffix);
        FinishPrune(owner);
        return true;
    }

    private PruneSource? PruneSourcePath(Guid owner)
    {
        if (_files.File.Exists(OwnerPath(owner)))
        {
            return PruneSource.Committed;
        }

        if (_files.File.Exists(OwnerPath(owner) + PendingSuffix))
        {
            return PruneSource.Pending;
        }

        return _files.File.Exists(OwnerPath(owner) + RequiredSuffix) ? PruneSource.Required : null;
    }

    private string PruneArtifactPath(Guid owner, PruneSource source)
        => source switch
        {
            PruneSource.Committed => OwnerPath(owner),
            PruneSource.Pending => OwnerPath(owner) + PendingSuffix,
            PruneSource.Required => OwnerPath(owner) + RequiredSuffix,
            _ => throw new IOException("Playlist prune source is invalid.")
        };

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
            if (stored.Checksum != state.Checksum && stored.Checksum != state.Pending?.Envelope.Checksum)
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
        if (_directory is null)
        {
            return;
        }

        var retired = _files.File.Exists(OwnerPath(owner) + RetiredSuffix);
        if (!_files.File.Exists(OwnerPath(owner) + PruningSuffix))
        {
            if (retired)
            {
                throw new IOException("Retired playlist exposure has no owner-validated prune intent.");
            }

            return;
        }

        var intent = ReadPruneIntent(owner);
        if (!retired)
        {
            DiscardProvisionalPrune(owner);
            return;
        }

        if (!intent.Confirmed || !intent.Source.HasValue)
        {
            throw new IOException("Retired playlist exposure has no confirmed retirement provenance.");
        }

        if (_files.File.Exists(OwnerPath(owner)))
        {
            // Independently restored valid history takes precedence over the retired
            // copy. Every retained committed history needs its loss-detection sentinel,
            // regardless of which artifact started retirement. Keep proof until it exists.
            Read(owner);
            if (!_files.File.Exists(OwnerPath(owner) + RequiredSuffix))
            {
                _write(OwnerPath(owner) + RequiredSuffix, owner.ToString("N"));
            }

            _delete(OwnerPath(owner) + RetiredSuffix);
            _delete(OwnerPath(owner) + PruningSuffix);
            _owners.Remove(owner);
            return;
        }

        FinishPrune(owner);
        _owners.Remove(owner);
    }

    private PruneIntent ReadPruneIntent(Guid owner)
    {
        var path = OwnerPath(owner) + PruningSuffix;
        if (!_files.File.Exists(path) || _files.FileInfo.New(path).Length > 128)
        {
            throw new IOException("Playlist exposure prune provenance is invalid; history will not be deleted.");
        }

        var contents = _files.File.ReadAllText(path);
        if (contents == owner.ToString("N"))
        {
            // The previous marker format preceded the final owner lookup. It cannot
            // distinguish a cancelled lookup from confirmed destructive intent.
            return new PruneIntent(owner, Confirmed: false);
        }

        try
        {
            var intent = JsonSerializer.Deserialize<PruneIntent>(contents);
            return intent?.Owner == owner && (!intent.Source.HasValue || Enum.IsDefined(intent.Source.Value))
                ? intent
                : throw new IOException("Playlist exposure prune ownership or source is invalid.");
        }
        catch (JsonException exception)
        {
            throw new IOException("Playlist exposure prune intent is unreadable; history will not be deleted.", exception);
        }
    }

    private void DiscardProvisionalPrune(Guid owner)
    {
        try
        {
            _delete(OwnerPath(owner) + PruningSuffix);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A retained provisional marker grants no deletion rights. Retry its
            // optional cleanup on the next load without blocking valid pending evidence.
        }
    }

    private void FinishPrune(Guid owner)
    {
        // Callers have validated retirement provenance. Clear cached expectations
        // before deletion, so a fault after the final physical delete cannot strand
        // this process on a checksum whose intentional cleanup has already finished.
        _owners.Remove(owner);
        _delete(OwnerPath(owner));
        _delete(OwnerPath(owner) + PendingSuffix);
        _delete(OwnerPath(owner) + RequiredSuffix);
        _delete(OwnerPath(owner) + RetiredSuffix);
        _delete(OwnerPath(owner) + PruningSuffix);
    }

    private OwnerState CreateOwnerState(Guid owner)
    {
        var state = new OwnerState();
        if (_directory is not null && (_files.File.Exists(OwnerPath(owner)) || _files.File.Exists(OwnerPath(owner) + PendingSuffix)))
        {
            LoadPersisted(owner, state);
        }
        else
        {
            if (_directory is not null && _files.File.Exists(OwnerPath(owner) + RequiredSuffix))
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
        var pendingContents = string.Empty;
        var pending = _files.File.Exists(path + PendingSuffix) ? Read(owner, path + PendingSuffix, out pendingContents) : null;
        if (stored is not null && pending is not null && stored.Checksum != pending.PreviousChecksum && stored.Checksum != pending.Checksum)
        {
            throw new IOException("Pending playlist exposure does not match its committed history; neither will be overwritten.");
        }

        state.Entries = stored?.Entries ?? [];
        state.Checksum = stored?.Checksum;
        state.LastSelection = stored?.Selection;
        state.Pending = pending is null ? null : new PendingPublication(pending, pendingContents);
    }

    private Dictionary<Guid, Exposure> Bounded(Dictionary<Guid, Exposure> entries)
        => entries.OrderByDescending(pair => pair.Value.PublishedAtUtc).ThenBy(pair => pair.Key).Take(_maximumEntries).ToDictionary();

    private Envelope Read(Guid owner, string? source = null)
        => Read(owner, source, out _);

    private Envelope Read(Guid owner, string? source, out string contents)
    {
        var path = source ?? OwnerPath(owner);
        if (!_files.File.Exists(path) || _files.FileInfo.New(path).Length > _maximumBytes)
        {
            throw new IOException("Required playlist exposure history is missing or exceeds its bounded size.");
        }

        Envelope? stored;
        try
        {
            contents = _files.File.ReadAllText(path);
            stored = JsonSerializer.Deserialize<Envelope>(contents, PlaylistPredictionCodec.HistoryOptions);
        }
        catch (JsonException exception)
        {
            throw new IOException("Playlist exposure predictions are unreadable; existing history remains retained.", exception);
        }

        if (stored is null || stored.Version is not (1 or 2 or 3) || stored.Owner != owner || stored.Entries is null || stored.Entries.Count > _maximumEntries
            || (stored.Version == 1 && stored.Selection is not null)
            || !HasValidChecksum(stored, contents)
            || stored.Entries.Any(pair => pair.Value is null || pair.Key != pair.Value.Item.LibraryId || !IsValid(pair.Value.Item) || pair.Value.Playlist == Guid.Empty
                || pair.Value.PublishedAtUtc <= DateTime.UnixEpoch)
            || stored.Selection?.IsReadable(owner) == false
            || Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(stored, PlaylistPredictionCodec.HistorySizingOptions)) > _maximumBytes)
        {
            throw new IOException("Playlist exposure history integrity validation failed.");
        }

        return stored;
    }

    private void Publish(Guid owner, OwnerState state, Dictionary<Guid, Exposure> entries, PlaylistPredictionCodec.PreparedPrediction? selection)
    {
        if (entries.Count == state.Entries.Count && entries.All(pair => state.Entries.GetValueOrDefault(pair.Key) == pair.Value) && state.Checksum is not null && ReferenceEquals(selection, state.LastSelection))
        {
            return;
        }

        if (selection?.IsReadable(owner) == false)
        {
            throw new IOException("Playlist prediction snapshot changed before durable publication.");
        }

        var envelope = new Envelope(3, owner, DigestPublication(entries, selection), entries, state.Checksum, selection);
        var contents = JsonSerializer.Serialize(envelope, PlaylistPredictionCodec.HistoryOptions);
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope, PlaylistPredictionCodec.HistorySizingOptions)) > _maximumBytes
            || Encoding.UTF8.GetByteCount(contents) > _maximumBytes)
        {
            throw new IOException("Playlist exposure history exceeds the bounded publication budget.");
        }

        state.Pending = new PendingPublication(envelope, contents);
        Write(owner, state, state.Pending);
    }

    private void Write(Guid owner, OwnerState state, PendingPublication publication)
    {
        var envelope = publication.Envelope;
        if (_directory is not null)
        {
            using var mutation = Plugin.Instance?.EnterDataMutation(OwnerPath(owner));
            _files.Directory.CreateDirectory(_directory);
            var path = OwnerPath(owner);
            var stored = _files.File.Exists(path) ? Read(owner) : null;
            if (stored is not null && stored.Checksum != state.Checksum && stored.Checksum != envelope.Checksum)
            {
                throw new IOException("Playlist exposure history changed during publication; it will not be overwritten.");
            }

            if (stored?.Checksum != envelope.Checksum)
            {
                _write(path + PendingSuffix, publication.Contents);
                if (!_files.File.Exists(path + RequiredSuffix))
                {
                    _write(path + RequiredSuffix, owner.ToString("N"));
                }

                _write(path, publication.Contents);
            }

            _delete(path + PendingSuffix);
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

    private static string DigestPublication(Dictionary<Guid, Exposure> entries, PlaylistPredictionCodec.PreparedPrediction? selection)
        => PlaylistPublicationChecksum.ComputePrepared(JsonSerializer.Serialize(entries.OrderBy(pair => pair.Key)), selection);

    private static bool HasValidChecksum(Envelope envelope, string contents)
    {
        if (envelope.Version == 1)
        {
            return envelope.Checksum == Digest(envelope.Entries);
        }

        if (envelope.Version == 3)
        {
            return envelope.Checksum == DigestPublication(envelope.Entries, envelope.Selection);
        }

        using var document = JsonDocument.Parse(contents);
        document.RootElement.TryGetProperty(nameof(Envelope.Selection), out var selection);
        return PlaylistPublicationChecksum.MatchesLegacy(JsonSerializer.Serialize(envelope.Entries.OrderBy(pair => pair.Key)), selection, envelope.Checksum);
    }

    internal readonly record struct Title(Guid LibraryId, int TmdbId, bool IsSeries);

    internal sealed record Publication(Guid Playlist, DateTime PublishedAtUtc, IReadOnlyList<Title> Titles, IReadOnlyList<Guid>? PublishedItems = null, RecommendationResult? Selection = null)
    {
        internal PlaylistPredictionCodec.PreparedPrediction? Prediction { get; init; } = Selection is null ? null : PlaylistPredictionCodec.Capture(Selection);

        public RecommendationResult? Selection => Prediction?.CloneSelection();
    }

    private sealed record Exposure(Title Item, DateTime PublishedAtUtc, Guid Playlist);

    private sealed record Envelope(int Version, Guid Owner, string Checksum, Dictionary<Guid, Exposure> Entries, string? PreviousChecksum, PlaylistPredictionCodec.PreparedPrediction? Selection = null);

    private sealed record PendingPublication(Envelope Envelope, string Contents);

    private sealed record PruneIntent(Guid Owner, bool Confirmed, PruneSource? Source = null);

    private sealed class OwnerState
    {
        internal Dictionary<Guid, Exposure> Entries { get; set; } = [];
        internal string? Checksum { get; set; }
        internal PendingPublication? Pending { get; set; }
        internal PlaylistPredictionCodec.PreparedPrediction? LastSelection { get; set; }
    }
}
