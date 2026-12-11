using System.Collections.ObjectModel;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>Read-only diagnostics cannot fetch, fit, rewrite predictions or disguise unknown coordinates as complete metadata.</summary>
[Collection("ConfigOverride")]
public sealed class MetadataDiagnosticsControllerTests : IDisposable
{
    [Fact]
    public async Task DiagnosticsExposeRealProviderCooldownAndDetailCacheFlightsAndFailuresWithoutStartingMoreWork()
    {
        ControllerTestFactory.InitializePluginInstance();
        ControllerTestFactory.ResetPluginConfiguration();
        var configuration = Plugin.Instance!.Configuration;
        configuration.SeerrUrl = "https://diagnostic-provider.example.test";
        configuration.SeerrApiKey = "private-diagnostic-app-key";
        configuration.RecommendationsTaskMode = TaskMode.DryRun;
        var resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8));
        using var requests = new ProviderRequestCoordinator(resources);
        var titles = new TitleMetadataCache();
        var handler = new DiagnosticProviderHandler();
        using var client = new HttpClient(new ProviderResilienceHandler(requests, "seerr") { InnerHandler = handler }) { Timeout = Timeout.InfiniteTimeSpan };
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(client);
        using var global = new EnsembleScoringStrategy(new LearnedScoringStrategy(), new HeuristicScoringStrategy(genrePenaltyFloor: 1));
        using var models = new PerUserEnsembleRegistry(global, null, null, new(.1, .9, 1), TestMockFactory.CreatePluginLogService()) { Resources = resources };
        using var cache = new DiscoveryCacheService(TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<DiscoveryCacheService>().Object);
        var library = TestMockFactory.CreateLibraryManager();
        BaseItem[] items = [DiagnosticMovie(123)];
        library.Setup(value => value.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => items);
        var history = new Mock<IWatchHistoryService>();
        history.Setup(value => value.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile>());
        var seerr = new SeerrDiscoveryService(
            new(factory.Object, history.Object, Mock.Of<IArrIntegrationService>(), library.Object),
            new(models, cache, Mock.Of<IDiscoveryFeedbackStore>()),
            new(TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), TestMockFactory.CreateLogger<SeerrDiscoveryService>().Object),
            new(TitleMetadataCache: titles)) { Resources = resources };
        var coverage = new MetadataCoverage();
        var prediction = new CandidateFeatures { FeatureDerivationVersion = 3, IsExternalCandidate = true };
        var original = prediction.ToVector();
        coverage.RecordDiscovery([prediction]);
        var trakt = new TraktCacheService();
        trakt.SetPersonal(Guid.NewGuid(), new DiscoveryResult());
        trakt.MarkPersonalFailed(Guid.NewGuid(), TimeSpan.FromSeconds(30));
        var controller = new MetadataDiagnosticsController(resources, requests, titles, trakt, models, coverage, seerr);
        Task? warming = null;
        try
        {
            await seerr.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
            items = [DiagnosticMovie(123), DiagnosticMovie(456)];
            warming = seerr.WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
            await handler.SecondDetailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var inProgress = Capture(controller);
            Assert.Equal(1, inProgress.SeerrDetails!.Entries);
            Assert.True(inProgress.SeerrDetails.Bytes > 0);
            Assert.Equal(1, inProgress.SeerrDetails.ActiveFlights);
            Assert.Equal(0, inProgress.SeerrDetails.Failures);
            Assert.Equal(1, inProgress.Providers.ActiveResponses);

            handler.ReleaseSecondDetail.TrySetResult();
            await warming.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            using (var request = new HttpRequestMessage(HttpMethod.Get, configuration.SeerrUrl + "/api/v1/diagnostic"))
            {
                request.Headers.Add("X-Api-Key", configuration.SeerrApiKey);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            }

            var before = requests.CaptureStatistics();
            var beforeTitles = titles.CaptureStatistics();
            var captured = Capture(controller);
            var provider = Assert.Single(captured.Providers.Scopes);
            Assert.Equal("seerr", provider.Provider);
            Assert.Equal(64, provider.Scope.Length);
            Assert.Equal(0, provider.References);
            Assert.Equal(429, provider.LastStatus);
            Assert.True(provider.RetryAtUtc > captured.CapturedAtUtc);
            Assert.Equal(3, provider.Counters.Requests);
            Assert.Equal(2, provider.Counters.Successes);
            Assert.Equal(1, provider.Counters.Failures);
            Assert.Equal(1, provider.Counters.RateLimited);
            Assert.Equal(1, captured.SeerrDetails!.Entries);
            Assert.Equal(0, captured.SeerrDetails.ActiveFlights);
            Assert.Equal(1, captured.SeerrDetails.Failures);
            Assert.Equal(8 * 1024 * 1024, captured.SeerrDetails.CacheBytes);
            Assert.Equal(256 * 1024, captured.SeerrDetails.EntryBytes);
            Assert.Equal(1, captured.ActiveObservations);
            Assert.Equal(1, Assert.Single(captured.ObservationCoverage, field => field.Field == nameof(TitleMetadataSnapshot.Keywords)).KnownOrExplicitlyEmpty);
            Assert.Equal(0, captured.Runtime.ResidentModels);
            var json = JsonSerializer.Serialize(captured);
            Assert.DoesNotContain(configuration.SeerrUrl, json, StringComparison.Ordinal);
            Assert.DoesNotContain(configuration.SeerrApiKey, json, StringComparison.Ordinal);
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(requests.CaptureStatistics()));
            Assert.Equal(beforeTitles, titles.CaptureStatistics());
            Assert.Equal(original, prediction.ToVector());
            Assert.Equal(3, handler.Calls);
        }
        finally
        {
            handler.ReleaseSecondDetail.TrySetResult();
            if (warming is not null) await warming.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            ControllerTestFactory.ResetPluginConfiguration();
        }
    }

    public void Dispose() => ControllerTestFactory.ResetPluginConfiguration();

    private static MetadataDiagnosticsResponse Capture(MetadataDiagnosticsController controller)
        => Assert.IsType<MetadataDiagnosticsResponse>(Assert.IsType<OkObjectResult>(controller.Get().Result).Value);

    private static Movie DiagnosticMovie(int id) => new()
    {
        Id = Guid.NewGuid(), Path = "/media/diagnostic-" + id + ".mkv", ProviderIds = new() { ["Tmdb"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) }
    };

    private sealed class DiagnosticProviderHandler : HttpMessageHandler
    {
        internal TaskCompletionSource SecondDetailStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseSecondDetail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.RequestUri!.AbsolutePath.EndsWith("/456", StringComparison.Ordinal))
            {
                SecondDetailStarted.TrySetResult();
                await ReleaseSecondDetail.Task.WaitAsync(cancellationToken);
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"id\":999}") };
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/diagnostic", StringComparison.Ordinal))
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                return response;
            }

            return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":123,"title":"Known movie","genres":[],"keywords":[],"productionCompanies":[],"credits":{"cast":[],"crew":[]}}""") };
        }
    }

    [Fact]
    public void DiagnosticsRequireElevationAndPreserveEveryCapturedPredictionAndModel()
    {
        Assert.Equal("RequiresElevation", typeof(MetadataDiagnosticsController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        var resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8));
        using var requests = new ProviderRequestCoordinator(resources);
        var titles = new TitleMetadataCache();
        var models = new Mock<IPerUserEnsembleRegistry>(MockBehavior.Strict);
        var seerr = new Mock<ISeerrDiscoveryService>(MockBehavior.Strict);
        var coverage = new MetadataCoverage();
        var prediction = new CandidateFeatures
        {
            FeatureDerivationVersion = 3, IsExternalCandidate = true, GenreSimilarity = 0,
            HasGenreEvidence = true, HasRatingMetadata = false, HasRecencyMetadata = false, HasYearMetadata = false, HasPeopleMetadata = false
        };
        var vector = prediction.ToVector();
        coverage.RecordDiscovery([prediction]);
        var before = titles.CaptureStatistics();
        var controller = new MetadataDiagnosticsController(resources, requests, titles, new TraktCacheService(), models.Object, coverage, seerr.Object);
        var response = Assert.IsType<MetadataDiagnosticsResponse>(Assert.IsType<OkObjectResult>(controller.Get().Result).Value);
        Assert.Equal(1, response.SchemaVersion);
        Assert.Equal(41, response.Limits["FeatureCount"]);
        var frame = Assert.Single(response.FeatureCoverage);
        Assert.Equal(41, frame.Features.Count);
        Assert.Equal(1, frame.Features[(int)FeatureIndex.CombinedCriticScore].Imputed);
        Assert.Equal(1, frame.Features[(int)FeatureIndex.GenreCriticInteraction].Imputed);
        Assert.All(frame.Features, feature => Assert.Equal(frame.Vectors, feature.Raw + feature.Imputed));
        Assert.Equal(vector, prediction.ToVector());
        Assert.Equal(before, titles.CaptureStatistics());
        Assert.Empty(models.Invocations);
        Assert.Empty(seerr.Invocations);
        Assert.DoesNotContain("apiKey", JsonSerializer.Serialize(response), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CoverageKeepsOnlyTwoDetachedLastSelectionFramesAndLabelsLegacyInputsSeparately()
    {
        var coverage = new MetadataCoverage();
        for (var index = 0; index < 100; index++)
        {
            coverage.RecordLibrary([new CandidateFeatures { FeatureDerivationVersion = 2 }]);
            coverage.RecordDiscovery([new CandidateFeatures { FeatureDerivationVersion = 3, IsExternalCandidate = true }]);
        }

        var frames = coverage.Capture();
        Assert.Equal(2, frames.Count);
        var library = Assert.Single(frames, frame => frame.Stage == "library-selection");
        Assert.Equal(1, library.LegacyVectors);
        ((int[])library.Raw)[0] = 12345;
        Assert.NotEqual(12345, coverage.Capture().Single(frame => frame.Stage == "library-selection").Raw[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void CoverageMatchesActualExternalPolicyWriterAndPreservesExplicitLegacyPolicy(int policy)
    {
        var profile = new UserWatchProfile();
        var preferences = new Dictionary<string, double> { ["Drama"] = 1 };
        var features = ExternalCandidateFeatureBuilder.Build(new TmdbDiscoverItem { Id = 123, Popularity = 90 }, preferences, [], 2000, PreferenceBuilder.BuildGenreExposureAnalysis(preferences, profile), profile);
        var coverage = new MetadataCoverage();
        coverage.RecordDiscovery([features], policy);
        var lower = new double[41];
        var upper = new double[41];
        features.WriteForModel(lower, Enumerable.Repeat(.25, 41).ToArray(), policy);
        features.WriteForModel(upper, Enumerable.Repeat(.75, 41).ToArray(), policy);
        var imputed = BitConverter.DoubleToInt64Bits(lower[(int)FeatureIndex.PopularityScore]) != BitConverter.DoubleToInt64Bits(upper[(int)FeatureIndex.PopularityScore]);
        var frame = Assert.Single(coverage.Capture());
        Assert.Equal(policy == 1, imputed);
        Assert.Equal(imputed ? 1 : 0, frame.Imputed[(int)FeatureIndex.PopularityScore]);
        Assert.Equal(imputed ? 0 : 1, frame.Raw[(int)FeatureIndex.PopularityScore]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void CoverageUsesActualPinnedScorerPolicyAndDoesNotPretendCurrentUnservedInputsUseALegacyModel(int policy)
    {
        var weights = new double[CandidateFeatures.FeatureCount];
        weights[(int)FeatureIndex.PopularityScore] = 1;
        var parameters = new LearnedScoringStrategy.WeightsData
        {
            Version = LearnedScoringStrategy.CurrentWeightsVersion, TrainingGeneration = 1,
            Weights = weights, Bias = 0, ImputationMeans = Enumerable.Repeat(.25, CandidateFeatures.FeatureCount).ToArray(), ModelInputPolicyVersion = policy
        };
        var learned = Assert.IsType<LearnedScoringStrategy>(LearnedScoringStrategy.FromParameters(parameters));
        using var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(genrePenaltyFloor: 1));
        var snapshot = ensemble.CaptureServingSnapshot();
        var legacy = JsonSerializer.Deserialize<CandidateFeatures>("{\"isExternalCandidate\":true,\"genreSimilarity\":0.5,\"hasGenreEvidence\":true,\"popularityScore\":0.8}", Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options)!;
        var profile = new UserWatchProfile { WatchedItems = [new() { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Drama"] }] };
        var genres = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var current = ExternalCandidateFeatureBuilder.Build(new TmdbDiscoverItem { Id = 123, GenreIds = [18], Popularity = 90 }, genres, [], 2000, PreferenceBuilder.BuildGenreExposureAnalysis(genres, profile), profile);
        Assert.Equal(0, legacy.FeatureDerivationVersion);
        Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, current.FeatureDerivationVersion);
        Assert.True(snapshot.LearnedParticipatesIn(legacy.FeatureDerivationVersion, (int)FeatureIndex.PopularityScore));
        Assert.False(snapshot.LearnedParticipatesIn(current.FeatureDerivationVersion, (int)FeatureIndex.PopularityScore));
        Assert.Equal(policy == 0 ? .8 : .25, learned.Score(legacy), 12);
        Assert.Equal(ensemble.Score(legacy), snapshot.Strategy.Score(legacy), 12);
        Assert.Equal(ensemble.Score(current), snapshot.Strategy.Score(current), 12);
        var coverage = new MetadataCoverage();
        coverage.RecordDiscoverySelection([legacy, current], snapshot.Strategy);
        var frames = coverage.Capture();
        var model = Assert.Single(frames, frame => frame.Stage.Contains("learned-policy", StringComparison.Ordinal));
        var heuristic = Assert.Single(frames, frame => frame.Stage.EndsWith(":heuristic", StringComparison.Ordinal));
        Assert.Equal(1, model.Vectors);
        Assert.Equal(policy == 1 ? 1 : 0, model.Imputed[(int)FeatureIndex.PopularityScore]);
        Assert.Equal(policy == 0 ? 1 : 0, model.Raw[(int)FeatureIndex.PopularityScore]);
        Assert.Equal(1, heuristic.Raw[(int)FeatureIndex.PopularityScore]);
        Assert.Equal(0, heuristic.Imputed[(int)FeatureIndex.PopularityScore]);
    }
}
