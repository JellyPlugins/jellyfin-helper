using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>Bounded server-owned original evidence, independent of response delivery tokens and retry-memory capacity.</summary>
internal sealed class DiscoveryFeedbackRecoveryJournal
{
    /// <summary>Bounded counter metadata reserved inside the existing total journal budget.</summary>
    internal const long MetadataReservationBytes = 128;

    private const int MaximumTickets = 4096;
    private const string RequestKind = "Request";
    private const string IntentKind = "RequestIntent";
    private const int CurrentIntentSchemaVersion = 2;
    private const long MaximumPayloadBytes = 16 * 1024 * 1024;
    private const long MaximumJournalBytes = 256 * 1024 * 1024;
    private readonly string _directory;
    private readonly string _counterDirectory;
    private readonly Lock _gate = new();
    private readonly Lock _intentGate = new();
    private readonly Dictionary<Guid, Ticket> _tickets = [];
    private readonly Dictionary<Guid, UncertainPublication> _uncertainPublications = [];
    private readonly Dictionary<Guid, object> _reservedIds = [];
    private readonly Action<string, string> _write;
    private readonly Action<string> _delete;
    private readonly Func<string, IEnumerable<string>> _enumerate;
    private readonly long _byteBudget;
    private long _bytes = MetadataReservationBytes;
    private int _reserved;
    private CounterState? _lastCounter;

