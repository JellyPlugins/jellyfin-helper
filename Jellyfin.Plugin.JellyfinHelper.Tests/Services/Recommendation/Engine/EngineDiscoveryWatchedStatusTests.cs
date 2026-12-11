using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;
using CompletionEvidence = (System.DateTime CompletedAtUtc, System.Guid Epoch, long Sequence);

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>
///     Tests for the discovery "Requested + Watched" reconciliation RecommendationEngine runs at the top of TrainStrategy (via UpdateDiscoveryWatchedStatus).
/// </summary>
public sealed class EngineDiscoveryWatchedStatusTests
{
    private static readonly Guid CompletionSource = Guid.NewGuid();
    private static readonly IReadOnlyList<RecommendationResult> NoPreviousResults =
        new List<RecommendationResult>();

    [Fact]
    public void IncompleteWatchedReconciliationDefersFittingWithoutDiscardingItsFalseReceipt()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var movie = Guid.NewGuid();
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns([MakeRequestedNotWatched(user, 550, "movie")]);
        harness.FeedbackStore.Setup(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        WireLibraryItems(harness, [MakeMovieWithTmdb(movie, 550)]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = movie, ItemType = "Movie", Played = true, LastPlayedDate = DateTime.UtcNow.AddHours(-1), ConfirmedCompletedAtUtc = DateTime.UtcNow.AddHours(-2), CompletionEpoch = CompletionSource, CompletionSequence = 1 }]
        }]);
        Assert.False(engine.TrainStrategy([new RecommendationResult { UserId = user, Recommendations = [new RecommendedItem { ItemId = movie }] }], cancellationToken: TestContext.Current.CancellationToken));
        harness.LibraryManager.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Length == 1)), Times.Never);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Movie MakeMovieWithTmdb(Guid id, int tmdbId)
    {
        return new Movie
        {
            Id = id,
            Name = "Discovered Film",
            Path = $"/media/movies/{id:N}.mkv",
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        };
    }

    [Fact]
    public void WatchedReconciliationCannotSubmitThousandsOfUnrelatedLibraryWatchesOrTheOtherMediaType()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var movie = MakeMovieWithTmdb(Guid.NewGuid(), 550);
        var series = MakeSeriesWithTmdb(Guid.NewGuid(), 550);
        var unrelated = Enumerable.Range(10000, 4097).Select(id => MakeMovieWithTmdb(Guid.NewGuid(), id)).ToList();
        var items = unrelated.Cast<BaseItem>().Prepend(series).Prepend(movie).ToList();
        var profile = new UserWatchProfile
        {
            UserId = user,
            WatchedItems = new Collection<WatchedItemInfo>(items.Select(item => new WatchedItemInfo
            {
                ItemId = item.Id, ItemType = item is Series ? "Series" : "Movie", Played = true, LastPlayedDate = DateTime.UtcNow.AddHours(-1), ConfirmedCompletedAtUtc = DateTime.UtcNow.AddHours(-2), CompletionEpoch = CompletionSource, CompletionSequence = 1
            }).ToList())
        };
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns([MakeRequestedNotWatched(user, 550, "movie")]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        WireLibraryItems(harness, items);
        Assert.False(engine.TrainStrategy(NoPreviousResults, cancellationToken: TestContext.Current.CancellationToken));
        var expected = (550, "movie");
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user,
            It.Is<IReadOnlyDictionary<(int TmdbId, string MediaType), CompletionEvidence>>(keys => keys.Count == 1 && keys.ContainsKey(expected)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithheldTrainingFeedbackDoesNotPreventWatchedRecoveryAndUnrelatedMissingReceiptsStillDeferFitting(bool otherReceiptMissing)
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var movie = Guid.NewGuid();
        var ready = false;
        var feedback = MakeRequestedNotWatched(user, 550, "movie");
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns(() =>
            ready && !otherReceiptMissing ? [feedback] : throw new IOException("confirmed receipt not durable"));
        harness.FeedbackStore.Setup(store => store.LoadForUser(user)).Returns(feedback);
        harness.FeedbackStore.Setup(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()))
            .Callback(() => ready = true).ReturnsAsync(true);
        WireLibraryItems(harness, [MakeMovieWithTmdb(movie, 550)]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = movie, ItemType = "Movie", Played = true, LastPlayedDate = DateTime.UtcNow.AddHours(-1), ConfirmedCompletedAtUtc = DateTime.UtcNow.AddHours(-2), CompletionEpoch = CompletionSource, CompletionSequence = 1 }]
        }]);
        Assert.False(engine.TrainStrategy(NoPreviousResults, cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(ready);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()), Times.Once);
        harness.FeedbackStore.Verify(store => store.LoadAll(), Times.Exactly(2));
        harness.PluginLog.Verify(log => log.LogInfo(It.IsAny<string>(), It.Is<string>(message => message.Contains("Training deferred")), It.IsAny<Microsoft.Extensions.Logging.ILogger>()), otherReceiptMissing ? Times.Once() : Times.Never());
    }

    private static Series MakeSeriesWithTmdb(Guid id, int tmdbId)
    {
        return new Series
        {
            Id = id,
            Name = "Discovered Show",
            Path = $"/media/series/{id:N}",
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        };
    }

    private static void WireLibraryItems(EngineTestFactory.EngineHarness harness, List<BaseItem> movieAndSeriesItems)
    {
        // UpdateDiscoveryWatchedStatus queries movies+series together (IncludeItemTypes length 2).
        harness.LibraryManager
            .Setup(lm => lm.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 2
                && Array.IndexOf(q.IncludeItemTypes, BaseItemKind.Movie) >= 0
                && Array.IndexOf(q.IncludeItemTypes, BaseItemKind.Series) >= 0)))
            .Returns(movieAndSeriesItems);
    }

    private static DiscoveryFeedbackResult MakeRequestedNotWatched(Guid userId, int tmdbId, string mediaType)
    {
        return new DiscoveryFeedbackResult
        {
            UserId = userId,
            Entries = new List<DiscoveryFeedbackEntry>
            {
                new()
                {
                    TmdbId = tmdbId,
                    MediaType = mediaType,
                    RequestedAtUtc = DateTime.UtcNow.AddDays(-5),
                    RequestCompletionBaseline = (CompletionSource, 0L),
                    WasWatched = false
                }
            }
        };
    }

    [Fact]
    public void TrainStrategy_RequestedDiscoveryItemNowWatched_MarksWatchedWithTmdbAndMediaType()
    {
        // A discovery item the user requested is now in the library and has been watched: the
        // store must be told to upgrade it, keyed by the resolved (TmdbId, 'movie') composite.
        var harness = EngineTestFactory.Create();
        var userId = Guid.NewGuid();
        const int tmdbId = 550;
        var itemId = Guid.NewGuid();

        harness.FeedbackStore.Setup(f => f.LoadAll())
            .Returns(new List<DiscoveryFeedbackResult> { MakeRequestedNotWatched(userId, tmdbId, "movie") });

        WireLibraryItems(harness, [MakeMovieWithTmdb(itemId, tmdbId)]);

        var profile = new UserWatchProfile
        {
            UserId = userId,
            UserName = "requester",
            WatchedItems = new Collection<WatchedItemInfo>
            {
                new() { ItemId = itemId, Name = "Discovered Film", ItemType = "Movie", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow.AddHours(-1), ConfirmedCompletedAtUtc = DateTime.UtcNow.AddHours(-2), CompletionEpoch = CompletionSource, CompletionSequence = 1 }
            }
        };
        harness.WatchHistory.Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new Collection<UserWatchProfile> { profile });

        harness.Engine.TrainStrategy(NoPreviousResults, incremental: false, CancellationToken.None);

        var expected = (tmdbId, "movie");
        harness.FeedbackStore.Verify(
            f => f.MarkWatchedAsync(
                userId,
                It.Is<IReadOnlyDictionary<(int TmdbId, string MediaType), CompletionEvidence>>(s => HasCompletionAt(s, expected, profile.WatchedItems[0].ConfirmedCompletedAtUtc)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void TrainStrategy_FavoriteSeriesWithoutPlayedEpisodes_IsNotMarkedWatched()
    {
        // Explicit interest is not proof of consumption; requested-and-watched needs played media.
        var harness = EngineTestFactory.Create();
        var userId = Guid.NewGuid();
        const int seriesTmdbId = 1399;
        var seriesId = Guid.NewGuid();

        harness.FeedbackStore.Setup(f => f.LoadAll())
            .Returns(new List<DiscoveryFeedbackResult> { MakeRequestedNotWatched(userId, seriesTmdbId, "tv") });

        WireLibraryItems(harness, [MakeSeriesWithTmdb(seriesId, seriesTmdbId)]);

        var profile = new UserWatchProfile
        {
            UserId = userId,
            UserName = "series-fan",
            FavoriteSeriesIds = { seriesId }
        };
        harness.WatchHistory.Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new Collection<UserWatchProfile> { profile });

        harness.Engine.TrainStrategy(NoPreviousResults, incremental: false, CancellationToken.None);

        harness.FeedbackStore.Verify(
            store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrainStrategy_PartialOrFavoriteMovieDoesNotBecomeWatched(bool favorite)
    {
        var harness = EngineTestFactory.Create();
        var user = Guid.NewGuid();
        var movie = Guid.NewGuid();
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns([MakeRequestedNotWatched(user, 550, "movie")]);
        WireLibraryItems(harness, [MakeMovieWithTmdb(movie, 550)]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = movie, IsFavorite = favorite, Played = false, PlayCount = favorite ? 0 : 1, PlaybackPositionTicks = favorite ? 0 : 10 }] }]);

        harness.Engine.TrainStrategy(NoPreviousResults, incremental: false, CancellationToken.None);

        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void RejectedMembershipIsRetriedBeforeCompletionCanCertifyAndSkipTheRequest()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var movie = Guid.NewGuid();
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns([MakeRequestedNotWatched(user, 550, "movie")]);
        WireLibraryItems(harness, [MakeMovieWithTmdb(movie, 550)]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user,
            WatchedItems = [new WatchedItemInfo { ItemId = movie, Played = true, ConfirmedCompletedAtUtc = DateTime.UtcNow.AddHours(-2), CompletionEpoch = CompletionSource, CompletionSequence = 1 }] }]);
        harness.FeedbackStore.SetupSequence(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false).ReturnsAsync(true);
        engine.TrainStrategy(NoPreviousResults, cancellationToken: TestContext.Current.CancellationToken);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()), Times.Never);
        engine.TrainStrategy(NoPreviousResults, cancellationToken: TestContext.Current.CancellationToken);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void TrainStrategy_PlayedEpisodeMarksItsRequestedSeriesAsConsumed()
    {
        var harness = EngineTestFactory.Create();
        var user = Guid.NewGuid();
        var series = Guid.NewGuid();
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns([MakeRequestedNotWatched(user, 1399, "tv")]);
        WireLibraryItems(harness, [MakeSeriesWithTmdb(series, 1399)]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), SeriesId = series, ItemType = "Episode", Played = true, LastPlayedDate = DateTime.UtcNow.AddHours(-1), ConfirmedCompletedAtUtc = DateTime.UtcNow.AddHours(-2), CompletionEpoch = CompletionSource, CompletionSequence = 1 }] }]);

        harness.Engine.TrainStrategy(NoPreviousResults, incremental: false, CancellationToken.None);

        var expected = (1399, "tv");
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.Is<IReadOnlyDictionary<(int TmdbId, string MediaType), CompletionEvidence>>(keys => keys.ContainsKey(expected)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void UndatedPlayedMembershipRemainsExclusionOnlyWithoutCertifiedChronology()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var movie = Guid.NewGuid();
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns([MakeRequestedNotWatched(user, 550, "movie")]);
        WireLibraryItems(harness, [MakeMovieWithTmdb(movie, 550)]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = movie, ItemType = "Movie", Played = true }]
        }]);
        engine.TrainStrategy(NoPreviousResults, cancellationToken: TestContext.Current.CancellationToken);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.Is<IReadOnlySet<(int, string)>>(keys => keys.Contains(new ValueTuple<int, string>(550, "movie"))), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldCompletedTitleWithNewPartialReplayCannotCertifyPostRequestCompletion(bool oldCompletionKnown)
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-completion-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory.IWatchHistoryService>();
            source.Setup(history => history.CaptureCompletionBaseline(It.IsAny<Guid>())).Returns((CompletionSource, 1L));
            using var store = new DiscoveryFeedbackStore(Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>(), Mock.Of<Microsoft.Extensions.Logging.ILogger<DiscoveryFeedbackStore>>(), directory) { CompletionHistory = source.Object };
            var harness = EngineTestFactory.Create();
            using var engine = harness.Engine;
            var user = Guid.NewGuid();
            var movie = Guid.NewGuid();
            var completedAt = DateTime.UtcNow.AddDays(-3);
            store.RecordRequested(user, new DiscoveryRecommendation { TmdbId = 550, MediaType = "movie", PredictionOrigin = Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.PredictionOrigin.SeerrPersonal,
                ScoringFeatures = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.CandidateFeatures { GenreSimilarity = .7, IsExternalCandidate = true } }, DateTime.UtcNow.AddDays(-2));
            var request = Assert.Single(store.LoadForUser(user)!.Entries).RequestedAtUtc;
            var row = new WatchedItemInfo { ItemId = movie, ItemType = "Movie", Played = true, PlayCount = 2,
                LastPlayedDate = DateTime.UtcNow, PlaybackPositionTicks = 10, RuntimeTicks = 100,
                ConfirmedCompletedAtUtc = completedAt, CompletionEpoch = oldCompletionKnown ? CompletionSource : null,
                CompletionSequence = oldCompletionKnown ? 1L : null };
            harness.FeedbackStore.Setup(feedback => feedback.LoadAll()).Returns(() => store.LoadAll());
            harness.FeedbackStore.Setup(feedback => feedback.MarkWatchedAsync(user, It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, IReadOnlySet<(int, string)> keys, CancellationToken token) => store.MarkWatchedAsync(id, keys, token));
            harness.FeedbackStore.Setup(feedback => feedback.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, IReadOnlyDictionary<(int, string), CompletionEvidence> keys, CancellationToken token) => store.MarkWatchedAsync(id, keys, token));
            WireLibraryItems(harness, [MakeMovieWithTmdb(movie, 550)]);
            harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user, WatchedItems = [row] }]);
            engine.TrainStrategy(NoPreviousResults, cancellationToken: TestContext.Current.CancellationToken);
            var saved = Assert.Single(store.LoadForUser(user)!.Entries);
            Assert.True(saved.WasWatched);
            Assert.Equal(request, saved.RequestedAtUtc);
            Assert.True(row.LastPlayedDate >= request);
            Assert.Null(saved.ConfirmedPlaybackAtUtc);
            Assert.Equal(oldCompletionKnown ? completedAt : (DateTime?)null, saved.ObservedCompletionAtUtc);
            Assert.Equal(oldCompletionKnown ? CompletionSource : (Guid?)null, saved.ObservedCompletionEpoch);
            Assert.Equal(oldCompletionKnown ? 1L : (long?)null, saved.ObservedCompletionSequence);
            Assert.False(saved.HasCertifiedPostRequestPlayback);
            Assert.Contains((550, "movie"), store.GetRequestedItems(user));
            var example = Assert.Single(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training.DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples(store.LoadAll(), new Dictionary<Guid, UserWatchProfile>(), null, null, TestContext.Current.CancellationToken).Examples);
            Assert.Equal(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.EngineConstants.DiscoveryRequestedLabel, example.Label);
            Assert.Equal(request, example.GeneratedAtUtc);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SeriesReconciliationKeepsLatestConfirmedPlayedDateAndIgnoresNewerPartialEpisode()
    {
        var harness = EngineTestFactory.Create();
        using var engine = harness.Engine;
        var user = Guid.NewGuid();
        var series = Guid.NewGuid();
        var played = DateTime.UtcNow.AddDays(-10);
        harness.FeedbackStore.Setup(store => store.LoadAll()).Returns([MakeRequestedNotWatched(user, 1399, "tv")]);
        WireLibraryItems(harness, [MakeSeriesWithTmdb(series, 1399)]);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile
        {
            UserId = user, WatchedItems = [
                new WatchedItemInfo { ItemId = Guid.NewGuid(), SeriesId = series, ItemType = "Episode", Played = true, LastPlayedDate = played.AddDays(-1), ConfirmedCompletedAtUtc = played.AddDays(-1), CompletionEpoch = CompletionSource, CompletionSequence = 1 },
                new WatchedItemInfo { ItemId = Guid.NewGuid(), SeriesId = series, ItemType = "Episode", Played = true, LastPlayedDate = played, ConfirmedCompletedAtUtc = played, CompletionEpoch = CompletionSource, CompletionSequence = 2 },
                new WatchedItemInfo { ItemId = Guid.NewGuid(), SeriesId = series, ItemType = "Episode", Played = false, PlaybackPositionTicks = 10, LastPlayedDate = DateTime.UtcNow.AddHours(-1) }
            ]
        }]);
        engine.TrainStrategy(NoPreviousResults, cancellationToken: TestContext.Current.CancellationToken);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(user, It.Is<IReadOnlyDictionary<(int, string), CompletionEvidence>>(keys => keys.Count == 1 && HasCompletionAt(keys, new ValueTuple<int, string>(1399, "tv"), played)), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static bool HasCompletionAt(IReadOnlyDictionary<(int, string), CompletionEvidence> keys, (int, string) key, DateTime? completedAt)
        => keys.TryGetValue(key, out var completion) && completion.CompletedAtUtc == completedAt;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SeriesReconciliationUsesEligibleRequestProofBeforeComparingSequences(bool reverse, bool delayedOriginal)
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-completion-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory.IWatchHistoryService>();
            source.Setup(history => history.CaptureCompletionBaseline(It.IsAny<Guid>())).Returns((CompletionSource, 0L));
            source.Setup(history => history.GetCompletionSourceEpoch()).Returns(CompletionSource);
            using var store = new DiscoveryFeedbackStore(Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService>(), Mock.Of<Microsoft.Extensions.Logging.ILogger<DiscoveryFeedbackStore>>(), directory) { CompletionHistory = source.Object };
            var harness = EngineTestFactory.Create();
            using var engine = harness.Engine;
            var user = Guid.NewGuid();
            var series = Guid.NewGuid();
            var oldEpoch = Guid.NewGuid();
            var requestAt = DateTime.UtcNow.AddDays(-2);
            store.RecordRequested(user, new DiscoveryRecommendation { TmdbId = 1399, MediaType = "tv",
                PredictionOrigin = Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.PredictionOrigin.SeerrPersonal,
                ScoringFeatures = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.CandidateFeatures { GenreSimilarity = .7, IsExternalCandidate = true } }, requestAt);
            var completedAt = DateTime.UtcNow;
            Assert.True(completedAt > Assert.Single(store.LoadForUser(user)!.Entries).RequestedAtUtc);
            var rows = new[]
            {
                new WatchedItemInfo { ItemId = Guid.NewGuid(), SeriesId = series, ItemType = "Episode", Played = true, ConfirmedCompletedAtUtc = requestAt.AddDays(-1), CompletionEpoch = delayedOriginal ? CompletionSource : oldEpoch, CompletionSequence = delayedOriginal ? 2 : 500 },
                new WatchedItemInfo { ItemId = Guid.NewGuid(), SeriesId = series, ItemType = "Episode", Played = true, ConfirmedCompletedAtUtc = completedAt, CompletionEpoch = CompletionSource, CompletionSequence = 1 }
            };
            harness.FeedbackStore.Setup(feedback => feedback.LoadAll()).Returns(() => store.LoadAll());
            harness.FeedbackStore.Setup(feedback => feedback.MarkWatchedAsync(user, It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, IReadOnlySet<(int, string)> keys, CancellationToken token) => store.MarkWatchedAsync(id, keys, token));
            harness.FeedbackStore.Setup(feedback => feedback.MarkWatchedAsync(user, It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, IReadOnlyDictionary<(int, string), CompletionEvidence> keys, CancellationToken token) => store.MarkWatchedAsync(id, keys, token));
            WireLibraryItems(harness, [MakeSeriesWithTmdb(series, 1399)]);
            harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([new UserWatchProfile { UserId = user,
                WatchedItems = new Collection<WatchedItemInfo>((reverse ? rows.Reverse() : rows).Select(row => row.CopyPlaybackHistory()).ToList()) }]);
            engine.TrainStrategy(NoPreviousResults, cancellationToken: TestContext.Current.CancellationToken);
            var saved = Assert.Single(store.LoadForUser(user)!.Entries);
            Assert.True(saved.HasCertifiedPostRequestPlayback);
            Assert.Equal(completedAt, saved.ConfirmedPlaybackAtUtc);
            Assert.Equal(CompletionSource, saved.CompletionEpoch);
            Assert.Equal(1, saved.CompletionSequence);
            var example = Assert.Single(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training.DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples(store.LoadAll(), new Dictionary<Guid, UserWatchProfile>(), null, null, TestContext.Current.CancellationToken).Examples);
            Assert.Equal(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.EngineConstants.DiscoveryRequestedAndWatchedLabel, example.Label);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TrainStrategy_NoLibraryTmdbIds_SkipsWithoutMarkingWatched()
    {
        // When no library item carries a parseable Tmdb id the TMDb map is empty and the pass must
        // return early WITHOUT marking anything - there is no way to cross-reference a watch.
        var harness = EngineTestFactory.Create();
        var userId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        harness.FeedbackStore.Setup(f => f.LoadAll())
            .Returns(new List<DiscoveryFeedbackResult> { MakeRequestedNotWatched(userId, 42, "movie") });

        // A library movie WITHOUT any provider id - tmdbIdByItemId stays empty.
        var untaggedMovie = new Movie { Id = itemId, Name = "Untagged", Path = "/media/movies/x.mkv" };
        WireLibraryItems(harness, [untaggedMovie]);

        var profile = new UserWatchProfile
        {
            UserId = userId,
            UserName = "requester",
            WatchedItems = new Collection<WatchedItemInfo>
            {
                new() { ItemId = itemId, Name = "Untagged", ItemType = "Movie", Played = true, PlayCount = 1 }
            }
        };
        harness.WatchHistory.Setup(w => w.GetAllUserWatchProfiles())
            .Returns(new Collection<UserWatchProfile> { profile });

        harness.Engine.TrainStrategy(NoPreviousResults, incremental: false, CancellationToken.None);

        harness.FeedbackStore.Verify(
            f => f.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyDictionary<(int, string), CompletionEvidence>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.FeedbackStore.Verify(store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void TrainStrategy_FeedbackStoreThrows_IsSwallowedAsNonCritical()
    {
        // The discovery reconciliation is best-effort: a feedback-store failure must be caught and logged at debug level, never propagated.
        var harness = EngineTestFactory.Create();
        harness.FeedbackStore.Setup(f => f.LoadAll())
            .Throws(new InvalidOperationException("simulated feedback store failure"));

        var trained = harness.Engine.TrainStrategy(NoPreviousResults, incremental: false, CancellationToken.None);

        Assert.False(trained);
        harness.PluginLog.Verify(
            p => p.LogDebug(
                It.IsAny<string>(),
                It.Is<string>(msg => msg.Contains("non-critical")),
                It.IsAny<Microsoft.Extensions.Logging.ILogger>()),
            Times.AtLeastOnce);
    }
}
