using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>What the SIMKL trending list contains, when SIMKL is asked, and what is shown while it is slow or down.</summary>
public sealed class SimklDiscoveryServiceTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly DateTime Start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly PluginConfiguration _config = new() { SimklSourcingEnabled = true };
    private readonly Clock _clock = new();
    private readonly FakeReader _reader = new();
    private readonly FakeClient _client = new();
    private readonly FakeHistories _histories = new();
    private readonly Mock<ISeerrDiscoveryService> _discovery = new();
    private readonly HashSet<(int TmdbId, string MediaType)> _unavailable = [];
    private readonly HashSet<int> _consumed = [];
    private readonly ConcurrentQueue<ExternalDiscoveryCandidate[]> _scored = new();
    private readonly List<string> _log = [];
    private readonly SimklDiscoveryService _service;
    private bool _feedbackReadable = true;
    private Func<DiscoveryResult, DiscoveryResult?> _score = result => result;
    private int _posterCalls;

    public SimklDiscoveryServiceTests()
    {
        _discovery.Setup(d => d.GetUnavailableTitlesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _feedbackReadable ? _unavailable.ToHashSet() : null);
        _discovery.Setup(d => d.ScoreExternalCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ExternalDiscoveryCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid user, IReadOnlyList<ExternalDiscoveryCandidate> candidates, CancellationToken _) =>
            {
                _scored.Enqueue([.. candidates]);
                if (candidates.Count == 0)
                {
                    return null;
                }

                return _score(new DiscoveryResult
                {
                    UserId = user,
                    GeneratedAt = _clock.Value,
                    ActualPosterSkipCertificateValidation = _config.SeerrSkipCertificateValidation,
                    Recommendations = [.. candidates.Select(c => new DiscoveryRecommendation
                    {
                        TmdbId = c.TmdbId, MediaType = c.MediaType, PosterPath = "/poster.jpg", PredictionOrigin = c.PredictionOrigin, SimklPath = c.SimklPath, SourceRank = c.SourceRank,
                    })],
                });
            });
        _discovery.Setup(d => d.FilterConsumedItems(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>()))
            .Returns((Guid _, DiscoveryResult result) =>
            {
                var filtered = result.Clone();
                filtered.Recommendations.RemoveAll(card => _consumed.Contains(card.TmdbId));
                return filtered;
            });
        _discovery.Setup(d => d.HydratePosterPathsAsync(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, DiscoveryResult result, bool skip, CancellationToken _) =>
            {
                _posterCalls++;
                var hydrated = result.Clone();
                hydrated.ActualPosterSkipCertificateValidation = skip;
                hydrated.Recommendations.ForEach(card => card.PosterPath ??= "/hydrated.jpg");
                return hydrated;
            });
        _service = NewService();
    }

    public void Dispose() => _service.Dispose();

    [Fact]
    public async Task NullFilter_ReturnsDeferred()
    {
        Trend(SimklType.Movie, 1001);
        _feedbackReadable = false;

        var result = await TrendingAsync();

        Assert.True(result!.RefreshDeferred);
        Assert.Empty(result.Recommendations);
        Assert.Empty(_scored);

        _feedbackReadable = true;
        _clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal([1001], Ids(await SettledAsync(() => TrendingAsync())));
    }

    [Fact]
    public async Task ScoringUnavailable_KeepsTheEarlierListUntilItWorksAgain()
    {
        Task<DiscoveryResult?> Read() => TrendingAsync();
        Trend(SimklType.Movie, 1001, 1002);
        await Read();
        _score = _ => null;
        _clock.Advance(TimeSpan.FromHours(12));

        await Read();
        await UntilAsync(() => _scored.Count == 2);
        for (var read = 0; read < 10; read++)
        {
            var kept = await Read();
            Assert.True(kept!.RefreshDeferred);
            Assert.Equal([1001, 1002], Ids(kept));
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.Equal(2, _scored.Count);

        _score = result =>
        {
            result.Recommendations.RemoveAt(0);
            return result;
        };
        var recovered = await SettledAsync(() =>
        {
            _clock.Advance(TimeSpan.FromSeconds(15));
            return Read();
        });
        Assert.Equal([1002], Ids(recovered));
        Assert.Equal(3, _scored.Count);
    }

    [Fact]
    public async Task ScoringUnavailable_WithoutAnEarlierList_ReturnsNull()
    {
        Trend(SimklType.Movie, 1001);
        _score = _ => null;

        Assert.Null(await TrendingAsync());
        Assert.Null(await TrendingAsync());
        Assert.Single(_scored);
    }

    [Fact]
    public async Task NothingLeftToSuggest_ReplacesTheEarlierList()
    {
        Trend(SimklType.Movie, 1001);
        await TrendingAsync();
        _unavailable.Add((1001, "movie"));
        _clock.Advance(TimeSpan.FromHours(12));

        await UntilAsync(async () => await TrendingAsync() is null);
    }

    [Fact]
    public async Task CachedResults_AreFilteredAndGetMissingPostersOnEveryRead()
    {
        Trend(SimklType.Movie, 1001, 1002);
        _score = result =>
        {
            result.Recommendations[1].PosterPath = null;
            return result;
        };

        Assert.All((await TrendingAsync())!.Recommendations, card => Assert.NotNull(card.PosterPath));
        _consumed.Add(1001);
        var second = await TrendingAsync();

        Assert.Equal("/hydrated.jpg", Assert.Single(second!.Recommendations).PosterPath);
        Assert.Equal(1, _posterCalls);

        // A poster loaded without certificate checks is not shown once they are required, and the other way round.
        _config.SeerrSkipCertificateValidation = true;
        Assert.Equal("/hydrated.jpg", Assert.Single((await TrendingAsync())!.Recommendations).PosterPath);
        Assert.Equal(2, _posterCalls);
    }

    [Fact]
    public async Task MissingPosters_AreNotAskedForAgainOnEveryRead()
    {
        Trend(SimklType.Movie, 1001);
        _score = result =>
        {
            result.Recommendations[0].PosterPath = null;
            return result;
        };
        _discovery.Setup(d => d.HydratePosterPathsAsync(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _posterCalls++)
            .ThrowsAsync(new InvalidOperationException());

        Assert.Equal([1001], Ids((await TrendingAsync())!));
        Assert.Equal([1001], Ids((await TrendingAsync())!));
        Assert.Equal(1, _posterCalls);

        _clock.Advance(TimeSpan.FromSeconds(30));
        await TrendingAsync();
        Assert.Equal(2, _posterCalls);
    }

    [Fact]
    public async Task Trending_InterleavesAndKeepsForty()
    {
        Trend(SimklType.Movie, [.. Enumerable.Range(1001, 30)]);
        Trend(SimklType.Show, [.. Enumerable.Range(2001, 30)]);
        Trend(SimklType.Anime, 3001, 3002);
        _unavailable.Add((1001, "movie"));
        Watched(_user, new SimklHistoryItem(2001, SimklType.Show, null, "completed", 8, null, 0, 0, null, true));

        var result = await TrendingAsync();

        Assert.Equal(40, result!.Recommendations.Count);
        Assert.Equal([3001, 1002, 2002, 3002, 1003, 2003, 1004, 2004], Ids(result).Take(8));
    }

    [Fact]
    public async Task Trending_ListSharedBetweenUsers()
    {
        Trend(SimklType.Movie, 1001);

        await Task.WhenAll(TrendingAsync(), TrendingAsync(_other));
        await TrendingAsync();

        Assert.Equal(["trending:Anime:", "trending:Movie:", "trending:Show:"], _client.Calls.Order());
        Assert.Equal(2, _scored.Count);
        Assert.Empty(_histories.Items);
    }

    [Fact]
    public async Task Trending_IsRebuiltWhenTheHistoryChanges()
    {
        Trend(SimklType.Movie, 1001, 1002);
        Assert.Equal([1001, 1002], Ids((await TrendingAsync())!));

        Watched(_user, Seed(1001));

        Assert.Equal([1002], Ids(await SettledAsync(() => TrendingAsync())));
        await TrendingAsync();
        Assert.Equal(2, _scored.Count);
        Assert.Equal(3, _client.Calls.Count);
    }

    [Fact]
    public async Task Trending_NotModified_KeepsList()
    {
        Trend(SimklType.Movie, 1001);
        await TrendingAsync();
        _client.Calls.Clear();
        _client.NotModified = true;

        _clock.Advance(TimeSpan.FromHours(24));
        await SettledAsync(() => TrendingAsync());
        await UntilAsync(() => _client.Calls.Count == 3);

        Assert.Equal(["trending:Anime:tag-Anime", "trending:Movie:tag-Movie", "trending:Show:tag-Show"], _client.Calls.Order());
        Assert.Equal([1001], Ids(await SettledAsync(() => TrendingAsync())));
        Assert.Equal(3, _client.Calls.Count);
    }

    [Fact]
    public async Task Trending_IsAskedForAgainAfterADay()
    {
        Trend(SimklType.Movie, 1001);
        await TrendingAsync();
        Trend(SimklType.Movie, 1002);
        _clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Assert.Equal([1001], Ids(await SettledAsync(() => TrendingAsync())));
        Assert.Equal(3, _client.Calls.Count);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await TrendingAsync();
        await UntilAsync(async () => Ids((await TrendingAsync())!).SequenceEqual([1002]));
        Assert.Equal(6, _client.Calls.Count);
    }

    [Fact]
    public async Task Trending_OneListFails_UsesOthers()
    {
        Trend(SimklType.Movie, 1001);
        Trend(SimklType.Show, 2001);
        _client.Failures["trending:Movie:"] = new(SimklOutcome.Failed);

        Assert.Equal([2001], Ids((await TrendingAsync())!));

        _client.Failures.Clear();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await TrendingAsync();
        await UntilAsync(async () => Ids((await TrendingAsync())!).SequenceEqual([1001, 2001]));
    }

    [Fact]
    public async Task Trending_LaterFailure_KeepsTheEarlierCopy()
    {
        Trend(SimklType.Movie, 1001);
        await TrendingAsync();
        _client.Failures["trending:Movie:tag-Movie"] = new(SimklOutcome.Failed);

        await _service.RefreshTrendingAsync(TestContext.Current.CancellationToken);

        Assert.Equal([1001], Ids((await TrendingAsync())!));
    }

    [Fact]
    public async Task Trending_UnexpectedError_KeepsTheFilesThatArrivedBefore()
    {
        Trend(SimklType.Movie, 1001);
        _client.Crash = "trending:Show:";

        Assert.Equal([1001], Ids((await TrendingAsync())!));
        Assert.Contains("InvalidOperationException", Assert.Single(_log), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Trending_EveryListFails_IsDeferredAndNotRetriedAtOnce()
    {
        foreach (var type in Enum.GetValues<SimklType>())
        {
            _client.Failures[$"trending:{type}:"] = new(SimklOutcome.Failed);
        }

        Assert.True((await TrendingAsync())!.RefreshDeferred);
        Assert.True((await TrendingAsync())!.RefreshDeferred);
        Assert.Equal(3, _client.Calls.Count);
    }

    [Fact]
    public async Task RefreshTrending_ReplacesTheListWithoutReadingAnyHistory()
    {
        Trend(SimklType.Movie, 1001);

        await _service.RefreshTrendingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, _client.Calls.Count);
        Assert.Equal(0, _histories.Reads);
        Assert.Equal([1001], Ids((await TrendingAsync())!));
        Assert.Equal(3, _client.Calls.Count);
    }

    [Fact]
    public async Task Results_CarryTheirOrigin()
    {
        Trend(SimklType.Movie, 1001);

        var result = await TrendingAsync();

        Assert.Equal(PredictionOrigin.SimklTrending, Assert.Single(result!.Recommendations).PredictionOrigin);
        Assert.Equal(_user, result.UserId);
    }

    [Fact]
    public async Task ConcurrentRequests_FetchOnce()
    {
        Trend(SimklType.Movie, 2001);
        var trending = _client.Block("trending:Movie:");

        var trendingCalls = Enumerable.Range(0, 5).Select(_ => TrendingAsync()).ToArray();
        await UntilAsync(() => _client.Calls.Contains("trending:Movie:"));
        trending.SetResult();

        Assert.All(await Task.WhenAll(trendingCalls), result => Assert.Equal([2001], Ids(result!)));
        Assert.Equal(3, _client.Calls.Count);
        Assert.Single(_scored);
    }

    [Theory]
    [InlineData("switched off")]
    [InlineData("official plugin missing")]
    public async Task Disabled_ReturnsNullWithoutCalls(string reason)
    {
        Trend(SimklType.Movie, 1001);
        TurnOff(reason);

        Assert.Null(await TrendingAsync());
        await _service.RefreshTrendingAsync(TestContext.Current.CancellationToken);

        Assert.Empty(_client.Calls);
        Assert.Equal(0, _histories.Reads);
        _discovery.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("switched off")]
    [InlineData("official plugin missing")]
    public async Task TurnedOffDuringTheBuild_StopsCallingAndShowsNothing(string reason)
    {
        Trend(SimklType.Movie, 1001);
        Trend(SimklType.Show, 1002);
        var release = _client.Block("trending:Movie:");
        var pending = TrendingAsync();
        await UntilAsync(() => _client.Calls.Count == 1);

        TurnOff(reason);
        release.SetResult();

        Assert.Null(await pending);
        Assert.Single(_client.Calls);
        Assert.Empty(_scored);
    }

    [Fact]
    public async Task Dispose_CancelsRunningWork()
    {
        _client.Block("trending:Movie:");
        var trending = TrendingAsync();
        await UntilAsync(() => _client.Calls.Contains("trending:Movie:"));

        _service.Dispose();

        await trending.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(1, _client.Cancelled);
        var calls = _client.Calls.Count;
        await TrendingAsync();
        await _service.RefreshTrendingAsync(TestContext.Current.CancellationToken);
        Assert.Equal(calls, _client.Calls.Count);
        Assert.Empty(_log);
    }

    [Fact]
    public async Task KeepsListsForALimitedNumberOfUsers()
    {
        using var service = NewService(maximumUsers: 2);
        Trend(SimklType.Movie, 1001);
        var third = Guid.NewGuid();
        foreach (var user in new[] { _user, _other, third })
        {
            await service.GetTrendingAsync(user, TestContext.Current.CancellationToken);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        await service.GetTrendingAsync(third, TestContext.Current.CancellationToken);
        await service.GetTrendingAsync(_other, TestContext.Current.CancellationToken);
        Assert.Equal(3, _scored.Count);
        await service.GetTrendingAsync(_user, TestContext.Current.CancellationToken);
        Assert.Equal(4, _scored.Count);
    }

    [Fact]
    public async Task PublishesMetadataButNeverAnAnimeMoviesIds()
    {
        var metadata = new TitleMetadataCache(clock: _clock);
        using var service = NewService(metadata: metadata);
        _client.Trending[SimklType.Anime] =
        [
            new SimklTrendingItem(Media(1001, 1, "tt0112159"), "movie", null, 8, ["Drama"]),
            new SimklTrendingItem(Media(1002, 2, "tt0112160"), "tv", null, 8, ["Drama"]),
        ];

        await service.GetTrendingAsync(_user, TestContext.Current.CancellationToken);

        Assert.Equal("tt0112160", metadata.Get(_config, 1002, "tv")?.ImdbId);
        Assert.Null(metadata.Get(_config, 1001, "movie"));
        Assert.Equal(["anime/1", "anime/2"], _scored.Single().Select(candidate => candidate.SimklPath));
    }

    private static SimklHistoryItem Seed(long id) => new(id, SimklType.Movie, null, "completed", 8, Start.AddDays(-id), 0, 0, null, true);

    private static SimklMedia Media(int tmdb, long simkl, string? imdb = null) => new("Title " + tmdb, 2020, new SimklIds(simkl, null, tmdb, 0, imdb ?? "tt" + (5_000_000 + simkl)));

    private static IEnumerable<int> Ids(DiscoveryResult result) => result.Recommendations.Select(card => card.TmdbId);

    private static Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    // For work that goes on in the background and that nothing here can be told about.
    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Timeout);
        while (!await condition())
        {
            await Task.Delay(5, limit.Token);
        }
    }

    private static async Task<DiscoveryResult> SettledAsync(Func<Task<DiscoveryResult?>> read)
    {
        DiscoveryResult? result = null;
        await UntilAsync(async () => (result = await read()) is { RefreshDeferred: false });
        return result!;
    }

    private Task<DiscoveryResult?> TrendingAsync(Guid? user = null) => _service.GetTrendingAsync(user ?? _user, TestContext.Current.CancellationToken);

    private void TurnOff(string reason)
    {
        if (reason == "switched off")
        {
            _config.SimklSourcingEnabled = false;
        }
        else
        {
            _reader.Present = false;
        }
    }

    private void Watched(Guid user, params SimklHistoryItem[] items)
        => _histories.Items[user] = new SimklHistory(
            SimklHistory.CurrentVersion, 7, "fingerprint", "{}", Start, null, null, (_histories.Items.GetValueOrDefault(user)?.Revision ?? 0) + 1, items);

    private void Trend(SimklType type, params int[] ids)
        => _client.Trending[type] = [.. ids.Select(id => new SimklTrendingItem(Media(id, id), type == SimklType.Anime ? "tv" : null, null, 8, ["Drama"]))];

    private SimklDiscoveryService NewService(int maximumUsers = 512, TitleMetadataCache? metadata = null)
    {
        var log = new Mock<IPluginLogService>();
        log.Setup(l => l.LogWarning(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>(), It.IsAny<ILogger?>()))
            .Callback((string _, string message, Exception? error, ILogger? _) => _log.Add(message + error));
        return new SimklDiscoveryService(_reader, _client, _histories, _discovery.Object, _clock, log.Object, NullLogger<SimklDiscoveryService>.Instance)
        {
            Configuration = () => _config,
            MaximumUsers = maximumUsers,
            MetadataCache = metadata,
        };
    }

    // Time and timers move only when a test says so.
    private sealed class Clock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<Timer> _timers = [];
        private DateTime _value = Start;

        public DateTime Value
        {
            get
            {
                lock (_gate)
                {
                    return _value;
                }
            }
        }

        public override DateTimeOffset GetUtcNow() => new(Value);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, () => callback(state));
            timer.Change(dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public bool HasTimer(TimeSpan due)
        {
            lock (_gate)
            {
                return _timers.Exists(timer => timer.DueAt == _value + due);
            }
        }

        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (_gate)
            {
                _value += by;
                due = [.. _timers.Where(timer => timer.DueAt <= _value)];
                _timers.RemoveAll(timer => timer.DueAt <= _value);
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class Timer(Clock clock, Action callback) : ITimer
        {
            public DateTime? DueAt { get; private set; }

            public void Fire() => callback();

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueAt = dueTime < TimeSpan.Zero ? null : clock.Value + dueTime;
                return true;
            }

            public void Dispose() => DueAt = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeReader : IOfficialSimklPluginReader
    {
        public bool Present { get; set; } = true;

        public bool IsPresent() => Present;

        public SimklLogin Read(Guid jellyfinUserId, DateTimeOffset now) => throw new NotSupportedException();
    }

    private sealed class FakeHistories : ISimklHistoryStore
    {
        public Dictionary<Guid, SimklHistory> Items { get; } = [];

        public bool Unreadable { get; set; }

        public int Reads { get; private set; }

        public bool TryGet(Guid userId, out SimklHistory? history)
        {
            Reads++;
            history = Items.GetValueOrDefault(userId);
            return !Unreadable;
        }

        public SimklHistory? Get(Guid userId) => throw new NotSupportedException();

        public Task SaveAsync(Guid userId, SimklHistory history, CancellationToken ct) => throw new NotSupportedException();

        public void Delete(Guid userId) => throw new NotSupportedException();
    }

    // Answers trending files, records every call by name, and can fail or hold any of them.
    private sealed class FakeClient : ISimklApiClient
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _blocks = new();
        private int _cancelled;

        public ConcurrentQueue<string> Calls { get; } = new();

        public ConcurrentDictionary<string, Failure> Failures { get; } = new();

        public Dictionary<SimklType, SimklTrendingItem[]> Trending { get; } = [];

        public bool NotModified { get; set; }

        public string? Crash { get; set; }

        public int Cancelled => Volatile.Read(ref _cancelled);

        public TaskCompletionSource Block(string call)
            => _blocks[call] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SimklResult<IReadOnlyList<SimklTrendingItem>>> GetTrendingAsync(SimklType type, string? etag, CancellationToken ct)
        {
            var failure = await AnswerAsync($"trending:{type}:{etag}", ct);
            if (failure is not null)
            {
                return new(failure.Outcome, RetryAfter: failure.RetryAfter);
            }

            return NotModified
                ? new(SimklOutcome.NotModified, ETag: etag)
                : new(SimklOutcome.Ok, Trending.GetValueOrDefault(type, []), ETag: "tag-" + type);
        }

        public Task<SimklResult<SimklDetail>> GetDetailAsync(SimklType type, long simklId, CancellationToken ct) => throw new NotSupportedException();

        public Task<SimklResult<SimklActivities>> GetActivitiesAsync(Guid userId, string token, CancellationToken ct) => throw new NotSupportedException();

        public Task<SimklResult<SimklLibrary>> GetLibraryAsync(Guid userId, string token, SimklType type, string? status, CancellationToken ct) => throw new NotSupportedException();

        public Task<SimklResult<SimklLibrary>> GetLibraryChangesAsync(Guid userId, string token, string dateFrom, CancellationToken ct) => throw new NotSupportedException();

        public Task<SimklResult<SimklLibrary>> GetLibraryIdsAsync(Guid userId, string token, CancellationToken ct) => throw new NotSupportedException();

        public Task<SimklResult<SimklLibrary>> GetRatingChangesAsync(Guid userId, string token, string dateFrom, CancellationToken ct) => throw new NotSupportedException();

        public Task<SimklResult<long>> GetAccountIdAsync(Guid userId, string token, CancellationToken ct) => throw new NotSupportedException();

        private async Task<Failure?> AnswerAsync(string call, CancellationToken ct)
        {
            Calls.Enqueue(call);
            await Task.Yield();
            if (call == Crash)
            {
                throw new InvalidOperationException();
            }

            if (_blocks.TryGetValue(call, out var block))
            {
                try
                {
                    await block.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _cancelled);
                    throw;
                }
            }

            return Failures.GetValueOrDefault(call);
        }

        public sealed record Failure(SimklOutcome Outcome, TimeSpan? RetryAfter = null);
    }
}
