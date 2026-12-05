using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;

/// <summary>Canonical new receipt digests and exact original v2 witnesses, independent of process hashes and host newlines.</summary>
internal static class PlaylistPublicationChecksum
{
    internal static string Compute(string entries, RecommendationResult? selection)
        => Hash(entries, writer => WriteCanonical(writer, JsonSerializer.SerializeToElement(selection, JsonDefaults.Options)), indented: false, "\n");

    internal static string ComputePrepared(string entries, PlaylistPredictionCodec.PreparedPrediction? selection)
        => Hash(entries, writer => WriteCanonical(writer, selection?.CanonicalInput ?? JsonSerializer.SerializeToElement<RecommendationResult?>(null, JsonDefaults.Options)), indented: false, "\n");

    internal static bool MatchesLegacy(string entries, JsonElement storedSelection, string checksum)
    {
        var original = storedSelection.ValueKind == JsonValueKind.Object ? PlaylistPredictionCodec.OriginalJson(storedSelection) : storedSelection;
        return Hash(entries, writer => WriteOriginal(writer, original, typeof(RecommendationResult)), indented: true, "\n") == checksum
            || Hash(entries, writer => WriteOriginal(writer, original, typeof(RecommendationResult)), indented: true, "\r\n") == checksum;
    }

    private static string Hash(string entries, Action<Utf8JsonWriter> write, bool indented, string newline)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        stream.Write(Encoding.UTF8.GetBytes(entries));
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented, NewLine = newline }))
        {
            write(writer);
        }

        stream.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }

            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
            {
                WriteCanonical(writer, item);
            }

            writer.WriteEndArray();
        }
        else
        {
            value.WriteTo(writer);
        }
    }

    private static void WriteOriginal(Utf8JsonWriter writer, JsonElement value, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            writer.WriteNullValue();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            // The persisted DTO's collection contracts are generic; unknown
            // added fields stay raw rather than entering this typed projection.
            var element = type.GetGenericArguments()[0];
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
            {
                WriteOriginal(writer, item, element);
            }

            writer.WriteEndArray();
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            WriteOriginalObject(writer, value, type);
        }
        else
        {
            value.WriteTo(writer);
        }
    }

    private static void WriteOriginalObject(Utf8JsonWriter writer, JsonElement value, Type type)
    {
        var info = JsonDefaults.Options.GetTypeInfo(type);
        var dictionary = info.Kind == JsonTypeInfoKind.Dictionary;
        writer.WriteStartObject();
        foreach (var property in value.EnumerateObject())
        {
            // Legacy plain history uses PascalCase DTO fields. Dictionary keys are
            // opaque evidence, retain their exact spelling and ORIGINAL order.
            var definition = dictionary ? null : info.Properties.FirstOrDefault(candidate => string.Equals(candidate.Name, property.Name, StringComparison.OrdinalIgnoreCase));
            writer.WritePropertyName(definition?.Name ?? property.Name);
            if (dictionary)
            {
                WriteOriginal(writer, property.Value, type.GetGenericArguments()[1]);
            }
            else if (definition is not null)
            {
                WriteOriginal(writer, property.Value, definition.PropertyType);
            }
            else
            {
                property.Value.WriteTo(writer); // Unknown added fields cannot disappear from the original witness.
            }
        }

        writer.WriteEndObject();
    }
}
