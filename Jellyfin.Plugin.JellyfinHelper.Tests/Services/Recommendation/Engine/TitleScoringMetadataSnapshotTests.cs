using System.Collections.Immutable;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>Exact numeric prediction snapshots and truthful unknown historical availability.</summary>
public sealed class TitleScoringMetadataSnapshotTests
{
    private static readonly DateTime Prediction = new(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AnExplicitUnknownNativeLifecycleIsNotReplacedByAProvidersConfidentState()
    {
        const string native = "unrecognized-native-state";
        var identity = new TitleMetadataSnapshot { TmdbId = 77, MediaType = "tv" };
        var provider = identity with { SeriesLifecycle = "Ended", FetchedAtUtc = Prediction.AddDays(-1) };
        Assert.Equal(native, ContentAffinityResolver.ResolveSeriesStatus(native, provider, identity, Prediction));
        Assert.Equal("Ended", provider.SeriesLifecycle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LeanNumericEvidenceKeepsEachSourcesOriginalIdentityInsteadOfBorrowingALaterProvidersAnchor(bool independentlyIdentified)
    {
        var acquired = Prediction.AddDays(1);
        var older = Prediction.AddDays(-1);
        var primary = new TitleMetadataSnapshot
        {
            TmdbId = 77, TvdbId = 123, MediaType = "tv", Source = "seerr", FetchedAtUtc = acquired,
            Keywords = ["large provider payload " + new string('x', 8192)], Overview = "not numeric evidence"
        };
        var supplemental = new TitleMetadataSnapshot
        {
            TmdbId = independentlyIdentified ? 77 : 0, TvdbId = 123, MediaType = "tv", Source = "sonarr",
            Year = 2010, CommunityRating = 8, FetchedAtUtc = independentlyIdentified ? older : acquired,
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty
                .Add(nameof(TitleMetadataSnapshot.Year), older)
                .Add(nameof(TitleMetadataSnapshot.CommunityRating), older)
                .Add(nameof(TitleMetadataSnapshot.TvdbId), acquired)
        };
        var combined = TitleMetadataMerger.Combine([primary, supplemental]);
        var native = new TitleScoringMetadataSnapshot { SourceItemId = Guid.NewGuid(), IsSeries = true, TmdbId = 77, AcquiredAtUtc = acquired };
        var captured = native.WithSupplement(combined);

        Assert.Equal(2010, captured.ObservedYear(acquired));
        Assert.Equal(independentlyIdentified ? 2010 : null, captured.ObservedYear(Prediction));
        Assert.Equal(independentlyIdentified ? 8f : null, captured.ObservedCommunityRating(Prediction));
        var evidence = Assert.IsType<TitleMetadataSnapshot>(captured.SupplementalEvidence);
        var observations = Assert.IsType<ImmutableArray<TitleMetadataSnapshot>>(evidence.SourceObservations);
        Assert.Equal(2, observations.Length);
        Assert.All(observations, source =>
        {
            Assert.Null(source.Keywords);
            Assert.Null(source.Overview);
            Assert.Null(source.Credits);
            Assert.Null(source.SourceObservations);
        });
        Assert.Equal(older, observations.Single(source => source.Source == "sonarr").FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Year)]);
        Assert.NotNull(primary.Keywords);
        Assert.Equal(acquired, native.AcquiredAtUtc);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("no-identity")]
    [InlineData("wrong-title")]
    [InlineData("wrong-type")]
    [InlineData("undated-native")]
    [InlineData("undated-provider")]
    [InlineData("future-provider")]
    [InlineData("expired-provider")]
    public void UnavailableOrUnverifiedNumericSupplementsNeverReplaceUnknownOrNativeValues(string boundary)
    {
        var native = new TitleScoringMetadataSnapshot { SourceItemId = Guid.NewGuid(), TmdbId = boundary == "no-identity" ? 0 : 77, AcquiredAtUtc = boundary == "undated-native" ? DateTime.UnixEpoch : Prediction };
        TitleMetadataSnapshot? provider = new()
        {
            TmdbId = boundary == "wrong-title" ? 99 : 77, MediaType = boundary == "wrong-type" ? "tv" : "movie",
            Year = 2010, CommunityRating = 8, PremiereDate = Prediction.AddYears(-1),
            FetchedAtUtc = boundary switch { "undated-provider" => default, "future-provider" => Prediction.AddDays(1), "expired-provider" => Prediction.AddDays(-31), _ => Prediction.AddDays(-1) }
        };
        if (boundary == "null") provider = null;
        var captured = native.WithSupplement(provider);
        Assert.Same(native, captured);
        Assert.Null(captured.ObservedYear(Prediction));
        Assert.Null(captured.ObservedCommunityRating(Prediction));
        Assert.Null(captured.ObservedPremiere(Prediction));
    }

    [Fact]
    public void AValidNativeZeroAndItsActualYearAndPremiereStayAuthoritativeOverProviderNumerics()
    {
        var native = new TitleScoringMetadataSnapshot
        {
            SourceItemId = Guid.NewGuid(), TmdbId = 77, AcquiredAtUtc = Prediction, CommunityRating = 0,
            Year = 2000, PremiereDate = Prediction.AddYears(-20)
        };
        var captured = native.WithSupplement(new TitleMetadataSnapshot
        {
            TmdbId = 77, Year = 2010, CommunityRating = 8, PremiereDate = Prediction.AddYears(-10), FetchedAtUtc = Prediction.AddDays(-1)
        });
        Assert.Equal(0f, captured.ObservedCommunityRating(Prediction));
        Assert.Equal(2000, captured.ObservedYear(Prediction));
        Assert.Equal(native.PremiereDate, captured.ObservedPremiere(Prediction));
        Assert.Null(captured.SupplementalCommunityRating);
        Assert.Null(captured.SupplementalYear);
        Assert.Null(captured.SupplementalPremiereDate);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public void NumericSupplementsRequireACommonIdentityAtTheAcquisitionBoundary(int linkDays, bool expected)
    {
        var native = new TitleScoringMetadataSnapshot { SourceItemId = Guid.NewGuid(), IsSeries = true, TvdbId = 123, AcquiredAtUtc = Prediction };
        var provider = new TitleMetadataSnapshot
        {
            TmdbId = 77, TvdbId = 123, MediaType = "tv", Year = 2010, CommunityRating = 8, FetchedAtUtc = Prediction.AddDays(-1),
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty
                .Add(nameof(TitleMetadataSnapshot.TvdbId), Prediction.AddDays(linkDays))
                .Add(nameof(TitleMetadataSnapshot.Year), Prediction.AddDays(-1))
                .Add(nameof(TitleMetadataSnapshot.CommunityRating), Prediction.AddDays(-1))
        };
        var supplied = native.WithSupplement(provider);
        Assert.Equal(expected ? 2010 : null, supplied.ObservedYear(Prediction));
        Assert.Equal(expected ? 8f : null, supplied.ObservedCommunityRating(Prediction));
        Assert.Null(native.Year);
        Assert.Null(native.CommunityRating);
    }

    [Fact]
    public void EarlierProviderNumericsSurviveALaterNativeCaptureWithoutLeakingItsValues()
    {
        var movie = new Movie { Id = Guid.NewGuid(), CriticRating = 100, DateCreated = Prediction.AddDays(-20) };
        movie.ProviderIds["Tmdb"] = "77";
        var supplied = TitleScoringMetadataSnapshot.Capture(movie, Prediction.AddDays(1)).WithSupplement(new TitleMetadataSnapshot
        {
            TmdbId = 77, MediaType = "movie", Year = 2010, CommunityRating = 8, PremiereDate = Prediction.AddYears(-2), FetchedAtUtc = Prediction.AddDays(-1)
        });
        var row = new WatchedItemInfo { ItemId = movie.Id, ItemType = "Movie", ScoringMetadata = supplied };
        var historical = row.AtMetadataCutoff(Prediction);
        Assert.Equal(2010, historical.Year);
        Assert.Equal(8f, historical.CommunityRating);
        var features = new CandidateFeatures();
        TrainingFeatureComputer.ApplyNumericMetadata(features, historical.ScoringMetadata, Prediction, 2010);
        Assert.True(features.HasRatingMetadata);
        Assert.Equal(ContentScoring.ComputeCombinedCriticScore(8, null), features.CombinedCriticScore, 12);
        Assert.False(features.HasLibraryAddedMetadata);
        Assert.Equal(100, supplied.CriticRating);
        Assert.Equal(Prediction.AddDays(1), supplied.AcquiredAtUtc);
    }

    [Fact]
    public void NativeCaptureUsesActualCriticAndPremiereDataRatherThanTheYearMidpoint()
    {
        var movie = new Movie { Id = Guid.NewGuid(), CommunityRating = 8, CriticRating = 20, PremiereDate = Prediction.AddMonths(-10), DateCreated = Prediction.AddDays(-5), ProductionYear = 2026 };
        var snapshot = TitleScoringMetadataSnapshot.Capture(movie, Prediction.AddDays(-1));
        movie.CommunityRating = 1;
        movie.CriticRating = 100;
        movie.PremiereDate = Prediction;
        var features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion };
        TrainingFeatureComputer.ApplyNumericMetadata(features, snapshot, Prediction, 2026);
        Assert.Equal(.53, features.CombinedCriticScore, 12);
        Assert.Equal(ContentScoring.ComputeRecencyScore(snapshot.PremiereDate!.Value, Prediction), features.RecencyScore, 12);
        Assert.Equal(ContentScoring.ComputeRecencyScore(snapshot.DateCreated!.Value, Prediction), features.LibraryAddedRecency, 12);
        Assert.True(features.HasRatingMetadata);
        Assert.True(features.HasRecencyMetadata);
        Assert.Equal(1, features.YearProximityScore);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EpisodeYearsWithoutAnAvailableParentSnapshotRemainUnknown(bool parentLinked, bool episodeSnapshot)
    {
        var episode = new Episode { Id = Guid.NewGuid(), ProductionYear = 2026 };
        var row = new WatchedItemInfo
        {
            ItemId = episode.Id, ItemType = "Episode", SeriesId = parentLinked ? Guid.NewGuid() : null, Year = 2026,
            ScoringMetadata = episodeSnapshot ? TitleScoringMetadataSnapshot.Capture(episode, Prediction) : null
        };
        Assert.Null(row.AtMetadataCutoff(Prediction).Year);
        Assert.Equal(2026, row.Year);
    }

    [Fact]
    public void AnAcceptedParentSnapshotOverridesAStaleEpisodeYearWithoutMutatingItsCapturedRow()
    {
        var parent = new Series { Id = Guid.NewGuid(), ProductionYear = 2010 };
        var row = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = parent.Id, Year = 2026,
            ScoringMetadata = TitleScoringMetadataSnapshot.Capture(parent, Prediction)
        };
        Assert.Equal(2010, row.AtMetadataCutoff(Prediction).Year);
        Assert.Null(row.AtMetadataCutoff(Prediction.AddTicks(-1)).Year);
        Assert.Equal(2026, row.Year);
        Assert.Equal(2010, row.ScoringMetadata.Year);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FutureAndUndatedAcquisitionsStayUnknownAndUseOnlyTheFittingModelsMeans(bool undated)
    {
        var snapshot = new TitleScoringMetadataSnapshot { SourceItemId = Guid.NewGuid(), AcquiredAtUtc = undated ? default : Prediction.AddDays(1), CommunityRating = 10, CriticRating = 100, PremiereDate = Prediction.AddDays(-1), Year = 2026 };
        var features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion };
        TrainingFeatureComputer.ApplyNumericMetadata(features, snapshot, Prediction, 2026);
        Assert.False(features.HasRatingMetadata);
        Assert.False(features.HasRecencyMetadata);
        Assert.False(features.HasYearMetadata);
        Assert.Equal(.5, features.CombinedCriticScore);
        Assert.Equal(.5, features.RecencyScore);
        var original = features.ToVector();
        var model = features.ToModelVector(Enumerable.Repeat(.7, 41).ToArray());
        Assert.Equal(.7, model[(int)FeatureIndex.CombinedCriticScore]);
        Assert.Equal(.7, model[(int)FeatureIndex.RecencyScore]);
        Assert.Equal(original, features.ToVector());
    }

    [Fact]
    public void HistoricalRowsDoNotBorrowLaterNumericMetadataFromARefresh()
    {
        var item = Guid.NewGuid();
        var row = new WatchedItemInfo { ItemId = item, ItemType = "Movie", Year = 2026, CommunityRating = 10, ScoringMetadata = new() { SourceItemId = item, AcquiredAtUtc = Prediction.AddDays(1), CommunityRating = 10, Year = 2026 } };
        var historical = row.AtMetadataCutoff(Prediction);
        Assert.Null(historical.ScoringMetadata);
        Assert.Null(historical.CommunityRating);
        Assert.Null(historical.Year);
        Assert.NotNull(row.ScoringMetadata);
        Assert.Equal(2026, row.Year);
    }

    [Fact]
    public void RecordedPredictionsRetainTheirOriginalFeatureVectorsInsteadOfBeingReconstructed()
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var original = new CandidateFeatures { FeatureDerivationVersion = 2, CombinedCriticScore = .123, RecencyScore = .456 };
        var result = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult { UserId = user, GeneratedAt = Prediction, Recommendations = [new() { ItemId = item, ItemType = "Movie", ScoringFeatures = original }] };
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = item, ItemType = "Movie", Played = true, LastPlayedDate = Prediction.AddDays(1) }] };
        var row = Assert.Single(TrainingDataBuilder.BuildExamples([result], [profile], TestContext.Current.CancellationToken).Examples);
        Assert.Equal(original.ToVector(), row.Features.ToVector());
        Assert.Equal(2, row.Features.FeatureDerivationVersion);
        Assert.NotSame(original, row.Features);
    }
}
