using System;
using System.Text.Json;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>Library/request status only; never changes scoring metadata or age certifications.</summary>
internal readonly record struct SeerrTitleStatus(bool Verified, bool AlreadyRequested, bool AlreadyAvailable)
{
    internal string? ErrorMessage { get; init; }

    /// <summary>Gets an optional display-only TMDb image path from a validated status response.</summary>
    internal string? PosterPath { get; init; }

    /// <summary>Gets the title's validated IMDb id, when the record has one.</summary>
    internal string? ImdbId { get; init; }

    /// <summary>Gets the title's TVDB id, or 0.</summary>
    internal int TvdbId { get; init; }

    internal static SeerrTitleStatus Parse(string json, int tmdbId, string mediaType)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !MatchesId(root, "id", tmdbId, required: true)
            || !MatchesType(root, mediaType))
        {
            return default;
        }

        // The detail model already validates these ids.
        var ids = new SeerrMediaDetailResponse { ExternalIds = root.TryGetProperty("externalIds", out var externalIds) ? externalIds : default };
        if (!root.TryGetProperty("mediaInfo", out var media) || media.ValueKind == JsonValueKind.Null)
        {
            return new(true, false, false) { PosterPath = ReadPosterPath(root), ImdbId = ids.ImdbId, TvdbId = ids.TvdbId };
        }

        if (media.ValueKind != JsonValueKind.Object || !MatchesId(media, "tmdbId", tmdbId, required: false)
            || !MatchesType(media, mediaType) || !media.TryGetProperty("status", out var status)
            || status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var value) || value is < 1 or > SeerrMediaStatus.Deleted)
        {
            return default;
        }

        // Pending/processing proves an active standard request. Unknown/deleted media alone does not.
        if (!TryReadActiveRequests(media, out var activeRequest))
        {
            return default;
        }

        return new(true, value != SeerrMediaStatus.Blocklisted && (value is 2 or 3 || activeRequest), value is SeerrMediaStatus.PartiallyAvailable or SeerrMediaStatus.Available) { PosterPath = ReadPosterPath(root), ImdbId = ids.ImdbId, TvdbId = ids.TvdbId };
    }

    private static string? ReadPosterPath(JsonElement root)
    {
        if (!root.TryGetProperty("posterPath", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var path = value.GetString();
        // Display paths belong to the fixed TMDb CDN, never to provider URLs or credentials.
        if (path is null || path.Length is < 6 or > 256 || path[0] != '/' || path.Contains("..", StringComparison.Ordinal)
            || !(path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        foreach (var character in path.AsSpan(1))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.'))
            {
                return null;
            }
        }

        return path;
    }

    private static bool TryReadActiveRequests(JsonElement media, out bool activeRequest)
    {
        activeRequest = false;
        if (!media.TryGetProperty("requests", out var requests))
        {
            return true;
        }

        if (requests.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var request in requests.EnumerateArray())
        {
            if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("status", out var requestStatus)
                || requestStatus.ValueKind != JsonValueKind.Number || !requestStatus.TryGetInt32(out var requestValue)
                || requestValue is < 1 or > 5)
            {
                return false;
            }

            // A declined, failed or 4K-only request is not a successful standard request intent.
            if (request.TryGetProperty("is4k", out var fourK) && fourK.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            activeRequest |= fourK.ValueKind != JsonValueKind.True && requestValue is 1 or 2;
        }

        return true;
    }

    private static bool MatchesId(JsonElement element, string property, int id, bool required)
        => element.TryGetProperty(property, out var value) ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var actual) && actual == id : !required;

    private static bool MatchesType(JsonElement element, string mediaType)
        => !element.TryGetProperty("mediaType", out var value)
            || (value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), mediaType, StringComparison.Ordinal));
}
