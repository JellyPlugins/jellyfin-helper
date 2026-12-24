using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;

/// <summary>Titles watched according to SIMKL stay out of generated, scored and cached Discovery lists.</summary>
[Collection("ConfigOverride")]
public sealed class SeerrDiscoverySimklFilterTests : IDisposable
{
    private readonly Guid _user = Guid.NewGuid();
    private readonly WatchedTitles _watched = new();
    private readonly Mock<IWatchHistoryService> _history = new();
    private readonly Mock<IDiscoveryFeedbackStore> _feedback = new();
    private readonly Mock<ILibraryManager> _library = TestMockFactory.CreateLibraryManager();
    private readonly Mock<IPluginLogService> _pluginLog = new();
    private readonly ScriptedHttpHandler _handler = new() { EmptyStandardDiscoveryRoutes = true };
    private readonly string _directory = Path.Join(Path.GetTempPath(), "jfh-simkl-filter-" + Guid.NewGuid().ToString("N"));
    private readonly DiscoveryCacheService _cache;
    private readonly PerUserEnsembleRegistry _registry;

    public SeerrDiscoverySimklFilterTests()
    {
        ControllerTestFactory.InitializePluginInstance();
        ControllerTestFactory.ResetPluginConfiguration();
        Plugin.Instance!.Configuration.SeerrUrl = "https://seerr.example.com";
        Plugin.Instance.Configuration.SeerrApiKey = "test-key";
        Plugin.Instance.Configuration.RecommendationsTaskMode = TaskMode.Activate;

        Directory.CreateDirectory(_directory);
        _cache = new DiscoveryCacheService(_pluginLog.Object, Mock.Of<ILogger<DiscoveryCacheService>>(), Path.Join(_directory, "discovery.json"));
        _registry = new PerUserEnsembleRegistry(
            new EnsembleScoringStrategy(
                new LearnedScoringStrategy(null, Mock.Of<ILogger<LearnedScoringStrategy>>()),
                new HeuristicScoringStrategy(genrePenaltyFloor: 1.0),
                new NeuralScoringStrategy(null, Mock.Of<ILogger<NeuralScoringStrategy>>()),
                logger: Mock.Of<ILogger<EnsembleScoringStrategy>>()),
            null,
            null,
            new EnsembleBlendBounds(EnsembleScoringStrategy.DefaultAlphaMin, EnsembleScoringStrategy.DefaultAlphaMax, EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            _pluginLog.Object);

        var profile = new UserWatchProfile
        {
            UserId = _user,
            UserName = "tester",
            WatchedMovieCount = 5,
            GenreDistribution = new Dictionary<string, int> { ["Action"] = 10 }
        };
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile> { profile });
        _history.Setup(h => h.GetAllUserIds()).Returns([_user]);
        _history.Setup(h => h.GetUserWatchProfile(_user)).Returns(profile);
        _history.Setup(h => h.GetUserParentalPolicy(It.IsAny<Guid>())).Returns((Available: true, MaximumRating: (int?)null));
        _history.Setup(h => h.GetSeriesEpisodeCounts()).Returns(new Dictionary<Guid, int>());
        _feedback.Setup(f => f.GetDismissedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
        _feedback.Setup(f => f.GetRequestedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        foreach (var id in Enumerable.Range(1, 5))
        {
            ReturnsDetail(id);
        }
    }

    public void Dispose()
    {
        _registry.Dispose();
        _cache.Dispose();
        _handler.Dispose();
        ControllerTestFactory.ResetPluginConfiguration();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Generation_SkipsSimklWatched()
    {
        ReturnsGenrePage(1, 2);
        _watched.Set(_user, Item(SimklType.Movie, tmdb: 1));

        await Service().GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);

        Assert.Equal([2], Ids(Assert.Single(_cache.Load())));
        Assert.Equal(1, _watched.Reads);
    }

    [Fact]
    public async Task Generation_SkipsTitleWhoseImdbIdArrivesWithItsDetails()
    {
        // The search page has no IMDb id, and an anime movie in the history can be matched by nothing else.
        ReturnsGenrePage(1, 2);
        ReturnsDetail(1, "tt0112159");
        _watched.Set(_user, AnimeMovie("tt0112159"));

        await Service().GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);

        Assert.Equal([2], Ids(Assert.Single(_cache.Load())));
    }

    [Fact]
    public async Task Generation_ReplacesWatchedTitleKnownOnlyFromItsStatusCheck()
    {
        var before = await GeneratePoolBeyondTheDetailBudgetAsync();
        var watched = before.Recommendations.First(card => card.TitleMetadata is null);
        _watched.Set(_user, AnimeMovie(ImdbOf(watched.TmdbId)));
        _watched.Reads = 0;

        await Service().GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);

        var after = Assert.Single(_cache.Load());
        Assert.DoesNotContain(watched.TmdbId, Ids(after));
        Assert.Equal(before.Recommendations.Count, after.Recommendations.Count);
        var replacement = Assert.Single(after.Recommendations, card => !Ids(before).Contains(card.TmdbId));
        Assert.True(replacement.AvailabilityVerified);
        Assert.Equal(1, _watched.Reads);
    }

