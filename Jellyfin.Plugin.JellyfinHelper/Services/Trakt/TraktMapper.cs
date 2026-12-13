using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Trakt;

/// <summary>
///     Maps Trakt list items onto the public <see cref="ExternalDiscoveryCandidate"/> shape the discovery
///     scorer consumes. Items without a TMDb id cannot be scored or requested, so they are dropped (the caller
///     logs the count). Genre slugs are intentionally not mapped to TMDb genre ids here: Seerr enrichment fills
///     genres and poster downstream, so GenreIds stays empty and the parental filter relies on the enriched data.
/// </summary>
internal static class TraktMapper
{
    private static readonly string ObservationScope = TitleMetadataCache.SourceDigest(new("trakt", "https://api.trakt.tv", "public-metadata"), null);

    /// <summary>Continues the intentional movie-first order without colliding with ranks spanning dropped rows.</summary>
    /// <param name="candidates">Already mapped preceding source rows.</param>
    /// <returns>The first rank strictly after every surviving preceding rank, or zero for an empty list.</returns>
    internal static int NextRankOffset(IEnumerable<ExternalDiscoveryCandidate> candidates)
        => candidates.Select(candidate => candidate.SourceRank ?? -1).DefaultIfEmpty(-1).Max() + 1;

    /// <summary>
    ///     Maps a list of plain Trakt media items for a known media type, dropping any without a TMDb id.
    /// </summary>
    /// <param name="items">The Trakt media items.</param>
    /// <param name="mediaType">"movie" or "tv".</param>
    /// <param name="dropped">Receives the number of items dropped for a missing TMDb id.</param>
    /// <param name="rankOffset">Base rank for the first item, so a second list (e.g. shows after movies) continues the ordering.</param>
    /// <param name="acquiredAtUtc">Response-body acquisition time, shared with metadata publication.</param>
    /// <returns>The mapped candidates.</returns>
    internal static List<ExternalDiscoveryCandidate> MapMediaItems(
        IEnumerable<TraktMediaItem>? items,
        string mediaType,
        out int dropped,
        int rankOffset = 0,
        DateTime? acquiredAtUtc = null)
    {
        dropped = 0;
        if (items is null)
        {
            return [];
        }

        // The incoming list order is Trakt's own ranking; carry it as SourceRank so a rank-based pipeline
        // can preserve it. The index spans dropped items too, so a drop never shifts a kept item's rank.
        var acquired = acquiredAtUtc ?? DateTime.UtcNow;
        var mapped = items.Select((item, i) => MapOne(item, mediaType, rankOffset + i, acquired)).ToList();
        dropped = mapped.Count(m => m is null);
        return [.. mapped.OfType<ExternalDiscoveryCandidate>()];
    }

    /// <summary>
    ///     Maps a list of trending entries, unwrapping the nested movie/show and dropping any without a TMDb id.
    /// </summary>
    /// <param name="items">The Trakt trending entries.</param>
    /// <param name="mediaType">"movie" or "tv" (selects which nested member to read).</param>
    /// <param name="dropped">Receives the number of items dropped for a missing TMDb id.</param>
    /// <param name="rankOffset">Base rank for the first item, so a second list (e.g. shows after movies) continues the ordering.</param>
    /// <param name="acquiredAtUtc">Response-body acquisition time, shared with metadata publication.</param>
    /// <returns>The mapped candidates.</returns>
    internal static List<ExternalDiscoveryCandidate> MapTrendingItems(
        IEnumerable<TraktTrendingItem>? items,
        string mediaType,
        out int dropped,
        int rankOffset = 0,
        DateTime? acquiredAtUtc = null)
    {
        dropped = 0;
        if (items is null)
        {
            return [];
        }

        var isTv = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase);
        var acquired = acquiredAtUtc ?? DateTime.UtcNow;
        var mapped = items.Select((entry, i) => MapOne(isTv ? entry.Show : entry.Movie, mediaType, rankOffset + i, acquired)).ToList();
        dropped = mapped.Count(m => m is null);
        return [.. mapped.OfType<ExternalDiscoveryCandidate>()];
    }

    private static ExternalDiscoveryCandidate? MapOne(TraktMediaItem? item, string mediaType, int rank, DateTime acquiredAtUtc)
    {
        var tmdbId = item?.Ids?.Tmdb ?? 0;
        if (item is null || tmdbId <= 0)
        {
            return null;
        }

        return new ExternalDiscoveryCandidate
        {
            TmdbId = tmdbId,
            MediaType = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie",
            Title = item.Title,
            Year = SanitizeYear(item.Year),
            Overview = item.Overview,

            // Trakt rating is 0-10 like TMDb's voteAverage, so it carries straight through as the rating
            // signal - clamped so a malformed payload cannot push a negative or >10 value into the scorer.
            VoteAverageValue = item.Rating is { } rating && double.IsFinite(rating) && rating >= 0 ? Math.Clamp(rating, 0d, 10d) : null,
            PopularityValue = null,
            GenreIds = [],
            SourceGenres = item.Genres?.ToArray(),
            SourceGenresFromMetadata = true,
            TitleMetadata = Metadata(item, mediaType, acquiredAtUtc),
            PosterPath = null,
            Adult = false,
            TraktSlug = SanitizeSlug(item.Ids?.Slug),
            SourceRank = rank,
        };
    }

    internal static TitleMetadataSnapshot Metadata(TraktMediaItem item, string mediaType, DateTime acquiredAtUtc)
        => new()
        {
            TmdbId = item.Ids?.Tmdb ?? 0,
            TvdbId = item.Ids?.Tvdb ?? 0,
            ImdbId = TitleProviderIdentity.NormalizeImdb(item.Ids?.Imdb),
            MediaType = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie",
            SourceGenres = item.Genres?.Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
            OriginalLanguage = item.OriginalLanguage,
            ProductionCountries = item.Country is null ? null : [item.Country],
            Overview = item.Overview,
            Source = "trakt",
            Year = SanitizeYear(item.Year),
            CommunityRating = TitleMetadataSnapshot.ProviderRating(item.Rating),
            ObservationScope = ObservationScope,
            FetchedAtUtc = acquiredAtUtc
        };

    // Trakt slugs are lowercase alphanumerics joined by hyphens. Whitelist that shape so a crafted slug
    // (the field is attacker-controllable in test/mocked environments) can never carry path-traversal or
    // scheme-injection bytes into the frontend deep-link that concatenates it.
    private static string? SanitizeSlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var trimmed = slug.Trim();
        foreach (var c in trimmed)
        {
            var isAllowed = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-';
            if (!isAllowed)
            {
                return null;
            }
        }

        return trimmed;
    }

    // A year outside the DateTime-constructible range would later throw ArgumentOutOfRangeException when the
    // discovery scorer builds a release/first-air date from it, and one malformed Trakt item would then sink
    // the whole list. Treat an out-of-range year as absent so the item is still scored, just without a date.
    private static int? SanitizeYear(int? year)
        => year is >= 1 and <= 9999 ? year : null;
}
