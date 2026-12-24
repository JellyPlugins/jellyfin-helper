using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;

/// <summary>
///     Tests the full GenerateDiscoveryRecommendationsAsync pipeline of SeerrDiscoveryService: the guard ladder (null config, not-configured, task-mode gates, no active profiles), the per-user generate->dedup->pre-score->enrich->score ->persist path, the child-account genre routing, language queries,.
/// </summary>
[Collection("ConfigOverride")]
public sealed class SeerrDiscoveryServiceGenerationTests : IDisposable
{
    // TMDb genre ids the child-account branch always queries (Family/Animation/Kids).
    private const int TmdbGenreFamily = 10751;
    private const int TmdbGenreAnimation = 16;
    private const int TmdbGenreTvKids = 10762;

    private readonly ScriptedHttpHandler _handler;
    private readonly Mock<IHttpClientFactory> _httpFactory;
    private readonly Mock<IWatchHistoryService> _history;
    private readonly Mock<IArrIntegrationService> _arr;
    private readonly Mock<IDiscoveryFeedbackStore> _feedbackStore;
    private readonly Mock<ILibraryManager> _libraryManager;
    private readonly Mock<ILinkedChildrenService> _linkedChildren = new();
    private readonly DiscoveryCacheService _cache;
    private readonly string _cacheFilePath;
    private readonly PerUserEnsembleRegistry _perUserRegistry;
    private readonly SeerrDiscoveryService _sut;
    private readonly TitleMetadataCache _titleMetadata;
    private readonly ServerConfiguration _serverConfiguration = new() { PreferredMetadataLanguage = "" };
    private readonly OffsetClock _metadataClock = new();

