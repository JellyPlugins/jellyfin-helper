using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine.Training;

/// <summary>
///     Tests current source parity and conservative historical reconstruction: producer fields retain
///     acquisition dates, and past tags come from dated original predictions rather than live overlays.
/// </summary>
public sealed class TrainingDataBuilderMetadataParityTests
{
    private static readonly DateTime Anchor = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    ///     Dated producer observations can supply past preferences; an undated library tag overlay cannot.
    /// </summary>
    [Fact]
    public void BuildExamples_WatchedItemOnlyInLibraryMap_UsesQualifiedStudiosButNotUndatedTags()
    {
        var user = Guid.NewGuid();
        var watchedItemId = Guid.NewGuid();
        var recItemId = Guid.NewGuid();

        // The watched item is organic (never recommended) so the previous-recommendations cache carries no
        // studios/tags for it. Its studios/tags exist ONLY in the library metadata map.
        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                WatchedItems = [new WatchedItemInfo { ItemId = watchedItemId, ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-1) }]
            }
        };

        // The single recommendation shares the watched item's library studio and tag.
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
                        ItemId = recItemId,
                        ItemType = "Movie",
                        Genres = ["Action"],
                        Studios = ["A24"],
                        TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "A24", fetchedAt: Anchor.AddDays(-2)),
                        Tags = ["heist"]
                    }
                }
            }
        };

        var libraryMetadata = new LibraryItemMetadata(
            new Dictionary<Guid, IReadOnlyList<string>> { [watchedItemId] = ["A24"] },
            new Dictionary<Guid, IReadOnlyList<string>> { [watchedItemId] = ["heist"] },
            new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            ProducerMetadata = new Dictionary<Guid, TitleMetadataSnapshot?> { [watchedItemId] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "A24", fetchedAt: Anchor.AddDays(-2)) }
        };

        var withLibrary = BuildRecExample(results, profiles, libraryMetadata);
        Assert.True(withLibrary.Features.StudioMatch);
        Assert.Equal(0, withLibrary.Features.TagSimilarity);

        // Cache-only (null map): the organic watched item never entered the cache, so no preference is built.
        var (profiles2, results2) = (CloneProfiles(profiles, user, watchedItemId), CloneResults(user, recItemId));
        var cacheOnly = BuildRecExample(results2, profiles2, libraryItemMetadata: null);
        Assert.False(cacheOnly.Features.StudioMatch);
        Assert.Equal(0.0, cacheOnly.Features.TagSimilarity, 9);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalTagsCanUseAnOriginalDatedPredictionButNotALaterPredictionOrLibraryOverlay(bool beforeCutoff)
    {
        var user = Guid.NewGuid();
        var watched = Guid.NewGuid();
        var candidate = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = watched, ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-1), Genres = ["Action"] }] };
        var results = CloneResults(user, candidate);
        results[0].Recommendations[0].Tags = ["heist", "friendship"];
        results.Add(new RecommendationResult { UserId = user, GeneratedAt = beforeCutoff ? Anchor.AddDays(-2) : Anchor.AddDays(2), Recommendations = [new() { ItemId = watched, ItemType = "Movie", Tags = ["heist", "friendship"] }] });
        var library = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>>(), new Dictionary<Guid, IReadOnlyList<string>> { [watched] = ["heist", "friendship"] }, new Dictionary<Guid, IReadOnlyList<Guid>>());
        var example = BuildRecExample(results, [profile], library);
        Assert.Equal(beforeCutoff ? 1 : 0, example.Features.TagSimilarity);
        if (beforeCutoff) Assert.True(example.Features.ContentFitSupport > 0);
        else Assert.Null(example.Features.ContentFitSupport);
        Assert.Equal(BuildRecExample(results, [profile], null).Features.ToVector(), example.Features.ToVector());
        Assert.Empty(Assert.Single(profile.WatchedItems).Tags);
        Assert.Equal(Anchor, results[0].GeneratedAt);
        Assert.Equal(beforeCutoff ? Anchor.AddDays(-2) : Anchor.AddDays(2), results[1].GeneratedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AQualifiedEmptyOriginalTagInputWithdrawsOlderTagsWithoutBorrowingALaterEmptyInput(bool beforeCutoff)
    {
        var user = Guid.NewGuid();
        var watched = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = watched, ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-1), Genres = ["Action"], Tags = ["late overlay"] }] };
        var results = CloneResults(user, Guid.NewGuid());
        results[0].Recommendations[0].Tags = ["heist", "friendship"];
        results.Add(new() { UserId = user, GeneratedAt = Anchor.AddDays(-3), Recommendations = [new() { ItemId = watched, ItemType = "Movie", Tags = ["heist", "friendship"] }] });
        results.Add(new() { UserId = user, GeneratedAt = beforeCutoff ? Anchor.AddDays(-2) : Anchor.AddDays(2), Recommendations = [new() { ItemId = watched, ItemType = "Movie", Tags = [] }] });
        var example = BuildRecExample(results, [profile], null);
        Assert.Equal(beforeCutoff ? 0 : 1, example.Features.TagSimilarity);
        if (beforeCutoff) Assert.Null(example.Features.ContentFitSupport);
        else Assert.True(example.Features.ContentFitSupport > 0);
        Assert.Equal("late overlay", Assert.Single(Assert.Single(profile.WatchedItems).Tags));
    }

    [Fact]
    public void UntimestampedCurrentRowTagsCannotBorrowAnOldPlaybackDateWhileQualifiedKeywordsRemainUsable()
    {
        var user = Guid.NewGuid();
        var row = new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 900, Played = true, LastPlayedDate = Anchor.AddDays(-1), Genres = ["Action"], Tags = ["heist", "friendship"], TitleMetadata = new() { TmdbId = 900, MediaType = "movie", FetchedAtUtc = Anchor.AddDays(-2), Keywords = ["heist", "friendship"] } };
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [row] };
        var results = CloneResults(user, Guid.NewGuid());
        results[0].Recommendations[0].Tags = ["heist", "friendship"];
        var before = BuildRecExample(results, [profile], null);
        Assert.Equal(new[] { "heist", "friendship" }, row.Tags);
        row.Tags = ["preschool", "children's television"];
        row.OwnTags = row.Tags;
        var after = BuildRecExample(results, [profile], null);
        Assert.Equal(before.Features.ToVector(), after.Features.ToVector());
        Assert.Equal(0, before.Features.TagSimilarity);
        Assert.True(before.Features.ContentFitSupport > 0);
        Assert.Equal(Anchor.AddDays(-2), row.TitleMetadata.FetchedAtUtc);
        Assert.Equal(Anchor.AddDays(-1), row.LastPlayedDate);
    }

    /// <summary>
    ///     The merged training studio-preference set for a library-only watched item equals what the serve
    ///     path produces from an equivalent candidateLookup, proving byte-level parity of the metadata source.
    /// </summary>
    [Fact]
    public void MergedTrainingPreferenceSet_MatchesServePreferenceSet()
    {
        var user = Guid.NewGuid();
        var watchedItemId = Guid.NewGuid();

        var profile = new UserWatchProfile
        {
            UserId = user,
            UserName = "u",
            WatchedItems = [new WatchedItemInfo { ItemId = watchedItemId, ItemType = "Movie", Played = true, LastPlayedDate = Anchor }]
        };

        // Serve path: candidateLookup holds the real library item.
        var candidateLookup = new Dictionary<Guid, BaseItem>
        {
            { watchedItemId, new Movie { Id = watchedItemId, Studios = ["A24", "Neon"], Tags = ["heist", "noir"] } }
        };
        var serveStudios = PreferenceBuilder.BuildStudioPreferenceSet(profile, candidateLookup);
        var serveTags = PreferenceBuilder.BuildTagPreferenceSet(profile, candidateLookup);

        // Train path: an empty cache merged with the library map (library wins) mirrors production's merge.
        var studioLookup = new Dictionary<Guid, IReadOnlyList<string>> { [watchedItemId] = ["A24", "Neon"] };
        var tagLookup = new Dictionary<Guid, IReadOnlyList<string>> { [watchedItemId] = ["heist", "noir"] };
        var trainStudios = TrainingFeatureComputer.BuildStudioPreferenceSetFromCache(profile, studioLookup);
        var trainTags = TrainingFeatureComputer.BuildTagPreferenceSetFromCache(profile, tagLookup);

        Assert.True(serveStudios.SetEquals(trainStudios));
        Assert.True(serveTags.SetEquals(trainTags));
    }

    /// <summary>
    ///     When both the cache (from a previous recommendation) and the library map hold studios for the
    ///     same item id, the library value wins.
    /// </summary>
    [Fact]
    public void BuildExamples_LibraryValueOverridesCacheForSameItem()
    {
        var user = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var recItemId = Guid.NewGuid();

        // The user watched itemId AND it was previously recommended, so the cache carries a stale studio.
        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                WatchedItems = [new WatchedItemInfo { ItemId = itemId, ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-1) }]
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
                    // Cache entry for itemId: stale studio "OldStudio".
                    new RecommendedItem { ItemId = itemId, ItemType = "Movie", Genres = ["Action"], Studios = ["OldStudio"], TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "OldStudio", fetchedAt: Anchor.AddDays(-2)) },
                    // Probe recommendation (distinct GenreCount==2) matches the LIBRARY studio, not the cached one.
                    new RecommendedItem { ItemId = recItemId, ItemType = "Movie", Genres = ["Comedy", "Indie"], Studios = ["NewStudio"], TitleMetadata = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(2, "NewStudio", fetchedAt: Anchor.AddDays(-2)) }
                }
            }
        };

        var libraryMetadata = new LibraryItemMetadata(
            new Dictionary<Guid, IReadOnlyList<string>> { [itemId] = ["NewStudio"] },
            new Dictionary<Guid, IReadOnlyList<string>>(),
            new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            ProducerMetadata = new Dictionary<Guid, TitleMetadataSnapshot?> { [itemId] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(2, "NewStudio", fetchedAt: Anchor.AddDays(-2)) }
        };

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, null, null, null, (libraryMetadata, null), CancellationToken.None);

        // The probe rec (2 genres) matches only if the library studio "NewStudio" won over cache "OldStudio".
        var probe = examples.Single(e => e.Features.GenreCount == 2);
        Assert.True(probe.Features.StudioMatch);
    }

    /// <summary>
    ///     A favorited series with no episode playback records still draws the 0.65 favorite-style label under
    ///     the metadata-source fix. This pins the favorite-label branch; the genuine engagement self-exclusion
    ///     axis is covered by <see cref="BuildExamples_SeriesWithOwnEpisodes_DoesNotDrawEngagementFromItsOwnHistory"/>.
    /// </summary>
    [Fact]
    public void BuildExamples_FavoriteSeriesWithoutEpisodes_DrawsFavoriteLabelWithLibraryMap()
    {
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

        var libraryMetadata = new LibraryItemMetadata(
            new Dictionary<Guid, IReadOnlyList<string>> { [seriesId] = ["HBO"] },
            new Dictionary<Guid, IReadOnlyList<string>>(),
            new Dictionary<Guid, IReadOnlyList<Guid>>());

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, null, null, null, (libraryMetadata, null), CancellationToken.None);

        var seriesExample = Assert.Single(examples);
        Assert.Equal(0.65, seriesExample.Label, 9);
    }

    /// <summary>
    ///     The genuine self-exclusion invariant: a recommended series whose ONLY history in its genre is its
    ///     own watched episodes must not fabricate genre engagement from that history. The engagement exclude
    ///     set strips the series' own records, so HasUserInteraction stays false even though the episodes are
    ///     played. Without self-exclusion those own-genre plays would flip HasUserInteraction to true - this
    ///     test fails in that case, guarding the leak-exclusion axis the metadata-source fix must not disturb.
    /// </summary>
    [Fact]
    public void BuildExamples_SeriesWithOwnEpisodes_DoesNotDrawEngagementFromItsOwnHistory()
    {
        var user = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        // Two played episodes of the recommended series, tagged with its genre. They are the user's only Drama
        // history, so any Drama engagement can only come from the series itself.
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
                        ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = seriesId, Played = true,
                        PlayCount = 1, LastPlayedDate = Anchor, Genres = ["Drama"]
                    },
                    new WatchedItemInfo
                    {
                        ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = seriesId, Played = true,
                        PlayCount = 1, LastPlayedDate = Anchor, Genres = ["Drama"]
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
                    new RecommendedItem { ItemId = seriesId, ItemType = "Series", Genres = ["Drama"] }
                }
            }
        };

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, null, null, null, (null, null), CancellationToken.None);

        var seriesExample = Assert.Single(examples);

        // Self-exclusion removed the series' own episodes from the genre-engagement computation, so the only
        // Drama history is gone and HasUserInteraction must be false. If exclusion were dropped it would be true.
        Assert.False(seriesExample.Features.HasUserInteraction);
    }

    /// <summary>
    ///     The two convenience overloads (no discovery/lookups, and discovery-only) delegate to the full
    ///     overload with null lookups and must produce the same organic example as passing everything null
    ///     explicitly - i.e. cache-only behaviour, unaffected by the metadata-source parameters.
    /// </summary>
    [Fact]
    public void BuildExamples_ConvenienceOverloads_MatchFullOverloadWithNulls()
    {
        var user = Guid.NewGuid();
        var recItemId = Guid.NewGuid();
        var profiles = CloneProfiles(new Collection<UserWatchProfile>(), user, recItemId);
        var results = CloneResults(user, recItemId);

        var (shortExamples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, CancellationToken.None);
        var (discoveryOverload, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, discoveryFeedback: null, CancellationToken.None);
        var (fullNulls, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, null, null, null, (null, null), CancellationToken.None);

        Assert.Equal(fullNulls.Count, shortExamples.Count);
        Assert.Equal(fullNulls.Count, discoveryOverload.Count);
    }

    /// <summary>
    ///     A library metadata map carrying BoxSet ids merges them into the training lookup (the BoxSet branch
    ///     of MergeLibraryItemMetadata), alongside studios/tags, without error.
    /// </summary>
    [Fact]
    public void BuildExamples_LibraryMapWithBoxSetIds_MergesWithoutError()
    {
        var user = Guid.NewGuid();
        var watchedItemId = Guid.NewGuid();
        var recItemId = Guid.NewGuid();

        var profiles = new Collection<UserWatchProfile>
        {
            new()
            {
                UserId = user,
                UserName = "u",
                WatchedItems = [new WatchedItemInfo { ItemId = watchedItemId, ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-1) }]
            }
        };
        var results = new List<RecommendationResult>
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations = { new RecommendedItem { ItemId = recItemId, ItemType = "Movie", Genres = ["Action"], Studios = ["A24"] } }
            }
        };

        var libraryMetadata = new LibraryItemMetadata(
            new Dictionary<Guid, IReadOnlyList<string>> { [watchedItemId] = ["A24"] },
            new Dictionary<Guid, IReadOnlyList<string>> { [watchedItemId] = ["heist"] },
            new Dictionary<Guid, IReadOnlyList<Guid>> { [watchedItemId] = [Guid.NewGuid()] });

        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, null, null, null, (libraryMetadata, null), CancellationToken.None);

        Assert.NotEmpty(examples);
    }

    [Theory]
    [InlineData("space pirates", "medieval intrigue", true)]
    [InlineData("medieval intrigue", "space pirates", false)]
    [InlineData("", "medieval intrigue", true)]
    public void LegacyContextAffinitiesUsePredictionTagsNotLaterLibraryTags(string recordedTag, string currentTag, bool matching)
    {
        var profile = ContextProfile();
        var candidate = new RecommendedItem
        {
            ItemId = Guid.NewGuid(), TmdbId = 20, ItemType = "Movie", Genres = ["Action"],
            Tags = [recordedTag], TitleMetadata = ContextMetadata(20)
        };
        candidate.Credits = ContextCredits(candidate.ItemId);
        var result = new RecommendationResult { UserId = profile.UserId, GeneratedAt = Anchor, Recommendations = [candidate] };
        var current = candidate.TitleMetadata with
        {
            FetchedAtUtc = Anchor.AddDays(1), Keywords = [currentTag],
            FieldFetchedAtUtc = System.Collections.Immutable.ImmutableDictionary<string, DateTime>.Empty
                .Add(nameof(TitleMetadataSnapshot.ProductionCompanies), Anchor.AddDays(-2))
                .Add(nameof(TitleMetadataSnapshot.Keywords), Anchor.AddDays(1))
        };
        var library = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>> { [candidate.ItemId] = ["Company"] },
            new Dictionary<Guid, IReadOnlyList<string>> { [candidate.ItemId] = [currentTag] }, new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            ProducerMetadata = new Dictionary<Guid, TitleMetadataSnapshot?> { [candidate.ItemId] = current }
        };
        var originalProfile = System.Text.Json.JsonSerializer.Serialize(profile);
        var originalResult = System.Text.Json.JsonSerializer.Serialize(result);
        var example = BuildRecExample([result], [profile], library);
        AssertContextAffinity(example.Features, matching);
        Assert.Equal(Anchor, example.GeneratedAtUtc);
        Assert.Equal(originalProfile, System.Text.Json.JsonSerializer.Serialize(profile));
        Assert.Equal(originalResult, System.Text.Json.JsonSerializer.Serialize(result));
        Assert.Equal(Anchor.AddDays(1), current.FieldFetchedAtUtc[nameof(TitleMetadataSnapshot.Keywords)]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void OrganicContextAffinitiesUseCapturedMovieOrParentTagsNotTheLibraryOverlay(bool series, bool matching)
    {
        var profile = ContextProfile();
        var title = Guid.NewGuid();
        var tag = matching ? "space pirates" : "medieval intrigue";
        var target = new WatchedItemInfo
        {
            ItemId = series ? Guid.NewGuid() : title, ItemType = series ? "Episode" : "Movie", SeriesId = series ? title : null,
            TmdbId = series ? 0 : 20, SeriesTmdbId = series ? 20 : 0, Played = true, LastPlayedDate = Anchor,
            Genres = ["Action"], Tags = [tag], TitleMetadata = ContextMetadata(20, series) with { Keywords = [tag] }
        };
        if (series) target.SeriesCredits = ContextCredits(title);
        else target.Credits = ContextCredits(title);
        profile.WatchedItems.Add(target);
        var currentTag = matching ? "medieval intrigue" : "space pirates";
        var library = new LibraryItemMetadata(new Dictionary<Guid, IReadOnlyList<string>> { [title] = ["Company"] },
            new Dictionary<Guid, IReadOnlyList<string>> { [title] = [currentTag] }, new Dictionary<Guid, IReadOnlyList<Guid>>())
        {
            ProducerMetadata = new Dictionary<Guid, TitleMetadataSnapshot?> { [title] = target.TitleMetadata }
        };
        var original = System.Text.Json.JsonSerializer.Serialize(profile);
        var examples = TrainingDataBuilder.BuildExamples([], [profile], null, null, null, (library, null), TestContext.Current.CancellationToken).Examples;
        var example = Assert.Single(examples, row => row.ObservationAliases?.Contains(TrainingExample.CreateLibraryObservationId(profile.UserId, title)) == true);
        AssertContextAffinity(example.Features, matching);
        Assert.Equal(Anchor, example.GeneratedAtUtc);
        Assert.True(example.IsObserved);
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(profile));
    }

    private static UserWatchProfile ContextProfile()
    {
        var prior = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), TmdbId = 10, ItemType = "Movie", Played = true, LastPlayedDate = Anchor.AddDays(-1),
            Genres = ["Action"], Tags = ["space pirates"], TitleMetadata = ContextMetadata(10) with { Keywords = ["space pirates"] }
        };
        prior.Credits = ContextCredits(prior.ItemId);
        return new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [prior] };
    }

    private static TitleMetadataSnapshot ContextMetadata(int title, bool series = false)
        => new() { TmdbId = title, MediaType = series ? "tv" : "movie", FetchedAtUtc = Anchor.AddDays(-2), ProductionCompanies = [new("tmdb", ProducerEvidence.CompanyKind, 70, "Company")] };

    private static CreditMetadataSnapshot ContextCredits(Guid title)
        => new()
        {
            SourceItemId = title,
            Cast = new() { AcquiredAtUtc = Anchor.AddDays(-2), Complete = true, People = [new() { Name = "Actor", Kind = Jellyfin.Data.Enums.PersonKind.Actor, Identities = [new("tmdb", "50")] }] },
            Crew = new() { AcquiredAtUtc = Anchor.AddDays(-2), Complete = true, People = [new() { Name = "Writer", Kind = Jellyfin.Data.Enums.PersonKind.Writer, Identities = [new("tmdb", "60")] }] }
        };

    private static void AssertContextAffinity(CandidateFeatures features, bool matching)
    {
        var weight = Math.Exp(-Math.Log(2) / EngineConstants.GenreDecayHalfLifeDays);
        var expected = matching ? weight / (1 + weight) : 0;
        Assert.Equal(expected, features.ProducerAffinity!.Value, precision: 12);
        Assert.Equal(expected, features.PersonGenreAffinity!.Value, precision: 12);
        Assert.Equal(expected, features.WriterGenreAffinity!.Value, precision: 12);
    }

    private static TrainingExample BuildRecExample(
        List<RecommendationResult> results,
        Collection<UserWatchProfile> profiles,
        LibraryItemMetadata? libraryItemMetadata)
    {
        var (examples, _, _, _) = TrainingDataBuilder.BuildExamples(results, profiles, null, null, null, (libraryItemMetadata, null), CancellationToken.None);

        // The Phase 1 recommendation-feedback example is the one whose genre is Action (the probe rec).
        return examples.Single(e => e.Features.GenreCount == 1 && !e.Features.IsSeries && Math.Abs(e.SampleWeight - 1.0) < 1e-9);
    }

    private static Collection<UserWatchProfile> CloneProfiles(Collection<UserWatchProfile> _, Guid user, Guid watchedItemId)
        => new()
        {
            new()
            {
                UserId = user,
                UserName = "u",
                WatchedItems = [new WatchedItemInfo { ItemId = watchedItemId, ItemType = "Movie", Played = true, LastPlayedDate = Anchor }]
            }
        };

    private static List<RecommendationResult> CloneResults(Guid user, Guid recItemId)
        => new()
        {
            new()
            {
                UserId = user,
                GeneratedAt = Anchor,
                Recommendations =
                {
                    new RecommendedItem { ItemId = recItemId, ItemType = "Movie", Genres = ["Action"], Studios = ["A24"], Tags = ["heist"] }
                }
            }
        };
}
