using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

public sealed class EngineFeatureSnapshotTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnknownNativeTitleIdentityCannotBorrowAProviderIdAddedDuringScoring(bool batch, bool duringSelectedCapture)
    {
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/unknown-identity.mkv", Genres = ["Drama"] };
        double[]? scoringInput = null;
        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("unknown identity");
        strategy.SetupGet(value => value.NameKey).Returns("unknown identity");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns(() =>
        {
            if (!duringSelectedCapture) movie.ProviderIds["Tmdb"] = "999";
            return .8;
        });
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>())).Returns((CandidateFeatures features) =>
        {
            scoringInput = features.ToVector();
            if (duringSelectedCapture) movie.ProviderIds["Tmdb"] = "999";
            return new ScoreExplanation { FinalScore = .8 };
        });
        var harness = EngineTestFactory.Create(strategy.Object);
        using var lifetime = harness.Engine;
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), AccessibleItemIds = new HashSet<Guid> { movie.Id }, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(profile.UserId)).Returns((true, null));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(profile.UserId)).Returns(profile.AccessibleItemIds);
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie] : []);

        var result = batch
            ? Assert.Single(harness.Engine.GetAllRecommendations(1, TestContext.Current.CancellationToken))
            : Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken));
        var item = Assert.Single(result.Recommendations);
        Assert.Equal("999", movie.ProviderIds["Tmdb"]);
        Assert.Equal(0, item.TmdbId);
        Assert.Null(item.TitleMetadata);
        var numeric = Assert.IsType<TitleScoringMetadataSnapshot>(item.ScoringMetadata);
        Assert.Equal(0, numeric.TmdbId);
        Assert.Null(numeric.SupplementalEvidence);
        Assert.Equal(movie.Id, numeric.SourceItemId);
        var features = Assert.IsType<CandidateFeatures>(item.ScoringFeatures);
        Assert.Equal(scoringInput, features.ToVector());
        Assert.Equal(41, features.ToVector().Length);
        Assert.Equal(4, features.FeatureDerivationVersion);
        Assert.Equal(.8, item.Score);
        Assert.Equal(0, Assert.Single(result.RankingDiagnostics!.Entries).TmdbId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ProductionMetadataCapturePreservesCertificatePartitionsAndInvalidatesChangedSources(bool initialSkip, bool batch)
    {
        var configuration = new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SeerrUrl = "https://certificate-partition.example.test", SeerrApiKey = "synthetic", SeerrSkipCertificateValidation = initialSkip };
        var titles = new TitleMetadataCache();
        foreach (var skip in new[] { false, true })
        {
            configuration.SeerrSkipCertificateValidation = skip;
            titles.Store(configuration, new() { TmdbId = 101, MediaType = "movie", Source = "seerr", Keywords = [skip ? "skip" : "validate"], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        }

        configuration.SeerrSkipCertificateValidation = initialSkip;
        var harness = EngineTestFactory.Create(titleMetadataCache: titles);
        using var lifetime = harness.Engine;
        harness.ConfigService.Setup(service => service.GetConfiguration()).Returns(configuration);
        var movie = new Mock<Movie> { CallBase = true };
        movie.Object.Id = Guid.NewGuid();
        movie.Object.Path = "/media/certificate-partition.mkv";
        movie.Object.Genres = ["Drama"];
        movie.Object.ProviderIds["Tmdb"] = "101";
        var changeDuringScoring = false;
        movie.Setup(item => item.GetMediaStreams()).Callback(() =>
        {
            if (changeDuringScoring)
            {
                configuration.SeerrSkipCertificateValidation = !configuration.SeerrSkipCertificateValidation;
                changeDuringScoring = false;
            }
        }).Returns([]);
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie.Object] : []);
        RecommendationResult Generate() => batch ? Assert.Single(harness.Engine.GetAllRecommendations(1, TestContext.Current.CancellationToken)) : Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken));
        void AssertPartition(bool skip) => Assert.Equal(new[] { skip ? "skip" : "validate" }, Assert.Single(Generate().Recommendations).TitleMetadata!.Keywords!.Value);

        AssertPartition(initialSkip);
        AssertPartition(initialSkip);
        configuration.SeerrSkipCertificateValidation = !initialSkip;
        AssertPartition(!initialSkip);
        changeDuringScoring = true;
        Assert.Throws<InvalidOperationException>(() => Generate());
        AssertPartition(initialSkip);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void MismatchedOperatingPriorCannotClaimMlCoverageForCurrentEngineInputs(int priorDerivation)
    {
        var learned = new LearnedScoringStrategy();
        using var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(1), blendBounds: new(.6, .75, 1));
        ensemble.InitializeOperatingPrior(new AcceptedPrediction(ensemble.HeuristicStrategy, learned.CapturePredictionSnapshot(), null, new AdmissionMixture(.6, 0), 0, priorDerivation));
        var coverage = new MetadataCoverage();
        var harness = EngineTestFactory.CreateWithCoverage(coverage, ensemble);
        using var lifetime = harness.Engine;
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/legacy-prior-coverage.mkv", Genres = ["Drama"] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie] : []);
        Assert.Single(Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken)).Recommendations);
        Assert.Equal("library-selection:heuristic", Assert.Single(coverage.Capture()).Stage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SourceLanguageChangeDuringScoringCannotPublishCoverageForRejectedDelivery(bool batch)
    {
        var configuration = new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SeerrUrl = "https://scoring-language.example.test", SeerrApiKey = "key" };
        var server = new Mock<MediaBrowser.Controller.Configuration.IServerConfigurationManager>();
        var serverConfiguration = new MediaBrowser.Model.Configuration.ServerConfiguration { PreferredMetadataLanguage = "en" };
        server.SetupGet(manager => manager.Configuration).Returns(serverConfiguration);
        var titles = new TitleMetadataCache(server.Object);
        foreach (var language in new[] { "en", "de" })
        {
            titles.Store(configuration, new() { TmdbId = 101, MediaType = "movie", Source = "seerr", Keywords = [language], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) }, language);
        }

        var coverage = new MetadataCoverage();
        var harness = EngineTestFactory.CreateWithCoverage(coverage, titleMetadataCache: titles);
        using var lifetime = harness.Engine;
        harness.ConfigService.Setup(service => service.GetConfiguration()).Returns(configuration);
        var movie = new Mock<Movie> { CallBase = true };
        movie.Object.Id = Guid.NewGuid();
        movie.Object.Path = "/media/scoring-language.mkv";
        movie.Object.Genres = ["Drama"];
        movie.Object.ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "101" };
        movie.Setup(item => item.GetMediaStreams()).Callback(() => serverConfiguration.PreferredMetadataLanguage = "de").Returns([]);
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie.Object] : []);
        Assert.Throws<InvalidOperationException>(() =>
        {
            if (batch) harness.Engine.GetAllRecommendations(1, TestContext.Current.CancellationToken);
            else harness.Engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken);
        });
        Assert.Empty(coverage.Capture());
        var restored = Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken));
        Assert.Contains("de", Assert.Single(restored.Recommendations).TitleMetadata!.Keywords!.Value);
        Assert.Equal("library-selection:heuristic", Assert.Single(coverage.Capture()).Stage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealHeuristicAndColdStartSelectionsNeverClaimModelImputation(bool cold)
    {
        var coverage = new MetadataCoverage();
        var harness = EngineTestFactory.CreateWithCoverage(coverage);
        using var lifetime = harness.Engine;
        var profile = new UserWatchProfile { UserId = Guid.NewGuid() };
        if (!cold) profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] });
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/heuristic-coverage.mkv", Genres = ["Drama"] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie] : []);
        Assert.Single(Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken)).Recommendations);
        var frame = Assert.Single(coverage.Capture());
        Assert.Equal("library-selection:heuristic", frame.Stage);
        Assert.Equal(cold ? 0 : 1, frame.Vectors);
        Assert.All(frame.Raw, count => Assert.Equal(cold ? 0 : 1, count));
        Assert.All(frame.Imputed, count => Assert.Equal(0, count));
    }

    [Fact]
    public void ProductionProviderCaptureReadsLanguageOnceAndPinsItsSourceScopeAndUtcClock()
    {
        var configuration = new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SeerrUrl = "https://captured-language.example.test", SeerrApiKey = "key", SimklSourcingEnabled = true };
        var server = new Mock<MediaBrowser.Controller.Configuration.IServerConfigurationManager>();
        var languageReads = 0;
        server.SetupGet(manager => manager.Configuration).Returns(() => new MediaBrowser.Model.Configuration.ServerConfiguration { PreferredMetadataLanguage = ++languageReads == 1 ? "en" : "de" });
        var titles = new TitleMetadataCache(server.Object);
        var harness = EngineTestFactory.Create(titleMetadataCache: titles);
        using var lifetime = harness.Engine;
        harness.ConfigService.Setup(service => service.GetConfiguration()).Returns(configuration);
        var before = DateTime.UtcNow;
        var capture = typeof(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine).GetMethod("CaptureProviderLookup", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(harness.Engine, null)!;
        var after = DateTime.UtcNow;
        var language = Assert.IsType<string>(capture.GetType().GetProperty("Language")!.GetValue(capture));
        var scope = Assert.IsType<string>(capture.GetType().GetProperty("Scope")!.GetValue(capture));
        var reference = Assert.IsType<DateTime>(capture.GetType().GetProperty("ReferenceTimeUtc")!.GetValue(capture));
        Assert.Equal(1, languageReads);
        Assert.Equal("en", language);
        Assert.Equal(titles.ProducerScope(configuration, "en"), scope);
        Assert.Equal(DateTimeKind.Utc, reference.Kind);
        Assert.InRange(reference, before, after);
        configuration.SeerrUrl = "https://changed-language.example.test";
        Assert.NotEqual(titles.ProducerScope(configuration, language), scope);
        var capturedConfiguration = Assert.IsType<Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration>(capture.GetType().GetProperty("Configuration")!.GetValue(capture));
        var fetched = DateTime.UtcNow;
        Assert.True(fetched > reference);
        titles.Store(capturedConfiguration, new() { TmdbId = 101, MediaType = "movie", Source = "seerr", Keywords = ["acquired after capture"], FetchedAtUtc = fetched }, "en");
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "101" } };
        var lookup = Assert.IsType<System.Collections.IDictionary>(typeof(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.RecommendationEngine).GetMethod("BuildCandidateContentAffinityLookup", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(harness.Engine, [new List<BaseItem> { movie }, new Dictionary<Guid, int>(), capture]), exactMatch: false);
        var content = lookup[movie.Id]!;
        Assert.Null(content.GetType().GetProperty("TitleMetadata")!.GetValue(content));
        Assert.Equal(1, languageReads);
    }

    [Theory]
    [InlineData(0, 0, true, false)]
    [InlineData(1, 1, true, false)]
    [InlineData(0, 1, true, false)]
    [InlineData(1, 0, true, false)]
    [InlineData(1, 1, false, false)]
    [InlineData(0, 0, true, true)]
    [InlineData(1, 1, true, true)]
    [InlineData(0, 1, true, true)]
    [InlineData(1, 0, true, true)]
    [InlineData(1, 1, false, true)]
    public void ProductionCoverageUsesPinnedParticipatingComponentPoliciesDespiteMidRankingReconfiguration(int learnedPolicy, int neuralPolicy, bool active, bool batch)
    {
        var learnedParameters = new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters();
        learnedParameters.ModelInputPolicyVersion = learnedPolicy;
        var learned = LearnedScoringStrategy.FromAcceptedParameters(learnedParameters);
        using var seed = new NeuralScoringStrategy();
        var neuralParameters = seed.CaptureTrainingCheckpoint();
        neuralParameters.ModelInputPolicyVersion = neuralPolicy;
        neuralParameters.TrainingGeneration = 1;
        using var neural = NeuralScoringStrategy.FromParameters(neuralParameters)!;
        using var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(1), neural, blendBounds: new(.6, .75, 1), ownsNeural: false);
        ensemble.InitializeOperatingPrior(new AcceptedPrediction(ensemble.HeuristicStrategy, learned.CapturePredictionSnapshot(), neural.CapturePredictionSnapshot(CandidateFeatures.CurrentFeatureDerivationVersion), new AdmissionMixture(.4, .2), .3, CandidateFeatures.CurrentFeatureDerivationVersion));
        if (!active) ensemble.Reconfigure(0, 0, 1);
        var coverage = new MetadataCoverage();
        var harness = EngineTestFactory.CreateWithCoverage(coverage, ensemble);
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var movie = new Mock<Movie> { CallBase = true };
        movie.Object.Id = Guid.NewGuid();
        movie.Object.Path = "/media/pinned-policy.mkv";
        movie.Object.Genres = ["Drama"];
        movie.Setup(item => item.GetMediaStreams()).Callback(() => ensemble.Reconfigure(0, 0, 1)).Returns([]);
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie.Object] : []);
        var result = batch ? Assert.Single(harness.Engine.GetAllRecommendations(1, TestContext.Current.CancellationToken)) : Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken));
        var features = Assert.Single(result.Recommendations).ScoringFeatures!;
        var frames = coverage.Capture();
        Assert.Equal(active ? 2 : 1, frames.Count);
        if (!active)
        {
            var frame = Assert.Single(frames);
            Assert.Equal("library-selection:heuristic", frame.Stage);
            Assert.All(frame.Imputed, count => Assert.Equal(0, count));
            return;
        }

        foreach (var component in new[] { (Name: "learned", Policy: learnedPolicy), (Name: "neural", Policy: neuralPolicy) })
        {
            var frame = Assert.Single(frames, frame => frame.Stage == "library-selection:" + component.Name + "-policy" + component.Policy);
            Assert.Equal(1, frame.Vectors);
            var lower = new double[CandidateFeatures.FeatureCount];
            var upper = new double[CandidateFeatures.FeatureCount];
            features.WriteForModel(lower, Enumerable.Repeat(.25, CandidateFeatures.FeatureCount).ToArray(), component.Policy);
            features.WriteForModel(upper, Enumerable.Repeat(.75, CandidateFeatures.FeatureCount).ToArray(), component.Policy);
            var index = (int)FeatureIndex.PopularityScore;
            Assert.Equal(Math.Abs(lower[index] - upper[index]) > 1e-12 ? 1 : 0, frame.Imputed[index]);
            Assert.Equal(1 - frame.Imputed[index], frame.Raw[index]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinalDeliveryRevalidatesInheritedRatingAfterCaptureInColdAndWarmPaths(bool cold)
    {
        var harness = EngineTestFactory.Create();
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var movie = new Mock<Movie> { CallBase = true };
        movie.Object.Id = Guid.NewGuid();
        movie.Object.Path = "/media/final-rating.mkv";
        movie.Object.Genres = ["Drama"];
        movie.Object.InheritedParentalRatingValue = 0;
        var profile = new UserWatchProfile { UserId = user, MaxParentalRating = 6, AccessibleItemIds = new HashSet<Guid> { movie.Object.Id } };
        if (!cold) profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] });
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie.Object] : []);
        movie.Setup(item => item.GetMediaStreams()).Callback(() => movie.Object.InheritedParentalRatingValue = 18).Returns([]);
        var result = Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken));
        Assert.Empty(result.Recommendations);
        Assert.Empty(result.TrainingContrasts ?? []);
        Assert.Empty(result.PlaylistCandidates ?? []);
        Assert.DoesNotContain(result.RankingDiagnostics?.Entries ?? [], row => row.ItemId == movie.Object.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinalDeliveryWithholdsTitlesWhenCurrentOwnerOrPhysicalAccessChanges(bool disabled)
    {
        var harness = EngineTestFactory.Create();
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/final-access.mkv", Genres = ["Drama"] };
        var initial = new UserWatchProfile { UserId = user, AccessibleItemIds = new HashSet<Guid> { movie.Id }, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        var final = disabled ? null : new UserWatchProfile { UserId = user, AccessibleItemIds = new HashSet<Guid>() };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(initial);
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((final is not null, final?.MaxParentalRating));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Returns(final?.AccessibleItemIds);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([initial]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie] : []);
        var result = Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken));
        Assert.Empty(result.Recommendations);
        Assert.Empty(result.TrainingContrasts ?? []);
        Assert.Empty(result.PlaylistCandidates ?? []);
        Assert.Empty(result.RankingDiagnostics?.Entries ?? []);
        harness.WatchHistory.Verify(history => history.GetUserWatchProfile(user), Times.Once);
    }

    [Fact]
    public void RealEnginePopularityProducerRemainsRawInPolicyOneAndCoverage()
    {
        var harness = EngineTestFactory.Create();
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/local-popularity.mkv", Genres = ["Drama"], CommunityRating = 0, CriticRating = 0 };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie] : []);
        var features = Assert.Single(Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken)).Recommendations).ScoringFeatures!;
        Assert.True(features.HasPopularityMetadata);
        var vector = new double[41];
        features.WriteForModel(vector, Enumerable.Repeat(.71, 41).ToArray(), 1);
        Assert.Equal(features.PopularityScore, vector[(int)FeatureIndex.PopularityScore]);
        var coverage = new MetadataCoverage();
        coverage.RecordLibrary([features]);
        Assert.Equal(1, Assert.Single(coverage.Capture()).Raw[(int)FeatureIndex.PopularityScore]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BatchPublicAndPrivateCollectionsCannotMutateAnotherUsersSameCandidateSnapshot(bool cold)
    {
        var harness = EngineTestFactory.Create();
        using var lifetime = harness.Engine;
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/shared-candidate.mkv", Genres = ["Drama"], Tags = ["courtroom"] };
        var profiles = new[] { Guid.NewGuid(), Guid.NewGuid() }.Select(user => new UserWatchProfile { UserId = user, AccessibleItemIds = new HashSet<Guid> { movie.Id } }).ToArray();
        foreach (var profile in profiles)
        {
            if (!cold) profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] });
            harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        }

        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns(new System.Collections.ObjectModel.Collection<UserWatchProfile>(profiles));
        harness.ConfigService.Setup(service => service.GetConfiguration()).Returns(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SyncRecommendationsToPlaylist = true });
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie] : []);
        var results = harness.Engine.GetAllRecommendations(1, TestContext.Current.CancellationToken);
        var first = results.Single(result => result.UserId == profiles[0].UserId);
        var second = results.Single(result => result.UserId == profiles[1].UserId);
        var secondFeatures = Assert.Single(second.Recommendations).ScoringFeatures?.ToVector();
        ((string[])Assert.Single(first.Recommendations).Genres)[0] = "Horror";
        ((string[])Assert.Single(first.PlaylistCandidates!).Tags)[0] = "preschool";
        Assert.Equal("Drama", Assert.Single(Assert.Single(second.Recommendations).Genres));
        Assert.Equal("courtroom", Assert.Single(Assert.Single(second.PlaylistCandidates!).Tags));
        Assert.Equal("Drama", Assert.Single(movie.Genres));
        Assert.Equal("courtroom", Assert.Single(movie.Tags));
        Assert.Equal(secondFeatures, Assert.Single(second.Recommendations).ScoringFeatures?.ToVector());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void CanonicalTvDedupSelectsOnlyPermittedCopiesAndVerifiedAliases(bool alias, bool deniedFirst, bool cold)
    {
        var configuration = new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SeerrUrl = "https://tv-copy.example.test", SeerrApiKey = "key" };
        var metadata = new TitleMetadataCache();
        metadata.Store(configuration, new() { TmdbId = 900, ImdbId = "tt900", MediaType = "tv", Source = "seerr", Keywords = ["courtroom"], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        var harness = EngineTestFactory.Create(titleMetadataCache: metadata);
        using var lifetime = harness.Engine;
        var first = new Series { Id = new Guid(1, 0, 0, new byte[8]), Path = "/media/tv-first", Genres = ["Drama"], ProviderIds = new(StringComparer.OrdinalIgnoreCase) { [alias ? "Imdb" : "Tmdb"] = alias ? "tt900" : "900" } };
        var duplicate = new Series { Id = new Guid(2, 0, 0, new byte[8]), Path = "/media/tv-second", Genres = ["Drama"], ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "900" } };
        var independent = new Series { Id = new Guid(3, 0, 0, new byte[8]), Path = "/media/tv-independent", Genres = ["Drama"], ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "901" } };
        var series = new[] { first, duplicate, independent };
        var episodes = series.Select(item => new Episode { Id = Guid.NewGuid(), SeriesId = item.Id, Path = item.Path + "/1.mkv" }).ToArray();
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), AccessibleItemIds = series.Where(item => !deniedFirst || item.Id != first.Id).Select(item => item.Id).ToHashSet() };
        if (!cold) profile.WatchedItems.Add(new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] });
        harness.ConfigService.Setup(service => service.GetConfiguration()).Returns(configuration);
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IncludeItemTypes.Contains(BaseItemKind.Series)) return series;
            return query.IncludeItemTypes.Contains(BaseItemKind.Episode) ? episodes : [];
        });
        var result = Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(profile.UserId, 2, TestContext.Current.CancellationToken));
        Assert.Equal(2, result.Recommendations.Count);
        Assert.Contains(result.Recommendations, item => item.ItemId == independent.Id);
        var representative = Assert.Single(result.Recommendations, item => item.ItemId != independent.Id);
        Assert.Equal(deniedFirst ? duplicate.Id : first.Id, representative.ItemId);
        Assert.Equal(900, representative.TmdbId);
    }

    [Fact]
    public void EngineWriterReasonUsesMatchedSamInsteadOfAnUnmatchedHomonymousAlex()
    {
        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("qualified writer");
        strategy.SetupGet(value => value.NameKey).Returns("qualified writer");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns(.9);
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>())).Returns(new ScoreExplanation { FinalScore = .9, DominantSignal = "Interaction", InteractionContribution = .9 });
        var harness = EngineTestFactory.Create(strategy.Object);
        using var lifetime = harness.Engine;
        var prior = Guid.NewGuid();
        var profile = new UserWatchProfile
        {
            UserId = Guid.NewGuid(),
            WatchedItems = [new()
            {
                ItemId = prior, ItemType = "Movie", Played = true, Genres = ["Drama"], WriterNames = ["Alex", "Sam"],
                Credits = new CreditMetadataSnapshot
                {
                    SourceItemId = prior,
                    Crew = new() { Complete = true, AcquiredAtUtc = DateTime.UtcNow.AddDays(-1), People = [new() { Name = "Alex", Kind = PersonKind.Writer, Identities = [new("tmdb", "10")] }, new() { Name = "Sam", Kind = PersonKind.Writer, Identities = [new("tmdb", "20")] }] }
                }
            }]
        };
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/writer-match.mkv", Genres = ["Drama"] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie] : []);
        harness.LibraryManager.Setup(manager => manager.GetPeople(movie)).Returns([new PersonInfo { Name = "Alex", Type = PersonKind.Writer, ProviderIds = new() { ["Tmdb"] = "11" } }, new PersonInfo { Name = "Sam", Type = PersonKind.Writer, ProviderIds = new() { ["Tmdb"] = "20" } }]);
        var card = Assert.Single(Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken)).Recommendations);
        Assert.Equal("reasonWriterNamed", card.ReasonKey);
        Assert.Equal("Sam", card.RelatedItemName);
        Assert.DoesNotContain("Alex", card.Reason, StringComparison.Ordinal);
        Assert.True(card.ScoringFeatures!.WriterAffinity > 0);
    }

    [Fact]
    public void DeliveredTagsRemainTheCapturedScoringInputsAfterNativeMetadataChangesDuringRanking()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/tag-snapshot.mkv", Genres = ["Drama"], Tags = ["courtroom", "justice"] };
        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("tag capture");
        strategy.SetupGet(value => value.NameKey).Returns("tag capture");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Callback(() => movie.Tags = ["late overlay"]).Returns(.9);
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>())).Returns(new ScoreExplanation { FinalScore = .9 });
        var harness = EngineTestFactory.Create(strategy.Object);
        using var lifetime = harness.Engine;
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"], Tags = ["courtroom", "justice"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(profile.UserId)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [movie] : []);
        var card = Assert.Single(Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(profile.UserId, 1, TestContext.Current.CancellationToken)).Recommendations);
        Assert.Equal(1, card.ScoringFeatures!.TagSimilarity);
        Assert.Equal(new[] { "courtroom", "justice" }, card.Tags);
        Assert.Equal("late overlay", Assert.Single(movie.Tags));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedOnlyProviderMutationCannotPublishOrReturnAMixedGeneration(bool changeLanguage)
    {
        var configuration = new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SeerrUrl = "https://source-a.example.test", SeerrApiKey = "key" };
        var second = new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { SeerrUrl = "https://source-b.example.test", SeerrApiKey = "key" };
        var server = new Mock<MediaBrowser.Controller.Configuration.IServerConfigurationManager>();
        var serverConfiguration = new MediaBrowser.Model.Configuration.ServerConfiguration { PreferredMetadataLanguage = "en" };
        server.SetupGet(manager => manager.Configuration).Returns(serverConfiguration);
        var titles = new TitleMetadataCache(server.Object);
        foreach (var id in new[] { 101, 102 })
        {
            titles.Store(configuration, new() { TmdbId = id, MediaType = "movie", Source = "seerr", Keywords = ["source a"], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
            titles.Store(changeLanguage ? configuration : second, new() { TmdbId = id, MediaType = "movie", Source = "seerr", Keywords = ["source b"], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) }, changeLanguage ? "de" : "en");
        }

        var coverage = new MetadataCoverage();
        var harness = EngineTestFactory.CreateWithCoverage(coverage, titleMetadataCache: titles);
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.ConfigService.Setup(service => service.GetConfiguration()).Returns(configuration);
        var movies = new[] { 101, 102 }.Select(id => new Movie { Id = Guid.NewGuid(), Path = "/media/" + id + ".mkv", Genres = ["Drama"], ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) } }).ToArray();
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? movies : []);
        var reads = 0;
        harness.LibraryManager.Setup(manager => manager.GetPeople(It.IsAny<BaseItem>())).Callback(() =>
        {
            if (++reads == 3)
            {
                if (changeLanguage) serverConfiguration.PreferredMetadataLanguage = "de";
                else configuration.SeerrUrl = second.SeerrUrl;
            }
        }).Returns([]);
        Assert.Throws<InvalidOperationException>(() => harness.Engine.GetRecommendations(user, 2, TestContext.Current.CancellationToken));
        Assert.Empty(coverage.Capture());
        var restored = Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 2, TestContext.Current.CancellationToken));
        Assert.Equal(2, restored.Recommendations.Count);
        Assert.All(restored.Recommendations, item => Assert.Contains("source b", item.TitleMetadata!.Keywords!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObservedAccessWithoutAnEligibleStreamSampleRemainsUnknown(bool seriesCandidate)
    {
        var harness = EngineTestFactory.Create();
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var series = new Mock<Series> { CallBase = true };
        series.Object.Id = Guid.NewGuid();
        series.Object.Path = "/media/show";
        series.Object.Genres = ["Drama"];
        series.Setup(item => item.GetMediaStreams()).Returns([]);
        var movie = new Mock<Movie> { CallBase = true };
        movie.Object.Id = Guid.NewGuid();
        movie.Object.Path = "/media/movie.mkv";
        movie.Object.Genres = ["Drama"];
        movie.Setup(item => item.GetMediaStreams()).Returns((IReadOnlyList<MediaStream>)null!);
        BaseItem candidate = seriesCandidate ? series.Object : movie.Object;
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Object.Id, Path = "/media/show/denied.mkv" };
        var allowed = new HashSet<Guid> { candidate.Id };
        var profile = new UserWatchProfile
        {
            UserId = user, AccessibleItemIds = allowed,
            WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }],
            LanguageProfile = new() { ["en"] = new() { ChosenCount = 3 } }
        };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Returns(allowed);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IncludeItemTypes.Contains(BaseItemKind.Movie)) return seriesCandidate ? [] : [candidate];
            if (query.IncludeItemTypes.Contains(BaseItemKind.Series)) return seriesCandidate ? [candidate] : [];
            if (query.IncludeItemTypes.Contains(BaseItemKind.Episode)) return [episode];
            return [];
        });
        var features = Assert.Single(Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken)).Recommendations).ScoringFeatures!;
        Assert.False(features.HasAudioLanguageEvidence);
        Assert.Null(features.MediaLanguageSampleItemId);
        Assert.Equal(.37, features.ToModelVector(Enumerable.Repeat(.37, 41).ToArray())[(int)FeatureIndex.LanguageAffinity]);
        Assert.Equal(41, features.ToVector().Length);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("virtual")]
    [InlineData("empty-path")]
    [InlineData("wrong-series")]
    [InlineData("parental")]
    [InlineData("excluded-root")]
    [InlineData("empty-streams")]
    public void SeriesLanguageSamplingUsesOnlyThePermittedPhysicalEpisodeAndCapturesItsIdentity(string boundary)
    {
        var harness = EngineTestFactory.Create();
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var series = new Mock<Series> { CallBase = true };
        series.Object.Id = Guid.NewGuid();
        series.Object.Name = "Synthetic permitted series";
        series.Object.Path = "/media/series";
        series.Object.Genres = ["Drama"];
        series.Object.OfficialRating = "FSK-0";
        series.Object.InheritedParentalRatingValue = 0;
        series.Setup(item => item.GetMediaStreams()).Returns([]);
        var rejected = new Mock<Episode> { CallBase = true };
        rejected.Object.Id = Guid.NewGuid();
        rejected.Object.SeriesId = boundary == "wrong-series" ? Guid.NewGuid() : series.Object.Id;
        rejected.Object.ParentIndexNumber = 1;
        rejected.Object.IndexNumber = 1;
        rejected.Object.Path = boundary switch
        {
            "empty-path" => string.Empty,
            "excluded-root" => "/restricted/1.mkv",
            _ => "/media/series/1.mkv"
        };
        rejected.Object.IsVirtualItem = boundary == "virtual";
        rejected.Object.OfficialRating = boundary == "parental" ? "FSK-16" : "FSK-0";
        rejected.Object.InheritedParentalRatingValue = boundary == "parental" ? 16 : 0;
        IReadOnlyList<MediaStream> rejectedStreams =
        [
            new MediaStream { Index = 1, Type = MediaStreamType.Audio, Language = "eng" },
            new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng" }
        ];
        rejected.Setup(item => item.GetMediaStreams()).Returns(boundary == "empty-streams" ? [] : rejectedStreams);
        var permitted = new Mock<Episode> { CallBase = true };
        permitted.Object.Id = Guid.NewGuid();
        permitted.Object.SeriesId = series.Object.Id;
        permitted.Object.ParentIndexNumber = 1;
        permitted.Object.IndexNumber = 2;
        permitted.Object.Path = "/media/series/2.mkv";
        permitted.Object.OfficialRating = "FSK-0";
        permitted.Object.InheritedParentalRatingValue = 0;
        permitted.Setup(item => item.GetMediaStreams()).Returns(
        [
            new MediaStream { Index = 1, Type = MediaStreamType.Audio, Language = "deu" },
            new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Language = "deu" }
        ]);
        var allowed = new HashSet<Guid> { series.Object.Id, permitted.Object.Id };
        if (boundary != "denied") allowed.Add(rejected.Object.Id);
        var profile = new UserWatchProfile
        {
            UserId = user, MaxParentalRating = 6, AccessibleItemIds = allowed,
            WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }],
            LanguageProfile = new() { ["en"] = new() { ChosenCount = 10 } },
            SubtitleLanguageProfile = new() { ["en"] = new() { ChosenCount = 10 } }
        };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)6));
        harness.WatchHistory.Setup(history => history.GetCurrentAccessibleItemIds(user)).Returns(allowed);
        harness.ConfigService.Setup(configuration => configuration.GetConfiguration()).Returns(new Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration { ExcludedLibraries = "Restricted" });
        harness.LibraryManager.Setup(manager => manager.GetVirtualFolders()).Returns(
        [
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Allowed", Locations = ["/media"] },
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Restricted", Locations = ["/restricted"] }
        ]);
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IncludeItemTypes.Contains(BaseItemKind.Series)) return [series.Object];
            if (query.IncludeItemTypes.Contains(BaseItemKind.Episode)) return [rejected.Object, permitted.Object];
            return [];
        });

        var result = Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken));
        var features = Assert.Single(result.Recommendations).ScoringFeatures!;
        Assert.Equal(permitted.Object.Id, features.MediaLanguageSampleItemId);
        Assert.True(features.MediaLanguageIsEpisodeSample);
        Assert.Equal(DateTimeKind.Utc, features.MediaLanguageSampledAtUtc!.Value.Kind);
        Assert.True(features.HasAudioLanguageEvidence);
        Assert.True(features.HasSubtitleLanguageEvidence);
        Assert.Equal(.1, features.LanguageAffinity);
        Assert.Equal(.1, features.SubtitleLanguageAffinity);
        Assert.Equal(41, features.ToVector().Length);
        harness.LibraryManager.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.ParentId == series.Object.Id && query.ItemIds.Length > 0 && query.Limit == 128 && !query.GroupByPresentationUniqueKey)), Times.AtLeastOnce);
        rejected.Verify(item => item.GetMediaStreams(), boundary == "empty-streams" ? Times.AtLeastOnce() : Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableCurrentSeriesAccessCannotProduceObservedLanguageEvidence(bool failedRead)
    {
        var harness = EngineTestFactory.Create();
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var series = new Mock<Series> { CallBase = true };
        series.Object.Id = Guid.NewGuid();
        series.Object.Path = "/media/series";
        series.Object.Genres = ["Drama"];
        series.Setup(item => item.GetMediaStreams()).Returns([]);
        var profile = new UserWatchProfile
        {
            UserId = user, AccessibleItemIds = new HashSet<Guid> { series.Object.Id },
            WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }],
            LanguageProfile = new() { ["en"] = new() { ChosenCount = 1 } }
        };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        harness.WatchHistory.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        var access = harness.WatchHistory.SetupSequence(history => history.GetCurrentAccessibleItemIds(user));
        if (failedRead) access.Throws(new IOException("current access unavailable"));
        else access.Returns((IReadOnlySet<Guid>?)null);
        // An inconclusive sampling read cannot grant tracks; the separate current delivery read grants the card.
        access.Returns(new HashSet<Guid> { series.Object.Id });
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Series) ? [series.Object] : []);
        // Supply only the episode-count inventory; it never grants permission to read tracks.
        var counted = new Episode { Id = Guid.NewGuid(), SeriesId = series.Object.Id, Path = "/media/series/1.mkv" };
        harness.LibraryManager.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.Episode) && query.ParentId == Guid.Empty))).Returns([counted]);
        var features = Assert.Single(Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken)).Recommendations).ScoringFeatures!;
        Assert.False(features.HasAudioLanguageEvidence);
        Assert.Null(features.MediaLanguageSampleItemId);
        Assert.Null(features.MediaLanguageSampledAtUtc);
        Assert.False(features.MediaLanguageIsEpisodeSample);
        Assert.Equal(.37, features.ToModelVector(Enumerable.Repeat(.37, 41).ToArray())[(int)FeatureIndex.LanguageAffinity]);
        harness.LibraryManager.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.ParentId == series.Object.Id)), Times.Never);
        harness.WatchHistory.Verify(history => history.GetCurrentAccessibleItemIds(user), Times.Exactly(2));
        harness.WatchHistory.Verify(history => history.GetUserParentalPolicy(user), Times.Exactly(2));
        harness.WatchHistory.Verify(history => history.GetUserWatchProfile(user), Times.Once);
    }

    [Theory]
    [InlineData(false, "allowed")]
    [InlineData(true, "allowed")]
    [InlineData(false, "unknown")]
    [InlineData(true, "unknown")]
    [InlineData(false, "io")]
    [InlineData(true, "io")]
    [InlineData(false, "disabled")]
    [InlineData(true, "disabled")]
    [InlineData(false, "policy-io")]
    [InlineData(true, "policy-io")]
    [InlineData(false, "rating")]
    [InlineData(true, "rating")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "fault")]
    [InlineData(true, "fault")]
    public void FinalSeriesDeliveryRequiresFreshPermissionIndependentlyOfOptionalLanguageSampling(bool optionalUnavailable, string boundary)
    {
        var scenario = CreateSeriesDeliveryScenario(optionalUnavailable, boundary);
        using var engine = scenario.Harness.Engine;
        RecommendationResult? Generate() => engine.GetRecommendations(scenario.UserId, 1, TestContext.Current.CancellationToken);
        if (boundary == "cancel")
        {
            Assert.Same(scenario.Cancellation, Assert.Throws<OperationCanceledException>(Generate));
        }
        else if (boundary == "fault")
        {
            Assert.Throws<InvalidOperationException>(Generate);
        }
        else if (boundary is "io" or "policy-io")
        {
            var failure = Assert.Throws<InvalidOperationException>(Generate);
            Assert.Contains("generation is deferred", failure.Message, StringComparison.Ordinal);
            Assert.Null(failure.InnerException);
            Assert.DoesNotContain("PRIVATE_DELIVERY_SENTINEL", failure.ToString(), StringComparison.Ordinal);
        }
        else
        {
            AssertSeriesDeliveryResult(boundary, optionalUnavailable, scenario, Assert.IsType<RecommendationResult>(Generate()));
        }
        AssertSeriesDeliveryReads(boundary, optionalUnavailable, scenario);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LanguageAvailabilityFlags_AreCapturedWithoutBorrowingSubtitleEvidenceOrInventingUnknownAudio(bool partialAudio)
    {
        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("capture");
        strategy.SetupGet(value => value.NameKey).Returns("capture");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns(.9);
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>()))
            .Returns(new ScoreExplanation { FinalScore = .9, StrategyName = "capture", DominantSignal = "rating" });
        var harness = EngineTestFactory.Create(strategy.Object);
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Action"] }] };
        profile.LanguageProfile["de"] = new LanguageProfileEntry { ChosenCount = 5 };
        profile.SubtitleLanguageProfile["de"] = new LanguageProfileEntry { ChosenCount = 5 };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var movie = new Mock<Movie> { CallBase = true };
        movie.Object.Id = Guid.NewGuid();
        movie.Object.Name = "Synthetic language availability";
        movie.Object.Path = "/media/language-availability.mkv";
        movie.Object.Genres = ["Action"];
        movie.Object.CommunityRating = 8;
        movie.Setup(item => item.GetMediaStreams()).Returns(
        [
            new MediaStream { Index = 1, Type = MediaStreamType.Audio, Language = "eng" },
            new MediaStream { Index = 2, Type = MediaStreamType.Audio, Language = partialAudio ? null : "eng" },
            new MediaStream { Index = 3, Type = MediaStreamType.Subtitle, Language = "deu" }
        ]);
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery query) => query.IncludeItemTypes?.Contains(BaseItemKind.Movie) == true ? [movie.Object] : []);
        var result = Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 1, TestContext.Current.CancellationToken));
        var features = Assert.Single(result.Recommendations).ScoringFeatures!;
        Assert.Equal(!partialAudio, features.HasAudioLanguageEvidence);
        Assert.True(features.HasSubtitleLanguageEvidence);
        Assert.Equal(1, features.SubtitleLanguageAffinity);
        var means = Enumerable.Repeat(.8, CandidateFeatures.FeatureCount).ToArray();
        Assert.Equal(partialAudio ? .8 : .1, features.ToModelVector(means)[28]);
        Assert.Equal(1, features.ToModelVector(means)[30]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectedSnapshots_ExactlyMatchFinalScoringInputsWithoutRetainingTheCandidatePopulation(bool refreshMetadata)
    {
        var rankingInputs = new List<double[]>();
        var contrastInputs = new Dictionary<double, double[]>();
        var explanationInputs = new Dictionary<double, double[]>();
        BaseItem[] movies = [];
        var scored = 0;
        var strategy = new Mock<IScoringStrategy>();
        strategy.SetupGet(value => value.Name).Returns("capture");
        strategy.SetupGet(value => value.NameKey).Returns("capture");
        strategy.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns((CandidateFeatures features) =>
        {
            if (++scored <= 40)
            {
                rankingInputs.Add(features.ToVector());
            }
            else
            {
                contrastInputs.Add(features.CombinedCriticScore, features.ToVector());
            }
            if (scored == 40 && refreshMetadata)
            {
                movies[^1].CommunityRating = 9.9f;
            }
            return features.CombinedCriticScore;
        });
        strategy.Setup(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>())).Returns((CandidateFeatures features) =>
        {
            explanationInputs.Add(features.CombinedCriticScore, features.ToVector());
            return new ScoreExplanation { FinalScore = features.CombinedCriticScore, StrategyName = "capture", DominantSignal = "rating" };
        });
        var harness = EngineTestFactory.Create(strategy.Object);
        using var lifetime = harness.Engine;
        var user = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-1), Genres = ["Drama"] }] };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        movies = Enumerable.Range(0, 40).Select(index => (BaseItem)new Movie { Id = Guid.NewGuid(), Name = $"Movie {index}", Path = $"/media/movie-{index}.mkv", Genres = ["Drama"], CommunityRating = 4.0f + index * 0.05f, DateCreated = DateTime.UtcNow.AddDays(-index - 1), ProductionYear = 2020 }).ToArray();
        harness.LibraryManager.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes?.Contains(BaseItemKind.Movie) == true ? movies : []);

        var result = Assert.IsType<RecommendationResult>(harness.Engine.GetRecommendations(user, 3, TestContext.Current.CancellationToken));

        strategy.Verify(value => value.Score(It.IsAny<CandidateFeatures>()), Times.Exactly(movies.Length + 5));
        strategy.Verify(value => value.ScoreWithExplanation(It.IsAny<CandidateFeatures>()), Times.Exactly(3));
        Assert.Equal(movies.Length, rankingInputs.Count);
        void AssertSnapshot(RecommendedItem recommendation, Dictionary<double, double[]> inputs)
        {
            var features = Assert.IsType<CandidateFeatures>(recommendation.ScoringFeatures);
            Assert.Equal(inputs[features.CombinedCriticScore], features.ToVector());
            Assert.Equal(Math.Round(features.CombinedCriticScore, 4), recommendation.Score);
            var dateCreated = Assert.IsType<DateTime>(recommendation.DateCreated);
            var numeric = Assert.IsType<TitleScoringMetadataSnapshot>(recommendation.ScoringMetadata);
            Assert.Equal(ContentScoring.ComputeRecencyScore(dateCreated, numeric.RecencyReferenceAtUtc), features.LibraryAddedRecency);
            Assert.InRange(numeric.AcquiredAtUtc, numeric.RecencyReferenceAtUtc, result.GeneratedAt);
        }

        Assert.Equal(3, result.Recommendations.Count);
        Assert.Equal(result.Recommendations.OrderByDescending(item => item.Score).Select(item => item.ItemId), result.Recommendations.Select(item => item.ItemId));
        Assert.All(result.Recommendations, item => AssertSnapshot(item, explanationInputs));
        var lastMovie = Assert.Single(result.Recommendations, item => item.ItemId == movies[^1].Id);
        Assert.Equal(ContentScoring.ComputeCombinedCriticScore(refreshMetadata ? 9.9f : 5.95f, null), lastMovie.ScoringFeatures!.CombinedCriticScore);
        Assert.Equal(!refreshMetadata, rankingInputs.Any(vector => vector.SequenceEqual(lastMovie.ScoringFeatures.ToVector())));
        Assert.NotNull(result.TrainingContrasts);
        Assert.Equal(5, result.TrainingContrasts.Count);
        Assert.All(result.TrainingContrasts, item =>
        {
            AssertSnapshot(item, contrastInputs);
            Assert.DoesNotContain(item.ItemId, result.Recommendations.Select(selected => selected.ItemId));
            Assert.DoesNotContain(item.ScoringFeatures!.CombinedCriticScore, explanationInputs.Keys);
        });

        var playlists = new RecommendationPlaylistService(Mock.Of<IPlaylistManager>(), Mock.Of<IUserManager>(), harness.LibraryManager.Object,
            Mock.Of<IPluginLogService>(), Mock.Of<ILogger<RecommendationPlaylistService>>());
        var playlistIds = playlists.ResolvePlaylistItemIds(result.Recommendations, result.Recommendations.Count);
        Assert.Equal(result.Recommendations.Select(item => item.ItemId), playlistIds);
    }

    private static SeriesDeliveryScenario CreateSeriesDeliveryScenario(bool optionalUnavailable, string boundary)
    {
        var harness = EngineTestFactory.Create();
        var user = Guid.NewGuid();
        var series = new Mock<Series> { CallBase = true };
        series.Object.Id = Guid.NewGuid();
        series.Object.Path = "/media/series";
        series.Object.Genres = ["Drama"];
        series.Object.InheritedParentalRatingValue = 12;
        series.Setup(item => item.GetMediaStreams()).Returns([]);
        var episode = new Mock<Episode> { CallBase = true };
        episode.Object.Id = Guid.NewGuid();
        episode.Object.SeriesId = series.Object.Id;
        episode.Object.Path = "/media/series/episode.mkv";
        episode.Setup(item => item.GetMediaStreams()).Returns([new() { Type = MediaStreamType.Audio, Language = "en" }]);
        var permitted = new HashSet<Guid> { series.Object.Id, episode.Object.Id };
        var profile = new UserWatchProfile
        {
            UserId = user, AccessibleItemIds = permitted,
            WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }],
            LanguageProfile = new() { ["en"] = new() { ChosenCount = 1 } }
        };
        harness.WatchHistory.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        harness.WatchHistory.Setup(history => history.GetAllUserWatchProfiles()).Returns([profile]);
        var policy = harness.WatchHistory.SetupSequence(history => history.GetUserParentalPolicy(user)).Returns((true, null));
        if (boundary == "policy-io") policy.Throws(new IOException("PRIVATE_DELIVERY_SENTINEL", new UnauthorizedAccessException("PRIVATE_DELIVERY_SENTINEL")));
        else policy.Returns((boundary != "disabled", boundary == "rating" ? 6 : null));
        var access = harness.WatchHistory.SetupSequence(history => history.GetCurrentAccessibleItemIds(user)).Returns(optionalUnavailable ? null : permitted);
        var cancellation = new OperationCanceledException(TestContext.Current.CancellationToken);
        switch (boundary)
        {
            case "allowed":
            case "rating":
                access.Returns(permitted);
                break;
            case "io":
                access.Throws(new IOException("PRIVATE_DELIVERY_SENTINEL", new UnauthorizedAccessException("PRIVATE_DELIVERY_SENTINEL")));
                break;
            case "cancel":
                access.Throws(cancellation);
                break;
            case "fault":
                access.Throws(new InvalidOperationException("Intentional programmer fault"));
                break;
            default:
                access.Returns((IReadOnlySet<Guid>?)null);
                break;
        }

        harness.LibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IncludeItemTypes.Contains(BaseItemKind.Series)) return new BaseItem[] { series.Object };
            if (query.IncludeItemTypes.Contains(BaseItemKind.Episode)) return new BaseItem[] { episode.Object };
            return [];
        });
        var export = new Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.PluginLogService(harness.ConfigService.Object) { TestMinLevelOverride = "DEBUG" };
        harness.PluginLog.Setup(log => log.LogWarning(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>(), It.IsAny<Microsoft.Extensions.Logging.ILogger?>()))
            .Callback<string, string, Exception?, Microsoft.Extensions.Logging.ILogger?>((category, message, exception, logger) => export.LogWarning(category, message, exception, logger));
        return new(harness, series, episode, user, cancellation, export);
    }

    private static void AssertSeriesDeliveryResult(string boundary, bool optionalUnavailable, SeriesDeliveryScenario scenario, RecommendationResult result)
    {
        if (boundary == "allowed")
        {
            var item = Assert.Single(result.Recommendations);
            Assert.Equal(scenario.Series.Object.Id, item.ItemId);
            var features = Assert.IsType<CandidateFeatures>(item.ScoringFeatures);
            Assert.Equal(!optionalUnavailable, features.HasAudioLanguageEvidence);
            Assert.Equal(optionalUnavailable ? null : scenario.Episode.Object.Id, features.MediaLanguageSampleItemId);
        }
        else
        {
            Assert.Empty(result.Recommendations);
            Assert.Empty(result.TrainingContrasts ?? []);
            Assert.Empty(result.PlaylistCandidates ?? []);
            Assert.Empty(Assert.IsType<CandidateRankingDiagnostics>(result.RankingDiagnostics).Entries);
        }
    }

    private static void AssertSeriesDeliveryReads(string boundary, bool optionalUnavailable, SeriesDeliveryScenario scenario)
    {
        var harness = scenario.Harness;
        harness.WatchHistory.Verify(history => history.GetUserWatchProfile(scenario.UserId), Times.Once);
        harness.WatchHistory.Verify(history => history.GetUserParentalPolicy(scenario.UserId), Times.Exactly(2));
        harness.WatchHistory.Verify(history => history.GetCurrentAccessibleItemIds(scenario.UserId), Times.Exactly(boundary is "disabled" or "policy-io" ? 1 : 2));
        if (optionalUnavailable) harness.LibraryManager.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.ParentId == scenario.Series.Object.Id)), Times.Never);
        else scenario.Episode.Verify(item => item.GetMediaStreams(), Times.AtLeastOnce);
        var warnings = harness.PluginLog.Invocations.Where(call => call.Method.Name == "LogWarning").ToArray();
        Assert.Equal(boundary is "io" or "policy-io" ? 1 : 0, warnings.Length);
        Assert.All(warnings, warning =>
        {
            Assert.Null(warning.Arguments[2]);
            Assert.Contains("HResult", Assert.IsType<string>(warning.Arguments[1]), StringComparison.Ordinal);
        });
        Assert.DoesNotContain("PRIVATE_DELIVERY_SENTINEL", scenario.Export.ExportAsText(), StringComparison.Ordinal);
        Assert.All(scenario.Export.GetEntries(), entry => Assert.Null(entry.Exception));
    }

    private sealed record SeriesDeliveryScenario(EngineTestFactory.EngineHarness Harness, Mock<Series> Series, Mock<Episode> Episode, Guid UserId, OperationCanceledException Cancellation, Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.PluginLogService Export);
}
