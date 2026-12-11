using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;

/// <summary>Reconstructs conservative history inputs without borrowing the target's outcome or later activity.</summary>
internal static class TrainingHistory
{
    /// <summary>Builds a detached profile from dated activity strictly before the prediction time.</summary>
    /// <param name="source">The current watch profile.</param>
    /// <param name="beforeUtc">The prediction-time cutoff.</param>
    /// <param name="excludedIds">The target and its episode ids, when known.</param>
    /// <returns>A historical profile; undated activity cannot establish past preferences.</returns>
    internal static UserWatchProfile Before(UserWatchProfile source, DateTime beforeUtc, IReadOnlySet<Guid>? excludedIds = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        excludedIds = ExpandTargetExclusions(source, excludedIds);
        var cutoff = DateTimeNormalization.ToUtc(beforeUtc);
        var rows = source.WatchedItems.Where(w => w.LastPlayedDate.HasValue
            && DateTimeNormalization.ToUtc(w.LastPlayedDate.Value) < cutoff
            && w.HasPlaybackActivity()
            && (excludedIds is null || !excludedIds.Contains(w.ItemId)))
            .Select(w => CopyHistoricalPlayback(w, cutoff)).ToList();
        return BuildProfile(source, rows, cutoff);
    }

    /// <summary>Filters already detached playback rows owned exclusively by a training build, without cloning every prefix again.</summary>
    /// <param name="source">The build-owned sanitized playback snapshot.</param>
    /// <param name="cutoff">The normalized exclusive prediction cutoff.</param>
    /// <param name="excludedIds">Target memberships to exclude from this profile only.</param>
    /// <param name="recordedTags">Optional original prediction tag inputs with independently recorded frame times.</param>
    /// <returns>A profile reusing immutable build-owned rows.</returns>
    internal static UserWatchProfile BeforePlaybackSnapshot(UserWatchProfile source, DateTime cutoff, IReadOnlySet<Guid>? excludedIds = null, IReadOnlyDictionary<Guid, (DateTime CapturedAtUtc, IReadOnlyList<string> Tags)>? recordedTags = null)
    {
        excludedIds = ExpandTargetExclusions(source, excludedIds);
        var rows = source.WatchedItems.Where(row => row.LastPlayedDate < cutoff && (excludedIds is null || !excludedIds.Contains(row.ItemId)))
            .Select(row => row.AtMetadataCutoff(cutoff)).ToList();
        if (recordedTags is { Count: > 0 })
        {
            for (var index = 0; index < rows.Count; index++)
            {
                rows[index] = WithRecordedTags(rows[index], recordedTags, cutoff);
            }
        }

        return BuildProfile(source, rows, cutoff);
    }

    private static WatchedItemInfo CopyHistoricalPlayback(WatchedItemInfo row, DateTime cutoff)
    {
        var copy = row.CopyPlaybackHistory().AtMetadataCutoff(cutoff);
        // Playback dates cannot date later native tag edits; provider keywords retain their own cutoff.
        copy.Tags = [];
        copy.OwnTags = [];
        copy.SeriesTags = [];
        return copy;
    }

