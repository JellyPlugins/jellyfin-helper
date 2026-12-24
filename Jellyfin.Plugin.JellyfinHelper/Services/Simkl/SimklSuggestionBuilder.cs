using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>Picks the watched titles that suggestions are based on, and orders what SIMKL suggests for them.</summary>
internal static class SimklSuggestionBuilder
{
    private const int MaximumSeeds = 20;

    /// <summary>The lowest rating of a liked title, and the rating assumed for a finished title without one.</summary>
    private const int LikedRating = 7;

    private const double HighestRating = 10;

    /// <summary>A seed loses half its weight in this many days. Also the age assumed when the date is unknown.</summary>
    private const double HalfLifeDays = 365;

    /// <summary>The place in a seed's list at which a suggestion counts half as much as in first place.</summary>
    private const double HalfWeightPlace = 10;

    /// <summary>Picks the liked titles to look up, best first.</summary>
    /// <param name="items">The user's history.</param>
    /// <returns>At most twenty titles.</returns>
    internal static IReadOnlyList<SimklHistoryItem> PickSeeds(IReadOnlyList<SimklHistoryItem> items)
        => items.Where(IsLiked)
            .OrderByDescending(item => item.Rating ?? LikedRating)
            .ThenByDescending(item => item.LastWatchedAtUtc)
            .ThenBy(item => item.SimklId)
            .Take(MaximumSeeds)
            .ToArray();

    /// <summary>Merges the suggestions of all seeds into one list, best first.</summary>
    /// <param name="input">Each seed with its suggestions in SIMKL's order.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>Every suggested title once.</returns>
    internal static IReadOnlyList<SimklRecommendation> Rank(
        IReadOnlyList<(SimklHistoryItem Seed, IReadOnlyList<SimklRecommendation> Suggestions)> input,
        DateTime nowUtc)
    {
        var scored = new Dictionary<long, (SimklRecommendation Title, double Score)>();
        foreach (var (seed, suggestions) in input)
        {
            var weight = Weight(seed, nowUtc);
            var seen = new HashSet<long>();
            for (var index = 0; index < suggestions.Count; index++)
            {
                var title = suggestions[index];
                var id = title.Media.Ids.Simkl;
                if (seen.Add(id))
                {
                    var score = weight / (1 + (index / HalfWeightPlace));
                    scored[id] = scored.TryGetValue(id, out var known) ? (known.Title, known.Score + score) : (title, score);
                }
            }
        }

        return [.. scored.OrderByDescending(entry => entry.Value.Score).ThenBy(entry => entry.Key).Select(entry => entry.Value.Title)];
    }

    /// <summary>Takes one item from each list in turn, skipping lists that have run out.</summary>
    /// <typeparam name="T">The item type.</typeparam>
    /// <param name="lists">The lists.</param>
    /// <returns>All items.</returns>
    internal static List<T> Interleave<T>(params IReadOnlyList<T>[] lists)
    {
        var total = lists.Sum(list => list.Count);
        var result = new List<T>(total);
        for (var index = 0; result.Count < total; index++)
        {
            var place = index;
            result.AddRange(lists.Where(list => place < list.Count).Select(list => list[place]));
        }

        return result;
    }

    private static bool IsLiked(SimklHistoryItem item)
        => item.Status is not ("dropped" or "notinteresting" or "plantowatch")
            && (item.Rating is { } rating ? rating >= LikedRating : item.Status == "completed");

    private static double Weight(SimklHistoryItem seed, DateTime nowUtc)
    {
        var days = seed.LastWatchedAtUtc is { } watched ? Math.Max(0, (nowUtc - watched).TotalDays) : HalfLifeDays;
        return (seed.Rating ?? LikedRating) / HighestRating * Math.Pow(0.5, days / HalfLifeDays);
    }
}
