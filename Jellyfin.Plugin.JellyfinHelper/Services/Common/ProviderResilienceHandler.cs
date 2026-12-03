using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Applies shared admission without automatically replaying GETs or unsafe mutation requests.</summary>
/// <param name="coordinator">Shared provider/app response-lifetime admission.</param>
/// <param name="provider">The non-sensitive provider category.</param>
/// <param name="timeout">Provider deadline, including response-body consumption.</param>
/// <param name="timeProvider">Controlled deadline clock; defaults to the system clock.</param>
internal sealed class ProviderResilienceHandler(ProviderRequestCoordinator coordinator, string provider, Func<TimeSpan>? timeout = null, TimeProvider? timeProvider = null) : DelegatingHandler
{
    internal TimeSpan RequestTimeout => timeout?.Invoke() ?? TimeSpan.FromSeconds(30);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var caller = request.Options.TryGetValue(ProviderRequestCoordinator.CallerCancellationKey, out var original) ? original : cancellationToken;
        using var deadline = new RequestDeadline(RequestTimeout, timeProvider ?? TimeProvider.System, caller, cancellationToken);
        using var lease = await coordinator.EnterAsync(request, provider, deadline.Token).ConfigureAwait(false);
        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(request, deadline.Token).ConfigureAwait(false);
            coordinator.Observe(lease, response.StatusCode, coordinator.RetryAfter(response));
            response.Content = new ResponseLifetimeContent(response.Content, lease, deadline, coordinator);
            if (request.Method == HttpMethod.Head || response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            {
                coordinator.ObserveBodyCompletion(lease);
            }

            // ContentLength can execute provider stream code and throw. Until
            // every header/bodyless check succeeds, finally still owns cleanup.
            lease.TransferToResponse();
            deadline.TransferToResponse();
            return response;
        }
        catch (HttpRequestException exception)
        {
            if (!caller.IsCancellationRequested && !IsTlsConfigurationFailure(exception))
            {
                coordinator.Observe(lease, HttpStatusCode.ServiceUnavailable, null);
            }

            throw;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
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

    private static bool IsTlsConfigurationFailure(HttpRequestException exception)
    {
        if (exception.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return true;
        }

        for (Exception? cause = exception.InnerException; cause is not null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class ResponseLifetimeContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly RequestDeadline _deadline;
        private readonly ProviderRequestCoordinator _coordinator;
        private ProviderRequestCoordinator.Lease? _lease;
        private int _readOutcome;

        internal ResponseLifetimeContent(HttpContent inner, ProviderRequestCoordinator.Lease lease, RequestDeadline deadline, ProviderRequestCoordinator owner)
        {
            _inner = inner;
            _lease = lease;
            _deadline = deadline;
            _coordinator = owner;
            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => CopyBodyAsync(stream, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => CopyBodyAsync(stream, cancellationToken);

        protected override Task<Stream> CreateContentReadStreamAsync() => OpenBodyAsync(CancellationToken.None);

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => OpenBodyAsync(cancellationToken);

        private async Task CopyBodyAsync(Stream stream, CancellationToken cancellationToken)
        {
            await ReadAsync(
                async token =>
                {
                    await _inner.CopyToAsync(stream, token).ConfigureAwait(false);
                    return true;
                },
                cancellationToken).ConfigureAwait(false);
            ObserveCompletion();
        }

        private async Task<Stream> OpenBodyAsync(CancellationToken cancellationToken)
        {
            var stream = await ReadAsync(token => new ValueTask<Stream>(_inner.ReadAsStreamAsync(token)), cancellationToken).ConfigureAwait(false);
            return new DeadlineReadStream(stream, this);
        }

        internal async ValueTask<T> ReadAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken cancellationToken)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _deadline.Token);
            try
            {
                return await operation(read.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
            {
                if (!_deadline.Caller.IsCancellationRequested && (_deadline.IsProviderTimeout || !cancellationToken.IsCancellationRequested)
                    && (exception is not HttpRequestException transport || !IsTlsConfigurationFailure(transport)))
                {
                    ObserveFailure();
                }

                throw;
            }
        }

        private void ObserveFailure()
        {
            if (Interlocked.CompareExchange(ref _readOutcome, 1, 0) == 0 && _lease is { } lease)
            {
                _coordinator.ObserveReadFailure(lease);
            }
        }

        internal void ObserveCompletion()
        {
            if (Interlocked.CompareExchange(ref _readOutcome, 2, 0) == 0 && _lease is { } lease)
            {
                _coordinator.ObserveBodyCompletion(lease);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength.HasValue;
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing)
                {
                    try
                    {
                        _inner.Dispose();
                    }
                    finally
                    {
                        try
                        {
                            Interlocked.Exchange(ref _lease, null)?.ReleaseResponse();
                        }
                        finally
                        {
                            _deadline.ReleaseResponse();
                        }
                    }
                }
            }
            finally
            {
                base.Dispose(disposing);
            }
        }
    }

    private sealed class RequestDeadline : IDisposable
    {
        private readonly CancellationTokenSource _timeout;
        private readonly CancellationTokenSource _linked;
        private readonly CancellationToken _incoming;
        private int _responseOwned;
        private int _disposed;

        internal RequestDeadline(TimeSpan timeout, TimeProvider clock, CancellationToken caller, CancellationToken incoming)
        {
            Caller = caller;
            _incoming = incoming;
            _timeout = new CancellationTokenSource(timeout, clock);
            // HttpClient detaches its incoming linked token once headers are returned.
            // Preserve the original caller independently throughout body ownership.
            _linked = CancellationTokenSource.CreateLinkedTokenSource(caller, incoming, _timeout.Token);
        }

        internal CancellationToken Caller { get; }

        internal CancellationToken Token => _linked.Token;

        internal bool IsProviderTimeout => !Caller.IsCancellationRequested && (_timeout.IsCancellationRequested || _incoming.IsCancellationRequested);

        internal void TransferToResponse() => Volatile.Write(ref _responseOwned, 1);

        public void Dispose()
        {
            if (Volatile.Read(ref _responseOwned) == 0)
            {
                ReleaseResponse();
            }
        }

        internal void ReleaseResponse()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _linked.Dispose();
                _timeout.Dispose();
            }
        }
    }

    // The response owner is borrowed; disposing a body stream must not release
    // the response lease or its deadline before HttpResponseMessage.Dispose.
    private sealed class DeadlineReadStream(Stream inner, ResponseLifetimeContent owner) : Stream
    {
        private readonly long? _initialPosition = inner.CanSeek ? inner.Position : null;
        private long? _expectedPosition;
        private bool _contiguous = true;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get
            {
                return inner.Position;
            }

            set
            {
                inner.Position = value;
                ObservePosition(inner.Position);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_initialPosition.HasValue)
            {
                ObservePosition(inner.Position);
            }

            var count = await owner.ReadAsync(token => inner.ReadAsync(buffer, token), cancellationToken).ConfigureAwait(false);
            if (_expectedPosition.HasValue)
            {
                _expectedPosition += count;
            }

            if (count == 0 && buffer.Length > 0 && _contiguous)
            {
                owner.ObserveCompletion();
            }

            return count;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var position = inner.Seek(offset, origin);
            ObservePosition(position);
            return position;
        }

        public override void Flush() => inner.Flush();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void ObservePosition(long position)
        {
            if (position == _initialPosition)
            {
                // A genuine restart may consume the whole body again. Merely
                // jumping to EOF (or skipping its middle) cannot declare success.
                _contiguous = true;
                _expectedPosition = position;
            }
            else if (position != _expectedPosition)
            {
                _contiguous = false;
                _expectedPosition = position;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
