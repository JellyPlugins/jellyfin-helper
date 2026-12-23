using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     Corrects the wait on a SIMKL 429 before the shared coordinator sees it: a <c>rate_limit</c> burst clears
///     in about a second whatever <c>Retry-After</c> says, while the daily limits mean what the header says.
///     Must sit inside <see cref="ProviderResilienceHandler"/>.
/// </summary>
internal sealed class SimklRateLimitHandler : DelegatingHandler
{
    /// <summary>The longest body that is inspected for an error code.</summary>
    internal const int MaxErrorBytes = 4096;

    /// <summary>Reads the <c>error</c> code of a SIMKL error body.</summary>
    /// <param name="body">The response body.</param>
    /// <returns>The code, or null when the body is not a SIMKL error object.</returns>
    internal static string? ParseError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                    ? SimklJson.Value(error)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
        {
            return response;
        }

        var handedOver = false;
        try
        {
            // Buffered, so the caller can still read the body.
            await response.Content.LoadIntoBufferAsync(HttpResponseReader.MetadataMaxBytes, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (body.Length <= MaxErrorBytes && ParseError(Encoding.UTF8.GetString(body)) == "rate_limit")
            {
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            }

            handedOver = true;
            return response;
        }
        finally
        {
            if (!handedOver)
            {
                response.Dispose();
            }
        }
    }
}
