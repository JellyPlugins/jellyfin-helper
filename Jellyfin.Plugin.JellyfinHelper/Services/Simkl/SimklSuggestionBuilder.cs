using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>Puts suggested titles in order.</summary>
internal static class SimklSuggestionBuilder
{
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
}
