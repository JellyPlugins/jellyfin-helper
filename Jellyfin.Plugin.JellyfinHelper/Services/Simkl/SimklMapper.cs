using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     Maps SIMKL titles onto the candidates the discovery scorer takes. A title without a TMDb id cannot be scored
///     or requested, so it maps to null. Seerr supplies the posters later.
/// </summary>
internal static class SimklMapper
{
    private const string Movie = "movie";
    private const string Tv = "tv";

    private static readonly string ObservationScope = TitleMetadataCache.SourceDigest(TitleMetadataCache.SimklSource, null);

    /// <summary>Maps a suggestion from a title's detail record.</summary>
    /// <param name="title">The suggestion.</param>
    /// <param name="acquiredAtUtc">When SIMKL sent it.</param>
    /// <returns>The candidate, or null when the title cannot be used.</returns>
    internal static ExternalDiscoveryCandidate? Map(SimklRecommendation title, DateTime acquiredAtUtc)
        => Map(title.Media, title.Type, title.AnimeType, null, acquiredAtUtc);

    /// <summary>Maps a title of a trending file.</summary>
    /// <param name="title">The title.</param>
    /// <param name="type">The type the file is for.</param>
    /// <param name="acquiredAtUtc">When SIMKL sent it.</param>
    /// <returns>The candidate, or null when the title cannot be used.</returns>
    internal static ExternalDiscoveryCandidate? Map(SimklTrendingItem title, SimklType type, DateTime acquiredAtUtc)
        => Map(title.Media, type, title.AnimeType, title, acquiredAtUtc);

    private static ExternalDiscoveryCandidate? Map(SimklMedia media, SimklType type, string? animeType, SimklTrendingItem? trending, DateTime acquiredAtUtc)
    {
        // SIMKL can give an anime movie the TMDb id of its parent show, so the pair of ids stays out of the shared
        // metadata, and the scorer drops the title unless Seerr's record of the TMDb id has the same IMDb id.
        // An anime of unknown format could be such a movie.
        var animeMovie = SimklWatchedSet.IsAnimeMovie(type, animeType);
        var imdbId = TitleProviderIdentity.NormalizeImdb(media.Ids.Imdb);
        var unknownFormat = type == SimklType.Anime && string.IsNullOrWhiteSpace(animeType);
        if (media.Ids.Tmdb <= 0 || unknownFormat || (animeMovie && imdbId is null))
        {
            return null;
        }

        var mediaType = type == SimklType.Movie || animeMovie ? Movie : Tv;
        var year = media.Year is >= 1 and <= 9999 ? media.Year : null;
        var genres = trending?.Genres.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new ExternalDiscoveryCandidate
        {
            TmdbId = media.Ids.Tmdb,
            MediaType = mediaType,
            Title = media.Title,
            Year = year,
            Overview = trending?.Overview,
            VoteAverageValue = trending?.Rating is { } rating && double.IsFinite(rating) && rating >= 0 ? Math.Min(rating, 10) : null,
            GenreIds = [],
            SourceGenres = genres,
            SourceGenresFromMetadata = !animeMovie,
            SimklPath = PathOf(type, media.Ids),
            RequiredImdbId = animeMovie ? imdbId : null,
            TitleMetadata = animeMovie ? null : Metadata(),
        };

        TitleMetadataSnapshot Metadata() => new()
        {
            TmdbId = media.Ids.Tmdb,
            TvdbId = mediaType == Tv ? media.Ids.Tvdb : 0,
            ImdbId = imdbId,
            MediaType = mediaType,
            SourceGenres = genres?.ToImmutableArray(),
            Overview = trending?.Overview,
            Source = TitleMetadataCache.SimklSource.Source,
            Year = year,
            CommunityRating = TitleMetadataSnapshot.ProviderRating(trending?.Rating),
            ObservationScope = ObservationScope,
            FetchedAtUtc = acquiredAtUtc,
        };
    }

    private static string PathOf(SimklType type, SimklIds ids)
    {
        var folder = type switch
        {
            SimklType.Movie => "movies",
            SimklType.Anime => "anime",
            _ => "tv",
        };
        var path = folder + "/" + ids.Simkl.ToString(CultureInfo.InvariantCulture);
        return IsSafeSlug(ids.Slug) ? path + "/" + ids.Slug : path;
    }

    // The path ends up in a link, so a slug with anything unexpected in it is left out. SIMKL finds the title by id.
    private static bool IsSafeSlug(string? slug)
        => !string.IsNullOrEmpty(slug) && slug.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');
}
