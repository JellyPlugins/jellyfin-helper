using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     Builds the "SIMKL for you" and "SIMKL trending" lists. Both contain only titles the user can still be
///     offered and are scored through the shared discovery pipeline.
/// </summary>
public interface ISimklDiscoveryService
{
    /// <summary>
    ///     Gets titles similar to what the user finished or rated highly on SIMKL. A slow build goes on in the
    ///     background after the call has returned.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>
    ///     The list; null when SIMKL is off, the user has no history or nothing can be suggested. With
    ///     <see cref="DiscoveryResult.RefreshDeferred"/> set, it is an earlier list, or empty, because the current
    ///     one is not available yet.
    /// </returns>
    Task<DiscoveryResult?> GetPersonalAsync(Guid userId, CancellationToken ct);

    /// <summary>Gets this week's trending movies, shows and anime that the user can still be offered.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The list, with the same meaning as for <see cref="GetPersonalAsync"/>.</returns>
    Task<DiscoveryResult?> GetTrendingAsync(Guid userId, CancellationToken ct);

    /// <summary>
    ///     Asks SIMKL's public files for a newer trending list. Never touches a user's account or history, so a
    ///     scheduled task may call it.
    /// </summary>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>A task that completes when the list is up to date or could not be updated.</returns>
    Task RefreshTrendingAsync(CancellationToken ct);
}
