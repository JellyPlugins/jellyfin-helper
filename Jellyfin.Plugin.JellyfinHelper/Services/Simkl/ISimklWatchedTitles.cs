using System;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>What each user has watched according to SIMKL, for hiding it from Discovery.</summary>
public interface ISimklWatchedTitles
{
    /// <summary>Gets the titles to hide from a user. Never calls SIMKL.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <returns>The titles; empty when SIMKL is off or there is no usable history.</returns>
    SimklWatchedSet Get(Guid userId);
}
