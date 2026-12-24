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

/// <summary>What the two SIMKL lists contain, when SIMKL is asked, and what is shown while it is slow or down.</summary>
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
    public async Task Personal_FiltersBeforeCutting()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, [.. Enumerable.Range(1001, 40).Select(id => Movie(id))]);
        _unavailable.UnionWith(Enumerable.Range(1001, 30).Select(id => (id, "movie")));

        var result = await PersonalAsync();

        Assert.Equal(Enumerable.Range(1031, 10), Ids(result!));
        Assert.False(result!.RefreshDeferred);
    }

    [Fact]
    public async Task Personal_LimitsTwentyMoviesAndTwentyShows()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, [.. Enumerable.Range(1001, 25).Select(id => Show(id)), .. Enumerable.Range(2001, 25).Select(id => Movie(id))]);

        var result = await PersonalAsync();

        // The best title is a show, so the shows go first.
        Assert.Equal([1001, 2001, 1002, 2002], Ids(result!).Take(4));
        Assert.Equal(Enumerable.Range(1001, 20).Concat(Enumerable.Range(2001, 20)), Ids(result!).Order());
        Assert.Equal(Enumerable.Range(0, 40).Cast<int?>(), _scored.Single().Select(candidate => candidate.SourceRank));
    }

    [Fact]
    public async Task Personal_NoHistory_ReturnsNull()
    {
        Assert.Null(await PersonalAsync());

        Watched(_user);
        Assert.Null(await PersonalAsync());
        Watched(_user, Seed(1) with { Rating = 3 });
        Assert.Null(await PersonalAsync());
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task Personal_HistoryThatCannotBeRead_IsDeferred()
    {
        _histories.Unreadable = true;

        Assert.True((await PersonalAsync())!.RefreshDeferred);
        Assert.Empty(_client.Calls);
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(30, false)]
    public async Task Personal_KeepsTheSavedHistoryForThirtyDaysAfterTheLoginIsGone(int days, bool shown)
    {
        Watched(_user, Seed(1));
        _histories.Items[_user] = _histories.Items[_user] with { LoginMissingSinceUtc = _clock.Value.AddDays(-days) };
        _client.Suggest(1, Movie(1001));

        Assert.Equal(shown, await PersonalAsync() is not null);
    }

    [Fact]
    public async Task Personal_CachedTwelveHours_AndRebuiltOnNewRevision()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        await PersonalAsync();
        _clock.Advance(TimeSpan.FromHours(12) - TimeSpan.FromSeconds(1));
        await PersonalAsync();
        Assert.Single(_scored);

        _clock.Advance(TimeSpan.FromSeconds(2));
        var stale = await PersonalAsync();
        Assert.True(stale!.RefreshDeferred);
        Assert.Equal([1001], Ids(stale));
        await SettledPersonalAsync();
        Assert.Equal(2, _scored.Count);

        _client.Suggest(2, Movie(1002));
        Watched(_user, Seed(2));
        Assert.Equal([1001], Ids((await PersonalAsync())!));
        Assert.Equal([1002], Ids(await SettledPersonalAsync()));
        Assert.Equal(3, _scored.Count);
    }

    [Fact]
    public async Task Personal_DetailsCachedSevenDays()
    {
        Watched(_user, Seed(1));
        Watched(_other, Seed(1));
        _client.Suggest(1, Movie(1001));

        await PersonalAsync();
        Assert.Equal([1001], Ids((await PersonalAsync(_other))!));
        Assert.Single(_client.Calls);

        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        await SettledPersonalAsync();
        Assert.Single(_client.Calls);

        _clock.Advance(TimeSpan.FromDays(1));
        await SettledPersonalAsync();
        Assert.Equal(2, _client.Calls.Count);
    }

    [Fact]
    public async Task Personal_AsksForOneDetailAtATime()
    {
        Watched(_user, Seed(1), Seed(2), Seed(3));
        Watched(_other, Seed(4), Seed(5), Seed(6));
        foreach (var id in Enumerable.Range(1, 6))
        {
            _client.Suggest(id, Movie(1000 + id));
        }

        await Task.WhenAll(PersonalAsync(), PersonalAsync(_other));

        Assert.Equal(6, _client.Calls.Count);
        Assert.Equal(1, _client.MostDetailsAtOnce);
    }

    [Fact]
    public async Task Personal_SomeDetailsFail_UsesTheRest()
    {
        Watched(_user, Seed(1), Seed(2));
        _client.Suggest(2, Movie(1002));
        _client.Failures["detail:Movie:1"] = new(SimklOutcome.Failed);

        var result = await PersonalAsync();

        Assert.Equal([1002], Ids(result!));
        Assert.False(result!.RefreshDeferred);
    }

    [Fact]
    public async Task Personal_AllDetailsFail_KeepsPreviousResult()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        await PersonalAsync();
        Watched(_user, Seed(2));
        _client.Failures["detail:Movie:2"] = new(SimklOutcome.Failed);

        await PersonalAsync();
        await UntilAsync(() => _log.Count > 0);
        var kept = await PersonalAsync();

        Assert.True(kept!.RefreshDeferred);
        Assert.Equal([1001], Ids(kept));
        Assert.Equal(2, _client.Calls.Count);

        _client.Failures.Clear();
        _client.Suggest(2, Movie(1002));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal([1002], Ids(await SettledPersonalAsync()));
        Assert.All(_log, message => Assert.DoesNotContain("Title", message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Personal_AllDetailsFail_WithoutPreviousResult_IsDeferred()
    {
        Watched(_user, Seed(1));
        _client.Failures["detail:Movie:1"] = new(SimklOutcome.Failed);

        var first = await PersonalAsync();
        var second = await PersonalAsync();

        Assert.True(first!.RefreshDeferred);
        Assert.Empty(first.Recommendations);
        Assert.True(second!.RefreshDeferred);
        Assert.Single(_client.Calls);
    }

    [Fact]
    public async Task Personal_DailyLimit_StopsAskingUntilItIsOver()
    {
        Watched(_user, Seed(1), Seed(2), Seed(3));
        Watched(_other, Seed(4));
        _client.Suggest(1, Movie(1001));
        _client.Failures["detail:Movie:2"] = new(SimklOutcome.DailyLimit, TimeSpan.FromHours(3));

        Assert.Equal([1001], Ids((await PersonalAsync())!));
        Assert.True((await PersonalAsync(_other))!.RefreshDeferred);
        Assert.Equal(["detail:Movie:1", "detail:Movie:2"], _client.Calls);

        // The list that was cut short is completed once the limit is over, not only after twelve hours.
        _client.Failures.Clear();
        _client.Suggest(2, Movie(1002));
        _client.Suggest(3, Movie(1003));
        _clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal([1001, 1002, 1003], Ids(await SettledPersonalAsync()));
    }

    [Fact]
    public async Task Personal_NullFilter_ReturnsDeferred()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        _feedbackReadable = false;

        var result = await PersonalAsync();

        Assert.True(result!.RefreshDeferred);
        Assert.Empty(result.Recommendations);
        Assert.Empty(_scored);

        _feedbackReadable = true;
        _clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal([1001], Ids(await SettledPersonalAsync()));
    }

    [Fact]
    public async Task Personal_LeavesOutTitlesOfTheHistoryBySimklId()
    {
        Watched(
            _user,
            Seed(1),
            Seed(5) with { Rating = 2 },
            Seed(6) with { Rating = null, Status = "plantowatch" });

        // The history has no TMDb id for title 5, so only its SIMKL id gives it away.
        _client.Suggest(1, Movie(1005, simkl: 5), Movie(1006, simkl: 6), Movie(1007));

        Assert.Equal([1006, 1007], Ids((await PersonalAsync())!));
    }

    [Fact]
    public async Task Personal_SeasonsOfOneShowTakeOnePlace()
    {
        Watched(_user, Seed(1));
        _client.Suggest(
            1,
            new SimklRecommendation(Media(1001, 11), SimklType.Anime, "tv"),
            new SimklRecommendation(Media(1001, 12), SimklType.Anime, "tv"),
            new SimklRecommendation(Media(1002, 13), SimklType.Anime, "movie"),
            Movie(1002, simkl: 14));

        await PersonalAsync();

        // The plain movie wins over the anime movie, whose TMDb id may be wrong.
        Assert.Equal(["anime/11", "movies/14"], _scored.Single().Select(candidate => candidate.SimklPath));
    }

    [Fact]
    public async Task Personal_AccountChange_DropsTheOldAccountsList()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        await PersonalAsync();

        Watched(_user, Seed(2));
        _histories.Items[_user] = _histories.Items[_user] with { AccountId = 99 };
        _client.Suggest(2, Movie(1002));

        Assert.Equal([1002], Ids((await PersonalAsync())!));

        _histories.Items.Remove(_user);
        Assert.Null(await PersonalAsync());
    }

    [Fact]
    public async Task Personal_AccountChangeDuringTheBuild_DoesNotShowTheOldAccountsList()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        var release = _client.Block("detail:Movie:1");
        var pending = PersonalAsync();
        await UntilAsync(() => _client.Calls.Count == 1);

        _histories.Items[_user] = _histories.Items[_user] with { AccountId = 99 };
        release.SetResult();

        var result = await pending;
        Assert.True(result!.RefreshDeferred);
        Assert.Empty(result.Recommendations);
    }

    [Fact]
    public async Task Personal_SlowBuild_AnswersDeferredAndFinishesInTheBackground()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        var release = _client.Block("detail:Movie:1");
        var pending = PersonalAsync();
        await UntilAsync(() => _client.Calls.Count == 1 && _clock.HasTimer(TimeSpan.FromSeconds(30)));

        _clock.Advance(TimeSpan.FromSeconds(30));

        var deferred = await pending;
        Assert.True(deferred!.RefreshDeferred);
        Assert.Empty(deferred.Recommendations);

        release.SetResult();
        Assert.Equal([1001], Ids(await SettledPersonalAsync()));
        Assert.Single(_client.Calls);
    }

    [Fact]
    public async Task Personal_CallerGivingUp_DoesNotStopTheBuild()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        var release = _client.Block("detail:Movie:1");
        using var caller = new CancellationTokenSource();
        var pending = _service.GetPersonalAsync(_user, caller.Token);
        await UntilAsync(() => _client.Calls.Count == 1);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        release.SetResult();
        Assert.Equal([1001], Ids(await SettledPersonalAsync()));
        Assert.Single(_client.Calls);
    }

    [Fact]
    public async Task Personal_ScoringFails_KeepsPreviousResultAndLogsOnlyTheType()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        await PersonalAsync();
        _score = _ => throw new InvalidOperationException("Secret Movie Title");
        _clock.Advance(TimeSpan.FromHours(13));

        await PersonalAsync();
        await UntilAsync(() => _log.Count > 0);

        var kept = await PersonalAsync();
        Assert.True(kept!.RefreshDeferred);
        Assert.Equal([1001], Ids(kept));
        Assert.Contains("InvalidOperationException", Assert.Single(_log), StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", _log[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScoringUnavailable_KeepsTheEarlierListUntilItWorksAgain(bool personal)
    {
        Task<DiscoveryResult?> Read() => personal ? PersonalAsync() : TrendingAsync();
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001), Movie(1002));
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
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        _score = _ => null;

        Assert.Null(await PersonalAsync());
        Assert.Null(await PersonalAsync());
        Assert.Single(_scored);
    }

    [Fact]
    public async Task ScoringUnavailable_AfterAnAccountChange_ShowsNothingOfTheOldAccount()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        await PersonalAsync();
        Watched(_user, Seed(1));
        _histories.Items[_user] = _histories.Items[_user] with { AccountId = 99 };
        _score = _ => null;

        Assert.Null(await PersonalAsync());
    }

    [Fact]
    public async Task NothingLeftToSuggest_ReplacesTheEarlierList()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        await PersonalAsync();
        _unavailable.Add((1001, "movie"));
        _clock.Advance(TimeSpan.FromHours(12));

        await UntilAsync(async () => await PersonalAsync() is null);
    }

    [Fact]
    public async Task CachedResults_AreFilteredAndGetMissingPostersOnEveryRead()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001), Movie(1002));
        _score = result =>
        {
            result.Recommendations[1].PosterPath = null;
            return result;
        };

        Assert.All((await PersonalAsync())!.Recommendations, card => Assert.NotNull(card.PosterPath));
        _consumed.Add(1001);
        var second = await PersonalAsync();

        Assert.Equal("/hydrated.jpg", Assert.Single(second!.Recommendations).PosterPath);
        Assert.Equal(1, _posterCalls);

        // A poster loaded without certificate checks is not shown once they are required, and the other way round.
        _config.SeerrSkipCertificateValidation = true;
        Assert.Equal("/hydrated.jpg", Assert.Single((await PersonalAsync())!.Recommendations).PosterPath);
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

    [Theory]
    [InlineData(true, PredictionOrigin.SimklPersonal)]
    [InlineData(false, PredictionOrigin.SimklTrending)]
    public async Task Results_CarryTheirOrigin(bool personal, PredictionOrigin origin)
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        Trend(SimklType.Movie, 1001);

        var result = personal ? await PersonalAsync() : await TrendingAsync();

        Assert.Equal(origin, Assert.Single(result!.Recommendations).PredictionOrigin);
        Assert.Equal(_user, result.UserId);
    }

    [Fact]
    public async Task ConcurrentRequests_FetchOnce()
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        Trend(SimklType.Movie, 2001);
        var detail = _client.Block("detail:Movie:1");
        var trending = _client.Block("trending:Movie:");

        var personalCalls = Enumerable.Range(0, 5).Select(_ => PersonalAsync()).ToArray();
        var trendingCalls = Enumerable.Range(0, 5).Select(_ => TrendingAsync()).ToArray();
        await UntilAsync(() => _client.Calls.Contains("detail:Movie:1") && _client.Calls.Contains("trending:Movie:"));
        detail.SetResult();
        trending.SetResult();

        Assert.All(await Task.WhenAll(personalCalls), result => Assert.Equal([1001], Ids(result!)));
        Assert.All(await Task.WhenAll(trendingCalls), result => Assert.Equal([2001], Ids(result!)));
        Assert.Equal(4, _client.Calls.Count);
        Assert.Equal(2, _scored.Count);
    }

    [Theory]
    [InlineData("switched off")]
    [InlineData("official plugin missing")]
    public async Task Disabled_ReturnsNullWithoutCalls(string reason)
    {
        Watched(_user, Seed(1));
        _client.Suggest(1, Movie(1001));
        Trend(SimklType.Movie, 1001);
        TurnOff(reason);

        Assert.Null(await PersonalAsync());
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
        Watched(_user, Seed(1), Seed(2));
        _client.Suggest(1, Movie(1001));
        _client.Suggest(2, Movie(1002));
        var release = _client.Block("detail:Movie:1");
        var pending = PersonalAsync();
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
        Watched(_user, Seed(1));
        _client.Block("detail:Movie:1");
        _client.Block("trending:Movie:");
        var personal = PersonalAsync();
        var trending = TrendingAsync();
        await UntilAsync(() => _client.Calls.Contains("detail:Movie:1") && _client.Calls.Contains("trending:Movie:"));

        _service.Dispose();

        await Task.WhenAll(personal, trending).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(2, _client.Cancelled);
        var calls = _client.Calls.Count;
        await PersonalAsync();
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

    private static SimklRecommendation Movie(int tmdb, long? simkl = null) => new(Media(tmdb, simkl ?? tmdb), SimklType.Movie, null);

    private static SimklRecommendation Show(int tmdb) => new(Media(tmdb, tmdb), SimklType.Show, null);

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

    private Task<DiscoveryResult> SettledPersonalAsync() => SettledAsync(() => PersonalAsync());

    private Task<DiscoveryResult?> PersonalAsync(Guid? user = null) => _service.GetPersonalAsync(user ?? _user, TestContext.Current.CancellationToken);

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

    // Answers details and trending files, records every call by name, and can fail or hold any of them.
    private sealed class FakeClient : ISimklApiClient
    {
        private readonly Dictionary<long, SimklRecommendation[]> _suggestions = [];
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _blocks = new();
        private int _details;
        private int _cancelled;

        public ConcurrentQueue<string> Calls { get; } = new();

        public ConcurrentDictionary<string, Failure> Failures { get; } = new();

        public Dictionary<SimklType, SimklTrendingItem[]> Trending { get; } = [];

        public bool NotModified { get; set; }

        public string? Crash { get; set; }

        public int MostDetailsAtOnce { get; private set; }

        public int Cancelled => Volatile.Read(ref _cancelled);

        public void Suggest(long id, params SimklRecommendation[] titles) => _suggestions[id] = titles;

        public TaskCompletionSource Block(string call)
            => _blocks[call] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SimklResult<SimklDetail>> GetDetailAsync(SimklType type, long simklId, CancellationToken ct)
        {
            MostDetailsAtOnce = Math.Max(MostDetailsAtOnce, Interlocked.Increment(ref _details));
            try
            {
                var failure = await AnswerAsync($"detail:{type}:{simklId}", ct);
                return failure is { } problem
                    ? new(problem.Outcome, RetryAfter: problem.RetryAfter)
                    : new(SimklOutcome.Ok, new SimklDetail(Media(0, simklId), null, _suggestions.GetValueOrDefault(simklId, [])));
            }
            finally
            {
                Interlocked.Decrement(ref _details);
            }
        }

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
