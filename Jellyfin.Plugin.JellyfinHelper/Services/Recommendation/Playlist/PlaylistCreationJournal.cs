using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;

/// <summary>Durable pre-create ownership evidence; pending attempts never expire into name-based cleanup.</summary>
internal sealed class PlaylistCreationJournal
{
    private const int MaximumAttempts = 4096;
    private const int MaximumOwnerIds = 4096;
    private const long MaximumEnvelopeBytes = 256 * 1024;
    internal const long MaximumJournalBytes = 64 * 1024 * 1024;
    private readonly string _directory;
    private readonly Action<string, string> _write;
    private readonly Action<string> _delete;
    private readonly Func<string, IEnumerable<string>> _enumerate;
    private readonly long _byteBudget;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Attempt> _entries = [];
    private readonly Dictionary<Guid, IReadOnlySet<Guid>> _legacyRestrictedOwners = [];
    private readonly HashSet<Guid> _writingOwners = [];
    private long _bytes;
    private int _reservedNew;
    private bool _initialAbsence;
    private Attempt[]? _restoredInventory;
    private TaskCompletionSource? _initialWriteCompletion;

    internal PlaylistCreationJournal(string directory, Action<string, string>? write = null, Action<string>? delete = null, Func<string, IEnumerable<string>>? enumerate = null, long byteBudget = MaximumJournalBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteBudget);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(byteBudget, MaximumJournalBytes);
        _directory = directory;
        _write = write ?? ((path, contents) => AtomicFile.WriteAllText(path, contents));
        _delete = delete ?? File.Delete;
        _enumerate = enumerate ?? (path => Directory.EnumerateFiles(path, "*.json"));
        _byteBudget = byteBudget;
        Load();
    }

    internal Task InitialWriteCompletion
    {
        get
        {
            lock (_gate)
            {
                return _initialWriteCompletion?.Task ?? Task.CompletedTask;
            }
        }
    }

    internal Attempt? Get(Guid owner)
    {
        lock (_gate)
        {
            return _entries.GetValueOrDefault(owner);
        }
    }

    internal Attempt[] Pending()
    {
        lock (_gate)
        {
            return _entries.Values.ToArray();
        }
    }

    internal Attempt[]? RefreshInitialAbsence()
    {
        lock (_gate)
        {
            if (!_initialAbsence)
            {
                return _restoredInventory;
            }

            if (_reservedNew != 0)
            {
                throw new IOException("Initial recovery cannot be refreshed while the first durable write is in flight.");
            }

            // Validate into a separate inventory so a failed reread cannot partially release an owner gate.
            var restored = new PlaylistCreationJournal(_directory, _write, _delete, _enumerate, _byteBudget);
            if (restored._initialAbsence || (restored._entries.Count == 0 && restored._legacyRestrictedOwners.Count == 0))
            {
                return null;
            }

            foreach (var entry in restored._entries)
            {
                _entries.Add(entry.Key, entry.Value);
            }

            foreach (var guard in restored._legacyRestrictedOwners)
            {
                _legacyRestrictedOwners.Add(guard.Key, guard.Value);
            }

            _bytes = restored._bytes;
            _initialAbsence = false;
            _restoredInventory = restored._entries.Values.ToArray();
            return _restoredInventory;
        }
    }

    internal bool TryRefreshInitialAbsence(out Attempt[]? inventory)
    {
        lock (_gate)
        {
            if (_initialAbsence && _reservedNew != 0)
            {
                inventory = null;
                return false;
            }

            inventory = RefreshInitialAbsence();
            return true;
        }
    }

    internal void AcknowledgeRestoredInventory(Attempt[] inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        lock (_gate)
        {
            if (ReferenceEquals(_restoredInventory, inventory))
            {
                _restoredInventory = null;
            }
        }
    }

    internal Attempt Begin(Guid owner, IReadOnlySet<Guid> before, bool requireExposure = false)
    {
        if (before.Count >= MaximumOwnerIds)
        {
            throw new IOException("The pre-create playlist inventory must leave room for one returned replacement.");
        }

        return Save(new Attempt(Guid.NewGuid(), owner, before.Order().ToImmutableArray()) { ExposureRequired = requireExposure }, creating: true);
    }

    internal async Task<Attempt> BeginAsync(Guid owner, IReadOnlySet<Guid> before, bool requireExposure, CancellationToken cancellationToken)
    {
        if (before.Count >= MaximumOwnerIds)
        {
            throw new IOException("The pre-create playlist inventory must leave room for one returned replacement.");
        }

        var proposed = new Attempt(Guid.NewGuid(), owner, before.Order().ToImmutableArray()) { ExposureRequired = requireExposure };
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = TrySave(proposed, creating: true, out var completion);
            if (attempt is not null)
            {
                return attempt;
            }

            await completion!.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A completed recovery never grants name-only deletion of an uninspected later host registration.</summary>
    /// <param name="owner">The current owner.</param>
    /// <param name="id">The exact item considered for legacy cleanup.</param>
    /// <returns>Whether the original legacy policy still permits this already-inspected identity.</returns>
    internal bool AllowsLegacyDeletion(Guid owner, Guid id)
    {
        lock (_gate)
        {
            return (!_legacyRestrictedOwners.TryGetValue(owner, out var inspected) || inspected.Contains(id))
                && (!_entries.TryGetValue(owner, out var attempt) || attempt.BeforeIds.Contains(id));
        }
    }

    internal Attempt RecordReturned(Guid owner, Guid attemptId, Guid returned)
        => Save(Require(owner, attemptId) with { ReturnedId = returned }, creating: false);

    internal Attempt RecordMarked(Guid owner, Guid attemptId)
        => Save(Require(owner, attemptId) with { Marked = true }, creating: false);

    internal Attempt RecordExposure(Guid owner, Guid attemptId, PlaylistExposureHistory.Publication publication)
    {
        ValidatePredictionAdmission(owner, publication);
        var current = Require(owner, attemptId);
        var captured = publication with { Prediction = publication.Prediction?.ForStorage(current.AdmittedPrediction) };
        return Save(current with { Exposure = captured, ExposureRequired = true, AdmittedPrediction = null }, creating: false);
    }

    internal Attempt RecordExposureCommitted(Guid owner, Guid attemptId)
        => Save(Require(owner, attemptId) with { ExposureCommitted = true }, creating: false);

    internal bool Complete(Guid owner, Guid attemptId, bool abandonExposure = false, CancellationToken cancellationToken = default)
    {
        Attempt current;
        bool needsOwnerGuard;
        lock (_gate)
        {
            if (!_entries.TryGetValue(owner, out var value) || value.Id != attemptId)
            {
                return false;
            }

            if (value.Marked && value.ExposureRequired && !value.ExposureCommitted && !abandonExposure)
            {
                return false;
            }

            if (!_writingOwners.Add(owner))
            {
                throw new IOException("The playlist creation attempt is already being persisted.");
            }

            current = value;
            needsOwnerGuard = !_legacyRestrictedOwners.ContainsKey(owner);
        }

        try
        {
            // Publish a durable owner restriction before releasing the original
            // gate. Host registrations after the final inventory remain protected.
            if (needsOwnerGuard)
            {
                var guard = GuardContents(current);
                cancellationToken.ThrowIfCancellationRequested();
                _write(GuardPathFor(owner), guard);
                lock (_gate)
                {
                    _legacyRestrictedOwners.Add(owner, current.BeforeIds.ToHashSet());
                    current = current with { ReservedBytes = current.ReservedBytes - Encoding.UTF8.GetByteCount(guard) };
                    _entries[owner] = current;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            _delete(PathFor(owner));
            lock (_gate)
            {
                _entries.Remove(owner);
                _bytes -= current.ReservedBytes;
            }

            return true;
        }
        finally
        {
            lock (_gate)
            {
                _writingOwners.Remove(owner);
            }
        }
    }

    private Attempt Require(Guid owner, Guid attemptId)
    {
        var current = Get(owner);
        if (current is null || current.Id != attemptId)
        {
            throw new IOException("The playlist creation attempt no longer owns its lifecycle gate.");
        }

        return current;
    }

    private Attempt Save(Attempt attempt, bool creating)
        => TrySave(attempt, creating, out _) ?? throw new IOException("Initial recovery cannot be refreshed while the first durable write is in flight.");

    private Attempt? TrySave(Attempt attempt, bool creating, out Task? completion)
    {
        completion = null;
        Validate(attempt);
        var principalLength = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(attempt, PlaylistPredictionCodec.JournalSizingOptions));
        var contents = JsonSerializer.Serialize(attempt, PlaylistPredictionCodec.JournalOptions);
        var length = Encoding.UTF8.GetByteCount(contents);
        if (principalLength > MaximumEnvelopeBytes || length > MaximumEnvelopeBytes)
        {
            throw new IOException("Playlist publication receipt exceeds its reserved envelope limit.");
        }

        var reservation = MaximumStateBytes(attempt);
        // The returned Guid and false (longer than true) marker state are charged
        // before the host can register anything. Rewrites never release that lease.

        long previous;
        long growth;
        lock (_gate)
        {
            if (_initialAbsence && _reservedNew != 0)
            {
                completion = _initialWriteCompletion!.Task;
                return null;
            }

            RefreshInitialAbsence();
            (previous, growth, reservation) = ReserveSave(attempt, creating, reservation);
        }

        var saved = false;
        try
        {
            _write(PathFor(attempt.Owner), contents);
            attempt = attempt with { FileBytes = length, ReservedBytes = reservation };
            lock (_gate)
            {
                _entries[attempt.Owner] = attempt;
                _initialAbsence = false;
            }

            saved = true;
            return attempt;
        }
        finally
        {
            lock (_gate)
            {
                _writingOwners.Remove(attempt.Owner);
                if (creating)
                {
                    _reservedNew--;
                }

                _bytes -= saved ? previous + growth - reservation : growth;
                if (_reservedNew == 0)
                {
                    _initialWriteCompletion?.TrySetResult();
                    _initialWriteCompletion = null;
                }
            }
        }
    }

    private (long Previous, long Growth, long Reservation) ReserveSave(Attempt attempt, bool creating, long reservation)
    {
        var current = _entries.GetValueOrDefault(attempt.Owner);
        if ((creating && current is not null) || (!creating && current?.Id != attempt.Id))
        {
            throw new IOException("The playlist owner already has a different creation attempt.");
        }

        var previous = current?.ReservedBytes ?? 0;
        reservation += _legacyRestrictedOwners.ContainsKey(attempt.Owner) ? 0 : Encoding.UTF8.GetByteCount(GuardContents(attempt));
        reservation = Math.Max(previous, reservation);
        var growth = Math.Max(0, reservation - previous);
        var ownerSlots = _legacyRestrictedOwners.Count + _entries.Keys.Count(owner => !_legacyRestrictedOwners.ContainsKey(owner)) + _reservedNew;
        if ((creating && (_entries.Count + _reservedNew >= MaximumAttempts || (!_legacyRestrictedOwners.ContainsKey(attempt.Owner) && ownerSlots >= MaximumAttempts)))
            || _bytes + growth > _byteBudget || !_writingOwners.Add(attempt.Owner))
        {
            throw new IOException("The bounded playlist creation journal is unavailable or full.");
        }

        if (creating)
        {
            _reservedNew++;
            if (_initialAbsence)
            {
                _initialWriteCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        _bytes += growth;
        return (previous, growth, reservation);
    }

    private string PathFor(Guid owner) => Path.Join(_directory, owner.ToString("N") + ".json");

    private string GuardPathFor(Guid owner) => Path.Join(_directory, owner.ToString("N") + ".guard");

    private static string GuardContents(Attempt attempt)
        => attempt.Owner.ToString("N") + string.Concat(attempt.BeforeIds.Select(id => "\n" + id.ToString("N")));

    private static long MaximumStateBytes(Attempt attempt)
        => attempt.ExposureRequired ? MaximumEnvelopeBytes : Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(attempt with { ReturnedId = attempt.Id, Marked = false }, JsonDefaults.Options));

    internal void CheckExposureSize(Guid owner, Guid attemptId, PlaylistExposureHistory.Publication proposed)
    {
        var current = Require(owner, attemptId);
        ValidatePredictionAdmission(owner, proposed);
        proposed = proposed with { Prediction = proposed.Prediction?.ForStorage(current.AdmittedPrediction) };
        var maximum = current with { ReturnedId = proposed.Playlist, Marked = true, Exposure = proposed, ExposureRequired = true, ExposureCommitted = true };
        Validate(maximum);
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(maximum, PlaylistPredictionCodec.JournalSizingOptions)) > MaximumEnvelopeBytes
            || Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(maximum, PlaylistPredictionCodec.JournalOptions)) > MaximumEnvelopeBytes)
        {
            throw new IOException("Playlist prediction receipt exceeds the reserved publication envelope; no host creation is authorized.");
        }

        lock (_gate)
        {
            current = _entries.GetValueOrDefault(owner) ?? throw new IOException("Playlist receipt admission lost its creation attempt.");
            if (current.Id != attemptId || _writingOwners.Contains(owner))
            {
                throw new IOException("Playlist receipt admission changed during preparation.");
            }

            _entries[owner] = current with { AdmittedPrediction = proposed.Prediction };
        }
    }

    private static void ValidatePredictionAdmission(Guid owner, PlaylistExposureHistory.Publication publication)
    {
        // Admission rejects new unreadable inputs. Loading still retains owner-valid
        // legacy receipts so their prediction failure pauses only that owner's replay.
        if (publication.Prediction?.IsReadable(owner) == false)
        {
            throw new IOException("Playlist prediction inputs are undated or unreadable; no publication is authorized.");
        }
    }

    private void Load()
    {
        try
        {
            LoadCore();
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException("Playlist creation evidence is inaccessible.", exception);
        }
    }

    private void LoadCore()
    {
        string[] paths;
        var directoryObserved = false;
        try
        {
            var attributes = File.GetAttributes(_directory);
            directoryObserved = true;
            if ((attributes & FileAttributes.Directory) == 0)
            {
                throw new IOException("Playlist recovery path is not a directory.");
            }

            LoadOwnerGuards();
            paths = _enumerate(_directory).Take(MaximumAttempts + 1).ToArray();
        }
        catch (Exception exception) when (!directoryObserved && exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // An observed inventory failure cannot release a durable attempt
            // into an empty journal that may overwrite it after restoration.
            _initialAbsence = true;
            return;
        }

        foreach (var path in paths)
        {
            var length = new FileInfo(path).Length;
            if (_entries.Count >= MaximumAttempts || length > MaximumEnvelopeBytes)
            {
                throw new IOException("Existing playlist creation evidence exceeds its bounded recovery limit.");
            }

            using var stream = File.OpenRead(path);
            Attempt value;
            try
            {
                value = JsonSerializer.Deserialize<Attempt>(stream, PlaylistPredictionCodec.JournalOptions) ?? throw new IOException("Playlist creation evidence is unavailable.");
            }
            catch (JsonException exception)
            {
                throw new IOException("Playlist creation evidence is malformed.", exception);
            }

            Validate(value);
            if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, PlaylistPredictionCodec.JournalSizingOptions)) > MaximumEnvelopeBytes)
            {
                throw new IOException("Existing playlist creation identities and prediction inputs exceed their bounded envelope.");
            }

            RegisterRestoredAttempt(value, path, length);
        }
    }

    private void RegisterRestoredAttempt(Attempt value, string path, long length)
    {
        if (!_legacyRestrictedOwners.ContainsKey(value.Owner)
            && _legacyRestrictedOwners.Count + _entries.Keys.Count(owner => !_legacyRestrictedOwners.ContainsKey(owner)) >= MaximumAttempts)
        {
            throw new IOException("Existing playlist owner guards and attempts exceed their shared owner limit.");
        }

        var reservation = Math.Max(length, MaximumStateBytes(value)) + (_legacyRestrictedOwners.ContainsKey(value.Owner) ? 0 : Encoding.UTF8.GetByteCount(GuardContents(value)));
        if (_bytes + reservation > _byteBudget)
        {
            throw new IOException("Existing playlist creation attempts exceed their fully reserved lifecycle budget.");
        }

        if (Path.GetFileName(path) != value.Owner.ToString("N") + ".json" || !_entries.TryAdd(value.Owner, value with { FileBytes = length, ReservedBytes = reservation }))
        {
            throw new IOException("Playlist creation identities are inconsistent.");
        }

        _bytes += reservation;
    }

    private void LoadOwnerGuards()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "*.guard").Take(MaximumAttempts + 1))
        {
            var length = new FileInfo(path).Length;
            if (_legacyRestrictedOwners.Count >= MaximumAttempts || length > MaximumEnvelopeBytes
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var owner) || owner == Guid.Empty)
            {
                throw new IOException("Durable playlist cleanup ownership guards are unavailable or invalid.");
            }

            var values = File.ReadAllText(path).Split('\n');
            var inspected = new HashSet<Guid>();
            if (values[0] != owner.ToString("N") || values.Length > MaximumOwnerIds + 1)
            {
                throw new IOException("Durable playlist cleanup guard ownership or size is invalid.");
            }

            foreach (var value in values.Skip(1))
            {
                if (!Guid.TryParseExact(value, "N", out var id) || id == Guid.Empty || !inspected.Add(id))
                {
                    throw new IOException("Durable playlist cleanup guard identities are invalid.");
                }
            }

            _legacyRestrictedOwners.Add(owner, inspected);
            _bytes += length;
            if (_bytes > _byteBudget)
            {
                throw new IOException("Durable playlist cleanup guards exceed the bounded lifecycle budget.");
            }
        }
    }

    private static void Validate(Attempt value)
    {
        if (value.Id == Guid.Empty || value.Owner == Guid.Empty || value.BeforeIds.IsDefault || value.BeforeIds.Length > MaximumOwnerIds
            || value.BeforeIds.Contains(Guid.Empty) || value.BeforeIds.Distinct().Count() != value.BeforeIds.Length
            || value.ReturnedId == Guid.Empty || (value.ReturnedId.HasValue && value.BeforeIds.Contains(value.ReturnedId.Value)) || (value.Marked && !value.ReturnedId.HasValue)
            || (value.Exposure is { } publication && (!value.ExposureRequired || publication.Playlist != value.ReturnedId
                || publication.PublishedAtUtc <= DateTime.UnixEpoch || publication.Titles is null || publication.Titles.Count > MaximumOwnerIds || publication.Titles.Any(title => title.LibraryId == Guid.Empty || title.TmdbId < 0)
                || publication.PublishedItems is null || publication.PublishedItems.Count > MaximumOwnerIds || publication.PublishedItems.Contains(Guid.Empty)
                || (publication.Selection is { } selection && selection.UserId != value.Owner)))
            || (value.ExposureCommitted && (value.Exposure is null || !value.Marked)))
        {
            throw new IOException("Playlist creation provenance is invalid.");
        }
    }

    internal sealed record Attempt(Guid Id, Guid Owner, ImmutableArray<Guid> BeforeIds, Guid? ReturnedId = null, bool Marked = false)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ExposureRequired { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PlaylistExposureHistory.Publication? Exposure { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ExposureCommitted { get; init; }

        internal long FileBytes { get; init; }

        internal long ReservedBytes { get; init; }

        internal PlaylistPredictionCodec.PreparedPrediction? AdmittedPrediction { get; init; }
    }
}
