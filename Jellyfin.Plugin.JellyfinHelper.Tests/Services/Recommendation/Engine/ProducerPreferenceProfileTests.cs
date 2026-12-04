using System.Collections.Immutable;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>Qualified production companies and independent positive title/context coverage, not provider names.</summary>
public sealed class ProducerPreferenceProfileTests
{
    private static readonly DateTime At = new(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CoproductionsCopiesAndRenamesCannotMultiplyOneTitleOrInventAnIdentity()
    {
        var row = Row(100, Metadata(100, 70, 71));
        var profile = new UserWatchProfile { WatchedItems = [row] };
        var single = ProducerPreferenceProfile.Create(profile, null, At);
        var expected = single.Affinity(Metadata(200, 70), At, ["Action"]);
        Assert.InRange(expected!.Value, .1, .5);
        profile.WatchedItems.Add(Row(100, Metadata(100, 70, 71)));
        var copies = ProducerPreferenceProfile.Create(profile, null, At);
        Assert.Equal(expected, copies.Affinity(Metadata(200, 70, 71), At, ["Action"]));
        var translated = Metadata(200, 70) with { ProductionCompanies = [new("tmdb", ProducerEvidence.CompanyKind, 70, "Different display spelling")] };
        Assert.Equal(expected, copies.Affinity(translated, At, ["Action"]));
        Assert.Equal(0, copies.Affinity(Metadata(200, 72), At, ["Action"]));
        Assert.Null(copies.Affinity(Metadata(200, 70) with { ProductionCompanies = [new("tmdb", ProducerEvidence.NetworkKind, 70, "Same name")] }, At));
    }

    [Fact]
    public void ProducerGenresAndObservedRepresentationDistinguishOtherwiseEqualCandidates()
    {
        var row = Row(100, Metadata(100, 70));
        row.Tags = ["anime"];
        var profile = new UserWatchProfile { WatchedItems = [row] };
        var preferences = ProducerPreferenceProfile.Create(profile, null, At);
        var candidate = Metadata(200, 70);
        var action = preferences.Affinity(candidate, At, ["Action"], ["anime"]);
        Assert.True(action > 0);
        Assert.Equal(0, preferences.Affinity(candidate, At, ["Comedy"], ["anime"]));
        Assert.Equal(0, preferences.Affinity(candidate, At, ["Action"], ["live action"]));
        Assert.Equal(action, preferences.Affinity(candidate, At, ["Action"]));
        row.Tags = ["space pirates"];
        preferences = ProducerPreferenceProfile.Create(profile, null, At);
        Assert.True(preferences.Affinity(candidate, At, ["Action"], ["space pirates"]) > 0);
        Assert.Equal(0, preferences.Affinity(candidate, At, ["Action"], ["medieval intrigue"]));
    }

    [Fact]
    public void MissingHistoryMetadataRemainsUnknownAndCannotInflatePositiveCoverage()
    {
        var known = Row(100, Metadata(100, 70));
        var profile = new UserWatchProfile { WatchedItems = [known] };
        var before = ProducerPreferenceProfile.Create(profile, null, At).Affinity(Metadata(200, 70), At);
        profile.WatchedItems.Add(Row(101, null));
        var preferences = ProducerPreferenceProfile.Create(profile, null, At);
        Assert.True(preferences.Affinity(Metadata(200, 70), At) < before);
        Assert.Null(preferences.Affinity(Metadata(200, 71), At));
        Assert.Equal(0, preferences.Affinity(Metadata(200), At));
        Assert.Null(preferences.Affinity(null, At));
    }

    [Fact]
    public void ExplicitUnknownScopeAndWrongTitleOrFutureMetadataNeverFallbackToStoredCompany()
    {
        var row = Row(100, Metadata(100, 70));
        var profile = new UserWatchProfile { WatchedItems = [row] };
        var original = JsonSerializer.Serialize(profile);
        Assert.Null(ProducerPreferenceProfile.Create(profile, new Dictionary<Guid, TitleMetadataSnapshot?> { [row.ItemId] = null }, At).Affinity(Metadata(200, 70), At));
        foreach (var invalid in new[] { Metadata(999, 70), Metadata(100, 70) with { MediaType = "tv" }, Metadata(100, 70) with { FetchedAtUtc = At.AddDays(1) }, Metadata(100, 70) with { FetchedAtUtc = At.AddDays(-31) } })
        {
            var current = new Dictionary<Guid, TitleMetadataSnapshot?> { [row.ItemId] = invalid };
            Assert.Null(ProducerPreferenceProfile.Create(profile, current, At).Affinity(Metadata(200, 70), At));
        }

        Assert.Equal(original, JsonSerializer.Serialize(profile));
    }

    [Fact]
    public void AdditionalIndependentLikedTitlesIncreaseBoundedSupportWithoutDiscardingOldInterests()
    {
        var old = Row(100, Metadata(100, 70));
        old.LastPlayedDate = At.AddYears(-5);
        var profile = new UserWatchProfile { WatchedItems = [old] };
        var before = ProducerPreferenceProfile.Create(profile, null, At).Affinity(Metadata(200, 70), At);
        Assert.True(before > 0);
        profile.WatchedItems.Add(Row(101, Metadata(101, 70)));
        Assert.True(ProducerPreferenceProfile.Create(profile, null, At).Affinity(Metadata(200, 70), At) > before);
        old.UserRating = 2;
        Assert.Single(TitleInterestEvidence.Create(profile, At));
        Assert.Equal(0, ProducerPreferenceProfile.Empty.Affinity(Metadata(200, 70), At));
    }

    private static WatchedItemInfo Row(int id, TitleMetadataSnapshot? metadata)
        => new() { ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = id, Played = true, LastPlayedDate = At.AddDays(-1), Genres = ["Action"], TitleMetadata = metadata };

    private static TitleMetadataSnapshot Metadata(int title, params int[] companies)
        => new() { TmdbId = title, FetchedAtUtc = At.AddDays(-1), ProductionCompanies = companies.Select(id => new ProviderStudioReference("tmdb", ProducerEvidence.CompanyKind, id, "Same name")).ToImmutableArray() };
}
