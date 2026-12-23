using System;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;

/// <summary>
///     Reads a user's login out of the official Jellyfin SIMKL plugin's persisted configuration. All knowledge of
///     the foreign plugin's layout is confined to the implementation.
/// </summary>
public interface IOfficialSimklPluginReader
{
    /// <summary>
    ///     Gets a value indicating whether the official SIMKL plugin is installed and active. Never throws.
    /// </summary>
    /// <returns><see langword="true"/> when the official plugin is present and active; otherwise <see langword="false"/>.</returns>
    bool IsPresent();

    /// <summary>
    ///     Reads the login the official SIMKL plugin holds for the given Jellyfin user. Strictly read-only: never
    ///     refreshes or writes anything back.
    /// </summary>
    /// <param name="jellyfinUserId">The Jellyfin user id.</param>
    /// <param name="now">The current instant, used to detect an expired token.</param>
    /// <returns>The login; <see cref="SimklLoginState.Unknown"/> when the read was inconclusive.</returns>
    SimklLogin Read(Guid jellyfinUserId, DateTimeOffset now);
}
