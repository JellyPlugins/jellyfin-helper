using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>Independent title strength and identity-plus-content inputs, without fabricated labels or later metadata.</summary>
public sealed class TitleInterestEvidenceTests
{
    private static readonly DateTime At = new(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(PersonKind.Actor)]
    [InlineData(PersonKind.Director)]
    [InlineData(PersonKind.Writer)]
    public void APersonPreferredInActionDoesNotInheritComedyAffinityFromOtherPeople(PersonKind role)
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid() };
        profile.WatchedItems.Add(Row(100, "Action", 70, role));
        profile.WatchedItems.Add(Row(101, "Comedy", 71, role));
        var original = JsonSerializer.Serialize(profile);
        profile.CreditMetadataCutoffUtc = At;
        var context = CreditPreferenceProfile.Create(profile, referenceTimeUtc: At);
        var candidate = Credits(Guid.Empty, 70, role);
        var action = new CandidateFeatures { GenreSimilarity = .8, HasGenreEvidence = true };
        var comedy = new CandidateFeatures { GenreSimilarity = .8, HasGenreEvidence = true };
        context.Apply(action, candidate, ["Action"]);
        context.Apply(comedy, candidate, ["Comedy"]);
        Assert.Equal(action.PeopleSimilarity, comedy.PeopleSimilarity);
        var coordinate = role == PersonKind.Writer ? FeatureIndex.WriterAffinity : FeatureIndex.PeopleGenreInteraction;
        var actionAffinity = role == PersonKind.Writer ? action.WriterGenreAffinity : action.PersonGenreAffinity;
        var comedyAffinity = role == PersonKind.Writer ? comedy.WriterGenreAffinity : comedy.PersonGenreAffinity;
        Assert.True(actionAffinity > 0);
        Assert.Equal(0, comedyAffinity);
        Assert.True(action.HasPersonGenreMetadata);
        Assert.True(comedy.HasPersonGenreMetadata);
        Assert.True(action.ToModelVector(null)[(int)coordinate] > comedy.ToModelVector(null)[(int)coordinate]);
        profile.CreditMetadataCutoffUtc = null;
        Assert.Equal(original, JsonSerializer.Serialize(profile));
    }

    [Fact]
    public void CopiesAndEpisodeRowsAreOneTitleButMovieAndTvNamespacesRemainSeparate()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid() };
        profile.WatchedItems.Add(Row(100, "Action", 70, PersonKind.Actor));
        profile.WatchedItems.Add(Row(100, "Action", 70, PersonKind.Actor));
        var parent = Guid.NewGuid();
        for (var index = 0; index < 20; index++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), SeriesId = parent, SeriesTmdbId = 100, ItemType = "Episode", Played = true, LastPlayedDate = At.AddDays(-1) });
        Assert.Equal(2, TitleInterestEvidence.Create(profile, At).Count());
    }

    [Fact]
    public void NewEvidenceUsesModelOwnedMeansForUnavailableContextWhileLegacyVectorsStayUnchanged()
    {
        var means = Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray();
        means[(int)FeatureIndex.PeopleGenreInteraction] = .61;
        var current = new CandidateFeatures { StudioMatch = true, HasProducerMetadata = false, HasPersonGenreMetadata = false, GenreSimilarity = .7, PeopleSimilarity = .8 };
        var original = JsonSerializer.Serialize(current);
        var vector = current.ToModelVector(means);
        Assert.Equal(.37, vector[(int)FeatureIndex.StudioMatch]);
        Assert.Equal(.61, vector[(int)FeatureIndex.PeopleGenreInteraction]);
        Assert.Equal(original, JsonSerializer.Serialize(current));
        var legacy = new CandidateFeatures { StudioMatch = true, GenreSimilarity = .7, PeopleSimilarity = .8, HasPeopleMetadata = true };
        Assert.Equal(1, legacy.ToModelVector(means)[(int)FeatureIndex.StudioMatch]);
        Assert.Equal(.56, legacy.ToModelVector(means)[(int)FeatureIndex.PeopleGenreInteraction], precision: 12);
        Assert.DoesNotContain("producerAffinity", JsonSerializer.Serialize(legacy, JsonDefaults.Options));
        Assert.DoesNotContain("personGenreAffinity", JsonSerializer.Serialize(legacy, JsonDefaults.Options));
        Assert.DoesNotContain("writerGenreAffinity", JsonSerializer.Serialize(legacy, JsonDefaults.Options));
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(5.0)]
    public void ExplicitlyLowRatedTitlesDoNotCreatePositiveInterest(double rating)
    {
        var row = Row(100, "Action", 70, PersonKind.Actor);
        row.UserRating = rating;
        var profile = new UserWatchProfile { WatchedItems = [row] };
        Assert.Empty(TitleInterestEvidence.Create(profile, At));
    }

    [Fact]
    public void CanonicalCopiesCannotMultiplyGenrePreference()
    {
        var profile = new UserWatchProfile { WatchedItems = [Row(100, "Action", 70, PersonKind.Actor), Row(100, "Action", 70, PersonKind.Actor), Row(101, "Comedy", 71, PersonKind.Actor)] };
        var preferences = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        Assert.Equal(1, preferences["Action"], precision: 8);
        Assert.Equal(1, preferences["Comedy"], precision: 8);
    }

    [Fact]
    public void CanonicalCopiesCannotOpenOrMultiplyGenreProximityEvidence()
    {
        var first = Row(100, "Action", 70, PersonKind.Actor);
        first.Genres = ["Action", "Comedy"];
        var other = Row(101, "Drama", 71, PersonKind.Actor);
        var profile = new UserWatchProfile { WatchedItems = [first, other], CreditMetadataCutoffUtc = At };
        var original = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        for (var copy = 0; copy < 100; copy++) profile.WatchedItems.Add(first);
        var repeated = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        Assert.Equal(original.OrderBy(pair => pair.Key), repeated.OrderBy(pair => pair.Key));
    }

    [Theory]
    [InlineData("Action & Adventure", "Action", "Adventure")]
    [InlineData("Sci-Fi & Fantasy", "Science Fiction", "Fantasy")]
    [InlineData("War & Politics", "War", "Politics")]
    public void TitleBalancedGenresRetainTheSharedCombinedTelevisionCategoryExpansion(string compound, string first, string second)
    {
        var profile = new UserWatchProfile { WatchedItems = [Row(100, compound, 70, PersonKind.Actor)], CreditMetadataCutoffUtc = At };
        var vector = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        Assert.Equal(1, vector[first]);
        Assert.Equal(1, vector[second]);
        Assert.DoesNotContain(compound, vector.Keys);
    }

    [Fact]
    public void VerifiedHistoryOnlySeriesStillSuppliesGenreEvidenceWithoutInventingCompletion()
    {
        var parent = Guid.NewGuid();
        var profile = new UserWatchProfile { WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), SeriesId = parent, SeriesTmdbId = 100, ItemType = "Episode", Played = true, LastPlayedDate = At.AddDays(-1), Genres = ["Animation", "Action"] }] };
        var preferences = PreferenceBuilder.BuildGenrePreferenceVector(profile, new Dictionary<Guid, int>());
        Assert.Contains("Animation", preferences.Keys);
        Assert.True(preferences["Animation"] > 0);
        Assert.Single(profile.WatchedItems);
        Assert.Equal(0, profile.WatchedSeriesCount);
    }

    [Theory]
    [InlineData(PersonKind.Actor)]
    [InlineData(PersonKind.Director)]
    [InlineData(PersonKind.Writer)]
    public void SamePersonInAnimeAndLiveActionHasDistinctObservedContext(PersonKind role)
    {
        var watched = Row(100, "Action", 70, role);
        watched.Tags = ["anime"];
        var other = Row(101, "Action", 71, role);
        other.Tags = ["live action"];
        var profile = new UserWatchProfile { WatchedItems = [watched, other], CreditMetadataCutoffUtc = At };
        var context = CreditPreferenceProfile.Create(profile, referenceTimeUtc: At);
        var anime = new CandidateFeatures();
        var live = new CandidateFeatures();
        var unknown = new CandidateFeatures();
        var candidate = Credits(Guid.Empty, 70, role);
        context.Apply(anime, candidate, ["Action"], tags: ["anime"]);
        context.Apply(live, candidate, ["Action"], tags: ["live action"]);
        context.Apply(unknown, candidate, ["Action"]);
        var coordinate = role == PersonKind.Writer ? FeatureIndex.WriterAffinity : FeatureIndex.PeopleGenreInteraction;
        Assert.True(anime.ToModelVector(null)[(int)coordinate] > 0);
        Assert.Equal(0, live.ToModelVector(null)[(int)coordinate]);
        Assert.Equal(anime.ToModelVector(null)[(int)coordinate], unknown.ToModelVector(null)[(int)coordinate]);
        Assert.Equal(anime.PeopleSimilarity, live.PeopleSimilarity);
        Assert.Equal(anime.WriterAffinity, live.WriterAffinity);
    }

    [Theory]
    [InlineData(PersonKind.Actor)]
    [InlineData(PersonKind.Writer)]
    public void MissingGenresAndFutureCreditsCannotAssertAContextNonmatch(PersonKind role)
    {
        var watched = Row(100, "Action", 70, role);
        watched.Genres = [];
        var profile = new UserWatchProfile { WatchedItems = [watched], CreditMetadataCutoffUtc = At };
        var context = CreditPreferenceProfile.Create(profile, referenceTimeUtc: At);
        var candidate = new CandidateFeatures();
        context.Apply(candidate, Credits(Guid.Empty, 70, role), ["Comedy"]);
        var coordinate = role == PersonKind.Writer ? FeatureIndex.WriterAffinity : FeatureIndex.PeopleGenreInteraction;
        var means = Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray();
        Assert.Equal(role == PersonKind.Writer ? candidate.WriterAffinity : .37, candidate.ToModelVector(means)[(int)coordinate]);
        watched.Genres = ["Action"];
        watched.Credits = watched.Credits! with
        {
            Cast = watched.Credits.Cast! with { AcquiredAtUtc = At.AddDays(1) },
            Crew = watched.Credits.Crew! with { AcquiredAtUtc = At.AddDays(1) }
        };
        context = CreditPreferenceProfile.Create(profile, referenceTimeUtc: At);
        context.Apply(candidate, Credits(Guid.Empty, 70, role), ["Action"]);
        Assert.Equal(.37, candidate.ToModelVector(means)[(int)coordinate]);
        Assert.Equal(At.AddDays(1), watched.Credits.Cast.AcquiredAtUtc);
    }

    [Fact]
    public void CurrentExplicitRatingStrengthDoesNotRetimestampOldPlayback()
    {
        var old = Row(100, "Action", 70, PersonKind.Actor);
        old.LastPlayedDate = At.AddYears(-5);
        var profile = new UserWatchProfile { WatchedItems = [old] };
        var decayed = Assert.Single(TitleInterestEvidence.Create(profile, At)).Weight;
        old.UserRating = 10;
        var renewed = Assert.Single(TitleInterestEvidence.Create(profile, At)).Weight;
        Assert.True(decayed > 0);
        Assert.Equal(decayed + 1, renewed, precision: 12);
        Assert.Equal(At.AddYears(-5), old.LastPlayedDate);
        old.UserRating = double.NaN;
        Assert.Equal(decayed, Assert.Single(TitleInterestEvidence.Create(profile, At)).Weight, precision: 12);
    }

    [Theory]
    [InlineData(PersonKind.Actor)]
    [InlineData(PersonKind.Director)]
    [InlineData(PersonKind.Writer)]
    public void APersonsStoryContextIsNotBorrowedFromAnotherPersonsOtherwiseEqualGenre(PersonKind role)
    {
        var watched = Row(100, "Action", 70, role);
        watched.Tags = ["space pirates"];
        var other = Row(101, "Action", 71, role);
        other.Tags = ["medieval intrigue"];
        var profile = new UserWatchProfile { WatchedItems = [watched, other], CreditMetadataCutoffUtc = At };
        var context = CreditPreferenceProfile.Create(profile, referenceTimeUtc: At);
        var space = new CandidateFeatures { GenreSimilarity = .8 };
        var medieval = new CandidateFeatures { GenreSimilarity = .8 };
        context.Apply(space, Credits(Guid.Empty, 70, role), ["Action"], tags: ["space pirates"]);
        context.Apply(medieval, Credits(Guid.Empty, 70, role), ["Action"], tags: ["medieval intrigue"]);
        var coordinate = role == PersonKind.Writer ? FeatureIndex.WriterAffinity : FeatureIndex.PeopleGenreInteraction;
        Assert.Equal(space.PeopleSimilarity, medieval.PeopleSimilarity);
        Assert.Equal(space.WriterAffinity, medieval.WriterAffinity);
        Assert.True(space.ToModelVector(null)[(int)coordinate] > 0);
        Assert.Equal(0, medieval.ToModelVector(null)[(int)coordinate]);
    }

    [Fact]
    public void FuturePlaybackAndUnobservedRowsCannotCreateInterest()
    {
        var future = Row(100, "Action", 70, PersonKind.Actor);
        future.LastPlayedDate = At.AddDays(1);
        Assert.Empty(TitleInterestEvidence.Create(new UserWatchProfile { WatchedItems = [future, new() { ItemId = Guid.NewGuid() }, new() { Played = true }] }, At));
        future.LastPlayedDate = null;
        future.Played = false;
        future.PlayCount = 1;
        var partial = new UserWatchProfile { WatchedItems = [future] };
        Assert.Empty(TitleInterestEvidence.Create(partial, At));
        Assert.True(Assert.Single(TitleInterestEvidence.Create(partial, At, includePartialPlayback: true)).Weight > 0);
        future.PlayCount = 1000;
        Assert.Single(TitleInterestEvidence.Create(partial, At, includePartialPlayback: true));
    }

    [Fact]
    public void ContextMeansUseOnlyKnownFiniteFittingInputsAndLeaveEveryRawFeatureUnchanged()
    {
        var known = new CandidateFeatures { WriterGenreAffinity = .4, HasWriterGenreMetadata = true, ProducerAffinity = .6, HasProducerMetadata = true };
        var unknown = new CandidateFeatures { WriterAffinity = .9, HasWriterMetadata = false, HasWriterGenreMetadata = false, ProducerAffinity = double.NaN, HasProducerMetadata = true };
        var heldOut = new CandidateFeatures { WriterGenreAffinity = 1, HasWriterGenreMetadata = true, ProducerAffinity = 1, HasProducerMetadata = true };
        var prior = Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray();
        var examples = new[] { new TrainingExample { Features = known }, new TrainingExample { Features = unknown }, new TrainingExample { Features = heldOut } };
        var means = CreditFeatureImputation.Fit(examples, [0, 1], prior)!;
        Assert.Equal(.4, means[(int)FeatureIndex.WriterAffinity]);
        Assert.Equal(.6, means[(int)FeatureIndex.StudioMatch]);
        Assert.Equal(.4, unknown.ToModelVector(means)[(int)FeatureIndex.WriterAffinity]);
        Assert.Equal(.9, unknown.WriterAffinity);
        var producerAffinity = Assert.IsType<double>(unknown.ProducerAffinity);
        Assert.True(double.IsNaN(producerAffinity));
        Assert.Equal(.37, prior[(int)FeatureIndex.WriterAffinity]);
        Assert.Equal(1, heldOut.WriterGenreAffinity);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(8d)]
    [InlineData(2d)]
    public void EmptyProviderFieldsKeepGenreOnlyContentEvidenceAndActualRatingSemantics(double? rating)
    {
        var id = Guid.NewGuid();
        var absent = new WatchedItemInfo { ItemId = id, ItemType = "Movie", TmdbId = 100, Played = true, LastPlayedDate = At.AddDays(-1), Genres = ["Documentary"], UserRating = rating };
        var emptyMetadata = new TitleMetadataSnapshot { TmdbId = 100, FetchedAtUtc = At.AddDays(-1), SourceGenres = [], GenreIds = [], Keywords = [] };
        var empty = new WatchedItemInfo
        {
            ItemId = id, ItemType = "Movie", TmdbId = 100, Played = true, LastPlayedDate = absent.LastPlayedDate, Genres = ["Documentary"], UserRating = rating,
            TitleMetadata = emptyMetadata
        };
        var missingProfile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [absent] };
        var emptyProfile = new UserWatchProfile { UserId = missingProfile.UserId, WatchedItems = [empty] };
        for (var title = 101; title <= 102; title++)
        {
            var other = Guid.NewGuid();
            missingProfile.WatchedItems.Add(new WatchedItemInfo { ItemId = other, ItemType = "Movie", TmdbId = title, Played = true, LastPlayedDate = absent.LastPlayedDate, Genres = ["Documentary"], UserRating = rating });
            emptyProfile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = other, ItemType = "Movie", TmdbId = title, Played = true, LastPlayedDate = absent.LastPlayedDate, Genres = ["Documentary"], UserRating = rating,
                TitleMetadata = emptyMetadata with { TmdbId = title }
            });
        }

        var original = System.Text.Json.JsonSerializer.Serialize(emptyProfile);
        var genres = new Dictionary<string, double> { ["Documentary"] = 1 };
        var missingFeatures = new CandidateFeatures { GenreSimilarity = .8 };
        var emptyFeatures = new CandidateFeatures { GenreSimilarity = .8 };
        ContentFitProfile.Create(missingProfile, metadataCutoff: At).Apply(missingFeatures, ["Documentary"], [], null, genres);
        ContentFitProfile.Create(emptyProfile, metadataCutoff: At).Apply(emptyFeatures, ["Documentary"], [], null, genres);
        Assert.Equal(missingFeatures.ToVector(), emptyFeatures.ToVector());
        Assert.Equal(rating is <= 5 ? null : (double?)0, emptyFeatures.ContentFamilyMismatch);
        ContentFitProfile.Create(missingProfile, metadataCutoff: At).Apply(missingFeatures, ["Reality"], [], null, genres);
        ContentFitProfile.Create(emptyProfile, metadataCutoff: At).Apply(emptyFeatures, ["Reality"], [], null, genres);
        Assert.Equal(missingFeatures.ToVector(), emptyFeatures.ToVector());
        Assert.Equal(rating is <= 5 ? null : (double?)0.5, emptyFeatures.ContentFamilyMismatch);
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(emptyProfile));
        Assert.Equal(rating, empty.UserRating);
        Assert.Equal(absent.LastPlayedDate, empty.LastPlayedDate);
    }

    [Fact]
    public void PartialPlaybackRetainsGenrePresenceButDoesNotBecomeAThematicPersonReference()
    {
        var row = Row(100, "Action", 70, PersonKind.Actor);
        row.Played = false;
        row.PlaybackPositionTicks = 50;
        row.RuntimeTicks = 100;
        row.Tags = ["space pirates"];
        var profile = new UserWatchProfile { WatchedItems = [row], CreditMetadataCutoffUtc = At };
        Assert.True(PreferenceBuilder.BuildGenrePreferenceVector(profile)["Action"] > 0);
        var candidate = new CandidateFeatures();
        CreditPreferenceProfile.Create(profile, referenceTimeUtc: At).Apply(candidate, Credits(Guid.Empty, 70, PersonKind.Actor), ["Action"], tags: ["space pirates"]);
        Assert.Equal(0, candidate.PersonGenreAffinity);
        Assert.Equal(0, candidate.PeopleSimilarity);
    }

    [Fact]
    public void NonfiniteOpinionsAndUnknownOrphanIdentitiesDoNotCreateOrEraseRealPlaybackEvidence()
    {
        var row = Row(100, "Action", 70, PersonKind.Actor);
        row.UserRating = double.PositiveInfinity;
        var profile = new UserWatchProfile { WatchedItems = [row, new() { ItemType = "Episode", TmdbId = 100, Played = true }] };
        Assert.Equal(row, Assert.Single(Assert.Single(TitleInterestEvidence.Create(profile, At)).Rows));
        row.Played = false;
        Assert.Empty(TitleInterestEvidence.Create(profile, At));
        row.UserRating = null;
        row.Played = true;
        row.LastPlayedDate = DateTime.MinValue;
        Assert.Empty(TitleInterestEvidence.Create(profile, At));
    }

    [Fact]
    public void AnExplicitContextSurvivesAnOmittedLegacyAvailabilityMarkerWithoutTurningIntoTheOldProduct()
    {
        var features = JsonSerializer.Deserialize<CandidateFeatures>("""{"IsExternalCandidate":true,"GenreSimilarity":0.8,"PeopleSimilarity":0.9,"PersonGenreAffinity":0.4}""")!;
        var before = JsonSerializer.Serialize(features);
        Assert.Null(features.HasPersonGenreMetadata);
        Assert.Equal(.4, features.ToModelVector(Enumerable.Repeat(.6, CandidateFeatures.FeatureCount).ToArray())[(int)FeatureIndex.PeopleGenreInteraction]);
        Assert.Equal(before, JsonSerializer.Serialize(features));
    }

    [Theory]
    [InlineData("Scripted", "Documentary", "", "", false)]
    [InlineData("Documentary", "Documentary", "nature documentary", "true crime", false)]
    [InlineData("Documentary", "Documentary", "nature documentary", "nature documentary", true)]
    [InlineData("Documentary", "Documentary", "nature documentary", "", true)]
    [InlineData(null, "Documentary", "", "", true)]
    [InlineData("Documentary", null, "", "", true)]
    public void PersonContextUsesObservedNarrativeAndDocumentaryTopicsButMissingDescriptorsRemainNeutral(string? watchedType, string? candidateType, string watchedTag, string candidateTag, bool compatible)
    {
        ArgumentNullException.ThrowIfNull(watchedTag);
        ArgumentNullException.ThrowIfNull(candidateTag);
        var watched = Row(100, "Action", 70, PersonKind.Actor);
        watched.TitleMetadata = new() { TmdbId = 100, FetchedAtUtc = At.AddDays(-2), SeriesType = watchedType };
        watched.Tags = watchedTag.Length == 0 ? [] : [watchedTag];
        var profile = new UserWatchProfile { WatchedItems = [watched], CreditMetadataCutoffUtc = At };
        var candidate = new CandidateFeatures();
        CreditPreferenceProfile.Create(profile, referenceTimeUtc: At).Apply(candidate, Credits(Guid.Empty, 70, PersonKind.Actor), ["Action"],
            new TitleMetadataSnapshot { FetchedAtUtc = At.AddDays(-1), SeriesType = candidateType }, candidateTag.Length == 0 ? [] : [candidateTag]);
        Assert.True(candidate.HasPersonGenreMetadata);
        if (compatible) Assert.True(candidate.PersonGenreAffinity > 0);
        else Assert.Equal(0, candidate.PersonGenreAffinity);
    }

    private static WatchedItemInfo Row(int id, string genre, int person, PersonKind role)
    {
        var item = Guid.NewGuid();
        return new WatchedItemInfo { ItemId = item, TmdbId = id, ItemType = "Movie", Played = true, LastPlayedDate = At.AddDays(-1), Genres = [genre], Credits = Credits(item, person, role) };
    }

    private static CreditMetadataSnapshot Credits(Guid item, int person, PersonKind role)
    {
        var credit = new PersonCredit { Name = "Observed person " + person, Kind = role, Identities = [new("tmdb", person.ToString(System.Globalization.CultureInfo.InvariantCulture))] };
        return new CreditMetadataSnapshot
        {
            SourceItemId = item,
            Cast = new() { Complete = true, AcquiredAtUtc = At.AddDays(-2), People = role == PersonKind.Actor ? [credit] : [] },
            Crew = new() { Complete = true, AcquiredAtUtc = At.AddDays(-2), People = role != PersonKind.Actor ? [credit] : [] }
        };
    }
}