    private static WatchedItemInfo WithRecordedTags(WatchedItemInfo row, IReadOnlyDictionary<Guid, (DateTime CapturedAtUtc, IReadOnlyList<string> Tags)> recorded, DateTime cutoff)
    {
        var own = RecordedTagValues(recorded, row.ItemId, cutoff);
        var parent = row.SeriesId is { } series ? RecordedTagValues(recorded, series, cutoff) : null;
        if (own is null && parent is null)
        {
            return row;
        }

        var copy = row.CopyPlaybackHistory();
        copy.OwnTags = own ?? [];
        copy.SeriesTags = parent ?? [];
        copy.Tags = (own ?? []).Concat(parent ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return copy;
    }

    private static IReadOnlyList<string>? RecordedTagValues(IReadOnlyDictionary<Guid, (DateTime CapturedAtUtc, IReadOnlyList<string> Tags)> recorded, Guid item, DateTime cutoff)
    {
        if (recorded.TryGetValue(item, out var capture) && capture.CapturedAtUtc.Kind == DateTimeKind.Utc
            && capture.CapturedAtUtc > DateTime.UnixEpoch && capture.CapturedAtUtc <= cutoff)
        {
            return capture.Tags;
        }

        return null;
    }

    /// <summary>Selects original per-user tag frames without dating current native metadata.</summary>
    /// <param name="recorded">Original server-owned prediction frames grouped by user.</param>
    /// <param name="user">The history owner.</param>
    /// <param name="cutoff">The original prediction boundary.</param>
    /// <returns>The latest qualifying capture per physical item, including known empty tags.</returns>
    internal static Dictionary<Guid, (DateTime CapturedAtUtc, IReadOnlyList<string> Tags)> OriginalTagCaptures(
        IReadOnlyDictionary<Guid, (Guid ItemId, DateTime CapturedAtUtc, IReadOnlyList<string> Tags)[]>? recorded, Guid user, DateTime cutoff)
    {
        var result = new Dictionary<Guid, (DateTime CapturedAtUtc, IReadOnlyList<string> Tags)>();
        if (recorded is null || !recorded.TryGetValue(user, out var captures))
        {
            return result;
        }

        foreach (var capture in captures)
        {
            if (capture.ItemId == Guid.Empty || capture.CapturedAtUtc.Kind != DateTimeKind.Utc
                || capture.CapturedAtUtc <= DateTime.UnixEpoch || capture.CapturedAtUtc > cutoff || capture.Tags is null)
            {
                continue;
            }

            if (!result.TryGetValue(capture.ItemId, out var previous) || capture.CapturedAtUtc > previous.CapturedAtUtc)
            {
                result[capture.ItemId] = (capture.CapturedAtUtc, capture.Tags);
            }
        }

        return result;
    }

    /// <summary>Excludes known typed titles across physical copies without merging unknown provider identities.</summary>
    /// <param name="source">The complete target user's rows.</param>
    /// <param name="excluded">Original target physical memberships.</param>
    /// <param name="targetTitles">Additional typed targets captured by an original recommendation.</param>
    /// <param name="providerIds">Optional current build's canonical identity lookup.</param>
    /// <returns>Target memberships, their known typed copies and episode parents.</returns>
    internal static IReadOnlySet<Guid>? ExpandTargetExclusions(UserWatchProfile source, IReadOnlySet<Guid>? excluded, IReadOnlySet<(int Id, bool Series)>? targetTitles = null, IReadOnlyDictionary<Guid, int>? providerIds = null)
    {
        if (excluded is null || excluded.Count == 0)
        {
            return excluded;
        }

        // Unknown-only histories cannot have canonical copies; avoid allocating filter pipelines for every organic prefix.
        if (targetTitles is not { Count: > 0 } && providerIds is not { Count: > 0 }
            && !source.WatchedItems.Any(static row => row.TmdbId > 0 || row.SeriesTmdbId > 0))
        {
            return excluded;
        }

        var titles = CollectExcludedTitles(source, excluded, targetTitles, providerIds);
        if (titles is null)
        {
            return excluded;
        }

        var expanded = excluded.ToHashSet();
        foreach (var row in source.WatchedItems)
        {
            if (!titles.Contains(ResolvedTitle(row, providerIds)))
            {
                continue;
            }

            expanded.Add(row.ItemId);
            if (row.SeriesId is { } parent && parent != Guid.Empty)
            {
                expanded.Add(parent);
            }
        }

        return expanded;
    }

    private static HashSet<(int Id, bool Series)>? CollectExcludedTitles(UserWatchProfile source, IReadOnlySet<Guid> excluded, IReadOnlySet<(int Id, bool Series)>? targetTitles, IReadOnlyDictionary<Guid, int>? providerIds)
    {
        HashSet<(int Id, bool Series)>? titles = null;
        foreach (var title in targetTitles?.Where(title => title.Id > 0) ?? Enumerable.Empty<(int Id, bool Series)>())
        {
            (titles ??= []).Add(title);
        }

        foreach (var title in source.WatchedItems
            .Where(row => excluded.Contains(row.ItemId) || (row.SeriesId is { } parent && excluded.Contains(parent)))
            .Select(row => ResolvedTitle(row, providerIds)).Where(title => title.Id > 0))
        {
            (titles ??= []).Add(title);
        }

        return titles;
    }

    private static (int Id, bool Series) ResolvedTitle(WatchedItemInfo row, IReadOnlyDictionary<Guid, int>? providerIds)
    {
        var title = TypedTitle(row);
        if (string.Equals(row.ItemType, "Episode", StringComparison.OrdinalIgnoreCase) && row.SeriesId.GetValueOrDefault() == Guid.Empty)
        {
            // An orphan's own provider ID identifies the episode, not a TV title.
            return title;
        }

        var physical = row.SeriesId.GetValueOrDefault() != Guid.Empty ? row.SeriesId!.Value : row.ItemId;
        return (providerIds?.GetValueOrDefault(physical, title.Id) ?? title.Id, title.Series);
    }

    private static (int Id, bool Series) TypedTitle(WatchedItemInfo row)
    {
        var episode = row.SeriesId.GetValueOrDefault() != Guid.Empty || string.Equals(row.ItemType, "Episode", StringComparison.OrdinalIgnoreCase);
        return (episode ? row.SeriesTmdbId : row.TmdbId, episode || string.Equals(row.ItemType, "Series", StringComparison.OrdinalIgnoreCase));
    }

    private static UserWatchProfile BuildProfile(UserWatchProfile source, List<WatchedItemInfo> rows, DateTime cutoff)
    {
        var profile = new UserWatchProfile
        {
            UserId = source.UserId,
            UserName = source.UserName,
            MaxParentalRating = source.MaxParentalRating,
            AccessibleItemIds = source.AccessibleItemIds,
            CreditMetadataCutoffUtc = cutoff,
            WatchedItems = new Collection<WatchedItemInfo>(rows),
            LastActivityDate = rows.Select(w => w.LastPlayedDate).Max()
        };
        foreach (var title in rows.Where(row => row.Credits is not null || row.SeriesCredits is not null)
            .GroupBy(row => row.SeriesId.GetValueOrDefault() != Guid.Empty ? row.SeriesId!.Value : row.ItemId))
        {
            foreach (var person in title.SelectMany(row => CreditPreferenceProfile.Resolve(row)?.People() ?? [])
                .Select(person => person.Name).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                profile.PeopleProfile[person] = profile.PeopleProfile.GetValueOrDefault(person) + 1;
            }
        }

        foreach (var row in rows)
        {
            PlaybackLanguageEvidence.Accumulate(profile, row);
        }

        // Neither aggregate counters nor current favorite/rating edits have event timestamps.
        // Only recorded prediction snapshots can preserve those preferences faithfully.
        return profile;
    }
}
