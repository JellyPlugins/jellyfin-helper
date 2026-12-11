using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

/// <summary>
///     Collects watch history and user profiles from Jellyfin's user data.
/// </summary>
public interface IWatchHistoryService
{
    /// <summary>
    ///     Builds a watch profile for a specific user. Disabled users are treated as if they do not exist.
    /// </summary>
    /// <param name="userId">The Jellyfin user ID.</param>
    /// <returns>The user's watch profile, or null if the user was not found or is disabled.</returns>
    UserWatchProfile? GetUserWatchProfile(Guid userId);

    /// <summary>Reads current account availability and parental policy without building a media history.</summary>
    /// <param name="userId">The authenticated user.</param>
    /// <returns>Whether the account is available and its current Jellyfin rating limit.</returns>
    (bool Available, int? MaximumRating) GetUserParentalPolicy(Guid userId)
    {
        var profile = GetUserWatchProfile(userId);
        return (profile is not null, profile?.MaxParentalRating);
    }

    /// <summary>Reads the current user's permitted physical media identities without granting access from an administrative snapshot.</summary>
    /// <param name="userId">The authenticated owner.</param>
    /// <returns>Current permitted identities, or null when current access cannot be observed.</returns>
    IReadOnlySet<Guid>? GetCurrentAccessibleItemIds(Guid userId) => GetUserWatchProfile(userId)?.AccessibleItemIds;

    /// <summary>Reads a current media-mix aggregate without rebuilding a watch profile; unavailable or invalidated evidence stays neutral.</summary>
    /// <param name="userId">The authenticated owner.</param>
    /// <returns>A current bounded series-share target, or null until current evidence is available.</returns>
    double? GetCurrentMediaTarget(Guid userId) => null;

    /// <summary>
    ///     Builds watch profiles for all enabled Jellyfin users. Disabled users are skipped.
    /// </summary>
    /// <returns>A list of watch profiles, one per enabled user.</returns>
    Collection<UserWatchProfile> GetAllUserWatchProfiles();

    /// <summary>
    ///     Returns the ids of every enabled Jellyfin user, straight from the user manager without building a
    ///     profile. Reconciliation against the live user set must use this rather than the ids of
    ///     <see cref="GetAllUserWatchProfiles"/>: profile building can throw for an individual user and is
    ///     skipped, so a live user could be absent from that collection and be mistaken for a removed one.
    ///     Disabled users are excluded so their per-user models are pruned as orphans.
    /// </summary>
    /// <returns>The ids of all current enabled users.</returns>
    IReadOnlyCollection<Guid> GetAllUserIds();

    /// <summary>
    ///     Builds the library-wide per-series playable-episode count map (seriesId -> totalEpisodeCount).
    /// </summary>
    /// <returns>
    ///     A map of series ID to playable-episode count. Only series with at least one playable
    ///     episode appear; callers must treat a missing key as "no progression signal available".
    /// </returns>
    IReadOnlyDictionary<Guid, int> GetSeriesEpisodeCounts();

    /// <summary>Captures a durable completion sequence before a request; unknown or rolled-back clocks fail closed.</summary>
    /// <param name="userId">The authenticated owning user.</param>
    /// <returns>The durable source watermark, or null when unavailable.</returns>
    (Guid Epoch, long Sequence)? CaptureCompletionBaseline(Guid userId) => null;

    /// <summary>Reads an already-durable request-time watermark without I/O or lock waits; unknown sources remain unknown. Account eligibility is checked independently by the caller.</summary>
    /// <param name="userId">The authenticated request owner.</param>
    /// <param name="acquiredAtUtc">The original caller acquisition instant, not a queued writer's clock.</param>
    /// <returns>The source watermark published no later than acquisition, otherwise null.</returns>
    (Guid Epoch, long Sequence)? GetPublishedCompletionBaseline(Guid userId, DateTime acquiredAtUtc) => null;

    /// <summary>Reads the currently healthy completion source without advancing a request-time watermark.</summary>
    /// <returns>The current source epoch, or null while chronology is unavailable.</returns>
    Guid? GetCompletionSourceEpoch() => null;
}
