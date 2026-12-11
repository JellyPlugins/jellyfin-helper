using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;

/// <summary>
///     Branch-coverage for ExternalCandidateFeatureBuilder covering paths like
///     ArgumentNullException.ThrowIfNull guards for all four required inputs.
/// </summary>
public sealed class ExternalCandidateFeatureBuilderExtendedTests
{
    private const int ActionTmdbGenreId = 28;
    private const string ActionGenre = "Action";

    [Fact]
    public void FranchisePreferencesUseTheCapturedServingDecayClock()
    {
        var reference = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile { WatchedItems = [
            new() { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = reference, TmdbCollectionId = 1 },
            new() { ItemId = Guid.NewGuid(), Played = true, IsFavorite = true, LastPlayedDate = reference.AddDays(-100), TmdbCollectionId = 2 }
        ] };
        var expected = PreferenceBuilder.BuildFranchisePreferenceVector(profile, reference);
        Assert.Equal(expected.OrderBy(pair => pair.Key), ExternalCandidateFeatureBuilder.PrepareUserContext(profile, reference).Franchises.OrderBy(pair => pair.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RawKeywordAndGenreProjectionsRequireTheirOwnTransportFields(bool witnessed)
    {
        var reference = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile();
        var metadata = new TitleMetadataSnapshot { TmdbId = 73, FetchedAtUtc = reference.AddSeconds(1), ObservationScope = "scope", Keywords = ["theme"], GenreIds = [28] };
        var receipt = metadata with { Keywords = witnessed ? metadata.Keywords : null, GenreIds = witnessed ? metadata.GenreIds : null };
        var genres = new Dictionary<string, double> { [ActionGenre] = 1 };
        var context = new ExternalCandidateFeatureBuilder.Context
        {
            ReferenceTimeUtc = reference, MetadataObservedThroughUtc = reference.AddSeconds(2), MetadataObservationScope = "scope",
            MetadataAtReference = new Dictionary<(int, string), TitleMetadataSnapshot?> { [(73, "movie")] = null },
            MetadataAcquisitions = new HashSet<TitleMetadataSnapshot> { receipt },
            GenrePreferences = genres, PreferredPeople = [], GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile),
            User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile, reference) with { Tags = new(StringComparer.OrdinalIgnoreCase) { "theme" } }
        };
        var candidate = new TmdbDiscoverItem { Id = 73, TitleMetadata = metadata, KnownKeywords = ["theme"] };
        candidate.ProjectGenreIds([28]);
        var features = ExternalCandidateFeatureBuilder.Build(candidate, context);
        Assert.Equal(witnessed, features.HasGenreEvidence);
        Assert.Equal(witnessed, features.IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        Assert.Equal(witnessed ? 1 : 0, features.TagSimilarity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OmittedAndWitnessedEmptyKeywordsRemainDistinctDespiteAnUnwitnessedCacheProjection(bool observedEmpty)
    {
        var reference = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile();
        var initial = new TitleMetadataSnapshot { TmdbId = 73, FetchedAtUtc = reference.AddMinutes(-1), Keywords = observedEmpty ? [] : null };
        var candidate = new TmdbDiscoverItem { Id = 73, KnownKeywords = ["future"], TitleMetadata = initial with { FetchedAtUtc = reference.AddSeconds(1), Keywords = ["future"] } };
        var context = new ExternalCandidateFeatureBuilder.Context
        {
            ReferenceTimeUtc = reference, MetadataAtReference = new Dictionary<(int, string), TitleMetadataSnapshot?> { [(73, "movie")] = initial },
            GenrePreferences = [], PreferredPeople = [], GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis([], profile),
            User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile, reference) with { Tags = new(StringComparer.OrdinalIgnoreCase) { "future" } }
        };
        var features = ExternalCandidateFeatureBuilder.Build(candidate, context);
        Assert.Equal(observedEmpty, features.IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        Assert.Equal(0, features.TagSimilarity);
    }

    [Fact]
    public void IndependentSupplierGenresAndTagsSurviveRejectedMetadataProjections()
    {
        var reference = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile();
        var candidate = new TmdbDiscoverItem { Id = 73, GenreIds = [28], SourceGenres = ["Action"], KnownKeywords = ["supplier"] };
        ExternalCandidateFeatureBuilder.CaptureSupplierInputs(candidate);
        candidate.ProjectGenreIds([16]);
        candidate.ProjectSourceGenres(["Animation"]);
        candidate.KnownKeywords = ["future"];
        candidate.TitleMetadata = new() { TmdbId = 73, FetchedAtUtc = reference.AddSeconds(1), GenreIds = [16], Keywords = ["future"] };
        var genres = new Dictionary<string, double> { [ActionGenre] = 1 };
        var context = new ExternalCandidateFeatureBuilder.Context
        {
            ReferenceTimeUtc = reference, MetadataAtReference = new Dictionary<(int, string), TitleMetadataSnapshot?> { [(73, "movie")] = null },
            GenrePreferences = genres, PreferredPeople = [], GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile),
            User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile, reference) with { Tags = new(StringComparer.OrdinalIgnoreCase) { "supplier" } }
        };
        var features = ExternalCandidateFeatureBuilder.Build(candidate, context);
        Assert.Equal(1, features.GenreCount);
        Assert.Equal(1, features.GenreSimilarity);
        Assert.Equal(1, features.TagSimilarity);
    }

    [Fact]
    public void PartialSamePassEnrichmentCannotExpirePinnedProducerEvidenceOrAdmitAnUnwitnessedFutureCompany()
    {
        var reference = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var initial = new TitleMetadataSnapshot
        {
            TmdbId = 73, MediaType = "tv", ObservationScope = "current-scope", FetchedAtUtc = reference.AddDays(-30).AddSeconds(1),
            ProductionCompanies = [new("tmdb", "production-company", 1, "Studio A")]
        };
        var profile = new UserWatchProfile
        {
            WatchedItems = [new() { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = reference.AddDays(-1), Genres = [ActionGenre], TitleMetadata = initial with { TmdbId = 74, MediaType = "movie", FetchedAtUtc = reference.AddMinutes(-1) } }]
        };
        var observed = initial with { FetchedAtUtc = reference.AddSeconds(5), ProductionCompanies = null, Overview = "A fresh synopsis" };
        var genres = new Dictionary<string, double> { [ActionGenre] = 1 };
        var context = new ExternalCandidateFeatureBuilder.Context
        {
            ReferenceTimeUtc = reference, MetadataObservedThroughUtc = reference.AddSeconds(10), MetadataObservationScope = "current-scope",
            MetadataAcquisitions = new HashSet<TitleMetadataSnapshot> { observed },
            MetadataAtReference = new Dictionary<(int, string), TitleMetadataSnapshot?> { [(73, "tv")] = initial },
            GenrePreferences = genres, PreferredPeople = [], GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile),
            User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile, reference)
        };
        var candidate = new TmdbDiscoverItem { Id = 73, MediaType = "tv", GenreIds = [ActionTmdbGenreId], TitleMetadata = observed };
        var features = ExternalCandidateFeatureBuilder.Build(candidate, context);
        Assert.True(features.HasProducerMetadata);
        Assert.True(features.StudioMatch);
        candidate.TitleMetadata = observed with { FetchedAtUtc = reference.AddSeconds(11), ProductionCompanies = [new("tmdb", "production-company", 99, "Unwitnessed company")] };
        Assert.Equal(features.ToVector(), ExternalCandidateFeatureBuilder.Build(candidate, context).ToVector());
        var expired = context with { MetadataAtReference = new Dictionary<(int, string), TitleMetadataSnapshot?> { [(73, "tv")] = initial with { FetchedAtUtc = reference.AddDays(-30) } } };
        Assert.False(ExternalCandidateFeatureBuilder.Build(candidate, expired).HasProducerMetadata);
    }

