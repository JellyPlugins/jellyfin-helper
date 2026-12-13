using System.Collections.ObjectModel;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine.Training;

/// <summary>
///     Tests for the Phase-2 organic-watch path of BuildExamples. Organic examples are items the user found and watched on their own (never recommended), which supply positive signal the recommendation-feedback path misses.
/// </summary>
public sealed class TrainingDataBuilderOrganicTests
{
    private static readonly DateTime Anchor = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public void UndatedOpinionCaptureAdmissionUsesTheSuppliedBuildClock(int acquisitionDays, bool expected)
    {
        var item = Guid.NewGuid();
        var profile = new UserWatchProfile
        {
            UserId = Guid.NewGuid(), WatchedItems = [new WatchedItemInfo
            {
                ItemId = item, ItemType = "Movie", IsFavorite = true,
                ScoringMetadata = new() { SourceItemId = item, AcquiredAtUtc = Anchor.AddDays(acquisitionDays), CommunityRating = 8, Year = 2010 }
            }]
        };
        var example = Assert.Single(TrainingDataBuilder.BuildExamples([], [profile], Anchor, TestContext.Current.CancellationToken).Examples);
        Assert.Equal(expected, example.Features.HasRatingMetadata);
        Assert.Equal(expected ? Anchor.AddDays(acquisitionDays) : null, example.FeatureEvidenceAtUtc);
        Assert.Equal(DateTime.UnixEpoch, example.GeneratedAtUtc);
        Assert.Equal(Anchor.AddDays(acquisitionDays), Assert.Single(profile.WatchedItems).ScoringMetadata!.AcquiredAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanonicalCollectionTrainingExcludesTargetAliasesAndCountsSiblingCopiesOnce(bool targetAlias)
    {
        var user = Guid.NewGuid();
        var first = Guid.NewGuid();
        var duplicate = Guid.NewGuid();
        var sibling = Guid.NewGuid();
        var target = Guid.NewGuid();
        var box = Guid.NewGuid();
        var profile = new UserWatchProfile
        {
            UserId = user,
            WatchedItems =
            [
                new() { ItemId = first, ItemType = "Movie", TmdbId = 701, Played = true, LastPlayedDate = Anchor.AddDays(-3), Genres = ["Action"] },
                new() { ItemId = duplicate, ItemType = "Movie", TmdbId = 701, Played = true, LastPlayedDate = Anchor.AddDays(-2), Genres = ["Action"] },
                new() { ItemId = target, ItemType = "Movie", TmdbId = targetAlias ? 701 : 703, Played = true, LastPlayedDate = Anchor, Genres = ["Action"] }
            ]
        };
        if (targetAlias) profile.WatchedItems.Add(new() { ItemId = sibling, ItemType = "Movie", TmdbId = 702, Played = true, LastPlayedDate = Anchor.AddDays(-1), Genres = ["Action"] });
        var ids = profile.WatchedItems.Select(row => row.ItemId).ToArray();
        var metadata = new LibraryItemMetadata(
            ids.ToDictionary(id => id, _ => (IReadOnlyList<string>)[]),
            ids.ToDictionary(id => id, _ => (IReadOnlyList<string>)[]),
            ids.ToDictionary(id => id, _ => (IReadOnlyList<Guid>)[box]),
            profile.WatchedItems.ToDictionary(row => row.ItemId, row => row.TmdbId));
        var examples = TrainingDataBuilder.BuildExamples([], [profile], null, null, null, (metadata, null), TestContext.Current.CancellationToken).Examples;
        var example = Assert.Single(examples, row => row.ObservationId == TrainingExample.CreateTitleObservationId(user, target, targetAlias ? 701 : 703, false) && row.GeneratedAtUtc == Anchor);
        Assert.Equal(.3, example.Features.CollectionProgressionBoost, 12);
        Assert.Equal(41, example.Features.ToVector().Length);
        Assert.Equal(Anchor, profile.WatchedItems.Single(row => row.ItemId == target).LastPlayedDate);
    }

    [Theory]
    [InlineData(-1, true, true)]
    [InlineData(0, true, true)]
    [InlineData(1, false, true)]
    [InlineData(-1, true, false)]
    public void OrganicMovieMetadataMustHaveExistedAtThePredictionTime(int acquiredDays, bool available, bool historicalKeywordsAvailable)
    {
        var user = Guid.NewGuid();
        var prior = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-5), Genres = ["Adventure"], Tags = ["pirate", "friendship"],
            TitleMetadata = new TitleMetadataSnapshot { Keywords = ["pirate", "friendship"], FetchedAtUtc = Anchor.AddDays(historicalKeywordsAvailable ? -6 : 1) }
        };
        var target = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = Anchor, Genres = ["Adventure"],
            TitleMetadata = new TitleMetadataSnapshot { Keywords = ["pirate", "friendship"], FetchedAtUtc = Anchor.AddDays(acquiredDays) }
        };
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [prior, target] };
        var examples = TrainingDataBuilder.BuildExamples([], [profile], TestContext.Current.CancellationToken).Examples;
        var id = TrainingExample.CreateTitleObservationId(user, target.ItemId, 0, false);
        var example = Assert.Single(examples, row => row.ObservationId == id);
        if (available && historicalKeywordsAvailable) Assert.Equal(Math.Pow(.5, 5.0 / EngineConstants.GenreDecayHalfLifeDays), example.Features.ContentFitSupport!.Value, 12);
        else Assert.Null(example.Features.ContentFitSupport);
        Assert.Equal(available && historicalKeywordsAvailable, example.Features.ContentTasteKey.HasValue);
        Assert.Equal(Anchor, example.GeneratedAtUtc);
        Assert.Equal(41, example.Features.ToVector().Length);
        Assert.Equal(Anchor.AddDays(acquiredDays), target.TitleMetadata.FetchedAtUtc);
        Assert.Equal(Anchor.AddDays(historicalKeywordsAvailable ? -6 : 1), prior.TitleMetadata.FetchedAtUtc);
    }

    [Fact]
    public void BuildExamples_OrganicUserWithoutPriorResults_EmitsOrganicExample()
    {
        // User B has organic watches but no prior RecommendationResult, so the per-user recommended-set lookup misses and falls back to empty - letting B's watched item through as an organic discovery.
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = userA,
                UserName = "A",
                WatchedItems =
                {
                    new WatchedItemInfo { ItemId = itemA, ItemType = "Movie", Played = true, LastPlayedDate = Anchor }
                }
            },
            new()
            {
                UserId = userB,
                UserName = "B",
                WatchedItems =
                {
                    new WatchedItemInfo { ItemId = itemB, ItemType = "Movie", Played = true, Genres = ["Drama"], LastPlayedDate = Anchor }
                }
            }
        };

        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = userA,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem { ItemId = itemA, ItemType = "Movie", Genres = ["Action"] }
                }
            }
        };

        var (examples, organicCount, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);

        Assert.True(organicCount > 0);
        Assert.Contains(examples, e => Math.Abs(e.SampleWeight - 0.7) < 1e-9);
    }

    [Fact]
    public void BuildExamples_OrganicSeriesEpisodes_EmitOneAggregatedExample()
    {
        // Several organically watched episodes of a never-recommended series must collapse into a single aggregated example (not one per episode), so OrganicCount is 1 and exactly one organic example (weight 0.7) is emitted for the series.
        var user = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        WatchedItemInfo Episode()
            => new()
            {
                ItemId = Guid.NewGuid(),
                SeriesId = seriesId,
                ItemType = "Episode",
                Played = true,
                Genres = ["Drama"],
                RuntimeTicks = 1000,
                PlaybackPositionTicks = 1000,
                LastPlayedDate = Anchor
            };

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                WatchedItems = { Episode(), Episode(), Episode() }
            }
        };

        var (examples, organicCount, _, _) =
            TrainingDataBuilder.BuildExamples([], profiles, CancellationToken.None);

        Assert.Equal(1, organicCount);
        var example = Assert.Single(examples);
        Assert.Equal(0.7, example.SampleWeight, 9);
    }

    [Theory]
    [InlineData(-2, true, true)]
    [InlineData(1, true, false)]
    [InlineData(-2, false, false)]
    public void BuildExamples_OrganicStandaloneMovie_ComputesStudioTagAndBoxSetFeatures(int tagCaptureDays, bool ownCapture, bool expectedTagMatch)
    {
        // Shared title facts may cross users, but historical tag preferences require the owner's dated capture.
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var boxSet = Guid.NewGuid();
        var earlierItem = Guid.NewGuid();

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = userA,
                UserName = "A",
                WatchedItems =
                {
                    // A watched exactly the item A was recommended, so A contributes no organic
                    // example - keeping the only weight-0.7 movie example the one built for B.
                    new WatchedItemInfo { ItemId = movieId, ItemType = "Movie", Played = true, LastPlayedDate = Anchor }
                }
            },
            new()
            {
                UserId = userB,
                UserName = "B",
                WatchedItems =
                {
                    new WatchedItemInfo
                    {
                        ItemId = movieId,
                        ItemType = "Movie",
                        Played = true,
                        Genres = ["Action"],
                        Tags = ["heist"],
                        OwnTags = ["heist"],
                        LastPlayedDate = Anchor
                    },
                    // A standalone Series row (no SeriesId, no episode rows) exercises the
                    // standalone-series aggregation-marking branch.
                    new WatchedItemInfo
                    {
                        ItemId = seriesId,
                        ItemType = "Series",
                        Played = true,
                        Genres = ["Drama"],
                        LastPlayedDate = Anchor
                    }
                }
            }
        };

        profiles[1].WatchedItems.Add(new WatchedItemInfo { ItemId = earlierItem, ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-1), Genres = ["Action"] });
        var metadata = new LibraryItemMetadata(
            new Dictionary<Guid, IReadOnlyList<string>> { [earlierItem] = ["Lionsgate"] },
            new Dictionary<Guid, IReadOnlyList<string>> { [earlierItem] = ["heist"] },
            new Dictionary<Guid, IReadOnlyList<Guid>> { [earlierItem] = [boxSet] })
        {
            ProducerMetadata = new Dictionary<Guid, TitleMetadataSnapshot?> { [earlierItem] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Lionsgate", fetchedAt: Anchor.AddDays(-2)) }
        };

        // movieId is recommended to A (populating the cross-user studio/tag/boxset lookups) but
        // never to B, so it stays an organic discovery for B.
        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = userA,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem
                    {
                        ItemId = movieId,
                        ItemType = "Movie",
                        Studios = ["Lionsgate"],
                        TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Lionsgate", fetchedAt: Anchor.AddDays(-2)),
                        Tags = ["heist"],
                        BoxSetIds = [boxSet],
                        Genres = ["Action"]
                    }
                }
            }
        };
        results.Add(new RecommendationResult
        {
            UserId = ownCapture ? userB : userA,
            GeneratedAt = Anchor.AddDays(tagCaptureDays),
            Recommendations = [new RecommendedItem { ItemId = earlierItem, ItemType = "Movie", Tags = ["heist"], Genres = ["Action"] }]
        });
        var probe = Guid.NewGuid();
        results.Add(new RecommendationResult
        {
            UserId = userB,
            GeneratedAt = Anchor,
            Recommendations = [new RecommendedItem { ItemId = probe, ItemType = "Movie", Tags = ["heist"], Genres = ["Action"] }]
        });

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, null, null, null, (metadata, null), CancellationToken.None);

        // The organic movie example for B (weight 0.7, not a series).
        var movieExample = Assert.Single(examples, e => e.ObservationId == TrainingExample.CreateObservationId(userB, "library:" + movieId.ToString("N")));
        Assert.Equal(0.7, movieExample.SampleWeight);
        Assert.True(movieExample.Features.StudioMatch);
        // A watch date cannot certify the organic candidate's current native tags.
        Assert.Equal(0, movieExample.Features.TagSimilarity);
        var recordedProbe = Assert.Single(examples, row => row.UserId == userB && row.ObservationId == TrainingExample.CreateLibraryObservationId(userB, probe));
        if (expectedTagMatch) Assert.True(recordedProbe.Features.TagSimilarity > 0.0);
        else Assert.Equal(0, recordedProbe.Features.TagSimilarity);
        Assert.True(movieExample.Features.CollectionProgressionBoost > 0.0);
        Assert.Equal("heist", Assert.Single(metadata.Tags[earlierItem]));
        Assert.Equal(Anchor.AddDays(tagCaptureDays), results[^2].GeneratedAt);
    }

    [Fact]
    public void BuildExamples_OrganicFavoriteIsObservedButUnfinishedPlaybackIsNot()
    {
        // A favorite is explicit interest; unfinished playback alone does not prove rejection.
        var user = Guid.NewGuid();
        var favoriteId = Guid.NewGuid();
        var abandonedId = Guid.NewGuid();

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                WatchedItems =
                {
                    new WatchedItemInfo
                    {
                        ItemId = favoriteId,
                        ItemType = "Movie",
                        Played = false,
                        IsFavorite = true,
                        PlaybackPositionTicks = 0,
                        Genres = ["Drama"],
                        LastPlayedDate = Anchor
                    },
                    new WatchedItemInfo
                    {
                        ItemId = abandonedId,
                        ItemType = "Movie",
                        Played = false,
                        IsFavorite = false,
                        RuntimeTicks = 1000,
                        PlaybackPositionTicks = 100, // 10% - below AbandonedCompletionThreshold
                        Genres = ["Action"],
                        LastPlayedDate = Anchor
                    }
                }
            }
        };

        var (examples, _, _, _) =
            TrainingDataBuilder.BuildExamples([], profiles, CancellationToken.None);

        Assert.Equal(2, examples.Count);
        var favorite = Assert.Single(examples, e => e.ObservationId == TrainingExample.CreateObservationId(user, "library:" + favoriteId.ToString("N")));
        Assert.True(favorite.IsObserved);
        Assert.Equal(0.65, favorite.Label, 9);
        var unfinished = Assert.Single(examples, e => e.ObservationId == TrainingExample.CreateObservationId(user, "library:" + abandonedId.ToString("N")));
        Assert.False(unfinished.IsObserved);
        Assert.Equal([favorite], TrainingMath.FilterEffectiveExamples(examples, Anchor, 0.01));
    }
}
