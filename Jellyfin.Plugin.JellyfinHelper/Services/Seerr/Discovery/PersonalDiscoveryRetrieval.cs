using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>Title-balanced personal retrieval and a bounded detail frontier independent of broad genre dominance.</summary>
internal static class PersonalDiscoveryRetrieval
{
    /// <summary>Chooses one positively evidenced provider title per media type, without counting every episode as a vote.</summary>
    /// <param name="profile">Only the current user's own history.</param>
    /// <param name="referenceTimeUtc">Optional captured serving clock, independent of historical metadata cutoffs.</param>
    /// <returns>At most one movie/TV theme seed and two independently supported content-family seeds.</returns>
    internal static IReadOnlyDictionary<string, int> Seeds(UserWatchProfile profile, DateTime? referenceTimeUtc = null)
    {
        var sourceCache = new ContentFitProfile.SourceCache();
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var titles = OrderedSeedTitles(profile, referenceTimeUtc).ToArray();
        foreach (var title in titles)
        {
            if (result.ContainsKey(title.Type))
            {
                continue;
            }

            if (!HasIndependentTheme(profile, title.Rows, sourceCache, referenceTimeUtc))
            {
                continue;
            }

            result.Add(title.Type, title.Id);
            if (result.Count == 2)
            {
                break; // No repeated profile construction for media types whose seed is already settled.
            }
        }

        foreach (var seed in FamilySeeds(titles, result).Take(2))
        {
            result[seed.Key] = seed.Id;
        }

        return result;
    }

    private static IEnumerable<(string Key, string Type, int Id)> FamilySeeds((string Type, int Id, WatchedItemInfo[] Rows)[] titles, Dictionary<string, int> represented)
    {
        return titles.Select(title => (Title: title, Family: Family(title.Rows)))
            .Where(item => item.Family is not null)
            .GroupBy(item => (item.Title.Type, item.Family))
            // Multiple episodes/copies already share one provider title above. Two independently
            // consumed titles support a retrieval lane; this is never an age or selection permit.
            .Where(group => group.Count() >= 2)
            .Select(group => (Key: group.Key.Type + ":" + group.Key.Family, Type: group.Key.Type,
                Id: group.Where(item => !represented.Any(pair => pair.Value == item.Title.Id
                    && (pair.Key == item.Title.Type || pair.Key.StartsWith(item.Title.Type + ":", StringComparison.Ordinal))))
                    .Select(item => item.Title.Id).FirstOrDefault()))
            .Where(seed => seed.Id > 0);
    }

    private static string? Family(WatchedItemInfo[] rows)
    {
        var genres = rows.SelectMany(row => row.Genres);
        var tags = rows.SelectMany(row => HasSeriesParent(row) ? row.SeriesTags ?? row.Tags : row.OwnTags ?? row.Tags);
        var metadata = rows.Select(row => row.TitleMetadata).OfType<TitleMetadataSnapshot>().OrderByDescending(item => item.FetchedAtUtc).FirstOrDefault();
        var descriptor = ContentDescriptor.Create(genres, tags, metadata);
        return descriptor.Representation ?? descriptor.ProbableRepresentation ?? descriptor.Narrative;
    }

    private static IEnumerable<(string Type, int Id, WatchedItemInfo[] Rows)> OrderedSeedTitles(UserWatchProfile profile, DateTime? referenceTimeUtc)
        => profile.WatchedItems.Where(row => row.HasMeaningfulInteraction())
            .Where(row => !referenceTimeUtc.HasValue || !row.LastPlayedDate.HasValue || row.LastPlayedDate.Value <= referenceTimeUtc.Value || row.IsFavorite || HasPositiveRating(row))
            .Select(row => (Row: row, Type: MediaType(row), Id: HasSeriesParent(row) ? row.SeriesTmdbId : row.TmdbId))
            .Where(item => item.Type is not null && item.Id > 0)
            .GroupBy(item => (Type: item.Type!, item.Id))
            .Select(group => new
            {
                group.Key,
                Rows = group.Select(item => item.Row).ToArray(),
                Favorite = group.Any(item => item.Row.IsFavorite),
                Playback = PlaybackEvidence(group.Select(item => item.Row), referenceTimeUtc)
            })
            .Where(title => HasPositiveSeedEvidence(title.Rows, title.Playback.Count)
                && title.Rows.Where(row => row.UserRating is > 0 && double.IsFinite(row.UserRating.Value))
                    .Select(row => row.UserRating!.Value).DefaultIfEmpty(10).Average() > 5)
            .OrderByDescending(title => title.Favorite).ThenByDescending(title => title.Playback.LastPlay).ThenBy(title => title.Key.Type, StringComparer.Ordinal).ThenBy(title => title.Key.Id)
            .Select(title => (title.Key.Type, title.Key.Id, title.Rows));

