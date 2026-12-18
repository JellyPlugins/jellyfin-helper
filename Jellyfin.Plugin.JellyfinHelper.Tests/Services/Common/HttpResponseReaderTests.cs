using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>
///     Tests for ReadLimitedAsync and its internal size-bounded stream. Contract: A body under the limit is returned verbatim.
/// </summary>
public sealed class HttpResponseReaderTests
{
    private const string TooLarge = "Response too large";

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    public async Task CatalogReadsProbeLinuxFilesOnlyOncePerReadWhileBothPressureChecksStillCaptureLiveManagedMemory(string charset)
    {
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 8388608 kB\nMemAvailable: 6291456 kB\n",
            ["/proc/self/cgroup"] = "0::/\n",
            ["/proc/self/mountinfo"] = "24 1 0:22 / /sys/fs/cgroup rw - cgroup2 cgroup rw\n",
            ["/sys/fs/cgroup/memory.max"] = "2147483648",
            ["/sys/fs/cgroup/memory.current"] = "1024",
            ["/sys/fs/cgroup/memory.stat"] = "inactive_file 0\nfile_dirty 0\nfile_writeback 0\n"
        };
        var managedProbes = 0;
        var systemProbes = 0;
        var fileReads = 0;
        var fileReadCounts = new Dictionary<string, int>();
        var sampler = new RuntimeResourceSampler(
            () => { managedProbes++; return new(4, 0, 0, 1024, 8589934592, 4); },
            () =>
            {
                systemProbes++;
                return RuntimeResourceSampler.CaptureLinuxMemory(path =>
                {
                    fileReads++;
                    fileReadCounts[path] = fileReadCounts.GetValueOrDefault(path) + 1;
                    return files.GetValueOrDefault(path);
                });
            }, new FixedCatalogClock());
        var bytes = Encoding.GetEncoding(charset).GetBytes("[   {\"value\":\"" + new string('x', 32 * 1024) + "\"}]");
        using var stream = new CountedCatalogStream(bytes, maximumChunk: 1024);
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = charset };
        var resources = new ResourceBudget(sampler);
        var result = await HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, int>(content, new JsonSerializerOptions(), item => item["value"].Length, resources, TestContext.Current.CancellationToken);
        Assert.Equal(32 * 1024, Assert.Single(result));
        Assert.Equal(bytes.Length, stream.BytesRead);
        Assert.True(stream.ReadCalls > 20);
        Assert.Equal(stream.ReadCalls + 2, systemProbes); // Admission/root plus every post-read, including EOF.
        Assert.Equal((2 * stream.ReadCalls) + 2, managedProbes);
        Assert.Equal((files.Count + 1) * systemProbes, fileReads);
        Assert.Equal(files.Count + 1, fileReadCounts.Count);
        foreach (var path in files.Keys.Append("/proc/spl/kstat/zfs/arcstats"))
        {
            Assert.Equal(systemProbes, fileReadCounts[path]);
        }

        Assert.Equal(0, resources.Deferrals);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(17)]
    public async Task EveryPendingCatalogReadUsesFreshOsPressureEvenInsideThePreReadReuseWindow(int pauseAtRead)
    {
        var free = 900L;
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 1000, 4), () =>
        {
            Interlocked.Increment(ref systemProbes);
            return new(1000, Volatile.Read(ref free));
        }, new FixedCatalogClock());
        using var stream = new PausedCatalogRowStream(Encoding.UTF8.GetBytes("[   {\"value\":\"" + new string('x', 64 * 1024) + "\"}]"), pauseAtRead, 1024);
        using var content = new StreamContent(stream);
        var resources = new ResourceBudget(sampler);
        var converter = new CountedCatalogConverter();
        var options = new JsonSerializerOptions();
        options.Converters.Add(converter);
        var pending = HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, int>(content, options, item => item["value"].Length, resources, TestContext.Current.CancellationToken);
        try
        {
            await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var probesAtWait = Volatile.Read(ref systemProbes);
            Assert.Equal(pauseAtRead + 1, probesAtWait);
            Volatile.Write(ref free, 10);
            stream.Release.TrySetResult();
            await Assert.ThrowsAsync<ProviderDeferredException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(probesAtWait + 1, Volatile.Read(ref systemProbes));
            Assert.Equal(0, converter.ReadCalls);
            Assert.Equal(1, resources.Deferrals);
        }
        finally
        {
            stream.Release.TrySetResult();
            var completionError = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (completionError is not null) Assert.IsType<ProviderDeferredException>(completionError);
        }
    }

    private sealed class FixedCatalogClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    [Fact]
    public async Task APreReadOsCacheHitStillRejectsLiveHeapPressureBeforeStartingTheNextBodyRead()
    {
        var managedProbes = 0;
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, ++managedProbes >= 5 ? 800 : 1, 1000, 4), () =>
        {
            systemProbes++;
            return new(1000, 900);
        }, new FixedCatalogClock());
        using var stream = new CountedCatalogStream("[   {\"value\":\"known\"}]"u8.ToArray());
        using var content = new StreamContent(stream);
        var resources = new ResourceBudget(sampler);
        var converter = new CountedCatalogConverter();
        var options = new JsonSerializerOptions();
        options.Converters.Add(converter);
        await Assert.ThrowsAsync<ProviderDeferredException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, int>(content, options, item => item["value"].Length, resources, TestContext.Current.CancellationToken));
        Assert.Equal(1, stream.ReadCalls);
        Assert.Equal(0, converter.ReadCalls);
        Assert.Equal(5, managedProbes);
        Assert.Equal(3, systemProbes);
        Assert.Equal(1, resources.Deferrals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SynchronousCatalogReadsAlsoCheckFreshPressureBeforeReturningBytes(bool pressureRises)
    {
        var free = 900L;
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 1000, 4), () => { systemProbes++; return new(1000, free); }, new FixedCatalogClock());
        var resources = new ResourceBudget(sampler);
        resources.RequireCapacity();
        using var source = new SynchronousPressureStream(() => { if (pressureRises) free = 10; });
        var capacityType = typeof(HttpResponseReader).GetNestedType("CatalogCapacityStream", System.Reflection.BindingFlags.NonPublic)!;
        using var capacity = Assert.IsType<Stream>(Activator.CreateInstance(capacityType,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            binder: null, args: [source, resources, TestContext.Current.CancellationToken], culture: null), exactMatch: false);
        var bytes = new byte[2];
        if (pressureRises)
        {
            Assert.Throws<ProviderDeferredException>(() => capacity.Read(bytes, 0, bytes.Length));
        }
        else
        {
            Assert.Equal(2, capacity.Read(bytes, 0, bytes.Length));
            Assert.Equal("[]"u8.ToArray(), bytes);
        }

        Assert.Equal(1, source.ReadCalls);
        Assert.Equal(2, systemProbes);
        Assert.Equal(pressureRises ? 1 : 0, resources.Deferrals);
    }

    private sealed class SynchronousPressureStream(Action onRead) : MemoryStream("[]"u8.ToArray())
    {
        internal int ReadCalls { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            ReadCalls++;
            onRead();
            return read;
        }
    }

    [Theory]
    [InlineData("/* provider catalog */ []", true, true)]
    [InlineData("// provider catalog\r\n []", true, true)]
    [InlineData("/* provider catalog */ null", true, false)]
    [InlineData("/* provider catalog */ []", false, false)]
    [InlineData("/* unterminated", true, false)]
    public async Task CatalogRootValidationPreservesConfiguredCommentHandlingWithoutAcceptingNull(string json, bool skipComments, bool valid)
    {
        using var content = new StringContent(json);
        var options = new JsonSerializerOptions { ReadCommentHandling = skipComments ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow };
        var pending = HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, options, item => item["value"], TestContext.Current.CancellationToken);
        if (valid) Assert.Empty(await pending);
        else await Assert.ThrowsAsync<JsonException>(() => pending);
    }

    [Theory]
    [InlineData("null", "utf-8", false, false)]
    [InlineData("  \r\nnull", "utf-8", true, false)]
    [InlineData("null", "utf-16", true, false)]
    [InlineData("null", "utf-32BE", true, false)]
    [InlineData("[]", "utf-8", false, true)]
    [InlineData("[]", "utf-8", true, true)]
    [InlineData("  []", "utf-16", false, true)]
    [InlineData("[]", "utf-16", true, true)]
    [InlineData("[]", "utf-16BE", false, true)]
    [InlineData("[]", "utf-16BE", true, true)]
    [InlineData("[]", "utf-32", false, true)]
    [InlineData("[]", "utf-32", true, true)]
    [InlineData("[]", "utf-32BE", true, true)]
    public async Task CatalogRootMustBeAnArrayAfterCharsetAndBomDecoding(string body, string charset, bool bom, bool valid)
    {
        var encoding = charset == "utf-32BE" ? new UTF32Encoding(bigEndian: true, byteOrderMark: true) : Encoding.GetEncoding(charset);
        var bytes = (bom ? encoding.GetPreamble() : []).Concat(encoding.GetBytes(body)).ToArray();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = charset };
        var operation = HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, new JsonSerializerOptions(), item => item["value"], TestContext.Current.CancellationToken);
        if (valid) Assert.Empty(await operation);
        else await Assert.ThrowsAsync<JsonException>(() => operation);
    }

    [Fact]
    public async Task CatalogPressureAdmissionRunsBeforeReadingOrDecodingTheFirstRow()
    {
        using var stream = new CountedCatalogStream("[{\"value\":\"known\"}]"u8.ToArray());
        using var content = new StreamContent(stream);
        var resources = new ResourceBudget(() => new ResourceUsage(99, 100, 0, 1000, 4));
        var projected = 0;
        await Assert.ThrowsAsync<ProviderDeferredException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, new JsonSerializerOptions(), item => { projected++; return item["value"]; }, resources, TestContext.Current.CancellationToken));
        Assert.Equal(0, stream.ReadCalls);
        Assert.Equal(0, projected);
        Assert.Equal(1, resources.Deferrals);
    }

    [Fact]
    public async Task AnAlreadyCanceledCatalogReadMustNotOpenTheBodyOrCountAMemoryPressureDeferral()
    {
        using var stream = new CountedCatalogStream("[]"u8.ToArray());
        using var content = new OpeningCountContent(stream);
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var resources = new ResourceBudget(() => new ResourceUsage(99, 100, 0, 1000, 4));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, new JsonSerializerOptions(), item => item["value"], resources, caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(0, content.StreamCreations);
        Assert.Equal(0, content.BufferingStarts);
        Assert.Equal(0, stream.ReadCalls);
        Assert.Equal(0, resources.Deferrals);
    }

    private sealed class OpeningCountContent(Stream source) : HttpContent
    {
        internal int StreamCreations { get; private set; }
        internal int BufferingStarts { get; private set; }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            StreamCreations++;
            return Task.FromResult(source);
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => CreateContentReadStreamAsync();

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            BufferingStarts++;
            return source.CopyToAsync(stream);
        }

        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task PressureThatRisesWhileTheRootArrivesStopsBeforeTheSerializerOrFirstRowConverterStarts()
    {
        var pressured = false;
        var converter = new CountedCatalogConverter();
        var options = new JsonSerializerOptions();
        options.Converters.Add(converter);
        using var stream = new CountedCatalogStream("[{\"value\":\"known\"}]"u8.ToArray(), () => pressured = true);
        using var content = new StreamContent(stream);
        var resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 1000, 4));
        await Assert.ThrowsAsync<ProviderDeferredException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, options, item => item["value"], resources, TestContext.Current.CancellationToken));
        Assert.Equal(4, stream.BytesRead);
        Assert.Equal(0, converter.ReadCalls);
        Assert.Equal(1, resources.Deferrals);
        pressured = false;
        using var healthy = new StringContent("[{\"value\":\"known\"}]");
        Assert.Equal("known", Assert.Single(await HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(healthy, options, item => item["value"], resources, TestContext.Current.CancellationToken)));
        Assert.Equal(1, converter.ReadCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PressureOnTheReadAfterTheOpeningBracketStopsBeforeTheLargeFirstRowIsDecoded(bool pressureRises)
    {
        const int characters = 17 * 1024 * 1024;
        var bytes = Encoding.UTF8.GetBytes("[   {\"value\":\"" + new string('x', characters) + "\"}]");
        var pressured = false;
        CountedCatalogStream? counted = null;
        using var stream = counted = new CountedCatalogStream(bytes, () =>
        {
            if (counted!.ReadCalls >= 2 && pressureRises) pressured = true;
        });
        using var content = new StreamContent(stream);
        var converter = new CountedCatalogConverter();
        var options = new JsonSerializerOptions();
        options.Converters.Add(converter);
        var resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 2147483648, 4));
        var operation = HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, int>(content, options, item => item["value"].Length, resources, TestContext.Current.CancellationToken);
        if (pressureRises)
        {
            await Assert.ThrowsAsync<ProviderDeferredException>(() => operation);
            Assert.Equal(0, converter.ReadCalls);
            Assert.InRange(stream.BytesRead, 5, 64 * 1024);
            Assert.Equal(1, resources.Deferrals);
        }
        else
        {
            Assert.Equal(characters, Assert.Single(await operation));
            Assert.Equal(1, converter.ReadCalls);
            Assert.Equal(bytes.Length, stream.BytesRead);
            Assert.Equal(0, resources.Deferrals);
        }
    }

    [Fact]
    public async Task PressureWhileTheFirstRowReadIsAwaitedIsCheckedBeforeTheDecoderAcceptsTheBytes()
    {
        var bytes = Encoding.UTF8.GetBytes("[   {\"value\":\"" + new string('x', 17 * 1024 * 1024) + "\"}]");
        using var stream = new PausedCatalogRowStream(bytes);
        using var content = new StreamContent(stream);
        var pressured = false;
        var resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 2147483648, 4));
        var converter = new CountedCatalogConverter();
        var options = new JsonSerializerOptions();
        options.Converters.Add(converter);
        var operation = HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, int>(content, options, item => item["value"].Length, resources, TestContext.Current.CancellationToken);
        try
        {
            await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            pressured = true;
            stream.Release.TrySetResult();
            await Assert.ThrowsAsync<ProviderDeferredException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(0, converter.ReadCalls);
            Assert.InRange(stream.BytesRead, 5, 64 * 1024);
            Assert.Equal(1, resources.Deferrals);
        }
        finally
        {
            stream.Release.TrySetResult();
        }
    }

    private sealed class PausedCatalogRowStream(byte[] bytes, int pauseAtRead = 2, int maximumChunk = int.MaxValue) : MemoryStream(bytes)
    {
        private int _reads;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int BytesRead { get; private set; }
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_reads == pauseAtRead)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            var count = await base.ReadAsync(buffer[..Math.Min(buffer.Length, maximumChunk)], cancellationToken);
            BytesRead += count;
            return count;
        }
    }

    private sealed class CountedCatalogConverter : System.Text.Json.Serialization.JsonConverter<Dictionary<string, string>>
    {
        internal int ReadCalls { get; private set; }

        public override Dictionary<string, string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            ReadCalls++;
            return JsonSerializer.Deserialize<Dictionary<string, string>>(ref reader);
        }

        public override void Write(Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4096)]
    public async Task BomAndLongCommentsAcrossStreamChunksStillDeliverEveryArrayRow(int chunkSize)
    {
        var json = "\ufeff\r\n/*" + new string('x', 8192) + "*** not a terminator / continued */ // Grüße 🎬 – €\r\n\t [/* row */{\"value\":\"known\"}, {\"value\":\"second\"}] // end";
        using var stream = new CountedCatalogStream(Encoding.UTF8.GetBytes(json), maximumChunk: chunkSize);
        using var content = new StreamContent(stream);
        var options = new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip };
        var result = await HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, options, item => item["value"], TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "known", "second" }, result);
        Assert.Equal(Encoding.UTF8.GetByteCount(json), stream.BytesRead);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData("\"text\"")]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    [InlineData("/* closed */")]
    [InlineData("/x []")]
    [InlineData("/**/ null")]
    public async Task EveryNonArrayOrMissingRootIsTheSameSchemaFailureAsANullRow(string json)
    {
        using var content = new StringContent(json);
        using var nullRow = new StringContent("[null]");
        var options = new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip };
        var rootError = await Assert.ThrowsAsync<JsonException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, options, item => item["value"], TestContext.Current.CancellationToken));
        var rowError = await Assert.ThrowsAsync<JsonException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(nullRow, options, item => item["value"], TestContext.Current.CancellationToken));
        Assert.Equal(rowError.Message, rootError.Message);
    }

    [Theory]
    [InlineData("\u2028", 1)]
    [InlineData("\u2029", 2)]
    [InlineData("\u2028", 4096)]
    [InlineData("\u2029", 4096)]
    [Trait("Category", "Security")]
    public async Task SkippingLeadingCommentsMustStillRejectTheJsonReadersDangerousUnicodeLineSeparators(string separator, int chunkSize)
    {
        var bytes = Encoding.UTF8.GetBytes("// prefix" + separator + "\n[]");
        var options = new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip };
        using var reference = new MemoryStream(bytes);
        await Assert.ThrowsAsync<JsonException>(async () =>
        {
            await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<Dictionary<string, string>>(reference, options, TestContext.Current.CancellationToken)) Assert.NotNull(item);
        });
        using var stream = new CountedCatalogStream(bytes, maximumChunk: chunkSize);
        using var content = new StreamContent(stream);
        await Assert.ThrowsAsync<JsonException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, options, item => item["value"], TestContext.Current.CancellationToken));
    }

    private sealed class CountedCatalogStream(byte[] bytes, Action? onRead = null, int maximumChunk = int.MaxValue) : MemoryStream(bytes)
    {
        internal int ReadCalls { get; private set; }
        internal int BytesRead { get; private set; }
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer[..Math.Min(buffer.Length, maximumChunk)], cancellationToken);
            ReadCalls++;
            BytesRead += count;
            onRead?.Invoke();
            return count;
        }
    }

    [Fact]
    public async Task AHealthyCatalogAboveFiftyThousandRowsIsNotSilentlyRejectedOrTruncated()
    {
        const int rows = 50_001;
        using var content = new StringContent("[" + string.Join(',', Enumerable.Repeat("{\"value\":\"known\"}", rows)) + "]");
        var result = await HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, new JsonSerializerOptions(), item => item["value"], TestContext.Current.CancellationToken);
        Assert.Equal(rows, result.Count);
        Assert.All(result, item => Assert.Equal("known", item));
    }

    [Fact]
    public async Task AHealthyCatalogAboveSixteenMiBRetainsThePreviousHundredMiBAllowance()
    {
        const int characters = 17 * 1024 * 1024;
        using var content = new StringContent("[{\"value\":\"" + new string('x', characters) + "\"}]");
        var result = await HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, int>(content, new JsonSerializerOptions(), item => item["value"].Length, TestContext.Current.CancellationToken);
        Assert.Equal(characters, Assert.Single(result));
    }

    [Fact]
    public async Task CatalogByteOverflowNamesTheActualLimitAndNeverReturnsAPartialCatalog()
    {
        using var content = new StringContent("[]");
        content.Headers.ContentLength = HttpResponseReader.CatalogMaxBytes + 1L;
        var error = await Assert.ThrowsAsync<ResponseTooLargeException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, int>(content, new JsonSerializerOptions(), _ => 1, TestContext.Current.CancellationToken));
        Assert.Contains("100 MiB", error.Message, StringComparison.Ordinal);
        Assert.Contains(HttpResponseReader.CatalogMaxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownLengthCatalogOverflowAfterAValidProjectedRowCannotReturnItsPrefix()
    {
        using var stream = new GeneratedOverflowCatalogStream();
        using var content = new StreamContent(stream);
        Assert.Null(content.Headers.ContentLength);
        var projected = 0;
        var error = await Assert.ThrowsAsync<ResponseTooLargeException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, new JsonSerializerOptions(), item => { projected++; return item["value"]; }, TestContext.Current.CancellationToken));
        Assert.Equal(1, projected);
        Assert.Equal(HttpResponseReader.CatalogMaxBytes + 1L, stream.BytesReturned);
        Assert.Contains("100 MiB", error.Message, StringComparison.Ordinal);
    }

    private sealed class GeneratedOverflowCatalogStream : Stream
    {
        private readonly byte[] _prefix = "[{\"value\":\"known\"},"u8.ToArray();
        private readonly byte[] _suffix = "{\"value\":\"tail\"}]"u8.ToArray();
        private int _prefixOffset;
        private int _suffixOffset;
        private long _whitespace = HttpResponseReader.CatalogMaxBytes;
        internal long BytesReturned { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadCore(buffer.Span));
        }

        private int ReadCore(Span<byte> buffer)
        {
            int count;
            if (_prefixOffset < _prefix.Length)
            {
                count = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
                _prefix.AsSpan(_prefixOffset, count).CopyTo(buffer);
                _prefixOffset += count;
            }
            else if (_whitespace > 0)
            {
                count = (int)Math.Min(buffer.Length, _whitespace);
                buffer[..count].Fill((byte)' ');
                _whitespace -= count;
            }
            else
            {
                count = Math.Min(buffer.Length, _suffix.Length - _suffixOffset);
                _suffix.AsSpan(_suffixOffset, count).CopyTo(buffer);
                _suffixOffset += count;
            }

            BytesReturned += count;
            return count;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task MemoryPressureDuringStreamingDefersTheWholeCatalogInsteadOfPublishingItsPrefix()
    {
        using var content = new StringContent("[" + string.Join(',', Enumerable.Repeat("{\"value\":\"known\"}", 300)) + "]");
        var projected = 0;
        var resources = new ResourceBudget(() => new ResourceUsage(projected < 256 ? 0 : 99, 100, 0, 1000, 4));
        await Assert.ThrowsAsync<ProviderDeferredException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, new JsonSerializerOptions(), item => { projected++; return item["value"]; }, resources, TestContext.Current.CancellationToken));
        Assert.Equal(256, projected);
        Assert.Equal(1, resources.Deferrals);
    }

    [Fact]
    public async Task AJsonNullCatalogRowIsAProviderSchemaFailureRatherThanACompleteEmptyResult()
    {
        using var content = new StringContent("[{\"value\":\"known\"},null]");
        await Assert.ThrowsAsync<JsonException>(() => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, new JsonSerializerOptions(), item => item["value"], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Utf8BomOverridesAConflictingDeclaredCharsetForStreamingJson()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"value\":\"Grüße 🎬\"}")).ToArray();
        using var content = new UnknownLengthContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-16" };
        var parsed = await HttpResponseReader.ReadJsonAsync<Dictionary<string, string>>(content, new JsonSerializerOptions(), TestContext.Current.CancellationToken, bytes.Length);
        Assert.Equal("Grüße 🎬", parsed!["value"]);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("object")]
    [InlineData("array")]
    public async Task TruncatedStreamIsARecoverableTransportFailureForEveryReaderShape(string shape)
    {
        var failure = new HttpIOException(HttpRequestError.ResponseEnded, "The upstream response ended before its declared body.");
        using var stream = new FaultingReadStream(failure);
        using var content = new StreamContent(stream);
        Task operation = shape switch
        {
            "text" => HttpResponseReader.ReadLimitedAsync(content, TestContext.Current.CancellationToken),
            "object" => HttpResponseReader.ReadJsonAsync<Dictionary<string, string>>(content, new JsonSerializerOptions(), TestContext.Current.CancellationToken),
            _ => HttpResponseReader.ReadJsonArrayAsync<Dictionary<string, string>, string>(content, new JsonSerializerOptions(), item => item["value"], TestContext.Current.CancellationToken)
        };
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => operation);
        Assert.Same(failure, error.InnerException);
        Assert.True(stream.WasDisposed);
    }

    private sealed class FaultingReadStream(IOException failure) : MemoryStream
    {
        internal bool WasDisposed { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => throw failure;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(failure);

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData("utf-8", false)]
    [InlineData("utf-8", true)]
    [InlineData("utf-16", false)]
    [InlineData("utf-16", true)]
    [InlineData("utf-16BE", false)]
    [InlineData("utf-16BE", true)]
    [InlineData("utf-32", true)]
    [InlineData("utf-32BE", true)]
    public async Task StreamingJsonPreservesCharsetBomAndExactByteLimit(string charset, bool bom)
    {
        var encoding = charset switch { "utf-16BE" => Encoding.BigEndianUnicode, "utf-32BE" => new UTF32Encoding(bigEndian: true, byteOrderMark: true), _ => Encoding.GetEncoding(charset) };
        var bytes = (bom ? encoding.GetPreamble() : []).Concat(encoding.GetBytes("{\"value\":\"Grüße 🎬\"}")).ToArray();
        using var content = new UnknownLengthContent(bytes);
        if (!bom) content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = charset };
        var parsed = await HttpResponseReader.ReadJsonAsync<Dictionary<string, string>>(content, new JsonSerializerOptions(), TestContext.Current.CancellationToken, bytes.Length);
        Assert.Equal("Grüße 🎬", parsed!["value"]);
        using var over = new UnknownLengthContent(bytes);
        if (!bom) over.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = charset };
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => HttpResponseReader.ReadJsonAsync<Dictionary<string, string>>(over, new JsonSerializerOptions(), TestContext.Current.CancellationToken, bytes.Length - 1));
    }

    // HttpContent whose stream deliberately does NOT expose a Content-Length, so the size limit
    // must be enforced by the streaming byte counter rather than the header fast-path.
    private sealed class UnknownLengthContent : HttpContent
    {
        private readonly byte[] _payload;

        public UnknownLengthContent(byte[] payload) => _payload = payload;

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => stream.WriteAsync(_payload, 0, _payload.Length);

        protected override bool TryComputeLength(out long length)
        {
            // Report "unknown" so ContentLength is null and the header fast-reject is skipped.
            length = 0;
            return false;
        }
    }

    // HttpContent that reports a caller-supplied length while streaming a different (larger) payload,
    // modelling an upstream whose Content-Length header understates the real body.
    private sealed class LyingLengthContent : HttpContent
    {
        private readonly byte[] _payload;
        private readonly long _declaredLength;

        public LyingLengthContent(byte[] payload, long declaredLength)
        {
            _payload = payload;
            _declaredLength = declaredLength;
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => stream.WriteAsync(_payload, 0, _payload.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = _declaredLength;
            return true;
        }
    }

    private static ByteArrayContent KnownLengthContent(byte[] payload) => new ByteArrayContent(payload);

    [Fact]
    public async Task ReadLimitedAsync_BodyUnderLimit_ReturnsBody()
    {
        using var content = new StringContent("hello world", Encoding.UTF8);

        var result = await HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 1024);

        Assert.Equal("hello world", result);
    }

    [Fact]
    public async Task ReadLimitedAsync_EmptyBody_ReturnsEmptyString()
    {
        using var content = KnownLengthContent([]);

        var result = await HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 16);

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public async Task ReadLimitedAsync_BodyExactlyAtLimit_ReturnsBody()
    {
        // Regression guard: a response of EXACTLY maxBytes must succeed. The reader's final
        // read at the boundary must be treated as an EOF probe, not an over-limit condition.
        var payload = Encoding.ASCII.GetBytes(new string('a', 32));
        using var content = new UnknownLengthContent(payload);

        var result = await HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 32);

        Assert.Equal(new string('a', 32), result);
    }

    [Fact]
    public async Task ReadLimitedAsync_StreamedBodyOverLimit_ThrowsViaByteCounter()
    {
        // No Content-Length -> the streaming counter must catch the overflow (one byte past the limit).
        var payload = Encoding.ASCII.GetBytes(new string('b', 33));
        using var content = new UnknownLengthContent(payload);

        var ex = await Assert.ThrowsAsync<ResponseTooLargeException>(
            () => HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 32));
        Assert.Equal(TooLarge, ex.Message);
    }

    [Fact]
    public async Task ReadLimitedAsync_DeclaredContentLengthOverLimit_ThrowsFastReject()
    {
        // ByteArrayContent sets Content-Length, so the header fast-reject fires before any read.
        var payload = new byte[64];
        using var content = KnownLengthContent(payload);

        var ex = await Assert.ThrowsAsync<ResponseTooLargeException>(
            () => HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 32));
        Assert.Equal(TooLarge, ex.Message);
    }

    [Fact]
    public async Task ReadLimitedAsync_NullContent_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => HttpResponseReader.ReadLimitedAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task ReadLimitedAsync_NegativeMaxBytes_ThrowsArgumentOutOfRange()
    {
        // A negative limit is invalid and must be rejected up front, before any header check or
        // read, so behaviour is consistent regardless of whether Content-Length is present.
        using var content = new StringContent("payload", Encoding.UTF8);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: -1));
    }

    [Fact]
    public async Task ReadLimitedAsync_CancelledToken_ThrowsOperationCanceled()
    {
        var payload = Encoding.ASCII.GetBytes("some payload");
        using var content = new UnknownLengthContent(payload);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => HttpResponseReader.ReadLimitedAsync(content, cts.Token, maxBytes: 1024));
    }

    [Fact]
    public async Task ReadLimitedAsync_DefaultMaxBytes_AcceptsTypicalBody()
    {
        // Sanity: the default 100 MiB cap comfortably admits a normal API payload.
        using var content = new StringContent("{\"ok\":true}", Encoding.UTF8);

        var result = await HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None);

        Assert.Equal("{\"ok\":true}", result);
    }

    [Fact]
    public void DefaultMaxBytes_Is100MiB()
        => Assert.Equal(100 * 1024 * 1024, HttpResponseReader.DefaultMaxBytes);

    [Fact]
    public async Task ReadLimitedAsync_NonBomUtf16Charset_DecodesUsingDeclaredCharset()
    {
        // Regression guard: a UTF-16 response with NO byte-order mark would decode as garbage under the StreamReader UTF-8 default.
        const string body = "{\"title\":\"Ünïcödé ✓\"}";
        var payload = Encoding.Unicode.GetBytes(body);
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
        {
            CharSet = "utf-16",
        };

        var result = await HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 1024);

        Assert.Equal(body, result);
    }

    [Fact]
    public async Task ReadLimitedAsync_UnknownCharset_FallsBackToUtf8()
    {
        // An unrecognized charset name must not throw; the reader falls back to UTF-8 (with BOM
        // detection still enabled), so a plain UTF-8 body is returned verbatim.
        const string body = "{\"ok\":true}";
        var payload = Encoding.UTF8.GetBytes(body);
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
        {
            CharSet = "not-a-real-charset",
        };

        var result = await HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 1024);

        Assert.Equal(body, result);
    }

    [Theory]
    [Trait("Category", "Security")]
    [InlineData("utf-7")]
    [InlineData("UTF-7")]
    [InlineData("utf7")]
    public async Task ReadLimitedAsync_Utf7Charset_DecodedAsUtf8(string charset)
    {
        // utf-7 can smuggle markup past downstream filters; it is treated as unknown.
        const string body = "{\"ok\":true}";
        var payload = Encoding.UTF8.GetBytes(body);
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
        {
            CharSet = charset,
        };

        var result = await HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 1024);

        Assert.Equal(body, result);
    }

    [Fact]
    [Trait("Category", "Security")]
    public async Task ReadLimitedAsync_LyingContentLength_StillBoundedByStream()
    {
        // Content-Length (16) passes the header fast-reject at the 32-byte limit, but the real body is 64
        // bytes. The streaming counter must still reject it rather than trusting the understated header.
        var payload = Encoding.ASCII.GetBytes(new string('c', 64));
        using var content = new LyingLengthContent(payload, declaredLength: 16);

        var ex = await Assert.ThrowsAsync<ResponseTooLargeException>(
            () => HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 32));
        Assert.Equal("Response too large", ex.Message);
    }

    [Fact]
    [Trait("Category", "Security")]
    public async Task ReadLimitedAsync_QuotedCharset_TrimmedAndHonored()
    {
        const string body = "{\"ok\":true}";
        var payload = Encoding.UTF8.GetBytes(body);
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
        {
            CharSet = "\"utf-8\"",
        };

        var result = await HttpResponseReader.ReadLimitedAsync(content, CancellationToken.None, maxBytes: 1024);

        Assert.Equal(body, result);
    }
}
