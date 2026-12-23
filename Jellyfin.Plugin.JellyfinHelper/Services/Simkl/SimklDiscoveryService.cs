using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     Builds both SIMKL lists in the background, one build per user and list at a time, and keeps them in memory
///     only. While a newer list is being built, or cannot be, the earlier one stays visible and is marked deferred.
/// </summary>
public sealed class SimklDiscoveryService : ISimklDiscoveryService, IDisposable
{
    private const string LogSource = "Simkl";
    private const string Tv = "tv";
    private const int PersonalPerMediaType = 20;
    private const int TrendingLimit = 40;
    private const int MaximumDetails = 2048;

    private static readonly TimeSpan ResultLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan TrendingLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan DetailLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan FailureWait = TimeSpan.FromMinutes(5);

    // For answers that can change without SIMKL: no watch profile yet, feedback locked, Seerr down, everything owned.
    private static readonly TimeSpan ShortWait = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan PosterWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PosterTimeout = TimeSpan.FromMilliseconds(SeerrDiscoveryService.MetadataEnrichmentTimeoutMs);

    // A request waits this long for its first list, as for Trakt; the build goes on without it.
    private static readonly TimeSpan CallerWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);

    // The order in which the trending files take turns.
    private static readonly SimklType[] TrendingTypes = [SimklType.Movie, SimklType.Show, SimklType.Anime];

    private readonly IOfficialSimklPluginReader _reader;
    private readonly ISimklApiClient _client;
    private readonly ISimklHistoryStore _histories;
    private readonly ISeerrDiscoveryService _discovery;
    private readonly TimeProvider _time;
    private readonly IPluginLogService _pluginLog;
    private readonly ILogger<SimklDiscoveryService> _logger;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _stopping;

    // Guards the lists, the trending pool, its refresh and _disposed.
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, UserList> _personal = [];
    private readonly Dictionary<Guid, UserList> _trending = [];

    // Touched only by the one running refresh.
    private readonly Dictionary<SimklType, TrendingFile> _files = [];

    // Touched only while holding _detailGate.
    private readonly SemaphoreSlim _detailGate = new(1, 1);
    private readonly Dictionary<(SimklType Type, long SimklId), Detail> _details = [];

    private TrendingPool? _pool;
    private DateTime _poolDueAtUtc;
    private Task? _poolRefresh;
    private bool _disposed;
    private bool _filesChanged;
    private DateTime _detailsPausedUntilUtc;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SimklDiscoveryService"/> class.
    /// </summary>
    /// <param name="reader">Tells whether the official SIMKL plugin is installed.</param>
    /// <param name="client">The SIMKL client.</param>
    /// <param name="histories">The saved histories.</param>
    /// <param name="discovery">Filters and scores the titles.</param>
    /// <param name="time">The clock.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger. Never receives a title.</param>
    public SimklDiscoveryService(
        IOfficialSimklPluginReader reader,
        ISimklApiClient client,
        ISimklHistoryStore histories,
        ISeerrDiscoveryService discovery,
        TimeProvider time,
        IPluginLogService pluginLog,
        ILogger<SimklDiscoveryService> logger)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _histories = histories ?? throw new ArgumentNullException(nameof(histories));
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _stopping = _shutdown.Token;
    }

    /// <summary>Gets the source of the live configuration.</summary>
    internal Func<PluginConfiguration?> Configuration { get; init; } = () => Plugin.Instance?.Configuration;

    /// <summary>Gets the shared cache that learns the ids and genres SIMKL sends.</summary>
    internal TitleMetadataCache? MetadataCache { get; init; }

    /// <summary>Gets for how many users each kind of list is kept.</summary>
    internal int MaximumUsers { get; init; } = 512;

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public async Task<DiscoveryResult?> GetPersonalAsync(Guid userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsActive())
        {
            return null;
        }

        if (!_histories.TryGet(userId, out var history))
        {
            return Deferred(userId);
        }

        if (!Counts(history))
        {
            lock (_gate)
            {
                _personal.Remove(userId);
            }

            return null;
        }

        var request = new ListRequest(
            userId,
            history!.AccountId,
            new ListVersion(history.Revision),
            token => BuildPersonalAsync(userId, history, token),
            () => _histories.TryGet(userId, out var latest) && Counts(latest) && latest!.AccountId == history.AccountId);
        return await ReadAsync(_personal, request, UtcNow + CallerWait, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DiscoveryResult?> GetTrendingAsync(Guid userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsActive())
        {
            return null;
        }

        var deadline = UtcNow + CallerWait;
        var refresh = StartTrendingRefresh(onlyWhenDue: true);
        var pool = CurrentPool();
        if (pool is null)
        {
            await WaitAsync(refresh, deadline, ct).ConfigureAwait(false);
            pool = CurrentPool();
        }

        if (!IsActive())
        {
            return null;
        }

        if (pool is null)
        {
            return Deferred(userId);
        }

        // Watched titles are left out while the list is built, so a changed history needs a new one.
        var history = _histories.TryGet(userId, out var saved) && Counts(saved) ? saved : null;
        var version = new ListVersion(history?.Revision ?? 0, pool.Version);
        var request = new ListRequest(userId, 0, version, token => BuildTrendingAsync(userId, pool, history, token), () => true);
        return await ReadAsync(_trending, request, deadline, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RefreshTrendingAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsActive() && StartTrendingRefresh(onlyWhenDue: false) is { } refresh)
        {
            await refresh.WaitAsync(ct).ConfigureAwait(false);
        }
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
        _detailGate.Dispose();
    }

    private static DiscoveryResult Deferred(Guid userId)
        => new() { UserId = userId, GeneratedAt = DateTime.UnixEpoch, RefreshDeferred = true };

    private static TimeSpan Longest(TimeSpan first, TimeSpan? second) => second > first ? second.Value : first;

    // SIMKL lists the seasons of an anime separately, all with the TMDb id of the show. An anime movie's TMDb id may
    // belong to another title, so that title wins when both are listed.
    private static List<Title> Distinct(IEnumerable<Title> titles)
    {
        var places = new Dictionary<(int TmdbId, string MediaType), int>();
        var result = new List<Title>();
        foreach (var title in titles)
        {
            var key = (title.Candidate.TmdbId, title.Candidate.MediaType);
            if (places.TryAdd(key, result.Count))
            {
                result.Add(title);
            }
            else if (result[places[key]].Candidate.RequiredImdbId is not null && title.Candidate.RequiredImdbId is null)
            {
                result[places[key]] = title;
            }
        }

        return result;
    }

    // Posters loaded under the other certificate policy must not be shown.
    private static DiscoveryResult ForPosterPolicy(DiscoveryResult result, bool skipCertificateValidation)
    {
        if (result.ActualPosterSkipCertificateValidation == skipCertificateValidation
            || result.Recommendations.TrueForAll(card => string.IsNullOrEmpty(card.PosterPath)))
        {
            return result;
        }

        var stripped = result.Clone();
        stripped.ActualPosterSkipCertificateValidation = null;
        stripped.Recommendations.ForEach(card => card.PosterPath = null);
        return stripped;
    }

    private bool IsActive() => Configuration() is { SimklSourcingEnabled: true } && _reader.IsPresent();

    private bool Counts(SimklHistory? history) => history is not null && !SimklHistoryStore.IsAbandoned(history, UtcNow);

    private TrendingPool? CurrentPool()
    {
        lock (_gate)
        {
            return _pool;
        }
    }

    private async Task WaitAsync(Task? work, DateTime deadlineUtc, CancellationToken ct)
    {
        if (work is null)
        {
            return;
        }

        try
        {
            var left = deadlineUtc - UtcNow;
            await work.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The work goes on in the background; a later request finds its result.
        }
    }

    private async Task<DiscoveryResult?> ReadAsync(Dictionary<Guid, UserList> lists, ListRequest request, DateTime deadlineUtc, CancellationToken ct)
    {
        UserList list;
        ListState state;
        Task? build;
        lock (_gate)
        {
            list = ListOf(lists, request);
            StartBuildIfDue(list, request);
            state = list.StateFor(request.Version);
            build = list.Build;
        }

        if (state.Result is null && build is not null)
        {
            await WaitAsync(build, deadlineUtc, ct).ConfigureAwait(false);
            lock (_gate)
            {
                state = list.StateFor(request.Version);
            }
        }

        var result = state.Result is null ? null : await WithPostersAsync(list, request.UserId, state.Result, ct).ConfigureAwait(false);

        // Waiting takes time: SIMKL may have been switched off, or the user may have changed accounts.
        if (!IsActive())
        {
            return null;
        }

        if (!request.IsStillAllowed())
        {
            return Deferred(request.UserId);
        }

        if (result is null)
        {
            return state.Deferred ? Deferred(request.UserId) : null;
        }

        var visible = _discovery.FilterConsumedItems(request.UserId, result);
        visible.RefreshDeferred |= state.Deferred;
        return visible;
    }

    // Callers hold _gate.
    private UserList ListOf(Dictionary<Guid, UserList> lists, ListRequest request)
    {
        if (lists.TryGetValue(request.UserId, out var list) && list.Owner == request.Owner)
        {
            return list;
        }

        // A list of another account is dropped with everything in it. If it is still being built, nobody sees it.
        lists.Remove(request.UserId);
        if (lists.Count >= MaximumUsers)
        {
            lists.Remove(lists.MinBy(entry => entry.Value.ChangedAtUtc).Key);
        }

        list = new UserList(request.Owner) { ChangedAtUtc = UtcNow };
        lists[request.UserId] = list;
        return list;
    }

    // Callers hold _gate.
    private void StartBuildIfDue(UserList list, ListRequest request)
    {
        var now = UtcNow;
        if (!_disposed && list.Build is null && now >= list.RetryAtUtc && (list.Version != request.Version || now >= list.DueAtUtc))
        {
            list.Build = Task.Run(() => RunBuildAsync(list, request), CancellationToken.None);
        }
    }

    private async Task RunBuildAsync(UserList list, ListRequest request)
    {
        BuildOutcome outcome;
        try
        {
            using var timeout = new CancellationTokenSource(BuildTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _stopping);
            outcome = await request.Build(linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (_stopping.IsCancellationRequested && !ex.IsFatal())
        {
            outcome = BuildOutcome.Failed(FailureWait);
        }
        catch (ProviderDeferredException ex)
        {
            outcome = BuildOutcome.Failed(ex.RetryAfter);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // The exception is not logged: its message can quote a title.
            Warn($"A SIMKL list could not be built: {ex.GetType().Name}.");
            outcome = BuildOutcome.Failed(FailureWait);
        }

        lock (_gate)
        {
            list.Finish(outcome, request.Version, UtcNow);
        }
    }

    private async Task<BuildOutcome> BuildPersonalAsync(Guid userId, SimklHistory history, CancellationToken ct)
    {
        var seeds = SimklSuggestionBuilder.PickSeeds(history.Items);
        if (seeds.Count == 0)
        {
            return BuildOutcome.Answered(null, ResultLifetime);
        }

        var found = new List<(SimklHistoryItem Seed, IReadOnlyList<SimklRecommendation> Suggestions)>();
        var acquiredAtUtc = UtcNow;
        TimeSpan? pause = null;
        foreach (var seed in seeds)
        {
            var detail = await GetDetailAsync(seed, ct).ConfigureAwait(false);
            if (!IsActive())
            {
                return BuildOutcome.Failed(TimeSpan.Zero);
            }

            if (detail.Suggestions is { } suggestions)
            {
                found.Add((seed, suggestions));
                acquiredAtUtc = detail.AcquiredAtUtc < acquiredAtUtc ? detail.AcquiredAtUtc : acquiredAtUtc;
            }

            // Later seeds can still be answered from memory, so a pause does not end the loop.
            pause ??= detail.Pause;
        }

        if (found.Count == 0)
        {
            Warn("SIMKL sent no suggestions; the previous list is kept.");
            return BuildOutcome.Failed(Longest(FailureWait, pause));
        }

        var hidden = HiddenIds(history);
        var titles = Distinct(SimklSuggestionBuilder.Rank(found, UtcNow)
            .Where(title => !hidden.Contains(title.Media.Ids.Simkl))
            .Select(title => Title.Create(title.Media.Ids.Simkl, SimklMapper.Map(title, acquiredAtUtc)))
            .OfType<Title>());

        // Every title is checked before the cut, so owned titles do not take the places of available ones.
        if (await AvailableAsync(userId, titles, ct).ConfigureAwait(false) is not { } available)
        {
            return BuildOutcome.Failed(ShortWait);
        }

        var shows = available.Where(candidate => candidate.MediaType == Tv).Take(PersonalPerMediaType).ToArray();
        var movies = available.Where(candidate => candidate.MediaType != Tv).Take(PersonalPerMediaType).ToArray();
        var chosen = available.Count > 0 && available[0].MediaType == Tv
            ? SimklSuggestionBuilder.Interleave(shows, movies)
            : SimklSuggestionBuilder.Interleave(movies, shows);
        SetOrder(chosen, PredictionOrigin.SimklPersonal);

        // A list that SIMKL's limit cut short is completed as soon as the limit is over.
        var lifetime = pause is { } wait && wait < ResultLifetime ? wait : ResultLifetime;
        return await ScoreAsync(userId, chosen, lifetime, ct).ConfigureAwait(false);
    }

    private async Task<BuildOutcome> BuildTrendingAsync(Guid userId, TrendingPool pool, SimklHistory? history, CancellationToken ct)
    {
        IReadOnlyList<Title> titles = pool.Titles;
        if (history is not null)
        {
            var hidden = HiddenIds(history);
            titles = [.. titles.Where(title => !hidden.Contains(title.SimklId))];
        }

        return await AvailableAsync(userId, titles, ct).ConfigureAwait(false) is { } available
            ? await ScoreAsync(userId, [.. available.Take(TrendingLimit)], ResultLifetime, ct).ConfigureAwait(false)
            : BuildOutcome.Failed(ShortWait);
    }

    private static HashSet<long> HiddenIds(SimklHistory history)
        => [.. history.Items.Where(SimklWatchedSet.IsHidden).Select(item => item.SimklId)];

    private static void SetOrder(List<ExternalDiscoveryCandidate> candidates, PredictionOrigin origin)
    {
        for (var rank = 0; rank < candidates.Count; rank++)
        {
            candidates[rank].SourceRank = rank;
            candidates[rank].PredictionOrigin = origin;
        }
    }

    // Null when it is not known right now what the user can be offered.
    private async Task<List<ExternalDiscoveryCandidate>?> AvailableAsync(Guid userId, IReadOnlyList<Title> titles, CancellationToken ct)
    {
        var candidates = titles.Select(title => title.Candidate).ToList();
        var unavailable = await _discovery.GetUnavailableTitlesAsync(userId, candidates, ct).ConfigureAwait(false);
        return unavailable is null ? null : candidates.FindAll(candidate => !unavailable.Contains((candidate.TmdbId, candidate.MediaType)));
    }

    private async Task<BuildOutcome> ScoreAsync(Guid userId, List<ExternalDiscoveryCandidate> candidates, TimeSpan lifetime, CancellationToken ct)
    {
        if (candidates.Count == 0)
        {
            return BuildOutcome.Answered(null, ShortWait);
        }

        if (!IsActive() || Configuration() is not { } config)
        {
            return BuildOutcome.Failed(TimeSpan.Zero);
        }

        // Anime movies carry no metadata, so their unconfirmed ids never get here.
        foreach (var metadata in candidates.Select(candidate => candidate.TitleMetadata).OfType<TitleMetadataSnapshot>())
        {
            MetadataCache?.StoreSupplemental(config, metadata, TitleMetadataCache.SimklSource, language: null);
        }

        var scored = await _discovery.ScoreExternalCandidatesAsync(userId, candidates, ct).ConfigureAwait(false);
        return scored is null ? BuildOutcome.Unscored(ShortWait) : BuildOutcome.Answered(scored, lifetime);
    }

    // One call at a time for all users. A failed title is left alone for a while, and all of them after a limit.
    private async Task<DetailAnswer> GetDetailAsync(SimklHistoryItem seed, CancellationToken ct)
    {
        await _detailGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = (seed.Type, seed.SimklId);
            var now = UtcNow;
            if (_details.TryGetValue(key, out var known) && now < known.UntilUtc)
            {
                return new DetailAnswer(known.Suggestions, known.AcquiredAtUtc, null);
            }

            if (now < _detailsPausedUntilUtc)
            {
                return new DetailAnswer(null, now, _detailsPausedUntilUtc - now);
            }

            if (!IsActive())
            {
                return new DetailAnswer(null, now, null);
            }

            var answer = await _client.GetDetailAsync(seed.Type, seed.SimklId, ct).ConfigureAwait(false);
            now = UtcNow;
            if (answer.Outcome == SimklOutcome.DailyLimit || answer.RetryAfter is not null)
            {
                var pause = Longest(FailureWait, answer.RetryAfter);
                _detailsPausedUntilUtc = now + pause;
                return new DetailAnswer(null, now, pause);
            }

            var suggestions = answer.Outcome == SimklOutcome.Ok ? answer.Data?.UsersRecommendations : null;
            if (!_details.ContainsKey(key) && _details.Count >= MaximumDetails)
            {
                _details.Remove(_details.MinBy(entry => entry.Value.UntilUtc).Key);
            }

            _details[key] = new Detail(suggestions, now, now + (suggestions is null ? FailureWait : DetailLifetime));
            return new DetailAnswer(suggestions, now, null);
        }
        finally
        {
            _detailGate.Release();
        }
    }

    private Task? StartTrendingRefresh(bool onlyWhenDue)
    {
        lock (_gate)
        {
            if (_poolRefresh is null && !_disposed && (!onlyWhenDue || UtcNow >= _poolDueAtUtc))
            {
                _poolRefresh = Task.Run(RunTrendingRefreshAsync, CancellationToken.None);
            }

            return _poolRefresh;
        }
    }

    private async Task RunTrendingRefreshAsync()
    {
        TimeSpan next;
        try
        {
            next = await FetchTrendingAsync(_stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            next = FailureWait;
            if (!_stopping.IsCancellationRequested)
            {
                Warn($"The SIMKL trending lists could not be loaded: {ex.GetType().Name}.");
            }
        }

        // Files that arrived before an error count too: SIMKL will not send them again while they are unchanged.
        var titles = _filesChanged ? MergeTrending() : null;
        _filesChanged = false;
        lock (_gate)
        {
            if (titles is not null)
            {
                _pool = new TrendingPool((_pool?.Version ?? 0) + 1, titles);
            }

            _poolDueAtUtc = UtcNow + next;
            _poolRefresh = null;
        }
    }

    // Returns how long to wait before the next refresh.
    private async Task<TimeSpan> FetchTrendingAsync(CancellationToken ct)
    {
        TimeSpan? retry = null;
        foreach (var type in TrendingTypes)
        {
            if (!IsActive())
            {
                return TimeSpan.Zero;
            }

            var answer = await _client.GetTrendingAsync(type, _files.GetValueOrDefault(type)?.ETag, ct).ConfigureAwait(false);
            if (answer is { Outcome: SimklOutcome.Ok, Data: { } items })
            {
                var now = UtcNow;
                _files[type] = new TrendingFile(
                    answer.ETag,
                    [.. items.Select(item => Title.Create(item.Media.Ids.Simkl, SimklMapper.Map(item, type, now))).OfType<Title>()]);
                _filesChanged = true;
            }
            else if (answer.Outcome != SimklOutcome.NotModified)
            {
                // The earlier copy of this file, if any, stays in use.
                retry = Longest(retry ?? FailureWait, answer.RetryAfter);
            }
        }

        if (retry is not null)
        {
            Warn("Not every SIMKL trending list could be loaded; trying again later.");
        }

        return retry ?? TrendingLifetime;
    }

    // The order is set here, before any user sees the shared titles; scoring does not change them.
    private List<Title> MergeTrending()
    {
        var titles = Distinct(SimklSuggestionBuilder.Interleave(
            [.. TrendingTypes.Select(type => _files.GetValueOrDefault(type)?.Titles ?? [])]));
        SetOrder(titles.ConvertAll(title => title.Candidate), PredictionOrigin.SimklTrending);
        return titles;
    }

    private async Task<DiscoveryResult> WithPostersAsync(UserList list, Guid userId, DiscoveryResult stored, CancellationToken ct)
    {
        var policy = Configuration()?.SeerrSkipCertificateValidation ?? false;
        var result = ForPosterPolicy(stored, policy);
        if (!_discovery.FilterConsumedItems(userId, result).Recommendations.Exists(card => string.IsNullOrEmpty(card.PosterPath))
            || !TryClaimPosters(list, policy))
        {
            return result;
        }

        try
        {
            using var timeout = new CancellationTokenSource(PosterTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _stopping, ct);
            result = await _discovery.HydratePosterPathsAsync(userId, result, policy, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // The list is shown without the missing posters.
            ct.ThrowIfCancellationRequested();
            return result;
        }

        lock (_gate)
        {
            if (ReferenceEquals(list.Result, stored))
            {
                list.Result = result;
            }
        }

        return ForPosterPolicy(result, Configuration()?.SeerrSkipCertificateValidation ?? false);
    }

    private bool TryClaimPosters(UserList list, bool policy)
    {
        lock (_gate)
        {
            var now = UtcNow;
            if (now < list.PostersRetryAtUtc && list.PosterPolicy == policy)
            {
                return false;
            }

            list.PostersRetryAtUtc = now + PosterWait;
            list.PosterPolicy = policy;
            return true;
        }
    }

    private void Warn(string message) => _pluginLog.LogWarning(LogSource, message, logger: _logger);

    private readonly record struct DetailAnswer(IReadOnlyList<SimklRecommendation>? Suggestions, DateTime AcquiredAtUtc, TimeSpan? Pause);

    // An answer can be null: nothing to suggest. A failure keeps the earlier result.
    private readonly record struct BuildOutcome(bool? Success, DiscoveryResult? Result, TimeSpan Wait)
    {
        public static BuildOutcome Answered(DiscoveryResult? result, TimeSpan lifetime) => new(true, result, lifetime);

        public static BuildOutcome Failed(TimeSpan wait) => new(false, null, wait);

        // The scorer does not say whether nothing is suitable or it could not judge, for example without Seerr or a
        // watch profile. An earlier list is kept then; without one the answer is "nothing" for now.
        public static BuildOutcome Unscored(TimeSpan wait) => new(null, null, wait);
    }

    private readonly record struct ListState(DiscoveryResult? Result, bool Deferred);

    /// <summary>What a list was built from. The personal list does not use the trending pool.</summary>
    private readonly record struct ListVersion(long History, long Pool = 0);

    /// <summary>What one request reads: whose list, built from what, and how to build it.</summary>
    private sealed record ListRequest(Guid UserId, long Owner, ListVersion Version, Func<CancellationToken, Task<BuildOutcome>> Build, Func<bool> IsStillAllowed);

    /// <summary>A usable title with the id SIMKL knows it by.</summary>
    private sealed record Title(long SimklId, ExternalDiscoveryCandidate Candidate)
    {
        public static Title? Create(long simklId, ExternalDiscoveryCandidate? candidate) => candidate is null ? null : new Title(simklId, candidate);
    }

    private sealed record TrendingFile(string? ETag, IReadOnlyList<Title> Titles);

    private sealed record TrendingPool(long Version, IReadOnlyList<Title> Titles);

    // Suggestions are null when the title could not be loaded.
    private sealed record Detail(IReadOnlyList<SimklRecommendation>? Suggestions, DateTime AcquiredAtUtc, DateTime UntilUtc);

    /// <summary>One user's list. Everything in it is guarded by the service's gate.</summary>
    private sealed class UserList(long owner)
    {
        private bool _failed;

        public long Owner { get; } = owner;

        public ListVersion? Version { get; private set; }

        public DiscoveryResult? Result { get; set; }

        public DateTime ChangedAtUtc { get; set; }

        public DateTime DueAtUtc { get; private set; }

        public DateTime RetryAtUtc { get; private set; }

        public DateTime PostersRetryAtUtc { get; set; }

        public bool PosterPolicy { get; set; }

        public Task? Build { get; set; }

        public ListState StateFor(ListVersion version) => new(Result, Build is not null || _failed || Version != version);

        public void Finish(BuildOutcome outcome, ListVersion version, DateTime nowUtc)
        {
            Build = null;
            _failed = !(outcome.Success ?? Result is null);
            if (!_failed)
            {
                Result = outcome.Result;
                Version = version;
                DueAtUtc = nowUtc + outcome.Wait;
                ChangedAtUtc = nowUtc;
                PostersRetryAtUtc = default;
            }
            else
            {
                RetryAtUtc = nowUtc + outcome.Wait;
            }
        }
    }
}
