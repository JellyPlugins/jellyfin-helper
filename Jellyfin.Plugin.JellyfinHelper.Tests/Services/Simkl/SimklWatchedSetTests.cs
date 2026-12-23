using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>Which titles of a SIMKL history count as watched, and by which id.</summary>
public sealed class SimklWatchedSetTests
{
    [Theory]
    [InlineData("completed", true)]
    [InlineData("watching", true)]
    [InlineData("hold", true)]
    [InlineData("dropped", true)]
    [InlineData("notinteresting", true)]
    [InlineData("plantowatch", false)]
    [InlineData("", false)]
    public void OnlyStartedOrRejectedTitlesAreContained(string status, bool expected)
    {
        var set = SimklWatchedSet.Create([Item(SimklType.Movie, status: status, tmdb: 603, imdb: "tt0133093")]);

        Assert.Equal(expected, set.Contains(603, "movie", null, 0));
        Assert.Equal(expected, set.Contains(0, "movie", "tt0133093", 0));
        Assert.Equal(expected, set.TmdbKeys.Contains((603, "movie")));
    }

    [Theory]
    [InlineData(SimklType.Movie, null, "movie", "tv")]
    [InlineData(SimklType.Show, null, "tv", "movie")]
    [InlineData(SimklType.Anime, "tv", "tv", "movie")]
    [InlineData(SimklType.Anime, "ova", "tv", "movie")]
    [InlineData(SimklType.Anime, null, "tv", "movie")]
    public void TmdbIdsMatchOnlyTheirOwnMediaType(SimklType type, string? animeType, string matching, string other)
    {
        var set = SimklWatchedSet.Create([Item(type, animeType: animeType, tmdb: 603)]);

        Assert.True(set.Contains(603, matching, null, 0));
        Assert.False(set.Contains(603, other, null, 0));
        Assert.Equal((603, matching), Assert.Single(set.TmdbKeys));
    }

    [Fact]
    public void TitlesWithoutTmdbIdMatchByImdb()
    {
        var set = SimklWatchedSet.Create([Item(SimklType.Movie, imdb: "tt0112159")]);

        Assert.True(set.Contains(42, "movie", "tt0112159", 0));
        Assert.False(set.Contains(42, "movie", "tt9999999", 0));
        Assert.False(set.Contains(0, "movie", null, 0));
        Assert.Empty(set.TmdbKeys);
    }

    [Theory]
    [InlineData(SimklType.Show, null)]
    [InlineData(SimklType.Anime, "tv")]
    public void TvdbIdsMatchSeriesOnly(SimklType type, string? animeType)
    {
        var set = SimklWatchedSet.Create([Item(type, animeType: animeType, tvdb: 76885)]);

        Assert.True(set.Contains(0, "tv", null, 76885));
        Assert.False(set.Contains(0, "movie", null, 76885));
    }

    [Fact]
    public void MovieTvdbIdsAreNotSeriesIds()
    {
        var set = SimklWatchedSet.Create([Item(SimklType.Movie, tvdb: 76885)]);

        Assert.False(set.Contains(0, "tv", null, 76885));
        Assert.False(set.Contains(0, "movie", null, 76885));
    }

    [Fact]
    public void AnimeMoviesMatchByImdbOnly()
    {
        // SIMKL can give an anime movie the TMDb id of its parent show.
        var set = SimklWatchedSet.Create([Item(SimklType.Anime, animeType: "movie", tmdb: 1429, tvdb: 76885, imdb: "tt1")]);

        Assert.False(set.Contains(1429, "movie", null, 0));
        Assert.False(set.Contains(1429, "tv", null, 0));
        Assert.False(set.Contains(0, "tv", null, 76885));
        Assert.True(set.Contains(9, "movie", "tt1", 0));
        Assert.Empty(set.TmdbKeys);
    }

    [Fact]
    public void EmptyContainsNothing()
    {
        Assert.Empty(SimklWatchedSet.Empty.TmdbKeys);
        Assert.False(SimklWatchedSet.Empty.Contains(603, "movie", "tt0133093", 76885));
    }

    private static SimklHistoryItem Item(
        SimklType type, string status = "completed", string? animeType = null, int tmdb = 0, int tvdb = 0, string? imdb = null)
        => new(1, type, animeType, status, null, null, tmdb, tvdb, imdb, true);
}