    internal DiscoveryFeedbackRecoveryJournal(string directory, Action<string, string> write, Action<string>? delete = null, Func<string, IEnumerable<string>>? enumerate = null, long byteBudget = MaximumJournalBytes, string? counterDirectory = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(byteBudget, MetadataReservationBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(byteBudget, MaximumJournalBytes);
        _directory = directory;
        _counterDirectory = counterDirectory ?? directory;
        _write = write;
        _delete = delete ?? File.Delete;
        _enumerate = enumerate ?? (path => Directory.EnumerateFiles(path, "*.json"));
        _byteBudget = byteBudget;
        Load();
    }

    /// <summary>Gets the atomic admission-counter write boundary, separate from stalled payload I/O.</summary>
    internal Action<string, string> WriteCounterState { get; init; } = (path, contents) => AtomicFile.WriteAllText(path, contents);

    /// <summary>Gets the original-envelope read boundary; unavailable evidence cannot become an empty journal.</summary>
    internal Func<string, Stream> OpenEnvelopeRead { get; init; } = path => File.OpenRead(path);

    /// <summary>Gets the race-test handoff after failed-write readback, before the original admission releases its ID lease.</summary>
    internal Action? AfterFailedWriteReadback { get; init; }

    /// <summary>Gets the race-test handoff after lookup reconciliation, before the final receipt snapshot.</summary>
    internal Action? AfterFindReconciliation { get; init; }

    /// <summary>Gets only retained epoch/order metadata from other journals sharing the durable counter, never replay receipts.</summary>
    internal Func<AdmissionOrder[]>? CounterPeers { get; init; }

    internal bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _reserved > 0 || _uncertainPublications.Count > 0 || _tickets.Values.Any(ticket => ticket.Kind != IntentKind);
            }
        }
    }

    internal Ticket[] Pending()
    {
        ReconcileUncertainPublications();
        lock (_gate)
        {
            return _tickets.Values.Where(ticket => !_uncertainPublications.ContainsKey(ticket.Id)).OrderBy(ticket => ticket.Acquired).ThenBy(ticket => ticket.AdmissionOrder).ToArray();
        }
    }

    /// <summary>Captures immutable allocated order metadata without reading or authorizing uncertain payloads/statuses.</summary>
    /// <returns>Retained and acknowledged admission orders, including unresolved publications and the live high watermark.</returns>
    internal AdmissionOrder[] CaptureAdmissionOrders()
    {
        lock (_gate)
        {
            var orders = _tickets.Values.Concat(_uncertainPublications.Values.Select(publication => publication.Expected))
                .Select(ticket => new AdmissionOrder(ticket.AdmissionEpoch, ticket.AdmissionOrder)).Where(order => order.Epoch != Guid.Empty);
            if (_lastCounter is { } counter)
            {
                orders = orders.Append(new AdmissionOrder(counter.Epoch, counter.Order));
            }

            return orders.Distinct().ToArray();
        }
    }

    internal Ticket Admit(Ticket ticket, byte[] payload)
        => AdmitCore(ticket, payload, preserveOrder: false);

    /// <summary>Copies original evidence without renewing its acquisition, prediction hash, or admission order.</summary>
    /// <param name="ticket">The validated original receipt, including its existing order.</param>
    /// <param name="payload">The exact server-owned prediction payload.</param>
    /// <returns>The same original indexed durably in this journal.</returns>
    internal Ticket Import(Ticket ticket, byte[] payload)
    {
        var existing = Find(ticket.Id);
        if (existing is not null)
        {
            return SameOriginal(existing, ticket) ? existing : throw new IOException("A different original already owns this recovery identity.");
        }

        return AdmitCore(ticket, payload, preserveOrder: true);
    }

    internal static bool SameOriginal(Ticket left, Ticket right)
        => left.Id == right.Id && left.User == right.User && left.Tmdb == right.Tmdb && left.Type == right.Type && left.Acquired == right.Acquired
            && left.Hash == right.Hash && left.AdmissionEpoch == right.AdmissionEpoch && left.AdmissionOrder == right.AdmissionOrder && left.RequestSourceScope == right.RequestSourceScope;

    internal bool HasImportCapacity(Ticket ticket, byte[] payload)
    {
        if (Find(ticket.Id) is { } existing)
        {
            return SameOriginal(existing, ticket) ? true : throw new IOException("A different original already occupies the destination identity.");
        }

        var length = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new Envelope(ticket, payload), JsonDefaults.Options));
        var reservation = ReservedLength(ticket, payload, length);
        lock (_gate)
        {
            // Import still performs the atomic reservation; this is only a
            // destination-selection hint and never authorizes a source deletion.
            return _tickets.Count + _reserved < MaximumTickets && _bytes + reservation <= _byteBudget;
        }
    }

    private Ticket AdmitCore(Ticket ticket, byte[] payload, bool preserveOrder)
    {
        if (payload.LongLength > MaximumPayloadBytes)
        {
            throw new IOException("Original feedback evidence exceeds the bounded recovery admission limit.");
        }

        ValidateTicket(ticket);
        if (Convert.ToHexString(SHA256.HashData(payload)) != ticket.Hash)
        {
            throw new IOException("Original feedback recovery admission has invalid provenance.");
        }

        ReconcileUncertainPublications();
        var identityLease = new object();
        lock (_gate)
        {
            if (_tickets.ContainsKey(ticket.Id) || !_reservedIds.TryAdd(ticket.Id, identityLease))
            {
                throw new IOException("The original feedback identity is already admitted or being persisted.");
            }
        }

        try
        {
            if (ticket.Kind == IntentKind && !preserveOrder)
            {
                ticket = ticket with { IntentSchemaVersion = CurrentIntentSchemaVersion };
            }

            var admission = preserveOrder ? ReserveEnvelope(ticket, payload) : ReserveOrderedAdmission(ticket, payload);
            ticket = admission.Ticket;
            try
            {
                _write(PathFor(ticket.Id), admission.Contents);
            }
            catch
            {
                RetainUncertainPublication(ticket, null, identityLease);
                throw;
            }

            lock (_gate)
            {
                _tickets.Add(ticket.Id, ticket);
                _reserved--;
            }

            return ticket;
        }
        finally
        {
            lock (_gate)
            {
                if (!_uncertainPublications.ContainsKey(ticket.Id))
                {
                    ReleaseIdentityReservation(ticket.Id, identityLease);
                }
            }
        }
    }

    private (Ticket Ticket, string Contents) ReserveOrderedAdmission(Ticket ticket, byte[] payload)
    {
        using var mutation = Plugin.Instance?.EnterDataMutation(CounterPath());
        Directory.CreateDirectory(_directory);
        Directory.CreateDirectory(_counterDirectory);
        using var admission = OpenAdmissionLease();
        var counter = ReadCounter();
        var peers = CounterPeers?.Invoke() ?? [];
        lock (_gate)
        {
            var existing = CaptureAdmissionOrders().Concat(peers).Where(value => value.Epoch != Guid.Empty).ToArray();
            if (counter is null)
            {
                var epochs = existing.Select(value => value.Epoch).Distinct().ToArray();
                if (epochs.Length > 1)
                {
                    throw new IOException("The original feedback admission epochs are inconsistent.");
                }

                counter = _lastCounter ?? new CounterState(epochs.FirstOrDefault(Guid.NewGuid()), existing.Select(value => value.Order).DefaultIfEmpty(0).Max());
            }

            if (existing.Any(value => value.Epoch != counter.Epoch))
            {
                throw new IOException("The original feedback admission counter is inconsistent.");
            }

            if (_lastCounter is { } allocated && allocated.Epoch != counter.Epoch)
            {
                throw new IOException("The live feedback admission epoch changed unexpectedly.");
            }

            var order = Math.Max(Math.Max(counter.Order, _lastCounter?.Order ?? 0), existing.Select(value => value.Order).DefaultIfEmpty(0).Max());
            if (order == long.MaxValue)
            {
                throw new IOException("The feedback admission order is exhausted.");
            }

            counter = counter with { Order = order + 1 };
        }

        ticket = ticket with { AdmissionEpoch = counter.Epoch, AdmissionOrder = counter.Order };
        var envelope = ReserveEnvelope(ticket, payload);

        try
        {
            // Only the bounded counter update owns the cross-instance file lease.
            // Payload I/O may stall independently without blocking later admission.
            WriteCounterState(CounterPath(), JsonSerializer.Serialize(counter, JsonDefaults.Options));
            lock (_gate)
            {
                _lastCounter = counter;
            }

            return envelope;
        }
        catch
        {
            ReleaseReservation(envelope.Ticket.ReservedBytes);
            throw;
        }
    }

    private (Ticket Ticket, string Contents) ReserveEnvelope(Ticket ticket, byte[] payload)
    {
        var contents = JsonSerializer.Serialize(new Envelope(ticket, payload), JsonDefaults.Options);
        var length = Encoding.UTF8.GetByteCount(contents);
        var reservation = ReservedLength(ticket, payload, length);
        ValidateEnvelopeLength(reservation);
        lock (_gate)
        {
            if (_tickets.Count + _reserved >= MaximumTickets || _bytes + reservation > _byteBudget)
            {
                throw new IOException("The bounded feedback recovery journal is full; new evidence was not admitted.");
            }

            _reserved++;
            _bytes += reservation;
        }

        return (ticket with { FileBytes = length, ReservedBytes = reservation }, contents);
    }

    private static long ReservedLength(Ticket ticket, byte[] payload, long length)
    {
        if (ticket.IntentSchemaVersion == 0)
        {
            return length;
        }

        var maximum = ticket with
        {
            Kind = IntentKind, SubmissionUncertain = false,
            LastSubmissionAtUtc = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
            // Version 1 inventories retain their original reservation on upgrade.
            // New admissions, or an actual attempt added later, reserve its GUID.
            LastSubmissionAttempt = ticket.IntentSchemaVersion >= CurrentIntentSchemaVersion || ticket.LastSubmissionAttempt.HasValue ? ticket.Id : null,
            LastSubmissionDefinitelyUnaccepted = ticket.IntentSchemaVersion >= CurrentIntentSchemaVersion || ticket.LastSubmissionDefinitelyUnaccepted,
            FirstNegativeAtUtc = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)
        };
        return Math.Max(length, Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new Envelope(maximum, payload), JsonDefaults.Options)));
    }

    private void ReleaseReservation(long length)
    {
        lock (_gate)
        {
            _reserved--;
            _bytes -= length;
        }
    }

    private void ReleaseIdentityReservation(Guid id, object? identityLease)
    {
        if (_reservedIds.TryGetValue(id, out var current) && ReferenceEquals(current, identityLease))
        {
            _reservedIds.Remove(id);
        }
    }

    internal Ticket Get(Guid id)
        => Find(id) ?? throw new IOException("The prepared original request is unavailable.");

    internal Ticket? Find(Guid id)
    {
        lock (_gate)
        {
            if (!_uncertainPublications.ContainsKey(id))
            {
                return _tickets.GetValueOrDefault(id);
            }
        }

        RequireVerifiedPublication(id);
        AfterFindReconciliation?.Invoke();
        lock (_gate)
        {
            if (_uncertainPublications.ContainsKey(id))
            {
                throw new IOException("An uncertain feedback publication cannot be used or overwritten before its original is verified.");
            }

            return _tickets.GetValueOrDefault(id);
        }
    }

    internal Ticket UpdateIntent(Guid id, bool accepted, bool uncertain, DateTime? submittedAtUtc = null, Guid? submissionAttempt = null)
    {
        lock (_intentGate)
        {
            return UpdateIntentCore(id, accepted, uncertain, submittedAtUtc, submissionAttempt);
        }
    }

    private Ticket UpdateIntentCore(Guid id, bool accepted, bool uncertain, DateTime? submittedAtUtc, Guid? submissionAttempt)
    {
        if (submissionAttempt == Guid.Empty)
        {
            throw new IOException("A submission attempt identity cannot be empty.");
        }

        var current = Get(id);
        if (current.Kind == RequestKind)
        {
            return current;
        }

        if (current.Kind != IntentKind)
        {
            throw new IOException("Only prepared original request evidence can be confirmed.");
        }

        var next = current with
        {
            Kind = accepted ? RequestKind : IntentKind,
            SubmissionUncertain = uncertain,
            LastSubmissionAtUtc = submittedAtUtc ?? current.LastSubmissionAtUtc,
            LastSubmissionAttempt = submittedAtUtc.HasValue ? submissionAttempt : current.LastSubmissionAttempt,
            LastSubmissionDefinitelyUnaccepted = !submittedAtUtc.HasValue && current.LastSubmissionDefinitelyUnaccepted,
            IntentSchemaVersion = submittedAtUtc.HasValue && submissionAttempt.HasValue ? CurrentIntentSchemaVersion : current.IntentSchemaVersion,
            FirstNegativeAtUtc = submittedAtUtc.HasValue ? null : current.FirstNegativeAtUtc
        };
        return SaveStatus(current, next);
    }

    /// <summary>Clears only the matching submitted attempt's proven rejection, atomically with other marks.</summary>
    /// <param name="id">The original intent.</param>
    /// <param name="submissionAttempt">The attempt proven not to have been accepted.</param>
    /// <param name="preserveUncertainty">Whether another submitted or historically uncertain attempt remains possible.</param>
    /// <returns>The current durable ticket, retaining uncertainty belonging to another attempt.</returns>
    internal Ticket ClearDefinitivelyRejectedSubmission(Guid id, Guid submissionAttempt, bool preserveUncertainty = false)
    {
        if (submissionAttempt == Guid.Empty)
        {
            throw new IOException("A definitive submission outcome requires a nonempty attempt identity.");
        }

        lock (_intentGate)
        {
            var current = Get(id);
            var matched = current.LastSubmissionAttempt == submissionAttempt;
            if (current.Kind != IntentKind || (!matched && !current.LastSubmissionDefinitelyUnaccepted))
            {
                return current;
            }

            var next = current with
            {
                IntentSchemaVersion = CurrentIntentSchemaVersion,
                LastSubmissionDefinitelyUnaccepted = true,
                SubmissionUncertain = preserveUncertainty
            };
            return next == current ? current : SaveStatus(current, next);
        }
    }

    internal Ticket ObserveNegative(Guid id, DateTime observedAtUtc)
    {
        lock (_intentGate)
        {
            var current = Get(id);
            return current.Kind != IntentKind || current.FirstNegativeAtUtc.HasValue
                ? current
                : SaveStatus(current, current with { FirstNegativeAtUtc = observedAtUtc });
        }
    }

    private Ticket SaveStatus(Ticket current, Ticket next)
    {
        ValidateTicket(next);
        var payload = Read(current);
        var contents = JsonSerializer.Serialize(new Envelope(next, payload), JsonDefaults.Options);
        var length = Encoding.UTF8.GetByteCount(contents);
        var reservation = ReservedLength(next, payload, length);
        ValidateEnvelopeLength(reservation);
        var growth = Math.Max(0, reservation - current.ReservedBytes);
        lock (_gate)
        {
            if (_bytes + growth > _byteBudget)
            {
                throw new IOException("Prepared request confirmation exceeds the recovery journal limit.");
            }

            _bytes += growth;
        }

        try
        {
            _write(PathFor(current.Id), contents);
        }
        catch
        {
            RetainUncertainPublication(next with { FileBytes = length, ReservedBytes = reservation }, current);
            throw;
        }

        lock (_gate)
        {
            _tickets[current.Id] = next with { FileBytes = length, ReservedBytes = reservation };
            _bytes -= current.ReservedBytes + growth - reservation;
            return _tickets[current.Id];
        }
    }

    private void RetainUncertainPublication(Ticket expected, Ticket? previous, object? identityLease = null)
    {
        lock (_intentGate)
        {
            lock (_gate)
            {
                _uncertainPublications.Add(expected.Id, new UncertainPublication(expected, previous, identityLease));
            }

            // The writer's exception still propagates. Only an independently
            // verified original may be indexed or release its reserved capacity.
            TryReconcileUncertainPublication(expected.Id);
            AfterFailedWriteReadback?.Invoke();
        }
    }

    private void ReconcileUncertainPublications()
    {
        Guid[] ids;
        lock (_gate)
        {
            if (_uncertainPublications.Count == 0)
            {
                return;
            }

            ids = _uncertainPublications.Keys.ToArray();
        }

        foreach (var id in ids)
        {
            TryReconcileUncertainPublication(id);
        }
    }

    private void RequireVerifiedPublication(Guid id)
    {
        if (!TryReconcileUncertainPublication(id))
        {
            throw new IOException("An uncertain feedback publication cannot be used or overwritten before its original is verified.");
        }
    }

    private bool TryReconcileUncertainPublication(Guid id)
    {
        lock (_intentGate)
        {
            UncertainPublication? publication;
            lock (_gate)
            {
                if (!_uncertainPublications.TryGetValue(id, out publication))
                {
                    return true;
                }
            }

            Ticket? confirmed;
            var observed = false;
            try
            {
                var length = new FileInfo(PathFor(id)).Length;
                observed = true;
                var envelope = ReadEnvelope(PathFor(id));
                var match = MatchReadback(envelope.Ticket, publication, length);
                if (match is null)
                {
                    return false;
                }

                confirmed = match with { FileBytes = length };
            }
            catch (Exception exception) when (!observed && publication.Previous is null && (exception is FileNotFoundException or DirectoryNotFoundException))
            {
                confirmed = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            lock (_gate)
            {
                _uncertainPublications.Remove(id);
                if (publication.Previous is null)
                {
                    _reserved--;
                    ReleaseIdentityReservation(id, publication.IdentityLease);
                }

                _bytes -= Math.Max(publication.Expected.ReservedBytes, publication.Previous?.ReservedBytes ?? 0) - (confirmed?.ReservedBytes ?? 0);
                if (confirmed is not null)
                {
                    _tickets[id] = confirmed;
                }
            }

            return true;
        }
    }

    private static Ticket? MatchReadback(Ticket captured, UncertainPublication publication, long length)
    {
        if (SameReceipt(captured, publication.Expected) && length <= publication.Expected.ReservedBytes)
        {
            return publication.Expected;
        }

        return publication.Previous is { } previous && SameReceipt(captured, previous) && length <= previous.ReservedBytes ? previous : null;
    }

    private string CounterPath() => Path.Join(_counterDirectory, ".admission-order");

    private static void ValidateEnvelopeLength(long length)
    {
        if (length > 2 * MaximumPayloadBytes)
        {
            throw new IOException("Original feedback evidence cannot be admitted beyond its envelope read limit.");
        }
    }

    private static void ValidateTicket(Ticket ticket)
    {
        if (ticket.Id == Guid.Empty || ticket.User == Guid.Empty || ticket.Tmdb <= 0 || ticket.Type is not ("movie" or "tv")
            || ticket.Kind is not (RequestKind or "Dismissal" or "Impression" or IntentKind)
            || ticket.AdmissionOrder < 0 || (ticket.AdmissionEpoch == Guid.Empty) != (ticket.AdmissionOrder == 0)
            || ticket.IntentSchemaVersion < 0 || ticket.IntentSchemaVersion > CurrentIntentSchemaVersion || ticket.LastSubmissionAttempt == Guid.Empty)
        {
            throw new IOException("Original feedback recovery ticket provenance is invalid.");
        }
    }

    private FileStream OpenAdmissionLease()
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                return File.Open(Path.Join(_counterDirectory, ".admission-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
        }

        return File.Open(Path.Join(_counterDirectory, ".admission-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private CounterState? ReadCounter()
    {
        try
        {
            using var stream = File.OpenRead(CounterPath());
            if (stream.Length > MetadataReservationBytes)
            {
                throw new IOException("The feedback admission counter exceeds its bounded size.");
            }

            var counter = JsonSerializer.Deserialize<CounterState>(stream, JsonDefaults.Options);
            return counter is { Epoch: var epoch, Order: >= 0 } && epoch != Guid.Empty ? counter : throw new IOException("The feedback admission counter is invalid.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException exception)
        {
            throw new IOException("The feedback admission counter is malformed.", exception);
        }
    }

    internal byte[] Read(Ticket ticket)
    {
        RequireVerifiedPublication(ticket.Id);
        var envelope = ReadEnvelope(PathFor(ticket.Id));
        if (!SameReceipt(envelope.Ticket, ticket))
        {
            throw new IOException("Original feedback recovery provenance does not match its admitted receipt.");
        }

        return envelope.Payload;
    }

    private static bool SameReceipt(Ticket left, Ticket right)
        => SameOriginal(left, right) && left.Kind == right.Kind && left.SubmissionUncertain == right.SubmissionUncertain
            && left.LastSubmissionAtUtc == right.LastSubmissionAtUtc && left.LastSubmissionAttempt == right.LastSubmissionAttempt
            && left.LastSubmissionDefinitelyUnaccepted == right.LastSubmissionDefinitelyUnaccepted
            && left.FirstNegativeAtUtc == right.FirstNegativeAtUtc && left.IntentSchemaVersion == right.IntentSchemaVersion;

    internal void Complete(Guid id)
    {
        lock (_intentGate)
        {
            CompleteCore(id);
        }
    }

    internal void AbandonIntent(Guid id)
    {
        lock (_intentGate)
        {
            var ticket = Find(id);
            if (ticket?.Kind == IntentKind)
            {
                CompleteCore(id);
            }
        }
    }

    private void CompleteCore(Guid id)
    {
        var ticket = Find(id);
        if (ticket is null)
        {
            return;
        }

        var path = PathFor(id);
        try
        {
            _delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!IsConfirmedAbsent(path))
            {
                throw;
            }
        }

        lock (_gate)
        {
            if (_tickets.Remove(id))
            {
                _bytes -= ticket.ReservedBytes;
            }
        }
    }

    private static bool IsConfirmedAbsent(string path)
    {
        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string PathFor(Guid id) => Path.Join(_directory, id.ToString("N") + ".json");

    private void Load()
    {
        try
        {
            LoadCore();
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException("The original feedback recovery journal is inaccessible.", exception);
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
                throw new IOException("The original feedback recovery path is not a directory.");
            }

            paths = _enumerate(_directory).Take(MaximumTickets + 1).ToArray();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Only initial absence is empty; a failed observed inventory must
            // remain unpublished so restoration can recover its original evidence.
            if (directoryObserved)
            {
                throw;
            }

            return;
        }

        foreach (var path in paths)
        {
            var length = new FileInfo(path).Length;
            if (_tickets.Count >= MaximumTickets || _bytes + length > _byteBudget)
            {
                throw new IOException("The existing feedback recovery journal exceeds its bounded admission limits.");
            }

            var envelope = ReadEnvelope(path);
            var reservation = ReservedLength(envelope.Ticket, envelope.Payload, length);
            if (_bytes + reservation > _byteBudget)
            {
                throw new IOException("Existing feedback intent status reservations exceed the bounded journal limit.");
            }

            var ticket = envelope.Ticket with { FileBytes = length, ReservedBytes = reservation };
            if (Path.GetFileName(path) != ticket.Id.ToString("N") + ".json" || !_tickets.TryAdd(ticket.Id, ticket))
            {
                throw new IOException("Feedback recovery journal identities are inconsistent.");
            }

            _bytes += reservation;
        }
    }

    private Envelope ReadEnvelope(string path)
    {
        try
        {
            return ReadEnvelopeCore(path);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException("Original feedback recovery evidence is inaccessible.", exception);
        }
    }

    private Envelope ReadEnvelopeCore(string path)
    {
        if (new FileInfo(path).Length > 2 * MaximumPayloadBytes)
        {
            throw new IOException("A feedback recovery envelope exceeds the bounded read limit.");
        }

        using var stream = OpenEnvelopeRead(path);
        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(stream, JsonDefaults.Options);
        }
        catch (JsonException exception)
        {
            throw new IOException("A feedback recovery envelope is malformed.", exception);
        }

        if (envelope is null)
        {
            throw new IOException("A feedback recovery envelope is unavailable.");
        }

        if (envelope.Ticket is null || envelope.Payload is null || envelope.Payload.LongLength > MaximumPayloadBytes
            || Convert.ToHexString(SHA256.HashData(envelope.Payload)) != envelope.Ticket.Hash)
        {
            throw new IOException("Original feedback recovery evidence is invalid.");
        }

        ValidateTicket(envelope.Ticket);
        return envelope;
    }

    /// <summary>Immutable counter reconstruction metadata, with no user, payload, status or replay authority.</summary>
    /// <param name="Epoch">The original allocated admission epoch.</param>
    /// <param name="Order">The original allocated ordinal.</param>
    internal readonly record struct AdmissionOrder(Guid Epoch, long Order);

    internal sealed record Ticket(Guid Id, Guid User, int Tmdb, string Type, string Kind, DateTime Acquired, string Hash)
    {
        public Guid AdmissionEpoch { get; init; }

        public long AdmissionOrder { get; init; }

        public string? RequestSourceScope { get; init; }

        public bool SubmissionUncertain { get; init; }

        public int IntentSchemaVersion { get; init; }

        public DateTime? LastSubmissionAtUtc { get; init; }

        public Guid? LastSubmissionAttempt { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool LastSubmissionDefinitelyUnaccepted { get; init; }

        public DateTime? FirstNegativeAtUtc { get; init; }

        internal long FileBytes { get; init; }

        internal long ReservedBytes { get; init; }
    }

    private sealed record CounterState(Guid Epoch, long Order);

    private sealed record UncertainPublication(Ticket Expected, Ticket? Previous, object? IdentityLease);

    private sealed record Envelope(Ticket Ticket, byte[] Payload);
}
