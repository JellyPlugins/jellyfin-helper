using System;
using System.Collections.Generic;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

/// <summary>Independent positive title evidence shared by genres, people and production-company preferences.</summary>
internal static class TitleInterestEvidence
{
    internal static IEnumerable<Title> Create(UserWatchProfile profile, DateTime referenceTimeUtc, bool includePartialPlayback = false)
    {
        var reference = DateTimeNormalization.ToUtc(referenceTimeUtc);
        // Capacity only, never a history limit; typed grouping needs no new
        // cryptographic observation IDs or persisted identity bindings.
        var titles = new Dictionary<TitleKey, Accumulation>(Math.Min(profile.WatchedItems.Count, 32));
        foreach (var row in profile.WatchedItems)
        {
            if (Key(row) is not { } key)
            {
                continue;
            }

            if (!titles.TryGetValue(key, out var title))
            {
                title = new Accumulation();
                titles.Add(key, title);
            }

            Accumulate(title, row, reference, includePartialPlayback);
        }

        foreach (var title in titles.Values)
        {
            if (title.ProjectPositiveTitle() is { } positive)
            {
                yield return positive;
            }
        }
    }

    private static void Accumulate(Accumulation title, WatchedItemInfo row, DateTime reference, bool includePartialPlayback)
    {
        if (row.UserRating is > 0 && double.IsFinite(row.UserRating.Value))
        {
            title.RatingTotal += Math.Clamp(row.UserRating.Value, 0, 10);
            title.RatingCount++;
        }

        var playback = row.Played || (includePartialPlayback && PreferenceBuilder.IsEligibleForPreferenceWeighting(row) && row.HasPlaybackActivity());
        var positive = row.IsFavorite || (row.UserRating is > 5 && double.IsFinite(row.UserRating.Value))
            || (playback && (!row.LastPlayedDate.HasValue || DateTimeNormalization.ToUtc(row.LastPlayedDate.Value) <= reference));
        if (positive)
        {
            if (title.FirstPositiveRow is null)
            {
                title.FirstPositiveRow = row;
            }
            else
            {
                (title.PositiveRows ??= [title.FirstPositiveRow]).Add(row);
            }

            title.Weight = Math.Max(title.Weight, PreferenceBuilder.ComputeCreditRowWeight(row, reference));
        }
    }

    private static TitleKey? Key(WatchedItemInfo row)
    {
        var parent = row.SeriesId.GetValueOrDefault();
        var series = parent != Guid.Empty || string.Equals(row.ItemType, "Series", StringComparison.OrdinalIgnoreCase);
        var item = parent != Guid.Empty ? parent : row.ItemId;
        var provider = parent != Guid.Empty ? row.SeriesTmdbId : row.TmdbId;
        if (parent == Guid.Empty && string.Equals(row.ItemType, "Episode", StringComparison.OrdinalIgnoreCase))
        {
            return item == Guid.Empty ? null : new TitleKey(item, 0, false, true);
        }

        if (provider > 0)
        {
            return new TitleKey(Guid.Empty, provider, series, false);
        }

        return item != Guid.Empty ? new TitleKey(item, 0, false, false) : null;
    }

    internal readonly record struct Title(IReadOnlyList<WatchedItemInfo> Rows, double Weight);

    private readonly record struct TitleKey(Guid ItemId, int ProviderId, bool IsSeries, bool Orphan);

    private sealed class Accumulation
    {
        internal List<WatchedItemInfo>? PositiveRows { get; set; }
        internal WatchedItemInfo? FirstPositiveRow { get; set; }
        internal double Weight { get; set; }
        internal double RatingTotal { get; set; }
        internal int RatingCount { get; set; }

        internal Title? ProjectPositiveTitle()
        {
            var rating = RatingCount > 0 ? RatingTotal / RatingCount : (double?)null;
            if (rating is <= 5 || FirstPositiveRow is not { } first)
            {
                return null;
            }

            // Current explicit opinions are not backdated to the last playback.
            // Historical profiles already exclude untimestamped later edits.
            var weight = Weight + (rating.HasValue ? (rating.Value - 5) / 5 : 0);
            return double.IsFinite(weight) && weight > 0 ? new Title(PositiveRows?.ToArray() ?? [first], weight) : null;
        }
    }
}
