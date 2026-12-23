using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     Brings a user's saved history up to date when the user is active: it imports the whole library whenever
///     SIMKL reports a change. Nothing is saved until the whole library has been read, so a failure costs a
///     repeat, never data. The instance must be a singleton, because it allows one sync per user at a time.
/// </summary>
public sealed class SimklHistorySyncService : ISimklHistorySyncService, IDisposable
{
    private const string LogSource = "Simkl";
    private const string PlanToWatch = "plantowatch";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FailureWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MissingLoginGrace = TimeSpan.FromDays(30);

    private static readonly SimklType[] ImportOrder = [SimklType.Show, SimklType.Movie, SimklType.Anime];
    private static readonly string[] MovieStatuses = [PlanToWatch, "completed", "dropped"];
    private static readonly string[] SeriesStatuses = [.. MovieStatuses, "watching", "hold"];

    private readonly IOfficialSimklPluginReader _reader;
    private readonly ISimklApiClient _client;
    private readonly ISimklHistoryStore _store;
    private readonly Func<bool> _sourcingEnabled;
    private readonly TimeProvider _time;
    private readonly IPluginLogService _pluginLog;
    private readonly ILogger<SimklHistorySyncService> _logger;
    private readonly ConcurrentDictionary<Guid, UserStatus> _statuses = new();
    private readonly HashSet<Guid> _running = [];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="SimklHistorySyncService"/> class.</summary>
    /// <param name="reader">Reads the user's login.</param>
    /// <param name="client">The SIMKL API.</param>
    /// <param name="store">The saved histories.</param>
    /// <param name="sourcingEnabled">Returns whether SIMKL is switched on right now.</param>
    /// <param name="time">The clock.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger. Never receives a token, a title or an id from the history.</param>
    public SimklHistorySyncService(
        IOfficialSimklPluginReader reader,
        ISimklApiClient client,
        ISimklHistoryStore store,
        Func<bool> sourcingEnabled,
        TimeProvider time,
        IPluginLogService pluginLog,
        ILogger<SimklHistorySyncService> logger)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sourcingEnabled = sourcingEnabled ?? throw new ArgumentNullException(nameof(sourcingEnabled));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public void RequestSync(Guid userId)
    {
        lock (_gate)
        {
            if (_disposed || !_running.Add(userId))
            {
                return;
            }

            // Set before returning, so a caller that asks for the state next sees this sync and not an old failure.
            StatusOf(userId).Importing = true;
            var ct = _shutdown.Token;
            _ = Task.Run(() => RunInBackgroundAsync(userId, ct), CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public SimklUserState GetState(Guid userId)
    {
        if (!_store.TryGet(userId, out var history))
        {
            return SimklUserState.Unavailable;
        }

        var saved = history is not null;
        var status = _statuses.GetValueOrDefault(userId);
        var importing = status is { Importing: true } && !saved;
        var login = _reader.Read(userId, _time.GetUtcNow());
        return login.State switch
        {
            SimklLoginState.Outdated => SimklUserState.SignInAgain,
            SimklLoginState.Missing => saved ? SimklUserState.SignInAgain : SimklUserState.NotLinked,
            SimklLoginState.Expired when !saved => SimklUserState.SignInAgain,
            _ when importing => SimklUserState.Importing,
            SimklLoginState.Usable when !saved => status?.LastFailure switch
            {
                null => SimklUserState.Importing,
                { } failure when failure.IsForAnotherToken(login.AccessToken) => SimklUserState.Importing,
                { Outcome: SimklOutcome.Unauthorized } => SimklUserState.SignInAgain,
                _ => SimklUserState.Unavailable,
            },
            _ => saved ? SimklUserState.Ready : SimklUserState.Unavailable,
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    /// <summary>Checks one user now, if a check is due. Only cancellation is thrown.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>A task that completes when the check is over.</returns>
    internal async Task SyncAsync(Guid userId, CancellationToken ct)
    {
        var status = StatusOf(userId);
        try
        {
            status.Importing = true;
            if (_sourcingEnabled())
            {
                await CheckLoginAndSyncAsync(userId, status, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            ct.ThrowIfCancellationRequested();
            RememberFailure(status, SimklOutcome.Failed, FailureWait);

            // The exception is not logged: its message can quote what was being read.
            Warn($"SIMKL history sync failed: {ex.GetType().Name}.");
        }
        finally
        {
            status.Importing = false;
        }
    }

    private static string Fingerprint(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    // Null when the saved response cannot be used, which makes the next sync a full import.
    private static SimklActivities? ParseActivities(string json)
    {
        try
        {
            return SimklJson.Activities(JsonSerializer.Deserialize<JsonElement>(json));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<long, SimklHistoryItem> ItemsById(SimklHistory? history)
    {
        var items = new Dictionary<long, SimklHistoryItem>();
        foreach (var item in history?.Items ?? [])
        {
            items[item.SimklId] = item;
        }

        return items;
    }

    private static IEnumerable<(SimklType Type, SimklLibraryItem Row)> Rows(SimklLibrary library)
        => library.Movies.Select(row => (SimklType.Movie, row))
            .Concat(library.Shows.Select(row => (SimklType.Show, row)))
            .Concat(library.Anime.Select(row => (SimklType.Anime, row)));

    private static void Merge(
        Dictionary<long, SimklHistoryItem> items,
        SimklLibrary library)
    {
        foreach (var (type, row) in Rows(library))
        {
            var ids = row.Media.Ids;
            items[ids.Simkl] = new SimklHistoryItem(
                ids.Simkl, type, row.AnimeType, row.Status, row.UserRating, row.LastWatchedAt, ids.Tmdb, ids.Tvdb, ids.Imdb, IdsResolved: false);
        }
    }

    private static bool SameItems(IReadOnlyList<SimklHistoryItem> saved, Dictionary<long, SimklHistoryItem> items)
        => saved.Count == items.Count && saved.All(item => items.TryGetValue(item.SimklId, out var current) && current == item);

    private UserStatus StatusOf(Guid userId) => _statuses.GetOrAdd(userId, _ => new UserStatus());

    // A wait that is still running is only ever extended, and keeps its reason.
    private Failure RememberFailure(UserStatus status, SimklOutcome outcome, TimeSpan wait, string? fingerprint = null)
    {
        var now = UtcNow;
        var retryAt = now + wait;
        var failure = status.LastFailure is { } pending && pending.RetryAtUtc > now
            ? pending with { RetryAtUtc = retryAt > pending.RetryAtUtc ? retryAt : pending.RetryAtUtc }
            : new Failure(outcome, retryAt, fingerprint);
        status.LastFailure = failure;
        return failure;
    }

    // False when the disk refused. The wait then keeps a full disk from turning into repeated downloads.
    private async Task<bool> SaveAsync(Guid userId, UserStatus status, SimklHistory history, CancellationToken ct)
    {
        try
        {
            await _store.SaveAsync(userId, history, ct).ConfigureAwait(false);
            status.LastRevision = history.Revision;
            return true;
        }
        catch (Exception ex) when (!ex.IsFatal() && !ct.IsCancellationRequested)
        {
            StorageFailed(status, ex);
            return false;
        }
    }

    private bool Delete(Guid userId, UserStatus status)
    {
        try
        {
            _store.Delete(userId);
            return true;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            StorageFailed(status, ex);
            return false;
        }
    }

    private void StorageFailed(UserStatus status, Exception ex)
    {
        RememberFailure(status, SimklOutcome.Failed, CheckInterval);
        Warn($"A SIMKL history could not be saved or deleted: {ex.GetType().Name}.");
    }

    private async Task RunInBackgroundAsync(Guid userId, CancellationToken ct)
    {
        try
        {
            await SyncAsync(userId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is shutting down; the next check starts over.
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(userId);
            }
        }
    }

    private async Task CheckLoginAndSyncAsync(Guid userId, UserStatus status, CancellationToken ct)
    {
        if (!_store.TryGet(userId, out var history))
        {
            // Syncing now would download everything again and replace a file that may be fine.
            return;
        }

        status.LastRevision = Math.Max(status.LastRevision, history?.Revision ?? 0);
        var login = _reader.Read(userId, _time.GetUtcNow());
        if (login.State == SimklLoginState.Missing)
        {
            await CountDownAsync(userId, status, history, ct).ConfigureAwait(false);
            return;
        }

        if (login is not { State: SimklLoginState.Usable, AccessToken: { } token })
        {
            return;
        }

        var attempt = new Attempt(userId, token, Fingerprint(token), history);
        if (history is { LoginMissingSinceUtc: not null } && !attempt.HasNewToken)
        {
            // Under a new token this waits until the account is confirmed.
            attempt.History = history = history with { LoginMissingSinceUtc = null };
            if (!await SaveAsync(userId, status, history, ct).ConfigureAwait(false))
            {
                return;
            }
        }

        if (status.LastFailure?.IsForAnotherToken(token) == true)
        {
            // The user has signed in again since SIMKL rejected the old token.
            status.LastFailure = null;
        }

        if (!IsDue(attempt, status))
        {
            return;
        }

        if (await RunAsync(attempt, status, ct).ConfigureAwait(false) is { } updated)
        {
            if (await SaveAsync(userId, status, updated, ct).ConfigureAwait(false))
            {
                status.LastFailure = null;
            }

            return;
        }

        // Only a new token can end a rejection, so the same one is not worth trying sooner than usual.
        var rejected = attempt.Problem == SimklOutcome.Unauthorized;
        var minimum = rejected ? CheckInterval : FailureWait;
        var failure = RememberFailure(
            status,
            attempt.Problem ?? SimklOutcome.Failed,
            attempt.RetryAfter > minimum ? attempt.RetryAfter.Value : minimum,
            attempt.Fingerprint);
        Warn(string.Create(
            CultureInfo.InvariantCulture,
            $"SIMKL history sync stopped ({failure.Outcome}); not trying again before {failure.RetryAtUtc:u}."));
        if (attempt.History is { } kept)
        {
            // A rejection is saved as an ordinary check: that waits as long, but gives way to a new token.
            kept = rejected
                ? kept with { LastCheckedAtUtc = UtcNow, RetryAfterUtc = null }
                : kept with { RetryAfterUtc = failure.RetryAtUtc };
            await SaveAsync(userId, status, kept, ct).ConfigureAwait(false);
        }
    }

    private async Task CountDownAsync(Guid userId, UserStatus status, SimklHistory? history, CancellationToken ct)
    {
        if (history is null)
        {
            return;
        }

        if (history.LoginMissingSinceUtc is not { } since)
        {
            await SaveAsync(userId, status, history with { LoginMissingSinceUtc = UtcNow }, ct).ConfigureAwait(false);
        }
        else if (UtcNow - since >= MissingLoginGrace)
        {
            Delete(userId, status);
        }
    }

    // A failure sets its own wait, which only a new token after a rejection ends. Otherwise a new token is checked at once, because it
    // can belong to another account.
    private bool IsDue(Attempt attempt, UserStatus status)
    {
        var now = UtcNow;
        if (status.LastFailure?.RetryAtUtc > now || attempt.History?.RetryAfterUtc > now)
        {
            return false;
        }

        return attempt.History is not { RetryAfterUtc: null } history
            || attempt.HasNewToken
            || now - history.LastCheckedAtUtc >= CheckInterval;
    }

    // Null when a step failed; the attempt then says why.
    private async Task<SimklHistory?> RunAsync(Attempt attempt, UserStatus status, CancellationToken ct)
    {
        if ((attempt.History is null || attempt.HasNewToken)
            && !await ConfirmAccountAsync(attempt, status, ct).ConfigureAwait(false))
        {
            return null;
        }

        // Read before the library and saved with it, so a change made meanwhile is picked up next time.
        if (!attempt.Take(await _client.GetActivitiesAsync(attempt.UserId, attempt.Token, ct).ConfigureAwait(false), out var activities)
            || await ReadItemsAsync(attempt, activities, ct).ConfigureAwait(false) is not { } items)
        {
            return null;
        }

        var history = attempt.History;
        var unchanged = history is not null && SameItems(history.Items, items);
        return new SimklHistory(
            SimklHistory.CurrentVersion,
            attempt.AccountId,
            attempt.Fingerprint,
            activities.Raw.GetRawText(),
            UtcNow,
            RetryAfterUtc: null,
            LoginMissingSinceUtc: null,
            unchanged ? history!.Revision : NextRevision(history, status),
            unchanged ? history!.Items : [.. items.Values]);
    }

    // A new history starts from the clock, so that its revisions differ from those of any history before it, even
    // one this process never saw. Milliseconds fit into a JavaScript number.
    private long NextRevision(SimklHistory? history, UserStatus status)
        => history is not null
            ? history.Revision + 1
            : Math.Max(_time.GetUtcNow().ToUnixTimeMilliseconds(), status.LastRevision + 1);

    private async Task<bool> ConfirmAccountAsync(Attempt attempt, UserStatus status, CancellationToken ct)
    {
        if (!attempt.Take(await _client.GetAccountIdAsync(attempt.UserId, attempt.Token, ct).ConfigureAwait(false), out var accountId))
        {
            return false;
        }

        attempt.AccountId = accountId;
        if (attempt.History is not { } history)
        {
            return true;
        }

        if (history.AccountId == accountId)
        {
            attempt.History = history with { TokenFingerprint = attempt.Fingerprint, LoginMissingSinceUtc = null };
            return true;
        }

        // Someone else's titles must not stay hidden, even if the import that follows fails.
        if (!Delete(attempt.UserId, status))
        {
            return false;
        }

        attempt.History = null;
        return true;
    }

    private async Task<Dictionary<long, SimklHistoryItem>?> ReadItemsAsync(Attempt attempt, SimklActivities activities, CancellationToken ct)
    {
        var saved = attempt.History is { } history ? ParseActivities(history.ActivitiesJson) : null;
        if (saved is not null && saved.All == activities.All)
        {
            return ItemsById(attempt.History);
        }

        return await ImportAsync(attempt, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<long, SimklHistoryItem>?> ImportAsync(Attempt attempt, CancellationToken ct)
    {
        var items = new Dictionary<long, SimklHistoryItem>();
        foreach (var type in ImportOrder)
        {
            var result = await _client.GetLibraryAsync(attempt.UserId, attempt.Token, type, null, ct).ConfigureAwait(false);
            if (result.Outcome != SimklOutcome.TooLarge)
            {
                if (!attempt.Take(result, out var library))
                {
                    return null;
                }

                Merge(items, library);
                continue;
            }

            foreach (var status in type == SimklType.Movie ? MovieStatuses : SeriesStatuses)
            {
                if (!attempt.Take(
                    await _client.GetLibraryAsync(attempt.UserId, attempt.Token, type, status, ct).ConfigureAwait(false),
                    out var part))
                {
                    return null;
                }

                Merge(items, part);
            }
        }

        return items;
    }

    private void Warn(string message) => _pluginLog.LogWarning(LogSource, message, logger: _logger);

    private sealed record Failure(SimklOutcome Outcome, DateTime RetryAtUtc, string? TokenFingerprint)
    {
        // Only a rejection is about the token; every other failure holds for any token.
        public bool IsForAnotherToken(string? token)
            => Outcome == SimklOutcome.Unauthorized && token is not null && TokenFingerprint != Fingerprint(token);
    }

    // What is known about a user since Jellyfin started.
    private sealed class UserStatus
    {
        private volatile bool _importing;
        private volatile Failure? _lastFailure;

        /// <summary>Gets or sets a value indicating whether a sync was accepted and is not over; an import when nothing is saved.</summary>
        public bool Importing
        {
            get => _importing;
            set => _importing = value;
        }

        /// <summary>Gets or sets why the last sync failed; null when it did not.</summary>
        public Failure? LastFailure
        {
            get => _lastFailure;
            set => _lastFailure = value;
        }

        /// <summary>Gets or sets the newest revision seen. Used by the user's running sync only.</summary>
        public long LastRevision { get; set; }
    }

    // One sync of one user. History is what a failure leaves in place.
    private sealed class Attempt(Guid userId, string token, string fingerprint, SimklHistory? history)
    {
        public Guid UserId { get; } = userId;

        public string Token { get; } = token;

        public string Fingerprint { get; } = fingerprint;

        public SimklHistory? History { get; set; } = history;

        public long AccountId { get; set; } = history?.AccountId ?? 0;

        public SimklOutcome? Problem { get; private set; }

        public TimeSpan? RetryAfter { get; private set; }

        public bool HasNewToken => History is not null && History.TokenFingerprint != Fingerprint;

        public bool Take<T>(SimklResult<T> result, [NotNullWhen(true)] out T? data)
        {
            data = result.Data;
            if (result.Outcome == SimklOutcome.Ok && data is not null)
            {
                return true;
            }

            Problem = result.Outcome;
            RetryAfter = result.RetryAfter;
            return false;
        }
    }
}
