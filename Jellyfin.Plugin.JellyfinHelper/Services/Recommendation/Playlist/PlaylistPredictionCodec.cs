using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;

/// <summary>Lossless, bounded storage for rich prediction evidence; public/API snapshots and model inputs remain unchanged.</summary>
internal static class PlaylistPredictionCodec
{
    private const string FormatName = "jellyfin-helper-playlist-prediction";
    private const int MinimumPackedBytes = 16 * 1024;
    internal const int MaximumDecodedBytes = 16 * 1024 * 1024;
    private const int MaximumPackedBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions RawOptions = CompactOptions();
    private static readonly JsonSerializerOptions PlainHistoryOptions = HistoryPlainOptions();
    internal static readonly JsonSerializerOptions JournalOptions = StorageOptions(JsonDefaults.Options);
    internal static readonly JsonSerializerOptions HistoryOptions = StorageOptions(new JsonSerializerOptions());
    internal static readonly JsonSerializerOptions JournalSizingOptions = SizingOptions(JsonDefaults.Options);
    internal static readonly JsonSerializerOptions HistorySizingOptions = SizingOptions(new JsonSerializerOptions());

    private static JsonSerializerOptions CompactOptions()
    {
        var options = new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = false };
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions HistoryPlainOptions()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions StorageOptions(JsonSerializerOptions template)
    {
        var options = new JsonSerializerOptions(template) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        options.Converters.Add(new PredictionConverter());
        options.Converters.Add(new PreparedPredictionConverter());
        options.Converters.Add(new PublicationConverter());
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions SizingOptions(JsonSerializerOptions template)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            foreach (var property in info.Properties.Where(property => property.PropertyType == typeof(CreditMetadataSnapshot) || property.PropertyType == typeof(TitleMetadataSnapshot)))
            {
                // Only the size projection omits bulk provenance. Storage always
                // retains it in full, including dates, identities and source observations.
                property.ShouldSerialize = static (_, value) => value is null;
            }
        });
        var options = new JsonSerializerOptions(template) { TypeInfoResolver = resolver };
        options.Converters.Add(new PreparedPredictionConverter(sizing: true));
        options.Converters.Add(new PublicationConverter(sizing: true));
        options.MakeReadOnly();
        return options;
    }

    /// <summary>Returns checksum-verified original JSON without reordering immutable metadata dictionaries during DTO reconstruction.</summary>
    /// <param name="root">The stored plain or packed prediction.</param>
    /// <returns>Detached original evidence; the same strict codec limits and complete-stream checks apply.</returns>
    internal static JsonElement OriginalJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Playlist prediction evidence must be an object.");
        }

        if (!root.TryGetProperty("format", out _))
        {
            return root.Clone();
        }

        var packed = root.Deserialize<PackedPrediction>(RawOptions);
        if (packed is null || packed.Format != FormatName || packed.Version != 1
            || packed.DecodedBytes is <= 0 or > MaximumDecodedBytes
            || packed.Payload is not { Length: > 0 and <= MaximumPackedBytes })
        {
            throw new JsonException("Packed playlist prediction evidence has an invalid format or size.");
        }

        var decoded = new byte[packed.DecodedBytes];
        using BrotliDecoder decoder = default;
        var status = decoder.Decompress(packed.Payload, decoded, out var consumed, out var written);
        if (status != OperationStatus.Done || consumed != packed.Payload.Length || written != decoded.Length
            || packed.Checksum != Convert.ToHexString(SHA256.HashData(decoded)))
        {
            throw new JsonException("Packed playlist prediction evidence is incomplete or corrupt.");
        }

        using var document = JsonDocument.Parse(decoded);
        return document.RootElement.Clone();
    }

    /// <summary>Detaches mutable inputs before any encoding reuse; generic DTO writes are never memoized.</summary>
    /// <param name="selection">The actual selected prediction, without private delivery-plan inputs.</param>
    /// <returns>Immutable original JSON and size projections owned only by publication persistence.</returns>
    internal static PreparedPrediction Capture(RecommendationResult selection)
    {
        using var source = new BoundedBuffer(MaximumDecodedBytes);
        JsonSerializer.Serialize(source, selection, RawOptions);
        var raw = source.ToArray();
        var snapshot = JsonSerializer.Deserialize<RecommendationResult>(raw, RawOptions) ?? throw new JsonException("Publication prediction inputs are unavailable.");
        return new PreparedPrediction(snapshot, raw);
    }

    private static RecommendationResult ReadSnapshot(JsonElement original)
    {
        var snapshot = original.Deserialize<RecommendationResult>(RawOptions) ?? throw new JsonException("Publication prediction inputs are unavailable.");
        if (!original.EnumerateObject().Any(property => string.Equals(property.Name, nameof(RecommendationResult.GeneratedAt), StringComparison.OrdinalIgnoreCase)))
        {
            // DTO defaults are for newly generated results, never a substitute
            // prediction time for an undated historical receipt.
            snapshot.GeneratedAt = default;
        }

        return snapshot;
    }

    /// <summary>Owns detached evidence and its optional packed representation; no mutable DTO is retained or returned.</summary>
    internal sealed class PreparedPrediction
    {
        private readonly byte[] _raw;
        private readonly JsonElement _original;
        private readonly JsonElement _history;
        private readonly JsonElement _journalSizing;
        private readonly JsonElement _historySizing;
        private readonly JsonElement? _packed;
        private readonly bool _needsPacking;
        private readonly Guid _owner;
        private readonly bool _readable;
        private readonly string _contentHash;

        internal PreparedPrediction(RecommendationResult snapshot, byte[] raw, JsonElement? packed = null)
        {
            _raw = (byte[])raw.Clone();
            using var document = JsonDocument.Parse(raw);
            _original = document.RootElement.Clone();
            _history = JsonSerializer.SerializeToElement(snapshot, PlainHistoryOptions);
            _journalSizing = JsonSerializer.SerializeToElement(snapshot, JournalSizingOptions);
            _historySizing = JsonSerializer.SerializeToElement(snapshot, HistorySizingOptions);
            _packed = packed;
            _needsPacking = raw.Length >= MinimumPackedBytes && (snapshot.Recommendations ?? []).Concat(snapshot.TrainingContrasts ?? []).Any(HasBulkEvidence);
            _owner = snapshot.UserId;
            _readable = PlaylistExposureHistory.IsReadableSelection(_owner, snapshot);
            _contentHash = Convert.ToHexString(SHA256.HashData(raw));
        }

        private PreparedPrediction(PreparedPrediction source, JsonElement packed)
        {
            // Every shared field is private immutable evidence, not a caller's
            // mutable DTO. Packing does not need a second full JSON reconstruction.
            _raw = source._raw;
            _original = source._original;
            _history = source._history;
            _journalSizing = source._journalSizing;
            _historySizing = source._historySizing;
            _packed = packed;
            _needsPacking = source._needsPacking;
            _owner = source._owner;
            _readable = source._readable;
            _contentHash = source._contentHash;
        }

        internal JsonElement CanonicalInput => _original;

        internal bool IsReadable(Guid owner) => _owner == owner && _readable;

        internal RecommendationResult CloneSelection()
            => _original.Deserialize<RecommendationResult>(RawOptions) ?? throw new JsonException("Publication prediction inputs are unavailable.");

        internal PreparedPrediction ForStorage(PreparedPrediction? admitted = null)
        {
            if (admitted is not null && admitted._contentHash == _contentHash)
            {
                return admitted.ForStorage();
            }

            if (_packed.HasValue || !_needsPacking)
            {
                return this;
            }

            using var target = new BoundedBuffer(MaximumPackedBytes);
            using (var compressor = new BrotliStream(target, CompressionLevel.Optimal, leaveOpen: true))
            {
                compressor.Write(_raw);
            }

            var packed = JsonSerializer.SerializeToElement(new PackedPrediction(FormatName, 1, _raw.Length, _contentHash, target.ToArray()), RawOptions);
            return new PreparedPrediction(this, packed);
        }

        internal void Write(Utf8JsonWriter writer, JsonSerializerOptions options, bool sizing = false)
        {
            var history = options.PropertyNamingPolicy is null;
            JsonElement value;
            if (sizing)
            {
                value = history ? _historySizing : _journalSizing;
            }
            else if (_packed is { } packed)
            {
                value = packed;
            }
            else
            {
                value = history ? _history : _original;
            }

            value.WriteTo(writer);
        }

        private static bool HasBulkEvidence(RecommendedItem? item)
            => item is not null && (item.Credits is not null || item.ScoringFeatures?.Credits is not null || item.TitleMetadata is not null || item.ScoringMetadata?.SupplementalEvidence is not null);
    }

    private sealed class PredictionConverter : JsonConverter<RecommendationResult>
    {
        public override RecommendationResult Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return ReadSnapshot(OriginalJson(document.RootElement));
        }

        public override void Write(Utf8JsonWriter writer, RecommendationResult value, JsonSerializerOptions options)
            => Capture(value).ForStorage().Write(writer, options);
    }

    private sealed class PreparedPredictionConverter(bool sizing = false) : JsonConverter<PreparedPrediction>
    {
        public override PreparedPrediction Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return ReadPrepared(document.RootElement);
        }

        public override void Write(Utf8JsonWriter writer, PreparedPrediction value, JsonSerializerOptions options)
            => value.Write(writer, options, sizing);

        private static PreparedPrediction ReadPrepared(JsonElement root)
        {
            var snapshot = ReadSnapshot(OriginalJson(root));
            using var source = new BoundedBuffer(MaximumDecodedBytes);
            JsonSerializer.Serialize(source, snapshot, RawOptions);
            return new PreparedPrediction(snapshot, source.ToArray(), root.TryGetProperty("format", out _) ? root.Clone() : null);
        }
    }

    private sealed class PublicationConverter(bool sizing = false) : JsonConverter<PlaylistExposureHistory.Publication>
    {
        public override PlaylistExposureHistory.Publication Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var stored = JsonSerializer.Deserialize<StoredPublication>(ref reader, options) ?? throw new JsonException("Publication receipt is unavailable.");
            return new PlaylistExposureHistory.Publication(stored.Playlist, stored.PublishedAtUtc, stored.Titles, stored.PublishedItems) { Prediction = stored.Selection };
        }

        public override void Write(Utf8JsonWriter writer, PlaylistExposureHistory.Publication value, JsonSerializerOptions options)
        {
            var prediction = sizing ? value.Prediction : value.Prediction?.ForStorage();
            JsonSerializer.Serialize(writer, new StoredPublication(value.Playlist, value.PublishedAtUtc, value.Titles, value.PublishedItems, prediction), options);
        }
    }

    private sealed class BoundedBuffer(int maximumBytes) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            RequireRoom(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            RequireRoom(buffer.Length);
            base.Write(buffer);
        }

        private void RequireRoom(int count)
        {
            if (count > maximumBytes - Length)
            {
                throw new IOException("Playlist prediction evidence exceeds its bounded encoding budget; no evidence is truncated.");
            }
        }
    }

    private sealed record PackedPrediction(string Format, int Version, int DecodedBytes, string Checksum, byte[]? Payload);

    private sealed record StoredPublication(Guid Playlist, DateTime PublishedAtUtc, System.Collections.Generic.IReadOnlyList<PlaylistExposureHistory.Title> Titles, System.Collections.Generic.IReadOnlyList<Guid>? PublishedItems, PreparedPrediction? Selection);
}
