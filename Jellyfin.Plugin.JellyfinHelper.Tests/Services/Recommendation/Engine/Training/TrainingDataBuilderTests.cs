using System.Collections.ObjectModel;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine.Training;

/// <summary>
///     Tests for deterministic observed examples and qualified comparisons; other users' recommendations are not rejection evidence.
/// </summary>
public sealed class TrainingDataBuilderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndatedRecommendedOpinionCannotBorrowTheRecommendationClock(bool rated)
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var prediction = DateTime.UtcNow.AddDays(-1);
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo
        {
            ItemId = item, ItemType = "Movie", IsFavorite = !rated, UserRating = rated ? 9 : null
        }] };
        var result = new RecommendationResult { UserId = user, GeneratedAt = prediction,
            Recommendations = { new RecommendedItem { ItemId = item, ItemType = "Movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .7 } } } };
        var example = Assert.Single(TrainingDataBuilder.BuildExamples([result], new Collection<UserWatchProfile> { profile }, TestContext.Current.CancellationToken).Examples);
        Assert.True(example.IsObserved);
        Assert.Equal(prediction, example.GeneratedAtUtc);
        Assert.Null(example.OutcomeAtUtc);
        Assert.True(example.HasUnknownOutcomeAge);
        Assert.InRange(example.ComputeEffectiveWeight(), .25, .5);
        Assert.Null(example.Choice);
        Assert.Null(example.FittingOpportunity);
        Assert.False(example.HasRecommendationUtilityProof);
        Assert.Equal(prediction, example.PredictionAtUtc);
        Assert.Equal(PredictionOrigin.Library, example.PredictionOrigin);
        Assert.Equal(prediction, result.GeneratedAt);
        Assert.Equal(.7, result.Recommendations[0].ScoringFeatures!.GenreSimilarity);
    }

    [Fact]
    public void BuildExamples_ObservedSignalsAreDeterministicWithoutFabricatedCrossUserNegatives()
    {
        // Each user watched their own title. The other's unrelated title remains unknown.
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();
        var generatedAt = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        (Collection<UserWatchProfile> Profiles, List<RecommendationResult> Results) BuildInput()
        {
            var profiles = new Collection<UserWatchProfile>
            {
                new()
                {
                    UserId = userA,
                    UserName = "A",
                    WatchedItems = [new WatchedItemInfo { ItemId = itemA, Played = true, LastPlayedDate = generatedAt }]
                },
                new()
                {
                    UserId = userB,
                    UserName = "B",
                    WatchedItems = [new WatchedItemInfo { ItemId = itemB, Played = true, LastPlayedDate = generatedAt }]
                }
            };

            var results = new List<RecommendationResult>
            {
                new()
                {
                    UserId = userA,
                    UserName = "A",
                    GeneratedAt = generatedAt,
                    Recommendations =
                    {
                        new RecommendedItem { ItemId = itemA, Name = "A-rec", ItemType = "Movie", Genres = ["Action"] }
                    }
                },
                new()
                {
                    UserId = userB,
                    UserName = "B",
                    GeneratedAt = generatedAt,
                    Recommendations =
                    {
                        new RecommendedItem { ItemId = itemB, Name = "B-rec", ItemType = "Movie", Genres = ["Drama"] }
                    }
                }
            };

            return (profiles, results);
        }

        var (profiles1, results1) = BuildInput();
        var (profiles2, results2) = BuildInput();

        var run1 = TrainingDataBuilder.BuildExamples(results1, profiles1, CancellationToken.None);
        var run2 = TrainingDataBuilder.BuildExamples(results2, profiles2, CancellationToken.None);

        Assert.Equal(0, run1.RandomNegativeCount);
        Assert.Equal(2, run1.Examples.Count);
        Assert.All(run1.Examples, example => Assert.True(example.IsObserved));
        Assert.DoesNotContain(run1.Examples, example => example.IsContrastSample);

        // Same phase counts across runs.
        Assert.Equal(run1.OrganicCount, run2.OrganicCount);
        Assert.Equal(run1.RandomNegativeCount, run2.RandomNegativeCount);
        Assert.Equal(run1.DiscoveryCount, run2.DiscoveryCount);
        Assert.Equal(run1.Examples.Count, run2.Examples.Count);

        // Deterministic contract: for every example emitted, label + feature vector must match position-by-position.
        for (var i = 0; i < run1.Examples.Count; i++)
        {
            var e1 = run1.Examples[i];
            var e2 = run2.Examples[i];
            Assert.Equal(e1.Label, e2.Label, 9);
            Assert.Equal(e1.SampleWeight, e2.SampleWeight, 9);
            Assert.Equal(e1.Features.GenreCount, e2.Features.GenreCount);
            Assert.Equal(e1.Features.IsSeries, e2.Features.IsSeries);
            Assert.Equal(e1.Features.CollaborativeScore, e2.Features.CollaborativeScore, 9);
            Assert.Equal(e1.Features.GenreSimilarity, e2.Features.GenreSimilarity, 9);
        }
    }

    private static readonly DateTime Anchor = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void BuildExamples_SeriesLevelFavorite_CountsRecommendedSeriesAsWatched()
    {
        // A series marked favorite at the series level (FavoriteSeriesIds), with no watched episode rows for it.
        var user = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                FavoriteSeriesIds = { seriesId }
            }
        };

        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem { ItemId = seriesId, ItemType = "Series", Genres = ["Drama"] }
                }
            }
        };

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);

        var seriesExample = Assert.Single(examples);
        Assert.Equal(0.65, seriesExample.Label, 9);
    }

    [Theory]
    [InlineData(-2, true, true)]
    [InlineData(1, true, false)]
    [InlineData(-2, false, false)]
    public void BuildExamples_RecommendationWithRichMetadata_PopulatesCachedLookups(int tagCaptureDays, bool ownCapture, bool expectedTagMatch)
    {
        // Candidate metadata matches a different title watched before prediction, never the target itself.
        var user = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var boxSet = Guid.NewGuid();
        var earlierItem = Guid.NewGuid();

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
                        ItemId = itemId,
                        ItemType = "Movie",
                        Played = true,
                        LastPlayedDate = Anchor.AddDays(1)
                    }
                }
            }
        };

        profiles[0].WatchedItems.Add(new WatchedItemInfo { ItemId = earlierItem, ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-1), Genres = ["Action"], PeopleNames = ["Keanu Reeves"] });
        profiles[0].WatchedItems[^1].Credits = CreditMetadataCapture.Native(new MediaBrowser.Controller.Entities.Movies.Movie { Id = earlierItem },
            [new MediaBrowser.Controller.Entities.PersonInfo { Name = "Keanu Reeves", Type = Jellyfin.Data.Enums.PersonKind.Actor, SortOrder = 0 }], Anchor.AddDays(-3));
        var metadata = new LibraryItemMetadata(
            new Dictionary<Guid, IReadOnlyList<string>> { [earlierItem] = ["Lionsgate"] },
            new Dictionary<Guid, IReadOnlyList<string>> { [earlierItem] = ["heist"] },
            new Dictionary<Guid, IReadOnlyList<Guid>> { [earlierItem] = [boxSet] })
        {
            ProducerMetadata = new Dictionary<Guid, TitleMetadataSnapshot?> { [earlierItem] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Lionsgate", fetchedAt: Anchor.AddDays(-2)) }
        };

        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem
                    {
                        ItemId = itemId,
                        ItemType = "Movie",
                        Genres = ["Action"],
                        PeopleNames = ["Keanu Reeves"],
                        PeopleWeights = [1.0],
                        Studios = ["Lionsgate"],
                        TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Lionsgate", fetchedAt: Anchor.AddDays(-2)),
                        Tags = ["heist"],
                        BoxSetIds = [boxSet]
                    }
                }
            }
        };

        results.Add(new RecommendationResult
        {
            UserId = ownCapture ? user : Guid.NewGuid(),
            GeneratedAt = Anchor.AddDays(tagCaptureDays),
            Recommendations = [new RecommendedItem { ItemId = earlierItem, ItemType = "Movie", Genres = ["Action"], Tags = ["heist"], PeopleNames = ["Keanu Reeves"] }]
        });
        results[0].Recommendations[0].Credits = CreditMetadataCapture.Native(new MediaBrowser.Controller.Entities.Movies.Movie { Id = itemId },
            [new MediaBrowser.Controller.Entities.PersonInfo { Name = "Keanu Reeves", Type = Jellyfin.Data.Enums.PersonKind.Actor, SortOrder = 0 }], Anchor.AddDays(-3));

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, null, null, null, (metadata, null), CancellationToken.None);

        var example = Assert.Single(examples, e => e.ObservationId == TrainingExample.CreateObservationId(user, "library:" + itemId.ToString("N")));
        Assert.True(example.Features.StudioMatch);
        Assert.True(example.Features.PeopleSimilarity > 0.0);
        if (expectedTagMatch) Assert.True(example.Features.TagSimilarity > 0.0);
        else Assert.Equal(0, example.Features.TagSimilarity);
        Assert.True(example.Features.CollectionProgressionBoost > 0.0);
        Assert.Equal("heist", Assert.Single(metadata.Tags[earlierItem]));
        Assert.Equal(Anchor.AddDays(tagCaptureDays), results[^1].GeneratedAt);
    }

    [Fact]
    public void BuildExamples_SharedWatchHistory_ProducesPositiveCollaborativeScore()
    {
        // Two users share three watched items (>= MinCollaborativeOverlap) plus each has one unique item. This produces a finite positive co-occurrence for the neighbour's unique item, raising collaborativeMax above zero.
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var shared1 = Guid.NewGuid();
        var shared2 = Guid.NewGuid();
        var shared3 = Guid.NewGuid();
        var uniqueA = Guid.NewGuid();
        var uniqueB = Guid.NewGuid();

        static WatchedItemInfo Watched(Guid id, DateTime when)
            => new() { ItemId = id, ItemType = "Movie", Played = true, LastPlayedDate = when };

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = userA,
                UserName = "A",
                WatchedItems =
                {
                    Watched(shared1, Anchor.AddDays(-2)), Watched(shared2, Anchor.AddDays(-2)), Watched(shared3, Anchor.AddDays(-2)),
                    Watched(uniqueA, Anchor)
                }
            },
            new()
            {
                UserId = userB,
                UserName = "B",
                WatchedItems =
                {
                    Watched(shared1, Anchor.AddDays(-2)), Watched(shared2, Anchor.AddDays(-2)), Watched(shared3, Anchor.AddDays(-2)),
                    Watched(uniqueB, Anchor.AddDays(-1))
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
                    new RecommendedItem { ItemId = uniqueB, ItemType = "Movie", Genres = ["Action"] }
                }
            }
        };

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);

        Assert.Contains(examples, e => e.Features.CollaborativeScore > 0.0);
    }

    [Fact]
    public void BuildExamples_RecommendedSeriesWithWatchedEpisodes_NeutralisesUserInteraction()
    {
        // A user meaningfully watched several episodes of a series, and that SERIES id is later recommended.
        var user = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        static WatchedItemInfo Episode(Guid seriesId, DateTime when)
            => new()
            {
                ItemId = Guid.NewGuid(),
                SeriesId = seriesId,
                ItemType = "Episode",
                Played = true,
                RuntimeTicks = 1000,
                PlaybackPositionTicks = 1000,
                LastPlayedDate = when
            };

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                WatchedItems =
                {
                    Episode(seriesId, Anchor.AddDays(-2)),
                    Episode(seriesId, Anchor.AddDays(-1))
                }
            }
        };

        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem { ItemId = seriesId, ItemType = "Series", Genres = ["Drama"] }
                }
            }
        };

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);

        var seriesExample = Assert.Single(examples, e => e.Features.IsSeries);
        Assert.False(seriesExample.Features.HasUserInteraction);
        Assert.Equal(0.5, seriesExample.Features.UserRatingScore, 9);
        Assert.Equal(0.5, seriesExample.Features.CompletionRatio, 9);
        Assert.True(seriesExample.Label > 0.0);
    }

    [Fact]
    public void BuildExamples_RecommendedSeriesFavoriteWithoutEpisodes_NeutralisesInteraction()
    {
        // A recommended series is a series-level favorite but has no watched episode rows, so the resolved watched item is null.
        var user = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                FavoriteSeriesIds = { seriesId }
            }
        };

        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem { ItemId = seriesId, ItemType = "Series", Genres = ["Sci-Fi"] }
                }
            }
        };

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);

        var seriesExample = Assert.Single(examples);
        Assert.False(seriesExample.Features.HasUserInteraction);
        Assert.Equal(0.5, seriesExample.Features.UserRatingScore, 9);
        Assert.Equal(0.5, seriesExample.Features.CompletionRatio, 9);
        Assert.Equal(0.65, seriesExample.Label, 9);
    }

    [Fact]
    public void BuildExamples_UnfinishedRecommendation_IsNotObservedRejection()
    {
        // Unfinished playback may be resumed later and cannot establish observed rejection.
        var user = Guid.NewGuid();
        var itemId = Guid.NewGuid();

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
                        ItemId = itemId,
                        ItemType = "Movie",
                        Played = false,
                        IsFavorite = false,
                        RuntimeTicks = 1000,
                        PlaybackPositionTicks = 100, // 10% completion - below AbandonedCompletionThreshold
                        LastPlayedDate = Anchor
                    }
                }
            }
        };

        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem { ItemId = itemId, ItemType = "Movie", Genres = ["Action"] }
                }
            }
        };

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);

        var example = Assert.Single(examples);
        Assert.False(example.IsObserved);
        Assert.Empty(TrainingMath.FilterEffectiveExamples(examples, Anchor, 0.01));
    }

    [Fact]
    public void BuildExamples_UserWithoutOwnRecommendationsKeepsRealHistoryButGetsNoInventedNegatives()
    {
        // Sampled user (B) has NO prior recommendations of their own, watches episodes whose studios resolve only via the series-level studio lookup, and watches an item belonging to a BoxSet.
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var boxItemId = Guid.NewGuid();
        var boxSet = Guid.NewGuid();
        var negItem = Guid.NewGuid();

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = userA,
                UserName = "A",
                WatchedItems =
                {
                    new WatchedItemInfo { ItemId = negItem, ItemType = "Movie", Played = true, LastPlayedDate = Anchor }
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
                        ItemId = episodeId,
                        SeriesId = seriesId,
                        ItemType = "Episode",
                        Played = true,
                        Genres = ["Action"],
                        LastPlayedDate = Anchor.AddDays(-1)
                    },
                    new WatchedItemInfo
                    {
                        ItemId = boxItemId,
                        ItemType = "Movie",
                        Played = true,
                        Genres = ["Action"],
                        LastPlayedDate = Anchor.AddDays(-1)
                    }
                }
            }
        };

        // Recommendations to A only: the series carries studios (resolved for B via SeriesId), boxItemId carries the shared BoxSet (so B's watched item contributes a BoxSet count), and negItem shares genres/studios with B's watched content.
        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = userA,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem { ItemId = seriesId, ItemType = "Series", Studios = ["Marvel"], Genres = ["Action"] },
                    new RecommendedItem { ItemId = boxItemId, ItemType = "Movie", BoxSetIds = [boxSet], Genres = ["Action"] },
                    new RecommendedItem
                    {
                        ItemId = negItem,
                        ItemType = "Movie",
                        Studios = ["Marvel"],
                        Genres = ["Action"],
                        BoxSetIds = [boxSet]
                    }
                }
            }
        };

        var (examples, _, randomNegativeCount, _) =
            TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);

        Assert.Equal(0, randomNegativeCount);
        var realHistory = examples.Where(example => example.UserId == userB).ToArray();
        Assert.Equal(2, realHistory.Length);
        Assert.All(realHistory, example => Assert.True(example.IsObserved));
        Assert.DoesNotContain(examples, example => example.IsContrastSample);
    }

    [Fact]
    public void BuildExamples_WithDiscoveryFeedback_DelegatesAndCountsDiscovery()
    {
        // The 4-argument discovery overload must forward the feedback through the core so Phase 4 produces discovery examples.
        var user = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                WatchedItems =
                {
                    new WatchedItemInfo { ItemId = itemId, ItemType = "Movie", Played = true, LastPlayedDate = Anchor }
                }
            }
        };

        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem { ItemId = itemId, ItemType = "Movie", Genres = ["Action"] }
                }
            }
        };

        var discovery = new List<DiscoveryFeedbackResult>
        {
            new()
            {
                UserId = user,
                Entries =
                {
                    new DiscoveryFeedbackEntry
                    {
                        TmdbId = 42,
                        MediaType = "movie",
                        Genres = ["Action"],
                        ShownAtUtc = Anchor,
                        RequestedAtUtc = Anchor.AddDays(1),
                        WasWatched = true,
                        WatchedAtUtc = Anchor.AddDays(2),
                        ConfirmedPlaybackAtUtc = Anchor.AddDays(2),
                        WatchedConfirmedAtUtc = Anchor.AddDays(3),
                        CompletionEpoch = user,
                        CompletionSequence = 1,
                        RequestCompletionBaseline = (user, 0L),
                        CompletionSourceCurrent = true
                    }
                }
            }
        };

        var (examples, _, _, discoveryCount) =
            TrainingDataBuilder.BuildExamples(results, profiles, discovery, CancellationToken.None);

        Assert.True(discoveryCount > 0);
        Assert.Contains(examples, e => e.Label.Equals(EngineConstants.DiscoveryRequestedAndWatchedLabel));
    }

    [Fact]
    public void BuildExamples_Phase1WatchedEpisodeStudiosResolveViaSeries_FeedContentNearestNeighbor()
    {
        // A watched episode carries no studios under its own ItemId, but its SeriesId was recommended with studios.
        var user = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var candidateId = Guid.NewGuid();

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
                        ItemId = episodeId,
                        SeriesId = seriesId,
                        ItemType = "Episode",
                        Played = true,
                        Genres = ["Action"],
                        LastPlayedDate = Anchor.AddDays(-1)
                    }
                }
            }
        };

        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    // The SERIES carries the studio; the episode's own ItemId is absent from the
                    // studio lookup, so only the SeriesId fallback can supply "Marvel".
                    new RecommendedItem { ItemId = seriesId, ItemType = "Series", Studios = ["Marvel"], Genres = ["Action"], TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Marvel", "tv", Anchor.AddDays(-2)) },
                    // Exposure candidate: genres disjoint from watched ("Horror" vs "Action"), no
                    // cast, studio shared. Its only path to a positive score is studio overlap.
                    new RecommendedItem
                    {
                        ItemId = candidateId,
                        ItemType = "Movie",
                        Genres = ["Horror"],
                        Studios = ["Marvel"],
                        TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Marvel", "movie", Anchor.AddDays(-2))
                    }
                }
            }
        };

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);

        // Only two examples emerge: the recommended series and this standalone Movie candidate.
        var candidate = Assert.Single(examples, e => e.Features.IsSeries is false);

        // 0.50*0 genre + 0.30*0 people + 0.20*1 studio = 0.20, but only because the series
        // studios were folded into the watched-studio set. Without that fallback it would be 0.0.
        Assert.Equal(0.20, candidate.Features.ContentNearestNeighborScore, 9);
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void BuildExamples_50Users20Items_CompletesWithin5Seconds()
    {
        var generatedAt = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var profiles = new Collection<UserWatchProfile>();
        var results = new List<RecommendationResult>();
        for (var u = 0; u < 50; u++)
        {
            var userId = Guid.NewGuid();
            var profile = new UserWatchProfile { UserId = userId, UserName = $"U{u}" };
            var result = new RecommendationResult { UserId = userId, UserName = $"U{u}", GeneratedAt = generatedAt };
            for (var i = 0; i < 20; i++)
            {
                var itemId = Guid.NewGuid();
                profile.WatchedItems.Add(new WatchedItemInfo { ItemId = itemId, Played = true, LastPlayedDate = generatedAt, Genres = ["Action"] });
                result.Recommendations.Add(new RecommendedItem { ItemId = itemId, Name = $"Item {i}", ItemType = "Movie", Genres = ["Action"] });
            }

            profiles.Add(profile);
            results.Add(result);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var run = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);
        sw.Stop();

        Assert.NotEmpty(run.Examples);
        if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
        {
            Assert.True(sw.ElapsedMilliseconds < 5000, "Build took too long: " + sw.ElapsedMilliseconds + "ms");
        }
    }
}
