using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>
///     Response envelope for the current user's personal SIMKL recommendations: what SIMKL can offer the user
///     right now and, when that is <c>ready</c>, the scored result.
/// </summary>
public sealed class SimklDiscoveryResponse
{
    /// <summary>
    ///     Gets or sets a value indicating whether the current user has linked SIMKL. False only for <c>notLinked</c>.
    /// </summary>
    public bool Linked { get; set; }

    /// <summary>
    ///     Gets or sets the state: <c>notLinked</c>, <c>signInAgain</c>, <c>importing</c>, <c>ready</c> or
    ///     <c>unavailable</c>.
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>
    ///     Gets or sets the revision of the saved history, which increases whenever its titles change; 0 without one.
    /// </summary>
    public long Revision { get; set; }

    /// <summary>
    ///     Gets or sets the scored discovery result. Null unless it was asked for, the state is <c>ready</c> and
    ///     titles can be suggested.
    /// </summary>
    public DiscoveryResult? Result { get; set; }
}
