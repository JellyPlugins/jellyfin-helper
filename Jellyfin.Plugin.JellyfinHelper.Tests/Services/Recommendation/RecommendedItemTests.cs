using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation;

/// <summary>
///     Tests the setter guards on RecommendedItem. The class exposes SEVEN collection properties (Genres, PeopleNames, Studios, Tags, AudioLanguages, SubtitleLanguages, and BoxSetIds) whose setters MUST coalesce null to an empty list.
/// </summary>
public sealed class RecommendedItemTests
{
    [Fact]
    public void EveryCollectionDetachesCandidateStateAndOtherUsersIncludingDowncastMutation()
    {
        var first = new RecommendedItem();
        var second = new RecommendedItem();
        foreach (var property in typeof(RecommendedItem).GetProperties().Where(property => property.PropertyType.IsGenericType && property.PropertyType.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)))
        {
            var element = property.PropertyType.GetGenericArguments()[0];
            var source = Array.CreateInstance(element, 1);
            object value = element switch
            {
                var type when type == typeof(string) => "original",
                var type when type == typeof(Guid) => Guid.NewGuid(),
                _ => .7
            };
            source.SetValue(value, 0);
            property.SetValue(first, source);
            property.SetValue(second, source);
            var firstValues = Assert.IsType<Array>(property.GetValue(first), exactMatch: false);
            object mutation = element switch
            {
                var type when type == typeof(string) => "mutated",
                var type when type == typeof(Guid) => Guid.Empty,
                _ => 0.0
            };
            firstValues.SetValue(mutation, 0);
            Assert.Equal(value, source.GetValue(0));
            Assert.Equal(value, Assert.IsType<Array>(property.GetValue(second), exactMatch: false).GetValue(0));
        }
    }

    [Fact]
    public void Genres_NullAssignment_CoalescedToEmpty()
    {
        var sut = new RecommendedItem { Genres = null! };
        Assert.NotNull(sut.Genres);
        Assert.Empty(sut.Genres);
    }

    [Fact]
    public void Genres_NonNullAssignment_DetachesReference()
    {
        string[] input = ["Action", "Drama"];
        var sut = new RecommendedItem { Genres = input };
        Assert.NotSame(input, sut.Genres);
        Assert.Equal(input, sut.Genres);
    }

    [Fact]
    public void PeopleNames_NullAssignment_CoalescedToEmpty()
    {
        var sut = new RecommendedItem { PeopleNames = null! };
        Assert.NotNull(sut.PeopleNames);
        Assert.Empty(sut.PeopleNames);
    }

    [Fact]
    public void PeopleNames_NonNullAssignment_DetachesReference()
    {
        string[] input = ["Actor One", "Director X"];
        var sut = new RecommendedItem { PeopleNames = input };
        Assert.NotSame(input, sut.PeopleNames);
    }

    [Fact]
    public void Studios_NullAssignment_CoalescedToEmpty()
    {
        var sut = new RecommendedItem { Studios = null! };
        Assert.NotNull(sut.Studios);
        Assert.Empty(sut.Studios);
    }

    [Fact]
    public void Studios_NonNullAssignment_DetachesReference()
    {
        string[] input = ["A24"];
        var sut = new RecommendedItem { Studios = input };
        Assert.NotSame(input, sut.Studios);
    }

    [Fact]
    public void Tags_NullAssignment_CoalescedToEmpty()
    {
        var sut = new RecommendedItem { Tags = null! };
        Assert.NotNull(sut.Tags);
        Assert.Empty(sut.Tags);
    }

    [Fact]
    public void Tags_NonNullAssignment_DetachesReference()
    {
        string[] input = ["dark", "noir"];
        var sut = new RecommendedItem { Tags = input };
        Assert.NotSame(input, sut.Tags);
    }

    [Fact]
    public void AudioLanguages_NullAssignment_CoalescedToEmpty()
    {
        var sut = new RecommendedItem { AudioLanguages = null! };
        Assert.NotNull(sut.AudioLanguages);
        Assert.Empty(sut.AudioLanguages);
    }

    [Fact]
    public void AudioLanguages_NonNullAssignment_DetachesReference()
    {
        string[] input = ["eng", "deu"];
        var sut = new RecommendedItem { AudioLanguages = input };
        Assert.NotSame(input, sut.AudioLanguages);
    }

    [Fact]
    public void SubtitleLanguages_NullAssignment_CoalescedToEmpty()
    {
        var sut = new RecommendedItem { SubtitleLanguages = null! };
        Assert.NotNull(sut.SubtitleLanguages);
        Assert.Empty(sut.SubtitleLanguages);
    }

    [Fact]
    public void SubtitleLanguages_NonNullAssignment_DetachesReference()
    {
        string[] input = ["eng"];
        var sut = new RecommendedItem { SubtitleLanguages = input };
        Assert.NotSame(input, sut.SubtitleLanguages);
    }

    [Fact]
    public void BoxSetIds_NullAssignment_CoalescedToEmpty()
    {
        var sut = new RecommendedItem { BoxSetIds = null! };
        Assert.NotNull(sut.BoxSetIds);
        Assert.Empty(sut.BoxSetIds);
    }

    [Fact]
    public void BoxSetIds_NonNullAssignment_DetachesReference()
    {
        Guid[] input = [Guid.NewGuid(), Guid.NewGuid()];
        var sut = new RecommendedItem { BoxSetIds = input };
        Assert.NotSame(input, sut.BoxSetIds);
    }

    [Fact]
    public void Collections_ReassignFromNonNullToNull_ReplacesWithEmpty()
    {
        // An earlier draft used init-only assignment and silently dropped subsequent nulls.
        var sut = new RecommendedItem { Genres = ["Action"] };
        Assert.Single(sut.Genres);

        sut.Genres = null!;

        Assert.NotNull(sut.Genres);
        Assert.Empty(sut.Genres);
    }

    [Fact]
    public void Defaults_AllCollectionsAreEmptyNotNull()
    {
        // Every collection property must default to a NON-NULL empty list so that
        // fresh instances behave the same as post-setter instances w.r.t. null-safety.
        var sut = new RecommendedItem();

        Assert.NotNull(sut.Genres);
        Assert.Empty(sut.Genres);
        Assert.NotNull(sut.PeopleNames);
        Assert.Empty(sut.PeopleNames);
        Assert.NotNull(sut.Studios);
        Assert.Empty(sut.Studios);
        Assert.NotNull(sut.Tags);
        Assert.Empty(sut.Tags);
        Assert.NotNull(sut.AudioLanguages);
        Assert.Empty(sut.AudioLanguages);
        Assert.NotNull(sut.SubtitleLanguages);
        Assert.Empty(sut.SubtitleLanguages);
        Assert.NotNull(sut.BoxSetIds);
        Assert.Empty(sut.BoxSetIds);
    }

    [Fact]
    public void Defaults_AllScalarsHaveDocumentedDefaults()
    {
        var sut = new RecommendedItem();
        Assert.Equal(Guid.Empty, sut.ItemId);
        Assert.Equal(string.Empty, sut.Name);
        Assert.Equal(string.Empty, sut.ItemType);
        Assert.Equal(0.0, sut.Score);
        Assert.Equal(string.Empty, sut.Reason);
        Assert.Equal(string.Empty, sut.ReasonKey);
        Assert.Null(sut.RelatedItemName);
        Assert.Null(sut.Year);
        Assert.Null(sut.CommunityRating);
        Assert.Null(sut.CriticRating);
        Assert.Null(sut.PrimaryImageTag);
        Assert.Null(sut.OfficialRating);
        Assert.Null(sut.PremiereDate);
        Assert.Null(sut.DateCreated);
    }
}
