namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>
///     Reports whether the official Jellyfin SIMKL plugin is installed and active.
/// </summary>
public sealed class OfficialSimklPluginStatusResponse
{
    /// <summary>
    ///     Gets or sets a value indicating whether the official SIMKL plugin is present and active.
    /// </summary>
    public bool Present { get; set; }
}