    private sealed class InlineProgress(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitFutureRatingCannotBorrowPlaybackFreshnessForTheActualPersonalSeedQuery(bool ratingOnlyCopy)
    {
        var captured = DateTime.UtcNow;
        var profile = NewProfile();
        var future = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 90, Played = true, PlayCount = 100,
            UserRating = 9, LastPlayedDate = captured.AddDays(1), Genres = ["Action"], Tags = ["pirate", "friendship"]
        };
        var past = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 91, Played = true, PlayCount = 1,
            LastPlayedDate = captured.AddDays(-1), Genres = ["Action"], Tags = ["pirate", "friendship"]
        };
        profile.WatchedItems.Add(future);
        profile.WatchedItems.Add(past);
        if (ratingOnlyCopy)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 90, UserRating = 9,
                LastPlayedDate = captured, Genres = ["Action"], Tags = ["pirate", "friendship"]
            });
        }

        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        _history.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, (int?)null));
        _handler.ResponseOverride = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path.EndsWith("/recommendations", StringComparison.Ordinal)
                ? BuildDiscoverJson([28], Candidate(501, 8))
                : "{\"results\":[],\"pageInfo\":{\"results\":0}}";
            if (path.EndsWith("/501", StringComparison.Ordinal)) body = "{\"id\":501,\"voteAverage\":8,\"genres\":[{\"id\":28,\"name\":\"Action\"}]}";
            return Task.FromResult(_handler.CreateResponse(HttpStatusCode.OK, body));
        };
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var queries = _handler.Requests.Where(request => request.Path.Contains("/recommendations", StringComparison.Ordinal)).ToArray();
        Assert.InRange(queries.Length, 1, 3);
        Assert.Contains("/api/v1/movie/91/recommendations", queries[0].Path, StringComparison.Ordinal);
        var result = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(501, Assert.Single(result.Recommendations).TmdbId);
        Assert.InRange(result.GeneratedAt, captured, DateTime.UtcNow);
        Assert.Equal(captured.AddDays(1), future.LastPlayedDate);
        Assert.Equal(100, future.PlayCount);
        Assert.Equal(9, future.UserRating);
        Assert.Equal(captured.AddDays(-1), past.LastPlayedDate);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(404, false)]
    [InlineData(429, false)]
    [InlineData(503, false)]
    [InlineData(200, true)]
    [InlineData(404, true)]
    [InlineData(429, true)]
    [InlineData(503, true)]
    public async Task FailedGenreRetrievalRetainsTheOriginalPoolWhileConfirmedEmptyRetrievalClearsIt(int status, bool child)
    {
        var profile = NewProfile();
        profile.MaxParentalRating = child ? 6 : null;
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = child ? ["Animation", "Kids"] : ["Action"], LastPlayedDate = DateTime.UtcNow.AddDays(-1) });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetAllUserIds()).Returns([profile.UserId]);
        _history.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        _history.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, profile.MaxParentalRating));
        var generated = DateTime.UtcNow.AddDays(-2);
        var country = string.IsNullOrWhiteSpace(_serverConfiguration.MetadataCountryCode) ? "*" : _serverConfiguration.MetadataCountryCode.Trim().ToUpperInvariant();
        Assert.True(await _cache.SaveAsync([new DiscoveryResult { UserId = profile.UserId, GeneratedAt = generated, Recommendations = [new() { TmdbId = 777, MediaType = "movie", Title = "old verified pool", CertificationScore = 0, CertificationPolicyCountry = country }] }], TestContext.Current.CancellationToken));
        _handler.ResponseOverride = (request, _) => Task.FromResult(_handler.CreateResponse(
            request.RequestUri!.AbsolutePath.Contains("/discover/", StringComparison.Ordinal) ? (HttpStatusCode)status : HttpStatusCode.OK,
            request.RequestUri.AbsolutePath.Contains("/discover/", StringComparison.Ordinal) ? "{\"results\":[]}" : "{\"results\":[],\"pageInfo\":{\"results\":0}}"));
        var progress = new List<double>();
        await _sut.GenerateDiscoveryForTaskAsync(new InlineProgress(value =>
        {
            progress.Add(value);
            throw new IOException("observer unavailable");
        }), TestContext.Current.CancellationToken);
        Assert.Equal([10, 90, 100], progress);
        Assert.Contains(_handler.Requests, request => request.Path.Contains("/discover/", StringComparison.Ordinal));
        var after = await _cache.LoadAsync(TestContext.Current.CancellationToken);
        if (status == 200)
        {
            Assert.Empty(after);
        }
        else
        {
            var retained = Assert.Single(after);
            Assert.Equal(generated, retained.GeneratedAt);
            Assert.Equal(777, Assert.Single(retained.Recommendations).TmdbId);
        }

        _feedbackStore.Verify(store => store.RecordGeneratedAsync(profile.UserId, It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryProfileUsesTheSameConnectionEvenWhenTheLiveSourceChangesAndReturnsBeforeCommit(bool certificates)
    {
        var first = NewProfile();
        var second = NewProfile();
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(first, second));
        _history.Setup(history => history.GetAllUserIds()).Returns([first.UserId, second.UserId]);
        var config = Plugin.Instance!.Configuration;
        config.SeerrSkipCertificateValidation = certificates;
        var url = config.SeerrUrl;
        var key = config.SeerrApiKey;
        var changed = false;
        var saved = false;
        var discoverReads = 0;
        _handler.ResponseOverride = (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(new Uri(url).Host, request.RequestUri!.Host);
            Assert.Equal(key, Assert.Single(request.Headers.GetValues("X-Api-Key")));
            var path = request.RequestUri.AbsolutePath;
            if (path.Contains("/discover/", StringComparison.Ordinal))
            {
                discoverReads++;
                if (!changed)
                {
                    changed = true;
                    config.SeerrUrl = "https://other.example.test";
                    config.SeerrApiKey = "other-source-key";
                    config.SeerrSkipCertificateValidation = !certificates;
                }

                return Task.FromResult(JsonResponse(BuildDiscoverJson([28], Enumerable.Range(601, 30).Select(id => Candidate(id, 8)).ToArray())));
            }

            return Task.FromResult(JsonResponse(int.TryParse(path.Split('/')[^1], out var id)
                ? $$"""{"id":{{id}},"genres":[{"id":28,"name":"Action"}],"credits":{"cast":[],"crew":[] } }"""
                : """{"results":[],"pageInfo":{"results":0}}"""));
        };
        _cache.BeforeSaveWait = () =>
        {
            Assert.True(changed);
            saved = true;
            config.SeerrUrl = url;
            config.SeerrApiKey = key;
            config.SeerrSkipCertificateValidation = certificates;
        };
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        Assert.True(saved);
        Assert.True(discoverReads >= 2);
        var results = await _cache.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new[] { first.UserId, second.UserId }.Order(), results.Select(result => result.UserId).Order());
        Assert.All(results, result => Assert.NotEmpty(result.Recommendations));
        Assert.All(results.SelectMany(result => result.Recommendations), item => Assert.InRange(item.TmdbId, 601, 630));
        var clientName = certificates ? "SeerrDiscoveryInsecure" : "SeerrDiscovery";
        var changedClientName = certificates ? "SeerrDiscovery" : "SeerrDiscoveryInsecure";
        _httpFactory.Verify(factory => factory.CreateClient(clientName), Times.AtLeast(2));
        _httpFactory.Verify(factory => factory.CreateClient(changedClientName), Times.Never);
        foreach (var user in new[] { first.UserId, second.UserId })
        {
            _feedbackStore.Verify(store => store.RecordGeneratedAsync(user, It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FreshGenerationCannotPersistAWithdrawnUserOrAnOldSeerrSource(bool enabledRoster, bool sourceChanges)
    {
        var profile = NewProfile();
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetAllUserIds()).Returns(enabledRoster ? [profile.UserId] : []);
        _history.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        RegisterGenreMovieResults(28, Enumerable.Range(601, 30).Select(id => Candidate(id, 8)).ToArray());
        var saveReached = false;
        if (enabledRoster)
        {
            var previous = new DiscoveryResult { UserId = profile.UserId, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 777, MediaType = "movie" }] };
            Assert.True(await _cache.SaveAsync([previous], TestContext.Current.CancellationToken));
            _cache.BeforeSaveWait = () =>
            {
                saveReached = true;
                if (sourceChanges) Plugin.Instance!.Configuration.SeerrUrl = "https://other.example.test";
            };
        }

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(enabledRoster, saveReached);
        if (sourceChanges)
        {
            Assert.Equal(777, Assert.Single(Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken)).Recommendations).TmdbId);
        }
        else if (enabledRoster)
        {
            var generated = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
            Assert.NotEmpty(generated.Recommendations);
            Assert.DoesNotContain(generated.Recommendations, candidate => candidate.TmdbId == 777);
            Assert.All(generated.Recommendations, candidate => Assert.InRange(candidate.TmdbId, 601, 630));
        }
        else
        {
            Assert.Empty(await _cache.LoadAsync(TestContext.Current.CancellationToken));
            Assert.Empty(_handler.Requests);
        }

        _feedbackStore.Verify(store => store.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), enabledRoster && !sourceChanges ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConfirmedDismissalCannotReturnThroughCachedBackfillOrTheNextFullGeneration(bool persistenceFails)
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-dismissal-generation-" + Guid.NewGuid().ToString("N"));
        var fail = false;
        using var feedback = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            RetryTimeProvider = new ControlledWaitTimeProvider(),
            WriteFeedback = (path, contents) =>
            {
                if (fail) throw new IOException("temporarily unwritable");
                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            }
        };
        _feedbackStore.Setup(store => store.GetDismissedItems(It.IsAny<Guid>())).Returns((Guid user) => feedback.GetDismissedItems(user));
        _feedbackStore.Setup(store => store.GetRequestedItems(It.IsAny<Guid>())).Returns((Guid user) => feedback.GetRequestedItems(user));
        _feedbackStore.Setup(store => store.GetPendingRequestedItems(It.IsAny<Guid>())).Returns((Guid user) => feedback.GetPendingRequestedItems(user));
        _feedbackStore.Setup(store => store.LoadForUser(It.IsAny<Guid>())).Returns((Guid user) => feedback.LoadForUser(user));
        _feedbackStore.Setup(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Returns((Guid user, string name, IReadOnlyList<DiscoveryRecommendation> items, DateTime? at, CancellationToken token) => feedback.RecordGeneratedAsync(user, name, items, at, token));
        var profile = NewProfile();
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        _history.Setup(history => history.GetUserParentalPolicy(It.IsAny<Guid>())).Returns((true, (int?)null));
        RegisterGenreMovieResults(28, Enumerable.Range(601, 30).Select(id => Candidate(id, 8)).ToArray());
        try
        {
            await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
            var first = Assert.Single(_cache.Load());
            Assert.Equal(20, first.Recommendations.Count);
            var rejected = first.Recommendations[0];
            var vector = rejected.ScoringFeatures!.ToVector();
            var score = rejected.Score;
            fail = persistenceFails;
            if (persistenceFails) Assert.Throws<IOException>(() => feedback.RecordDismissed(profile.UserId, rejected, first.GeneratedAt));
            else feedback.RecordDismissed(profile.UserId, rejected, first.GeneratedAt);
            var cached = _sut.FilterConsumedItems(profile.UserId, first).Recommendations.Take(SeerrDiscoveryService.MaxVisiblePerUser).ToArray();
            Assert.Equal(10, cached.Length);
            Assert.DoesNotContain(cached, item => item.TmdbId == rejected.TmdbId && item.MediaType == rejected.MediaType);
            Assert.Equal(20, first.Recommendations.Count);
            Assert.Equal(vector, rejected.ScoringFeatures.ToVector());
            Assert.Equal(score, rejected.Score);
            var separateMovieAndUser = new DiscoveryResult
            {
                UserId = profile.UserId,
                Recommendations = [new DiscoveryRecommendation { TmdbId = rejected.TmdbId, MediaType = "tv" }]
            };
            Assert.Single(_sut.FilterConsumedItems(profile.UserId, separateMovieAndUser).Recommendations);
            Assert.Empty(feedback.GetDismissedItems(Guid.NewGuid()));

            await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
            var next = Assert.Single(_cache.Load());
            Assert.Equal(20, next.Recommendations.Count);
            Assert.DoesNotContain(next.Recommendations, item => item.TmdbId == rejected.TmdbId && item.MediaType == rejected.MediaType);
            Assert.Equal(10, _sut.FilterConsumedItems(profile.UserId, next).Recommendations.Take(SeerrDiscoveryService.MaxVisiblePerUser).Count());
            if (persistenceFails) Assert.Throws<IOException>(() => feedback.LoadAll());
            else Assert.Equal(first.GeneratedAt, Assert.Single(feedback.LoadForUser(profile.UserId)!.Entries, item => item.TmdbId == rejected.TmdbId).ShownAtUtc);
            Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        }
        finally
        {
            feedback.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedEnabledProfileKeepsItsPoolWithoutKeepingDeletedUsersOrRepeatingGenerationFeedback(bool virtualOwned)
    {
        var missing = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var available = new UserWatchProfile { UserId = Guid.NewGuid() };
        _history.Setup(history => history.GetAllUserIds()).Returns([missing, available.UserId]);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(available));
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(
            [new Movie { Id = Guid.NewGuid(), Path = "/media/owned.mkv", IsVirtualItem = virtualOwned, ProviderIds = new() { ["Tmdb"] = "103" } }]);
        var generatedAt = DateTime.UtcNow.AddDays(-2);
        Assert.True(_cache.Save(
        [
            new DiscoveryResult { UserId = missing, GeneratedAt = generatedAt, Recommendations = [new DiscoveryRecommendation { TmdbId = 101, Title = "retained" }, new DiscoveryRecommendation { TmdbId = 103 }] },
            new DiscoveryResult { UserId = deleted, GeneratedAt = generatedAt, Recommendations = [new DiscoveryRecommendation { TmdbId = 102 }] }
        ]));
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var retained = Assert.Single(_cache.Load());
        Assert.Equal(missing, retained.UserId);
        Assert.Equal(generatedAt, retained.GeneratedAt);
        Assert.Contains(retained.Recommendations, item => item.TmdbId == 101);
        Assert.Equal(virtualOwned ? 2 : 1, retained.Recommendations.Count);
        Assert.Equal(virtualOwned, retained.Recommendations.Any(item => item.TmdbId == 103));
        _feedbackStore.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task ZeroProfilesPruneOnlyACompleteKnownRosterAndNeverGenerateOrRecordFeedback(bool rosterAvailable, bool dryRun, bool noEnabledUsers)
    {
        var enabled = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var generated = DateTime.UtcNow.AddDays(-2);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns([]);
        Guid[] enabledRoster = noEnabledUsers ? [] : [enabled];
        _history.Setup(history => history.GetAllUserIds()).Returns(rosterAvailable ? enabledRoster : null!);
        Plugin.Instance!.Configuration.RecommendationsTaskMode = dryRun ? TaskMode.DryRun : TaskMode.Activate;
        Assert.True(await _cache.SaveAsync([new() { UserId = enabled, GeneratedAt = generated }, new() { UserId = deleted, GeneratedAt = generated }], TestContext.Current.CancellationToken));
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var retained = await _cache.LoadAsync(TestContext.Current.CancellationToken);
        var shouldPrune = rosterAvailable && !dryRun;
        var prunedCount = noEnabledUsers ? 0 : 1;
        Assert.Equal(shouldPrune ? prunedCount : 2, retained.Count);
        if (retained.Count == 1) Assert.Equal(enabled, retained[0].UserId);
        Assert.All(retained, pool => Assert.Equal(generated, pool.GeneratedAt));
        Assert.Empty(_handler.Requests);
        _feedbackStore.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AUserPolicyChangeAtTheActualZeroProfileCacheGateDefersPruningInsteadOfPublishingAnObsoleteRoster()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var users = new Mock<IUserManager>();
        users.Setup(manager => manager.GetUsers()).Returns([user]);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Throws(new IOException("this enabled user's profile is unavailable"));
        var configuration = new Mock<IPluginConfigurationService>();
        configuration.Setup(service => service.GetConfiguration()).Returns(Plugin.Instance!.Configuration);
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv" }]);
        using var history = new WatchHistoryService(_libraryManager.Object, configuration.Object, users.Object, data.Object, Mock.Of<IPluginLogService>(), Mock.Of<ILogger<WatchHistoryService>>());
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
        var service = new SeerrDiscoveryService(
            new(factory.Object, history, _arr.Object, _libraryManager.Object),
            new(_perUserRegistry, _cache, _feedbackStore.Object),
            new(Mock.Of<IPluginLogService>(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()));
        var deleted = Guid.NewGuid();
        Assert.True(await _cache.SaveAsync([new() { UserId = user.Id }, new() { UserId = deleted }], TestContext.Current.CancellationToken));
        _cache.BeforeSaveWait = () => users.Raise(manager => manager.OnUserUpdated += null, new Jellyfin.Data.Events.GenericEventArgs<Jellyfin.Database.Implementations.Entities.User>(user));
        await service.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, (await _cache.LoadAsync(TestContext.Current.CancellationToken)).Count);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReenablingAUserDuringZeroProfileAcquisitionCannotCommitTheCapturedDisabledRoster(bool duringProfiles)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        var users = new Mock<IUserManager>();
        var acquisitions = 0;
        var reenabled = false;
        IEnumerable<Jellyfin.Database.Implementations.Entities.User> Roster()
        {
            var acquisition = ++acquisitions;
            yield return user;
            // The disabled row has already been filtered out. Publish the live
            // re-enable before that profile/roster acquisition returns its snapshot.
            if (acquisition == (duringProfiles ? 1 : 2))
            {
                user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, false);
                users.Raise(manager => manager.OnUserUpdated += null, new Jellyfin.Data.Events.GenericEventArgs<Jellyfin.Database.Implementations.Entities.User>(user));
                reenabled = true;
            }
        }

        users.Setup(manager => manager.GetUsers()).Returns(Roster);
        var configuration = new Mock<IPluginConfigurationService>();
        configuration.Setup(service => service.GetConfiguration()).Returns(Plugin.Instance!.Configuration);
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        using var history = new WatchHistoryService(_libraryManager.Object, configuration.Object, users.Object, Mock.Of<IUserDataManager>(), Mock.Of<IPluginLogService>(), Mock.Of<ILogger<WatchHistoryService>>());
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
        var service = new SeerrDiscoveryService(
            new(factory.Object, history, _arr.Object, _libraryManager.Object),
            new(_perUserRegistry, _cache, _feedbackStore.Object),
            new(Mock.Of<IPluginLogService>(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()));
        var generated = DateTime.UtcNow.AddDays(-2);
        Assert.True(await _cache.SaveAsync([new() { UserId = user.Id, GeneratedAt = generated, Recommendations = [new() { TmdbId = 700, MediaType = "tv", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .2 } }] }, new() { UserId = Guid.NewGuid(), GeneratedAt = generated }], TestContext.Current.CancellationToken));

        await service.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        Assert.True(reenabled);
        Assert.Equal(2, acquisitions);
        Assert.False(user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled));
        var retained = await _cache.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, retained.Count);
        var original = Assert.Single(retained, pool => pool.UserId == user.Id);
        Assert.Equal(generated, original.GeneratedAt);
        Assert.Equal(.2, Assert.Single(original.Recommendations).ScoringFeatures!.GenreSimilarity);
        Assert.Empty(_handler.Requests);
        _feedbackStore.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MetadataPublishedDuringOwnershipLookupCannotEscapeTheFinalDeliveryConsistencyGuard(bool duringLookup)
    {
        var user = Guid.NewGuid();
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        var config = Plugin.Instance?.Configuration ?? throw new InvalidOperationException("The test plugin must be initialized.");
        config.TraktSourcingEnabled = true;
        void Publish() => _titleMetadata.StoreSupplemental(config,
            new TitleMetadataSnapshot { TmdbId = 700, TvdbId = 901, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow },
            new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        if (!duringLookup) Publish();
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() =>
        {
            if (duringLookup) Publish();
            return [new Series { Id = Guid.NewGuid(), Path = "/media/owned", ProviderIds = new() { ["Tvdb"] = "901" } }];
        });
        var pool = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 700, MediaType = "tv" }, new() { TmdbId = 800, MediaType = "movie" }] };
        var delivered = _sut.FilterConsumedItems(user, pool);
        Assert.Equal(duringLookup ? 0 : 1, delivered.Recommendations.Count);
        if (!duringLookup) Assert.Equal(800, Assert.Single(delivered.Recommendations).TmdbId);
        Assert.Equal(2, pool.Recommendations.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AliasOwnershipNeedsOneCompatibleTypedIdentityAcrossBothCandidatesAndTheCurrentMetadataCache(bool directMatch, bool hiddenCompetingClaim)
    {
        var user = Guid.NewGuid();
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
        foreach (var id in new[] { 700, 701 }) _titleMetadata.StoreSupplemental(Plugin.Instance.Configuration,
            new TitleMetadataSnapshot { TmdbId = id, TvdbId = 901, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow }, new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        var local = new Series { Id = Guid.NewGuid(), Path = "/media/owned", ProviderIds = directMatch ? new() { ["Tmdb"] = "700", ["Tvdb"] = "999" } : new() { ["Tvdb"] = "901" } };
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([local]);
        var pool = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 700, MediaType = "tv" }] };
        if (!hiddenCompetingClaim) pool.Recommendations.Add(new() { TmdbId = 701, MediaType = "tv" });
        var delivered = _sut.FilterConsumedItems(user, pool);
        Assert.Equal(pool.Recommendations.Count - (directMatch ? 1 : 0), delivered.Recommendations.Count);
        Assert.Equal(!directMatch, delivered.Recommendations.Any(item => item.TmdbId == 700));
    }

    [Theory]
    [InlineData("trakt-withdrawn", false)]
    [InlineData("trakt-withdrawn", true)]
    [InlineData("seerr-reconfigured", false)]
    [InlineData("seerr-reconfigured", true)]
    [InlineData("reassigned", false)]
    [InlineData("reassigned", true)]
    [InlineData("unknown", false)]
    [InlineData("unknown", true)]
    public void ARetainedCardAliasCannotOverrideCurrentConfiguredOwnershipAndDirectTmdbStillWins(string boundary, bool directMatch)
    {
        var user = Guid.NewGuid();
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        var config = Plugin.Instance!.Configuration;
        config.TraktSourcingEnabled = true;
        var source = new MetadataSourceScope("trakt", "https://api.trakt.tv", "public-metadata");
        var sourceCache = new TitleMetadataCache();
        var metadata = new TitleMetadataSnapshot { TmdbId = 700, TvdbId = 901, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-2) };
        if (boundary == "seerr-reconfigured") sourceCache.Store(config, metadata);
        else sourceCache.StoreSupplemental(config, metadata, source, null);
        var original = sourceCache.Get(config, 700, "tv")!;
        if (boundary == "trakt-withdrawn") config.TraktSourcingEnabled = false;
        else if (boundary == "seerr-reconfigured") config.SeerrUrl = "https://replacement.example.test";
        else if (boundary == "reassigned") _titleMetadata.StoreSupplemental(config,
            new TitleMetadataSnapshot { TmdbId = 701, TvdbId = 901, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) }, source, null);

        Assert.Equal(boundary == "reassigned" ? 701 : (int?)null, _titleMetadata.Get(config, 0, "tv", 901)?.TmdbId);
        var local = new Series { Id = Guid.NewGuid(), Path = "/media/owned", ProviderIds = directMatch ? new() { ["Tmdb"] = "700", ["Tvdb"] = "999" } : new() { ["Tvdb"] = "901" } };
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([local]);
        var features = new CandidateFeatures { GenreSimilarity = .6, ContentFitSupport = .4 };
        var vector = features.ToVector();
        var card = new DiscoveryRecommendation { TmdbId = 700, MediaType = "tv", Score = .8, TitleMetadata = original, ScoringFeatures = features };
        var generated = DateTime.UtcNow.AddDays(-2);
        var pool = new DiscoveryResult { UserId = user, GeneratedAt = generated, Recommendations = [card, new() { TmdbId = 800, MediaType = "movie" }] };
        var delivered = _sut.FilterConsumedItems(user, pool);
        Assert.Equal(directMatch ? 1 : 2, delivered.Recommendations.Count);
        Assert.Equal(!directMatch, delivered.Recommendations.Any(item => item.TmdbId == 700));
        Assert.Contains(delivered.Recommendations, item => item.TmdbId == 800);
        Assert.Equal(2, pool.Recommendations.Count);
        Assert.Equal(generated, delivered.GeneratedAt);
        Assert.Same(original, card.TitleMetadata);
        Assert.Same(features, card.ScoringFeatures);
        Assert.Equal(vector, card.ScoringFeatures.ToVector());
        Assert.Equal(.8, card.Score);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("corroborated")]
    [InlineData("ambiguous")]
    [InlineData("conflicting")]
    [InlineData("virtual")]
    public void CurrentCompatibleAliasesCanEstablishUniqueOwnershipButUnknownConflictingOrVirtualCopiesCannot(string boundary)
    {
        var user = Guid.NewGuid();
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        var config = Plugin.Instance!.Configuration;
        config.TraktSourcingEnabled = true;
        var source = new MetadataSourceScope("trakt", "https://api.trakt.tv", "public-metadata");
        _titleMetadata.StoreSupplemental(config,
            new TitleMetadataSnapshot { TmdbId = 700, TvdbId = 901, ImdbId = "tt0000700", MediaType = "tv", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) }, source, null);
        _titleMetadata.StoreSupplemental(config,
            new TitleMetadataSnapshot { TmdbId = 701, TvdbId = 901, ImdbId = "tt0000701", MediaType = "tv", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) }, source, null);
        var providers = new Dictionary<string, string> { ["Tvdb"] = "901" };
        if (boundary != "ambiguous") providers["Imdb"] = boundary == "conflicting" ? "tt0000999" : "tt0000700";
        var local = new Series { Id = Guid.NewGuid(), Path = "/media/owned", ProviderIds = providers, IsVirtualItem = boundary == "virtual" };
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([local]);
        var pool = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 700, MediaType = "tv" }, new() { TmdbId = 800, MediaType = "movie" }] };
        var delivered = _sut.FilterConsumedItems(user, pool);
        Assert.Equal(boundary == "corroborated" ? 1 : 2, delivered.Recommendations.Count);
        Assert.Equal(boundary != "corroborated", delivered.Recommendations.Any(item => item.TmdbId == 700));
        Assert.Contains(delivered.Recommendations, item => item.TmdbId == 800);
        Assert.Equal(2, pool.Recommendations.Count);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnArrRosterRemovedDuringLoadingCannotEraseAStillEnabledUsersRetainedMovie(bool removed)
    {
        var user = Guid.NewGuid();
        var config = Plugin.Instance!.Configuration;
        config.RadarrInstances = [new ArrInstanceConfig { Url = "https://arr.example.test", ApiKey = "test-key" }];
        var available = new UserWatchProfile { UserId = Guid.NewGuid() };
        _history.Setup(history => history.GetAllUserIds()).Returns([user, available.UserId]);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(available));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<List<ArrMovie>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _arr.Setup(arr => arr.GetRadarrMoviesAsync("https://arr.example.test", "test-key", false, It.IsAny<CancellationToken>())).Returns(() => { entered.TrySetResult(); return reply.Task; });
        var generated = DateTime.UtcNow.AddDays(-1);
        var original = new DiscoveryResult { UserId = user, GeneratedAt = generated, Recommendations = [new() { TmdbId = 77, MediaType = "movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .7 } }, new() { TmdbId = 77, MediaType = "tv" }] };
        Assert.True(_cache.Save([original]));
        var generation = _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (removed) config.RadarrInstances = [];
            reply.TrySetResult([new ArrMovie { TmdbId = 77 }]);
            await generation.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var retained = Assert.Single(_cache.Load());
            Assert.Equal(generated, retained.GeneratedAt);
            Assert.Contains(retained.Recommendations, item => item.TmdbId == 77 && item.MediaType == "tv");
            Assert.Equal(removed, retained.Recommendations.Any(item => item.TmdbId == 77 && item.MediaType == "movie"));
            if (removed)
            {
                Assert.Equal(.7, Assert.Single(retained.Recommendations, item => item.MediaType == "movie").ScoringFeatures!.GenreSimilarity);
                await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
                Assert.Equal(2, Assert.Single(_cache.Load()).Recommendations.Count);
            }

            _arr.Verify(arr => arr.GetRadarrMoviesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
            _feedbackStore.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            reply.TrySetResult([]);
            await generation.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(1, 1, 3, .2)]
    [InlineData(5, 4, 6, .5)]
    [InlineData(9, 7, 9, .8)]
    public async Task GeneratedPersonalDiscoveryPersistsAndDeliversTheUsersSoftMovieSeriesMix(int seriesTenths, int minimumSeries, int maximumSeries, double expectedShare)
    {
        var profile = NewProfile();
        profile.WatchedItems.Clear();
        for (var i = 0; i < 40; i++) profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = i % 10 < seriesTenths ? "Episode" : "Movie", SeriesId = i % 10 < seriesTenths ? Guid.NewGuid() : null,
            Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-1), RuntimeTicks = TimeSpan.TicksPerHour, Genres = ["Drama"], Year = 2020
        });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        _history.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, (int?)null));
        _history.Setup(history => history.GetCurrentMediaTarget(profile.UserId)).Returns(() => MediaTypeBalance.TargetSeriesShare(profile));
        _handler.ResponseOverride = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/discover/", StringComparison.Ordinal))
            {
                var results = Enumerable.Range(1, 40).Select(id => new
                {
                    id, mediaType = id <= 20 ? "tv" : "movie", title = $"Synthetic {id}", name = $"Synthetic {id}",
                    voteAverage = 8, voteCount = 500, popularity = 100, genreIds = new[] { 18 }, releaseDate = "2020-01-01", firstAirDate = "2020-01-01"
                });
                return Task.FromResult(JsonResponse(System.Text.Json.JsonSerializer.Serialize(new { results })));
            }
            if (int.TryParse(path.Split('/')[^1], out var title)) return Task.FromResult(JsonResponse($$"""{"id":{{title}},"genres":[{"id":18}],"type":"Scripted"}"""));
            return Task.FromResult(JsonResponse("""{"results":[],"pageInfo":{"results":0}}"""));
        };
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var cached = Assert.Single(_cache.Load());
        Assert.Equal(expectedShare, cached.TargetSeriesShare.GetValueOrDefault(), 10);
        Assert.Equal(20, cached.Recommendations.Count);
        var visible = _sut.FilterConsumedItems(profile.UserId, cached).Recommendations.Take(SeerrDiscoveryService.MaxVisiblePerUser).ToArray();
        Assert.Equal(10, visible.Length);
        Assert.InRange(visible.Count(item => item.MediaType == "tv"), minimumSeries, maximumSeries);
        Assert.Equal(visible.OrderByDescending(item => item.Score), visible);
        Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    public SeerrDiscoveryServiceGenerationTests()
    {
        ControllerTestFactory.InitializePluginInstance();
        ControllerTestFactory.ResetPluginConfiguration();
        Plugin.Instance!.Configuration.SeerrUrl = "https://seerr.example.com";
        Plugin.Instance!.Configuration.SeerrApiKey = "test-api-key";
        Plugin.Instance!.Configuration.RecommendationsTaskMode = TaskMode.Activate;

        _handler = new ScriptedHttpHandler { EmptyStandardDiscoveryRoutes = true };
        foreach (var path in new[] { "/api/v1/discover/movies?page=1", "/api/v1/discover/tv?page=1", "/api/v1/discover/trending?mediaType=all&timeWindow=week&page=1" })
        {
            _handler.RegisterResponse(HttpMethod.Get, path, HttpStatusCode.OK, """{"results":[]}""");
        }

        _httpFactory = new Mock<IHttpClientFactory>();
        _httpFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(_handler, disposeHandler: false));

        _history = new Mock<IWatchHistoryService>();
        _history.Setup(history => history.GetAllUserIds()).Returns(() => _history.Object.GetAllUserWatchProfiles().Select(profile => profile.UserId).ToArray());
        _history.Setup(h => h.GetSeriesEpisodeCounts())
            .Returns(new Dictionary<Guid, int>());

        _arr = new Mock<IArrIntegrationService>();

        _feedbackStore = new Mock<IDiscoveryFeedbackStore>();
        // GenerateForUser reads these unconditionally; Moq's default null would NRE at .Count.
        _feedbackStore.Setup(f => f.GetDismissedItems(It.IsAny<Guid>()))
            .Returns(new HashSet<(int, string)>());
        _feedbackStore.Setup(f => f.GetRequestedItems(It.IsAny<Guid>()))
            .Returns(new HashSet<(int, string)>());

        var learned = new LearnedScoringStrategy(null, new Mock<ILogger<LearnedScoringStrategy>>().Object);
        var heuristic = new HeuristicScoringStrategy(genrePenaltyFloor: 1.0);
        var neural = new NeuralScoringStrategy(null, new Mock<ILogger<NeuralScoringStrategy>>().Object);
        var ensemble = new EnsembleScoringStrategy(
            learned, heuristic, neural, logger: new Mock<ILogger<EnsembleScoringStrategy>>().Object);

        var pluginLog = new Mock<IPluginLogService>();
        // Explicit temp file so Save() actually persists and RecordShown is reached.
        _cacheFilePath = Path.Join(Path.GetTempPath(), "JellyfinHelperDiscoveryGen_" + Guid.NewGuid() + ".json");
        _cache = new DiscoveryCacheService(
            pluginLog.Object, new Mock<ILogger<DiscoveryCacheService>>().Object, _cacheFilePath);

        var libraryManager = TestMockFactory.CreateLibraryManager();
        libraryManager.Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        _libraryManager = libraryManager;

        var perUserRegistry = new PerUserEnsembleRegistry(
            ensemble,
            null,
            null,
            new EnsembleBlendBounds(
                EnsembleScoringStrategy.DefaultAlphaMin,
                EnsembleScoringStrategy.DefaultAlphaMax,
                EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            pluginLog.Object);
        _perUserRegistry = perUserRegistry;

        var localization = new Mock<ILocalizationManager>();
        localization.Setup(l => l.GetRatingScore("6", "DE")).Returns(new ParentalRatingScore(6, null));
        localization.Setup(l => l.GetRatingScore("18", "DE")).Returns(new ParentalRatingScore(18, null));

        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(manager => manager.Configuration).Returns(_serverConfiguration);
        _titleMetadata = new TitleMetadataCache(server.Object, clock: _metadataClock);
        _sut = new SeerrDiscoveryService(
            new(_httpFactory.Object, _history.Object, _arr.Object, libraryManager.Object),
            new(perUserRegistry, _cache, _feedbackStore.Object),
            new(pluginLog.Object, TestFixtures.TestMockFactory.CreateSecretProtector(), TestFixtures.TestMockFactory.CreateVirtualItemDetector(), new Mock<ILogger<SeerrDiscoveryService>>().Object),
            new(Localization: localization.Object, ServerConfiguration: server.Object, LinkedChildren: _linkedChildren.Object, TitleMetadataCache: _titleMetadata))
        {
            Resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8)),
            SupplementalMetadata = new SupplementaryTitleMetadataService(_arr.Object, _titleMetadata, TestMockFactory.CreateSecretProtector(), pluginLog.Object, new Mock<ILogger<SupplementaryTitleMetadataService>>().Object)
            {
                MetadataLanguage = () => _serverConfiguration.PreferredMetadataLanguage
            }
        };
    }

    public void Dispose()
    {
        _perUserRegistry.Dispose();
        _handler.Dispose();
        _cache.Dispose();
        if (File.Exists(_cacheFilePath))
        {
            File.Delete(_cacheFilePath);
        }

        ControllerTestFactory.ResetPluginConfiguration();
    }

    // Guard ladder

    [Theory]
    [InlineData(false, false, "arr")]
    [InlineData(true, false, "arr")]
    [InlineData(true, true, "arr")]
    [InlineData(false, false, "trakt")]
    [InlineData(true, false, "trakt")]
    [InlineData(true, true, "trakt")]
    [InlineData(false, false, "simkl")]
    [InlineData(true, false, "simkl")]
    [InlineData(true, true, "simkl")]
    [InlineData(true, true, "expiry")]
    [InlineData(true, true, "revision")]
    [InlineData(true, true, "clock-back")]
    public async Task CarriedPoolsValidateSourceAndAliasEvidenceAfterTheCacheWaitAtTheActualCommit(bool withdraw, bool afterWait, string source)
    {
        var profile = NewProfile();
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, (int?)null));
        Plugin.Instance!.Configuration.RadarrInstances = source == "arr" ? [new ArrInstanceConfig { Url = "https://arr.example.test", ApiKey = "test-key" }] : [];
        if (source != "arr")
        {
            Plugin.Instance.Configuration.TraktSourcingEnabled = source != "simkl";
            Plugin.Instance.Configuration.SimklSourcingEnabled = source == "simkl";
            var acquired = DateTime.UtcNow.AddDays(-29);
            _titleMetadata.StoreSupplemental(Plugin.Instance.Configuration, new TitleMetadataSnapshot { TmdbId = 701, TvdbId = 901, MediaType = "tv", FetchedAtUtc = acquired, FieldFetchedAtUtc = System.Collections.Immutable.ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.TvdbId), acquired) }, source == "simkl" ? TitleMetadataCache.SimklSource : new("trakt", "https://api.trakt.tv", "public-metadata"), null);
            _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([new Series { Id = Guid.NewGuid(), Path = "/media/library-alias", ProviderIds = new() { ["Tvdb"] = "901" } }]);
        }

        _arr.Setup(arr => arr.GetRadarrMoviesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync([new ArrMovie { TmdbId = 701 }]);
        var prior = new DiscoveryResult
        {
            UserId = profile.UserId, UserName = profile.UserName, GeneratedAt = DateTime.UtcNow.AddDays(-1),
            Recommendations = [new() { TmdbId = 701, MediaType = "movie" }, new() { TmdbId = 701, MediaType = "tv" }, new() { TmdbId = 702, MediaType = "movie" }]
        };
        Assert.True(await _cache.SaveAsync([prior], TestContext.Current.CancellationToken));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseGeneration = new ManualResetEventSlim();
        var directory = Path.Join(Path.GetTempPath(), "jfh-native-carried-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(directory, "jellyfin-helper-feedback-recovery"));
        var feedbackWrites = 0;
        using var feedback = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            EnumerateRecoveryFiles = _ =>
            {
                entered.TrySetResult();
                releaseGeneration.Wait(TestContext.Current.CancellationToken);
                throw new IOException("Transient native feedback read requires carrying the original pool.");
            },
            WriteFeedback = (path, contents) =>
            {
                Interlocked.Increment(ref feedbackWrites);
                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            }
        };
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
        var service = new SeerrDiscoveryService(
            new(factory.Object, _history.Object, _arr.Object, _libraryManager.Object),
            new(_perUserRegistry, _cache, feedback),
            new(Mock.Of<IPluginLogService>(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()),
            new(TitleMetadataCache: _titleMetadata));
        var gate = (SemaphoreSlim)typeof(DiscoveryCacheService).GetField("_fileLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_cache)!;
        var generation = Task.Run(() => service.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        var held = false;
        Task<bool>? writer = null;
        var writerWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cache.BeforeSaveWait = () => writerWaiting.TrySetResult();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await gate.WaitAsync(TestContext.Current.CancellationToken);
            held = true;
            if (withdraw && !afterWait) WithdrawCarriedSourceEvidence(source);
            releaseGeneration.Set();
            await generation.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await writerWaiting.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            writer = (Task<bool>)typeof(DiscoveryCacheService).GetField("_pendingSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_cache)!;
            Assert.False(writer.IsCompleted);
            Assert.Equal(3, prior.Recommendations.Count);
            if (withdraw && afterWait) WithdrawCarriedSourceEvidence(source);
            gate.Release();
            held = false;
            Assert.True(await writer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            var committed = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(prior.GeneratedAt, committed.GeneratedAt);
            var excludedType = source == "arr" ? "movie" : "tv";
            var independentType = source == "arr" ? "tv" : "movie";
            Assert.Equal(withdraw, committed.Recommendations.Any(item => item.TmdbId == 701 && item.MediaType == excludedType));
            Assert.Contains(committed.Recommendations, item => item.TmdbId == 701 && item.MediaType == independentType);
            Assert.Contains(committed.Recommendations, item => item.TmdbId == 702);
            Assert.Equal(0, feedbackWrites);
            Assert.Null(feedback.LoadForUser(profile.UserId));
        }
        finally
        {
            releaseGeneration.Set();
            if (held) gate.Release();
            await generation.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (writer is not null) await writer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            feedback.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    private void WithdrawCarriedSourceEvidence(string source)
    {
        if (source == "arr") Plugin.Instance!.Configuration.RadarrInstances = [];
        else if (source == "simkl") Plugin.Instance!.Configuration.SimklSourcingEnabled = false;
        else if (source == "expiry") _metadataClock.Days = 2;
        else if (source == "clock-back") _metadataClock.Days = -1;
        else if (source == "revision") _titleMetadata.StoreSupplemental(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 701, TvdbId = 902, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow }, new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        else Plugin.Instance!.Configuration.TraktSourcingEnabled = false;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoveryPersistenceCannotBlockCompletionOrCancellationBehindItsCacheWriter(bool cancel)
    {
        var gate = (SemaphoreSlim)typeof(DiscoveryCacheService).GetField("_fileLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_cache)!;
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var result = new DiscoveryResult { UserId = Guid.NewGuid(), UserName = "test user" };
        var method = typeof(SeerrDiscoveryService).GetMethod("PersistValidatedResultsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var persistence = (Task)method.Invoke(_sut, [new List<DiscoveryResult> { result }, new HashSet<Guid>(), null, cancellation.Token])!;
        var writer = (Task<bool>)typeof(DiscoveryCacheService).GetField("_pendingSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_cache)!;
        try
        {
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => persistence.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
            else
            {
                await persistence.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }

            _feedbackStore.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.False(writer.IsCompleted);
        }
        finally
        {
            gate.Release();
            Assert.True(await writer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task WeeklyWarmupsEventuallyReachEveryLocalTitleBeyondTheFirst128()
    {
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns([]);
        var titles = Enumerable.Range(1, 300).Select(id => (BaseItem)new Movie { Id = Guid.NewGuid(), Path = $"/media/{id}.mkv", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) } }).ToArray();
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(titles);
        _handler.ResponseOverride = (request, _) =>
        {
            var id = int.Parse(request.RequestUri!.AbsolutePath.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(JsonResponse($$"""{"id":{{id}},"keywords":[]} """));
        };
        for (var pass = 0; pass < 3; pass++)
        {
            _metadataClock.Days = pass * 8;
            await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(300, _handler.Requests.Select(request => request.Path).Distinct().Count());
        // Extra refresh reservations reuse the service's short-lived detail cache.
        Assert.Equal(300, _handler.Requests.Count);
        Assert.NotNull(_titleMetadata.Get(Plugin.Instance!.Configuration, 300, "movie"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BoundedWarmupEventuallyEnrichesEveryHistoryOnlyTitleWithoutARecentTitleCutoff(int userCount)
    {
        var profiles = new Collection<UserWatchProfile>();
        for (var user = 0; user < userCount; user++)
        {
            var profile = NewProfile();
            for (var index = 0; index < 450; index++) profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = (user * 10000) + index + 1,
                Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-index - 1)
            });
            profiles.Add(profile);
        }

        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(profiles);
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        _handler.ResponseOverride = (request, _) =>
        {
            var id = int.Parse(request.RequestUri!.Segments[^1], System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(JsonResponse($$"""{"id":{{id}},"keywords":[],"genres":[{"id":28}]}"""));
        };
        for (var pass = 0; pass < 5; pass++)
        {
            var before = _handler.Requests.Count;
            await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.InRange(_handler.Requests.Count - before, 0, 200);
            if (pass == 0) Assert.Equal(200, _handler.Requests.Count);
        }

        Assert.Equal(userCount * 450, _handler.Requests.Select(request => request.Path).Distinct().Count());
        Assert.Equal(userCount * 450, _handler.Requests.Count);
        for (var user = 0; user < userCount; user++)
            Assert.NotNull(_titleMetadata.Get(Plugin.Instance!.Configuration, (user * 10000) + 450, "movie"));
        Assert.All(profiles, profile => Assert.Equal(450, profile.WatchedItems.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataWarmupDoesNotSeedAnExcludedNestedLibraryOrAVirtualLibraryEntry(bool taskProgress)
    {
        Plugin.Instance!.Configuration.ExcludedLibraries = "Excluded";
        _libraryManager.Setup(manager => manager.GetVirtualFolders()).Returns(
        [
            new VirtualFolderInfo { Name = "Allowed", Locations = ["/media"] },
            new VirtualFolderInfo { Name = "Excluded", Locations = ["/media/excluded"] }
        ]);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile>());
        var allowed = new Movie { Id = Guid.NewGuid(), Path = "/media/allowed.mkv", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "101" } };
        var excluded = new Movie { Id = Guid.NewGuid(), Path = "/media/excluded/movie.mkv", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "102" } };
        var placeholder = new Movie { Id = Guid.NewGuid(), Path = "/media/virtual/movie.mkv", IsVirtualItem = true, ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "103" } };
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([allowed, excluded, placeholder]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/101", HttpStatusCode.OK, """{"id":101,"genres":[{"id":18}]}""");
        var values = new List<double>();
        if (taskProgress)
            await _sut.WarmTitleMetadataForTaskAsync(new InlineProgress(value =>
            {
                values.Add(value);
                throw new IOException("observer unavailable");
            }), TestContext.Current.CancellationToken);
        else
            await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        if (taskProgress) Assert.Equal([10, 90, 100], values);
        Assert.NotNull(_titleMetadata.Get(Plugin.Instance.Configuration, 101, "movie"));
        Assert.Null(_titleMetadata.Get(Plugin.Instance.Configuration, 102, "movie"));
        Assert.Null(_titleMetadata.Get(Plugin.Instance.Configuration, 103, "movie"));
        Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Get && request.Path == "/api/v1/movie/101");
        Assert.DoesNotContain(_handler.Requests, request => request.Path.Contains("102", StringComparison.Ordinal) || request.Path.Contains("103", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ArrMetadataEligibilityBlocksExcludedOnlyAliasesButPreservesAllowedCopiesAndNonLocalTitles()
    {
        var config = Plugin.Instance!.Configuration;
        config.ExcludedLibraries = "Excluded";
        config.SeerrUrl = string.Empty;
        config.SeerrApiKey = string.Empty;
        config.RadarrInstances = [new ArrInstanceConfig { Url = "https://radarr.example.test", ApiKey = "test" }];
        config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test" }];
        _libraryManager.Setup(manager => manager.GetVirtualFolders()).Returns(
        [
            new VirtualFolderInfo { Name = "Allowed", Locations = ["/media"] },
            new VirtualFolderInfo { Name = "Excluded", Locations = ["/media/excluded"] }
        ]);
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(
        [
            new Movie { Id = Guid.NewGuid(), Path = "/media/excluded/101.mkv", ProviderIds = new() { ["Tmdb"] = "101" } },
            new Movie { Id = Guid.NewGuid(), Path = "/media/102.mkv", ProviderIds = new() { ["Tmdb"] = "102" } },
            new Movie { Id = Guid.NewGuid(), Path = "/media/excluded/102.mkv", ProviderIds = new() { ["Tmdb"] = "102" } },
            new Movie { Id = Guid.NewGuid(), Path = "/media/103.mkv", IsVirtualItem = true, ProviderIds = new() { ["Tmdb"] = "103" } },
            new Movie { Id = Guid.NewGuid(), Path = "/media/excluded/imdb.mkv", ProviderIds = new() { ["Imdb"] = "TT0000104" } },
            new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Path = "/media/excluded/201", ProviderIds = new() { ["Tvdb"] = "201" } },
            new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Path = "/media/202", ProviderIds = new() { ["Tvdb"] = "202" } },
            new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Path = "/media/excluded/202", ProviderIds = new() { ["Tvdb"] = "202" } },
            new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Path = "/media/203", ProviderIds = new() { ["Tmdb"] = "203", ["Tvdb"] = "203" } },
            new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Path = "/media/excluded/203", ProviderIds = new() { ["Tmdb"] = "999", ["Tvdb"] = "203" } },
            new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Path = "/media/excluded/204", ProviderIds = new() { ["Tmdb"] = "204", ["Tvdb"] = "204" } }
        ]);
        _arr.Setup(arr => arr.GetRadarrMoviesAsync(It.IsAny<string>(), It.IsAny<string>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ArrMovie { TmdbId = 101, Overview = "excluded" },
            new ArrMovie { TmdbId = 102, Overview = "allowed duplicate" },
            new ArrMovie { TmdbId = 103, Overview = "virtual" },
            new ArrMovie { TmdbId = 104, ImdbId = "tt0000104", Overview = "excluded IMDb alias" },
            new ArrMovie { TmdbId = 105, Overview = "not local" }
        ]);
        _arr.Setup(arr => arr.GetSonarrSeriesAsync(It.IsAny<string>(), It.IsAny<string>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ArrSeries { TvdbId = 201, Overview = "excluded TVDB alias" },
            new ArrSeries { TvdbId = 202, Overview = "allowed TVDB copy" },
            new ArrSeries { TmdbId = 999, TvdbId = 203, Overview = "conflicting allowed mapping" },
            new ArrSeries { TmdbId = 101, Overview = "movie and TV are distinct" },
            new ArrSeries { TmdbId = 204, TvdbId = 9999, Overview = "exact excluded title despite a corrected alias" }
        ]);
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Null(_titleMetadata.Get(config, 101, "movie"));
        Assert.NotNull(_titleMetadata.Get(config, 102, "movie"));
        Assert.Null(_titleMetadata.Get(config, 103, "movie"));
        Assert.Null(_titleMetadata.Get(config, 104, "movie", 0, "tt0000104"));
        Assert.NotNull(_titleMetadata.Get(config, 105, "movie"));
        Assert.Null(_titleMetadata.Get(config, 0, "tv", 201));
        Assert.NotNull(_titleMetadata.Get(config, 0, "tv", 202));
        Assert.Null(_titleMetadata.Get(config, 999, "tv", 203));
        Assert.NotNull(_titleMetadata.Get(config, 101, "tv"));
        Assert.Null(_titleMetadata.Get(config, 204, "tv"));
        _arr.Verify(arr => arr.GetRadarrMoviesAsync(It.IsAny<string>(), It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _arr.Verify(arr => arr.GetSonarrSeriesAsync(It.IsAny<string>(), It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task FailedArrEligibilityScanDoesNotPreventTheIndependentSeerrWarmup()
    {
        var config = Plugin.Instance!.Configuration;
        config.RadarrInstances = [new ArrInstanceConfig { Url = "https://radarr.example.test", ApiKey = "test" }];
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns([]);
        var allowed = new Movie { Id = Guid.NewGuid(), Path = "/media/101.mkv", ProviderIds = new() { ["Tmdb"] = "101" } };
        var scans = 0;
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => ++scans == 1 ? throw new IOException("test eligibility scan failure") : new BaseItem[] { allowed });
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/101", HttpStatusCode.OK, """{"id":101,"genres":[{"id":18}]}""");
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, scans);
        Assert.NotNull(_titleMetadata.Get(config, 101, "movie"));
        _arr.Verify(arr => arr.GetRadarrMoviesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Single(_handler.Requests, request => request.Path == "/api/v1/movie/101");
    }

    [Fact]
    public async Task RepeatedlyFailingHistoryCannotStarveTheLocalLibraryTail()
    {
        var profile = NewProfile();
        for (var id = 1; id <= 64; id++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = id, Played = true });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        var titles = Enumerable.Range(1000, 300).Select(id => (BaseItem)new Movie { Id = Guid.NewGuid(), Path = $"/media/{id}.mkv", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) } }).ToArray();
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(titles);
        var returnedContents = new ConcurrentBag<HttpContent>();
        _handler.ResponseOverride = (request, _) =>
        {
            var id = int.Parse(request.RequestUri!.AbsolutePath.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
            var response = JsonResponse(id < 1000 ? "{}" : $$"""{"id":{{id}},"keywords":[]}""",
                id < 1000 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
            returnedContents.Add(response.Content);
            return Task.FromResult(response);
        };
        for (var pass = 0; pass < 3; pass++)
        {
            _metadataClock.Days = pass * 8;
            var before = _handler.Requests.Count;
            await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
            Assert.InRange(_handler.Requests.Count - before, 1, SeerrDiscoveryService.TitleWarmupMaximum);
        }

        Assert.All(Enumerable.Range(1000, 300), id => Assert.NotNull(_titleMetadata.Get(Plugin.Instance!.Configuration, id, "movie")));
        Assert.Equal(364, _handler.Requests.Select(request => request.Path).Distinct().Count());
        Assert.Null(_titleMetadata.Get(Plugin.Instance!.Configuration, 1, "movie"));
        Assert.Equal(_handler.Requests.Count, returnedContents.Count);
        await Assert.AllAsync(returnedContents, async content =>
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        });
    }

    [Fact]
    public async Task WarmupUsesOneCapturedLanguageForReservationRequestsAndRetryCooldown()
    {
        _serverConfiguration.PreferredMetadataLanguage = "en";
        var profile = NewProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 123, Played = true });
        _history.Setup(value => value.GetAllUserWatchProfiles()).Returns(() =>
        {
            _serverConfiguration.PreferredMetadataLanguage = "de";
            return Profiles(profile);
        });
        var dispatchedQueries = new ConcurrentBag<string>();
        _handler.ResponseOverride = (request, _) =>
        {
            dispatchedQueries.Add(request.RequestUri!.Query);
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.ServiceUnavailable));
        };
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Single(_handler.Requests);
        Assert.Contains("language=en", Assert.Single(dispatchedQueries), StringComparison.Ordinal);
        Assert.True(_titleMetadata.TryBeginRefresh(Plugin.Instance!.Configuration, 123, "movie"));
        _serverConfiguration.PreferredMetadataLanguage = "en";
        Assert.False(_titleMetadata.TryBeginRefresh(Plugin.Instance.Configuration, 123, "movie"));
    }

    [Fact]
    public async Task CancellationReleasesUndispatchedTitlesWithoutErasingActualRequestCooldowns()
    {
        _history.Setup(value => value.GetAllUserWatchProfiles()).Returns([]);
        _libraryManager.Setup(value => value.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(
            Enumerable.Range(1, 256).Select(id => (BaseItem)new Movie { Id = Guid.NewGuid(), Path = $"/media/{id}.mkv", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) } }).ToArray());
        var count = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _handler.ResponseOverride = async (_, token) =>
        {
            if (Interlocked.Increment(ref count) == 3) started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse("{}");
        };
        var warming = _sut.WarmTitleMetadataAsync(cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warming);
        Assert.Equal(3, _handler.Requests.Count);
        Assert.False(_titleMetadata.TryBeginRefresh(Plugin.Instance!.Configuration, 1, "movie"));
        Assert.True(_titleMetadata.TryBeginRefresh(Plugin.Instance.Configuration, 4, "movie"));
    }

    [Fact]
    public async Task OptionalWarmupEnumerationFailurePreservesCachedMetadata()
    {
        _titleMetadata.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 123, Keywords = ["known"], FetchedAtUtc = DateTime.UtcNow });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Throws(new IOException("library unavailable"));
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_handler.Requests);
        Assert.NotNull(_titleMetadata.Get(Plugin.Instance.Configuration, 123, "movie"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PendingMetadataCannotBePublishedIntoAChangedProviderScope(int change)
    {
        var original = new PluginConfiguration { SeerrUrl = Plugin.Instance!.Configuration.SeerrUrl, SeerrApiKey = Plugin.Instance.Configuration.SeerrApiKey };
        var profile = NewProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), TmdbId = 123, Played = true });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _handler.ResponseOverride = (_, _) =>
        {
            if (change == 0) Plugin.Instance!.Configuration.SeerrUrl = "https://other.example.test";
            if (change == 1) Plugin.Instance!.Configuration.SeerrApiKey = "other-test-key";
            if (change == 2) Plugin.Instance!.Configuration.SeerrUrl = "not a URL";
            if (change == 3) ControllerTestFactory.TeardownPluginInstance();
            return Task.FromResult(JsonResponse("""{"id":123,"keywords":[{"id":42,"name":"wrong scope"}]}"""));
        };
        try
        {
            await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
            Assert.Single(_handler.Requests);
            Assert.Null(_titleMetadata.Get(original, 123, "movie"));
            if (Plugin.Instance is { } plugin) Assert.Null(_titleMetadata.Get(plugin.Configuration, 123, "movie"));
        }
        finally
        {
            ControllerTestFactory.InitializePluginInstance();
        }
    }

    [Fact]
    public async Task AResponseArrivingAfterALanguageChangeStaysInItsRequestedLanguageScope()
    {
        _serverConfiguration.PreferredMetadataLanguage = "en";
        var profile = NewProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), TmdbId = 123, Played = true });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _handler.ResponseOverride = async (request, token) =>
        {
            Assert.Equal("?language=en", request.RequestUri!.Query);
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            _serverConfiguration.PreferredMetadataLanguage = "de";
            return JsonResponse("""{"id":123,"overview":"English synopsis","keywords":[]} """);
        };
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Single(_handler.Requests);
        Assert.Null(_titleMetadata.Get(Plugin.Instance!.Configuration, 123, "movie"));
        Assert.True(_titleMetadata.TryBeginRefresh(Plugin.Instance.Configuration, 123, "movie"));
        _serverConfiguration.PreferredMetadataLanguage = "en";
        Assert.Equal("English synopsis", _titleMetadata.Get(Plugin.Instance.Configuration, 123, "movie")!.Overview);
    }

    [Fact]
    public async Task ReusedDetailKeepsItsOriginalAcquisitionTimeWithoutAnotherHttpRequest()
    {
        var candidate = new TmdbDiscoverItem { Id = 123 };
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/123", HttpStatusCode.OK, """{"id":123,"keywords":[]} """);
        var enrich = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var client = new HttpClient(_handler, disposeHandler: false);
        var arguments = new object[] { client, new Uri("https://seerr.example.com/"), "test-api-key", candidate, TestContext.Current.CancellationToken, false };
        Assert.True(await (Task<bool>)enrich.Invoke(_sut, arguments)!);
        var acquired = candidate.TitleMetadata!.FetchedAtUtc;
        var second = new TmdbDiscoverItem { Id = 123 };
        arguments[3] = second;
        Assert.True(await (Task<bool>)enrich.Invoke(_sut, arguments)!);
        Assert.Single(_handler.Requests);
        Assert.Equal(acquired, second.TitleMetadata!.FetchedAtUtc);
    }

    [Theory]
    [InlineData("{\"results\":null}")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task MalformedDiscoverPagesCannotClearTheUsersLastGoodPool(string body)
    {
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 3 };
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Genres = ["Action"] });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        var generated = DateTime.UtcNow.AddMinutes(-5);
        Assert.True(await _cache.SaveAsync([new DiscoveryResult { UserId = profile.UserId, GeneratedAt = generated, Recommendations = [new() { TmdbId = 777, MediaType = "movie", Title = "last good" }] }], TestContext.Current.CancellationToken));
        _handler.ResponseOverride = (_, _) => Task.FromResult(JsonResponse(body));
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var retained = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(generated, retained.GeneratedAt);
        Assert.Equal(777, Assert.Single(retained.Recommendations).TmdbId);
        Assert.Contains(_handler.Requests, request => request.Path.Contains("/discover/", StringComparison.Ordinal));
    }

    private sealed class OffsetClock : TimeProvider
    {
        internal int Days { get; set; }

        internal int Minutes { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(Days).AddMinutes(Minutes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedCandidateMetadataSuppliesAvailableGenresAndSurvivesAPartialDetailResponse(bool providerGenres)
    {
        var profile = NewProfile();
        for (var id = 0; id < 3; id++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Genres = ["Animation"], Tags = ["anime", "pirate", "friendship"] });
        profile.GenreDistribution = new Dictionary<string, int> { ["Animation"] = 3 };
        _history.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        _history.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, (int?)null));
        var acquired = DateTime.UtcNow.AddDays(-1);
        _titleMetadata.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 9001, GenreIds = providerGenres ? [16] : null, Keywords = ["anime", "pirate", "friendship"], KeywordReferences = [new(42, "pirate"), new(43, "friendship")], FetchedAtUtc = acquired });
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9001", HttpStatusCode.OK, """{"id":9001,"mediaInfo":{"status":1}}""");
        var result = await _sut.ScoreExternalCandidatesAsync(profile.UserId, [new ExternalDiscoveryCandidate { TmdbId = 9001, GenreIds = [], SourceGenres = providerGenres ? null : ["Animation"], VoteAverage = 9, Title = "Cached narrative", Year = 2020 }], TestContext.Current.CancellationToken);
        var selected = Assert.Single(result!.Recommendations);
        Assert.Contains("Animation", selected.Genres);
        Assert.True(selected.ScoringFeatures!.HasGenreEvidence);
        Assert.Equal(1, selected.ScoringFeatures.ContentFitSupport);
        Assert.Equal("pirate", selected.TitleMetadata!.KeywordReferences!.Value[0].Name);
        Assert.Equal(acquired, selected.TitleMetadata.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.KeywordReferences)]);
        Assert.True(selected.AvailabilityVerified);
    }

    [Fact]
    public async Task AClockDisagreementInTheOptionalCacheCannotEraseAValidProviderResponse()
    {
        _metadataClock.Days = -1;
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/123", HttpStatusCode.OK, """{"id":123,"keywords":[{"id":42,"name":"provider data"}]}""");
        var candidate = new TmdbDiscoverItem { Id = 123 };
        using var client = new HttpClient(_handler, disposeHandler: false);
        var enrich = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(await (Task<bool>)enrich.Invoke(_sut, [client, new Uri("https://seerr.example.com/"), "test-api-key", candidate, TestContext.Current.CancellationToken, false])!);
        Assert.Equal("provider data", Assert.Single(candidate.TitleMetadata!.Keywords!.Value));
        Assert.Null(_titleMetadata.Get(Plugin.Instance!.Configuration, 123, "movie"));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task SourceGenresRemainUsableWhenTheSharedCacheHasNoTitleSnapshot()
    {
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Animation"] = 3 };
        _history.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        _history.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, (int?)null));
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9001", HttpStatusCode.OK, """{"id":9001,"mediaInfo":{"status":1}}""");
        var result = await _sut.ScoreExternalCandidatesAsync(profile.UserId, [new ExternalDiscoveryCandidate { TmdbId = 9001, GenreIds = [], SourceGenres = ["Animation"], VoteAverage = 9, Title = "Uncached source", Year = 2020 }], TestContext.Current.CancellationToken);
        var selected = Assert.Single(result!.Recommendations);
        Assert.Contains("Animation", selected.Genres);
        Assert.True(selected.ScoringFeatures!.HasGenreEvidence);
        Assert.True(selected.AvailabilityVerified);
        Assert.Null(selected.TitleMetadata!.GenreIds);
    }

    [Fact]
    public async Task InvalidCachedDetailCannotEnrichOrPublishAnotherTitlesMetadata()
    {
        var type = typeof(SeerrDiscoveryService);
        var baseUri = new Uri("https://seerr.example.com/");
        var key = (string)type.GetMethod("MetadataCacheKey", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [baseUri, "test-api-key", "api/v1/movie/123"])!;
        type.GetMethod("CacheValidatedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_sut, [key, new SeerrMediaDetailResponse { Id = 999 }, DateTime.UtcNow, null]);
        var candidate = new TmdbDiscoverItem { Id = 123 };
        using var client = new HttpClient(_handler, disposeHandler: false);
        var enrich = type.GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.False(await (Task<bool>)enrich.Invoke(_sut, [client, baseUri, "test-api-key", candidate, TestContext.Current.CancellationToken, false])!);
        Assert.Null(candidate.TitleMetadata);
        Assert.Null(_titleMetadata.Get(Plugin.Instance!.Configuration, 123, "movie"));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(TaskMode.Activate)]
    [InlineData(TaskMode.DryRun)]
    public async Task WarmupCanUseHistoryWhenTheLibraryReturnsNoCandidateList(TaskMode mode)
    {
        Plugin.Instance!.Configuration.RecommendationsTaskMode = mode;
        var profile = NewProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), TmdbId = 123, Played = true });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((IReadOnlyList<BaseItem>)null!);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/123", HttpStatusCode.OK, """{"id":123,"keywords":[]} """);
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Single(_handler.Requests);
        Assert.NotNull(_titleMetadata.Get(Plugin.Instance.Configuration, 123, "movie"));
    }

    [Fact]
    public async Task WarmupUsesVerifiedCurrentAliasesForTvdbOnlyLibraryTitles()
    {
        Plugin.Instance!.Configuration.RecommendationsTaskMode = TaskMode.Activate;
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile>());
        var series = new Series { Id = Guid.NewGuid(), Path = "/media/known-alias", ProviderIds = new() { ["Tvdb"] = "456" } };
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([series]);
        _titleMetadata.Store(Plugin.Instance.Configuration, new TitleMetadataSnapshot
        {
            TmdbId = 123, TvdbId = 456, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow.AddDays(-2)
        });
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/tv/123", HttpStatusCode.OK, """{"id":123,"keywords":[{"id":42,"name":"anime"}]}""");
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Single(_handler.Requests, request => request.Path == "/api/v1/tv/123");
        Assert.Equal("anime", Assert.Single(_titleMetadata.Get(Plugin.Instance.Configuration, 0, "tv", 456)!.Keywords!.Value));
        Assert.False(series.ProviderIds.ContainsKey("Tmdb"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DateEnrichmentRechecksOrdinaryYearEligibilityButKeepsRankedSourceExemption(bool ranked)
    {
        var profile = NewProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Year = 2000, Genres = ["Action"], LastPlayedDate = DateTime.UtcNow.AddDays(-1) });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        var initial = BuildDiscoverJson([28], Candidate(9001, 8)).Replace("2023-01-01", "2000-01-01", StringComparison.Ordinal);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/discover/movies/genre/28?page=1", HttpStatusCode.OK, initial);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9001", HttpStatusCode.OK, """{"id":9001,"releaseDate":"1970-01-01","genres":[{"id":28}],"mediaInfo":{"status":1}}""");
        IReadOnlyList<DiscoveryRecommendation> recommendations;
        if (ranked)
        {
            var result = await _sut.ScoreExternalCandidatesAsync(profile.UserId, [new ExternalDiscoveryCandidate { TmdbId = 9001, MediaType = "movie", Title = "Source-ranked title", Year = 2000, VoteAverage = 8, GenreIds = [28] }], TestContext.Current.CancellationToken);
            recommendations = Assert.IsType<DiscoveryResult>(result).Recommendations;
        }
        else
        {
            await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
            recommendations = (await _cache.LoadAsync(TestContext.Current.CancellationToken)).SelectMany(result => result.Recommendations).ToArray();
        }

        Assert.Contains(_handler.Requests, request => request.Path == "/api/v1/movie/9001");
        Assert.Equal(ranked, recommendations.Any(item => item.TmdbId == 9001));
        if (ranked) Assert.Equal(1970, Assert.Single(recommendations).Year);
    }

    [Fact]
    public async Task WarmupWithoutAPluginInstanceIsANetworkFreeNoOp()
    {
        ControllerTestFactory.TeardownPluginInstance();
        try
        {
            await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
            Assert.Empty(_handler.Requests);
            _history.Verify(history => history.GetAllUserWatchProfiles(), Times.Never);
        }
        finally
        {
            ControllerTestFactory.InitializePluginInstance();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task WarmupWithNoProviderCredentialDoesNotEnumerateHistoryOrSendRequests(string? apiKey)
    {
        Plugin.Instance!.Configuration.SeerrApiKey = apiKey!;
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_handler.Requests);
        _history.Verify(history => history.GetAllUserWatchProfiles(), Times.Never);
    }

    [Theory]
    [InlineData(TaskMode.Deactivate)]
    [InlineData(TaskMode.DryRun)]
    public async Task SharedMetadataWarmupIsOptionalAndNeverRequestsWithoutSeerr(TaskMode mode)
    {
        Plugin.Instance!.Configuration.RecommendationsTaskMode = mode;
        if (mode != TaskMode.Deactivate) Plugin.Instance.Configuration.SeerrUrl = "";
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_handler.Requests);
        _history.Verify(history => history.GetAllUserWatchProfiles(), Times.Never);
    }

    [Fact]
    public async Task SharedMetadataWarmupDeduplicatesEpisodesAndTypedProviderTitles()
    {
        var parent = Guid.NewGuid();
        var profile = NewProfile();
        for (var i = 0; i < 200; i++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = parent, SeriesTmdbId = 123, Played = true });
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 123, Played = true });
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", TmdbId = 999, Played = true });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/tv/123", HttpStatusCode.OK, """{"id":123,"type":"Reality","keywords":[],"genres":[{"id":10764}]}""");
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/123", HttpStatusCode.OK, """{"id":123,"keywords":[{"id":42,"name":"anime"}],"genres":[{"id":16}],"originalLanguage":"ja"}""");
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal("Reality", _titleMetadata.Get(Plugin.Instance!.Configuration, 123, "tv")!.SeriesType);
        Assert.Equal("ja", _titleMetadata.Get(Plugin.Instance.Configuration, 123, "movie")!.OriginalLanguage);
        Assert.Null(_titleMetadata.Get(Plugin.Instance.Configuration, 999, "movie"));
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedMetadataWarmupKeepsLastGoodDataWhenProviderFailsOrReturnsAnotherId(bool mismatch)
    {
        var profile = NewProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 123, Played = true });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _titleMetadata.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 123, Keywords = ["known"], FetchedAtUtc = DateTime.UtcNow.AddDays(-8) });
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/123", mismatch ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, """{"id":999,"keywords":[]}""");
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Equal("known", Assert.Single(_titleMetadata.Get(Plugin.Instance.Configuration, 123, "movie")!.Keywords!.Value));
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task SharedMetadataWarmupHonorsCallerCancellation()
    {
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(NewProfile()));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.WarmTitleMetadataAsync(cancellation.Token));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task LocallyDeferredWarmupDoesNotSpendTheTitlesAttemptCooldown(int rejectedCapture)
    {
        var samples = 0;
        var pressured = true;
        var resources = new ResourceBudget(() => new ResourceUsage(pressured && Interlocked.Increment(ref samples) >= rejectedCapture ? 99 : 0, 100, 0, 2_147_483_648, 8));
        using var coordinator = new ProviderRequestCoordinator(resources, () => _metadataClock.GetUtcNow().UtcDateTime, 1, 4, 4);
        var handler = new ScriptedHttpHandler();
        handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/77", HttpStatusCode.OK, "{\"id\":77,\"genres\":[{\"id\":28}],\"keywords\":[]}");
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr") { InnerHandler = handler });
        _httpFactory.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(client);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles());
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([new Movie { Id = Guid.NewGuid(), Path = "/media/synthetic-77.mkv", ProviderIds = new() { ["Tmdb"] = "77" } }]);
        var service = CreateWarmupService(resources);
        await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Empty(handler.Requests);
        Assert.Equal(1, resources.Deferrals);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
        pressured = false;
        await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Single(handler.Requests);
        Assert.Equal(new[] { 28 }, Assert.IsType<TitleMetadataSnapshot>(_titleMetadata.Get(Plugin.Instance!.Configuration, 77, "movie")).GenreIds!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingWarmupCannotWithdrawAQueuedFlightThatAnotherScoringCallerStillAwaits(bool deferAfterSlot)
    {
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captures = 0;
        var pressured = false;
        var resources = new ResourceBudget(() =>
        {
            if (Interlocked.Increment(ref captures) == 2) queued.TrySetResult();
            return new ResourceUsage(pressured ? 99 : 0, 100, 0, 2_147_483_648, 8);
        });
        var service = CreateWarmupService(resources);
        var slots = (Channel<byte>)typeof(SeerrDiscoveryService).GetField("_metadataSlots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        var held = new List<byte>();
        while (slots.Reader.TryRead(out var slot)) held.Add(slot);
        Assert.Equal(3, held.Count);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles());
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([new Movie { Id = Guid.NewGuid(), Path = "/media/queued-77.mkv", ProviderIds = new() { ["Tmdb"] = "77" } }]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/77", HttpStatusCode.OK, "{\"id\":77,\"genres\":[{\"id\":28}],\"keywords\":[{\"id\":42,\"name\":\"shared evidence\"}]}");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var client = new HttpClient(_handler, disposeHandler: false);
        var warming = service.WarmTitleMetadataAsync(cancellation.Token);
        Task<bool>? scoring = null;
        var candidate = new TmdbDiscoverItem { Id = 77 };
        try
        {
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(1, service.CaptureMetadataStatistics().ActiveFlights);
            var enrich = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            scoring = (Task<bool>)enrich.Invoke(service, [client, new Uri("https://seerr.example.com/"), "test-api-key", candidate, TestContext.Current.CancellationToken, false])!;
            Assert.False(scoring.IsCompleted);
            await cancellation.CancelAsync().ConfigureAwait(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warming).ConfigureAwait(true);
            Assert.Equal(1, service.CaptureMetadataStatistics().ActiveFlights);
            Assert.Empty(_handler.Requests);
            pressured = deferAfterSlot;
            Assert.True(slots.Writer.TryWrite(held[0]));
            held.RemoveAt(0);
            Assert.Equal(!deferAfterSlot, await scoring.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true));
            if (deferAfterSlot)
            {
                Assert.Empty(_handler.Requests);
                Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
                pressured = false;
                await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            }
            else
            {
                Assert.Equal("shared evidence", Assert.Single(candidate.TitleMetadata!.Keywords!.Value));
                Assert.False(_titleMetadata.TryBeginRefresh(Plugin.Instance!.Configuration, 77, "movie"));
            }

            Assert.Single(_handler.Requests, request => request.Path == "/api/v1/movie/77");
        }
        finally
        {
            await cancellation.CancelAsync().ConfigureAwait(true);
            foreach (var slot in held) slots.Writer.TryWrite(slot);
            if (!warming.IsCompleted)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warming.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ConfigureAwait(true);
            }

            if (scoring is { IsCompleted: false }) await scoring.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task AStartedWarmupFailureKeepsItsAttemptCooldownAfterTheShortProviderCooldownExpires()
    {
        var resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8));
        using var coordinator = new ProviderRequestCoordinator(resources, () => _metadataClock.GetUtcNow().UtcDateTime, 1, 4, 4);
        var handler = new ScriptedHttpHandler();
        handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/77", HttpStatusCode.ServiceUnavailable, "{}");
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr") { InnerHandler = handler });
        _httpFactory.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(client);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles());
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([new Movie { Id = Guid.NewGuid(), Path = "/media/synthetic-77.mkv", ProviderIds = new() { ["Tmdb"] = "77" } }]);
        var service = CreateWarmupService(resources);
        await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Single(handler.Requests);
        _metadataClock.Minutes = 1;
        await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Single(handler.Requests);
        _metadataClock.Minutes = 16;
        await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("12", true, 2)]
    [InlineData("18", false, 1)]
    [InlineData(null, false, 1)]
    [Trait("Category", "Security")]
    public async Task RestrictedScoringJoiningQueuedWarmupStillFetchesItsCertificateAfterScoringMetadataArrives(string? certificate, bool offered, int requests)
    {
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captures = 0;
        var resources = new ResourceBudget(() =>
        {
            if (Interlocked.Increment(ref captures) == 2) queued.TrySetResult();
            return new ResourceUsage(0, 100, 0, 2_147_483_648, 8);
        });
        var configuration = new Mock<IServerConfigurationManager>();
        configuration.SetupGet(manager => manager.Configuration).Returns(new ServerConfiguration { MetadataCountryCode = "DE", PreferredMetadataLanguage = "" });
        var localization = new Mock<ILocalizationManager>();
        localization.Setup(manager => manager.GetRatingScore("12", "DE")).Returns(new ParentalRatingScore(12, null));
        localization.Setup(manager => manager.GetRatingScore("18", "DE")).Returns(new ParentalRatingScore(18, null));
        var service = CreateWarmupService(resources, configuration.Object, localization.Object);
        var slots = (Channel<byte>)typeof(SeerrDiscoveryService).GetField("_metadataSlots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        var held = new List<byte>();
        while (slots.Reader.TryRead(out var slot)) held.Add(slot);
        Assert.Equal(3, held.Count);
        var previousViewer = NewProfile();
        previousViewer.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 77, Played = true });
        var restricted = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "restricted detail waiter", MaxParentalRating = 12 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(previousViewer));
        _history.Setup(history => history.GetUserWatchProfile(restricted.UserId)).Returns(restricted);
        _history.Setup(history => history.GetUserParentalPolicy(restricted.UserId)).Returns((true, (int?)12));
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        var releases = certificate is null ? string.Empty : $$""", "releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"{{certificate}}"}]}]}""";
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/77", HttpStatusCode.OK,
            $$"""{"id":77,"genres":[{"id":28}],"keywords":[],"mediaInfo":{"status":1}{{releases}}} """);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var warming = service.WarmTitleMetadataAsync(cancellation.Token);
        Task<DiscoveryResult?>? scoring = null;
        try
        {
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(1, service.CaptureMetadataStatistics().ActiveFlights);
            scoring = service.ScoreExternalCandidatesAsync(restricted.UserId,
                [new ExternalDiscoveryCandidate { TmdbId = 77, MediaType = "movie", Title = "Needs an authoritative certificate", GenreIds = [28], Year = 2026, VoteAverage = 8 }], TestContext.Current.CancellationToken);
            Assert.False(scoring.IsCompleted);
            Assert.Equal(1, service.CaptureMetadataStatistics().ActiveFlights);
            var acquired = _metadataClock.GetUtcNow().UtcDateTime.AddDays(-1);
            StoreRecentScoringFields(77, acquired);
            Assert.Empty(_handler.Requests);
            Assert.True(slots.Writer.TryWrite(held[0]));
            held.RemoveAt(0);
            var result = await scoring.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
            await warming.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(offered, result?.Recommendations.Any(item => item.TmdbId == 77) == true);
            Assert.Equal(requests, _handler.Requests.Count(request => request.Path == "/api/v1/movie/77"));
            Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
            if (offered)
            {
                var item = Assert.Single(result!.Recommendations);
                Assert.Equal(12, item.CertificationScore);
                Assert.Equal("DE", item.CertificationPolicyCountry);
                Assert.True(item.AvailabilityVerified);
            }
        }
        finally
        {
            await cancellation.CancelAsync().ConfigureAwait(true);
            foreach (var slot in held) slots.Writer.TryWrite(slot);
            if (!warming.IsCompleted) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warming.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ConfigureAwait(true);
            if (scoring is { IsCompleted: false }) await scoring.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FreshScoringMetadataRespectsCancelledWaitersLateJoinersAndQueuedResourceDeferral(bool keepLiveCaller, bool deferAfterSlot)
    {
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captures = 0;
        var pressured = false;
        var resources = new ResourceBudget(() =>
        {
            if (Interlocked.Increment(ref captures) == 2) queued.TrySetResult();
            return new ResourceUsage(pressured ? 99 : 0, 100, 0, 2_147_483_648, 8);
        });
        var service = CreateWarmupService(resources);
        var slots = (Channel<byte>)typeof(SeerrDiscoveryService).GetField("_metadataSlots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        var held = new List<byte>();
        while (slots.Reader.TryRead(out var slot)) held.Add(slot);
        Assert.Equal(3, held.Count);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles());
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([new Movie { Id = Guid.NewGuid(), Path = "/media/queued-77.mkv", ProviderIds = new() { ["Tmdb"] = "77" } }]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/77", HttpStatusCode.OK, """{"id":77,"genres":[{"id":28}],"keywords":[{"id":42,"name":"shared evidence"}]}""");
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var secondCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var client = new HttpClient(_handler, disposeHandler: false);
        var enrich = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<bool> Enrich(TmdbDiscoverItem candidate, CancellationToken token)
            => (Task<bool>)enrich.Invoke(service, [client, new Uri("https://seerr.example.com/"), "test-api-key", candidate, token, false])!;
        var warming = service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        var waiters = new List<Task<bool>>();
        try
        {
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
            var first = Enrich(new TmdbDiscoverItem { Id = 77 }, firstCancellation.Token);
            var second = Enrich(new TmdbDiscoverItem { Id = 77 }, secondCancellation.Token);
            waiters.AddRange([first, second]);
            Assert.Equal(1, service.CaptureMetadataStatistics().ActiveFlights);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            var acquired = _metadataClock.GetUtcNow().UtcDateTime.AddDays(-1);
            StoreRecentScoringFields(77, acquired);
            await firstCancellation.CancelAsync().ConfigureAwait(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).ConfigureAwait(true);
            if (!keepLiveCaller)
            {
                await secondCancellation.CancelAsync().ConfigureAwait(true);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second).ConfigureAwait(true);
            }

            pressured = deferAfterSlot;
            Assert.True(slots.Writer.TryWrite(held[0]));
            held.RemoveAt(0);
            await warming.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
            if (keepLiveCaller) Assert.Equal(!deferAfterSlot, await second.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true));
            Assert.Equal(0, service.CaptureMetadataStatistics().ActiveFlights);
            Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
            if (!keepLiveCaller || deferAfterSlot)
            {
                Assert.Empty(_handler.Requests);
                Assert.Equal(acquired, _titleMetadata.Get(Plugin.Instance!.Configuration, 77, "movie")!.FetchedAtUtc);
                pressured = false;
                var lateCandidate = new TmdbDiscoverItem { Id = 77 };
                Assert.True(await Enrich(lateCandidate, TestContext.Current.CancellationToken).ConfigureAwait(true));
                Assert.Equal("shared evidence", Assert.Single(lateCandidate.TitleMetadata!.Keywords!.Value));
            }

            Assert.Single(_handler.Requests, request => request.Path == "/api/v1/movie/77");
        }
        finally
        {
            await firstCancellation.CancelAsync().ConfigureAwait(true);
            await secondCancellation.CancelAsync().ConfigureAwait(true);
            foreach (var slot in held) slots.Writer.TryWrite(slot);
            await warming.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).ConfigureAwait(true);
            foreach (var waiter in waiters.Where(waiter => !waiter.IsCompleted))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter).ConfigureAwait(true);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task WarmupJoiningScoringRetainsTransportCooldownButReleasesLocalDeferrals(bool queued, bool defer, bool cancelWarmup)
    {
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pressured = false;
        var resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 2147483648, 8));
        using var coordinator = new ProviderRequestCoordinator(resources, () => _metadataClock.GetUtcNow().UtcDateTime, 1, 4, 4);
        _handler.ResponseOverride = async (_, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(true);
            return JsonResponse("{}", HttpStatusCode.ServiceUnavailable);
        };
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr") { InnerHandler = _handler });
        _httpFactory.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(client);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles());
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([new Movie { Id = Guid.NewGuid(), Path = "/media/shared-77.mkv", ProviderIds = new() { ["Tmdb"] = "77" } }]);
        var service = CreateWarmupService(resources, afterMetadataJoin: () => joined.TrySetResult());
        var slots = (Channel<byte>)typeof(SeerrDiscoveryService).GetField("_metadataSlots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        var held = new List<byte>();
        if (queued) while (slots.Reader.TryRead(out var slot)) held.Add(slot);
        var enrich = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var scoring = (Task<bool>)enrich.Invoke(service, [client, new Uri("https://seerr.example.com/"), "test-api-key", new TmdbDiscoverItem { Id = 77 }, TestContext.Current.CancellationToken, false])!;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task? warming = null;
        try
        {
            if (!queued) await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true);
            warming = service.WarmTitleMetadataAsync(cancellation.Token);
            await joined.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true);
            if (cancelWarmup)
            {
                await cancellation.CancelAsync().ConfigureAwait(true);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warming).ConfigureAwait(true);
            }

            pressured = defer;
            release.TrySetResult();
            if (queued)
            {
                Assert.True(slots.Writer.TryWrite(held[0]));
                held.RemoveAt(0);
            }

            Assert.False(await scoring.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true));
            if (!cancelWarmup) await warming.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(defer ? 0 : 1, _handler.Requests.Count);
            pressured = false;
            _metadataClock.Minutes = 1;
            await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Single(_handler.Requests);
            _metadataClock.Minutes = 16;
            await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(2, _handler.Requests.Count);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.CancelAsync().ConfigureAwait(true);
            foreach (var slot in held) slots.Writer.TryWrite(slot);
            if (warming is { IsCompleted: false }) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warming).ConfigureAwait(true);
            if (!scoring.IsCompleted) await scoring.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true);
        }
    }

    private void StoreRecentScoringFields(int id, DateTime acquired)
        => _titleMetadata.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot
        {
            TmdbId = id, GenreIds = [28], Keywords = [], ProductionCompanies = [], FetchedAtUtc = acquired,
            Credits = new()
            {
                TmdbId = id, Cast = new() { Complete = true, People = [], AcquiredAtUtc = acquired },
                Crew = new() { Complete = true, People = [], AcquiredAtUtc = acquired }
            }
        });

    [Fact]
    public async Task MetadataArrivingAfterReservationPreventsTheUnneededWarmupSendWithoutRenewingItsAge()
    {
        var acquired = _metadataClock.GetUtcNow().UtcDateTime.AddDays(-1);
        var captures = 0;
        var resources = new ResourceBudget(() =>
        {
            if (Interlocked.Increment(ref captures) == 3)
            {
                _titleMetadata.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot
                {
                    TmdbId = 77, GenreIds = [28], Keywords = [], ProductionCompanies = [], FetchedAtUtc = acquired,
                    Credits = new()
                    {
                        TmdbId = 77, Cast = new() { Complete = true, People = [], AcquiredAtUtc = acquired },
                        Crew = new() { Complete = true, People = [], AcquiredAtUtc = acquired }
                    }
                });
            }

            return new ResourceUsage(0, 100, 0, 2_147_483_648, 8);
        });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles());
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([new Movie { Id = Guid.NewGuid(), Path = "/media/synthetic-77.mkv", ProviderIds = new() { ["Tmdb"] = "77" } }]);
        var service = CreateWarmupService(resources);
        await service.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_handler.Requests);
        Assert.Equal(acquired, Assert.IsType<TitleMetadataSnapshot>(_titleMetadata.Get(Plugin.Instance!.Configuration, 77, "movie")).FetchedAtUtc);
        Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
    }

    private SeerrDiscoveryService CreateWarmupService(ResourceBudget resources, IServerConfigurationManager? serverConfiguration = null, ILocalizationManager? localization = null, Action? afterMetadataJoin = null)
        => new(
            new(_httpFactory.Object, _history.Object, _arr.Object, _libraryManager.Object),
            new(_perUserRegistry, _cache, _feedbackStore.Object),
            new(Mock.Of<IPluginLogService>(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()),
            new(Localization: localization ?? Mock.Of<ILocalizationManager>(), ServerConfiguration: serverConfiguration, TitleMetadataCache: _titleMetadata)) { Resources = resources, AfterMetadataFlightJoin = afterMetadataJoin };

    [Fact]
    public async Task SharedMetadataWarmupBudgetDoesNotLetRepeatedEpisodesHideAnotherUsersTaste()
    {
        var first = NewProfile();
        var second = NewProfile();
        var series = Guid.NewGuid();
        for (var episode = 0; episode < 200; episode++) first.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = series, SeriesTmdbId = 1, Played = true });
        for (var id = 1; id <= 200; id++) first.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = id, Played = true });
        second.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Series", TmdbId = 500, Played = true });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(first, second));
        var libraryTitles = Enumerable.Range(1000, 200).Select(id => (BaseItem)new Movie { Id = Guid.NewGuid(), Path = $"/media/{id}.mkv", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) } }).ToArray();
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(libraryTitles);
        _handler.ResponseOverride = (request, _) =>
        {
            var id = int.Parse(request.RequestUri!.AbsolutePath.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(JsonResponse($$"""{"id":{{id}},"keywords":[]}"""));
        };
        // Fairness belongs to reservation order, not the arrival order of three
        // independently scheduled HTTP workers. Exercise the productive selector
        // with the same empty cache state and include the library tail.
        var history = (IEnumerable<(int TmdbId, string MediaType)>)typeof(SeerrDiscoveryService)
            .GetMethod("MetadataHistoryKeys", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [Profiles(first, second)])!;
        var selector = new TitleMetadataCache(clock: _metadataClock);
        var reserved = selector.ReserveRefreshes(
            Plugin.Instance!.Configuration,
            history.Concat(libraryTitles.Select(item => (int.Parse(item.ProviderIds["Tmdb"], System.Globalization.CultureInfo.InvariantCulture), "movie"))),
            SeerrDiscoveryService.TitleWarmupMaximum,
            _serverConfiguration.PreferredMetadataLanguage);
        Assert.Equal(SeerrDiscoveryService.TitleWarmupMaximum, reserved.Length);
        Assert.Contains((500, "tv"), reserved.Take(3));
        Assert.Single(reserved, title => title == (1, "tv"));
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SeerrDiscoveryService.TitleWarmupMaximum, _handler.Requests.Count);
        Assert.Contains(_handler.Requests, request => request.Path == "/api/v1/tv/500");
        Assert.NotNull(_titleMetadata.Get(Plugin.Instance!.Configuration, 500, "tv"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmedProviderHistoryReachesDiscoveryScoringSelectionAndPersistedCards(bool knownOtherRepresentation)
    {
        var user = Guid.NewGuid();
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(() =>
        {
            var profile = NewProfile();
            profile.UserId = user;
            profile.GenreDistribution = new Dictionary<string, int> { ["Animation"] = 3, ["Action"] = 3 };
            for (var id = 1; id <= 3; id++) profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = id, Played = true, Genres = ["Animation", "Action"],
                TitleMetadata = _titleMetadata.Get(Plugin.Instance!.Configuration, id, "movie")
            });
            return Profiles(profile);
        });
        for (var id = 1; id <= 3; id++) _handler.RegisterResponse(HttpMethod.Get, $"/api/v1/movie/{id}", HttpStatusCode.OK,
            $$"""{"id":{{id}},"genres":[{"id":16},{"id":28}],"keywords":[{"id":1,"name":"anime"},{"id":42,"name":"pirate"},{"id":43,"name":"friendship"}]}""");
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/discover/movies/genre/16?page=1", HttpStatusCode.OK, BuildDiscoverJson([16, 28], Candidate(9001, 7), Candidate(9002, 10)));
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9001", HttpStatusCode.OK,
            """{"id":9001,"genres":[{"id":16},{"id":28}],"keywords":[{"id":1,"name":"anime"},{"id":42,"name":"pirate"},{"id":43,"name":"friendship"}],"mediaInfo":{"status":1}}""");
        var otherKeywords = knownOtherRepresentation ? "[{\"id\":55,\"name\":\"live action\"}]" : "[]";
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9002", HttpStatusCode.OK,
            $$"""{"id":9002,"genres":[{"id":28}],"keywords":{{otherKeywords}},"mediaInfo":{"status":1} }""");
        await _sut.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(_titleMetadata.Get(Plugin.Instance!.Configuration, 1, "movie"));
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var result = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(user, result.UserId);
        var related = Assert.Single(result.Recommendations, candidate => candidate.TmdbId == 9001);
        Assert.Equal(1, related.ScoringFeatures!.ContentFitSupport);
        Assert.Equal(0, related.ScoringFeatures.ContentFamilyMismatch);
        Assert.Equal(!knownOtherRepresentation, result.Recommendations.Any(candidate => candidate.TmdbId == 9002));
        Assert.Equal(41, related.ScoringFeatures.ToVector().Length);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_PluginInstanceNull_LogsWarningAndReturns()
    {
        // With no plugin instance the null-config guard must short-circuit BEFORE loading
        // any profiles. Restore the instance afterwards so sibling tests still find it.
        ControllerTestFactory.TeardownPluginInstance();
        try
        {
            await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);
        }
        finally
        {
            ControllerTestFactory.InitializePluginInstance();
        }

        _history.Verify(h => h.GetAllUserWatchProfiles(), Times.Never);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_SeerrNotConfigured_SkipsWithoutLoadingProfiles()
    {
        Plugin.Instance!.Configuration.SeerrUrl = string.Empty;
        Plugin.Instance!.Configuration.SeerrApiKey = string.Empty;

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        _history.Verify(h => h.GetAllUserWatchProfiles(), Times.Never);
        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_TaskModeDeactivate_Skips()
    {
        Plugin.Instance!.Configuration.RecommendationsTaskMode = TaskMode.Deactivate;

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        _history.Verify(h => h.GetAllUserWatchProfiles(), Times.Never);
        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_NoActiveProfiles_Skips()
    {
        // The live provider returns no enabled accounts; cold-start users are not filtered out here.
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles());

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.False(File.Exists(_cacheFilePath));
        _history.Verify(history => history.GetSeriesEpisodeCounts(), Times.Never);
    }

    // Full generate -> persist path

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_ActivateMode_PersistsResultsAndRecordsShown()
    {
        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(501, 8.0)]);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.NotNull(recorded);
        Assert.Contains(recorded!, r => r.TmdbId == 501 && r.MediaType == "movie");
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_DryRunMode_DoesNotPersistOrRecordShown()
    {
        Plugin.Instance!.Configuration.RecommendationsTaskMode = TaskMode.DryRun;
        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(501, 8.0)]);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        // Dry-run must generate but never persist or feed the training store.
        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.False(File.Exists(_cacheFilePath));
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_ChildAccount_QueriesOnlyFamilyKidsAnimationGenres()
    {
        // Jellyfin's native score <= 6 selects the child branch. Only the fixed Family/Animation/Kids routes are
        // registered; the user's own top-genre routes are intentionally left unregistered.
        var profile = NewProfile();
        profile.MaxParentalRating = 6;
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));

        // Routing uses child genres; safety requires an actual verified certification as well.
        // A certified Family/Action movie matches this user's history; keep TV metadata on actual TV genre IDs.
        RegisterRoute($"/discover/movies/genre/{TmdbGenreFamily}?page=1", [TmdbGenreFamily, 28], [(9001, 6.0)]);
        RegisterRoute($"/genre/{TmdbGenreFamily}?page=1", [TmdbGenreFamily], [(9001, 6.0)]);
        RegisterRoute($"/genre/{TmdbGenreFamily}?page=2", [TmdbGenreFamily], []);
        RegisterRoute($"/genre/{TmdbGenreAnimation}?page=1", [TmdbGenreAnimation], []);
        RegisterRoute($"/genre/{TmdbGenreTvKids}?page=1", [TmdbGenreTvKids], [(9002, 6.0)]);
        RegisterRoute($"/genre/{TmdbGenreTvKids}?page=2", [TmdbGenreTvKids], []);
        // Family TV (page 1) shares the /genre/10751?page=1 suffix with Family movies above.
        _handler.RegisterResponse(HttpMethod.Get, "/movie/9001", HttpStatusCode.OK, """{"id":9001,"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"6"}]}]}}""");
        _handler.RegisterResponse(HttpMethod.Get, "/tv/9001", HttpStatusCode.OK, """{"id":9001,"contentRatings":{"results":[{"iso_3166_1":"DE","rating":"6"}]}}""");
        _handler.RegisterResponse(HttpMethod.Get, "/tv/9002", HttpStatusCode.OK, """{"id":9002,"contentRatings":{"results":[{"iso_3166_1":"DE","rating":"6"}]}}""");

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        Assert.NotEmpty(recorded!);
        // Every persisted item came from a child route; the top-genre (28) route was never served.
        Assert.All(recorded!, r => Assert.True(r.TmdbId is 9001 or 9002));
        Assert.DoesNotContain(_handler.Requests, request => request.Path.Contains("/genre/28", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_UserWithLanguagePreference_IssuesLanguageQueries()
    {
        var profile = NewProfile();
        // ChosenCount >= 3 -> GetPrimaryLanguageForDiscovery returns "de".
        profile.LanguageProfile["de"] = new LanguageProfileEntry { ChosenCount = 5 };
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));

        RegisterGenreMovieResults(28, []);
        RegisterMovieRoute("/movies/language/de?page=1", [Candidate(7100, 8.2)]);
        RegisterMovieRoute("/tv/language/de?page=1", []);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        Assert.Contains(recorded!, r => r.TmdbId == 7100);
    }

    [Fact]
    public async Task ColdStart_EmptyProviderResults_ProducesNoResultForThatUser()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "new-user" };
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(profile.UserId, It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ColdStart_NewEnabledUserGetsPopularMoviesSeriesAndTrendingWithoutInventedHistory()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "new-user" };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, (int?)null));
        RegisterMovieRoute("/api/v1/discover/movies?page=1", [Candidate(3001, 8.0)]);
        RegisterTvRoute("/api/v1/discover/tv?page=1", [Candidate(3001, 8.5)]);
        RegisterMovieRoute("/api/v1/discover/trending?mediaType=all&timeWindow=week&page=1", [Candidate(3002, 9.0)]);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        var result = Assert.Single(await _cache.LoadAsync(CancellationToken.None));
        Assert.Equal(profile.UserId, result.UserId);
        Assert.Contains(result.Recommendations, item => item.TmdbId == 3001 && item.MediaType == "movie");
        Assert.Contains(result.Recommendations, item => item.TmdbId == 3001 && item.MediaType == "tv");
        Assert.Contains(result.Recommendations, item => item.TmdbId == 3002);
        Assert.All(result.Recommendations, item =>
        {
            var features = Assert.IsType<CandidateFeatures>(item.ScoringFeatures);
            Assert.Equal(0.0, features.GenreSimilarity);
            Assert.False(features.HasUserInteraction);
            Assert.Equal(EngineConstants.ComputeColdStartPrior(features.CombinedCriticScore, features.RecencyScore, features.PopularityScore), item.Score);
            Assert.DoesNotContain(item.ReasonKey, new[] { "reasonGenre", "reasonPersonNamed" });
        });
        Assert.NotEmpty(_sut.FilterConsumedItems(profile.UserId, result).Recommendations);
        Assert.Empty(profile.WatchedItems);
        Assert.Empty(profile.GenreDistribution);
        Assert.Equal(0, profile.FavoriteCount);
        Assert.False(_perUserRegistry.HasPerUserModel(profile.UserId));
        Assert.DoesNotContain(_handler.Requests, request => request.Path.Contains("/genre/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ColdStart_RestrictedNewUserStillRequiresVerifiedAllowedCertificatesAndOwnExclusions()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "restricted-new-user", MaxParentalRating = 12 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterMovieRoute("/api/v1/discover/movies?page=1", [Candidate(3101, 8), Candidate(3102, 9), Candidate(3103, 9), Candidate(3104, 9), Candidate(3105, 9)]);
        _handler.RegisterResponse(HttpMethod.Get, "/movie/3101", HttpStatusCode.OK, """{"id":3101,"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"6"}]}]}}""");
        _handler.RegisterResponse(HttpMethod.Get, "/movie/3102", HttpStatusCode.OK, """{"id":3102,"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"18"}]}]}}""");
        _handler.RegisterResponse(HttpMethod.Get, "/movie/3103", HttpStatusCode.OK, """{"id":3103}""");
        _feedbackStore.Setup(store => store.GetDismissedItems(profile.UserId)).Returns(new HashSet<(int, string)> { (3104, "movie") });
        _feedbackStore.Setup(store => store.GetRequestedItems(profile.UserId)).Returns(new HashSet<(int, string)> { (3105, "movie") });

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.Equal(3101, Assert.Single(Assert.Single(await _cache.LoadAsync(CancellationToken.None)).Recommendations).TmdbId);
        Assert.Empty(profile.WatchedItems);
        Assert.False(_perUserRegistry.HasPerUserModel(profile.UserId));
    }

    [Fact]
    public async Task RestrictedMetadataEnrichment_DropsNewlyAvailableTitlesBeforeScoring()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "restricted-new-user", MaxParentalRating = 12 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterMovieRoute("/api/v1/discover/movies?page=1", [Candidate(3150, 8)]);
        _handler.RegisterResponse(HttpMethod.Get, "/movie/3150", HttpStatusCode.OK, """{"id":3150,"mediaInfo":{"status":5},"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"6"}]}]}}""");
        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);
        Assert.Empty(await _cache.LoadAsync(CancellationToken.None));
        _feedbackStore.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ColdStart_ChildUserKeepsChildRetrievalRoutesAndCertificateChecks()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "child-new-user", MaxParentalRating = 6 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        foreach (var path in new[] { $"/api/v1/discover/movies/genre/{TmdbGenreFamily}?page=2", $"/api/v1/discover/movies/genre/{TmdbGenreAnimation}?page=1", $"/api/v1/discover/tv/genre/{TmdbGenreTvKids}?page=1", $"/api/v1/discover/tv/genre/{TmdbGenreTvKids}?page=2", $"/api/v1/discover/tv/genre/{TmdbGenreFamily}?page=1" })
        {
            _handler.RegisterResponse(HttpMethod.Get, path, HttpStatusCode.OK, """{"results":[]}""");
        }

        RegisterMovieRoute($"/api/v1/discover/movies/genre/{TmdbGenreFamily}?page=1", [Candidate(3201, 8), Candidate(3202, 8)]);
        _handler.RegisterResponse(HttpMethod.Get, "/movie/3201", HttpStatusCode.OK, """{"id":3201,"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"6"}]}]}}""");
        _handler.RegisterResponse(HttpMethod.Get, "/movie/3202", HttpStatusCode.OK, """{"id":3202}""");

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.Equal(3201, Assert.Single(Assert.Single(await _cache.LoadAsync(CancellationToken.None)).Recommendations).TmdbId);
        Assert.DoesNotContain(_handler.Requests, request => request.Path.Contains("/discover/trending", StringComparison.Ordinal));
        Assert.DoesNotContain(_handler.Requests, request => request.Path.EndsWith("/discover/movies?page=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ColdStart_RealPreferenceSwitchesBackToTheExistingPersonalizedPath()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "new-user" };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterMovieRoute("/api/v1/discover/movies?page=1", [Candidate(3301, 8)]);
        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);
        Assert.Equal(3301, Assert.Single(Assert.Single(await _cache.LoadAsync(CancellationToken.None)).Recommendations).TmdbId);
        profile.GenreDistribution["Action"] = 1;
        profile.FavoriteCount = 1;
        RegisterGenreMovieResults(28, [Candidate(3302, 8)]);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.Equal(3302, Assert.Single(Assert.Single(await _cache.LoadAsync(CancellationToken.None)).Recommendations).TmdbId);
        Assert.Contains(_handler.Requests, request => request.Path.Contains("/genre/28", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdStart_ProviderFailurePreservesPreviousPoolInsteadOfClaimingAnEmptyGeneration(bool malformedJson)
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "new-user" };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        Assert.True(_cache.Save([new DiscoveryResult { UserId = profile.UserId, Recommendations = [new DiscoveryRecommendation { TmdbId = 3401 }] }]));
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/discover/movies?page=1", malformedJson ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, malformedJson ? "{broken" : "");

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.Equal(3401, Assert.Single(Assert.Single(await _cache.LoadAsync(CancellationToken.None)).Recommendations).TmdbId);
        _feedbackStore.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_ExcludesUserDismissedAndRequestedItems()
    {
        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(601, 8.0), Candidate(602, 8.0)]);

        // The user dismissed candidate 601 -> it must be merged into the exclusion set for this user.
        _feedbackStore.Setup(f => f.GetDismissedItems(profile.UserId))
            .Returns(new HashSet<(int, string)> { (601, "movie") });

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        Assert.DoesNotContain(recorded!, r => r.TmdbId == 601);
        Assert.Contains(recorded!, r => r.TmdbId == 602);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_AllCandidatesFilteredOut_NoResultForUser()
    {
        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        // Below the 5.0 quality floor -> DeduplicateAndFilter yields zero -> null result for the user.
        RegisterGenreMovieResults(28, [Candidate(701, 4.0)]);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(profile.UserId, It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingCertifications_PreserveThePriorPoolOnlyWhenTheProviderPassWasIncomplete(bool incomplete)
    {
        var profile = NewProfile();
        profile.MaxParentalRating = 6;
        profile.GenreDistribution = new Dictionary<string, int> { ["Family"] = 5 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        var before = DateTime.UtcNow.AddHours(-1);
        Assert.True(_cache.Save([new DiscoveryResult { UserId = profile.UserId, GeneratedAt = before, Recommendations = [new DiscoveryRecommendation { TmdbId = 9600, CertificationScore = 6, CertificationPolicyCountry = "*" }] }]));
        RegisterMovieRoute("/api/v1/discover/movies/genre/10751?page=1", [Candidate(9601, 9), Candidate(9602, 9)]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9601", HttpStatusCode.OK, """{"id":9601,"genres":[{"id":10751}]}""");
        if (incomplete) _handler.RegisterFailure(HttpMethod.Get, "/api/v1/movie/9602", new TaskCanceledException("provider detail request timed out"));
        else _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9602", HttpStatusCode.OK, """{"id":9602,"genres":[{"id":10751}]}""");
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var pools = await _cache.LoadAsync(TestContext.Current.CancellationToken);
        if (incomplete)
        {
            var retained = Assert.Single(pools);
            Assert.Equal(before, retained.GeneratedAt);
            Assert.Equal(9600, Assert.Single(retained.Recommendations).TmdbId);
        }
        else
        {
            Assert.Empty(pools);
        }
    }

    [Fact]
    public async Task StudioOnlyHistory_LabelsUnenrichedCardsAsMetadataOnlyInsteadOfPersonalMatches()
    {
        var profile = NewProfile();
        profile.GenreDistribution.Clear();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Studios = ["Studio A"], TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Studio A") });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        var candidates = Enumerable.Range(9800, 25).Select(id => Candidate(id, id < 9820 ? 9 : 8.5)).ToArray();
        RegisterMovieRoute("/api/v1/discover/movies?page=1", candidates);
        foreach (var id in Enumerable.Range(9800, 20))
        {
            _handler.RegisterResponse(HttpMethod.Get, $"/api/v1/movie/{id}", HttpStatusCode.OK, $$"""{"id":{{id}},"productionCompanies":[{"id":1,"name":"Studio A"}]}""");
        }

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var result = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        var missingMetadata = result.Recommendations.Where(recommendation => recommendation.TmdbId >= 9820).ToList();
        Assert.Equal(5, missingMetadata.Count);
        Assert.All(missingMetadata, recommendation =>
        {
            Assert.False(recommendation.IsPersonalized);
            var features = recommendation.ScoringFeatures!;
            Assert.Equal(EngineConstants.ComputeColdStartPrior(features.CombinedCriticScore, features.RecencyScore, features.PopularityScore), recommendation.Score, 12);
            Assert.NotEqual("reasonStudioNamed", recommendation.ReasonKey);
        });
        Assert.Contains(result.Recommendations, recommendation => recommendation.IsPersonalized && recommendation.ReasonKey == "reasonStudioNamed");
    }

    [Theory]
    [InlineData("studio", "reasonStudioNamed")]
    [InlineData("franchise", "reasonFranchiseNamed")]
    [InlineData("person", "reasonPersonNamed")]
    public async Task PersonalMetadataWithoutGenres_RemainsSelectableInForYou(string signal, string reason)
    {
        var profile = NewProfile();
        profile.GenreDistribution.Clear();
        var row = new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true };
        profile.WatchedItems.Add(row);
        if (signal == "studio")
        {
            row.Studios = ["Studio A"];
            row.TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Studio A");
        }
        if (signal == "franchise") row.TmdbCollectionId = 123;
        if (signal == "person")
        {
            row.LastPlayedDate = DateTime.UtcNow.AddDays(-1);
            profile.PeopleProfile["Director A"] = 5;
            row.Credits = new CreditMetadataSnapshot
            {
                SourceItemId = row.ItemId,
                Cast = new CreditField { Complete = true, AcquiredAtUtc = DateTime.UtcNow.AddMinutes(-1), People = [] },
                Crew = new CreditField { Complete = true, AcquiredAtUtc = DateTime.UtcNow.AddMinutes(-1), People = [new() { Name = "Director A", Kind = Jellyfin.Data.Enums.PersonKind.Director }] }
            };
            for (var index = 0; index < 4; index++)
            {
                var id = Guid.NewGuid();
                profile.WatchedItems.Add(new WatchedItemInfo { ItemId = id, ItemType = "Movie", Played = true, LastPlayedDate = row.LastPlayedDate, Credits = row.Credits with { SourceItemId = id } });
            }
        }
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterMovieRoute("/api/v1/discover/movies?page=1", [Candidate(9700, 9)]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9700", HttpStatusCode.OK, """{"id":9700,"collection":{"id":123,"name":"Actual saga"},"productionCompanies":[{"id":1,"name":"Studio A"}],"credits":{"crew":[{"name":"Director A","job":"Director"}]}}""");
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var result = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        var recommendation = Assert.Single(result.Recommendations);
        Assert.True(recommendation.IsPersonalized);
        Assert.True(recommendation.Score >= DiscoverySelection.MinimumPersonalScore);
        Assert.False(recommendation.ScoringFeatures!.HasGenreEvidence);
        Assert.Equal(0, recommendation.ScoringFeatures.GenreSimilarity);
        Assert.Equal(reason, recommendation.ReasonKey);
    }

    [Fact]
    public async Task ProviderOnlyGenre_UsesFallbackRetrievalAndLearnsItsVerifiedIdentity()
    {
        var profile = NewProfile();
        var alias = "Provider genre " + Guid.NewGuid().ToString("N");
        profile.GenreDistribution = new Dictionary<string, int> { [alias] = 5 };
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Genres = [alias] });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterMovieRoute("/api/v1/discover/movies?page=1", [Candidate(6800, 9)]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/6800", HttpStatusCode.OK, $$"""{"id":6800,"genres":[{"id":28,"name":"{{alias}}"}]}""");
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var result = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        var recommendation = Assert.Single(result.Recommendations);
        Assert.Equal(6800, recommendation.TmdbId);
        Assert.Equal(1, recommendation.ScoringFeatures!.GenreSimilarity);
        Assert.True(recommendation.IsPersonalized);
        Assert.Equal(alias, recommendation.RelatedInfo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalDetails_AreBoundedAndSelectedStatusChecksAreIndependentOfCredits(bool people)
    {
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10 };
        if (people) profile.PeopleProfile["Favorite Director"] = 5;
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, Enumerable.Range(8000, 60).Select(id => Candidate(id, 8)).ToArray());
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var details = _handler.Requests.Where(request => request.Path.StartsWith("/api/v1/movie/", StringComparison.Ordinal)).ToList();
        Assert.Equal(40, details.Count);
        Assert.Equal(20, details.Select(request => request.Path).Distinct().Count());
        Assert.All(details.GroupBy(request => request.Path), group => Assert.Equal(2, group.Count()));
        var pool = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(20, pool.Recommendations.Count);
    }

    [Fact]
    public async Task FreshOwnPool_PreservesDiverseMembershipAndScoreOrderThroughDiskCacheAndApi()
    {
        var profile = NewProfile();
        profile.MaxParentalRating = 18;
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10, ["Crime"] = 10, ["Drama"] = 10 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((Available: true, MaximumRating: (int?)18));

        var highIds = Enumerable.Range(91000, 19).ToArray();
        var lowIds = Enumerable.Range(91100, 18).ToArray();
        RegisterRoute("/genre/28?page=1", [28], highIds.Select(id => Candidate(id, 9)).ToArray());
        RegisterRoute("/genre/80?page=1", [80], lowIds.Where((_, index) => index % 2 == 0).Select(id => Candidate(id, 8)).ToArray());
        RegisterRoute("/genre/18?page=1", [18], lowIds.Where((_, index) => index % 2 != 0).Select(id => Candidate(id, 8)).ToArray());
        foreach (var id in highIds.Concat(lowIds))
        {
            var collection = highIds.Contains(id) ? "{\"id\":99,\"name\":\"High-rated saga\"}" : "null";
            _handler.RegisterResponse(HttpMethod.Get, $"/api/v1/movie/{id}", HttpStatusCode.OK,
                $$"""{"id":{{id}},"collection":{{collection}},"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"6"}]}] } }""");
        }

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var inMemory = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        using var diskCache = new DiscoveryCacheService(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryCacheService>>(), _cacheFilePath);
        var fromDisk = Assert.Single(await diskCache.LoadAsync(TestContext.Current.CancellationToken));

        Assert.Equal(20, inMemory.Recommendations.Count);
        Assert.Equal(2, inMemory.Recommendations.Count(item => item.TmdbCollectionId == 99));
        Assert.Equal(lowIds, inMemory.Recommendations.Where(item => item.TmdbCollectionId != 99).Select(item => item.TmdbId).OrderBy(id => id));
        Assert.Equal(inMemory.Recommendations.OrderByDescending(item => item.Score).Select(item => item.TmdbId), inMemory.Recommendations.Select(item => item.TmdbId));
        Assert.True(inMemory.Recommendations.Where(item => item.TmdbCollectionId == 99).Min(item => item.Score)
            > inMemory.Recommendations.Where(item => item.TmdbCollectionId != 99).Max(item => item.Score));
        Assert.Equal(inMemory.Recommendations.Select(item => item.TmdbId), fromDisk.Recommendations.Select(item => item.TmdbId));
        Assert.Equal(inMemory.Recommendations.Select(item => BitConverter.DoubleToInt64Bits(item.Score)), fromDisk.Recommendations.Select(item => BitConverter.DoubleToInt64Bits(item.Score)));
        Assert.Equal(inMemory.Recommendations.Select(item => item.ScoringFeatures!.ToVector()), fromDisk.Recommendations.Select(item => item.ScoringFeatures!.ToVector()));

        var controller = new Jellyfin.Plugin.JellyfinHelper.Api.DiscoveryController(diskCache, _sut, _feedbackStore.Object,
            Mock.Of<ILogger<Jellyfin.Plugin.JellyfinHelper.Api.DiscoveryController>>());
        var response = await controller.GetDiscoveryResults(cancellationToken: TestContext.Current.CancellationToken);
        var delivered = Assert.Single(Assert.IsType<IReadOnlyList<DiscoveryResult>>(
            Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(response.Result).Value, exactMatch: false));
        Assert.Equal(fromDisk.Recommendations.Take(10).Select(item => item.TmdbId), delivered.Recommendations.Select(item => item.TmdbId));
        Assert.Equal(delivered.Recommendations.OrderByDescending(item => item.Score).Select(item => item.TmdbId), delivered.Recommendations.Select(item => item.TmdbId));
        Assert.Equal(fromDisk.GeneratedAt, delivered.GeneratedAt);
    }

    [Fact]
    public async Task SlowOptionalDetails_RespectTheSharedDeadlineAndStillProduceRecommendations()
    {
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, Enumerable.Range(8200, 60).Select(id => Candidate(id, 8)).ToArray());
        _handler.DetailResponseDelay = TimeSpan.FromMinutes(1);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        timer.Stop();
        var pool = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(20, pool.Recommendations.Count);
        Assert.All(pool.Recommendations, recommendation => Assert.False(recommendation.ScoringFeatures!.IsExternalFeatureKnown(FeatureIndex.FranchiseAffinity)));
        Assert.False(TestContext.Current.CancellationToken.IsCancellationRequested);
        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(SeerrDiscoveryService.OptionalMetadataBudgetMs - 1000), "The optional pass must use its complete shared budget, not a single-request limit.");
        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(SeerrDiscoveryService.OptionalMetadataBudgetMs + SeerrDiscoveryService.RequiredMetadataBudgetMs + 3000), "Optional and status deadlines remain bounded, not renewed per batch.");
        Assert.InRange(_handler.MaxConcurrentDelayedDetails, 1, 3);
        // Optional details and final status checks each visit a title at most once.
        // The two passes share the same service-wide three-request admission.
        var details = _handler.Requests.Where(request => request.Path.StartsWith("/api/v1/movie/", StringComparison.Ordinal)).ToList();
        Assert.InRange(details.Count, 1, SeerrDiscoveryService.CreditsEnrichmentBudget + pool.Recommendations.Count);
        Assert.All(details.GroupBy(request => request.Path), group => Assert.InRange(group.Count(), 1, 2));
    }

    [Fact]
    public async Task CollectionMemberships_AreSharedAcrossUsersWithoutSharingTheirCounts()
    {
        var first = NewProfile();
        var second = NewProfile();
        var titleA = Guid.NewGuid();
        var titleB = Guid.NewGuid();
        var titleC = Guid.NewGuid();
        first.WatchedItems.Add(new WatchedItemInfo { ItemId = titleA, ItemType = "Movie", Played = true, Genres = ["Action"] });
        second.WatchedItems.Add(new WatchedItemInfo { ItemId = titleB, ItemType = "Movie", Played = true, Genres = ["Action"] });
        second.WatchedItems.Add(new WatchedItemInfo { ItemId = titleC, ItemType = "Movie", Played = true, Genres = ["Action"] });
        var collection = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        _libraryManager.Setup(library => library.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes != null && query.IncludeItemTypes.Contains(BaseItemKind.BoxSet)))).Returns([collection]);
        _linkedChildren.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)LinkedChildType.Manual)).Returns([titleA, titleB, titleC]);
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(first, second));
        RegisterGenreMovieResults(28, [Candidate(9800, 9)]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9800", HttpStatusCode.OK, """{"id":9800,"collection":{"id":123,"name":"Actual saga"}}""");

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);

        var pools = await _cache.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, pools.Count);
        Assert.Equal(EngineConstants.ComputeCollectionProgressionBoost(1), Assert.Single(pools.Single(pool => pool.UserId == first.UserId).Recommendations).ScoringFeatures!.CollectionProgressionBoost);
        Assert.Equal(EngineConstants.ComputeCollectionProgressionBoost(2), Assert.Single(pools.Single(pool => pool.UserId == second.UserId).Recommendations).ScoringFeatures!.CollectionProgressionBoost);
        _linkedChildren.Verify(service => service.GetLinkedChildrenIds(collection.Id, (int)LinkedChildType.Manual), Times.Once);
        _libraryManager.Verify(library => library.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes != null && query.IncludeItemTypes.Contains(BaseItemKind.BoxSet))), Times.Once);
    }

    [Fact]
    public async Task EmptyOrNonEngagedHistory_DoesNotReadCollectionMemberships()
    {
        var first = NewProfile();
        var second = NewProfile();
        second.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie" });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(first, second));
        RegisterGenreMovieResults(28, [Candidate(9800, 9)]);

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, (await _cache.LoadAsync(TestContext.Current.CancellationToken)).Count);
        _libraryManager.Verify(library => library.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes != null && query.IncludeItemTypes.Contains(BaseItemKind.BoxSet))), Times.Never);
        _linkedChildren.Verify(service => service.GetLinkedChildrenIds(It.IsAny<Guid>(), It.IsAny<int>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectionLookupFailure_KeepsProgressionUnknownRatherThanObservingZero(bool throws)
    {
        var profile = NewProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Action"] });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _libraryManager.Setup(library => library.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes != null && query.IncludeItemTypes.Contains(BaseItemKind.BoxSet))))
            .Returns(() => throws ? throw new InvalidOperationException("offline") : null!);
        RegisterGenreMovieResults(28, [Candidate(9800, 9)]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/9800", HttpStatusCode.OK, """{"id":9800,"collection":{"id":123,"name":"Actual saga"}}""");

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);

        var recommendation = Assert.Single(Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken)).Recommendations);
        Assert.False(recommendation.ScoringFeatures!.IsExternalFeatureKnown(FeatureIndex.CollectionProgressionBoost));
        Assert.True(recommendation.AvailabilityVerified);
    }

    [Fact]
    public async Task WarmCachedAvailableTitles_DoNotConsumeTheOptionalEnrichmentSelectionLimit()
    {
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, Enumerable.Range(8100, 20).Select(id => Candidate(id, 9)).ToArray());
        foreach (var id in Enumerable.Range(8100, 20))
        {
            _handler.RegisterResponse(HttpMethod.Get, $"/api/v1/movie/{id}", HttpStatusCode.OK, $$"""{"id":{{id}},"mediaInfo":{"status":5} }""");
        }
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        Assert.Empty(Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken)).Recommendations);
        var priorCalls = _handler.Requests.Count;
        RegisterGenreMovieResults(28, Enumerable.Range(8100, 40).Select(id => Candidate(id, id < 8120 ? 9 : 8)).ToArray());
        foreach (var id in Enumerable.Range(8120, 20))
        {
            _handler.RegisterResponse(HttpMethod.Get, $"/api/v1/movie/{id}", HttpStatusCode.OK, $$"""{"id":{{id}}}""");
        }

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);

        var pool = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(20, pool.Recommendations.Count);
        Assert.All(pool.Recommendations, recommendation =>
        {
            Assert.InRange(recommendation.TmdbId, 8120, 8139);
            Assert.True(recommendation.AvailabilityVerified);
        });
        var detailCalls = _handler.Requests.Skip(priorCalls).Where(request => request.Path.StartsWith("/api/v1/movie/", StringComparison.Ordinal)).ToList();
        Assert.Equal(40, detailCalls.Count);
        Assert.All(detailCalls.GroupBy(request => request.Path), group => Assert.Equal(2, group.Count()));
        Assert.All(detailCalls, call => Assert.InRange(int.Parse(call.Path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture), 8120, 8139));
    }

    [Fact]
    public async Task FinalScoring_RetainsCandidatesOutsideTheDetailEnrichmentBudget()
    {
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, Enumerable.Range(8100, 40).Select(id => Candidate(id, id < 8120 ? 9 : 8)).ToArray());
        foreach (var id in Enumerable.Range(8100, 20))
        {
            _handler.RegisterResponse(HttpMethod.Get, $"/api/v1/movie/{id}", HttpStatusCode.OK, $$"""{"id":{{id}},"mediaInfo":{"status":{{(int)SeerrMediaStatus.Available}} } }""");
        }

        foreach (var id in Enumerable.Range(8120, 20))
        {
            // Late status responses contain metadata, but must not retroactively enrich scoring inputs.
            _handler.RegisterResponse(HttpMethod.Get, $"/api/v1/movie/{id}", HttpStatusCode.OK,
                $$"""{"id":{{id}},"mediaInfo":null,"collection":{"id":99},"credits":{"cast":[{"name":"Late actor","order":0}] } }""");
        }

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var pool = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(20, pool.Recommendations.Count);
        Assert.All(pool.Recommendations, recommendation => Assert.InRange(recommendation.TmdbId, 8120, 8139));
        Assert.All(pool.Recommendations, recommendation =>
        {
            Assert.True(recommendation.AvailabilityVerified);
            Assert.Null(recommendation.KnownPeople);
            Assert.Equal(0, recommendation.TmdbCollectionId);
            Assert.False(recommendation.ScoringFeatures!.IsExternalFeatureKnown(FeatureIndex.FranchiseAffinity));
        });
        Assert.Equal(40, _handler.Requests.Count(request => request.Path.StartsWith("/api/v1/movie/", StringComparison.Ordinal)));
        Assert.Equal(pool.Recommendations.OrderByDescending(item => item.Score).Select(item => item.TmdbId), pool.Recommendations.Select(item => item.TmdbId));
    }

    [Fact]
    public async Task SelectedStatusChecks_RemoveNewRequestsAndVerifyEveryReplacementWithoutChangingFeatures()
    {
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10 };
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        var discovered = BuildDiscoverJson([28], Enumerable.Range(8500, 30).Select(id => Candidate(id, 9 - (id - 8500) * 0.01)).ToArray());
        var detailCalls = new Dictionary<int, int>();
        _handler.ResponseOverride = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.StartsWith("/api/v1/movie/", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(path.EndsWith("/genre/28", StringComparison.Ordinal) ? discovered : "{\"results\":[]}"));
            }

            var id = int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
            var ordinal = detailCalls.GetValueOrDefault(id) + 1;
            detailCalls[id] = ordinal;
            var status = ordinal > 1 && id < 8504 ? id - 8500 + 2 : 1;
            var json = $$"""{"id":{{id}},"mediaInfo":{"status":{{status}} },"collection":{"id":{{(ordinal == 1 && id < 8520 ? 0 : 99)}} } }""";
            return Task.FromResult(JsonResponse(json));
        };

        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var pool = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(20, pool.Recommendations.Count);
        Assert.DoesNotContain(pool.Recommendations, item => item.TmdbId < 8504);
        Assert.All(pool.Recommendations, item => Assert.True(item.AvailabilityVerified));
        foreach (var id in Enumerable.Range(8520, 4))
        {
            var replacement = Assert.Single(pool.Recommendations, item => item.TmdbId == id);
            Assert.Equal(1, detailCalls[id]);
            Assert.Equal(0, replacement.TmdbCollectionId);
            Assert.False(replacement.ScoringFeatures!.IsExternalFeatureKnown(FeatureIndex.FranchiseAffinity));
        }
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_UserWithPeoplePreferences_EnrichesTopCandidates()
    {
        var profile = NewProfile();
        // People appearing in >= 2 items surface via TopPeople -> BuildPreferredPeopleSet non-empty.
        profile.PeopleProfile["Christopher Nolan"] = 5;
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));

        RegisterGenreMovieResults(28, [Candidate(801, 8.5)]);
        // Detail endpoint returns credits so EnrichTopCandidatesWithCreditsAsync populates KnownPeople.
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/801", HttpStatusCode.OK, """
        {
          "id": 801,
          "credits": {
            "crew": [ { "id": 1, "name": "Christopher Nolan", "job": "Director" } ],
            "cast": [ { "id": 2, "name": "Cillian Murphy", "order": 0 } ]
          }
        }
        """);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        var rec = Assert.Single(recorded!, r => r.TmdbId == 801);
        Assert.NotNull(rec.KnownPeople);
        Assert.Contains("Christopher Nolan", rec.KnownPeople!);
        Assert.Contains("Cillian Murphy", rec.KnownPeople!);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_DiscoverQueryReturnsResults_ThenSchedulesInterQueryDelay()
    {
        // A successful discover query parses results and sets delayAfter=true; the finally-block
        // delay then runs with a non-cancelled token. The candidate must flow through to persistence.
        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(901, 7.8)]);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        Assert.Contains(recorded!, r => r.TmdbId == 901);
    }

    [Fact]
    public async Task FailedPrimaryGenreQueryDefersReplacementInsteadOfPublishingAPartialPool()
    {
        // Two top genres: the first (Action -> 28) errors, the second (Comedy -> 35) succeeds.
        // A failed primary route cannot establish a complete replacement pool.
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10, ["Comedy"] = 8 };
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(h => h.GetUserWatchProfile(profile.UserId)).Returns(profile);
        _history.Setup(h => h.GetUserParentalPolicy(profile.UserId)).Returns((true, (int?)null));
        var original = new DiscoveryResult { UserId = profile.UserId, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 999, MediaType = "movie", AvailabilityVerified = true }] };
        Assert.True(await _cache.SaveAsync([original], TestContext.Current.CancellationToken));

        // First genre (Action -> 28) fails with 500; its body would parse to candidate 1000 if the
        // non-success branch wrongly fell through. Second genre (Comedy -> 35) succeeds.
        _handler.RegisterResponse(
            HttpMethod.Get, "/genre/28?page=1", HttpStatusCode.InternalServerError,
            BuildDiscoverJson([28], (1000, 8.0)));
        RegisterGenreMovieResults(35, [Candidate(1001, 8.0)]);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.Null(recorded);
        var retained = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(original.GeneratedAt, retained.GeneratedAt);
        Assert.Equal(999, Assert.Single(retained.Recommendations).TmdbId);
    }

    // Arr library exclusion set

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_ExcludesRadarrLibraryMovies()
    {
        Plugin.Instance!.Configuration.RadarrInstances =
        [
            new ArrInstanceConfig { Name = "R", Url = "http://radarr", ApiKey = "k" }
        ];
        _arr.Setup(a => a.GetRadarrMoviesAsync("http://radarr", "k", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ArrMovie { TmdbId = 1101 }]);

        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(1101, 8.0), Candidate(1102, 8.0)]);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        Assert.DoesNotContain(recorded!, r => r.TmdbId == 1101 && r.MediaType == "movie");
        Assert.Contains(recorded!, r => r.TmdbId == 1102);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_ExcludesSonarrLibrarySeries()
    {
        Plugin.Instance!.Configuration.SonarrInstances =
        [
            new ArrInstanceConfig { Name = "S", Url = "http://sonarr", ApiKey = "k" }
        ];
        _arr.Setup(a => a.GetSonarrSeriesAsync("http://sonarr", "k", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ArrSeries { TmdbId = 1201 }]);

        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        // TV Action maps to 10759; results are stamped "tv" by the service.
        RegisterTvRoute("/genre/10759?page=1", [Candidate(1201, 8.0), Candidate(1202, 8.0)]);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        Assert.DoesNotContain(recorded!, r => r.TmdbId == 1201 && r.MediaType == "tv");
        Assert.Contains(recorded!, r => r.TmdbId == 1202 && r.MediaType == "tv");
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_RadarrFetchThrows_ContinuesWithRemainingWork()
    {
        Plugin.Instance!.Configuration.RadarrInstances =
        [
            new ArrInstanceConfig { Name = "R", Url = "http://radarr", ApiKey = "k" }
        ];
        _arr.Setup(a => a.GetRadarrMoviesAsync("http://radarr", "k", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("radarr down"));

        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(1301, 8.0)]);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        // The per-instance catch swallows the Arr failure; discovery still completes and persists.
        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GenerateDiscoveryRecommendationsAsync_LibraryQueryThrows_StillAppliesArrExclusions()
    {
        // The Jellyfin-library exclusion source runs first in BuildExclusionSetAsync. A non-fatal
        // failure there must not abort the run before Radarr/Sonarr exclusions apply.
        _libraryManager.Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Throws(new InvalidOperationException("library unavailable"));

        Plugin.Instance!.Configuration.RadarrInstances =
        [
            new ArrInstanceConfig { Name = "R", Url = "http://radarr", ApiKey = "k" }
        ];
        _arr.Setup(a => a.GetRadarrMoviesAsync("http://radarr", "k", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ArrMovie { TmdbId = 1401 }]);

        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(1401, 8.0), Candidate(1402, 8.0)]);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        // Generation still persisted, and the Radarr exclusion still fired despite the library scan failing.
        Assert.NotNull(recorded);
        Assert.DoesNotContain(recorded!, r => r.TmdbId == 1401 && r.MediaType == "movie");
        Assert.Contains(recorded!, r => r.TmdbId == 1402);
    }

    // Per-user error / best-effort branches inside the full pipeline

    [Fact]
    public async Task GenerateForUser_MalformedSeerrUrl_SkipsUserWithoutRecordingShown()
    {
        // Non-empty but unparseable URL passes GenerateDiscovery's whitespace guard, then the per-user ValidateSeerrConfig throws UriFormatException.
        Plugin.Instance!.Configuration.SeerrUrl = "not-a-url";
        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(profile.UserId, It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GenerateDiscovery_DismissedItemsLookupThrows_StillGeneratesForUser()
    {
        // The dismissed/requested lookup is best-effort: a non-fatal failure must be swallowed
        // and the exclusion set falls back to library-only, so generation still persists.
        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(1601, 8.0)]);

        _feedbackStore.Setup(f => f.GetDismissedItems(profile.UserId))
            .Throws(new InvalidOperationException("feedback store unavailable"));

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        Assert.Contains(recorded!, r => r.TmdbId == 1601);
    }

    [Fact]
    public async Task GenerateDiscovery_DiscoverQueryTimesOut_SkipsThoseCandidatesAndContinues()
    {
        // Two top genres: the first query times out (TaskCanceledException with a NON-cancelled token = upstream timeout), the second succeeds.
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10, ["Comedy"] = 8 };
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));

        // ThrowNext is one-shot: the first HTTP SendAsync (movie genre 28) throws a timeout.
        _handler.ThrowNext = new TaskCanceledException("upstream timeout");
        RegisterGenreMovieResults(35, [Candidate(1701, 8.0)]);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        Assert.Contains(recorded!, r => r.TmdbId == 1701);
    }

    [Fact]
    public async Task MalformedPrimaryGenreQueryDefersReplacementInsteadOfPublishingAPartialPool()
    {
        // The first genre route returns HTTP 200 with invalid JSON (JsonException on Deserialize);
        // the second has valid candidates. Neither route can manufacture a complete replacement.
        var profile = NewProfile();
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10, ["Comedy"] = 8 };
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        _history.Setup(h => h.GetUserWatchProfile(profile.UserId)).Returns(profile);
        _history.Setup(h => h.GetUserParentalPolicy(profile.UserId)).Returns((true, (int?)null));
        var original = new DiscoveryResult { UserId = profile.UserId, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 999, MediaType = "movie", AvailabilityVerified = true }] };
        Assert.True(await _cache.SaveAsync([original], TestContext.Current.CancellationToken));

        _handler.RegisterResponse(HttpMethod.Get, "/genre/28?page=1", HttpStatusCode.OK, "{ not valid json ]");
        RegisterGenreMovieResults(35, [Candidate(1801, 8.0)]);

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.Null(recorded);
        var retained = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(original.GeneratedAt, retained.GeneratedAt);
        Assert.Equal(999, Assert.Single(retained.Recommendations).TmdbId);
    }

    [Fact]
    public async Task GenerateDiscovery_SonarrFetchThrows_ContinuesAndPersists()
    {
        // Mirror of the Radarr-throws test for the Sonarr exclusion branch: a per-instance
        // Sonarr failure is swallowed and discovery still completes and persists.
        Plugin.Instance!.Configuration.SonarrInstances =
        [
            new ArrInstanceConfig { Name = "S", Url = "http://sonarr", ApiKey = "k" }
        ];
        _arr.Setup(a => a.GetSonarrSeriesAsync("http://sonarr", "k", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("sonarr down"));

        var profile = NewProfile();
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(1901, 8.0)]);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        _feedbackStore.Verify(
            f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GenerateDiscovery_CreditsDetailReturnsError_LeavesKnownPeopleNull()
    {
        // Enrichment runs (user has a preferred person) but the detail endpoint returns 500.
        // A non-success detail response returns early, so KnownPeople stays unpopulated.
        var profile = NewProfile();
        profile.PeopleProfile["Christopher Nolan"] = 5;
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(2001, 8.5)]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/2001", HttpStatusCode.InternalServerError, "");

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        var rec = Assert.Single(recorded!, r => r.TmdbId == 2001);
        Assert.True(rec.KnownPeople is null or { Count: 0 });
    }

    [Fact]
    public async Task GenerateDiscovery_CreditsDetailHasNoCredits_LeavesKnownPeopleNull()
    {
        // Detail returns valid JSON with no "credits" object -> detail.Credits == null early return
        // -> KnownPeople stays unpopulated.
        var profile = NewProfile();
        profile.PeopleProfile["Christopher Nolan"] = 5;
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(2101, 8.5)]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/2101", HttpStatusCode.OK, """{ "id": 2101 }""");

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        var rec = Assert.Single(recorded!, r => r.TmdbId == 2101);
        Assert.True(rec.KnownPeople is null or { Count: 0 });
    }

    [Fact]
    public async Task GenerateDiscovery_CreditsDetailMalformedJson_LeavesKnownPeopleNullAndContinues()
    {
        // Detail returns HTTP 200 with invalid JSON -> JsonException inside the per-candidate enrichment task, which is caught.
        var profile = NewProfile();
        profile.PeopleProfile["Christopher Nolan"] = 5;
        _history.Setup(h => h.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, [Candidate(2201, 8.5)]);
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/2201", HttpStatusCode.OK, "{ broken json ]");

        List<DiscoveryRecommendation>? recorded = null;
        _feedbackStore
            .Setup(f => f.RecordGeneratedAsync(profile.UserId, profile.UserName, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, IReadOnlyList<DiscoveryRecommendation>, DateTime?, CancellationToken>((_, _, items, _, _) => recorded = items.ToList()).ReturnsAsync(true);

        await _sut.GenerateDiscoveryRecommendationsAsync(CancellationToken.None);

        Assert.NotNull(recorded);
        var rec = Assert.Single(recorded!, r => r.TmdbId == 2201);
        Assert.True(rec.KnownPeople is null or { Count: 0 });
    }

    [Fact]
    public async Task PersonalTitleRoute_ReplacesAVarietySlotAndRetainsOwnershipAndKeywordProvenance()
    {
        var profile = NewProfile();
        var latestWatch = DateTime.UtcNow.AddDays(-20);
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10 };
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 400, Played = true, Genres = ["Action"],
            Tags = ["pirate", "treasure", "friendship"], LastPlayedDate = latestWatch
        });
        // A different positive title corroborates the seed; its own document is excluded from seed scoring.
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 399, Played = true, Genres = ["Action"],
            Tags = ["pirate", "treasure", "friendship"], LastPlayedDate = latestWatch.AddDays(-31)
        });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        RegisterGenreMovieResults(28, []);
        RegisterMovieRoute("/api/v1/movie/400/recommendations?page=1", [Candidate(401, 8), Candidate(402, 8)]);
        _feedbackStore.Setup(store => store.GetDismissedItems(profile.UserId)).Returns(new HashSet<(int, string)> { (402, "movie") });
        _handler.RegisterResponse(HttpMethod.Get, "/api/v1/movie/401", HttpStatusCode.OK,
            """{"id":401,"keywords":[{"name":"pirate"},{"name":"treasure"},{"name":"friendship"}]}""");

        var beforeScoring = DateTime.UtcNow;
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var generated = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        var recommendation = Assert.Single(generated.Recommendations);
        Assert.Equal(401, recommendation.TmdbId);
        Assert.True(recommendation.ScoringFeatures!.IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        Assert.InRange(recommendation.ScoringFeatures.ContentFitSupport!.Value,
            Math.Pow(.5, (generated.GeneratedAt - latestWatch).TotalDays / EngineConstants.GenreDecayHalfLifeDays) - 1e-12,
            Math.Pow(.5, (beforeScoring - latestWatch).TotalDays / EngineConstants.GenreDecayHalfLifeDays) + 1e-12);
        Assert.Equal(1, recommendation.ScoringFeatures.ContentFitAffinity);
        Assert.True(recommendation.AvailabilityVerified);
        Assert.Single(_handler.Requests, request => request.Path.Contains("/400/recommendations", StringComparison.Ordinal));
        Assert.DoesNotContain(_handler.Requests, request => request.Path == "/api/v1/discover/movies/genre/28?page=2");
        Assert.DoesNotContain(_handler.Requests, request => request.Path == "/api/v1/movie/402");
        // One movie genre, one TV genre, and their two existing variety slots: no extra retrieval call.
        Assert.Equal(4, _handler.Requests.Count(request => request.Path.Contains("/discover/", StringComparison.Ordinal)
            || request.Path.Contains("/recommendations?", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DetailBudget_ReachesTheLowerPrescoredPersonalLaneAndKeepsRawSnapshotCoordinates()
    {
        var profile = NewProfile();
        var latestWatch = DateTime.UtcNow.AddDays(-20);
        profile.GenreDistribution = new Dictionary<string, int> { ["Action"] = 10 };
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 500, Played = true, Genres = ["Action"],
            Tags = ["pirate", "treasure", "friendship"], LastPlayedDate = latestWatch
        });
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 499, Played = true, Genres = ["Action"],
            Tags = ["pirate", "treasure", "friendship"], LastPlayedDate = latestWatch.AddDays(-31)
        });
        _history.Setup(history => history.GetAllUserWatchProfiles()).Returns(Profiles(profile));
        var personalDispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.ResponseOverride = async (request, token) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            if (path == "/api/v1/discover/movies/genre/28?page=1")
                return JsonResponse(BuildDiscoverJson([28], Enumerable.Range(600, 40).Select(id => Candidate(id, 9)).ToArray()));
            if (path == "/api/v1/movie/500/recommendations?page=1")
                return JsonResponse(BuildDiscoverJson([28], Candidate(501, 6)));
            if (path == "/api/v1/movie/501")
            {
                personalDispatched.TrySetResult();
                return JsonResponse("""{"id":501,"keywords":[{"name":"pirate"},{"name":"treasure"},{"name":"friendship"}]}""");
            }

            if (path.StartsWith("/api/v1/movie/6", StringComparison.Ordinal))
            {
                // Deterministic starvation test: broad details cannot finish before the personal lane starts.
                await personalDispatched.Task.WaitAsync(token);
                var id = int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture);
                return JsonResponse($$"""{"id":{{id}},"keywords":[]}""");
            }

            return JsonResponse("""{"results":[]}""");
        };

        var beforeScoring = DateTime.UtcNow;
        await _sut.GenerateDiscoveryRecommendationsAsync(TestContext.Current.CancellationToken);
        var result = Assert.Single(await _cache.LoadAsync(TestContext.Current.CancellationToken));
        var thematic = Assert.Single(result.Recommendations, recommendation => recommendation.TmdbId == 501);
        Assert.True(thematic.ScoringFeatures!.IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        Assert.InRange(thematic.ScoringFeatures.ContentFitSupport!.Value,
            Math.Pow(.5, (result.GeneratedAt - latestWatch).TotalDays / EngineConstants.GenreDecayHalfLifeDays) - 1e-12,
            Math.Pow(.5, (beforeScoring - latestWatch).TotalDays / EngineConstants.GenreDecayHalfLifeDays) + 1e-12);
        Assert.Equal(CandidateFeatures.FeatureCount, thematic.ScoringFeatures.ToVector().Length);
        Assert.Equal(1, thematic.ScoringFeatures.TagSimilarity);
        var detailCalls = _handler.Requests.Where(request => request.Path.StartsWith("/api/v1/movie/", StringComparison.Ordinal)
            && !request.Path.Contains("/recommendations", StringComparison.Ordinal)).ToList();
        Assert.Equal(20, detailCalls.Select(request => request.Path).Distinct().Count());
        Assert.Equal(40, detailCalls.Count);
        Assert.Contains(detailCalls.Take(3), request => request.Path == "/api/v1/movie/501");
    }

    [Fact]
    public void DetailAndPassBudgetsAllowSlowerApisWithoutIncreasingConcurrencyOrDetailCount()
    {
        static int Constant(string name) => (int)typeof(SeerrDiscoveryService)
            .GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        Assert.Equal(25_000, Constant("OptionalMetadataBudgetMs"));
        Assert.Equal(12_000, Constant("MetadataEnrichmentTimeoutMs"));
        Assert.Equal(12_000, Constant("CreditsEnrichmentTimeoutMs"));
        Assert.Equal(40_000, Constant("RequiredMetadataBudgetMs"));
        Assert.Equal(60, Constant("TitleWarmupBudgetSeconds"));
        Assert.Equal(20, Constant("CreditsEnrichmentBudget"));
        Assert.Equal(3, Constant("MetadataEnrichmentParallelism"));
    }

    // Helpers

    // Ownership passes directly to HttpClient; the service disposes each received response.
    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json) };

    private static Collection<UserWatchProfile> Profiles(params UserWatchProfile[] profiles)
    {
        var collection = new Collection<UserWatchProfile>();
        foreach (var p in profiles)
        {
            collection.Add(p);
        }

        return collection;
    }

    private static UserWatchProfile NewProfile()
    {
        return new UserWatchProfile
        {
            UserId = Guid.NewGuid(),
            UserName = "user-" + Guid.NewGuid().ToString("N")[..6],
            WatchedMovieCount = 5,
            GenreDistribution = new Dictionary<string, int> { ["Action"] = 10, ["Comedy"] = 5, ["Drama"] = 3 }
        };
    }

    private static string BuildDiscoverJson(IEnumerable<int> genreIds, params (int Id, double Vote)[] items)
    {
        var genres = string.Join(",", genreIds);
        var results = string.Join(",", items.Select(i =>
            $$"""
            { "id": {{i.Id}}, "title": "Title{{i.Id}}", "voteAverage": {{i.Vote.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "popularity": 50, "genreIds": [{{genres}}], "releaseDate": "2023-01-01" }
            """));
        return $$"""{ "results": [ {{results}} ] }""";
    }

    private static (int Id, double Vote) Candidate(int id, double vote) => (id, vote);

    private void RegisterGenreMovieResults(int movieGenreId, (int Id, double Vote)[] items)
    {
        // Movie discover route stamped with the Action genre so genre mapping behaves normally.
        RegisterMovieRoute($"/genre/{movieGenreId}?page=1", items);
    }

    // Movie discover route whose candidates carry the Action (28) genre id.
    private void RegisterMovieRoute(string suffix, (int Id, double Vote)[] items)
        => RegisterRoute(suffix, [28], items);

    // TV discover route whose candidates carry the TV Action & Adventure (10759) genre id.
    private void RegisterTvRoute(string suffix, (int Id, double Vote)[] items)
        => RegisterRoute(suffix, [10759], items);

    private void RegisterRoute(string suffix, int[] genreIds, (int Id, double Vote)[] items)
    {
        _handler.RegisterResponse(
            HttpMethod.Get, suffix, HttpStatusCode.OK, BuildDiscoverJson(genreIds, items));
    }
}
