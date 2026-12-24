namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;

/// <summary>
///     What the official SIMKL plugin's stored login is good for.
/// </summary>
public enum SimklLoginState
{
    /// <summary>The login could not be read conclusively.</summary>
    Unknown,

    /// <summary>The user has no stored token.</summary>
    Missing,

    /// <summary>The token comes from the plugin's old login, which is not supported.</summary>
    Outdated,

    /// <summary>The token has expired and only the official plugin may renew it.</summary>
    Expired,

    /// <summary>The token can be used.</summary>
    Usable,
}

/// <summary>
///     A read-only snapshot of one user's login in the official SIMKL plugin.
/// </summary>
/// <param name="State">What the login is good for.</param>
/// <param name="AccessToken">The bearer token when <paramref name="State"/> is usable; otherwise null.</param>
public sealed record SimklLogin(SimklLoginState State, string? AccessToken)
{
    /// <summary>Describes the login without the token, so it cannot reach a log by accident.</summary>
    /// <returns>The state only.</returns>
    public override string ToString() => $"{nameof(SimklLogin)} {{ State = {State} }}";
}
