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

    private sealed class PredictionConverter : JsonConverter<RecommendationResult>
    {
        public override RecommendationResult Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return OriginalJson(document.RootElement).Deserialize<RecommendationResult>(RawOptions) ?? throw new JsonException("Packed playlist prediction evidence is unavailable.");
        }

        public override void Write(Utf8JsonWriter writer, RecommendationResult value, JsonSerializerOptions options)
        {
            if (!value.Recommendations.Concat(value.TrainingContrasts ?? []).Any(HasBulkEvidence))
            {
                JsonSerializer.Serialize(writer, value, options.PropertyNamingPolicy is null ? PlainHistoryOptions : RawOptions);
                return;
            }

            using var source = new BoundedBuffer(MaximumDecodedBytes);
            JsonSerializer.Serialize(source, value, RawOptions);
            if (source.Length < MinimumPackedBytes)
            {
                JsonSerializer.Serialize(writer, value, options.PropertyNamingPolicy is null ? PlainHistoryOptions : RawOptions);
                return;
            }

            var raw = source.ToArray();
            using var target = new BoundedBuffer(MaximumPackedBytes);
            using (var compressor = new BrotliStream(target, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                compressor.Write(raw);
            }

            var packed = new PackedPrediction(FormatName, 1, raw.Length, Convert.ToHexString(SHA256.HashData(raw)), target.ToArray());
            JsonSerializer.Serialize(writer, packed, RawOptions);
        }

        private static bool HasBulkEvidence(RecommendedItem item)
            => item.Credits is not null || item.ScoringFeatures?.Credits is not null || item.TitleMetadata is not null || item.ScoringMetadata?.SupplementalEvidence is not null;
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
}