    private static (int Count, DateTime? LastPlay) PlaybackEvidence(IEnumerable<WatchedItemInfo> rows, DateTime? referenceTimeUtc)
    {
        // Explicit preferences remain useful without making their dates or copies evidence of playback.
        var eligible = rows.Where(row => row.HasPlaybackActivity()
            && (!referenceTimeUtc.HasValue || (row.LastPlayedDate is { } date && date <= referenceTimeUtc.Value))).ToArray();
        return (eligible.Count(row => row.Played), eligible.Max(row => row.LastPlayedDate));
    }

    private static bool HasPositiveSeedEvidence(WatchedItemInfo[] rows, int playbackCount)
        => playbackCount > 0 || rows.Any(row => row.IsFavorite || HasPositiveRating(row) || (row.Played && !row.LastPlayedDate.HasValue));

    private static bool HasIndependentTheme(UserWatchProfile profile, WatchedItemInfo[] rows, ContentFitProfile.SourceCache sourceCache, DateTime? referenceTimeUtc)
    {
        var excluded = new HashSet<Guid>();
        foreach (var row in rows)
        {
            excluded.Add(row.ItemId);
            if (row.SeriesId is { } parent && parent != Guid.Empty)
            {
                excluded.Add(parent);
            }
        }

        // Share only metadata normalization; each prospective seed excludes all of its own copies/episodes.
        var content = ContentFitProfile.Create(profile, excluded: excluded, sourceCache: sourceCache, referenceTimeUtc: referenceTimeUtc);
        return rows.Any(row => content.ScoreTags(HasSeriesParent(row) ? row.SeriesTags ?? row.Tags : row.OwnTags ?? row.Tags) > 0);
    }

    private static bool HasSeriesParent(WatchedItemInfo row) => row.SeriesId is { } parent && parent != Guid.Empty;

    private static bool HasPositiveRating(WatchedItemInfo row) => row.UserRating is > 5 && double.IsFinite(row.UserRating.Value);

    private static string? MediaType(WatchedItemInfo row)
    {
        if ((row.SeriesId is { } series && series != Guid.Empty) || string.Equals(row.ItemType, "Series", StringComparison.OrdinalIgnoreCase))
        {
            return "tv";
        }

        return string.Equals(row.ItemType, "Movie", StringComparison.OrdinalIgnoreCase) ? "movie" : null;
    }

    /// <summary>Reserves half the request slots for high pre-scores and shares the rest across seed/type/genre lanes.</summary>
    /// <param name="ordered">Already age-eligible own-source candidates in descending pre-score order, never Trakt candidates.</param>
    /// <param name="budget">Existing maximum detail-request count.</param>
    /// <returns>Unattempted candidates only; cached and failed requests do not waste optional slots.</returns>
    internal static List<TmdbDiscoverItem> DetailFrontier(IEnumerable<TmdbDiscoverItem> ordered, int budget)
    {
        var pending = ordered.Where(item => !item.MetadataFetchAttempted).ToList();
        var result = pending.Take((budget + 1) / 2).ToList();
        var headCount = result.Count;
        var lanes = pending.Skip(result.Count).GroupBy(item => item.PersonalSeedKey is { } seed
                ? "seed:" + seed
                : item.MediaType + ":genre:" + item.GenreIds.Order().FirstOrDefault())
            .OrderBy(group => group.Key.StartsWith("seed:", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new Queue<TmdbDiscoverItem>(group)).ToArray();
        FillLanes(result, lanes, budget);
        if (lanes.Length <= 1 && !result.Any(item => item.PersonalSeedKey is not null))
        {
            return result;
        }

        // Dispatch fair lanes early too: three slow top-score requests must not starve a personal lane for the entire deadline.
        var scheduled = new List<TmdbDiscoverItem>(result.Count);
        for (var index = 0; index < headCount; index++)
        {
            scheduled.Add(result[index]);
            if (headCount + index < result.Count)
            {
                scheduled.Add(result[headCount + index]);
            }
        }

        return scheduled;
    }

    private static void FillLanes(List<TmdbDiscoverItem> result, Queue<TmdbDiscoverItem>[] lanes, int budget)
    {
        while (result.Count < budget)
        {
            var added = false;
            foreach (var lane in lanes)
            {
                if (result.Count == budget)
                {
                    break;
                }

                if (lane.TryDequeue(out var candidate))
                {
                    result.Add(candidate);
                    added = true;
                }
            }

            if (!added)
            {
                break;
            }
        }
    }
}