    [Theory]
    [InlineData("witness", true)]
    [InlineData("cache", false)]
    [InlineData("future", false)]
    [InlineData("scope", false)]
    [InlineData("historical", false)]
    [InlineData("before-expiry", true)]
    [InlineData("exact-expiry", false)]
    [InlineData("after-expiry", false)]
    public void PostReferenceProducerEvidenceRequiresBoundedSameScopeAcquisitionProof(string kind, bool available)
    {
        ArgumentNullException.ThrowIfNull(kind);
        var reference = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var observedThrough = reference.AddSeconds(10);
        var metadata = new TitleMetadataSnapshot
        {
            TmdbId = 73, MediaType = "tv", ObservationScope = "current-scope", FetchedAtUtc = kind == "future" ? observedThrough.AddSeconds(1) : reference.AddSeconds(5),
            ProductionCompanies = [new("tmdb", "production-company", 1, "Studio A")], ProductionCountries = ["JP"], SeriesLifecycle = "Ended"
        };
        if (kind.EndsWith("expiry", StringComparison.Ordinal))
        {
            var offset = kind switch { "before-expiry" => 1, "after-expiry" => -1, _ => 0 };
            metadata = metadata with { FetchedAtUtc = reference.AddDays(-30).AddSeconds(offset) };
        }
        var profile = new UserWatchProfile
        {
            WatchedItems = [new() { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = reference.AddDays(-1), Genres = [ActionGenre], Studios = ["Studio A"], TitleMetadata = metadata with { TmdbId = 74, MediaType = "movie", FetchedAtUtc = reference.AddMinutes(-1) } }]
        };
        var genres = new Dictionary<string, double> { [ActionGenre] = 1 };
        var context = new ExternalCandidateFeatureBuilder.Context
        {
            ReferenceTimeUtc = reference, MetadataObservedThroughUtc = observedThrough,
            MetadataCutoffUtc = kind == "historical" ? reference : null,
            MetadataObservationScope = kind == "scope" ? "different-scope" : "current-scope",
            MetadataAcquisitions = kind == "cache" ? [] : new HashSet<TitleMetadataSnapshot> { metadata },
            GenrePreferences = genres, PreferredPeople = [], AverageYear = 2026,
            GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile),
            User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile, reference)
        };
        var candidate = new TmdbDiscoverItem { Id = 73, MediaType = "tv", GenreIds = [ActionTmdbGenreId], FirstAirDate = reference.AddDays(-10), TitleMetadata = metadata };
        var features = ExternalCandidateFeatureBuilder.Build(candidate, context);
        Assert.Equal(available, features.HasProducerMetadata);
        Assert.Equal(available, features.StudioMatch);
        Assert.Equal(available, features.IsExternalFeatureKnown(FeatureIndex.ProductionLocationAffinity));
        Assert.Equal(available, features.IsExternalFeatureKnown(FeatureIndex.SeriesCompletability));
        Assert.Equal(ContentScoring.ComputeRecencyScore(reference.AddDays(-10), reference), features.RecencyScore);
        Assert.Equal(features.ToVector(), ExternalCandidateFeatureBuilder.Build(candidate, context with { }).ToVector());
        candidate.TitleMetadata = TitleMetadataMerger.WithSeerrObservation(metadata, null, observedThrough);
        Assert.Equal(features.ToVector(), ExternalCandidateFeatureBuilder.Build(candidate, context).ToVector());
        Assert.Equal(reference.AddDays(-1), profile.WatchedItems[0].LastPlayedDate);
        if (!kind.EndsWith("expiry", StringComparison.Ordinal)) Assert.False(ExternalCandidateFeatureBuilder.Build(candidate, context with { MetadataObservedThroughUtc = null }).HasProducerMetadata);
        if (available) Assert.True(features.ProducerAffinity > 0);
    }

    [Fact]
    public void CapturedReferenceTimeMakesRecencyAndMetadataFreshnessReplayDeterministic()
    {
        var reference = new DateTime(2020, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile();
        var genres = new Dictionary<string, double> { [ActionGenre] = 1 };
        var context = new ExternalCandidateFeatureBuilder.Context
        {
            ReferenceTimeUtc = reference, GenrePreferences = genres, PreferredPeople = [], AverageYear = 2020,
            GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile),
            User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile, reference) with { Countries = new() { ["JP"] = 1 } }
        };
        var candidate = new TmdbDiscoverItem
        {
            Id = 73, MediaType = "tv", GenreIds = [ActionTmdbGenreId], FirstAirDate = reference.AddDays(-10), Popularity = 180,
            TitleMetadata = new() { TmdbId = 73, MediaType = "tv", FetchedAtUtc = reference.AddDays(-5), SeriesLifecycle = "Ended", ProductionCountries = ["JP"] }
        };
        var first = ExternalCandidateFeatureBuilder.Build(candidate, context);
        var replay = ExternalCandidateFeatureBuilder.Build(candidate, context with { });
        Assert.Equal(first.ToVector(), replay.ToVector());
        Assert.Equal(ContentScoring.ComputeRecencyScore(reference.AddDays(-10), reference), first.RecencyScore);
        Assert.Equal(1, first.SeriesCompletability);
        Assert.Equal(1, first.ProductionLocationAffinity);
        Assert.True(first.IsExternalFeatureKnown(FeatureIndex.ProductionLocationAffinity));
        Assert.Equal(.9, first.PopularityScore);
        Assert.Equal(0, first.ToModelVector(null, 1)[16]);

        var expired = ExternalCandidateFeatureBuilder.Build(candidate, context with { ReferenceTimeUtc = reference.AddDays(31) });
        Assert.False(expired.IsExternalFeatureKnown(FeatureIndex.SeriesCompletability));
        Assert.False(expired.IsExternalFeatureKnown(FeatureIndex.ProductionLocationAffinity));
        Assert.Equal(.5, expired.SeriesCompletability);
        Assert.NotEqual(first.RecencyScore, expired.RecencyScore);
    }

    // Argument guards

    [Fact]
    public void Build_NullCandidate_Throws()
    {
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);
        Assert.Throws<ArgumentNullException>(() =>
            ExternalCandidateFeatureBuilder.Build(
                candidate: null!,
                prefs,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                2015.0,
                exposure));
    }

    [Fact]
    public void Build_NullGenrePreferences_Throws()
    {
        var candidate = MinimalCandidate();
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);
        Assert.Throws<ArgumentNullException>(() =>
            ExternalCandidateFeatureBuilder.Build(
                candidate,
                genrePreferences: null!,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                2015.0,
                exposure));
    }

    [Fact]
    public void Build_NullPreferredPeople_Throws()
    {
        var candidate = MinimalCandidate();
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);
        Assert.Throws<ArgumentNullException>(() =>
            ExternalCandidateFeatureBuilder.Build(
                candidate,
                prefs,
                preferredPeople: null!,
                2015.0,
                exposure));
    }

    [Fact]
    public void Build_NullGenreExposure_Throws()
    {
        var candidate = MinimalCandidate();
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        Assert.Throws<ArgumentNullException>(() =>
            ExternalCandidateFeatureBuilder.Build(
                candidate,
                prefs,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                2015.0,
                genreExposure: null!));
    }

    // Defensive comparer rebuild

    [Fact]
    public void Build_PreferredPeopleWithCaseSensitiveComparer_RebuildsAsIgnoreCase()
    {
        // BUG GUARD: TMDb returns names like "leonardo dicaprio" while the profile stores "Leonardo DiCaprio".
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);
        var caseSensitivePeople = new HashSet<string>(StringComparer.Ordinal)
        {
            "Leonardo DiCaprio"
        };

        var candidate = MinimalCandidate();
        candidate.KnownPeople = ["leonardo dicaprio"]; // lower-case from TMDb

        var features = ExternalCandidateFeatureBuilder.Build(
            candidate,
            prefs,
            caseSensitivePeople,
            2015.0,
            exposure);

        // With the rebuild the case-insensitive match yields 1 overlap out of Min(5,1)=1
        // -> PeopleSimilarity = 1.0. Without it, the value would collapse to 0.0.
        Assert.Equal(1.0, features.PeopleSimilarity, 6);
    }

    // EffectiveReleaseDate handling

    [Fact]
    public void Build_CandidateWithoutReleaseDate_UsesNeutralRecencyAndNullYearProximity()
    {
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);

        var candidate = new TmdbDiscoverItem
        {
            Id = 700,
            MediaType = "movie",
            Title = "Missing Date",
            GenreIds = [ActionTmdbGenreId],
            VoteAverage = 7.0,
            Popularity = 50.0
            // ReleaseDate NOT set -> EffectiveReleaseDate = null
        };

        var features = ExternalCandidateFeatureBuilder.Build(
            candidate,
            prefs,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            2015.0,
            exposure);

        // RecencyScore falls back to neutral 0.5 when the candidate has no release date.
        Assert.Equal(0.5, features.RecencyScore, 6);
        // YearProximityScore is invoked with null -> should NOT throw and must produce a
        // finite score (the underlying ContentScoring.ComputeYearProximity contract).
        Assert.True(double.IsFinite(features.YearProximityScore));
    }

    [Fact]
    public void Build_TvCandidateUsesFirstAirDateForRecency()
    {
        // BUG GUARD: TV items typically have FirstAirDate populated while ReleaseDate is empty. The TmdbDiscoverItem.EffectiveReleaseDate property falls back to FirstAirDate - this test locks the contract that a TV item DOES receive a non-neutral recency signal (i.e.
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);

        // Two candidates with different FirstAirDate values so we can prove the score varies with the date - that alone forces the non-null branch through and rules out "always returns 0.5" regressions.
        var recent = new TmdbDiscoverItem
        {
            Id = 701,
            MediaType = "tv",
            Name = "Recent TV",
            GenreIds = [ActionTmdbGenreId],
            VoteAverage = 7.0,
            Popularity = 100.0,
            FirstAirDate = DateTime.UtcNow.AddMonths(-1)
        };

        var old = new TmdbDiscoverItem
        {
            Id = 702,
            MediaType = "tv",
            Name = "Old TV",
            GenreIds = [ActionTmdbGenreId],
            VoteAverage = 7.0,
            Popularity = 100.0,
            FirstAirDate = DateTime.UtcNow.AddYears(-15)
        };

        var recentFeatures = ExternalCandidateFeatureBuilder.Build(
            recent, prefs, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 2015.0, exposure);
        var oldFeatures = ExternalCandidateFeatureBuilder.Build(
            old, prefs, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 2015.0, exposure);

        Assert.True(recentFeatures.IsSeries);
        Assert.True(oldFeatures.IsSeries);
        // The recent TV MUST score strictly higher than the ancient one - that proves
        // FirstAirDate was consulted (rather than both falling through to a constant).
        Assert.True(
            recentFeatures.RecencyScore > oldFeatures.RecencyScore,
            $"recent ({recentFeatures.RecencyScore}) should score higher than old ({oldFeatures.RecencyScore})");
    }

    [Fact]
    public void Build_MediaTypeCaseInsensitive_TreatsUpperCaseTvAsSeries()
    {
        // The `IsSeries` computation uses OrdinalIgnoreCase - verify the branch by feeding
        // a payload with an unusual casing that a strict-equality regression would miss.
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);

        var candidate = new TmdbDiscoverItem
        {
            Id = 702,
            MediaType = "TV", // uppercase - spec allows either case
            Name = "Uppercase TV",
            GenreIds = [ActionTmdbGenreId],
            VoteAverage = 7.0,
            Popularity = 50.0,
            FirstAirDate = DateTime.UtcNow.AddYears(-2)
        };

        var features = ExternalCandidateFeatureBuilder.Build(
            candidate,
            prefs,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            2015.0,
            exposure);

        Assert.True(features.IsSeries);
    }

    // ComputePeopleSimilarity guard branches

    [Fact]
    public void Build_EmptyPreferredPeople_YieldsZeroPeopleSimilarity()
    {
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);

        var candidate = MinimalCandidate();
        candidate.KnownPeople = ["Some Actor", "Some Director"];

        var features = ExternalCandidateFeatureBuilder.Build(
            candidate,
            prefs,
            preferredPeople: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            2015.0,
            exposure);

        Assert.Equal(0.0, features.PeopleSimilarity, 6);
    }

    [Fact]
    public void Build_NullKnownPeople_YieldsZeroPeopleSimilarity()
    {
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);

        var candidate = MinimalCandidate();
        candidate.KnownPeople = null; // unenriched candidate

        var features = ExternalCandidateFeatureBuilder.Build(
            candidate,
            prefs,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alice", "Bob" },
            2015.0,
            exposure);

        Assert.Equal(0.0, features.PeopleSimilarity, 6);
    }

    [Fact]
    public void Build_EmptyKnownPeople_YieldsZeroPeopleSimilarity()
    {
        var profile = BuildProfile();
        var prefs = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(prefs, profile);

        var candidate = MinimalCandidate();
        candidate.KnownPeople = []; // enriched but no people returned

        var features = ExternalCandidateFeatureBuilder.Build(
            candidate,
            prefs,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alice" },
            2015.0,
            exposure);

        Assert.Equal(0.0, features.PeopleSimilarity, 6);
    }

    // ComputePeopleSimilarityFromNames branch coverage

    [Fact]
    public void ComputePeopleSimilarityFromNames_NullNames_ReturnsZero()
    {
        var result = ExternalCandidateFeatureBuilder.ComputePeopleSimilarityFromNames(
            knownPeople: null,
            preferredPeople: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alice" });
        Assert.Equal(0.0, result, 6);
    }

    [Fact]
    public void ComputePeopleSimilarityFromNames_EmptyPreferred_ReturnsZero()
    {
        var result = ExternalCandidateFeatureBuilder.ComputePeopleSimilarityFromNames(
            knownPeople: ["Alice"],
            preferredPeople: new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(0.0, result, 6);
    }

    [Fact]
    public void ComputePeopleSimilarityFromNames_FiltersWhitespaceAndDedupes()
    {
        // "Alice" appears three times (director credit, writer credit, executive-producer credit) - a naive Count() would double-boost the score.
        var preferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alice", "Bob", "Carol", "Dan", "Eve" };
        string[] known = ["Alice", "alice", "ALICE", "   ", "", "Bob"];

        var result = ExternalCandidateFeatureBuilder.ComputePeopleSimilarityFromNames(known, preferred);

        // 2 distinct matches (Alice, Bob) out of Min(5, 5) = 5 -> 2/5 = 0.4
        Assert.Equal(0.4, result, 6);
    }

    [Fact]
    public void ComputePeopleSimilarityFromNames_SmallPreferredSet_UsesMinCap()
    {
        // The formula divides by Min(preferred.Count, MinPeopleForFullScore=5). A user
        // with only 2 preferred people gets full score (1.0) after 2 matches.
        var preferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alice", "Bob" };
        string[] known = ["Alice", "Bob"];

        var result = ExternalCandidateFeatureBuilder.ComputePeopleSimilarityFromNames(known, preferred);

        Assert.Equal(1.0, result, 6);
    }

    // Test helpers

    private static TmdbDiscoverItem MinimalCandidate() =>
        new()
        {
            Id = 1,
            MediaType = "movie",
            Title = "Test",
            GenreIds = [ActionTmdbGenreId],
            VoteAverage = 5.0,
            Popularity = 10.0
        };

    private static UserWatchProfile BuildProfile()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid() };
        for (var i = 0; i < 5; i++)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                Played = true,
                LastPlayedDate = DateTime.UtcNow.AddDays(-i),
                Genres = [ActionGenre],
                Year = 2015
            });
        }
        return profile;
    }
}