    [Fact]
    public async Task Serving_HidesTitleKnownOnlyFromItsStatusCheckAfterACacheRoundTrip()
    {
        var generated = await GeneratePoolBeyondTheDetailBudgetAsync();
        var watched = generated.Recommendations.First(card => card.TitleMetadata is null);
        using var reopened = new DiscoveryCacheService(_pluginLog.Object, Mock.Of<ILogger<DiscoveryCacheService>>(), Path.Join(_directory, "discovery.json"));
        var cached = Assert.Single(reopened.Load());
        Assert.Contains(watched.TmdbId, Ids(cached));

        _watched.Set(_user, AnimeMovie(ImdbOf(watched.TmdbId)));

        Assert.Equal(Ids(cached).Where(id => id != watched.TmdbId), Ids(Service().FilterConsumedItems(_user, cached)));
    }

    [Fact]
    public async Task Generation_KeepsTheCardWhenItsStatusCheckFails()
    {
        ReturnsGenrePage(1);
        _handler.RegisterResponse(HttpMethod.Get, "/movie/1", HttpStatusCode.InternalServerError, "{}");
        _watched.Set(_user, AnimeMovie("tt0112159"));

        await Service().GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);

        Assert.False(Assert.Single(Assert.Single(_cache.Load()).Recommendations).AvailabilityVerified);
    }

    [Fact]
    public void Serving_MatchesTheCardsOwnTvdbId()
    {
        _watched.Set(_user, Item(SimklType.Show, tvdb: 76885));
        var series = Card(1, "tv");
        series.TvdbId = 76885;
        var movie = Card(2);
        movie.TvdbId = 76885;

        Assert.Equal([2], Ids(Service().FilterConsumedItems(_user, Cards(series, movie))));
    }

    [Fact]
    public async Task ExternalScoring_SkipsSimklWatched()
    {
        _watched.Set(_user, Item(SimklType.Movie, tmdb: 1), AnimeMovie("tt0112159"), Item(SimklType.Show, tvdb: 76885));
        var service = Service();

        var result = await service.ScoreExternalCandidatesAsync(
            _user,
            [
                Candidate(1),
                Candidate(2, imdb: "tt0112159"),
                Candidate(3, "tv", tvdb: 76885),
                Candidate(4),
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal([4], Ids(result!));
        Assert.Equal(1, _watched.Reads);
    }

    [Fact]
    public async Task ExternalScoring_SkipsTitleWhoseImdbIdArrivesWithItsDetails()
    {
        ReturnsDetail(1, "tt0112159");
        _watched.Set(_user, AnimeMovie("tt0112159"));

        var result = await Service().ScoreExternalCandidatesAsync(_user, [Candidate(1), Candidate(2)], TestContext.Current.CancellationToken);

        Assert.Equal([2], Ids(result!));
    }

    [Fact]
    public async Task ExternalScoring_MatchesTheSourcesOwnImdbIdEvenWhenTheMetadataCacheRejectsIt()
    {
        // The cache drops metadata that does not come from a provider it knows.
        _watched.Set(_user, AnimeMovie("tt0112159"));

        var result = await Service(metadata: new TitleMetadataCache()).ScoreExternalCandidatesAsync(
            _user, [Candidate(1, imdb: "tt0112159"), Candidate(2)], TestContext.Current.CancellationToken);

        Assert.Equal([2], Ids(result!));
    }

    [Fact]
    public async Task Serving_HidesTitleWatchedAfterCaching()
    {
        var service = Service();
        var scored = await service.ScoreExternalCandidatesAsync(_user, [Candidate(1), Candidate(2)], TestContext.Current.CancellationToken);
        Assert.Equal([1, 2], Ids(scored!).Order());

        _watched.Set(_user, Item(SimklType.Movie, tmdb: 1));
        _watched.Reads = 0;
        var served = service.FilterConsumedItems(_user, scored!);

        Assert.Equal([2], Ids(served));
        Assert.Equal(1, _watched.Reads);
        Assert.Equal(2, scored!.Recommendations.Count);
    }

    [Fact]
    public void Serving_MatchesByImdbWhenTmdbMissing()
    {
        _watched.Set(_user, AnimeMovie("tt0112159"), Item(SimklType.Show, tvdb: 76885));

        var served = Service().FilterConsumedItems(_user, Cards(
            Card(1, metadata: Links(1, "movie", imdb: "tt0112159")),
            Card(2, "tv", Links(2, "tv", tvdb: 76885)),
            Card(3, metadata: Links(3, "movie", imdb: "tt0133093")),
            Card(4)));

        Assert.Equal([3, 4], Ids(served));
    }

    [Fact]
    public void Serving_IgnoresIdsOfAnotherTitle()
    {
        _watched.Set(_user, AnimeMovie("tt0112159"));

        var served = Service().FilterConsumedItems(_user, Cards(
            Card(1, metadata: Links(99, "movie", imdb: "tt0112159")),
            Card(2, metadata: Links(2, "tv", imdb: "tt0112159"))));

        Assert.Equal([1, 2], Ids(served));
    }

    [Fact]
    public void Serving_MatchesByImdbKnownOnlyToTheMetadataCache()
    {
        var metadata = new TitleMetadataCache();
        metadata.Store(Plugin.Instance!.Configuration, Links(1, "movie", imdb: "tt0112159"), null);
        _watched.Set(_user, AnimeMovie("tt0112159"));

        Assert.Equal([2], Ids(Service(metadata: metadata).FilterConsumedItems(_user, Cards(Card(1), Card(2)))));
    }

    [Fact]
    public async Task PlanToWatch_StaysVisible()
    {
        _watched.Set(_user, Item(SimklType.Movie, status: "plantowatch", tmdb: 1, imdb: "tt0112159"));
        var service = Service();

        var scored = await service.ScoreExternalCandidatesAsync(_user, [Candidate(1, imdb: "tt0112159")], TestContext.Current.CancellationToken);

        Assert.Equal([1], Ids(scored!));
        Assert.Equal([1], Ids(service.FilterConsumedItems(_user, scored!)));
    }

    [Fact]
    public async Task OtherUsersHistory_IsIgnored()
    {
        _watched.Set(Guid.NewGuid(), Item(SimklType.Movie, tmdb: 1));
        var service = Service();

        var scored = await service.ScoreExternalCandidatesAsync(_user, [Candidate(1)], TestContext.Current.CancellationToken);

        Assert.Equal([1], Ids(scored!));
        Assert.Equal([1], Ids(service.FilterConsumedItems(_user, scored!)));
    }

    [Fact]
    public async Task WatchedLookupThrows_OtherFiltersStillApply()
    {
        _watched.Failure = new InvalidOperationException("Secret Movie Title");
        _feedback.Setup(f => f.GetDismissedItems(_user)).Returns(new HashSet<(int, string)> { (1, "movie") });
        var service = Service();

        var scored = await service.ScoreExternalCandidatesAsync(_user, [Candidate(1), Candidate(2)], TestContext.Current.CancellationToken);
        var served = service.FilterConsumedItems(_user, Cards(Card(1), Card(2)));

        Assert.Equal([2], Ids(scored!));
        Assert.Equal([2], Ids(served));
        Assert.False(served.RefreshDeferred);
        var warnings = _pluginLog.Invocations.Where(call => call.Method.Name == nameof(IPluginLogService.LogWarning)).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.All(warnings, call => Assert.DoesNotContain(call.Arguments, value => value?.ToString()?.Contains("Secret", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task GetUnavailableTitles_CombinesEverySource()
    {
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns([new Movie { Id = Guid.NewGuid(), Path = "/media/owned.mkv", ProviderIds = new() { ["Tmdb"] = "1" } }]);
        _feedback.Setup(f => f.GetRequestedItems(_user)).Returns(new HashSet<(int, string)> { (2, "movie") });
        _feedback.Setup(f => f.GetPendingRequestedItems(_user)).Returns(new HashSet<(int, string)> { (3, "movie") });
        _feedback.Setup(f => f.GetDismissedItems(_user)).Returns(new HashSet<(int, string)> { (4, "tv") });
        Assert.True(_cache.Save([Cards(Card(5))]));
        _watched.Set(_user, Item(SimklType.Movie, tmdb: 6), AnimeMovie("tt0112159"), Item(SimklType.Show, tvdb: 76885));

        var unavailable = await Service().GetUnavailableTitlesAsync(
            _user,
            [
                Candidate(1), Candidate(2), Candidate(3), Candidate(4, "tv"), Candidate(5), Candidate(6),
                Candidate(7, imdb: "tt0112159"), Candidate(8, "tv", tvdb: 76885), Candidate(9),
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [(1, "movie"), (2, "movie"), (3, "movie"), (4, "tv"), (5, "movie"), (6, "movie"), (7, "movie"), (8, "tv")],
            unavailable!.Order());
        Assert.Empty(_handler.Requests);
        Assert.Equal(1, _watched.Reads);
    }

    [Fact]
    public async Task GetUnavailableTitles_IsNullWhenFeedbackCannotBeRead()
    {
        var folder = Path.Join(_directory, "feedback");
        using (var written = new DiscoveryFeedbackStore(_pluginLog.Object, Mock.Of<ILogger<DiscoveryFeedbackStore>>(), folder))
        {
            written.RecordDismissed(_user, 1, "movie");
        }

        using var unreadable = new DiscoveryFeedbackStore(_pluginLog.Object, Mock.Of<ILogger<DiscoveryFeedbackStore>>(), folder)
        {
            OpenFeedbackRead = _ => throw new IOException("unavailable")
        };

        Assert.Null(await Service(unreadable).GetUnavailableTitlesAsync(_user, [Candidate(1)], TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("tt0112159", true)]
    [InlineData("tt0999999", false)]
    [InlineData(null, false)]
    public async Task RequiredImdbId_KeepsOnlyTheTitleSeerrConfirms(string? seerrImdb, bool kept)
    {
        ReturnsDetail(1, seerrImdb);
        var candidate = Candidate(1);
        candidate.RequiredImdbId = "tt0112159";

        var result = await Service(metadata: new TitleMetadataCache()).ScoreExternalCandidatesAsync(_user, [candidate, Candidate(2)], TestContext.Current.CancellationToken);

        int[] expected = kept ? [1, 2] : [2];
        Assert.Equal(expected, Ids(result!).Order());
    }

    [Theory]
    [InlineData("no-seerr")]
    [InlineData("detail-fails")]
    public async Task RequiredImdbId_IsDroppedWithoutSeerrsOwnRecord(string reason)
    {
        var candidate = Candidate(1, imdb: "tt0112159");
        candidate.RequiredImdbId = "tt0112159";
        if (reason == "no-seerr")
        {
            Plugin.Instance!.Configuration.SeerrUrl = string.Empty;
        }
        else
        {
            _handler.RegisterResponse(HttpMethod.Get, "/movie/1", HttpStatusCode.InternalServerError, "{}");
        }

        var result = await Service().ScoreExternalCandidatesAsync(_user, [candidate, Candidate(2)], TestContext.Current.CancellationToken);

        Assert.Equal([2], Ids(result!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredImdbId_DoesNotCostAnotherRowOfTheSameTitleItsPlace(bool requiredFirst)
    {
        ReturnsDetail(1, "tt0999999");
        var unconfirmed = Candidate(1);
        unconfirmed.RequiredImdbId = "tt0112159";
        var plain = Candidate(1);
        plain.SimklPath = "movies/1";

        var result = await Service().ScoreExternalCandidatesAsync(_user, requiredFirst ? [unconfirmed, plain] : [plain, unconfirmed], TestContext.Current.CancellationToken);

        Assert.Equal("movies/1", Assert.Single(result!.Recommendations).SimklPath);
    }

    [Fact]
    public async Task SimklPath_ReachesTheCardAndItsCopies()
    {
        var candidate = Candidate(1);
        candidate.SimklPath = "movies/53536/some-slug";

        var result = await Service().ScoreExternalCandidatesAsync(_user, [candidate, Candidate(2)], TestContext.Current.CancellationToken);

        var card = result!.Recommendations.Single(item => item.TmdbId == 1);
        Assert.Equal("movies/53536/some-slug", card.SimklPath);
        Assert.Equal("movies/53536/some-slug", card.Clone().SimklPath);
        Assert.Contains("movies/53536/some-slug", System.Text.Json.JsonSerializer.Serialize(card), StringComparison.Ordinal);
        Assert.DoesNotContain("SimklPath", System.Text.Json.JsonSerializer.Serialize(result.Recommendations.Single(item => item.TmdbId == 2)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SimklCard_KeepsItsIdsAndGenresAndIsHiddenWhenWatchedLaterByImdb()
    {
        Plugin.Instance!.Configuration.SimklSourcingEnabled = true;
        Plugin.Instance.Configuration.SeerrUrl = string.Empty;
        var candidate = SimklMapper.Map(
            new SimklTrendingItem(new SimklMedia("Show", 2020, new SimklIds(9, null, 1, 76885, "tt0112159")), null, null, 8, ["Drama"]),
            SimklType.Show,
            DateTime.UtcNow.AddMinutes(-1))!;
        var service = Service(metadata: new TitleMetadataCache());

        var scored = await service.ScoreExternalCandidatesAsync(_user, [candidate], TestContext.Current.CancellationToken);

        var card = Assert.Single(scored!.Recommendations);
        Assert.Equal(("tt0112159", 76885), (card.TitleMetadata!.ImdbId, card.TitleMetadata.TvdbId));
        Assert.Equal(["Drama"], card.Genres);

        _watched.Set(_user, Item(SimklType.Show, imdb: "tt0112159"));
        Assert.Empty(service.FilterConsumedItems(_user, scored).Recommendations);
    }

    private static int[] Ids(DiscoveryResult result) => result.Recommendations.Select(item => item.TmdbId).ToArray();

    private static string ImdbOf(int id) => "tt" + (1_000_000 + id);

    // The candidates that get details turn out to be available already, so the pool holds cards without details,
    // whose ids were seen only by the status check.
    private async Task<DiscoveryResult> GeneratePoolBeyondTheDetailBudgetAsync()
    {
        var ids = Enumerable.Range(1, SeerrDiscoveryService.CreditsEnrichmentBudget * 3).ToArray();
        ReturnsGenrePage(ids);
        foreach (var id in ids)
        {
            ReturnsDetail(id, ImdbOf(id), available: id <= SeerrDiscoveryService.CreditsEnrichmentBudget);
        }

        await Service().GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var pool = Assert.Single(_cache.Load());
        Assert.Contains(pool.Recommendations, card => card.TitleMetadata is null);
        return pool;
    }

    private static SimklHistoryItem Item(SimklType type, string status = "completed", int tmdb = 0, int tvdb = 0, string? imdb = null)
        => new(1, type, null, status, null, null, tmdb, tvdb, imdb, true);

    private static SimklHistoryItem AnimeMovie(string imdb)
        => new(1, SimklType.Anime, "movie", "completed", null, null, 0, 0, imdb, true);

    private static TitleMetadataSnapshot Links(int tmdb, string mediaType, string? imdb = null, int tvdb = 0)
        => new() { TmdbId = tmdb, MediaType = mediaType, ImdbId = imdb, TvdbId = tvdb, FetchedAtUtc = DateTime.UtcNow };

    private static ExternalDiscoveryCandidate Candidate(int id, string mediaType = "movie", string? imdb = null, int tvdb = 0) => new()
    {
        TmdbId = id,
        MediaType = mediaType,
        Title = "Title " + id,
        Year = 2020,
        VoteAverage = 7.5,
        Popularity = 50,
        GenreIds = [28],
        SourceRank = id,
        TitleMetadata = imdb is null && tvdb == 0 ? null : Links(id, mediaType, imdb, tvdb)
    };

    private static DiscoveryRecommendation Card(int id, string mediaType = "movie", TitleMetadataSnapshot? metadata = null)
        => new() { TmdbId = id, MediaType = mediaType, TitleMetadata = metadata };

    private DiscoveryResult Cards(params DiscoveryRecommendation[] cards)
        => new() { UserId = _user, GeneratedAt = DateTime.UtcNow, Recommendations = [.. cards] };

    private void ReturnsGenrePage(params int[] ids)
        => _handler.RegisterResponse(HttpMethod.Get, "/genre/28?page=1", HttpStatusCode.OK, "{\"results\":["
            + string.Join(',', ids.Select(id => $$"""{"id":{{id}},"title":"Title {{id}}","voteAverage":{{(id <= SeerrDiscoveryService.CreditsEnrichmentBudget ? 9 : 8)}},"popularity":50,"genreIds":[28],"releaseDate":"2023-01-01"}"""))
            + "]}");

    private void ReturnsDetail(int id, string? imdb = null, bool available = false)
    {
        foreach (var mediaType in new[] { "movie", "tv" })
        {
            _handler.RegisterResponse(HttpMethod.Get, $"/{mediaType}/{id}", HttpStatusCode.OK, $$"""{"id":{{id}},"genres":[{"id":28}],"voteAverage":7,"mediaInfo":{"status":{{(available ? SeerrMediaStatus.Available : 1)}} },"externalIds":{"imdbId":"{{imdb}}"} }""");
        }
    }

    private SeerrDiscoveryService Service(IDiscoveryFeedbackStore? feedback = null, TitleMetadataCache? metadata = null)
    {
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
        return new SeerrDiscoveryService(
            new(http.Object, _history.Object, Mock.Of<IArrIntegrationService>(), _library.Object),
            new(_registry, _cache, feedback ?? _feedback.Object),
            new(_pluginLog.Object, TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()),
            new(TitleMetadataCache: metadata))
        {
            SimklWatched = _watched
        };
    }

    private sealed class WatchedTitles : ISimklWatchedTitles
    {
        private readonly Dictionary<Guid, SimklWatchedSet> _sets = [];

        public int Reads { get; set; }

        public Exception? Failure { get; set; }

        public void Set(Guid user, params SimklHistoryItem[] items) => _sets[user] = SimklWatchedSet.Create(items);

        public SimklWatchedSet Get(Guid userId)
        {
            Reads++;
            return Failure is null ? _sets.GetValueOrDefault(userId, SimklWatchedSet.Empty) : throw Failure;
        }
    }
}
