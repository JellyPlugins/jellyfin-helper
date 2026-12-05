using System;
using System.Net;
using System.Net.Http;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Explicit capacity/cooldown deferral, preserving the original retry deadline for the service caller.</summary>
internal sealed class ProviderDeferredException : HttpRequestException
{
    /// <summary>Initializes a new instance of the <see cref="ProviderDeferredException"/> class.</summary>
    public ProviderDeferredException()
        : this("Provider request deferred.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ProviderDeferredException"/> class.</summary>
    /// <param name="message">The deferral reason.</param>
    public ProviderDeferredException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ProviderDeferredException"/> class.</summary>
    /// <param name="message">The deferral reason.</param>
    /// <param name="innerException">The original failure.</param>
    public ProviderDeferredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal ProviderDeferredException(TimeSpan retryAfter, HttpStatusCode status, string message, Exception? innerException = null)
        : base(message, innerException, status)
    {
        RetryAfter = retryAfter;
    }

    internal TimeSpan RetryAfter { get; }
}
