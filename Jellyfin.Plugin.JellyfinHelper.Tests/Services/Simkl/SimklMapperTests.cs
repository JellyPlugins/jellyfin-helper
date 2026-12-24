using System;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>How SIMKL titles become candidates for the shared scorer.</summary>
public sealed class SimklMapperTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(SimklType.Movie, null, "movie", "movies/53536/some-slug")]
    [InlineData(SimklType.Show, null, "tv", "tv/53536/some-slug")]
    [InlineData(SimklType.Anime, "tv", "tv", "anime/53536/some-slug")]
    [InlineData(SimklType.Anime, "ona", "tv", "anime/53536/some-slug")]
    [InlineData(SimklType.Anime, "Movie", "movie", "anime/53536/some-slug")]
    public void Map_SetsMediaTypeAndPath(SimklType type, string? animeType, string mediaType, string path)
    {
        var suggested = SimklMapper.Map(new SimklRecommendation(Media(), type, animeType), Now)!;
        var trending = SimklMapper.Map(new SimklTrendingItem(Media(), animeType, null, null, []), type, Now)!;

        Assert.All([suggested, trending], candidate =>
        {
            Assert.Equal(603, candidate.TmdbId);
            Assert.Equal(mediaType, candidate.MediaType);
            Assert.Equal(path, candidate.SimklPath);
            Assert.Equal("Some Title", candidate.Title);
            Assert.Equal(1999, candidate.Year);
            Assert.Null(candidate.PosterPath);
            Assert.Null(candidate.TraktSlug);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Map_WithoutTmdbId_IsDropped(int tmdb)
    {
        Assert.Null(SimklMapper.Map(new SimklRecommendation(Media(tmdb: tmdb), SimklType.Movie, null), Now));
        Assert.Null(SimklMapper.Map(new SimklTrendingItem(Media(tmdb: tmdb), null, null, null, []), SimklType.Show, Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("under_score")]
    [InlineData("../../evil")]
    [InlineData("a b")]
    [InlineData("caf\u00e9")]
    [InlineData("line\n")]
    public void Map_UnsafeSlug_LeavesThePathWithoutIt(string? slug)
        => Assert.Equal("movies/53536", SimklMapper.Map(new SimklRecommendation(Media(slug: slug), SimklType.Movie, null), Now)!.SimklPath);

    [Fact]
    public void Map_AnimeMovie_WaitsForSeerrToConfirmItsIds()
    {
        var suggested = SimklMapper.Map(new SimklRecommendation(Media(), SimklType.Anime, "movie"), Now)!;
        var trending = SimklMapper.Map(new SimklTrendingItem(Media(), "movie", "Plot", 8, ["Drama"]), SimklType.Anime, Now)!;

        Assert.All([suggested, trending], candidate =>
        {
            Assert.Equal("tt0133093", candidate.RequiredImdbId);
            Assert.Null(candidate.TitleMetadata);
        });
    }

    [Fact]
    public void Map_AnimeMovieWithoutImdbId_IsDropped()
    {
        Assert.Null(SimklMapper.Map(new SimklRecommendation(Media(imdb: null), SimklType.Anime, "movie"), Now));
        Assert.Null(SimklMapper.Map(new SimklTrendingItem(Media(imdb: null), "movie", null, null, []), SimklType.Anime, Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Map_AnimeOfUnknownFormat_IsDropped(string? animeType)
    {
        // It could be a movie, whose TMDb and IMDb ids must not be passed on unconfirmed.
        Assert.Null(SimklMapper.Map(new SimklRecommendation(Media(), SimklType.Anime, animeType), Now));
        Assert.Null(SimklMapper.Map(new SimklTrendingItem(Media(), animeType, null, null, []), SimklType.Anime, Now));
    }

    [Fact]
    public void Map_Trending_CarriesItsMetadataUnderTheSimklScope()
    {
        var candidate = SimklMapper.Map(new SimklTrendingItem(Media(), null, "Plot", 8.2, ["Drama", "drama", "Crime"]), SimklType.Show, Now)!;

        Assert.Equal("Plot", candidate.Overview);
        Assert.Equal(8.2, candidate.VoteAverageValue);
        Assert.True(candidate.SourceGenresFromMetadata);
        Assert.Equal(["Drama", "Crime"], candidate.SourceGenres!);
        Assert.Null(candidate.RequiredImdbId);
        var metadata = candidate.TitleMetadata!;
        Assert.Equal((603, 290434, "tt0133093", "tv"), (metadata.TmdbId, metadata.TvdbId, metadata.ImdbId, metadata.MediaType));
        Assert.Equal(["Drama", "Crime"], metadata.SourceGenres!.Value);
        Assert.Equal("simkl", metadata.Source);
        Assert.Equal(TitleMetadataCache.SourceDigest(new("simkl", "https://api.simkl.com", "public-metadata"), null), metadata.ObservationScope);
        Assert.Equal(Now, metadata.FetchedAtUtc);
        Assert.Equal(8.2, metadata.CommunityRating!.Value, 5);
    }

    [Fact]
    public void Map_Suggestion_DoesNotClaimToKnowItsGenres()
    {
        var candidate = SimklMapper.Map(new SimklRecommendation(Media(), SimklType.Movie, null), Now)!;

        Assert.Null(candidate.SourceGenres);
        Assert.Null(candidate.TitleMetadata!.SourceGenres);
        Assert.Null(candidate.VoteAverageValue);
        Assert.Equal(0, candidate.TitleMetadata.TvdbId);
    }

    [Theory]
    [InlineData(-1.0, null)]
    [InlineData(double.PositiveInfinity, null)]
    [InlineData(double.NaN, null)]
    [InlineData(12.0, 10.0)]
    public void Map_OddRating_IsIgnoredOrClamped(double rating, double? expected)
        => Assert.Equal(expected, SimklMapper.Map(new SimklTrendingItem(Media(), null, null, rating, []), SimklType.Movie, Now)!.VoteAverageValue);

    [Fact]
    public void Map_ImpossibleYear_IsIgnored()
    {
        var candidate = SimklMapper.Map(new SimklRecommendation(Media() with { Year = 20200 }, SimklType.Movie, null), Now)!;

        Assert.Null(candidate.Year);
        Assert.Null(candidate.TitleMetadata!.Year);
    }

    private static SimklMedia Media(int tmdb = 603, string? slug = "some-slug", string? imdb = "tt0133093")
        => new("Some Title", 1999, new SimklIds(53536, slug, tmdb, 290434, imdb));
}
