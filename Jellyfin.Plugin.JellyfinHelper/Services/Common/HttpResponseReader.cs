using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>
///     Reads HTTP response bodies with a hard upper bound on the number of bytes buffered.
/// </summary>
internal static class HttpResponseReader
{
    /// <summary>
    ///     Legacy/general-purpose default (100 MiB); provider paths pass their smaller explicit budgets.
    /// </summary>
    public const int DefaultMaxBytes = 100 * 1024 * 1024;

    /// <summary>Small metadata/list responses never need the bulk-catalog allowance.</summary>
    internal const int MetadataMaxBytes = 2 * 1024 * 1024;

    /// <summary>Bulk catalogs are streamed within this body budget, without a full JSON string or DTO-list copy.</summary>
    internal const int CatalogMaxBytes = DefaultMaxBytes;
    private const string InvalidCatalog = "The provider catalog must be a JSON array without null rows; no partial catalog is returned.";

    private enum CatalogRootState
    {
        BeforeRoot,
        Slash,
        LineComment,
        LineCommentSeparatorLead,
        LineCommentSeparatorContinuation,
        BlockComment,
        BlockStar
    }

    internal static Task<T?> ReadJsonAsync<T>(HttpContent content, JsonSerializerOptions options, CancellationToken cancellationToken, long maxBytes = MetadataMaxBytes)
        => ReadJsonCoreAsync(content, maxBytes, (stream, token) => JsonSerializer.DeserializeAsync<T>(stream, options, token).AsTask(), cancellationToken);

    internal static Task<List<TOut>> ReadJsonArrayAsync<TIn, TOut>(HttpContent content, JsonSerializerOptions options, Func<TIn, TOut> project, CancellationToken cancellationToken)
        where TIn : class
        => ReadJsonArrayAsync(content, options, project, null, cancellationToken);

