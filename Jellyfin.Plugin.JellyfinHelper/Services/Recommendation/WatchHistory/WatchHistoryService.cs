using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Data.Events;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using CompletionBaseline = (System.Guid Epoch, long Sequence);

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

/// <summary>
///     Collects watch history and user profiles from Jellyfin's user data manager.
/// </summary>
public sealed class WatchHistoryService : IWatchHistoryService, IDisposable
{
    /// <summary>The plugin-log category used for all watch-history log entries.</summary>
    private const string LogCategory = "WatchHistory";

    private readonly ILibraryManager _libraryManager;
    private readonly IPluginConfigurationService _configService;
    private readonly ILogger<WatchHistoryService> _logger;
    private readonly IPluginLogService _pluginLog;
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly ILinkedChildrenService? _linkedChildren;
    private readonly ConcurrentDictionary<Guid, MediaTargetSnapshot> _mediaTargets = new();
    private readonly Lock _completionGate = new();
    private readonly ISessionManager? _sessions;
    private readonly string? _completionPath;
    private readonly Dictionary<(Guid User, Guid Item, string Session), DateTime> _activeCompletions = [];
    private CompletionState _completions = new(2, Guid.NewGuid(), 0, DateTime.UnixEpoch, []);
    private PublishedCompletionSnapshot? _publishedCompletionSnapshot;
    private CompletionState? _pendingCompletions;
    private int _pendingCompletionCount;
    private bool _completionCorrupt;
    private bool _completionLoadUnavailable;
    private bool _completionInitialAbsence;
    private long _mediaTargetEpoch;
    private long _policyEpoch;
    private long _libraryEpoch;
    private bool _disposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="WatchHistoryService" /> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="configService">The plugin configuration service.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="userDataManager">The user data manager.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="linkedChildren">Optional authoritative Jellyfin collection membership service.</param>
    public WatchHistoryService(
        ILibraryManager libraryManager,
        IPluginConfigurationService configService,
        IUserManager userManager,
        IUserDataManager userDataManager,
        IPluginLogService pluginLog,
        ILogger<WatchHistoryService> logger,
        ILinkedChildrenService? linkedChildren = null)
        : this(libraryManager, configService, userManager, userDataManager, pluginLog, logger, (linkedChildren, null, null))
    {
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="WatchHistoryService" /> class with an authoritative completion source.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="configService">The plugin configuration service.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="userDataManager">The user data manager.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="completionContext">Collection membership, authenticated native playback source, and bounded completion journal dependencies.</param>
    internal WatchHistoryService(
        ILibraryManager libraryManager,
        IPluginConfigurationService configService,
        IUserManager userManager,
        IUserDataManager userDataManager,
        IPluginLogService pluginLog,
        ILogger<WatchHistoryService> logger,
        (ILinkedChildrenService? LinkedChildren, ISessionManager? SessionManager, string? CompletionPath) completionContext)
    {
        _libraryManager = libraryManager;
        _configService = configService;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _pluginLog = pluginLog;
        _logger = logger;
        _linkedChildren = completionContext.LinkedChildren;
        _sessions = completionContext.SessionManager;
        _completionPath = completionContext.CompletionPath;
        LoadCompletions();
        if (_sessions is not null)
        {
            _sessions.PlaybackStart += OnCompletionPlaybackStart;
            _sessions.PlaybackStopped += OnPlaybackStopped;
        }

        _userDataManager.UserDataSaved += OnUserDataSaved;
        _userManager.OnUserUpdated += OnUserUpdated;
        _libraryManager.ItemAdded += OnLibraryChanged;
        _libraryManager.ItemUpdated += OnLibraryChanged;
        _libraryManager.ItemRemoved += OnLibraryChanged;
    }

    /// <summary>Gets the optional, init-only network-free metadata source configured by the registration factory.</summary>
    internal TitleMetadataCache? TitleMetadataCache { get; init; }

    /// <summary>Gets the current user-policy handoff version without a user or library lookup.</summary>
    internal long PolicyEpoch => Volatile.Read(ref _policyEpoch);

    /// <summary>Gets the physical-library handoff version without an additional inventory query.</summary>
    internal long LibraryEpoch => Volatile.Read(ref _libraryEpoch);

    /// <summary>Gets the shared detector so virtual stubs cannot supply watch-profile or progression evidence.</summary>
    internal VirtualItemDetector? VirtualItems { get; init; }

    /// <summary>Gets or initializes a value indicating whether the registration factory enables authoritative Jellyfin access queries.</summary>
    internal bool UseUserAccessQueries { get; init; }

    /// <summary>Gets or sets the server stop clock; tests inject it without changing persisted event times.</summary>
    internal TimeProvider CompletionClock { get; set; } = TimeProvider.System;

    /// <summary>Gets or sets atomic journal persistence; failed originals remain pending and unavailable.</summary>
    internal Action<string, string> WriteCompletions { get; set; } = (path, text) => AtomicFile.WriteAllText(path, text);

    /// <summary>Gets the bounded capture count; smaller isolated test limits cannot increase production storage.</summary>
    internal int CompletionCapacity { get; init; } = 4096;

    /// <inheritdoc />
    public CompletionBaseline? CaptureCompletionBaseline(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null || user.Id != userId || IsDisabled(user))
        {
            return null;
        }

        lock (_completionGate)
        {
            if (!CompletionAvailable())
            {
                return null;
            }

            var now = CompletionClock.GetUtcNow().UtcDateTime;
            if (now < _completions.HighWaterUtc || !PublishCompletions(_completions with { HighWaterUtc = now }))
            {
                return null;
            }

            return new(_completions.Epoch, _completions.Sequence);
        }
    }

    /// <inheritdoc />
    public CompletionBaseline? GetPublishedCompletionBaseline(Guid userId, DateTime acquiredAtUtc)
    {
        if (userId == Guid.Empty || acquiredAtUtc.Kind != DateTimeKind.Utc || acquiredAtUtc <= DateTime.UnixEpoch
            || Volatile.Read(ref _disposed) || _sessions is null || _completionPath is null)
        {
            return null;
        }

        var snapshot = Volatile.Read(ref _publishedCompletionSnapshot);
        if (snapshot is null || snapshot.PublishedAtUtc > acquiredAtUtc || snapshot.State.HighWaterUtc > acquiredAtUtc
            || CompletionClock.GetUtcNow().UtcDateTime < acquiredAtUtc)
        {
            return null;
        }

        return new(snapshot.State.Epoch, snapshot.State.Sequence);
    }

    /// <inheritdoc />
    public Guid? GetCompletionSourceEpoch()
    {
        lock (_completionGate)
        {
            return PublishedCompletionAvailable() ? _completions.Epoch : null;
        }
    }

