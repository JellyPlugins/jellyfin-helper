using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     Read-only SIMKL API access. Failures are reported through <see cref="SimklResult{T}.Outcome"/>; only
///     cancellation by the caller is thrown.
/// </summary>
public interface ISimklApiClient
{
    /// <summary>Reads the last-change timestamps. Call this before any library method.</summary>
    /// <param name="userId">The Jellyfin user, used to keep rate limits per user.</param>
    /// <param name="token">The user's SIMKL access token.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The activities.</returns>
    Task<SimklResult<SimklActivities>> GetActivitiesAsync(Guid userId, string token, CancellationToken ct);

    /// <summary>Reads the full library of one type, optionally one status only.</summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="token">The user's SIMKL access token.</param>
    /// <param name="type">The title type.</param>
    /// <param name="status">The status bucket, or null for all.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The library.</returns>
    Task<SimklResult<SimklLibrary>> GetLibraryAsync(Guid userId, string token, SimklType type, string? status, CancellationToken ct);

    /// <summary>Reads the titles that changed after a saved activities timestamp.</summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="token">The user's SIMKL access token.</param>
    /// <param name="dateFrom">The saved <c>all</c> timestamp, exactly as SIMKL returned it.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The changed titles.</returns>
    Task<SimklResult<SimklLibrary>> GetLibraryChangesAsync(Guid userId, string token, string dateFrom, CancellationToken ct);

    /// <summary>Reads only the ids of every title in the library, to detect removals.</summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="token">The user's SIMKL access token.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The library with ids only.</returns>
    Task<SimklResult<SimklLibrary>> GetLibraryIdsAsync(Guid userId, string token, CancellationToken ct);

    /// <summary>Reads the titles whose rating changed after a saved activities timestamp.</summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="token">The user's SIMKL access token.</param>
    /// <param name="dateFrom">The saved <c>all</c> timestamp, exactly as SIMKL returned it.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The titles; a null rating means the rating was removed.</returns>
    Task<SimklResult<SimklLibrary>> GetRatingChangesAsync(Guid userId, string token, string dateFrom, CancellationToken ct);

    /// <summary>Reads the SIMKL account id behind a token.</summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="token">The user's SIMKL access token.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The account id.</returns>
    Task<SimklResult<long>> GetAccountIdAsync(Guid userId, string token, CancellationToken ct);

    /// <summary>Reads a title's public detail record.</summary>
    /// <param name="type">The title type.</param>
    /// <param name="simklId">The positive SIMKL id.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The detail record.</returns>
    Task<SimklResult<SimklDetail>> GetDetailAsync(SimklType type, long simklId, CancellationToken ct);

    /// <summary>Reads the public weekly trending file of one type.</summary>
    /// <param name="type">The title type.</param>
    /// <param name="etag">The ETag of the cached copy, or null.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The trending titles, or <see cref="SimklOutcome.NotModified"/>.</returns>
    Task<SimklResult<IReadOnlyList<SimklTrendingItem>>> GetTrendingAsync(SimklType type, string? etag, CancellationToken ct);
}
