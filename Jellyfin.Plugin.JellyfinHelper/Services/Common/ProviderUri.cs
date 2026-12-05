using System;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Preserves configured HTTP base paths using URI, rather than filesystem, separator semantics.</summary>
internal static class ProviderUri
{
    internal static Uri AsDirectory(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var builder = new UriBuilder(baseUri);
        builder.Path = builder.Path.TrimEnd('/') + "/";
        return builder.Uri;
    }
}
