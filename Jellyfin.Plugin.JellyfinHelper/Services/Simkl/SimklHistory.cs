using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

#pragma warning disable SA1402, SA1649 // Justification: the saved history and its rows are read together.

/// <summary>Keeps each user's SIMKL history.</summary>
public interface ISimklHistoryStore
{
    /// <summary>Gets a user's saved history.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <returns>The history, or null when there is none or it cannot be read.</returns>
    SimklHistory? Get(Guid userId);

    /// <summary>Gets a user's saved history, telling "none" apart from "cannot be read right now".</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="history">The history, or null when there is none. A corrupt file counts as none.</param>
    /// <returns><see langword="false"/> when the file cannot be read right now; trying again later may work.</returns>
    bool TryGet(Guid userId, out SimklHistory? history);

    /// <summary>Saves a user's history.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="history">The history.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the history is on disk.</returns>
    System.Threading.Tasks.Task SaveAsync(Guid userId, SimklHistory history, System.Threading.CancellationToken ct);

    /// <summary>Deletes a user's history.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    void Delete(Guid userId);
}

/// <summary>One title of a user's saved SIMKL history. A missing id is 0 or null.</summary>
/// <param name="SimklId">The SIMKL id.</param>
/// <param name="Type">The title type.</param>
/// <param name="AnimeType">The anime format (tv, movie, ...), for anime only.</param>
/// <param name="Status">The watchlist status.</param>
/// <param name="Rating">The user's 1 to 10 rating.</param>
/// <param name="LastWatchedAtUtc">When the title was last watched.</param>
/// <param name="TmdbId">The TMDb id.</param>
/// <param name="TvdbId">The TVDB id.</param>
/// <param name="ImdbId">The IMDb id.</param>
/// <param name="IdsResolved">Whether missing ids have already been looked up.</param>
public sealed record SimklHistoryItem(
    long SimklId,
    SimklType Type,
    string? AnimeType,
    string Status,
    int? Rating,
    DateTime? LastWatchedAtUtc,
    int TmdbId,
    int TvdbId,
    string? ImdbId,
    bool IdsResolved);

/// <summary>A user's saved SIMKL history.</summary>
/// <param name="Version">The file format version.</param>
/// <param name="AccountId">The SIMKL account the history belongs to.</param>
/// <param name="TokenFingerprint">The SHA-256 hex of the token used last, never the token itself.</param>
/// <param name="ActivitiesJson">The last activities response.</param>
/// <param name="LastCheckedAtUtc">When SIMKL was last checked.</param>
/// <param name="RetryAfterUtc">Not to be checked again before this time.</param>
/// <param name="LoginMissingSinceUtc">Since when the official plugin has had no token.</param>
/// <param name="Revision">Increases whenever <paramref name="Items"/> changes.</param>
/// <param name="Items">The titles.</param>
public sealed record SimklHistory(
    int Version,
    long AccountId,
    string TokenFingerprint,
    string ActivitiesJson,
    DateTime LastCheckedAtUtc,
    DateTime? RetryAfterUtc,
    DateTime? LoginMissingSinceUtc,
    long Revision,
    IReadOnlyList<SimklHistoryItem> Items)
{
    /// <summary>The file format written and read by this version.</summary>
    public const int CurrentVersion = 1;
}
#pragma warning restore SA1402, SA1649
