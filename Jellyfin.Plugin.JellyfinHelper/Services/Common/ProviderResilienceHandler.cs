using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Applies shared admission without automatically replaying GETs or unsafe mutation requests.</summary>
/// <param name="coordinator">Shared provider/app response-lifetime admission.</param>
/// <param name="provider">The non-sensitive provider category.</param>
internal sealed class ProviderResilienceHandler(ProviderRequestCoordinator coordinator, string provider) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var lease = await coordinator.EnterAsync(request, provider, cancellationToken).ConfigureAwait(false);
        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            coordinator.Observe(lease, response.StatusCode, coordinator.RetryAfter(response));
            response.Content = new ResponseLifetimeContent(response.Content, lease);
            lease.TransferToResponse(); // The response, not header arrival or this method's scope, owns disposal.
            return response;
        }
        catch (HttpRequestException)
        {
            coordinator.Observe(lease, HttpStatusCode.ServiceUnavailable, null);
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            coordinator.Observe(lease, HttpStatusCode.ServiceUnavailable, null);
            throw;
        }
        finally
        {
            if (!lease.IsResponseOwned)
            {
                response?.Dispose();
            }
        }
    }

    private sealed class ResponseLifetimeContent : HttpContent
    {
        private readonly HttpContent _inner;
        private ProviderRequestCoordinator.Lease? _lease;

        internal ResponseLifetimeContent(HttpContent inner, ProviderRequestCoordinator.Lease lease)
        {
            _inner = inner;
            _lease = lease;
            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => _inner.CopyToAsync(stream);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => _inner.CopyToAsync(stream, cancellationToken);

        protected override Task<Stream> CreateContentReadStreamAsync() => _inner.ReadAsStreamAsync();

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => _inner.ReadAsStreamAsync(cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength.HasValue;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    _inner.Dispose();
                }
                finally
                {
                    Interlocked.Exchange(ref _lease, null)?.ReleaseResponse();
                }
            }

            base.Dispose(disposing);
        }
    }
}