    private void OnCompletionPlaybackStart(object? sender, PlaybackProgressEventArgs args)
    {
        if (!TryObserveCompletion(out var observedAt, out var epoch))
        {
            return;
        }

        if (args.Item is not (Movie or Episode) || args.Item.Id == Guid.Empty || string.IsNullOrWhiteSpace(args.PlaySessionId) || args.PlaySessionId.Length > 256)
        {
            return;
        }

        var users = (args.Users ?? []).Select(user => user.Id).Where(id => id != Guid.Empty).Distinct().Take(128)
            .Where(id => _userManager.GetUserById(id) is { } user && user.Id == id && !IsDisabled(user)).ToArray();
        lock (_completionGate)
        {
            if (!PublishedCompletionAvailable() || epoch != (_pendingCompletions ?? _completions).Epoch)
            {
                return;
            }

            if (observedAt > CompletionClock.GetUtcNow().UtcDateTime)
            {
                var state = _pendingCompletions ?? _completions;
                PublishCompletions(state with { ClockFault = true, HighWaterUtc = observedAt > state.HighWaterUtc ? observedAt : state.HighWaterUtc });
                return;
            }

            var expired = _activeCompletions.Where(entry => entry.Value < observedAt.AddDays(-1)).Select(entry => entry.Key).ToHashSet();
            foreach (var key in expired)
            {
                _activeCompletions.Remove(key);
            }

            foreach (var key in users.Select(user => (user, args.Item.Id, args.PlaySessionId)).Where(key => !expired.Contains(key) && (_activeCompletions.Count < 1024 || _activeCompletions.ContainsKey(key))))
            {
                _activeCompletions.TryAdd(key, observedAt);
            }

            if (_activeCompletions.Count == 1024)
            {
                _logger.LogWarning("Native completion start capacity is full; additional starts remain uncertified until a session ends or expires.");
            }
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs args)
    {
        if (!TryObserveCompletion(out var observedAt, out var epoch))
        {
            return;
        }

        var runtime = args.MediaInfo?.RunTimeTicks ?? args.Item?.RunTimeTicks;
        if (args.Item is not (Movie or Episode) || args.Item.Id == Guid.Empty || string.IsNullOrWhiteSpace(args.PlaySessionId) || args.PlaySessionId.Length > 256)
        {
            return;
        }

        var users = (args.Users ?? []).Where(user => user.Id != Guid.Empty).Select(user => user.Id).Distinct()
            .Where(id => _userManager.GetUserById(id) is { } user && user.Id == id && !IsDisabled(user)).Take(128).ToArray();
        lock (_completionGate)
        {
            users = users.Where(user => _activeCompletions.Remove((user, args.Item.Id, args.PlaySessionId), out var startedAt) && startedAt <= observedAt).ToArray();
            if (!PublishedCompletionAvailable())
            {
                return;
            }

            var state = _pendingCompletions ?? _completions;
            if (epoch != state.Epoch || state.Sequence > long.MaxValue - users.Length)
            {
                return;
            }

            if (observedAt > CompletionClock.GetUtcNow().UtcDateTime)
            {
                PublishCompletions(state with { ClockFault = true, HighWaterUtc = observedAt > state.HighWaterUtc ? observedAt : state.HighWaterUtc });
                return;
            }

            if (!PublishOriginalCompletion(args, args.Item.Id, users, observedAt, runtime, state))
            {
                return;
            }
        }

        InvalidateMediaTargets();
    }

    private bool PublishOriginalCompletion(PlaybackStopEventArgs args, Guid itemId, Guid[] users, DateTime observedAt, long? runtime, CompletionState state)
    {
        if (users.Length == 0 || !args.PlayedToCompletion || args.PlaybackPositionTicks is not > 0 || runtime is not > 0
            || (!string.IsNullOrWhiteSpace(args.MediaSourceId) && (!Guid.TryParse(args.MediaSourceId, out var version) || version != itemId) && args.MediaInfo?.RunTimeTicks is not > 0)
            || (double)args.PlaybackPositionTicks.Value / runtime.Value < .9)
        {
            return false;
        }

        var capacity = Math.Clamp(CompletionCapacity, 1, 4096);
        if (_pendingCompletionCount > capacity - users.Length)
        {
            // Saturated originals cannot silently certify a request that crossed an incomplete capture window.
            PublishCompletions(state with { ClockFault = true });
            return false;
        }

        var entries = state.Entries.ToDictionary(entry => (entry.User, entry.Item));
        var sequence = state.Sequence;
        foreach (var user in users)
        {
            var completion = new CompletionRecord(user, itemId, observedAt, ++sequence, state.Epoch);
            if (!entries.TryGetValue((user, itemId), out var previous) || previous.CompletedAtUtc <= observedAt)
            {
                entries[(user, itemId)] = completion;
            }
        }

        var retained = entries.Values.OrderByDescending(entry => entry.Epoch == state.Epoch).ThenByDescending(entry => entry.Sequence).Take(capacity).ToArray();
        _pendingCompletionCount += users.Length;
        PublishCompletions(new(2, state.Epoch, sequence, observedAt > state.HighWaterUtc ? observedAt : state.HighWaterUtc, retained));
        return true;
    }

    private bool CompletionAvailable()
    {
        if (_completionLoadUnavailable || _completionInitialAbsence)
        {
            LoadCompletions();
        }

        if (_disposed || _completionCorrupt || _completionLoadUnavailable || _sessions is null || _completionPath is null)
        {
            return false;
        }

        var now = CompletionClock.GetUtcNow().UtcDateTime;
        var state = _pendingCompletions ?? _completions;
        if (now < state.HighWaterUtc)
        {
            if (!state.ClockFault)
            {
                PublishCompletions(state with { ClockFault = true });
            }

            return false;
        }

        if (_pendingCompletions is not null && !PublishCompletions(_pendingCompletions))
        {
            return false;
        }

        // Old timestamps survive as exclusions, but cannot prove order against predictions made during rollback.
        return !_completions.ClockFault || PublishCompletions(_completions with { Epoch = Guid.NewGuid(), Sequence = 0, ClockFault = false, HighWaterUtc = now });
    }

    private bool PublishedCompletionAvailable()
    {
        if (CompletionAvailable())
        {
            return true;
        }

        // Failure to publish a new stop must not erase older, already durable preference evidence.
        return !_disposed && !_completionCorrupt && !_completionLoadUnavailable && _sessions is not null && _completionPath is not null
            && !_completions.ClockFault && _pendingCompletions?.ClockFault != true
            && CompletionClock.GetUtcNow().UtcDateTime >= _completions.HighWaterUtc
            && (_pendingCompletions is null || CompletionClock.GetUtcNow().UtcDateTime >= _pendingCompletions.HighWaterUtc);
    }

    private bool PublishCompletions(CompletionState state)
    {
        // A request cannot borrow proof from an in-flight or failed native publication.
        Volatile.Write(ref _publishedCompletionSnapshot, null);
        try
        {
            WriteCompletions(_completionPath!, JsonSerializer.Serialize(state, JsonDefaults.Options));
            _completions = state;
            _pendingCompletions = null;
            _pendingCompletionCount = 0;
            _completionInitialAbsence = false;
            PublishCompletionSnapshot(state);
            return true;
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            _pendingCompletions = state;
            LogCompletionUnavailable(persistence: true);
            return false;
        }
    }

    private void PublishCompletionSnapshot(CompletionState state)
    {
        var publishedAt = CompletionClock.GetUtcNow().UtcDateTime;
        Volatile.Write(ref _publishedCompletionSnapshot, state.ClockFault || publishedAt < state.HighWaterUtc ? null : new(state, publishedAt));
    }

    private void LoadCompletions()
    {
        if (_completionPath is null)
        {
            return;
        }

        Volatile.Write(ref _publishedCompletionSnapshot, null);
        try
        {
            using var stream = File.OpenRead(_completionPath);
            if (stream.Length > 2 * 1024 * 1024)
            {
                throw new InvalidDataException("Completion journal exceeds its bound.");
            }

            var state = JsonSerializer.Deserialize<CompletionState>(stream, JsonDefaults.Options);
            if (!IsValidCompletionState(state))
            {
                throw new InvalidDataException("Completion journal lacks valid source proof.");
            }

            _completions = state!;
            _completionLoadUnavailable = false;
            _completionInitialAbsence = false;
            PublishCompletionSnapshot(_completions);
        }
        catch (FileNotFoundException)
        {
            // Cold absence is provisional until the first publication checks for an intact restored original.
            if (!_completionLoadUnavailable || _completionInitialAbsence)
            {
                _completionInitialAbsence = true;
                _completionLoadUnavailable = false;
            }
        }
        catch (DirectoryNotFoundException)
        {
            _completionInitialAbsence |= !_completionLoadUnavailable;
            _completionLoadUnavailable = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _completionInitialAbsence = false;
            _completionLoadUnavailable = true;
            LogCompletionUnavailable(persistence: false);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            _completionCorrupt = true;
            LogCompletionUnavailable(persistence: false);
        }
    }

    private static bool IsValidCompletionState(CompletionState? state)
        => state is not null && state.Version == 2 && state.Epoch != Guid.Empty && state.Sequence >= 0
            && state.Entries is not null && state.Entries.Length <= 4096 && state.HighWaterUtc.Kind == DateTimeKind.Utc
            && state.Entries.All(entry => IsValidCompletionRecord(entry, state))
            && state.Entries.Select(entry => (entry.User, entry.Item)).Distinct().Count() == state.Entries.Length;

    private static bool IsValidCompletionRecord(CompletionRecord? entry, CompletionState state)
        => entry is not null && entry.User != Guid.Empty && entry.Item != Guid.Empty && entry.Sequence > 0 && entry.Epoch != Guid.Empty
            && (entry.Epoch != state.Epoch || entry.Sequence <= state.Sequence) && entry.CompletedAtUtc.Kind == DateTimeKind.Utc
            && entry.CompletedAtUtc > DateTime.UnixEpoch && entry.CompletedAtUtc <= state.HighWaterUtc;

    private void LogCompletionUnavailable(bool persistence)
    {
        // Completion exceptions can contain private media paths; only the failed operation is logged.
        if (persistence)
        {
            _logger.LogWarning("Confirmed completion persistence is unavailable; chronology remains uncertified.");
        }
        else
        {
            _logger.LogWarning("Confirmed completion journal is unavailable; existing evidence was preserved.");
        }
    }

    private bool TryObserveCompletion(out DateTime observedAt, out Guid epoch)
    {
        lock (_completionGate)
        {
            observedAt = CompletionClock.GetUtcNow().UtcDateTime;
            epoch = Guid.Empty;
            var state = _pendingCompletions ?? _completions;
            if (observedAt < state.HighWaterUtc)
            {
                if (!_disposed && !_completionCorrupt && !_completionLoadUnavailable && _completionPath is not null && _sessions is not null)
                {
                    PublishCompletions(state with { ClockFault = true });
                }

                return false;
            }

            if (!PublishedCompletionAvailable())
            {
                return false;
            }

            epoch = (_pendingCompletions ?? _completions).Epoch;
            return true;
        }
    }

    private void ApplyCompletions(UserWatchProfile profile)
    {
        lock (_completionGate)
        {
            if (!PublishedCompletionAvailable() || CompletionClock.GetUtcNow().UtcDateTime < _completions.HighWaterUtc)
            {
                return;
            }

            var completions = _completions.Entries.Where(entry => entry.User == profile.UserId).ToDictionary(entry => entry.Item);
            foreach (var row in profile.WatchedItems)
            {
                if (!completions.TryGetValue(row.ItemId, out var completion))
                {
                    continue;
                }

                row.ConfirmedCompletedAtUtc = completion.CompletedAtUtc;
                if (completion.Epoch == _completions.Epoch)
                {
                    row.CompletionEpoch = completion.Epoch;
                    row.CompletionSequence = completion.Sequence;
                }
            }
        }
    }

    /// <inheritdoc />
    public UserWatchProfile? GetUserWatchProfile(Guid userId)
    {
        var epoch = Volatile.Read(ref _mediaTargetEpoch);
        var excluded = _configService.GetConfiguration().ExcludedLibraries;
        var user = _userManager.GetUserById(userId);
        if (user is null || IsDisabled(user))
        {
            return null;
        }

        return BuildProfile(user, librarySnapshot: new(excluded, epoch));
    }

    /// <inheritdoc />
    public (bool Available, int? MaximumRating) GetUserParentalPolicy(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        return user is null || IsDisabled(user) ? (false, null) : (true, user.MaxParentalRatingScore);
    }

    /// <inheritdoc />
    public IReadOnlySet<Guid>? GetCurrentAccessibleItemIds(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        return user is null || IsDisabled(user) ? null : LibraryUserAccess.GetAllowedIds(_libraryManager, user);
    }

    /// <inheritdoc />
    public double? GetCurrentMediaTarget(Guid userId)
    {
        var epoch = Volatile.Read(ref _mediaTargetEpoch);
        if (_disposed || !_mediaTargets.TryGetValue(userId, out var snapshot) || snapshot.Epoch != epoch || snapshot.Day != DateOnly.FromDateTime(DateTime.UtcNow))
        {
            return null;
        }

        var policy = GetUserParentalPolicy(userId);
        return policy.Available && policy.MaximumRating == snapshot.MaximumRating
            && _configService.GetConfiguration().ExcludedLibraries == snapshot.ExcludedLibraries
            && Volatile.Read(ref _mediaTargetEpoch) == epoch
                ? snapshot.Share
                : null;
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs args) => InvalidateMediaTargets();

    private void OnUserUpdated(object? sender, GenericEventArgs<Jellyfin.Database.Implementations.Entities.User> args)
    {
        Interlocked.Increment(ref _policyEpoch);
        InvalidateMediaTargets();
    }

    private void OnLibraryChanged(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is not MediaBrowser.Controller.Playlists.Playlist && args.Item is Movie or Episode or Series or Folder)
        {
            Interlocked.Increment(ref _libraryEpoch);
            InvalidateMediaTargets();
        }
    }

