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
