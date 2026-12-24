using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>The watched titles of one user, matched by TMDb id, IMDb id or, for series, TVDB id.</summary>
public sealed class SimklWatchedSet
{
    private const string Movie = "movie";
    private const string Tv = "tv";

    private static readonly FrozenSet<string> HiddenStatuses =
        FrozenSet.ToFrozenSet(["completed", "watching", "hold", "dropped", "notinteresting"], StringComparer.Ordinal);

    private readonly FrozenSet<string> _imdbIds;
    private readonly FrozenSet<int> _tvdbIds;

    private SimklWatchedSet(HashSet<(int TmdbId, string MediaType)> tmdbKeys, HashSet<string> imdbIds, HashSet<int> tvdbIds)
    {
        TmdbKeys = tmdbKeys.ToFrozenSet();
        _imdbIds = imdbIds.ToFrozenSet(StringComparer.Ordinal);
        _tvdbIds = tvdbIds.ToFrozenSet();
    }

    /// <summary>Gets the set that contains nothing.</summary>
    public static SimklWatchedSet Empty { get; } = new([], [], []);

    /// <summary>Gets the watched TMDb ids with their media type, "movie" or "tv".</summary>
    public IReadOnlySet<(int TmdbId, string MediaType)> TmdbKeys { get; }

    /// <summary>Tells whether a title has been watched.</summary>
    /// <param name="tmdbId">The TMDb id, or 0.</param>
    /// <param name="mediaType">"movie" or "tv".</param>
    /// <param name="imdbId">The IMDb id, if known.</param>
    /// <param name="tvdbId">The TVDB id, or 0.</param>
    /// <returns><see langword="true"/> when any of the ids matches.</returns>
    public bool Contains(int tmdbId, string mediaType, string? imdbId, int tvdbId)
        => TmdbKeys.Contains((tmdbId, mediaType))
            || (imdbId is not null && _imdbIds.Contains(imdbId))
            || (mediaType == Tv && _tvdbIds.Contains(tvdbId));

    /// <summary>Tells whether a title of the history must not be offered to the user again.</summary>
    /// <param name="item">The title.</param>
    /// <returns><see langword="true"/> unless it is only planned.</returns>
    internal static bool IsHidden(SimklHistoryItem item) => HiddenStatuses.Contains(item.Status);

    /// <summary>Tells whether a title is an anime movie, whose TMDb and TVDB ids cannot be trusted.</summary>
    /// <param name="type">The title type.</param>
    /// <param name="animeType">The anime format.</param>
    /// <returns><see langword="true"/> for an anime movie.</returns>
    internal static bool IsAnimeMovie(SimklType type, string? animeType)
        => type == SimklType.Anime && string.Equals(animeType, Movie, StringComparison.OrdinalIgnoreCase);

    internal static SimklWatchedSet Create(IEnumerable<SimklHistoryItem> items)
    {
        var tmdbKeys = new HashSet<(int TmdbId, string MediaType)>();
        var imdbIds = new HashSet<string>(StringComparer.Ordinal);
        var tvdbIds = new HashSet<int>();
        foreach (var item in items)
        {
            if (!IsHidden(item))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.ImdbId))
            {
                imdbIds.Add(item.ImdbId);
            }

            // SIMKL can give an anime movie the ids of its parent show, so only its IMDb id is trusted.
            if (IsAnimeMovie(item.Type, item.AnimeType))
            {
                continue;
            }

            var mediaType = item.Type == SimklType.Movie ? Movie : Tv;
            if (item.TmdbId > 0)
            {
                tmdbKeys.Add((item.TmdbId, mediaType));
            }

            if (mediaType == Tv && item.TvdbId > 0)
            {
                tvdbIds.Add(item.TvdbId);
            }
        }

        return new SimklWatchedSet(tmdbKeys, imdbIds, tvdbIds);
    }
}