    private void InvalidateMediaTargets()
    {
        Interlocked.Increment(ref _mediaTargetEpoch);
        _mediaTargets.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_completionGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Volatile.Write(ref _publishedCompletionSnapshot, null);
            _activeCompletions.Clear();
        }

        if (_sessions is not null)
        {
            _sessions.PlaybackStart -= OnCompletionPlaybackStart;
            _sessions.PlaybackStopped -= OnPlaybackStopped;
        }

        Interlocked.Increment(ref _policyEpoch);
        Interlocked.Increment(ref _libraryEpoch);
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        _userManager.OnUserUpdated -= OnUserUpdated;
        _libraryManager.ItemAdded -= OnLibraryChanged;
        _libraryManager.ItemUpdated -= OnLibraryChanged;
        _libraryManager.ItemRemoved -= OnLibraryChanged;
        InvalidateMediaTargets();
    }

    /// <inheritdoc />
    public Collection<UserWatchProfile> GetAllUserWatchProfiles()
    {
        var mediaEpochAtLoad = Volatile.Read(ref _mediaTargetEpoch);
        var roster = _userManager.GetUsers() ?? throw new InvalidOperationException("The live user roster is unavailable; empty recommendation history cannot be inferred.");
        var users = roster.Where(static user => !IsDisabled(user)).ToList();

        _pluginLog.LogInfo(
            LogCategory,
            $"Starting watch profile collection for {users.Count} users...",
            _logger);

        // Load library items once for all users (performance: avoids redundant DB queries).
        // The library scope is resolved a single time here and threaded into each loader so the
        // excluded-library filter never re-reads virtual folders per query.
        var excludedAtLoad = _configService.GetConfiguration().ExcludedLibraries;
        var scope = ResolveLibraryScope(excludedAtLoad);
        var allItems = LoadAllVideoItems(scope);
        var allSeries = LoadAllSeriesItems(scope);

        // The seriesId -> genres map is identical for every user in the batch, so build it once here
        // rather than rebuilding it inside BuildProfile on each iteration.
        var seriesGenresById = BuildSeriesGenresLookup(allSeries);
        var seriesTmdbById = BuildSeriesTmdbLookup(allSeries);
        var collectionIds = LoadCollectionIds(allItems);

        var profiles = new Collection<UserWatchProfile>();
        foreach (var user in users)
        {
            try
            {
                profiles.Add(BuildProfile(user, allItems, allSeries, seriesGenresById, seriesTmdbById, collectionIds, new(excludedAtLoad, mediaEpochAtLoad)));
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                _pluginLog.LogWarning(
                    LogCategory,
                    $"Failed to build a watch profile (HResult: {ex.HResult}).",
                    null,
                    _logger);
            }
        }

        _pluginLog.LogInfo(
            LogCategory,
            $"Finished watch profile collection: {profiles.Count} profiles built.",
            _logger);

        return profiles;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<Guid> GetAllUserIds()
    {
        var users = _userManager.GetUsers() ?? throw new InvalidOperationException("The live user roster is unavailable; account deletion cannot be inferred.");
        return users.Where(static user => !IsDisabled(user)).Select(static user => user.Id).ToArray();
    }

    /// <summary>
    ///     Returns true when the Jellyfin user is disabled. Disabled users are treated as if they do not
    ///     exist: no watch profile, no recommendations, and no influence on the shared model.
    /// </summary>
    /// <param name="user">The Jellyfin user entity.</param>
    /// <returns><c>true</c> when the user carries the IsDisabled permission.</returns>
    private static bool IsDisabled(Jellyfin.Database.Implementations.Entities.User user) =>
        user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled);

    /// <summary>
    ///     Loads all video items from the library (movies, episodes, etc.).
    ///     Called once and shared across all user profile builds.
    /// </summary>
    /// <returns>A list of all non-folder video items under the allowed roots.</returns>
    internal List<BaseItem> LoadAllVideoItems()
    {
        return LoadAllVideoItems(ResolveLibraryScope());
    }

    /// <summary>
    ///     Loads all series items from the library.
    ///     Called once and shared across all user profile builds for series-level favorite detection.
    /// </summary>
    /// <returns>A list of all series items under the allowed roots.</returns>
    internal List<BaseItem> LoadAllSeriesItems()
    {
        return LoadAllSeriesItems(ResolveLibraryScope());
    }

    // Loads non-folder video items and applies the pre-resolved excluded-library filter. The batch
    // profile path resolves the scope once and passes it here to avoid re-reading virtual folders.
    private List<BaseItem> LoadAllVideoItems(LibraryRootScope? scope)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            MediaTypes = [MediaType.Video],
            IsFolder = false
        });

        return FilterToAllowedLibraries(items, scope);
    }

    // Loads series items and applies the pre-resolved excluded-library filter. See LoadAllVideoItems.
    private List<BaseItem> LoadAllSeriesItems(LibraryRootScope? scope)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Series],
            IsFolder = true
        });

        return FilterToAllowedLibraries(items, scope);
    }

    /// <summary>
    ///     Builds a seriesId to genres map from the loaded series items so a watched episode can inherit
    ///     its parent series' genres. Only series that actually have genres are stored.
    /// </summary>
    /// <param name="allSeries">All series items loaded from the library.</param>
    /// <returns>A map from series id to its genre list.</returns>
    private static Dictionary<Guid, IReadOnlyList<string>> BuildSeriesGenresLookup(IReadOnlyList<BaseItem> allSeries)
    {
        var lookup = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var series in allSeries.Where(static s => s.Genres is { Length: > 0 }))
        {
            lookup[series.Id] = series.Genres;
        }

        return lookup;
    }

    /// <summary>
    ///     Builds a seriesId to TMDb-id map from the loaded series items so a watched episode can be
    ///     attributed to its parent series' TMDb id. Only series carrying a positive TMDb id are stored.
    /// </summary>
    /// <param name="allSeries">All series items loaded from the library.</param>
    /// <returns>A map from series id to its TMDb id.</returns>
    private static Dictionary<Guid, int> BuildSeriesTmdbLookup(IReadOnlyList<BaseItem> allSeries)
    {
        var lookup = new Dictionary<Guid, int>();
        foreach (var series in allSeries)
        {
            if (TmdbLibraryMapper.TryGetTmdbId(series, out var tmdbId))
            {
                lookup[series.Id] = tmdbId;
            }
        }

        return lookup;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<Guid, int> GetSeriesEpisodeCounts()
    {
        var allEpisodes = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            IsFolder = false
        });

        return CountPlayableEpisodesPerSeries(FilterToAllowedLibraries(allEpisodes, ResolveLibraryScope()));
    }

    // Resolves the allowed/excluded library scope for a profile-collection run, or null when no
    // library is excluded. Resolved once and threaded into the loaders so the excluded-library
    // filter never re-reads virtual folders per query. Mirrors the engine's per-run resolution to
    // keep training and scoring on the same item set (train/serve parity).
    private LibraryRootScope? ResolveLibraryScope()
        => ResolveLibraryScope(_configService.GetConfiguration().ExcludedLibraries);

    private LibraryRootScope? ResolveLibraryScope(string excludedLibraries)
    {
        var excluded = CleanupConfigHelper.ParseCommaSeparated(excludedLibraries);
        return excluded.Count == 0
            ? null
            : LibraryPathResolver.GetLibraryRootScope(_libraryManager, excluded);
    }

    // Drops items that live in a library the user chose to exclude from recommendations. A null
    // scope disables only the root filter; virtual stubs remain ineligible. Applied identically
    // here and in the candidate engine to keep training and
    // scoring on the same item set (train/serve parity).
    private List<BaseItem> FilterToAllowedLibraries(
        IReadOnlyList<BaseItem> items,
        LibraryRootScope? scope)
    {
        var kept = items.GroupBy(item => item.Id).Select(group => group.Last()).Where(item => !item.IsVirtualItem && VirtualItems?.IsVirtual(item) != true
            && (scope is null || LibraryPathResolver.IsAllowed(item.Path, scope))).ToList();

        // Items with an empty path are dropped by the boundary check because they cannot be placed
        // under any root. That is correct, but surface the count so an operator can tell "excluded by
        // library filter" apart from "silently missing metadata" when a profile looks sparse.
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
    ///     Collapses a flat episode list into a per-series playable-episode count.
    /// </summary>
    /// <param name="episodes">The flat episode list.</param>
    /// <returns>A map of series ID to playable-episode count.</returns>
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
    ///     Builds a complete watch profile for a single user using pre-loaded library items.
    /// </summary>
    /// <param name="user">The Jellyfin user entity.</param>
    /// <param name="allItems">Pre-loaded video items from the library (null to query on demand).</param>
    /// <param name="allSeries">Pre-loaded series items for favorite detection (null to query on demand).</param>
    /// <param name="seriesGenresById">Pre-built seriesId to genres map (null to build on demand). Shared across users in the batch path so it is built once, not per user.</param>
    /// <param name="seriesTmdbById">Pre-built seriesId to TMDb-id map (null to build on demand). Shared across users in the batch path so it is built once, not per user.</param>
    /// <param name="collectionIds">Pre-resolved collection identities shared by the batch; null performs the single-profile lookup on demand.</param>
    /// <param name="librarySnapshot">The configuration and invalidation epoch of supplied library data, for safe aggregate publication.</param>
    /// <returns>A populated watch profile for the user.</returns>
    internal UserWatchProfile BuildProfile(
        Jellyfin.Database.Implementations.Entities.User user,
        IReadOnlyList<BaseItem>? allItems = null,
        IReadOnlyList<BaseItem>? allSeries = null,
        Dictionary<Guid, IReadOnlyList<string>>? seriesGenresById = null,
        Dictionary<Guid, int>? seriesTmdbById = null,
        Dictionary<Guid, int>? collectionIds = null,
        ProfileLibrarySnapshot? librarySnapshot = null)
    {
        var mediaEpoch = librarySnapshot?.Epoch ?? Volatile.Read(ref _mediaTargetEpoch);
        var mediaExcluded = librarySnapshot?.ExcludedLibraries ?? _configService.GetConfiguration().ExcludedLibraries;
        var profile = new UserWatchProfile
        {
            UserId = user.Id,
            UserName = user.Username,
            LastSessionActivityDate = user.LastActivityDate,
            MaxParentalRating = user.MaxParentalRatingScore
        };

        // Use pre-loaded items or query on demand (single-user path). On demand, resolve the library
        // scope once so the excluded-library filter still applies without re-reading virtual folders
        // for each of the two loads below.
        LibraryRootScope? onDemandScope = null;
        if (allItems is null || allSeries is null)
        {
            onDemandScope = ResolveLibraryScope(mediaExcluded);
        }

        allItems ??= LoadAllVideoItems(onDemandScope);

        // Series are loaded up front (not just for the favorite pass below) because episodes in Jellyfin
        // usually carry no genres of their own: the genre lives on the Series entity. Build a seriesId to
        // genres map once so a watched episode can inherit its series' genres, otherwise every episode-based
        // genre signal (engagement, SeriesAffinity) is systematically empty.
        allSeries ??= LoadAllSeriesItems(onDemandScope);
        if (UseUserAccessQueries)
        {
            var allowed = LibraryUserAccess.GetAllowedIds(_libraryManager, user);
            allowed.IntersectWith(allItems.Concat(allSeries).Select(item => item.Id));
            profile.AccessibleItemIds = allowed;
            allItems = allItems.Where(item => allowed.Contains(item.Id)).ToArray();
            allSeries = allSeries.Where(item => allowed.Contains(item.Id)).ToArray();
            seriesGenresById = BuildSeriesGenresLookup(allSeries);
            seriesTmdbById = BuildSeriesTmdbLookup(allSeries);
        }

        seriesGenresById ??= BuildSeriesGenresLookup(allSeries);
        seriesTmdbById ??= BuildSeriesTmdbLookup(allSeries);
        // Preserve the original dictionary-assignment semantics when a library query repeats an ID.
        var uniqueSeries = allSeries.GroupBy(series => series.Id).Select(group => group.Last()).ToArray();
        var metadata = new WatchedMetadata(
            seriesGenresById,
            seriesTmdbById,
            uniqueSeries.ToDictionary(series => series.Id, series => (IReadOnlyList<string>)(series.Studios?.ToArray() ?? [])),
            uniqueSeries.ToDictionary(series => series.Id, series => (IReadOnlyList<string>)(series.Tags?.ToArray() ?? [])),
            uniqueSeries.ToDictionary(series => series.Id, series => (ContentAffinityResolver.ResolveSeriesStatus(series), ContentAffinityResolver.ResolveSeriesEndDate(series))),
            collectionIds ?? LoadCollectionIds(allItems))
        {
            OfficialRatings = uniqueSeries.ToDictionary(series => series.Id, series => (string?)series.OfficialRating),
            SeriesItems = uniqueSeries.ToDictionary(series => series.Id),
            TvdbIds = uniqueSeries.ToDictionary(series => series.Id, TitleProviderIdentity.Tvdb),
            ImdbIds = uniqueSeries.ToDictionary(series => series.Id, TitleProviderIdentity.Imdb)
        };

        var ratingSum = 0.0;
        var ratingCount = 0;
        var watchedSeriesIds = new HashSet<Guid>();

        // Pre-fetch user data for every video item in one batch call (Jellyfin 12+ API).
        var itemUserDataLookup = TryLoadUserDataBatch(user, allItems);
        var playbackSnapshots = new Dictionary<Guid, UserItemData?>();

        foreach (var item in allItems)
        {
            var userData = GetPlaybackSnapshot(playbackSnapshots, itemUserDataLookup, item, user);
            if (userData is null)
            {
                continue;
            }

            // Only include items with some interaction (played, partially watched, or favorited)
            if (!IsIncludedInHistory(userData))
            {
                continue;
            }

            AccumulateWatchedItem(profile, item, userData, watchedSeriesIds, metadata, ref ratingSum, ref ratingCount);
        }

        // Check series-level favorites: users can favorite an entire series in Jellyfin (the heart button on the series page).

        // Second batch call for the (usually much smaller) series list.
        var seriesUserDataLookup = TryLoadUserDataBatch(user, allSeries);

        foreach (var series in allSeries)
        {
            var seriesUserData = LookupUserData(seriesUserDataLookup, series, user);
            if (seriesUserData is not null && seriesUserData.IsFavorite)
            {
                AccumulateFavoriteSeries(profile, series, seriesUserData, ResolveSeriesCredits(series.Id, metadata));
            }
            else if (seriesUserData?.Rating is > 0 && double.IsFinite(seriesUserData.Rating.Value))
            {
                AccumulateWatchedItem(profile, series, seriesUserData, watchedSeriesIds, metadata, ref ratingSum, ref ratingCount);
            }
        }

        // Build audio + subtitle language profiles in a single pass over allItems. Previously these were two separate methods each iterating allItems and calling GetUserData per item, causing 2× the UserData lookups.
        BuildLanguageProfiles(profile, allItems, playbackSnapshots);

        // Build people (actors/directors) profile from BaseItem.People metadata
        BuildPeopleProfile(profile);

        profile.WatchedSeriesCount = watchedSeriesIds.Count;
        profile.AverageCommunityRating = ratingCount > 0 ? Math.Round(ratingSum / ratingCount, 1) : 0;

        _pluginLog.LogDebug(
            LogCategory,
            $"Watch profile: {profile.WatchedMovieCount} movies, " +
            $"{profile.WatchedEpisodeCount} episodes, {profile.WatchedSeriesCount} series, " +
            $"{profile.FavoriteCount} favorites",
            _logger);

        CaptureMediaTarget(profile, mediaEpoch, mediaExcluded);
        ApplyCompletions(profile);

        return profile;
    }

    private void CaptureMediaTarget(UserWatchProfile profile, long epoch, string excluded)
    {
        if (!_disposed && epoch == Volatile.Read(ref _mediaTargetEpoch) && excluded == _configService.GetConfiguration().ExcludedLibraries)
        {
            _mediaTargets[profile.UserId] = new(MediaTypeBalance.TargetSeriesShare(profile), epoch, DateOnly.FromDateTime(DateTime.UtcNow), profile.MaxParentalRating, excluded);
        }
    }

    private static bool IsIncludedInHistory(UserItemData data)
        => data.Played || data.PlaybackPositionTicks > 0 || data.IsFavorite || (data.Rating is > 0 && double.IsFinite(data.Rating.Value));

    private UserItemData? GetPlaybackSnapshot(
        Dictionary<Guid, UserItemData?> snapshots,
        IReadOnlyDictionary<Guid, UserItemData>? lookup,
        BaseItem item,
        Jellyfin.Database.Implementations.Entities.User user)
    {
        if (snapshots.TryGetValue(item.Id, out var snapshot))
        {
            return snapshot;
        }

        var loaded = LookupUserData(lookup, item, user);
        snapshot = loaded is null ? null : DetachPlaybackData(loaded);
        snapshots.Add(item.Id, snapshot);
        return snapshot;
    }

    private static UserItemData DetachPlaybackData(UserItemData data) => new()
    {
        Key = data.Key,
        Played = data.Played,
        PlayCount = data.PlayCount,
        PlaybackPositionTicks = data.PlaybackPositionTicks,
        IsFavorite = data.IsFavorite,
        Rating = data.Rating,
        LastPlayedDate = data.LastPlayedDate,
        AudioStreamIndex = data.AudioStreamIndex,
        SubtitleStreamIndex = data.SubtitleStreamIndex
    };

    private Dictionary<Guid, int> LoadCollectionIds(IReadOnlyList<BaseItem> items)
    {
        if (!items.Any(ContentAffinityResolver.NeedsCollectionEvidence))
        {
            return [];
        }

        try
        {
            var collections = (_libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.BoxSet], Recursive = true }) ?? []).OfType<BoxSet>();
            return CollectionMembershipResolver.CollectionIds(items, collections, _linkedChildren is null ? null : id => _linkedChildren.GetLinkedChildrenIds(id, (int)LinkedChildType.Manual));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogDebug(LogCategory, "Missing or ambiguous collection IDs remain unconfirmed; collection evidence is unavailable.", _logger);
            return [];
        }
    }

    /// <summary>
    ///     Builds a WatchedItemInfo for an interacted library item and folds its statistics (watch counts, runtime, genres, favorites, ratings, last activity) into the profile.
    /// </summary>
    /// <param name="profile">The user profile being populated.</param>
    /// <param name="item">The library item the user interacted with.</param>
    /// <param name="userData">The user data for the item.</param>
    /// <param name="watchedSeriesIds">Accumulator of distinct watched series IDs.</param>
    /// <param name="metadata">Shared parent metadata and corroborated collection identities.</param>
    /// <param name="ratingSum">Running community-rating sum (updated in place).</param>
    /// <param name="ratingCount">Running community-rating count (updated in place).</param>
    private void AccumulateWatchedItem(
        UserWatchProfile profile,
        BaseItem item,
        UserItemData userData,
        HashSet<Guid> watchedSeriesIds,
        WatchedMetadata metadata,
        ref double ratingSum,
        ref int ratingCount)
    {
        // Billed cast/directors for this item, cached as aligned name/weight lists so the training path can compute BillingWeightedPeople with the same shared helper the live path uses (closes the organic/aggregated-series train/serve gap that previously hardcoded 0.0).
        var itemPeople = ResolveWatchedItemPeople(item);

        var (billedNames, billedWeights) = SimilarityComputer.ExtractBilledPeople(itemPeople);
        var ownCredits = CreditMetadataCapture.Native(item, itemPeople, DateTime.UtcNow);

        Guid? seriesId = null;
        if (item is Episode ep)
        {
            seriesId = ep.SeriesId != Guid.Empty ? ep.SeriesId : null;
        }

        // Episodes usually carry no genres of their own; the genre lives on the Series entity. Fall back to
        // the parent series' genres so episode-based genre signals (engagement, SeriesAffinity) are not empty.
        // Copy rather than share the series' list so a later mutation of one item's genres cannot bleed into
        // every other episode of the same series that inherited the same reference.
        var genres = WatchedGenres(item, seriesId, metadata.Genres);

        // For episodes, attribute the watch to the parent series' TMDb id (episodes rarely carry a
        // useful id of their own), so a duplicate series entry of a partially watched show is excluded.
        var seriesTmdbId = seriesId.HasValue && metadata.TmdbIds.TryGetValue(seriesId.Value, out var resolvedSeriesTmdb)
            ? resolvedSeriesTmdb
            : 0;
        var ownStudios = item.Studios?.ToArray() ?? [];
        var ownTags = item.Tags?.ToArray() ?? [];
        var parentStudios = ParentValues(seriesId, metadata.Studios);
        var parentTags = ParentValues(seriesId, metadata.Tags);
        var seriesCredits = seriesId.HasValue ? ResolveSeriesCredits(seriesId.Value, metadata) : null;
        var lifecycle = seriesId.HasValue && metadata.Lifecycle.TryGetValue(seriesId.Value, out var parentLifecycle)
            ? parentLifecycle
            : (Status: ContentAffinityResolver.ResolveSeriesStatus(item), EndDate: ContentAffinityResolver.ResolveSeriesEndDate(item));
        var officialRating = seriesId is { } ratedSeries && metadata.OfficialRatings.TryGetValue(ratedSeries, out var parentRating)
            ? parentRating
            : item.OfficialRating;

        var numeric = CaptureWatchedNumericMetadata(item, seriesId, metadata);
        var watchedItem = new WatchedItemInfo
        {
            ItemId = item.Id,
            Name = item.Name ?? string.Empty,
            ItemType = item.GetType().Name,
            PlayCount = userData.PlayCount,
            LastPlayedDate = userData.LastPlayedDate,
            PlaybackPositionTicks = userData.PlaybackPositionTicks,
            RuntimeTicks = item.RunTimeTicks ?? 0,
            Played = userData.Played,
            IsFavorite = userData.IsFavorite,
            UserRating = userData.Rating,
            CommunityRating = item.CommunityRating,
            ScoringMetadata = numeric,
            OfficialRating = officialRating,
            Genres = genres,
            LocalGenres = genres.ToArray(),
            Year = numeric.Year,
            SeriesId = seriesId,
            TmdbId = TmdbLibraryMapper.TryGetTmdbId(item, out var itemTmdbId) ? itemTmdbId : 0,
            SeriesTmdbId = seriesTmdbId,
            DateCreated = item.DateCreated,
            PrimaryImageTag = null,
            PeopleNames = billedNames,
            PeopleWeights = billedWeights,
            Credits = ownCredits,
            SeriesCredits = seriesCredits,

            // Content-affinity source fields.
            TmdbCollectionName = ContentAffinityResolver.ResolveTmdbCollectionName(item),
            TmdbCollectionId = metadata.CollectionIds.GetValueOrDefault(item.Id, ContentAffinityResolver.ResolveTmdbCollectionId(item)),
            Studios = MergeOwnAndParent(ownStudios, parentStudios),
            Tags = MergeOwnAndParent(ownTags, parentTags),
            OwnStudios = ownStudios,
            OwnTags = ownTags,
            SeriesStudios = parentStudios,
            SeriesTags = parentTags,
            ProductionCountries = ownCredits.ProductionCountries is { IsDefault: false, Length: > 0 } ownCountries
                ? ownCountries.ToArray()
                : seriesCredits?.ProductionCountries?.ToArray() ?? [],
            InheritedTags = ContentAffinityResolver.ResolveInheritedTags(item),
            SeriesStatus = lifecycle.Status,
            EndDate = lifecycle.EndDate,
            WriterNames = ownCredits.People(writers: true).Concat(seriesCredits?.People(writers: true) ?? [])
                .Select(person => person.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };

        if (item is Episode && seriesCredits is not null)
        {
            var combinedBilling = seriesCredits.People().ToArray();
            watchedItem.PeopleNames = combinedBilling.Select(person => person.Name).ToArray();
            watchedItem.PeopleWeights = combinedBilling.Select(person => person.BillingWeight).ToArray();
        }

        watchedItem.TitleMetadata = CachedWatchedTitleMetadata(item, watchedItem, metadata);
        watchedItem.ScoringMetadata = numeric.WithSupplement(watchedItem.TitleMetadata);
        watchedItem.Year = watchedItem.ScoringMetadata.ObservedYear(numeric.AcquiredAtUtc);
        watchedItem.CommunityRating = watchedItem.ScoringMetadata.ObservedCommunityRating(numeric.AcquiredAtUtc);
        if (item is not Episode)
        {
            watchedItem.Credits = CreditMetadataCapture.WithAvailableTitleMetadata(item, ownCredits, watchedItem.TitleMetadata);
            var supplied = watchedItem.Credits.People().ToArray();
            watchedItem.PeopleNames = supplied.Select(person => person.Name).ToArray();
            watchedItem.PeopleWeights = supplied.Select(person => person.BillingWeight).ToArray();
            watchedItem.WriterNames = watchedItem.Credits.People(writers: true).Select(person => person.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            watchedItem.ProductionCountries = watchedItem.Credits.ProductionCountries?.ToArray() ?? [];
        }

        ApplyCachedGenres(watchedItem);
        profile.WatchedItems.Add(watchedItem);

        AccumulateWatchedItemStatistics(profile, item, userData, watchedSeriesIds, watchedItem.Genres, ref ratingSum, ref ratingCount);
    }

    private static TitleScoringMetadataSnapshot CaptureWatchedNumericMetadata(BaseItem item, Guid? seriesId, WatchedMetadata metadata)
    {
        var acquired = DateTime.UtcNow;
        if (item is not Episode)
        {
            return TitleScoringMetadataSnapshot.Capture(item, acquired);
        }

        var parent = seriesId.GetValueOrDefault();
        return parent != Guid.Empty && metadata.SeriesItems.TryGetValue(parent, out var series)
            ? TitleScoringMetadataSnapshot.Capture(series, acquired)
            : new TitleScoringMetadataSnapshot { SourceItemId = parent, IsSeries = true, AcquiredAtUtc = acquired, RecencyReferenceAtUtc = acquired };
    }

    private TitleMetadataSnapshot? CachedWatchedTitleMetadata(BaseItem item, WatchedItemInfo row, WatchedMetadata metadata)
    {
        if (item is Episode && !row.SeriesId.HasValue)
        {
            return null;
        }

        var seriesId = row.SeriesId;
        var titleId = seriesId.HasValue ? row.SeriesTmdbId : row.TmdbId;
        var titleType = seriesId.HasValue || item is Series ? "tv" : "movie";
        var tvdbId = seriesId.HasValue ? metadata.TvdbIds.GetValueOrDefault(seriesId.Value) : TitleProviderIdentity.Tvdb(item);
        var imdbId = seriesId.HasValue ? metadata.ImdbIds.GetValueOrDefault(seriesId.Value) : TitleProviderIdentity.Imdb(item);
        return TitleMetadataCache?.Get(_configService.GetConfiguration(), titleId, titleType, tvdbId, imdbId);
    }

    private static void ApplyCachedGenres(WatchedItemInfo row)
    {
        row.LocalGenres ??= row.Genres.ToArray();
        if (row.Genres.Count == 0 && row.TitleMetadata?.GenreIds is { } genreIds)
        {
            row.Genres = GenreNormalizer.Set(TmdbGenreMap.ToJellyfinGenres(genreIds)).ToArray();
        }

        if (row.Genres.Count == 0 && row.TitleMetadata?.SourceGenres is { } sourceGenres)
        {
            row.Genres = GenreNormalizer.Set(sourceGenres).ToArray();
        }
    }

    private static IReadOnlyList<string> WatchedGenres(BaseItem item, Guid? seriesId, Dictionary<Guid, IReadOnlyList<string>> lookup)
    {
        var genres = item.Genres ?? [];
        return genres.Length == 0 && seriesId.HasValue && lookup.TryGetValue(seriesId.Value, out var inherited)
            ? new List<string>(inherited)
            : genres;
    }

    private static IReadOnlyList<string>? ParentValues(Guid? seriesId, Dictionary<Guid, IReadOnlyList<string>> lookup)
        => seriesId.HasValue && lookup.TryGetValue(seriesId.Value, out var values) ? values : null;

    private static string[] MergeOwnAndParent(string[] own, IReadOnlyList<string>? parent)
        => parent is { Count: > 0 } ? own.Concat(parent).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : own;

    /// <summary>
    ///     Resolves the billed cast/directors for a watched item, returning null for episodes (people are aggregated at series level, never per episode) and swallowing non-fatal lookup failures.
    /// </summary>
    /// <param name="item">The library item to resolve people for.</param>
    /// <returns>The item's people, or <c>null</c> when the item is an episode or lookup fails.</returns>
    private IReadOnlyList<PersonInfo>? ResolveWatchedItemPeople(BaseItem item)
    {
        if (item is Episode)
        {
            return null;
        }

        try
        {
            return _libraryManager.GetPeople(item);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            return null;
        }
    }

    private CreditMetadataSnapshot? ResolveSeriesCredits(Guid id, WatchedMetadata metadata)
    {
        if (metadata.SeriesCreditSnapshots.TryGetValue(id, out var existing))
        {
            return existing;
        }

        if (!metadata.SeriesItems.TryGetValue(id, out var series))
        {
            return null;
        }

        var provider = TitleMetadataCache?.Get(_configService.GetConfiguration(), metadata.TmdbIds.GetValueOrDefault(id), "tv", metadata.TvdbIds.GetValueOrDefault(id), metadata.ImdbIds.GetValueOrDefault(id));
        var snapshot = CreditMetadataCapture.WithAvailableTitleMetadata(series, CreditMetadataCapture.Native(series, ResolveWatchedItemPeople(series), DateTime.UtcNow), provider);
        metadata.SeriesCreditSnapshots[id] = snapshot;
        return snapshot;
    }

    /// <summary>
    ///     Folds a watched item's statistics (played counts, runtime, genres, favorites, community rating, last activity) into the profile.
    /// </summary>
    /// <param name="profile">The user profile being populated.</param>
    /// <param name="item">The library item the user interacted with.</param>
    /// <param name="userData">The user data for the item.</param>
    /// <param name="watchedSeriesIds">Accumulator of distinct watched series IDs.</param>
    /// <param name="genres">The item's effective genres (episode genres, or inherited series genres when the episode has none).</param>
    /// <param name="ratingSum">Running community-rating sum (updated in place).</param>
    /// <param name="ratingCount">Running community-rating count (updated in place).</param>
    private static void AccumulateWatchedItemStatistics(
        UserWatchProfile profile,
        BaseItem item,
        UserItemData userData,
        HashSet<Guid> watchedSeriesIds,
        IReadOnlyList<string> genres,
        ref double ratingSum,
        ref int ratingCount)
    {
        AccumulatePlaybackStatistics(profile, item, userData, watchedSeriesIds);

        // Track genre distribution
        if (userData.Played || userData.PlaybackPositionTicks > 0 || userData.IsFavorite || userData.Rating is > 5)
        {
            AccumulateGenreDistribution(profile, genres);
        }

        if (userData.IsFavorite)
        {
            profile.FavoriteCount++;
        }

        if (item.CommunityRating.HasValue && (userData.Played || userData.PlayCount > 0 || userData.PlaybackPositionTicks > 0 || userData.IsFavorite))
        {
            ratingSum += item.CommunityRating.Value;
            ratingCount++;
        }

        if (userData.LastPlayedDate.HasValue && (!profile.LastActivityDate.HasValue || userData.LastPlayedDate > profile.LastActivityDate))
        {
            profile.LastActivityDate = userData.LastPlayedDate;
        }
    }

    private static void AccumulatePlaybackStatistics(UserWatchProfile profile, BaseItem item, UserItemData userData, HashSet<Guid> watchedSeriesIds)
    {
        if (userData.Played)
        {
            if (item is Movie)
            {
                profile.WatchedMovieCount++;
            }
            else if (item is Episode episode)
            {
                profile.WatchedEpisodeCount++;
                if (episode.SeriesId != Guid.Empty)
                {
                    watchedSeriesIds.Add(episode.SeriesId);
                }
            }

            // Add runtime to total watch time
            if (item is Movie or Episode && item.RunTimeTicks.HasValue)
            {
                profile.TotalWatchTimeTicks += item.RunTimeTicks.Value;
            }
        }
    }

    /// <summary>
    ///     Records a favorited series into the profile: adds it to FavoriteSeriesIds, appends a synthetic WatchedItemInfo so its metadata influences preference vectors, and folds its genres into the distribution.
    /// </summary>
    /// <param name="profile">The user profile being populated.</param>
    /// <param name="series">The favorited series item.</param>
    /// <param name="seriesUserData">The user data for the series (already known favorite).</param>
    /// <param name="credits">The same once-per-parent detached credit observation used by its episodes.</param>
    private void AccumulateFavoriteSeries(
        UserWatchProfile profile,
        BaseItem series,
        UserItemData seriesUserData,
        CreditMetadataSnapshot? credits)
    {
        profile.FavoriteSeriesIds.Add(series.Id);
        profile.FavoriteCount++;

        // Create a synthetic WatchedItemInfo so that the series' genres, year, and community rating flow into PreferenceBuilder.BuildGenrePreferenceVector() with the FavoriteGenreBoostFactor (3×).
        var billed = credits?.People().ToArray() ?? [];
        var favBilledNames = billed.Select(person => person.Name).ToArray();
        var favBilledWeights = billed.Select(person => person.BillingWeight).ToArray();

        // Seed the series' own TMDb id so a duplicate library entry of this show (a second copy
        // with a different Jellyfin Guid) is excluded by the provider-id fallback, matching how a
        // watched series contributes its key in BuildWatchedTmdbKeys. Both fields carry the same id
        // because the favorite IS the series, not an episode of one.
        var favoriteSeriesTmdbId = TmdbLibraryMapper.TryGetTmdbId(series, out var resolvedTmdbId) ? resolvedTmdbId : 0;

        var acquired = DateTime.UtcNow;
        var favorite = new WatchedItemInfo
        {
            ItemId = series.Id,
            Name = series.Name ?? string.Empty,
            ItemType = nameof(Series),
            PlayCount = 0,
            LastPlayedDate = null,
            PlaybackPositionTicks = 0,
            RuntimeTicks = 0,
            Played = false,
            IsFavorite = true,
            UserRating = seriesUserData.Rating,
            CommunityRating = series.CommunityRating,
            OfficialRating = series.OfficialRating,
            TitleMetadata = TitleMetadataCache?.Get(_configService.GetConfiguration(), favoriteSeriesTmdbId, "tv", TitleProviderIdentity.Tvdb(series), TitleProviderIdentity.Imdb(series)),
            Genres = series.Genres ?? [],
            Year = series.ProductionYear,
            SeriesId = null, // This IS the series itself, not an episode
            TmdbId = favoriteSeriesTmdbId,
            SeriesTmdbId = favoriteSeriesTmdbId,
            DateCreated = series.DateCreated,
            PrimaryImageTag = null,
            PeopleNames = favBilledNames,
            PeopleWeights = favBilledWeights,
            Credits = credits,
            ScoringMetadata = TitleScoringMetadataSnapshot.Capture(series, acquired),

            // Content-affinity source fields for the favorited series, using the same shared resolvers as the primary loop so a favorited series contributes franchise/country/ inherited-tag/writer/completability preference signal identically to a watched item.
            TmdbCollectionName = ContentAffinityResolver.ResolveTmdbCollectionName(series),
            Studios = series.Studios?.ToArray() ?? [],
            Tags = series.Tags?.ToArray() ?? [],
            OwnStudios = series.Studios?.ToArray() ?? [],
            OwnTags = series.Tags?.ToArray() ?? [],
            ProductionCountries = credits?.ProductionCountries?.ToArray() ?? [],
            InheritedTags = ContentAffinityResolver.ResolveInheritedTags(series),
            SeriesStatus = ContentAffinityResolver.ResolveSeriesStatus(series),
            EndDate = ContentAffinityResolver.ResolveSeriesEndDate(series),
            WriterNames = credits?.People(writers: true).Select(person => person.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? []
        };
        ApplyCachedGenres(favorite);
        favorite.ScoringMetadata = favorite.ScoringMetadata.WithSupplement(favorite.TitleMetadata);
        favorite.Year = favorite.ScoringMetadata.ObservedYear(acquired);
        favorite.CommunityRating = favorite.ScoringMetadata.ObservedCommunityRating(acquired);
        profile.WatchedItems.Add(favorite);

        // Also accumulate genre distribution for series-level favorites
        AccumulateGenreDistribution(profile, favorite.Genres);
    }

    /// <summary>
    ///     Folds an item's genres into the profile's genre distribution, skipping null/whitespace entries.
    /// </summary>
    /// <param name="profile">The user profile being populated.</param>
    /// <param name="genres">The item's genres, or <c>null</c>.</param>
    private static void AccumulateGenreDistribution(UserWatchProfile profile, IReadOnlyList<string>? genres)
    {
        if (genres is not null)
        {
            foreach (var genre in genres.Where(genre => !string.IsNullOrWhiteSpace(genre)))
            {
                profile.GenreDistribution.TryGetValue(genre, out var count);
                profile.GenreDistribution[genre] = count + 1;
            }
        }
    }

    /// <summary>
    ///     Builds both the audio language and subtitle language preference profiles in a single pass over allItems.
    /// </summary>
    /// <param name="profile">The user profile to populate with language data.</param>
    /// <param name="allItems">Pre-loaded video items from the library.</param>
    /// <param name="playbackSnapshots">The same detached per-item playback data used to create each watch row.</param>
    private static void BuildLanguageProfiles(
        UserWatchProfile profile,
        IReadOnlyList<BaseItem> allItems,
        Dictionary<Guid, UserItemData?> playbackSnapshots)
    {
        var rowsById = profile.WatchedItems.ToLookup(row => row.ItemId);
        foreach (var item in allItems)
        {
            if (!playbackSnapshots.TryGetValue(item.Id, out var userData) || userData is null || !rowsById.Contains(item.Id))
            {
                continue;
            }

            // Get all media streams once for both audio and subtitle analysis
            List<MediaStream>? allStreams;
            try
            {
                allStreams = item.GetMediaStreams()?.ToList();
            }
            catch (OperationCanceledException)
            {
                // Cancellation is a stop signal - propagate instead of skipping items silently.
                // Same contract as BatchFallbackHelper enforces for the batch call sites above.
                throw;
            }
            catch (Exception ex) when (!ex.IsFatal())
            {
                // Graceful: skip items where stream lookup fails (e.g. corrupted metadata)
                continue;
            }

            foreach (var row in rowsById[item.Id])
            {
                PlaybackLanguageEvidence.Capture(row, userData, allStreams);
                if (row.HasPlaybackActivity())
                {
                    PlaybackLanguageEvidence.Accumulate(profile, row);
                }
            }
        }
    }

    /// <summary>
    ///     Builds the user's people (actors/directors) preference profile by analyzing BaseItem.People metadata for each watched or favorited item.
    /// </summary>
    /// <param name="profile">The user profile to populate with people data.</param>
    private static void BuildPeopleProfile(UserWatchProfile profile)
    {
        foreach (var title in profile.WatchedItems.Where(HasMeaningfulInteraction)
            .GroupBy(row => row.SeriesId.GetValueOrDefault() != Guid.Empty ? row.SeriesId!.Value : row.ItemId))
        {
            var names = title.SelectMany(row => CreditPreferenceProfile.Resolve(row)?.People() ?? [])
                .GroupBy(person => person.Name, StringComparer.OrdinalIgnoreCase).Select(group => group.MaxBy(person => person.BillingWeight)!)
                .OrderByDescending(person => person.BillingWeight).GroupBy(person => person.Kind)
                .SelectMany(group => group.Take(5)).Select(person => person.Name).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)
            {
                profile.PeopleProfile[name] = profile.PeopleProfile.GetValueOrDefault(name) + 1;
            }
        }
    }

    /// <summary>
    ///     Determines whether a watched item represents a meaningful interaction: played, favorited, or partially-watched with at least 15% progress.
    /// </summary>
    /// <param name="watchedItem">The watched item to test.</param>
    /// <returns><c>true</c> when the item should contribute to the people profile.</returns>
    private static bool HasMeaningfulInteraction(WatchedItemInfo watchedItem)
    {
        if (watchedItem.Played || watchedItem.IsFavorite)
        {
            return true;
        }

        return watchedItem.PlaybackPositionTicks > 0
            && watchedItem.RuntimeTicks > 0
            && (double)watchedItem.PlaybackPositionTicks / watchedItem.RuntimeTicks >= 0.15;
    }

    /// <summary>
    ///     Normalizes language tags to ISO 639-1 (2-letter) for consistent cross-item comparison.
    ///     Identity resolution lives in LanguageIdentity (codes, names in any author locale,
    ///     UI locale exonyms), so training and inference collapse spelling variants alike.
    ///     Unresolvable tags pass through lowercased, preserving the previous contract.
    /// </summary>
    /// <param name="language">The raw language tag from the media stream metadata.</param>
    /// <returns>A normalized 2-letter language code, the lowercased tag when unresolvable, or null if the input is invalid.</returns>
    internal static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        return LanguageIdentity.GetIso6391Code(language) ?? language.Trim().ToLowerInvariant();
    }

    /// <summary>
    ///     Fetches user data for many items in one shot via the Jellyfin 12+ IUserDataManager.GetUserDataBatch call.
    /// </summary>
    private IReadOnlyDictionary<Guid, UserItemData>? TryLoadUserDataBatch(
        Jellyfin.Database.Implementations.Entities.User user,
        IReadOnlyList<BaseItem> items)
    {
        if (items.Count == 0)
        {
            return new Dictionary<Guid, UserItemData>();
        }

        return BatchFallbackHelper.TryRunBatch<IReadOnlyDictionary<Guid, UserItemData>?>(
            // Dictionary implements IReadOnlyDictionary; a null result still triggers per-item fallback.
            batchCall: () => _userDataManager.GetUserDataBatch(items, user),
            fallbackValue: null,
            onFailure: ex => _pluginLog.LogWarning(
                LogCategory,
                $"Batch user-data load failed (HResult: {ex.HResult}); falling back to per-item lookup.",
                null,
                _logger));
    }

    /// <summary>
    ///     Looks up user data for a single item, preferring the pre-fetched batch dictionary but falling back to a per-item GetUserData call when the batch was not available for this user (batch returned null due to an exception upstream) or lacks this item (partial batch).
    /// </summary>
    /// <param name="lookup">The batch lookup, or <c>null</c> if the batch failed.</param>
    /// <param name="item">The item whose user data to fetch.</param>
    /// <param name="user">The Jellyfin user (used only for the fallback path).</param>
    /// <returns>The user's data for the item, or <c>null</c> when unavailable.</returns>
    private UserItemData? LookupUserData(
        IReadOnlyDictionary<Guid, UserItemData>? lookup,
        BaseItem item,
        Jellyfin.Database.Implementations.Entities.User user)
    {
        // A partial batch drops single items silently without this: a present map
        // missing one key falls back to the per-item call instead of losing the interaction.
        if (lookup is not null && lookup.TryGetValue(item.Id, out var found))
        {
            return found;
        }

        return _userDataManager.GetUserData(user, item);
    }

    /// <summary>Captures the library configuration and invalidation epoch before loading profile sources.</summary>
    /// <param name="ExcludedLibraries">The library exclusions at acquisition.</param>
    /// <param name="Epoch">The source-invalidation epoch at acquisition.</param>
    internal readonly record struct ProfileLibrarySnapshot(string ExcludedLibraries, long Epoch);

    /// <summary>Detached metadata shared by all watched items in one profile build.</summary>
    /// <param name="Genres">Parent-series genres.</param>
    /// <param name="TmdbIds">Parent-series provider title identities.</param>
    /// <param name="Studios">Parent-series studio snapshots, including known empty values.</param>
    /// <param name="Tags">Parent-series tag snapshots, including known empty values.</param>
    /// <param name="Lifecycle">Parent-series status and end date.</param>
    /// <param name="CollectionIds">Corroborated movie collection identities.</param>
    private sealed record WatchedMetadata(
        Dictionary<Guid, IReadOnlyList<string>> Genres,
        Dictionary<Guid, int> TmdbIds,
        Dictionary<Guid, IReadOnlyList<string>> Studios,
        Dictionary<Guid, IReadOnlyList<string>> Tags,
        Dictionary<Guid, (string? Status, DateTime? EndDate)> Lifecycle,
        Dictionary<Guid, int> CollectionIds)
    {
        /// <summary>Gets allowed loaded parent items; no per-episode lookup may escape this scope.</summary>
        public Dictionary<Guid, BaseItem> SeriesItems { get; init; } = [];

        /// <summary>Gets once-per-parent immutable credit captures shared by episodes and a favorite row.</summary>
        public Dictionary<Guid, CreditMetadataSnapshot> SeriesCreditSnapshots { get; } = [];

        /// <summary>Gets detached parent certification metadata without another library query.</summary>
        public Dictionary<Guid, string?> OfficialRatings { get; init; } = [];

        /// <summary>Gets optional TVDB identities detached from each parent series.</summary>
        public Dictionary<Guid, int> TvdbIds { get; init; } = [];

        /// <summary>Gets optional IMDb links detached from each parent series.</summary>
        public Dictionary<Guid, string?> ImdbIds { get; init; } = [];
    }

    private sealed record MediaTargetSnapshot(double? Share, long Epoch, DateOnly Day, int? MaximumRating, string ExcludedLibraries);

    private sealed record CompletionRecord(Guid User, Guid Item, DateTime CompletedAtUtc, long Sequence, Guid Epoch);

    private sealed record CompletionState(int Version, Guid Epoch, long Sequence, DateTime HighWaterUtc, CompletionRecord[] Entries, bool ClockFault = false);

    private sealed record PublishedCompletionSnapshot(CompletionState State, DateTime PublishedAtUtc);
}
