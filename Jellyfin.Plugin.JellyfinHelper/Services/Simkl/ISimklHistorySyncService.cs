using System;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

#pragma warning disable SA1649 // Justification: the state is only meaningful together with the service that reports it.

/// <summary>What SIMKL can currently offer a user.</summary>
public enum SimklUserState
{
    /// <summary>The user has not linked SIMKL.</summary>
    NotLinked,

    /// <summary>The user has to sign in again in the official SIMKL plugin.</summary>
    SignInAgain,

    /// <summary>The history has not been read yet and is about to be, or is being read, or its missing ids are being looked up for the first time.</summary>
    Importing,

    /// <summary>A saved history can be used.</summary>
    Ready,

    /// <summary>There is no history and it cannot be read right now.</summary>
    Unavailable,
}

/// <summary>Keeps the saved SIMKL histories up to date.</summary>
public interface ISimklHistorySyncService
{
    /// <summary>
    ///     Checks a user's history in the background if a check is due. Call it on user activity, never from a
    ///     timer. Returns at once and never throws.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    void RequestSync(Guid userId);

    /// <summary>Gets what SIMKL can offer a user. Never calls SIMKL.</summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <returns>The state.</returns>
    SimklUserState GetState(Guid userId);
}
#pragma warning restore SA1649
