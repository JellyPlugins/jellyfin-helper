using System;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     Shared SIMKL API constants. The base URLs are only overridable through environment variables so the
///     end-to-end tests can point the plugin at a local mock; production never sets them.
/// </summary>
internal static class SimklApi
{
    /// <summary>The application name SIMKL requires on every request.</summary>
    internal const string AppName = "jellyfin-helper";

    // Assembled from scheme + host, as in TraktApi: fixed public endpoints, nothing to configure.
    private static readonly string DefaultBaseUrl = $"{Uri.UriSchemeHttps}://api.simkl.com";
    private static readonly string DefaultCdnBaseUrl = $"{Uri.UriSchemeHttps}://data.simkl.in";

    /// <summary>Gets the SIMKL API base URL (no trailing slash). The only host that may receive a token.</summary>
    internal static string BaseUrl { get; } =
        ResolveBaseUrl(Environment.GetEnvironmentVariable("JELLYFIN_HELPER_SIMKL_API_BASE"), DefaultBaseUrl);

    /// <summary>Gets the SIMKL public data file base URL (no trailing slash).</summary>
    internal static string CdnBaseUrl { get; } =
        ResolveBaseUrl(Environment.GetEnvironmentVariable("JELLYFIN_HELPER_SIMKL_CDN_BASE"), DefaultCdnBaseUrl);

    /// <summary>Gets the plugin version sent as <c>app-version</c> and in the User-Agent.</summary>
    internal static string AppVersion => Plugin.Instance?.Version?.ToString() ?? "3.0";

    /// <summary>
    ///     Resolves a base URL from an explicit override value, with the same rules as
    ///     <c>TraktApi.ResolveBaseUrl</c>.
    /// </summary>
    /// <param name="fromEnv">The raw override value, or null when unset.</param>
    /// <param name="fallback">The production default.</param>
    /// <returns>The override without a trailing slash, or the fallback.</returns>
    internal static string ResolveBaseUrl(string? fromEnv, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(fromEnv)
            && Uri.TryCreate(fromEnv, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            return fromEnv.TrimEnd('/');
        }

        return fallback;
    }
}
