using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Playlist;

/// <summary>Original publication proofs require validated UTC membership and stay detached from mutable native links.</summary>
public sealed class PlaylistPublicationProofTests
{
    private static readonly DateTime Published = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CaptureKeepsTheOriginalSelectedTitleAndPlayableDeliveryDetachedFromLaterEdits()
    {
        var owner = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var original = Guid.NewGuid();
        var delivered = Guid.NewGuid();
        var titles = new List<PlaylistExposureHistory.Title> { new(original, 77, true) };
        var playable = new List<Guid> { delivered };
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner };
        var proof = PlaylistPublicationProof.Capture(owner, attempt, new(playlist.Id, Published, titles, playable));
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.ToString("N");
        playlist.ProviderIds[PlaylistPublicationProof.ProviderKey] = proof;
        titles.Clear();
        playable[0] = Guid.NewGuid();

        var recovered = Assert.IsType<PlaylistExposureHistory.Publication>(PlaylistPublicationProof.Read(playlist, owner));

        Assert.Equal(new PlaylistExposureHistory.Title(original, 77, true), Assert.Single(recovered.Titles));
        Assert.Equal(delivered, Assert.Single(recovered.PublishedItems!));
        Assert.Equal(Published, recovered.PublishedAtUtc);
        Assert.Equal(proof, playlist.ProviderIds[PlaylistPublicationProof.ProviderKey]);
        Assert.Null(recovered.Selection);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("attempt")]
    [InlineData("playlist")]
    [InlineData("undated")]
    [InlineData("unspecified-time")]
    [InlineData("missing-delivery")]
    [InlineData("duplicate-delivery")]
    [InlineData("empty-title-id")]
    [InlineData("negative-provider-id")]
    [InlineData("duplicate-title")]
    [InlineData("too-many-titles")]
    public void IncompleteOrContradictoryOriginalMembershipCannotBeSerializedAsAValidPublication(string damage)
    {
        var owner = damage == "owner" ? Guid.Empty : Guid.NewGuid();
        var attempt = damage == "attempt" ? Guid.Empty : Guid.NewGuid();
        var item = Guid.NewGuid();
        var publication = new PlaylistExposureHistory.Publication(Guid.NewGuid(), Published, [new(item, 77, false)], [item]);
        publication = damage switch
        {
            "playlist" => publication with { Playlist = Guid.Empty },
            "undated" => publication with { PublishedAtUtc = DateTime.UnixEpoch },
            "unspecified-time" => publication with { PublishedAtUtc = DateTime.SpecifyKind(Published, DateTimeKind.Unspecified) },
            "missing-delivery" => publication with { PublishedItems = null },
            "duplicate-delivery" => publication with { PublishedItems = [item, item] },
            "empty-title-id" => publication with { Titles = [new(Guid.Empty, 77, false)] },
            "negative-provider-id" => publication with { Titles = [new(item, -1, false)] },
            "duplicate-title" => publication with { Titles = [new(item, 77, false), new(item, 77, false)] },
            "too-many-titles" => publication with { Titles = [new(item, 77, false), new(Guid.NewGuid(), 78, false)] },
            _ => publication
        };

        Assert.Throws<IOException>(() => PlaylistPublicationProof.Capture(owner, attempt, publication));
    }

    [Fact]
    public void StructurallyValidMaximumMembershipStillHasToFitTheRealSerializedByteAllowance()
    {
        var titles = Enumerable.Range(1, 4096).Select(id => new PlaylistExposureHistory.Title(Guid.NewGuid(), id, false)).ToArray();
        var publication = new PlaylistExposureHistory.Publication(Guid.NewGuid(), Published, titles, titles.Select(title => title.LibraryId).ToArray());
        var error = Assert.Throws<IOException>(() => PlaylistPublicationProof.Capture(Guid.NewGuid(), Guid.NewGuid(), publication));
        Assert.Contains("bounded proof size", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("null")]
    [InlineData("oversized")]
    [InlineData("version")]
    [InlineData("owner")]
    [InlineData("playlist")]
    [InlineData("attempt-marker")]
    [InlineData("owner-marker")]
    public void UnreadableOrForeignNativeProofsFailClosedWithoutChangingTheOriginalMarkers(string damage)
    {
        var owner = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var item = Guid.NewGuid();
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner };
        var proof = PlaylistPublicationProof.Capture(owner, attempt, new(playlist.Id, Published, [new(item, 77, false)], [item]));
        var parsed = JsonNode.Parse(proof)!.AsObject();
        if (damage == "version") parsed["version"] = 2;
        if (damage == "owner") parsed["owner"] = Guid.NewGuid().ToString();
        if (damage == "playlist") parsed["playlist"] = Guid.NewGuid().ToString();
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = damage == "owner-marker" ? Guid.NewGuid().ToString("N") : owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = damage == "attempt-marker" ? Guid.NewGuid().ToString("N") : attempt.ToString("N");
        playlist.ProviderIds[PlaylistPublicationProof.ProviderKey] = damage switch { "malformed" => "not-json", "null" => "null", "oversized" => new string('x', 256 * 1024 + 1), _ => parsed.ToJsonString() };
        var before = playlist.ProviderIds.ToArray();

        Assert.Throws<IOException>(() => PlaylistPublicationProof.Read(playlist, owner));

        Assert.Equal(before, playlist.ProviderIds.ToArray());
    }

    [Fact]
    public void AManualPlaylistWithoutOriginalProofCannotSupplyGuessedPublicationMembership()
        => Assert.Null(PlaylistPublicationProof.Read(new MediaBrowser.Controller.Playlists.Playlist { OwnerUserId = Guid.NewGuid() }, Guid.NewGuid()));
}
