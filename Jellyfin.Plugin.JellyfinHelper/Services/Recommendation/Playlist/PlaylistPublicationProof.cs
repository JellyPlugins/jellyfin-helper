using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;

/// <summary>Immutable original publication membership, persisted with the host's owner/attempt markers.</summary>
internal static class PlaylistPublicationProof
{
    internal const string ProviderKey = "JellyfinHelperPlaylistPublication";
    private const int MaximumBytes = 256 * 1024;
    private const int MaximumItems = 4096;

    internal static string Capture(Guid owner, Guid attempt, PlaylistExposureHistory.Publication publication)
    {
        var value = new Proof(1, owner, publication.Playlist, attempt, publication.PublishedAtUtc, publication.Titles.ToArray(), publication.PublishedItems?.ToArray());
        if (!Valid(value))
        {
            throw new IOException("Original playlist publication membership is unavailable.");
        }

        var json = JsonSerializer.Serialize(value, JsonDefaults.Options);
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes)
        {
            throw new IOException("Original playlist publication membership exceeds its bounded proof size.");
        }

        return json;
    }

    internal static PlaylistExposureHistory.Publication? Read(MediaBrowser.Controller.Playlists.Playlist playlist, Guid owner)
    {
        var json = playlist.ProviderIds.GetValueOrDefault(ProviderKey);
        if (json is null)
        {
            return null; // Legacy current links cannot establish original membership.
        }

        try
        {
            if (Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            {
                throw new IOException("Playlist publication proof exceeds its bounded size.");
            }

            var proof = JsonSerializer.Deserialize<Proof>(json, JsonDefaults.Options);
            if (proof is null || !Valid(proof) || proof.Owner != owner || playlist.OwnerUserId != owner || proof.Playlist != playlist.Id
                || playlist.ProviderIds.GetValueOrDefault(RecommendationPlaylistService.ManagedOwnerProviderKey) != owner.ToString("N")
                || playlist.ProviderIds.GetValueOrDefault(RecommendationPlaylistService.CreationAttemptProviderKey) != proof.Attempt.ToString("N"))
            {
                throw new IOException("Playlist publication proof does not match its owner, playlist and attempt.");
            }

            return new(proof.Playlist, proof.PublishedAtUtc, proof.Titles!, proof.PublishedItems);
        }
        catch (JsonException exception)
        {
            throw new IOException("Playlist publication proof is unreadable; exposure recovery is deferred.", exception);
        }
    }

    private static bool Valid(Proof proof)
        => proof.Version == 1 && proof.Owner != Guid.Empty && proof.Playlist != Guid.Empty && proof.Attempt != Guid.Empty
            && proof.PublishedAtUtc > DateTime.UnixEpoch && proof.PublishedAtUtc.Kind == DateTimeKind.Utc
            && proof.Titles is { Count: <= MaximumItems } && proof.Titles.All(title => title.LibraryId != Guid.Empty && title.TmdbId >= 0)
            && proof.Titles.Select(title => title.LibraryId).Distinct().Count() == proof.Titles.Count
            && proof.PublishedItems is { Count: > 0 and <= MaximumItems } && !proof.PublishedItems.Contains(Guid.Empty)
            && proof.PublishedItems.Distinct().Count() == proof.PublishedItems.Count && proof.Titles.Count <= proof.PublishedItems.Count;

    private sealed record Proof(int Version, Guid Owner, Guid Playlist, Guid Attempt, DateTime PublishedAtUtc, IReadOnlyList<PlaylistExposureHistory.Title>? Titles, IReadOnlyList<Guid>? PublishedItems);
}
