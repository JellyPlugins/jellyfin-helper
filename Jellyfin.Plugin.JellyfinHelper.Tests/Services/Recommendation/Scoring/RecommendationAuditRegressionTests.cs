using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Prediction-input and per-user integration regressions from the complete recommendation audit.</summary>
public sealed class RecommendationAuditRegressionTests
{
    [Fact]
    public void CurrentExternalInputsAndHeuristicDoNotDependOnAnotherModelsMeans()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        var candidate = new TmdbDiscoverItem { Id = 123, GenreIds = [18] };
        var genres = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var exposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile);
        var firstMeans = Enumerable.Repeat(.1, 41).ToArray();
        var secondMeans = Enumerable.Repeat(.9, 41).ToArray();
        var first = ExternalCandidateFeatureBuilder.Build(candidate, genres, [], 2020, exposure, profile, firstMeans);
        var second = ExternalCandidateFeatureBuilder.Build(candidate, genres, [], 2020, exposure, profile, secondMeans);

        Assert.Equal(first.ToVector(), second.ToVector());
        Assert.Equal(.5, first.CombinedCriticScore);
        Assert.Equal(.5, first.CollaborativeScore);
        Assert.Equal(HeuristicScoringStrategy.ScoreRaw(first), HeuristicScoringStrategy.ScoreRaw(second), 12);
        Assert.Equal(.1, first.ToModelVector(firstMeans)[(int)FeatureIndex.CombinedCriticScore]);
        Assert.Equal(.9, first.ToModelVector(secondMeans)[(int)FeatureIndex.CombinedCriticScore]);
        Assert.Equal(first.ToVector(), second.ToVector());
    }

    [Fact]
    public void UndatedOpinionsAreNotRedatedByCacheRotationOrOtherUsers()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", IsFavorite = true, UserRating = 8, Genres = ["Drama"] }] };
        var old = new RecommendationResult { UserId = user, GeneratedAt = now.AddDays(-131) };
        var fresh = new RecommendationResult { UserId = user, GeneratedAt = now.AddDays(-5) };
        var other = new RecommendationResult { UserId = Guid.NewGuid(), GeneratedAt = now.AddDays(-200) };
        var first = Assert.Single(TrainingDataBuilder.BuildExamples([old], [profile], now, TestContext.Current.CancellationToken).Examples);
        var second = Assert.Single(TrainingDataBuilder.BuildExamples([fresh, other], [profile], now, TestContext.Current.CancellationToken).Examples);

        Assert.Equal(first.ObservationId, second.ObservationId);
        Assert.Equal(first.GeneratedAtUtc, second.GeneratedAtUtc);
        Assert.Equal(first.ComputeEffectiveWeight(now), second.ComputeEffectiveWeight(now));
        Assert.Equal(DateTime.UnixEpoch, first.GeneratedAtUtc);
    }

    [Fact]
    public void KnownWriterEvidenceCanPersonalizeACandidateWithoutGenresOrActorPreferences()
    {
        var now = DateTime.UtcNow;
        var person = new PersonCredit { Name = "Writer", Kind = PersonKind.Writer, Identities = [new("tmdb", "314")] };
        CreditMetadataSnapshot Credits(int id) => new()
        {
            TmdbId = id, MediaType = "movie",
            Cast = new() { People = [], Complete = true, AcquiredAtUtc = now.AddDays(-5) },
            Crew = new() { People = [person], Complete = true, AcquiredAtUtc = now.AddDays(-5) }
        };
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-4), Credits = Credits(456) }] };
        var context = Context(profile);
        var candidate = new TmdbDiscoverItem { Id = 123, Credits = Credits(123) };
        var features = ExternalCandidateFeatureBuilder.Build(candidate, context);

        Assert.True(features.HasWriterMetadata);
        Assert.False(features.HasWriterGenreMetadata);
        Assert.True(features.WriterAffinity > 0);
        Assert.True(features.IsExternalFeatureKnown(FeatureIndex.WriterAffinity));
        Assert.Equal(features.WriterAffinity, features.ToModelVector(Enumerable.Repeat(.37, CandidateFeatures.FeatureCount).ToArray())[(int)FeatureIndex.WriterAffinity]);
        Assert.True(HasPersonalEvidence(candidate, features, context));
    }

    [Theory]
    [InlineData("JP", 1)]
    [InlineData("US", 0)]
    public void ObservedCountryMatchesAndNonmatchesAreNotModelImputations(string country, double expected)
    {
        var now = DateTime.UtcNow;
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new()
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = now.AddDays(-4), ProductionCountries = ["Japan"],
            Credits = new() { ProductionCountries = ["JP"], CountriesAcquiredAtUtc = now.AddDays(-5) }
        }] };
        var context = Context(profile);
        var candidate = new TmdbDiscoverItem { Id = 123, TitleMetadata = new() { TmdbId = 123, ProductionCountries = [country], FetchedAtUtc = now.AddDays(-1) } };
        var features = ExternalCandidateFeatureBuilder.Build(candidate, context);

        Assert.Equal(expected, features.ProductionLocationAffinity);
        Assert.True(features.IsExternalFeatureKnown(FeatureIndex.ProductionLocationAffinity));
        Assert.Equal(expected, features.ToModelVector(Enumerable.Repeat(.7, 41).ToArray())[(int)FeatureIndex.ProductionLocationAffinity]);
        Assert.True(HasPersonalEvidence(candidate, features, context));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(CandidateFeatures.CurrentFeatureDerivationVersion)]
    public void LearnedChallengersBorrowOnlyCompatibleExplicitTrainingPriors(int priorVersion)
    {
        var seed = LearnedScoringStrategy.FromAcceptedParameters(new LearnedScoringStrategy.WeightsData { Version = 6, Weights = new double[41], Bias = .9, TrainingGeneration = 17 });
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), ownsNeural: false);
        ensemble.InitializeTrainingPrior(seed, priorVersion);
        var row = new TrainingExample { Features = new() { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion }, IsObserved = true, HasStableObservationId = true };
        var context = typeof(EnsembleScoringStrategy).GetMethod("PrepareChallengers", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(ensemble, [new[] { row }, null, DateTime.UtcNow])!;
        var challenger = (LearnedScoringStrategy)context.GetType().GetProperty("Learned")!.GetValue(context)!;
        Assert.Equal(priorVersion == CandidateFeatures.CurrentFeatureDerivationVersion ? .9 : new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters().Bias, challenger.CapturePredictionSnapshot().ExportParameters().Bias);
        Assert.Equal(.9, seed.CapturePredictionSnapshot().ExportParameters().Bias);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(CandidateFeatures.CurrentFeatureDerivationVersion)]
    public void NeuralChallengersUseTheirOwnProvenanceNotANewerLearnedPublication(int neuralVersion)
    {
        using var source = new NeuralScoringStrategy();
        typeof(NeuralScoringStrategy).GetField("_trainingGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(source, 17);
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), source);
        var prediction = new AcceptedPrediction(new HeuristicScoringStrategy(1), new LearnedScoringStrategy().CapturePredictionSnapshot(), source.CapturePredictionSnapshot(neuralVersion), new AdmissionMixture(.5, .1), .3, CandidateFeatures.CurrentFeatureDerivationVersion);
        typeof(EnsembleScoringStrategy).GetField("_acceptedPrediction", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ensemble, prediction);
        using var challenger = (NeuralScoringStrategy)typeof(EnsembleScoringStrategy).GetMethod("CreateNeuralChallenger", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(ensemble, [true, CandidateFeatures.CurrentFeatureDerivationVersion])!;
        Assert.Equal(neuralVersion == CandidateFeatures.CurrentFeatureDerivationVersion ? 17 : 0, challenger.TrainingGeneration);
        Assert.Equal(17, source.TrainingGeneration);
    }

    [Fact]
    public void AliasMaturityCannotCountTheSamePreviouslyObservedTitleTwice()
    {
        using var ensemble = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(1), ownsNeural: false);
        var original = Guid.NewGuid();
        var root = Guid.NewGuid();
        var tracked = (HashSet<Guid>)typeof(EnsembleScoringStrategy).GetField("_observedTrainingIds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(ensemble)!;
        tracked.UnionWith([original, root]);
        var row = new TrainingExample { Features = new() { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion }, ObservationId = root, ObservationAliases = [original, root], IsObserved = true, HasStableObservationId = true };
        typeof(EnsembleScoringStrategy).GetMethod("PrepareChallengers", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(ensemble, [new[] { row }, null, DateTime.UtcNow]);
        Assert.Equal(root, Assert.Single(tracked));
        Assert.Equal(1, ensemble.GetDiagnosticsSnapshot().TrainingExampleCount);
    }

    [Theory]
    [InlineData("movie", "2026-03-12")]
    [InlineData("tv", "2026-05-18")]
    [InlineData("movie", "")]
    [InlineData("tv", null)]
    [InlineData("movie", "malformed")]
    public void ActualReleaseDetailsReplaceYearOnlyPrecisionWithoutAcceptingMalformedDates(string type, string? supplied)
    {
        var original = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var candidate = new TmdbDiscoverItem { Id = 123, MediaType = type, SourceYear = 2026, ReleaseDateFromYear = true, ReleaseDate = type == "movie" ? original : null, FirstAirDate = type == "tv" ? original : null };
        var detail = new SeerrMediaDetailResponse { ReleaseDate = type == "movie" ? supplied : null, FirstAirDate = type == "tv" ? supplied : null };
        typeof(SeerrDiscoveryService).GetMethod("ApplyReleaseMetadata", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [candidate, detail]);
        var unchanged = supplied is null or "malformed";
        Assert.Equal(unchanged, candidate.ReleaseDateFromYear);
        DateTime? expectedRelease = original;
        if (!unchanged) expectedRelease = supplied == "" ? null : DateTime.Parse(supplied!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        Assert.Equal(expectedRelease, candidate.EffectiveReleaseDate);
        var features = ExternalCandidateFeatureBuilder.Build(candidate, Context(new UserWatchProfile()));
        Assert.Equal(!unchanged && supplied != "", features.HasRecencyMetadata);
        Assert.True(features.HasYearMetadata);
        if (unchanged) Assert.Equal(.5, features.RecencyScore);
    }

    private static ExternalCandidateFeatureBuilder.Context Context(UserWatchProfile profile)
    {
        var genres = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        return new()
        {
            GenrePreferences = genres, PreferredPeople = [], GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile),
            User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile), WatchedCollections = new Dictionary<int, int>()
        };
    }

    private static bool HasPersonalEvidence(TmdbDiscoverItem candidate, CandidateFeatures features, ExternalCandidateFeatureBuilder.Context context)
        => (bool)typeof(SeerrDiscoveryService).GetMethod("HasCandidatePersonalEvidence", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [candidate, features, context])!;
}
