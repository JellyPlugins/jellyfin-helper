using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>SIMKL request shapes, response parsing and rate-limit behaviour against a stub handler.</summary>
public sealed class SimklApiClientTests : IDisposable
{
    private const string Token = "simkl_at_secret-token-value";
    private static readonly Guid UserId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly List<Seen> _requests = [];
    private readonly List<string> _log = [];
    private readonly List<HttpClient> _clients = [];
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond = (_, _) => Task.FromResult(Json("{}"));
    private ProviderRequestCoordinator? _coordinator;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }

        _coordinator?.Dispose();
    }

    [Theory]
    [InlineData("activities", "/sync/activities", "", "Simkl")]
    [InlineData("library", "/sync/all-items/movies", "", "SimklImport")]
    [InlineData("library-status", "/sync/all-items/shows/plantowatch", "", "SimklImport")]
    [InlineData("library-anime", "/sync/all-items/anime", "", "SimklImport")]
    [InlineData("changes", "/sync/all-items", "date_from=2026-05-08T14%3A23%3A11Z&", "SimklImport")]
    [InlineData("ids", "/sync/all-items", "extended=simkl_ids_only&", "SimklImport")]
    [InlineData("ratings", "/sync/ratings", "date_from=2026-05-08T14%3A23%3A11Z&", "SimklImport")]
    [InlineData("account", "/users/settings", "", "Simkl")]
    public async Task AccountCalls_UseTheExactPathQueryAndToken(string call, string path, string query, string clientName)
    {
        var client = Create();

        await CallAsync(client, call);

        var seen = Assert.Single(_requests);
        Assert.Equal("https://api.simkl.com" + path, seen.Uri.GetLeftPart(UriPartial.Path));
        Assert.Equal("?" + query + RequiredQuery(), seen.Uri.Query);
        Assert.Equal("Bearer " + Token, seen.Authorization);
        Assert.Equal("account:11111111222233334444555555555555", seen.Scope);
        Assert.Equal(clientName, seen.Client);
    }

    [Theory]
    [InlineData(SimklType.Movie, "/movies/53434")]
    [InlineData(SimklType.Show, "/tv/53434")]
    [InlineData(SimklType.Anime, "/anime/53434")]
    public async Task Detail_UsesThePublicRouteWithoutAToken(SimklType type, string path)
    {
        var client = Create();

        await client.GetDetailAsync(type, 53434, Ct);

        var seen = Assert.Single(_requests);
        Assert.Equal("https://api.simkl.com" + path + "?" + RequiredQuery(), seen.Uri.AbsoluteUri);
        Assert.Null(seen.Authorization);
        Assert.Equal("catalog", seen.Scope);
        Assert.Equal("Simkl", seen.Client);
    }

    [Theory]
    [InlineData(SimklType.Movie, "movies")]
    [InlineData(SimklType.Show, "tv")]
    [InlineData(SimklType.Anime, "anime")]
    public async Task Trending_UsesTheCdnWithoutAToken(SimklType type, string segment)
    {
        _respond = (_, _) =>
        {
            var response = Json("[]");
            response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
            return Task.FromResult(response);
        };
        var client = Create();

        var result = await client.GetTrendingAsync(type, null, Ct);

        var seen = Assert.Single(_requests);
        Assert.Equal($"https://data.simkl.in/discover/trending/{segment}/week_100.json?{RequiredQuery()}", seen.Uri.AbsoluteUri);
        Assert.Null(seen.Authorization);
        Assert.Null(seen.IfNoneMatch);
        Assert.Equal("cdn", seen.Scope);
        Assert.Equal(SimklOutcome.Ok, result.Outcome);
        Assert.Equal("\"v2\"", result.ETag);
        Assert.Empty(result.Data!);
    }

    [Fact]
    public async Task Trending_NotModified_SendsAndKeepsTheETag()
    {
        _respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        var client = Create();

        var result = await client.GetTrendingAsync(SimklType.Movie, "W/\"v1\"", Ct);

        Assert.Equal("W/\"v1\"", Assert.Single(_requests).IfNoneMatch);
        Assert.Equal(SimklOutcome.NotModified, result.Outcome);
        Assert.Equal("W/\"v1\"", result.ETag);
        Assert.Null(result.Data);
    }

    [Fact]
    public async Task Trending_ParsesItemsAndSkipsBadRows()
    {
        _respond = (_, _) => Task.FromResult(Json("""
            [ 5, {"title":"no ids"},
              {"title":"The Drama","release_date":"03/26/2026","anime_type":"tv","overview":"o",
               "ids":{"simkl_id":2533163,"slug":"the-drama","tmdb":"1148540"},
               "ratings":{"simkl":{"rating":7.37}},"genres":["Comedy",3,"Drama"]} ]
            """));
        var client = Create();

        var result = await client.GetTrendingAsync(SimklType.Movie, null, Ct);

        var item = Assert.Single(result.Data!);
        Assert.Equal(new SimklIds(2533163, "the-drama", 1148540, 0, null), item.Media.Ids);
        Assert.Equal("The Drama", item.Media.Title);
        Assert.Equal(2026, item.Media.Year);
        Assert.Equal("tv", item.AnimeType);
        Assert.Equal("o", item.Overview);
        Assert.Equal(7.37, item.Rating);
        Assert.Equal(["Comedy", "Drama"], item.Genres);
    }

    [Fact]
    public async Task Library_ParsesQuotedAndBareIdsAndBothSimklKeys()
    {
        _respond = (_, _) => Task.FromResult(Json("""
            {
              "movies":[{"status":"completed","user_rating":9,"last_watched_at":"2026-05-15T00:13:09Z",
                         "movie":{"title":"The Matrix","year":1999,"ids":{"simkl":"53992","slug":"the-matrix","tmdb":"603","tvdb":169,"imdb":"tt0133093"}}}],
              "shows":[{"status":"watching","user_rating":null,"last_watched_at":null,
                        "show":{"title":"Charmed","ids":{"simkl_id":297,"tmdb":1981,"tvdb":"70626","imdb":"../x","slug":"a/b"}}}],
              "anime":[{"status":"completed","anime_type":"tv","show":{"ids":{"simkl":37089,"tmdb":"abc","tvdb":-4}}}]
            }
            """));
        var client = Create();

        var result = await client.GetLibraryAsync(UserId, Token, SimklType.Movie, null, Ct);

        Assert.Equal(SimklOutcome.Ok, result.Outcome);
        var movie = Assert.Single(result.Data!.Movies);
        Assert.Equal("completed", movie.Status);
        Assert.Equal(9, movie.UserRating);
        Assert.Equal(new DateTime(2026, 5, 15, 0, 13, 9, DateTimeKind.Utc), movie.LastWatchedAt);
        Assert.Equal(DateTimeKind.Utc, movie.LastWatchedAt!.Value.Kind);
        Assert.Equal("The Matrix", movie.Media.Title);
        Assert.Equal(1999, movie.Media.Year);
        Assert.Equal(new SimklIds(53992, "the-matrix", 603, 169, "tt0133093"), movie.Media.Ids);
        var show = Assert.Single(result.Data.Shows);
        Assert.Null(show.UserRating);
        Assert.Null(show.LastWatchedAt);
        Assert.Equal(new SimklIds(297, null, 1981, 70626, null), show.Media.Ids);
        var anime = Assert.Single(result.Data.Anime);
        Assert.Equal("tv", anime.AnimeType);
        Assert.Equal(new SimklIds(37089, null, 0, 0, null), anime.Media.Ids);
    }

    [Fact]
    public async Task Library_SkipsMalformedRowsAndKeepsIdsOnlyRows()
    {
        _respond = (_, _) => Task.FromResult(Json("""
            {"movies":[null, 3, {"status":"completed"}, {"movie":{"ids":{"simkl":0}}}, {"movie":{"ids":{"simkl":"x"}}},
                       {"movie":{"ids":{"simkl":7}},"user_rating":77}]}
            """));
        var client = Create();

        var result = await client.GetLibraryIdsAsync(UserId, Token, Ct);

        var item = Assert.Single(result.Data!.Movies);
        Assert.Equal(7, item.Media.Ids.Simkl);
        Assert.Equal(string.Empty, item.Status);
        Assert.Null(item.UserRating);
    }

    [Fact]
    public async Task Library_EmptyObject_GivesEmptyLists()
    {
        var client = Create();

        var result = await client.GetLibraryChangesAsync(UserId, Token, "2026-05-08T14:23:11Z", Ct);

        Assert.Equal(SimklOutcome.Ok, result.Outcome);
        Assert.Empty(result.Data!.Movies);
        Assert.Empty(result.Data.Shows);
        Assert.Empty(result.Data.Anime);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"movies\":{}}")]
    [InlineData("{\"movies\":[")]
    public async Task Library_MalformedDocument_Fails(string body)
    {
        _respond = (_, _) => Task.FromResult(Json(body));
        var client = Create();

        var result = await client.GetLibraryIdsAsync(UserId, Token, Ct);

        Assert.Equal(SimklOutcome.Failed, result.Outcome);
        Assert.Null(result.Data);
    }

    // SIMKL's answer to older client ids when nothing matches. The ids-only call is covered above: there it fails.
    [Theory]
    [InlineData("null", SimklOutcome.Ok)]
    [InlineData("", SimklOutcome.Failed)]
    [InlineData("[]", SimklOutcome.Failed)]
    [InlineData("{\"movies\":null}", SimklOutcome.Failed)]
    [InlineData("{\"error\":\"x\"}", SimklOutcome.Failed)]
    public async Task Library_BareNull_IsEmptyExceptForIds(string body, SimklOutcome expected)
    {
        _respond = (_, _) => Task.FromResult(Json(body));
        var client = Create();

        SimklResult<SimklLibrary>[] results =
        [
            await client.GetLibraryAsync(UserId, Token, SimklType.Anime, null, Ct),
            await client.GetLibraryAsync(UserId, Token, SimklType.Movie, "dropped", Ct),
            await client.GetLibraryChangesAsync(UserId, Token, "2026-05-08T14:23:11Z", Ct),
            await client.GetRatingChangesAsync(UserId, Token, "2026-05-08T14:23:11Z", Ct),
        ];

        Assert.All(results, result =>
        {
            Assert.Equal(expected, result.Outcome);
            Assert.Equal(expected == SimklOutcome.Ok, result.Data is { Movies.Count: 0, Shows.Count: 0, Anime.Count: 0 });
        });
    }

    [Fact]
    public async Task Activities_ExposeTheAllTimestampAndDetectChanges()
    {
        const string before = """{"all":"2026-05-01T00:00:00Z","movies":{"rated_at":"a","removed_from_list":null},"anime":{"removed_from_list":"a"}}""";
        const string rated = """{"all":"2026-05-02T00:00:00Z","movies":{"rated_at":"b","removed_from_list":null},"anime":{"removed_from_list":"a"}}""";
        const string removed = """{"all":null,"movies":{"rated_at":"a","removed_from_list":null},"anime":{"removed_from_list":"b"}}""";
        var bodies = new Queue<string>([before, rated, removed]);
        _respond = (_, _) => Task.FromResult(Json(bodies.Dequeue()));
        var client = Create();

        var first = (await client.GetActivitiesAsync(UserId, Token, Ct)).Data!;
        var second = (await client.GetActivitiesAsync(UserId, Token, Ct)).Data!;
        var third = (await client.GetActivitiesAsync(UserId, Token, Ct)).Data!;

        Assert.Equal("2026-05-01T00:00:00Z", first.All);
        Assert.Equal(before, first.Raw.GetRawText());
        Assert.True(second.RatingsChanged(first));
        Assert.False(second.RemovedChanged(first));
        Assert.True(third.RemovedChanged(first));
        Assert.False(third.RatingsChanged(first));
        Assert.Equal(string.Empty, third.All);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task Activities_WithoutAnAllField_Fail(string body)
    {
        _respond = (_, _) => Task.FromResult(Json(body));
        var client = Create();

        Assert.Equal(SimklOutcome.Failed, (await client.GetActivitiesAsync(UserId, Token, Ct)).Outcome);
    }

    [Theory]
    [InlineData("""{"account":{"id":12345}}""", SimklOutcome.Ok, 12345)]
    [InlineData("""{"account":{"id":"12345"}}""", SimklOutcome.Ok, 12345)]
    [InlineData("""{"account":{"id":0}}""", SimklOutcome.Failed, 0)]
    [InlineData("""{"user":{}}""", SimklOutcome.Failed, 0)]
    public async Task AccountId_ComesFromAccountId(string body, SimklOutcome outcome, long id)
    {
        _respond = (_, _) => Task.FromResult(Json(body));
        var client = Create();

        var result = await client.GetAccountIdAsync(UserId, Token, Ct);

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(id, result.Data);
    }

    [Fact]
    public async Task Detail_ParsesRecommendations()
    {
        _respond = (_, _) => Task.FromResult(Json("""
            {"title":"Frieren","year":2023,"anime_type":"tv","ids":{"simkl":100},
             "users_recommendations":[
               {"title":"A","year":2020,"type":"anime","anime_type":"movie","ids":{"simkl":1}},
               {"title":"B","type":"movie","ids":{"simkl":2}},
               {"title":"C","type":"tv","ids":{"simkl":3}},
               {"title":"no type","ids":{"simkl":4}},
               {"title":"no ids","type":"movie"}]}
            """));
        var client = Create();

        var result = await client.GetDetailAsync(SimklType.Anime, 100, Ct);

        Assert.Equal("Frieren", result.Data!.Media.Title);
        Assert.Equal("tv", result.Data.AnimeType);
        Assert.Equal(
            [(1L, SimklType.Anime, "movie"), (2L, SimklType.Movie, null), (3L, SimklType.Show, null), (4L, SimklType.Anime, null)],
            result.Data.UsersRecommendations.Select(r => (r.Media.Ids.Simkl, r.Type, r.AnimeType)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Detail_NonPositiveId_IsNeverRequested(long id)
    {
        var client = Create();

        var result = await client.GetDetailAsync(SimklType.Movie, id, Ct);

        Assert.Equal(SimklOutcome.Failed, result.Outcome);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task StatusAndDateFrom_AreEscaped()
    {
        var client = Create();

        await client.GetLibraryAsync(UserId, Token, SimklType.Show, "a/b?c", Ct);
        await client.GetLibraryChangesAsync(UserId, Token, "2026-05-08T14:23:11+01:00&x=1", Ct);

        Assert.Equal("/sync/all-items/shows/a%2Fb%3Fc", _requests[0].Uri.AbsolutePath);
        Assert.StartsWith("?date_from=2026-05-08T14%3A23%3A11%2B01%3A00%26x%3D1&client_id=", _requests[1].Uri.Query, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(400, """{"error":"max_items"}""", SimklOutcome.TooLarge)]
    [InlineData(400, """{"error":"other"}""", SimklOutcome.Failed)]
    [InlineData(401, """{"error":"user_token_failed"}""", SimklOutcome.Unauthorized)]
    [InlineData(304, "", SimklOutcome.NotModified)]
    [InlineData(500, "", SimklOutcome.Failed)]
    [InlineData(302, "", SimklOutcome.Failed)]
    [InlineData(429, "nope", SimklOutcome.Failed)]
    public async Task Status_MapsToOutcome(int status, string body, SimklOutcome outcome)
    {
        _respond = (_, _) => Task.FromResult(Json(body, (HttpStatusCode)status));
        var client = Create();

        var result = await client.GetLibraryIdsAsync(UserId, Token, Ct);

        Assert.Equal(outcome, result.Outcome);
        Assert.Single(_requests);
    }

    [Theory]
    [InlineData("user_limit_exceeded")]
    [InlineData("app_limit_exceeded")]
    public async Task DailyLimit_CarriesTheFullWait_AndTheNextCallStaysLocal(string error)
    {
        _respond = (_, _) => Task.FromResult(Limited(error, 45000));
        var client = Create(throughPipeline: true);

        var result = await client.GetActivitiesAsync(UserId, Token, Ct);
        var next = await client.GetActivitiesAsync(UserId, Token, Ct);
        await client.GetActivitiesAsync(Guid.NewGuid(), Token, Ct);

        Assert.Equal(SimklOutcome.DailyLimit, result.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(45000), result.RetryAfter);
        Assert.Equal(SimklOutcome.Failed, next.Outcome);
        Assert.True(next.RetryAfter > TimeSpan.FromMinutes(59));
        Assert.Equal(2, _requests.Count); // The first user's second call was refused; the other user's went out.
    }

    [Fact]
    public async Task RateLimit_IsRetriedOnce_ThroughTheCooldown()
    {
        _respond = (_, _) => Task.FromResult(_requests.Count == 1 ? Limited("rate_limit", 45000) : Json("""{"account":{"id":5}}"""));
        var client = Create(throughPipeline: true);

        var result = await client.GetAccountIdAsync(UserId, Token, Ct);

        Assert.Equal(SimklOutcome.Ok, result.Outcome);
        Assert.Equal(5, result.Data);
        Assert.Equal(2, _requests.Count);
        Assert.True(_requests[1].At - _requests[0].At >= TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task RateLimit_Twice_Fails()
    {
        _respond = (_, _) => Task.FromResult(Limited("rate_limit", 45000));
        var clock = new SkipDelayTimeProvider();
        var client = Create(clock: clock);

        var result = await client.GetActivitiesAsync(UserId, Token, Ct);

        Assert.Equal(SimklOutcome.Failed, result.Outcome);
        Assert.Equal(2, _requests.Count);
        Assert.Contains(clock.Delays, delay => delay >= TimeSpan.FromSeconds(1) && delay < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RateLimitWait_DoesNotHoldTheAccountGate()
    {
        var clock = new SkipDelayTimeProvider { Hold = delay => delay >= TimeSpan.FromSeconds(1) };
        _respond = (request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/sync/activities" ? Limited("rate_limit", 1) : Json("{}"));
        var client = Create(clock: clock);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var waiting = client.GetActivitiesAsync(UserId, Token, cancel.Token);
        var other = await client.GetLibraryIdsAsync(Guid.NewGuid(), Token, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(SimklOutcome.Ok, other.Outcome);
        Assert.False(waiting.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task AccountCalls_NeverOverlap_AndStartsAreSpaced()
    {
        var active = 0;
        var most = 0;
        _respond = async (_, token) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref active));
            await Task.Delay(150, token);
            Interlocked.Decrement(ref active);
            return Json("{}");
        };
        var client = Create();

        await Task.WhenAll(
            client.GetLibraryIdsAsync(UserId, Token, Ct),
            client.GetLibraryIdsAsync(Guid.NewGuid(), Token, Ct));

        Assert.Equal(1, most);

        _respond = (_, _) => Task.FromResult(Json("{}"));
        await client.GetLibraryIdsAsync(UserId, Token, Ct);
        await client.GetLibraryIdsAsync(UserId, Token, Ct);
        Assert.True(_requests[3].At - _requests[2].At >= TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using var cancel = new CancellationTokenSource();
        _respond = async (_, token) =>
        {
            await cancel.CancelAsync();
            token.ThrowIfCancellationRequested();
            return Json("{}");
        };
        var client = Create(throughPipeline: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetActivitiesAsync(UserId, Token, cancel.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailingCall_IsLoggedWithoutTheToken(bool throws)
    {
        _respond = (_, _) => throws
            ? throw new HttpRequestException("boom " + Token)
            : Task.FromResult(Json(Token, HttpStatusCode.InternalServerError));
        var client = Create();

        var result = await client.GetActivitiesAsync(UserId, Token, Ct);

        Assert.Equal(SimklOutcome.Failed, result.Outcome);
        Assert.Contains("/sync/activities", Assert.Single(_log), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token-value", _log[0], StringComparison.Ordinal);
    }

    // A lone surrogate parses as JSON but cannot be turned into a .NET string.
    [Fact]
    public async Task Library_UnreadableString_CostsOnlyThatValueOrRow()
    {
        _respond = (_, _) => Task.FromResult(Json("""
            {"movies":[{"movie":{"title":"\ud800","ids":{"simkl":1,"slug":"\udc00"}},"status":"\ud800","last_watched_at":"\ud800"},
                       {"movie":{"ids":{"simkl":"\ud800"}}},
                       {"movie":{"title":"Good","ids":{"simkl":2}}}]}
            """));
        var client = Create();

        var result = await client.GetLibraryIdsAsync(UserId, Token, Ct);

        Assert.Equal(SimklOutcome.Ok, result.Outcome);
        Assert.Equal([(1L, (string?)null), (2L, "Good")], result.Data!.Movies.Select(m => (m.Media.Ids.Simkl, m.Media.Title)));
        Assert.Equal(string.Empty, result.Data.Movies[0].Status);
        Assert.Null(result.Data.Movies[0].Media.Ids.Slug);
    }

    [Fact]
    public async Task Trending_UnreadableString_KeepsTheOtherValues()
    {
        _respond = (_, _) => Task.FromResult(Json("""[{"overview":"\ud800","genres":["\ud800","Drama"],"ids":{"simkl_id":1}}]"""));
        var client = Create();

        var result = await client.GetTrendingAsync(SimklType.Movie, null, Ct);

        var item = Assert.Single(result.Data!);
        Assert.Null(item.Overview);
        Assert.Equal(["Drama"], item.Genres);
    }

    [Fact]
    public async Task Activities_UnreadableString_DoesNotThrowOnComparison()
    {
        _respond = (_, _) => Task.FromResult(Json("""{"all":"a","movies":{"rated_at":"\ud800"}}"""));
        var client = Create();

        var activities = (await client.GetActivitiesAsync(UserId, Token, Ct)).Data!;

        Assert.False(activities.RatingsChanged(activities));
    }

    [Theory]
    [InlineData("""{"error":"user_token_failed"}""")]
    [InlineData("""{"code":200,"message":"ok"}""")]
    [InlineData("""{"movies":null}""")]
    [InlineData("""{"movies":[],"shows":"x"}""")]
    public async Task Library_ObjectWithoutALibrary_Fails(string body)
    {
        _respond = (_, _) => Task.FromResult(Json(body));
        var client = Create();

        var result = await client.GetLibraryIdsAsync(UserId, Token, Ct);

        Assert.Equal(SimklOutcome.Failed, result.Outcome);
        Assert.Null(result.Data);
    }

    [Fact]
    public async Task AccountCalls_AreSpacedFromTheEndOfThePreviousOne()
    {
        var firstEnded = DateTime.MaxValue;
        _respond = async (_, token) =>
        {
            if (_requests.Count == 1)
            {
                await Task.Delay(200, token);
                firstEnded = DateTime.UtcNow;
            }

            return Json("{}");
        };
        var client = Create();

        await client.GetLibraryIdsAsync(UserId, Token, Ct);
        await client.GetLibraryIdsAsync(UserId, Token, Ct);

        Assert.True(_requests[1].At - firstEnded >= TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task PreconditionFailed_PausesEveryApiCallForAnHour_ButNotTheCdn()
    {
        var clock = new ManualClock();
        _respond = (request, _) =>
        {
            if (_requests.Count == 1)
            {
                return Task.FromResult(Json("""{"error":"client_id_failed"}""", HttpStatusCode.PreconditionFailed));
            }

            return Task.FromResult(Json(request.RequestUri!.Host == "data.simkl.in" ? "[]" : "{}"));
        };
        var client = Create(clock: clock);

        var first = await client.GetLibraryIdsAsync(UserId, Token, Ct);
        var otherUser = await client.GetLibraryIdsAsync(Guid.NewGuid(), Token, Ct);
        var detail = await client.GetDetailAsync(SimklType.Movie, 53434, Ct);
        var trending = await client.GetTrendingAsync(SimklType.Movie, null, Ct);

        Assert.All(
            [(first.Outcome, first.RetryAfter), (otherUser.Outcome, otherUser.RetryAfter), (detail.Outcome, detail.RetryAfter)],
            result => Assert.Equal((SimklOutcome.Failed, (TimeSpan?)TimeSpan.FromHours(1)), result));
        Assert.Equal(SimklOutcome.Ok, trending.Outcome);
        Assert.Equal(2, _requests.Count);

        clock.Now += TimeSpan.FromMinutes(59);
        var stillBlocked = await client.GetActivitiesAsync(UserId, Token, Ct);

        Assert.Equal(TimeSpan.FromMinutes(1), stillBlocked.RetryAfter);
        Assert.Equal(2, _requests.Count);

        clock.Now += TimeSpan.FromMinutes(1);
        var resumed = await client.GetLibraryIdsAsync(UserId, Token, Ct);

        Assert.Equal(SimklOutcome.Ok, resumed.Outcome);
        Assert.Equal(3, _requests.Count);
        var warning = Assert.Single(_log);
        Assert.Contains("412", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token-value", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("53434", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreconditionFailed_AlsoStopsACallAlreadyQueued()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _respond = async (_, _) =>
        {
            await release.Task;
            return Json("{}", HttpStatusCode.PreconditionFailed);
        };
        var client = Create();

        var first = client.GetLibraryIdsAsync(UserId, Token, Ct);
        var queued = client.GetLibraryIdsAsync(Guid.NewGuid(), Token, Ct);
        release.SetResult();
        await Task.WhenAll(first, queued).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(SimklOutcome.Failed, (await queued).Outcome);
        Assert.Single(_requests);
    }

    [Fact]
    public async Task PreconditionFailed_FromTheCdn_IsAnOrdinaryFailure()
    {
        _respond = (request, _) => Task.FromResult(
            request.RequestUri!.Host == "data.simkl.in" ? Json("{}", HttpStatusCode.PreconditionFailed) : Json("{}"));
        var client = Create();

        var trending = await client.GetTrendingAsync(SimklType.Movie, null, Ct);
        var library = await client.GetLibraryIdsAsync(UserId, Token, Ct);

        Assert.Equal(SimklOutcome.Failed, trending.Outcome);
        Assert.Null(trending.RetryAfter);
        Assert.Equal(SimklOutcome.Ok, library.Outcome);
    }

    // The coordinator admits three calls per scope, so a fourth would wait there, past any earlier block check.
    [Fact]
    public async Task PreconditionFailed_StopsDetailCallsAlreadyWaiting()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _respond = async (_, _) =>
        {
            var first = _requests.Count == 1;
            await release.Task;
            return Json("{}", first ? HttpStatusCode.PreconditionFailed : HttpStatusCode.OK);
        };
        var client = Create(throughPipeline: true);

        var calls = Enumerable.Range(1, 5).Select(id => client.GetDetailAsync(SimklType.Movie, id, Ct)).ToArray();
        release.SetResult();
        var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Single(_requests);
        Assert.All(results, result =>
        {
            Assert.Equal(SimklOutcome.Failed, result.Outcome);
            Assert.True(result.RetryAfter > TimeSpan.FromMinutes(59));
        });
    }

    [Fact]
    public async Task DetailCalls_NeverOverlap_AndStartsAreSpaced()
    {
        var active = 0;
        var most = 0;
        var firstEnded = DateTime.MaxValue;
        _respond = async (_, token) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref active));
            await Task.Delay(150, token);
            Interlocked.Decrement(ref active);
            if (_requests.Count == 1)
            {
                firstEnded = DateTime.UtcNow;
            }

            return Json("{}");
        };
        var client = Create();

        await Task.WhenAll(client.GetDetailAsync(SimklType.Movie, 1, Ct), client.GetDetailAsync(SimklType.Show, 2, Ct));

        Assert.Equal(1, most);
        Assert.True(_requests[1].At - firstEnded >= TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task DetailCall_DoesNotWaitForARunningAccountCall()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _respond = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/sync/all-items")
            {
                await release.Task;
            }

            return Json("{}");
        };
        var client = Create();

        var import = client.GetLibraryIdsAsync(UserId, Token, Ct);
        await client.GetDetailAsync(SimklType.Movie, 1, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.False(import.IsCompleted);
        Assert.Equal(2, _requests.Count);
        release.SetResult();
        await import;
    }

    private static string RequiredQuery()
        => $"client_id={OfficialSimklPluginReader.ClientId}&app-name=jellyfin-helper&app-version={SimklApi.AppVersion}";

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body) };

    private static HttpResponseMessage Limited(string error, int retryAfter)
    {
        var response = Json($$"""{"error":"{{error}}"}""", HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfter));
        return response;
    }

    private static Task CallAsync(ISimklApiClient client, string call) => call switch
    {
        "activities" => client.GetActivitiesAsync(UserId, Token, Ct),
        "library" => client.GetLibraryAsync(UserId, Token, SimklType.Movie, null, Ct),
        "library-status" => client.GetLibraryAsync(UserId, Token, SimklType.Show, "plantowatch", Ct),
        "library-anime" => client.GetLibraryAsync(UserId, Token, SimklType.Anime, null, Ct),
        "changes" => client.GetLibraryChangesAsync(UserId, Token, "2026-05-08T14:23:11Z", Ct),
        "ids" => client.GetLibraryIdsAsync(UserId, Token, Ct),
        "ratings" => client.GetRatingChangesAsync(UserId, Token, "2026-05-08T14:23:11Z", Ct),
        _ => client.GetAccountIdAsync(UserId, Token, Ct),
    };

    // throughPipeline adds the coordinator and the 429 handler in their production order.
    private SimklApiClient Create(bool throughPipeline = false, TimeProvider? clock = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        if (throughPipeline)
        {
            _coordinator = new ProviderRequestCoordinator(new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8)));
        }

        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns((string name) =>
        {
            HttpMessageHandler handler = new SimklStubHandler((request, token) =>
            {
                lock (_requests)
                {
                    _requests.Add(new Seen(
                        request.RequestUri!,
                        request.Headers.Authorization?.ToString(),
                        request.Headers.TryGetValues("If-None-Match", out var tags) ? string.Join(',', tags) : null,
                        request.Options.TryGetValue(ProviderRequestCoordinator.ScopeDiscriminatorKey, out var scope) ? scope : null,
                        name,
                        DateTime.UtcNow));
                }

                return _respond(request, token);
            });
            if (_coordinator is not null)
            {
                handler = new ProviderResilienceHandler(_coordinator, "simkl")
                {
                    InnerHandler = new SimklRateLimitHandler { InnerHandler = handler },
                };
            }

            var client = new HttpClient(handler);
            _clients.Add(client);
            return client;
        });

        var pluginLog = new Mock<IPluginLogService>();
        pluginLog.Setup(value => value.LogWarning(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>(), It.IsAny<ILogger?>()))
            .Callback((string _, string message, Exception? exception, ILogger? _) => _log.Add(message + exception));
        return new SimklApiClient(factory.Object, pluginLog.Object, TestMockFactory.CreateLogger<SimklApiClient>().Object, clock);
    }

    private sealed record Seen(Uri Uri, string? Authorization, string? IfNoneMatch, string? Scope, string Client, DateTime At);

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Completes every delay at once (or holds the chosen ones), so no test waits out a rate limit.
    private sealed class SkipDelayTimeProvider : TimeProvider
    {
        private readonly Lock _sync = new();

        public List<TimeSpan> Delays { get; } = [];

        public Func<TimeSpan, bool> Hold { get; init; } = _ => false;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_sync)
            {
                Delays.Add(dueTime);
            }

            return base.CreateTimer(callback, state, Hold(dueTime) ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, period);
        }
    }
}