    internal static async Task<List<TOut>> ReadJsonArrayAsync<TIn, TOut>(HttpContent content, JsonSerializerOptions options, Func<TIn, TOut> project, ResourceBudget? resources, CancellationToken cancellationToken)
        where TIn : class
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(project);
        RequireCatalogCapacity(resources, cancellationToken); // Before opening/transcoding a potentially large first row.
        try
        {
            return await ReadJsonCoreAsync(
                content,
                CatalogMaxBytes,
                async (stream, token) =>
                {
                    using var catalog = await OpenCatalogRootAsync(stream, options.ReadCommentHandling == JsonCommentHandling.Skip, token).ConfigureAwait(false);
                    RequireCatalogCapacity(resources, token); // Root inspection may itself have waited for provider bytes.
                    var items = new List<TOut>();
                    await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<TIn>(catalog, options, token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        if (item is null)
                        {
                            throw new JsonException(InvalidCatalog);
                        }

                        items.Add(project(item));
                        if ((items.Count & 255) == 0)
                        {
                            RequireCatalogCapacity(resources, token);
                        }
                    }

                    return items;
                },
                cancellationToken,
                resources).ConfigureAwait(false);
        }
        catch (ResponseTooLargeException exception)
        {
            throw new ResponseTooLargeException($"The provider catalog exceeds the {CatalogMaxBytes / (1024 * 1024)} MiB ({CatalogMaxBytes} bytes) limit; no partial catalog is returned.", exception);
        }
    }

    private static async Task<Stream> OpenCatalogRootAsync(Stream stream, bool skipComments, CancellationToken cancellationToken)
    {
        var prefix = new byte[4096];
        var count = await stream.ReadAtLeastAsync(prefix, 4, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        var offset = prefix.AsSpan(0, count).StartsWith(new byte[] { 239, 187, 191 }) ? 3 : 0;
        var state = CatalogRootState.BeforeRoot;
        while (count > 0)
        {
            var index = CatalogRootOffset(prefix.AsSpan(offset, count - offset), skipComments, ref state);
            if (index >= 0)
            {
                var start = offset + index;
                return new PrefixStream(stream, prefix.AsMemory(start, count - start));
            }

            count = await stream.ReadAsync(prefix.AsMemory(), cancellationToken).ConfigureAwait(false);
            offset = 0;
        }

        throw new JsonException(InvalidCatalog);
    }

    private static int CatalogRootOffset(ReadOnlySpan<byte> bytes, bool skipComments, ref CatalogRootState state)
    {
        for (var index = 0; index < bytes.Length; index++)
        {
            var value = bytes[index];
            if (state == CatalogRootState.BeforeRoot && value == '[')
            {
                return index;
            }

            state = AdvanceCatalogRoot(state, value, skipComments);
        }

        return -1;
    }

    private static CatalogRootState AdvanceCatalogRoot(CatalogRootState state, byte value, bool skipComments)
        => state switch
        {
            CatalogRootState.BeforeRoot => BeforeCatalogRoot(value, skipComments),
            CatalogRootState.Slash => value switch { (byte)'/' => CatalogRootState.LineComment, (byte)'*' => CatalogRootState.BlockComment, _ => throw new JsonException(InvalidCatalog) },
            CatalogRootState.LineCommentSeparatorLead when value == 0x80 => CatalogRootState.LineCommentSeparatorContinuation,
            CatalogRootState.LineCommentSeparatorContinuation when value is 0xA8 or 0xA9 => throw new JsonException(InvalidCatalog),
            CatalogRootState.LineComment or CatalogRootState.LineCommentSeparatorLead or CatalogRootState.LineCommentSeparatorContinuation => InCatalogLineComment(value),
            CatalogRootState.BlockComment when value == '*' => CatalogRootState.BlockStar,
            CatalogRootState.BlockStar when value == '/' => CatalogRootState.BeforeRoot,
            CatalogRootState.BlockStar when value != '*' => CatalogRootState.BlockComment,
            _ => state
        };

    private static CatalogRootState BeforeCatalogRoot(byte value, bool skipComments)
        => value switch
        {
            9 or 10 or 13 or 32 => CatalogRootState.BeforeRoot,
            (byte)'/' when skipComments => CatalogRootState.Slash,
            _ => throw new JsonException(InvalidCatalog)
        };

    // Match Utf8JsonReader's rejection of U+2028/U+2029 in line comments,
    // including separators split across chunks, without retaining a growing prefix.
    private static CatalogRootState InCatalogLineComment(byte value)
        => value switch { 10 or 13 => CatalogRootState.BeforeRoot, 0xE2 => CatalogRootState.LineCommentSeparatorLead, _ => CatalogRootState.LineComment };

    private static void RequireCatalogCapacity(ResourceBudget? resources, CancellationToken cancellationToken, bool beforeRead = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (resources is null)
        {
            return;
        }

        try
        {
            if (beforeRead)
            {
                resources.RequireCapacityBeforeCatalogRead();
            }
            else
            {
                resources.RequireCapacity();
            }
        }
        catch (InvalidOperationException exception)
        {
            throw new ProviderDeferredException(TimeSpan.FromSeconds(30), System.Net.HttpStatusCode.ServiceUnavailable, exception.Message);
        }
    }

    private static async Task<T> ReadJsonCoreAsync<T>(HttpContent content, long maxBytes, Func<Stream, CancellationToken, Task<T>> read, CancellationToken cancellationToken, ResourceBudget? resources = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (content.Headers.ContentLength is long length && length > maxBytes)
        {
            throw new ResponseTooLargeException();
        }

        try
        {
            using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var limited = new LimitedStream(source, maxBytes, leaveOpen: true);
            using var capacity = resources is null ? (Stream)limited : new CatalogCapacityStream(limited, resources, cancellationToken);
            var prefix = new byte[4];
            var count = await capacity.ReadAtLeastAsync(prefix, 4, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            using var replay = new PrefixStream(capacity, prefix.AsMemory(0, count));
            var encoding = BomEncoding(prefix.AsSpan(0, count)) ?? ResolveEncoding(content);
            using var json = encoding.CodePage == Encoding.UTF8.CodePage ? (Stream)replay : Encoding.CreateTranscodingStream(replay, encoding, Encoding.UTF8, leaveOpen: true);
            return await read(json, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            throw StreamTransportFailure(exception);
        }
    }

    private static Encoding? BomEncoding(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith(new byte[] { 239, 187, 191 }))
        {
            return Encoding.UTF8;
        }

        if (prefix.StartsWith(new byte[] { 255, 254, 0, 0 }))
        {
            return Encoding.UTF32;
        }

        if (prefix.StartsWith(new byte[] { 0, 0, 254, 255 }))
        {
            return new UTF32Encoding(bigEndian: true, byteOrderMark: true);
        }

        if (prefix.StartsWith(new byte[] { 255, 254 }))
        {
            return Encoding.Unicode;
        }

        if (prefix.StartsWith(new byte[] { 254, 255 }))
        {
            return Encoding.BigEndianUnicode;
        }

        return null;
    }

    /// <summary>
    ///     Reads the response body as a string, throwing <see cref="ResponseTooLargeException"/>
    ///     if it exceeds <paramref name="maxBytes"/>.
    /// </summary>
    /// <param name="content">The HTTP content to read.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <param name="maxBytes">The maximum number of bytes to buffer. Defaults to <see cref="DefaultMaxBytes"/>.</param>
    /// <returns>The decoded response body.</returns>
    public static async Task<string> ReadLimitedAsync(
        HttpContent content,
        CancellationToken cancellationToken,
        long maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        if (content.Headers.ContentLength is long len && len > maxBytes)
        {
            throw new ResponseTooLargeException();
        }

        try
        {
            using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var limited = new LimitedStream(stream, maxBytes, leaveOpen: true);
            var encoding = ResolveEncoding(content);
            using var reader = new StreamReader(limited, encoding, detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            throw StreamTransportFailure(exception);
        }
    }

    private static HttpRequestException StreamTransportFailure(IOException exception)
        => new(HttpRequestError.ResponseEnded, "The provider response stream could not be read completely.", exception);

    /// <summary>
    ///     Resolves the response body encoding from the Content-Type charset, defaulting to UTF-8 when the charset is absent or not a recognized encoding name.
    /// </summary>
    /// <param name="content">The HTTP content whose declared charset is inspected.</param>
    /// <returns>The resolved <see cref="Encoding"/>, or <see cref="Encoding.UTF8"/> as a fallback.</returns>
    private static Encoding ResolveEncoding(HttpContent content)
    {
        var charSet = content.Headers.ContentType?.CharSet;
        if (string.IsNullOrWhiteSpace(charSet))
        {
            return Encoding.UTF8;
        }

        // Some servers wrap the charset value in quotes (e.g. charset="utf-16"); trim them.
        charSet = charSet.Trim().Trim('"');

        // utf-7 can smuggle markup past downstream filters; treat it as unknown and decode as UTF-8.
        if (string.Equals(charSet, "utf-7", StringComparison.OrdinalIgnoreCase)
            || string.Equals(charSet, "utf7", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charSet);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    private sealed class CatalogCapacityStream(Stream inner, ResourceBudget resources, CancellationToken caller) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            RequireCatalogCapacity(resources, caller, beforeRead: true);
            var read = inner.Read(buffer, offset, count);
            RequireCatalogCapacity(resources, caller);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            RequireCatalogCapacity(resources, cancellationToken, beforeRead: true);
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            // A pending network read can finish after pressure rises. Inspect
            // the fresh sample before the charset or JSON decoder accepts bytes.
            RequireCatalogCapacity(resources, cancellationToken);
            return read;
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PrefixStream(Stream inner, ReadOnlyMemory<byte> prefix) : Stream
    {
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (_offset >= prefix.Length)
            {
                return inner.Read(buffer, offset, count);
            }

            var copied = Math.Min(count, prefix.Length - _offset);
            prefix.Span.Slice(_offset, copied).CopyTo(buffer.AsSpan(offset, copied));
            _offset += copied;
            return copied;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset >= prefix.Length)
            {
                return inner.ReadAsync(buffer, cancellationToken);
            }

            var copied = Math.Min(buffer.Length, prefix.Length - _offset);
            prefix.Slice(_offset, copied).CopyTo(buffer);
            _offset += copied;
            return ValueTask.FromResult(copied);
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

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
