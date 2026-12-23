using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;

/// <summary>
///     Tests the external-candidate scoring seam used by the Trakt source: config/profile guards, mapping of
///     public candidates, parental filtering, source-rank ordering, relaxed quality floors, the own-recommendation
///     exclusion, and feature-reason preservation. Scoring internals are covered by the existing discovery suite;
///     here we assert the seam's observable contract.
/// </summary>
[Collection("ConfigOverride")]
public sealed class SeerrDiscoveryExternalScoringTests : IDisposable
{
    [Theory]
    [InlineData(PredictionOrigin.SeerrPersonal)]
    [InlineData(PredictionOrigin.TraktPersonal)]
    [InlineData(PredictionOrigin.TraktTrending)]
    [InlineData(PredictionOrigin.SimklPersonal)]
    [InlineData(PredictionOrigin.SimklTrending)]
    public void OriginSurvivesClonesAndSerializationWithoutBeingInferredFromLinks(PredictionOrigin origin)
    {
        var card = new DiscoveryRecommendation { PredictionOrigin = origin, TraktSlug = "not-origin-evidence" };
        var clone = card.Clone();
        Assert.Equal(origin, clone.PredictionOrigin);
        var json = System.Text.Json.JsonSerializer.Serialize(clone);
        Assert.Equal(origin, System.Text.Json.JsonSerializer.Deserialize<DiscoveryRecommendation>(json)!.PredictionOrigin);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<DiscoveryRecommendation>("{\"TraktSlug\":\"legacy\"}")!.PredictionOrigin);
    }

    private static readonly string TraktScope = TitleMetadataCache.SourceDigest(new("trakt", "https://api.trakt.tv", "public-metadata"), null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturedMetadataConfigurationNeverReturnsTheOppositeTlsPolicyDuringConcurrentMutation(bool expectedSkip)
    {
        var service = CreateService();
        var current = Plugin.Instance!.Configuration;
        var capture = typeof(SeerrDiscoveryService).GetMethod("CurrentMetadataConfiguration", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var started = new ManualResetEventSlim();
        using var stop = new ManualResetEventSlim();
        var flips = 0;
        var mutator = Task.Factory.StartNew(() =>
        {
            while (!stop.IsSet)
            {
                current.SeerrSkipCertificateValidation = !current.SeerrSkipCertificateValidation;
                Thread.MemoryBarrier();
                if (Interlocked.Increment(ref flips) == 100) started.Set();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var snapshots = new List<PluginConfiguration?>();
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            for (var iteration = 0; iteration < 100; iteration++)
            {
                snapshots.Add((PluginConfiguration?)capture.Invoke(service, [new Uri("https://seerr.example.com/"), "seerr-key", expectedSkip]));
            }
        }
        finally
        {
            stop.Set();
            await mutator.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        Assert.Equal(100, snapshots.Count);
        Assert.True(Volatile.Read(ref flips) >= 100);
        Assert.All(snapshots.OfType<PluginConfiguration>(), snapshot => Assert.Equal(expectedSkip, snapshot.SeerrSkipCertificateValidation));
        current.SeerrSkipCertificateValidation = expectedSkip;
        var stable = Assert.IsType<PluginConfiguration>(capture.Invoke(service, [new Uri("https://seerr.example.com/"), "seerr-key", expectedSkip]));
        Assert.Equal(expectedSkip, stable.SeerrSkipCertificateValidation);
        Assert.NotSame(current, stable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MetadataConfigurationValidatesTheDetachedPolicyAndPreservesNormalReuse(bool expectedSkip)
    {
        var service = CreateService();
        var current = Plugin.Instance!.Configuration;
        current.SeerrSkipCertificateValidation = expectedSkip;
        current.RadarrInstances = [new() { Url = "https://radarr.example.test", ApiKey = "arr-key", SkipCertificateValidation = true }];
        current.SimklSourcingEnabled = true;
        var capture = typeof(SeerrDiscoveryService).GetMethod("CurrentMetadataConfiguration", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var snapshot = Assert.IsType<PluginConfiguration>(capture.Invoke(service, [new Uri("https://seerr.example.com/"), "seerr-key", expectedSkip]));
        var scope = TitleMetadataCache.SeerrScope(snapshot, null);
        Assert.Null(capture.Invoke(service, [new Uri("https://seerr.example.com/"), "seerr-key", !expectedSkip]));
        Assert.Null(capture.Invoke(service, [new Uri("https://other.example.test/"), "seerr-key", expectedSkip]));
        Assert.Null(capture.Invoke(service, [new Uri("https://seerr.example.com/"), "other-key", expectedSkip]));
        current.SeerrSkipCertificateValidation = !expectedSkip;
        current.RadarrInstances[0].Url = "https://changed.example.test";
        Assert.Equal(expectedSkip, snapshot.SeerrSkipCertificateValidation);
        Assert.NotEqual(scope, TitleMetadataCache.SeerrScope(current, null));
        Assert.Equal("https://radarr.example.test", Assert.Single(snapshot.RadarrInstances).Url);
        Assert.True(snapshot.RadarrInstances[0].SkipCertificateValidation);
        Assert.NotSame(current.RadarrInstances[0], snapshot.RadarrInstances[0]);
        Assert.True(snapshot.SimklSourcingEnabled);
    }

    [Theory]
    [InlineData(false, "Action")]
    [InlineData(true, "Animation")]
    public async Task ConcurrentGenreRefreshCannotRewriteCardOrReasonWithoutActualDetailGenres(bool detailGenres, string expectedGenre)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var profile = _history.Object.GetUserWatchProfile(user)!;
        profile.GenreDistribution = new() { ["Action"] = 100, ["Animation"] = 99 };
        var cache = new TitleMetadataCache();
        var initial = cache.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot
        {
            TmdbId = 101, GenreIds = [28], SourceGenres = ["Action"], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1)
        }, null);
        var candidate = Candidate(101);
        candidate.GenreIds = [];
        candidate.SourceGenres = ["Action"];
        candidate.SourceGenresFromMetadata = true;
        candidate.TitleMetadata = initial;
        _detailById[101] = detailGenres ? "{\"id\":101,\"genres\":[{\"id\":16,\"name\":\"Animation\"}]}" : "{\"id\":101,\"overview\":\"Partial\"}";
        _onDetailFetch = () => cache.Store(Plugin.Instance!.Configuration, new()
        {
            TmdbId = 101, GenreIds = [16], SourceGenres = ["Animation"], FetchedAtUtc = DateTime.UtcNow
        });
        var result = await CreateService(titleMetadataCache: cache).ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken);
        var card = Assert.Single(result!.Recommendations);
        Assert.Equal(expectedGenre, Assert.Single(card.Genres));
        Assert.Equal("reasonGenre", card.ReasonKey);
        Assert.Equal(expectedGenre, card.RelatedInfo);
        Assert.Equal("reasonGenre: " + expectedGenre, card.Reason);
        Assert.True(card.ScoringFeatures!.HasGenreEvidence);
        Assert.True(card.ScoringFeatures.GenreSimilarity > .3);
        var preferences = PreferenceBuilder.BuildGenrePreferenceVector(profile, new Dictionary<Guid, int>());
        Assert.Equal(SimilarityComputer.ComputeGenreSimilarity([expectedGenre], preferences), card.ScoringFeatures.GenreSimilarity);
        Assert.NotEqual(SimilarityComputer.ComputeGenreSimilarity([detailGenres ? "Action" : "Animation"], preferences), card.ScoringFeatures.GenreSimilarity);
        Assert.Equal("Action", Assert.Single(candidate.SourceGenres!));
        Assert.Equal(2, _detailCalls);
    }

    [Theory]
    [InlineData(51, 50, false)]
    [InlineData(51, 51, false)]
    [InlineData(0, 0, false)]
    [InlineData(50, 50, true)]
    public async Task RosterEmptyPageCannotEraseAnEarlierLargerReportedTotal(int firstTotal, int emptyTotal, bool linked)
    {
        var calls = 0;
        var user = Guid.NewGuid();
        using var responses = new ResponseOwner();
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            Interlocked.Increment(ref calls);
            var first = request.RequestUri!.Query.Contains("skip=0", StringComparison.Ordinal) && firstTotal > 0;
            var total = first ? firstTotal : emptyTotal;
            var rows = first ? Enumerable.Range(1, 50).Select(id => new { id, jellyfinUserId = id == 1 ? user.ToString("N") : null }).ToArray() : [];
            var body = System.Text.Json.JsonSerializer.Serialize(new { results = rows, pageInfo = new { results = total, pages = (total + 49) / 50 } });
            return Task.FromResult(responses.Own(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }));
        }));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(client);
        var service = CreateService(options: new(HttpFactory: factory.Object));
        Assert.Equal(linked ? 1 : (int?)null, await service.ResolveSeerrUserIdAsync(user, TestContext.Current.CancellationToken));
        var roster = await service.GetSeerrUsersAsync(TestContext.Current.CancellationToken);
        Assert.Equal(linked ? 50 : 0, roster.Count);
        var expectedCalls = firstTotal == 0 ? 2 : 4;
        if (linked) expectedCalls = 1;
        Assert.Equal(expectedCalls, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(42)]
    public async Task PreSubmitStatusDeferralReturnsFailureWithoutPostForAdminAndUser(int? seerrUser)
    {
        _detailFailure = new ProviderDeferredException(TimeSpan.FromMinutes(7), HttpStatusCode.TooManyRequests, "private cooldown");
        var result = await CreateService().SubmitRequestAsync(101, "movie", seerrUser, null, null, null, TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Contains("temporarily deferred", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private cooldown", result.Message, StringComparison.Ordinal);
        Assert.Equal(1, _detailCalls);
        Assert.Equal(HttpMethod.Get, Assert.Single(_requestMethods));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedMetadataAndAcquisitionWitnessStayBoundToActualTlsTransportAcrossPolicyChange(bool changeDuringFetch)
    {
        var user = Guid.NewGuid();
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(new UserWatchProfile { UserId = user, GenreDistribution = new() { ["Animation"] = 10 } });
        var config = Plugin.Instance!.Configuration;
        config.SeerrSkipCertificateValidation = true;
        var cache = new TitleMetadataCache();
        cache.Store(config, new() { TmdbId = 101, GenreIds = [16], CommunityRating = 8, Keywords = ["private-era-theme"], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        var originalScope = TitleMetadataCache.SeerrScope(config, null);
        if (!changeDuringFetch) config.SeerrSkipCertificateValidation = false;
        _detailById[101] = "{\"id\":101,\"overview\":\"Partial\"}";
        if (changeDuringFetch) _onDetailFetch = () => config.SeerrSkipCertificateValidation = false;
        var candidate = Candidate(101);
        candidate.GenreIds = [];
        candidate.VoteAverageValue = null;
        var result = await CreateService(titleMetadataCache: cache).ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken);
        var card = Assert.Single(result!.Recommendations);
        Assert.Equal(changeDuringFetch, result.ActualPosterSkipCertificateValidation);
        Assert.Equal(result.ActualPosterSkipCertificateValidation, result.Clone().ActualPosterSkipCertificateValidation);
        Assert.DoesNotContain("ActualPosterSkipCertificateValidation", System.Text.Json.JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.NotEqual(originalScope, TitleMetadataCache.SeerrScope(config, null));
        var strict = cache.Get(config, 101, "movie");
        Assert.Null(strict?.GenreIds);
        Assert.Null(strict?.Keywords);
        Assert.Null(strict?.CommunityRating);
        if (!changeDuringFetch)
        {
            Assert.Empty(card.Genres);
            Assert.False(card.IsPersonalized);
            Assert.False(card.HasRatingMetadata);
            Assert.Equal(.5, card.ScoringFeatures!.CombinedCriticScore);
        }
        config.SeerrSkipCertificateValidation = true;
        Assert.Equal(8, cache.Get(config, 101, "movie")!.CommunityRating);
        Assert.Equal(2, _detailCalls);
    }

    [Fact]
    public async Task MixedPersonalAndColdCardsPublishOneAggregateWithActualCalledScorers()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var learned = LearnedScoringStrategy.FromAcceptedParameters(new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters());
        using var neural = new NeuralScoringStrategy();
        using var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(1), neural, ownsNeural: false);
        ensemble.InitializeOperatingPrior(new AcceptedPrediction(ensemble.HeuristicStrategy, learned.CapturePredictionSnapshot(), null, new AdmissionMixture(.4, 0), .3, CandidateFeatures.CurrentFeatureDerivationVersion));
        var captured = ensemble.CaptureServingSnapshot();
        var registry = new Mock<IPerUserEnsembleRegistry>();
        registry.Setup(value => value.GetEnsembleForUser(user)).Returns(ensemble);
        var coverage = new MetadataCoverage();
        _onDetailFetch = () => ensemble.Reconfigure(0, 0, 1);
        var cold = Candidate(102);
        cold.GenreIds = [];
        var result = await CreateService(options: new(ScoringRegistry: registry.Object, Coverage: coverage)).ScoreExternalCandidatesAsync(user, [Candidate(101), cold], TestContext.Current.CancellationToken);
        Assert.Equal(2, result!.Recommendations.Count);
        var personalCard = Assert.Single(result.Recommendations, card => card.IsPersonalized);
        var coldCard = Assert.Single(result.Recommendations, card => !card.IsPersonalized);
        Assert.Equal(captured.Strategy.Score(personalCard.ScoringFeatures!), personalCard.Score);
        var coldFeatures = coldCard.ScoringFeatures!;
        Assert.Equal(EngineConstants.ComputeColdStartPrior(coldFeatures.CombinedCriticScore, coldFeatures.RecencyScore,
            coldFeatures.HasPopularityMetadata == true ? coldFeatures.PopularityScore : null), coldCard.Score);
        var frames = coverage.Capture();
        Assert.Equal(2, frames.Count);
        var learnedFrame = Assert.Single(frames, frame => frame.Stage.Contains(":learned-policy", StringComparison.Ordinal));
        Assert.Equal(1, learnedFrame.Vectors);
        Assert.Equal(CandidateFeatures.FeatureCount, learnedFrame.Raw.Count);
        for (var index = 0; index < CandidateFeatures.FeatureCount; index++)
        {
            Assert.Equal(index < captured.LearnedInputFeatureCount ? 1 : 0, learnedFrame.Raw[index] + learnedFrame.Imputed[index]);
        }

        var prior = Assert.Single(frames, frame => frame.Stage == "discovery-selection:heuristic");
        Assert.Equal(1, prior.Vectors);
        Assert.All(prior.Raw, count => Assert.Equal(1, count));
        Assert.All(prior.Imputed, count => Assert.Equal(0, count));
        Assert.Equal(4, _detailCalls);
    }

    [Fact]
    public async Task RestrictedExternalCertificationDispatchesSourceRankBeforeTwelveSlowRatedTitles()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 6);
        var calls = new List<int>();
        using var responses = new ResponseOwner();
        using var handler = new MetadataHandler(async (request, token) =>
        {
            var id = int.Parse(request.RequestUri!.Segments[^1], System.Globalization.CultureInfo.InvariantCulture);
            lock (calls) calls.Add(id);
            if (id != 99) await Task.Delay(TimeSpan.FromSeconds(12), token);
            var body = "{\"id\":" + id + ",\"genres\":[{\"id\":28,\"name\":\"Action\"}],\"releases\":{\"results\":[{\"iso_3166_1\":\"DE\",\"release_dates\":[{\"certification\":\"6\"}]}]}}";
            return responses.Own(new HttpResponseMessage(HttpStatusCode.OK) { Content = new LifetimeContent(body) });
        });
        using var client = new HttpClient(handler, disposeHandler: false);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(client);
        var candidates = Enumerable.Range(1, 12).Select(id => { var candidate = Candidate(id); candidate.SourceRank = id; return candidate; }).ToList();
        var first = Candidate(99);
        first.SourceRank = 0;
        first.VoteAverageValue = null;
        candidates.Add(first);
        candidates.Add(first); // The typed duplicate must not consume another certification request.
        var result = await CreateService(options: new(HttpFactory: factory.Object)).ScoreExternalCandidatesAsync(user, candidates, TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(99, result.Recommendations[0].TmdbId);
        Assert.Equal(0, result.Recommendations[0].SourceRank);
        Assert.True(result.Recommendations[0].AvailabilityVerified);
        Assert.Equal(99, calls[0]);
        Assert.Equal(3, calls.Take(3).Distinct().Count());
        Assert.Single(result.Recommendations, card => card.TmdbId == 99);
        Assert.Equal(result.Recommendations.OrderBy(card => card.SourceRank), result.Recommendations);
        Assert.InRange(calls.Count, 2, 26);
        Assert.Equal(40_000, SeerrDiscoveryService.RequiredMetadataBudgetMs);
        Assert.Equal(12_000, SeerrDiscoveryService.MetadataEnrichmentTimeoutMs);
    }

    [Theory]
    [InlineData(0, 0, true, 4, false)]
    [InlineData(1, 1, true, 4, false)]
    [InlineData(0, 1, true, 4, false)]
    [InlineData(1, 0, true, 4, false)]
    [InlineData(1, 1, false, 4, false)]
    [InlineData(1, 1, true, 0, false)]
    [InlineData(1, 1, true, 2, false)]
    [InlineData(1, 1, true, 3, false)]
    [InlineData(1, 1, true, 4, true)]
    public async Task ProductionDiscoveryCoverageUsesCapturedParticipatingScorerDespiteMidPassReconfiguration(int learnedPolicy, int neuralPolicy, bool active, int priorDerivation, bool cold)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        if (cold) _history.Setup(history => history.GetUserWatchProfile(user)).Returns(new UserWatchProfile { UserId = user });
        var learnedParameters = new LearnedScoringStrategy().CapturePredictionSnapshot().ExportParameters();
        learnedParameters.ModelInputPolicyVersion = learnedPolicy;
        var learned = LearnedScoringStrategy.FromAcceptedParameters(learnedParameters);
        using var seed = new NeuralScoringStrategy();
        var neuralParameters = seed.CaptureTrainingCheckpoint();
        neuralParameters.ModelInputPolicyVersion = neuralPolicy;
        neuralParameters.TrainingGeneration = 1;
        using var neural = NeuralScoringStrategy.FromParameters(neuralParameters)!;
        using var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(1), neural, blendBounds: new(.6, .75, 1), ownsNeural: false);
        ensemble.InitializeOperatingPrior(new AcceptedPrediction(ensemble.HeuristicStrategy, learned.CapturePredictionSnapshot(), neural.CapturePredictionSnapshot(CandidateFeatures.CurrentFeatureDerivationVersion), new AdmissionMixture(.4, .2), .3, priorDerivation));
        if (!active) ensemble.Reconfigure(0, 0, 1);
        var captured = ensemble.CaptureServingSnapshot();
        var registry = new Mock<IPerUserEnsembleRegistry>();
        registry.Setup(value => value.GetEnsembleForUser(user)).Returns(ensemble);
        var coverage = new MetadataCoverage();
        var service = CreateService(options: new(ScoringRegistry: registry.Object, Coverage: coverage));
        _onDetailFetch = () => ensemble.Reconfigure(0, 0, 1);
        double[]? originalFeatures = null;
        service.GetType().GetProperty("ObserveScoringStage", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service,
            (Action<string, ExternalCandidateFeatureBuilder.Context, IReadOnlyList<TmdbDiscoverItem>>)((stage, context, candidates) =>
            {
                if (stage == "final") originalFeatures = ExternalCandidateFeatureBuilder.Build(Assert.Single(candidates), context).ToVector();
            }));

        var result = await service.ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        var recommendation = Assert.Single(result!.Recommendations);
        var features = recommendation.ScoringFeatures!;
        Assert.NotNull(originalFeatures);
        Assert.Equal(originalFeatures, features.ToVector());
        Assert.Equal(BitConverter.DoubleToInt64Bits(InvokeScoringStage<double>("ScoreExternalCandidate", null, features, cold ? null : captured.Strategy)), BitConverter.DoubleToInt64Bits(recommendation.Score));
        Assert.True(_detailCalls > 0);
        registry.Verify(value => value.GetEnsembleForUser(user), cold ? Times.Never() : Times.Once());
        var frames = coverage.Capture();
        var participates = active && priorDerivation == CandidateFeatures.CurrentFeatureDerivationVersion && !cold;
        Assert.Equal(participates ? 2 : 1, frames.Count);
        if (!participates)
        {
            var frame = Assert.Single(frames);
            Assert.Equal("discovery-selection:heuristic", frame.Stage);
            Assert.Equal(1, frame.Vectors);
            Assert.All(frame.Raw, count => Assert.Equal(1, count));
            Assert.All(frame.Imputed, count => Assert.Equal(0, count));
            return;
        }

        Assert.True(captured.LearnedParticipatesIn(features.FeatureDerivationVersion, 0));
        Assert.True(captured.NeuralParticipatesIn(features.FeatureDerivationVersion, 0));
        Assert.False(ensemble.CaptureServingSnapshot().LearnedParticipatesIn(features.FeatureDerivationVersion, 0));
        Assert.False(ensemble.CaptureServingSnapshot().NeuralParticipatesIn(features.FeatureDerivationVersion, 0));
        foreach (var component in new[] { (Name: "learned", Policy: captured.LearnedModelInputPolicyVersion), (Name: "neural", Policy: captured.NeuralModelInputPolicyVersion) })
        {
            var policy = Assert.IsType<int>(component.Policy);
            var frame = Assert.Single(frames, frame => frame.Stage == "discovery-selection:" + component.Name + "-policy" + component.Policy);
            Assert.Equal(1, frame.Vectors);
            var lower = new double[CandidateFeatures.FeatureCount];
            var upper = new double[CandidateFeatures.FeatureCount];
            features.WriteForModel(lower, Enumerable.Repeat(.25, CandidateFeatures.FeatureCount).ToArray(), policy);
            features.WriteForModel(upper, Enumerable.Repeat(.75, CandidateFeatures.FeatureCount).ToArray(), policy);
            var index = (int)FeatureIndex.PopularityScore;
            Assert.Equal(Math.Abs(lower[index] - upper[index]) > 1e-12 ? 1 : 0, frame.Imputed[index]);
            Assert.Equal(1 - frame.Imputed[index], frame.Raw[index]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MeasuredDetailZeroReplacesOnlyProvisionalCachedEight(bool ranked)
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var reference = DateTime.UtcNow;
        cache.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 77, CommunityRating = 8, FetchedAtUtc = reference.AddMinutes(-1) });
        var details = 0;
        using var responses = new ResponseOwner();
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            if (service.CaptureMetadataStatistics().ActiveFlights > 0) Interlocked.Increment(ref details);
            return Task.FromResult(responses.Own(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":77,\"voteAverage\":0}") }));
        }));
        var candidate = new TmdbDiscoverItem { Id = 77 };
        var context = ReplayScoringContext(new() { UserId = Guid.NewGuid() }, [candidate], reference, ranked, client);
        context.GetType().GetProperty("CaptureLiveMetadataAcquisitions")!.SetValue(context, true);
        var selected = await InvokeScoringStage<Task<List<DiscoveryRecommendation>>>("ScoreCandidatesForUserAsync", service, context, TestContext.Current.CancellationToken);
        Assert.Equal(1, details);
        Assert.Equal(0, candidate.VoteAverageValue);
        if (ranked)
        {
            var card = Assert.Single(selected);
            Assert.Equal(0, card.TmdbRating);
            Assert.Equal(0, card.ScoringFeatures!.CombinedCriticScore);
        }
        else
        {
            Assert.Empty(selected);
        }
    }

    [Theory]
    [InlineData("source-zero")]
    [InlineData("detail-zero")]
    [InlineData("cache-zero")]
    [InlineData("unknown")]
    public async Task RankedRatingAuthorityPreservesMeasuredZeroAndUnknownAtTheSameDetailBudget(string evidence)
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var reference = DateTime.UtcNow;
        if (evidence == "cache-zero") cache.Store(Plugin.Instance!.Configuration, new() { TmdbId = 77, CommunityRating = 0, FetchedAtUtc = reference.AddMinutes(-1) });
        var details = 0;
        var calls = 0;
        using var responses = new ResponseOwner();
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            Interlocked.Increment(ref calls);
            if (service.CaptureMetadataStatistics().ActiveFlights > 0) Interlocked.Increment(ref details);
            var numeric = string.Empty;
            if (evidence == "source-zero") numeric = ",\"voteAverage\":8";
            else if (evidence == "detail-zero") numeric = ",\"voteAverage\":0";
            return Task.FromResult(responses.Own(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":77" + numeric + "}") }));
        }));
        var candidate = new TmdbDiscoverItem { Id = 77, VoteAverageValue = evidence == "source-zero" ? 0 : null };
        var context = ReplayScoringContext(new() { UserId = Guid.NewGuid() }, [candidate], reference, true, client);
        context.GetType().GetProperty("CaptureLiveMetadataAcquisitions")!.SetValue(context, true);
        var selected = await InvokeScoringStage<Task<List<DiscoveryRecommendation>>>("ScoreCandidatesForUserAsync", service, context, TestContext.Current.CancellationToken);
        var card = Assert.Single(selected);
        Assert.Equal(evidence != "unknown", card.HasRatingMetadata);
        Assert.Equal(evidence == "unknown" ? .5 : 0, card.ScoringFeatures!.CombinedCriticScore);
        Assert.Equal(0, card.TmdbRating);
        Assert.Equal(1, details);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RawDetailCachedAfterCaptureCannotSupplyScoringFieldsOrCreateAnotherFetch()
    {
        var service = CreateService();
        var reference = DateTime.UtcNow;
        var calls = 0;
        using var responses = new ResponseOwner();
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(responses.Own(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":77,\"voteAverage\":8,\"genres\":[{\"id\":28,\"name\":\"Action\"}],\"keywords\":[{\"id\":1,\"name\":\"theme\"}]}") }));
        }));
        Assert.True(await InvokeScoringStage<Task<bool>>("EnrichCandidateWithMetadataAsync", service, client, new Uri("https://seerr.example.com"), "seerr-key", new TmdbDiscoverItem { Id = 77 }, TestContext.Current.CancellationToken, false));
        var candidate = new TmdbDiscoverItem { Id = 77 };
        var context = ReplayScoringContext(new() { UserId = Guid.NewGuid() }, [candidate], reference, client: client);
        var selected = await InvokeScoringStage<Task<List<DiscoveryRecommendation>>>("ScoreCandidatesForUserAsync", service, context, TestContext.Current.CancellationToken);
        Assert.Empty(selected);
        Assert.Null(candidate.VoteAverageValue);
        Assert.Null(candidate.KnownKeywords);
        Assert.Empty(candidate.GenreIds);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task MandatoryEnrichmentUsesTheSameCapturedClockBeforeFinalScoring()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: 6);
        var service = CreateService();
        const string body = "{\"id\":101,\"voteAverage\":8,\"adult\":false,\"genres\":[],\"releases\":{\"results\":[{\"iso_3166_1\":\"DE\",\"release_dates\":[{\"certification\":\"6\"}]}]}}";
        _history.Setup(history => history.GetSeriesEpisodeCounts()).Callback(() =>
        {
            var detail = System.Text.Json.JsonSerializer.Deserialize<SeerrMediaDetailResponse>(body)!;
            var key = typeof(SeerrDiscoveryService).GetMethod("MetadataCacheKey", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new Uri("https://seerr.example.com"), "seerr-key", "api/v1/movie/101"]);
            typeof(SeerrDiscoveryService).GetMethod("CacheValidatedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [key, detail, DateTime.UtcNow, SeerrTitleStatus.Parse(body, 101, "movie")]);
        }).Returns(new Dictionary<Guid, int>());
        var candidate = Candidate(101);
        candidate.VoteAverageValue = null;
        var result = await service.ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken);
        Assert.Null(result);
        Assert.Equal(0, _detailCalls);
        Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
    }

    [Fact]
    public async Task StatusDeferralPropagatesOriginalRetryWithoutAnotherTransport()
    {
        var service = CreateService();
        var original = new ProviderDeferredException(TimeSpan.FromMinutes(7), HttpStatusCode.TooManyRequests, "original cooldown");
        var calls = 0;
        using var client = new HttpClient(new MetadataHandler((request, token) => { Interlocked.Increment(ref calls); throw original; }));
        var operation = InvokeScoringStage<Task<SeerrTitleStatus>>("FetchTitleStatusAsync", service, client, (new Uri("https://seerr.example.com"), "seerr-key"), 77, "movie", null, CancellationToken.None, TestContext.Current.CancellationToken);
        Assert.Same(original, await Assert.ThrowsAsync<ProviderDeferredException>(() => operation));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void DedupQualityDoesNotLoseQualifyingRatingToNewerReleaseYear()
    {
        var rows = new List<TmdbDiscoverItem> { new() { Id = 77, SourceYear = 2025, VoteAverage = 4 }, new() { Id = 77, SourceYear = 2024, VoteAverage = 8 } };
        var selected = InvokeScoringStage<List<TmdbDiscoverItem>>("DeduplicateAndFilterAt", null, rows, new HashSet<(int, string)>(), null, 5d, 0d, false, DateTime.UtcNow);
        Assert.Equal(8, Assert.Single(selected).VoteAverage);
    }

    [Fact]
    public async Task CallerCancellationIsObservedBeforeUnconfiguredPosterNoWorkReturn()
    {
        var service = CreateService();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.HydratePosterPathsAsync(Guid.NewGuid(), new DiscoveryResult(), cancellation.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultTlsHydrationValidatesNullAndCancellationBeforePolicyNoWork(bool nullResult)
    {
        var service = new Mock<ISeerrDiscoveryService> { CallBase = true };
        var user = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        var policy = !Plugin.Instance!.Configuration.SeerrSkipCertificateValidation;
        if (nullResult)
        {
            var error = await Assert.ThrowsAsync<ArgumentNullException>(() => service.Object.HydratePosterPathsAsync(user, null!, policy, cancellation.Token));
            Assert.Equal("result", error.ParamName);
        }
        else
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.Object.HydratePosterPathsAsync(user, new DiscoveryResult { UserId = user }, policy, cancellation.Token));
        }

        service.Verify(value => value.HydratePosterPathsAsync(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task DefaultTlsHydrationNeverDelegatesToUnattestedLegacyTransport()
    {
        var service = new Mock<ISeerrDiscoveryService> { CallBase = true };
        var user = Guid.NewGuid();
        var result = new DiscoveryResult { UserId = user };
        using var cancellation = new CancellationTokenSource();
        service.Setup(value => value.HydratePosterPathsAsync(user, result, cancellation.Token)).Returns(async () =>
        {
            await cancellation.CancelAsync();
            return result.Clone();
        });
        var clone = await service.Object.HydratePosterPathsAsync(user, result, Plugin.Instance!.Configuration.SeerrSkipCertificateValidation, cancellation.Token);
        Assert.NotSame(result, clone);
        Assert.Null(clone.ActualPosterSkipCertificateValidation);
        Assert.Equal(result.GeneratedAt, clone.GeneratedAt);
        service.Verify(value => value.HydratePosterPathsAsync(user, result, cancellation.Token), Times.Never());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"pages\":1,\"results\":100}")]
    public async Task FullRosterPageWithoutConsistentCompletionWitnessIsNotComplete(string? pageInfo)
    {
        var service = CreateService();
        var calls = 0;
        using var responses = new ResponseOwner();
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(responses.Own(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"results\":" + System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1, 50).Select(id => new { id })) + (pageInfo is null ? "" : ",\"pageInfo\":" + pageInfo) + "}") }));
        }));
        var result = await InvokeScoringStage<Task<(IReadOnlyList<SeerrUser> Users, bool Complete)>>("FetchAllUserPagesAsync", service, client, new Uri("https://seerr.example.com"), "seerr-key", TestContext.Current.CancellationToken);
        Assert.False(result.Complete);
        Assert.InRange(calls, 1, 20);
    }

    [Fact]
    public async Task SupplementalSeedFailureRetainsThreeSuccessfulPublicQueriesWithoutRefetch()
    {
        var service = CreateService();
        var calls = 0;
        using var responses = new ResponseOwner();
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            Interlocked.Increment(ref calls);
            var seed = request.RequestUri!.AbsolutePath.EndsWith("recommendations", StringComparison.Ordinal);
            return Task.FromResult(responses.Own(new HttpResponseMessage(seed ? HttpStatusCode.BadGateway : HttpStatusCode.OK) { Content = new StringContent(seed ? "{}" : "{\"results\":[{\"id\":77,\"voteAverage\":8}]}") }));
        }));
        var personalType = typeof(SeerrDiscoveryService).GetNestedType("PersonalRetrievalContext", BindingFlags.NonPublic)!;
        var personal = Activator.CreateInstance(personalType, [null, new Dictionary<string, int> { ["movie"] = 7 }]);
        var candidates = new List<TmdbDiscoverItem>();
        await InvokeScoringStage<Task>("GatherNormalCandidatesAsync", service, client, new Uri("https://seerr.example.com"), "key", new List<string> { "Unmapped genre" }, personal, candidates, TestContext.Current.CancellationToken);
        Assert.Equal(3, candidates.Count);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task RestrictedCertificationDispatchesExplicitlyRatedCandidateBeforeTwelveUnratedTimeouts()
    {
        var service = CreateService(configureLocalization: mapper => mapper.Setup(value => value.GetRatingScore("PG", "US")).Returns(new ParentalRatingScore(6, null)));
        var calls = new List<int>();
        var rated = new TmdbDiscoverItem { Id = 99, VoteAverage = 8 };
        var candidates = Enumerable.Range(1, 12).Select(id => new TmdbDiscoverItem { Id = id }).Append(rated).ToList();
        using var client = new HttpClient(new MetadataHandler(async (request, token) =>
        {
            var id = int.Parse(request.RequestUri!.Segments[^1], System.Globalization.CultureInfo.InvariantCulture);
            lock (calls) calls.Add(id);
            if (id != 99) await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":99,\"voteAverage\":8,\"adult\":false,\"releases\":{\"results\":[{\"iso_3166_1\":\"US\",\"release_dates\":[{\"certification\":\"PG\"}]}]}}") };
        }));
        await InvokeScoringStage<Task>("EnrichRequiredMetadataAsync", service, client, new Uri("https://seerr.example.com"), "seerr-key", candidates, TestContext.Current.CancellationToken, false).WaitAsync(TimeSpan.FromSeconds(50), TestContext.Current.CancellationToken);
        Assert.Equal(99, calls[0]);
        Assert.InRange(calls.Count, 1, 13);
        Assert.True(rated.MetadataFetchSucceeded);
        Assert.NotNull(rated.CertificationScore);
        Assert.All(candidates.Where(item => item.Id != 99), item => Assert.Null(item.CertificationScore));
        Assert.Equal(3, typeof(SeerrDiscoveryService).GetField("MetadataEnrichmentParallelism", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue());
        Assert.Equal(40_000, SeerrDiscoveryService.RequiredMetadataBudgetMs);
        Assert.Equal(12_000, SeerrDiscoveryService.MetadataEnrichmentTimeoutMs);
    }

    [Theory]
    [InlineData(PredictionOrigin.TraktPersonal)]
    [InlineData(PredictionOrigin.TraktTrending)]
    public async Task TrustedExternalPredictionOriginSurvivesMappingAndRecommendationProjection(PredictionOrigin origin)
    {
        var owner = Guid.Parse("00000000-0000-0000-0000-000000000021");
        SetupProfile(owner);
        var candidate = Candidate(101);
        candidate.PredictionOrigin = origin;
        var result = await CreateService().ScoreExternalCandidatesAsync(owner, [candidate], TestContext.Current.CancellationToken);
        Assert.Equal(origin, Assert.Single(result!.Recommendations).PredictionOrigin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColdStartDistinguishesAbsentPopularityFromMeasuredZero(bool known)
    {
        var features = new CandidateFeatures { CombinedCriticScore = .8, RecencyScore = .4, PopularityScore = 0, HasPopularityMetadata = known };
        var method = typeof(SeerrDiscoveryService).GetMethod("ScoreExternalCandidate", BindingFlags.Static | BindingFlags.NonPublic)!;
        var score = Assert.IsType<double>(method.Invoke(null, [features, null]));
        Assert.Equal(EngineConstants.ComputeColdStartPrior(.8, .4, known ? 0 : null), score);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualPreScoresAndSourceRanksHaveIdentityStableFrontiers(bool ranked)
    {
        var profile = new UserWatchProfile { UserId = Guid.Parse("00000000-0000-0000-0000-000000000010") };
        var time = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var features = ReplayFeatureContext(profile, time);
        static List<TmdbDiscoverItem> Items() => Enumerable.Range(1, 45).Select(id => new TmdbDiscoverItem { Id = id, MediaType = id % 2 == 0 ? "tv" : "movie", VoteAverage = 8, SourceRank = 0 }).ToList();
        int[] Frontier(List<TmdbDiscoverItem> items)
        {
            var context = ReplayScoringContext(profile, items, time, ranked);
            var ordered = InvokeScoringStage<List<TmdbDiscoverItem>>("PreScoreCandidates", null, context, features, null);
            return PersonalDiscoveryRetrieval.DetailFrontier(ordered, 20).Select(item => item.Id).ToArray();
        }

        var expected = Frontier(Items());
        Assert.Equal(expected, Frontier(Items().AsEnumerable().Reverse().ToList()));
        Assert.Equal(expected, Frontier(Items().OrderBy(item => item.Id % 7).ToList()));
    }

    [Fact]
    public void FinalQualityFloorRecoversCachedEightButDoesNotApproveUnresolvedUnknownOrMeasuredZero()
    {
        var method = typeof(SeerrDiscoveryService).GetMethod("PassesFinalQualityFloor", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Pass(TmdbDiscoverItem item) => Assert.IsType<bool>(method.Invoke(null, [item, false, false]));
        Assert.False(Pass(new() { Id = 7 }));
        Assert.False(Pass(new() { Id = 7, VoteAverage = 0, TitleMetadata = new() { CommunityRating = 8 } }));
        Assert.False(Pass(new() { Id = 7, TitleMetadata = new() { CommunityRating = 8 } }));
        Assert.True(Pass(new() { Id = 7, VoteAverage = 8 }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingListRatingGetsOneCachedDetailOpportunityBeforeFinalFloor(bool resolved)
    {
        var service = CreateService();
        var calls = 0;
        var body = resolved ? "{\"id\":77,\"voteAverage\":8}" : "{\"id\":77}";
        using var warmResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        using var statusResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            return Task.FromResult(Interlocked.Increment(ref calls) == 1 ? warmResponse : statusResponse);
        }));
        var profile = new UserWatchProfile { UserId = Guid.Parse("00000000-0000-0000-0000-000000000022") };
        var warm = new TmdbDiscoverItem { Id = 77 };
        Assert.True(await InvokeScoringStage<Task<bool>>("EnrichCandidateWithMetadataAsync", service, client, new Uri("https://seerr.example.com"), "seerr-key", warm, TestContext.Current.CancellationToken, false));
        var time = DateTime.UtcNow;
        var unknown = new TmdbDiscoverItem { Id = 77 };
        var filtered = InvokeScoringStage<List<TmdbDiscoverItem>>("DeduplicateAndFilterAt", null, new List<TmdbDiscoverItem> { unknown }, new HashSet<(int, string)>(), null, 5d, 0d, false, time);
        Assert.Single(filtered);
        var context = ReplayScoringContext(profile, filtered, time, client: client);
        var selected = await InvokeScoringStage<Task<List<DiscoveryRecommendation>>>("ScoreCandidatesForUserAsync", service, context, TestContext.Current.CancellationToken);
        Assert.Equal(resolved ? 1 : 0, selected.Count);
        Assert.Equal(resolved ? 2 : 1, calls); // One warm detail, plus status-only verification if a rating permits selection.
        if (resolved) Assert.Equal(8, selected[0].TmdbRating);
        Assert.True(unknown.MetadataFetchAttempted);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 0d)]
    [InlineData(true, 0d)]
    [InlineData(false, 7d)]
    [InlineData(true, 7d)]
    public async Task AcceptedCachedRatingSurvivesFailedOrPartialDetailWithoutReplacingMeasuredSourceRating(bool partial, double? sourceRating)
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var reference = DateTime.UtcNow;
        cache.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 77, CommunityRating = 8, FetchedAtUtc = reference.AddMinutes(-1) });
        var calls = 0;
        var detailCalls = 0;
        var contents = new List<LifetimeContent>();
        using var responses = new ResponseOwner();
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            Interlocked.Increment(ref calls);
            if (service.CaptureMetadataStatistics().ActiveFlights > 0) Interlocked.Increment(ref detailCalls);
            var response = new HttpResponseMessage(partial ? HttpStatusCode.OK : HttpStatusCode.InternalServerError)
            {
                Content = new LifetimeContent("{\"id\":77,\"overview\":\"Partial detail\"}")
            };
            var content = Assert.IsType<LifetimeContent>(response.Content);
            Assert.False(content.Disposed);
            Assert.DoesNotContain(content, contents);
            contents.Add(content);
            return Task.FromResult(responses.Own(response));
        }));
        var candidate = new TmdbDiscoverItem { Id = 77, VoteAverageValue = sourceRating };
        var profile = new UserWatchProfile { UserId = Guid.NewGuid() };
        var context = ReplayScoringContext(profile, [candidate], reference, client: client);
        var selected = await InvokeScoringStage<Task<List<DiscoveryRecommendation>>>("ScoreCandidatesForUserAsync", service, context, TestContext.Current.CancellationToken);
        if (sourceRating == 0)
        {
            Assert.Empty(selected);
        }
        else
        {
            var card = Assert.Single(selected);
            Assert.Equal(sourceRating ?? 8, card.TmdbRating);
            Assert.True(card.HasRatingMetadata);
            Assert.Equal((sourceRating ?? 8) / 10, card.ScoringFeatures!.CombinedCriticScore);
        }

        Assert.Equal(sourceRating ?? 8, candidate.VoteAverageValue);
        Assert.Equal(1, detailCalls);
        Assert.Equal(sourceRating == 0 ? 1 : 2, calls);
        Assert.All(contents, content => Assert.True(content.Disposed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentSharedCompanyRefreshIsNotCertifiedByAPartialTransportReceipt(bool transportHasCompany)
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var reference = DateTime.UtcNow;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = new HttpClient(new MetadataHandler(async (request, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(transportHasCompany
                    ? "{\"id\":77,\"overview\":\"Partial detail\",\"productionCompanies\":[{\"id\":1,\"name\":\"Studio A\"}],\"keywords\":[{\"id\":1,\"name\":\"theme\"}],\"genres\":[{\"id\":28,\"name\":\"Action\"}]}"
                    : "{\"id\":77,\"overview\":\"Partial detail\"}")
            };
        }));
        var candidate = new TmdbDiscoverItem { Id = 77, VoteAverage = 8 };
        var profile = new UserWatchProfile
        {
            UserId = Guid.NewGuid(), WatchedItems = [new()
            {
                Played = true, Studios = ["Studio A"], LastPlayedDate = reference.AddDays(-1),
                TitleMetadata = new()
                {
                    TmdbId = 78, FetchedAtUtc = reference.AddMinutes(-1),
                    ObservationScope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, null),
                    ProductionCompanies = [new("tmdb", "production-company", 1, "Studio A")]
                }
            }]
        };
        var context = ReplayScoringContext(profile, [candidate], reference, client: client);
        context.GetType().GetProperty("CaptureLiveMetadataAcquisitions")!.SetValue(context, true);
        var features = ReplayFeatureContext(profile, reference) with
        {
            MetadataAtReference = new Dictionary<(int, string), TitleMetadataSnapshot?> { [(77, "movie")] = null },
            GenrePreferences = new() { ["Action"] = 1 },
            User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile, reference) with { Tags = new(StringComparer.OrdinalIgnoreCase) { "theme" } }
        };
        var operation = InvokeScoringStage<Task<bool>>("EnrichCandidateWithMetadataAsync", service, client, new Uri("https://seerr.example.com"), "seerr-key", candidate, TestContext.Current.CancellationToken, false);
        try
        {
            var first = await Task.WhenAny(entered.Task, operation).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            if (first == operation) Assert.True(await operation);
            Assert.True(entered.Task.IsCompletedSuccessfully);
            cache.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot
            {
                TmdbId = 77, FetchedAtUtc = DateTime.UtcNow, ProductionCompanies = [new("tmdb", "production-company", 1, "Studio A")], Keywords = ["theme"], GenreIds = [28]
            });
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.True(await operation);
        Assert.NotNull(candidate.SeerrTitleMetadata!.ProductionCompanies);
        var witnessed = InvokeScoringStage<ExternalCandidateFeatureBuilder.Context>("WithMetadataAcquisitions", service, context, features);
        var receipt = Assert.Single(witnessed.MetadataAcquisitions!);
        Assert.Equal(transportHasCompany, receipt.ProductionCompanies.HasValue);
        Assert.Equal(transportHasCompany, ExternalCandidateFeatureBuilder.Build(candidate, witnessed).HasProducerMetadata);
        Assert.Equal(transportHasCompany, ExternalCandidateFeatureBuilder.Build(candidate, witnessed).HasGenreEvidence);
        Assert.Equal(transportHasCompany, ExternalCandidateFeatureBuilder.Build(candidate, witnessed).IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        var foreign = new TmdbDiscoverItem { Id = 77, VoteAverage = 8, TitleMetadata = candidate.TitleMetadata, SeerrTitleMetadata = candidate.SeerrTitleMetadata };
        var foreignContext = ReplayScoringContext(profile, [foreign], reference, client: client);
        foreignContext.GetType().GetProperty("CaptureLiveMetadataAcquisitions")!.SetValue(foreignContext, true);
        var unwitnessed = InvokeScoringStage<ExternalCandidateFeatureBuilder.Context>("WithMetadataAcquisitions", service, foreignContext, features);
        Assert.Empty(unwitnessed.MetadataAcquisitions!);
        Assert.False(ExternalCandidateFeatureBuilder.Build(foreign, unwitnessed).HasProducerMetadata);
        Assert.False(ExternalCandidateFeatureBuilder.Build(foreign, unwitnessed).HasGenreEvidence);
        Assert.False(ExternalCandidateFeatureBuilder.Build(foreign, unwitnessed).IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    public async Task SeedFallbackReusesPageTwoOnlyForConclusiveEmptyOrNotFound(HttpStatusCode status, bool fallback)
    {
        var service = CreateService();
        var paths = new List<string>();
        using var initialResponse = new HttpResponseMessage(status) { Content = new StringContent("{\"results\":[]}") };
        using var fallbackResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"results\":[{\"id\":99,\"voteAverage\":8}]}") };
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(paths.Count == 1 ? initialResponse : fallbackResponse);
        }));
        var method = typeof(SeerrDiscoveryService).GetMethod("GatherVarietyCandidatesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var candidates = new List<TmdbDiscoverItem>();
        var operation = Assert.IsType<Task>(method.Invoke(service, [client, new Uri("https://seerr.example.com"), "key", ("movie", "28"), new Dictionary<string, int> { ["movie"] = 7 }, candidates, TestContext.Current.CancellationToken]), exactMatch: false);
        if (fallback)
        {
            await operation;
            Assert.Equal(new[] { "/api/v1/movie/7/recommendations?page=1", "/api/v1/discover/movies/genre/28?page=2" }, paths);
            Assert.Null(Assert.Single(candidates).PersonalSeedKey);
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => operation);
            Assert.Single(paths);
            Assert.Empty(candidates);
        }
    }

    [Fact]
    public async Task IndependentlySupportedOrdinaryThemeSeedsDispatchWithoutMappedGenresWithinBoundedLanes()
    {
        var service = CreateService();
        var paths = new List<string>();
        const string emptyResults = "{\"results\":[]}";
        using var firstResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(emptyResults) };
        using var secondResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(emptyResults) };
        using var thirdResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(emptyResults) };
        using var fourthResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(emptyResults) };
        using var fifthResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(emptyResults) };
        HttpResponseMessage[] responses = [firstResponse, secondResponse, thirdResponse, fourthResponse, fifthResponse];
        var responseIndex = -1;
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(responses[Interlocked.Increment(ref responseIndex)]);
        }));
        var personalType = typeof(SeerrDiscoveryService).GetNestedType("PersonalRetrievalContext", BindingFlags.NonPublic)!;
        var personal = Activator.CreateInstance(personalType, [null, new Dictionary<string, int> { ["tv"] = 8, ["movie"] = 7 }]);
        var method = typeof(SeerrDiscoveryService).GetMethod("GatherNormalCandidatesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await Assert.IsType<Task>(method.Invoke(service, [client, new Uri("https://seerr.example.com"), "key", new List<string> { "Unmapped custom genre" }, personal, new List<TmdbDiscoverItem>(), TestContext.Current.CancellationToken]), exactMatch: false);
        Assert.Contains("/api/v1/movie/7/recommendations", paths);
        Assert.Contains("/api/v1/tv/8/recommendations", paths);
        Assert.Equal(5, paths.Count); // Three existing public fallbacks and at most one ordinary seed per media type.
        Assert.Equal(paths.Count, paths.Distinct().Count());
    }

    private static ExternalCandidateFeatureBuilder.Context ReplayFeatureContext(UserWatchProfile profile, DateTime time) => new()
    {
        GenrePreferences = [], PreferredPeople = [], AverageYear = 0,
        GenreExposure = PreferenceBuilder.BuildGenreExposureAnalysis([], profile),
        User = ExternalCandidateFeatureBuilder.PrepareUserContext(profile, time), ReferenceTimeUtc = time,
        IsWeekend = TemporalFeatures.ResolveIsWeekend(profile, time),
    };

    [Fact]
    public async Task FixedHttpReplayCapturesStagesAndTopKRecallAgainstFullyEnrichedOracle()
    {
        var owner = Guid.Parse("00000000-0000-0000-0000-000000000020");
        var time = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile { UserId = owner, UserName = "replay" };
        using var ensemble = new EnsembleScoringStrategy();
        var serving = ensemble.CaptureServingSnapshot();
        var features = ReplayFeatureContext(profile, time) with { FeatureMeans = serving.FeatureMeans };
        var runs = new List<(string Mode, List<DiscoveryRecommendation> Selected, List<object> Stages, int Details)>();
        foreach (var mode in new[] { "none", "production", "oracle", "production-reversed" })
        {
            runs.Add(await RunFixedHttpReplayAsync(mode, profile, time, features));
        }

        const int k = 10;
        var oracle = runs.Single(run => run.Mode == "oracle").Selected.Take(k).Select(item => (item.MediaType, item.TmdbId)).ToHashSet();
        var metrics = runs.Select(run => new { run.Mode, Budget = run.Details, TopKRecall = run.Selected.Take(k).Count(item => oracle.Contains((item.MediaType, item.TmdbId))) / (double)oracle.Count, run.Stages }).ToArray();
        Assert.All(metrics, metric => Assert.InRange(metric.TopKRecall, 0, 1));
        Assert.Equal(1, metrics.Single(metric => metric.Mode == "oracle").TopKRecall);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(runs[1].Stages), System.Text.Json.JsonSerializer.Serialize(runs[3].Stages));
        TestContext.Current.TestOutputHelper!.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { ReferenceTimeUtc = time, Snapshot = "fixed-untrained-serving-snapshot", TopK = k, Metrics = metrics }));
    }

    private async Task<(string Mode, List<DiscoveryRecommendation> Selected, List<object> Stages, int Details)> RunFixedHttpReplayAsync(
        string mode, UserWatchProfile profile, DateTime time, ExternalCandidateFeatureBuilder.Context features)
    {
        var service = CreateService();
        var details = 0;
        var stages = new List<object>();
        using var client = new HttpClient(new MetadataHandler((request, token) =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("discover", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref details);
            }

            return Task.FromResult(FixedReplayResponse(request, mode));
        }));
        var raw = await InvokeScoringStage<Task<List<TmdbDiscoverItem>>>("ExecuteDiscoverQueryAsync", service, client, new Uri("https://seerr.example.com"), "seerr-key", "api/v1/discover/trending?page=1", TestContext.Current.CancellationToken, true);
        var filtered = InvokeScoringStage<List<TmdbDiscoverItem>>("DeduplicateAndFilterAt", null, raw, new HashSet<(int, string)> { (1, "movie") }, null, 5d, 0d, false, time);
        stages.Add(new { Stage = "retrieved", Identities = raw.Select(item => new { item.MediaType, item.Id }).OrderBy(item => item.MediaType).ThenBy(item => item.Id).ToArray(), Exclusions = new[] { new { Id = 1, Cause = "owned" } } });
        var context = ReplayScoringContext(profile, filtered, time, client: client);
        context.GetType().GetProperty("CaptureLiveMetadataAcquisitions")!.SetValue(context, true);
        ExternalCandidateFeatureBuilder.Context? finalContext = null;
        var enrichmentRequests = 0;
        service.GetType().GetProperty("ObserveScoringStage", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service,
            (Action<string, ExternalCandidateFeatureBuilder.Context, IReadOnlyList<TmdbDiscoverItem>>)((stage, captured, items) =>
            {
                Assert.Equal(time, captured.ReferenceTimeUtc);
                Assert.NotNull(captured.MetadataAtReference);
                if (stage == "final")
                {
                    finalContext = captured;
                    enrichmentRequests = details;
                }

                stages.Add(new { Stage = stage, FeatureScoringTime = captured.ReferenceTimeUtc, Candidates = items.Select((item, rank) => new { item.Id, item.MediaType, item.SourceRank, Rank = rank, Score = InvokeScoringStage<double>("ScoreExternalCandidate", null, ExternalCandidateFeatureBuilder.Build(item, captured), null) }).ToArray() });
            }));
        if (mode == "oracle")
        {
            service.GetType().GetProperty("EnrichmentFixture", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service,
                (Func<IReadOnlyList<TmdbDiscoverItem>, CancellationToken, Task>)((items, token) => InvokeScoringStage<Task>("EnrichCandidatesWithMetadataAsync", service, client, new Uri("https://seerr.example.com"), "seerr-key", items.ToList(), token)));
        }
        else if (mode == "none")
        {
            service.GetType().GetProperty("EnrichmentFixture", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service,
                (Func<IReadOnlyList<TmdbDiscoverItem>, CancellationToken, Task>)((items, token) => Task.CompletedTask));
        }

        var selected = await InvokeScoringStage<Task<List<DiscoveryRecommendation>>>("ScoreCandidatesForUserAsync", service, context, TestContext.Current.CancellationToken);
        Assert.Equal(time, features.ReferenceTimeUtc);
        Assert.Equal(time, context.GetType().GetProperty("ReferenceTimeUtc")!.GetValue(context));
        Assert.Equal(enrichmentRequests, finalContext!.MetadataAcquisitions!.Count);
        if (mode != "none")
        {
            var acquired = filtered.First(item => item.MetadataFetchSucceeded);
            Assert.True(ExternalCandidateFeatureBuilder.Build(acquired, finalContext).IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
            Assert.False(ExternalCandidateFeatureBuilder.Build(acquired, finalContext with { MetadataAcquisitions = new HashSet<TitleMetadataSnapshot>() }).IsExternalFeatureKnown(FeatureIndex.TagSimilarity));
        }

        stages.Add(new { Stage = "selected", Candidates = selected.Select((item, rank) => new { item.TmdbId, item.MediaType, item.Score, item.AvailabilityVerified, Rank = rank }).ToArray() });
        Assert.All(selected, item => Assert.True(item.AvailabilityVerified));
        Assert.DoesNotContain(selected, item => item.TmdbId is 1 or 2);
        Assert.Equal(mode switch { "none" => 0, "oracle" => 47, _ => 20 }, enrichmentRequests);
        return (mode, selected, stages, enrichmentRequests);
    }

    private static HttpResponseMessage FixedReplayResponse(HttpRequestMessage request, string mode)
    {
        if (request.RequestUri!.AbsolutePath.Contains("discover", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(FixedReplayDiscoverPayload(mode)) };
        }

        var id = int.Parse(request.RequestUri.Segments[^1], System.Globalization.CultureInfo.InvariantCulture);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
            {
                id, voteAverage = id >= 46 ? 8 : 6, popularity = id >= 46 ? 200 : id,
                genres = new[] { new { id = id <= 45 ? 28 : 80 } }, keywords = Array.Empty<object>(), mediaInfo = new { status = id == 2 ? 5 : 1 },
            })),
        };
    }

    private static string FixedReplayDiscoverPayload(string mode)
    {
        var ids = Enumerable.Range(1, 48);
        if (mode == "production-reversed") ids = ids.Reverse();
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            results = ids.Select(id => new { id, mediaType = id <= 45 ? "movie" : "tv", voteAverage = id == 48 ? (double?)null : 6, genreIds = new[] { id <= 45 ? 28 : 80 }, releaseDate = "2025-01-01" }),
        });
    }

    private static object ReplayScoringContext(UserWatchProfile profile, List<TmdbDiscoverItem> candidates, DateTime time, bool ranked = false, HttpClient? client = null)
    {
        var type = typeof(SeerrDiscoveryService).GetNestedType("CandidateScoringContext", BindingFlags.NonPublic)!;
        var context = Activator.CreateInstance(type)!;
        void Set(string name, object? value) => type.GetProperty(name)!.SetValue(context, value);
        Set("Profile", profile);
        Set("Candidates", candidates);
        Set("ReferenceTimeUtc", time);
        Set("TopGenres", new List<string>());
        Set("GenrePreferences", new Dictionary<string, double>());
        Set("GenreCatalogVersion", GenreNormalizer.CatalogVersion);
        Set("PreferredPeople", new HashSet<string>());
        Set("AvgYear", 0d);
        Set("GenreExposure", PreferenceBuilder.BuildGenreExposureAnalysis([], profile));
        Set("RankBasedOrdering", ranked);
        Set("Client", client);
        Set("BaseUri", client is null ? null : new Uri("https://seerr.example.com"));
        Set("ApiKey", client is null ? null : "seerr-key");
        return context;
    }

    private static T InvokeScoringStage<T>(string name, SeerrDiscoveryService? service, params object?[] arguments)
        => Assert.IsType<T>(typeof(SeerrDiscoveryService).GetMethod(name, BindingFlags.NonPublic | (service is null ? BindingFlags.Static : BindingFlags.Instance))!.Invoke(service, arguments), exactMatch: false);

    [Theory]
    [InlineData("pinned", false, true)]
    [InlineData("witness", false, true)]
    [InlineData("witness", true, false)]
    [InlineData("unwitnessed", false, false)]
    public void SharedProjectionPreservesCardEvidenceAndUsesOnlyCapturedMetadataForProductionReasons(string evidence, bool person, bool knownZero)
    {
        var reference = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var initial = new TitleMetadataSnapshot
        {
            TmdbId = 73, ObservationScope = "current-scope", FetchedAtUtc = reference.AddDays(-30).AddSeconds(1),
            ProductionCompanies = [new("tmdb", "production-company", 1, "Studio A")]
        };
        var observed = initial with { FetchedAtUtc = reference.AddSeconds(5) };
        var profile = new UserWatchProfile
        {
            WatchedItems = [new() { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = reference.AddDays(-1), TitleMetadata = initial with { TmdbId = 74, FetchedAtUtc = reference.AddMinutes(-1) } }]
        };
        var context = ReplayFeatureContext(profile, reference) with
        {
            MetadataObservedThroughUtc = reference.AddSeconds(10), MetadataObservationScope = "current-scope",
            MetadataAcquisitions = evidence == "witness" ? new HashSet<TitleMetadataSnapshot> { observed } : [],
            MetadataAtReference = evidence == "pinned" ? new Dictionary<(int, string), TitleMetadataSnapshot?> { [(73, "movie")] = initial } : null
        };
        var item = new TmdbDiscoverItem
        {
            Id = 73, Title = "Captured title", SourceYear = 2024, SourceGenres = ["Action"], TitleMetadata = observed,
            VoteAverageValue = knownZero ? 0 : null, PopularityValue = knownZero ? 0 : null,
            PredictionOrigin = PredictionOrigin.TraktPersonal, SourceRank = 4, TraktSlug = "captured-title",
            CertificationScore = 6, CertificationPolicyCountry = "DE", PosterPath = "/poster.jpg", Overview = "Captured synopsis", KnownPeople = ["Actor A"]
        };
        ExternalCandidateFeatureBuilder.CaptureSupplierInputs(item);
        var features = ExternalCandidateFeatureBuilder.Build(item, context);
        features.PeopleSimilarity = person ? 1 : 0;
        if (evidence == "pinned")
        {
            item.TitleMetadata = observed with { FetchedAtUtc = reference.AddSeconds(11), ProductionCompanies = [new("tmdb", "production-company", 2, "Unwitnessed company")] };
        }

        var preferredPeople = new HashSet<string> { "Actor A" };
        var baseline = InvokeScoringStage<DiscoveryRecommendation>("BuildRecommendation", null, item, features, .5, new List<string>(), preferredPeople, context.GenrePreferences, null);
        var card = InvokeScoringStage<DiscoveryRecommendation>("BuildRecommendationCore", null, item, features, .5, new List<string>(), preferredPeople, context.User, context);
        var expectedReason = person ? "reasonPersonNamed" : "reasonStudioNamed";
        if (evidence == "unwitnessed") expectedReason = baseline.ReasonKey;
        Assert.Equal(expectedReason, card.ReasonKey);
        Assert.Equal(card.RelatedInfo is { } related ? $"{card.ReasonKey}: {related}" : card.ReasonKey, card.Reason);
        if (card.ReasonKey == "reasonStudioNamed") Assert.Equal("Studio A", card.RelatedInfo);
        baseline.ReasonKey = card.ReasonKey;
        baseline.RelatedInfo = card.RelatedInfo;
        baseline.Reason = card.Reason;
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline), System.Text.Json.JsonSerializer.Serialize(card));
        Assert.Equal(knownZero, card.HasRatingMetadata);
        Assert.Equal(knownZero, card.HasPopularityMetadata);
        Assert.Equal(4, card.SourceRank);
        Assert.Equal(item.KnownPeople, card.KnownPeople);
        Assert.NotSame(features, card.ScoringFeatures);
        Assert.Equal(features.ToVector(), card.ScoringFeatures!.ToVector());
    }

    [Fact]
    public async Task MissingPluginConfigurationSkipsExternalScoringBeforeProfilesOrHttpAreRead()
    {
        var service = CreateService();
        ControllerTestFactory.TeardownPluginInstance();
        Assert.Null(await service.ScoreExternalCandidatesAsync(Guid.NewGuid(), [Candidate(101)], TestContext.Current.CancellationToken));
        _history.Verify(value => value.GetUserWatchProfile(It.IsAny<Guid>()), Times.Never);
        Assert.Equal(0, _detailCalls);
        _lastPluginLog!.Verify(value => value.LogDebug(It.IsAny<string>(), It.Is<string>(message => message.Contains("configuration is unavailable", StringComparison.Ordinal)), It.IsAny<ILogger>()), Times.Once);
    }

    [Fact]
    public async Task InitialMemoryPressureUsesALocalDeferralBeforeProfileOrProviderWorkAndRecovers()
    {
        var owner = Guid.NewGuid();
        SetupProfile(owner);
        var pressured = true;
        _resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 2147483648, 8));
        var service = CreateService();
        var deferred = await Assert.ThrowsAsync<ProviderDeferredException>(() => service.ScoreExternalCandidatesAsync(owner, [Candidate(101)], TestContext.Current.CancellationToken)).ConfigureAwait(true);
        Assert.Equal(TimeSpan.FromSeconds(30), deferred.RetryAfter);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, deferred.StatusCode);
        _history.Verify(value => value.GetUserWatchProfile(owner), Times.Never);
        Assert.Equal(0, _detailCalls);
        Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
        Assert.Equal(1, _resources.Deferrals);
        pressured = false;
        var recovered = Assert.IsType<DiscoveryResult>(await service.ScoreExternalCandidatesAsync(owner, [Candidate(101)], TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Equal(101, Assert.Single(recovered.Recommendations).TmdbId);
    }

    [Fact]
    public async Task UnexpectedExternalAdmissionErrorsAreNotRelabeledAsLocalDeferrals()
    {
        var cause = new InvalidOperationException("Unexpected resource sampler failure.");
        _resources = new ResourceBudget(() => throw cause);
        var service = CreateService();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ScoreExternalCandidatesAsync(Guid.NewGuid(), [Candidate(101)], TestContext.Current.CancellationToken)).ConfigureAwait(true);
        Assert.Same(cause, error);
        _history.Verify(value => value.GetUserWatchProfile(It.IsAny<Guid>()), Times.Never);
        Assert.Equal(0, _detailCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalModelAdmissionAfterInitialHealthyCheckDefersOnlyActualPressure(bool unexpectedFailure)
    {
        var owner = Guid.NewGuid();
        SetupProfile(owner);
        var profile = _history.Object.GetUserWatchProfile(owner);
        var pressured = false;
        var pressureOnProfileRead = true;
        var cause = new InvalidOperationException("Unexpected personal model admission sampler failure.");
        _resources = new ResourceBudget(() =>
        {
            if (pressured && unexpectedFailure) throw cause;
            return new ResourceUsage(pressured ? 99 : 0, 100, 0, 2147483648, 8);
        });
        _history.Setup(value => value.GetUserWatchProfile(owner)).Callback(() => { if (pressureOnProfileRead) pressured = true; }).Returns(profile);
        using var global = new EnsembleScoringStrategy();
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var root = Path.Join(Path.GetTempPath(), "opencode", "external-model-admission-" + Guid.NewGuid().ToString("N"));
        files.Directory.CreateDirectory(root);
        var model = Path.Join(root, $"ml_weights_{owner:N}.json");
        var original = System.Text.Json.JsonSerializer.Serialize(global.LearnedStrategy.CapturePredictionSnapshot().ExportParameters());
        await files.File.WriteAllTextAsync(model, original, TestContext.Current.CancellationToken).ConfigureAwait(true);
        var registry = new PerUserEnsembleRegistry(global, null, root, new(.15, .65, .1), Mock.Of<IPluginLogService>(), fileSystem: files) { Resources = _resources };
        _registryOverride = registry;
        var service = CreateService();
        if (unexpectedFailure)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ScoreExternalCandidatesAsync(owner, [Candidate(101)], TestContext.Current.CancellationToken)).ConfigureAwait(true);
            Assert.Same(cause, error);
        }
        else
        {
            var deferred = await Assert.ThrowsAsync<ProviderDeferredException>(() => service.ScoreExternalCandidatesAsync(owner, [Candidate(101)], TestContext.Current.CancellationToken)).ConfigureAwait(true);
            Assert.Equal(TimeSpan.FromSeconds(30), deferred.RetryAfter);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, deferred.StatusCode);
            Assert.IsType<RuntimeMemoryPressureException>(deferred.InnerException);
        }

        Assert.Equal(unexpectedFailure ? 0 : 1, _resources.Deferrals);
        Assert.Equal(0, registry.ResidentModelCount);
        Assert.Equal(0, _detailCalls);
        Assert.Equal(original, await files.File.ReadAllTextAsync(model, TestContext.Current.CancellationToken).ConfigureAwait(true));
        pressured = false;
        pressureOnProfileRead = false;
        var recovered = Assert.IsType<DiscoveryResult>(await service.ScoreExternalCandidatesAsync(owner, [Candidate(101)], TestContext.Current.CancellationToken).ConfigureAwait(true));
        Assert.Equal(101, Assert.Single(recovered.Recommendations).TmdbId);
        Assert.Equal(original, await files.File.ReadAllTextAsync(model, TestContext.Current.CancellationToken).ConfigureAwait(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedSourceMetadataWithoutASeerrConnectionNeverAuthorizesMissingAgeCertificates(bool restricted)
    {
        var owner = Guid.NewGuid();
        SetupProfile(owner, restricted ? 6 : null);
        var config = Plugin.Instance!.Configuration;
        config.TraktSourcingEnabled = true;
        config.SeerrUrl = string.Empty;
        config.SeerrApiKey = string.Empty;
        var cache = new TitleMetadataCache();
        cache.StoreSupplemental(config, new TitleMetadataSnapshot { TmdbId = 101, MediaType = "movie", Keywords = [], SourceGenres = ["Action"], FetchedAtUtc = DateTime.UtcNow }, new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        var result = await CreateService(titleMetadataCache: cache).ScoreExternalCandidatesAsync(owner, [Candidate(101)], TestContext.Current.CancellationToken);
        Assert.Equal(restricted, result is null);
        Assert.Equal(0, _detailCalls);
        if (!restricted)
        {
            Assert.Equal(101, Assert.Single(result!.Recommendations).TmdbId);
            Assert.False(result.Recommendations[0].AvailabilityVerified);
        }
    }

    [Fact]
    public async Task MetadataFlightCapacityRejectsOnlyNewAcquisitionsAndAllAdmittedFlightsDrainWithinThreeHttpSlots()
    {
        var service = CreateService();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var active = 0;
        var maximum = 0;
        var counters = new Lock();
        using var client = new HttpClient(new MetadataHandler(async (request, token) =>
        {
            Interlocked.Increment(ref calls);
            var concurrent = Interlocked.Increment(ref active);
            lock (counters) maximum = Math.Max(maximum, concurrent);
            try
            {
                await release.Task.WaitAsync(token);
                var id = int.Parse(request.RequestUri!.Segments[^1], System.Globalization.CultureInfo.InvariantCulture);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":" + id + "}") };
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }));
        var method = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<bool> Enrich(int id) => Assert.IsType<Task<bool>>(method.Invoke(service, [client, new Uri("https://seerr.example.com"), "seerr-key", new TmdbDiscoverItem { Id = id, MediaType = "movie" }, TestContext.Current.CancellationToken, false]), exactMatch: false);
        var admitted = Enumerable.Range(1, 64).Select(Enrich).ToArray();
        try
        {
            Assert.Equal(64, service.CaptureMetadataStatistics().ActiveFlights);
            Assert.False(await Enrich(65));
            Assert.Equal(64, service.CaptureMetadataStatistics().ActiveFlights);
            Assert.Equal(3, calls);
            release.TrySetResult();
            Assert.All(await Task.WhenAll(admitted).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), completed => Assert.True(completed));
            Assert.Equal(64, calls);
            Assert.InRange(maximum, 1, 3);
            Assert.Equal(0, service.CaptureMetadataStatistics().ActiveFlights);
            Assert.Equal(64, service.CaptureMetadataStatistics().CachedDetails);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(admitted).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RejectedRawAliasesCannotLeaveTheirKeywordsOrProjectedGenresBehind(bool expired, bool withdrawn)
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var config = Plugin.Instance!.Configuration;
        config.TraktSourcingEnabled = !withdrawn;
        var metadata = new TitleMetadataSnapshot
        {
            TmdbId = 77, MediaType = "tv", Source = "trakt", ObservationScope = expired || withdrawn ? TraktScope : null,
            SourceGenres = ["Kids"], Keywords = ["preschool"], FetchedAtUtc = DateTime.UtcNow.AddDays(expired ? -31 : -1)
        };
        var candidate = new TmdbDiscoverItem { Id = 77, MediaType = "tv", SourceGenres = ["Drama"], TitleMetadata = metadata, KnownKeywords = ["preschool"] };
        candidate.ProjectSourceGenres(metadata.SourceGenres!.Value);
        typeof(SeerrDiscoveryService).GetMethod("ApplySharedCandidateMetadataAt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, config, null, DateTime.UtcNow]);
        Assert.Null(candidate.TitleMetadata);
        Assert.Null(candidate.KnownKeywords);
        Assert.Equal(new[] { "Drama" }, candidate.SourceGenres);
        Assert.Equal(new[] { "preschool" }, metadata.Keywords!.Value);
    }

    [Fact]
    public void PartialAliasExpiryClearsOnlyExpiredProjectedLabelsWhileKeepingItsCurrentKeywords()
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var config = Plugin.Instance!.Configuration;
        config.TraktSourcingEnabled = true;
        var now = DateTime.UtcNow;
        var metadata = new TitleMetadataSnapshot
        {
            TmdbId = 77, MediaType = "tv", Source = "trakt", ObservationScope = TraktScope,
            SourceGenres = ["Kids"], Keywords = ["current keyword"], FetchedAtUtc = now.AddDays(-1),
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.SourceGenres), now.AddDays(-31))
        };
        var candidate = new TmdbDiscoverItem { Id = 77, MediaType = "tv", SourceGenres = ["Drama"], TitleMetadata = metadata };
        candidate.ProjectSourceGenres(metadata.SourceGenres!.Value);
        typeof(SeerrDiscoveryService).GetMethod("ApplySharedCandidateMetadataAt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, config, null, now]);
        Assert.Equal(new[] { "Drama" }, candidate.SourceGenres);
        Assert.Equal(new[] { "current keyword" }, candidate.KnownKeywords);
        Assert.Null(candidate.TitleMetadata!.SourceGenres);
        Assert.Equal(new[] { "Kids" }, metadata.SourceGenres!.Value);
    }

    [Fact]
    public void ExpiredProjectedGenreIdsAndCreditNamesCannotRemainAsScoringInputs()
    {
        var now = DateTime.UtcNow;
        var candidate = new TmdbDiscoverItem
        {
            Id = 77, GenreIds = [28], KnownPeople = ["stale actor"],
            TitleMetadata = new TitleMetadataSnapshot { TmdbId = 77, GenreIds = [16], FetchedAtUtc = now.AddDays(-31) }
        };
        candidate.ProjectGenreIds([16]);
        typeof(SeerrDiscoveryService).GetMethod("ApplyCachedSnapshotAt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [candidate, null, now]);
        Assert.Equal(new[] { 28 }, candidate.GenreIds);
        Assert.Null(candidate.KnownPeople);
        Assert.Null(candidate.Credits);
        Assert.Null(candidate.TitleMetadata);
        candidate.ProjectGenreIds([]);
        Assert.Empty(candidate.GenreIds);
        candidate.GenreIds = [18];
        candidate.ProjectGenreIds(null);
        Assert.Equal(new[] { 18 }, candidate.GenreIds);
    }

    [Fact]
    public void CurrentSeerrGenreClearSurvivesWhenTheSharedCacheMisses()
    {
        var now = DateTime.UtcNow;
        var scope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, "en");
        var seerr = new TitleMetadataSnapshot { TmdbId = 101, GenreIds = [], Source = "seerr", ObservationScope = scope, FetchedAtUtc = now };
        var candidate = new TmdbDiscoverItem { Id = 101, GenreIds = [28], TitleMetadata = seerr };
        candidate.ProjectGenreIds([28]);
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyCachedSnapshotAt", BindingFlags.Static | BindingFlags.NonPublic)!;
        method.Invoke(null, [candidate, null, now]);
        Assert.Empty(candidate.GenreIds);
        Assert.Empty(candidate.TitleMetadata!.GenreIds!.Value);
    }

    private readonly List<PerUserEnsembleRegistry> _registries = [];
    private readonly List<IDisposable> _owned = [];
    private readonly Mock<IWatchHistoryService> _history = new();
    private readonly Mock<MediaBrowser.Controller.Library.ILibraryManager> _libraryManager =
        TestMockFactory.CreateLibraryManager();
    private readonly Dictionary<int, string> _detailById = new();
    private readonly object _detailDelayLock = new();
    private readonly List<int> _detailRequestedIds = [];
    private readonly List<string> _detailRequestedQueries = [];
    private readonly List<HttpMethod> _requestMethods = [];
    private int _detailCalls;
    private HttpStatusCode _detailStatus = HttpStatusCode.OK;
    private Exception? _detailFailure;
    private Action? _onDetailFetch;
    private TimeSpan _detailDelay;
    private int _activeDelayedDetails;
    private int _maxConcurrentDelayedDetails;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedMetadataDropsOnlyLabelsProjectedFromThatSameObservation(bool projected)
    {
        var metadata = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: metadata);
        var original = new ExternalDiscoveryCandidate
        {
            TmdbId = 77, MediaType = "tv", SourceGenres = ["independent label"], SourceGenresFromMetadata = projected,
            TitleMetadata = new TitleMetadataSnapshot { TmdbId = 78, MediaType = "tv", Source = "trakt", ObservationScope = TraktScope, SourceGenres = ["independent label"], FetchedAtUtc = DateTime.UtcNow }
        };
        var flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var candidate = (TmdbDiscoverItem)typeof(SeerrDiscoveryService).GetMethod("ToTmdbItem", flags)!.Invoke(null, [original])!;
        Assert.Equal(original.SourceGenres, candidate.SourceGenres);
        typeof(SeerrDiscoveryService).GetMethod("ApplySharedCandidateMetadataAt", flags)!.Invoke(service, [candidate, Plugin.Instance!.Configuration, null, DateTime.UtcNow]);
        Assert.Null(candidate.TitleMetadata);
        Assert.Equal(projected ? null : original.SourceGenres, candidate.SourceGenres);
        Assert.Equal(new[] { "independent label" }, original.SourceGenres);
        Assert.NotNull(original.TitleMetadata);
    }

    // The DiscoveryCacheService created by the most recent CreateService call, so a test can seed the user's
    // own cached recommendations (the source the own-recommendation exclusion reads).
    private DiscoveryCacheService? _lastCache;

    // The plugin-log mock from the most recent CreateService call, so a test can assert the diagnostic
    // stage-count line emitted when every candidate is filtered out.
    private Mock<IPluginLogService>? _lastPluginLog;

    public SeerrDiscoveryExternalScoringTests()
    {
        ControllerTestFactory.InitializePluginInstance();
        Plugin.Instance!.Configuration.SeerrUrl = "https://seerr.example.com";
        Plugin.Instance!.Configuration.SeerrApiKey = "seerr-key";
        _history.Setup(h => h.GetUserParentalPolicy(It.IsAny<Guid>())).Returns((Available: true, MaximumRating: (int?)null));
    }

    public void Dispose()
    {
        foreach (var registry in _registries)
        {
            registry.Dispose();
        }

        // The service under test never takes ownership: the ensemble (which owns its neural strategy)
        // and the cache created below are disposed here.
        foreach (var owned in _owned)
        {
            owned.Dispose();
        }

        ControllerTestFactory.TeardownPluginInstance();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(.2, 1, 3)]
    [InlineData(.8, 7, 9)]
    public void ActualCachedDeliveryKeepsTheVisibleMediaMixAfterRequestsAndPreservesTheFullBackfillPool(double share, int minimumSeries, int maximumSeries)
    {
        var user = Guid.NewGuid();
        var requested = new HashSet<(int, string)>();
        var service = CreateService(configureFeedback: store => store.Setup(value => value.GetRequestedItems(user)).Returns(requested));
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(MediaProfile(user, series: share > .5));
        var input = new DiscoveryResult
        {
            UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1), TargetSeriesShare = share,
            Recommendations = Enumerable.Range(1, 40).Select(id => new DiscoveryRecommendation
            {
                TmdbId = id, MediaType = id <= 20 ? "tv" : "movie", Score = id <= 20 ? .81 : .8,
                Genres = ["Drama"], IsPersonalized = true, ScoringFeatures = new CandidateFeatures { GenreSimilarity = .7 }
            }).ToList()
        };
        Assert.True(_lastCache!.Save([input]));
        var cached = Assert.Single(_lastCache.Load());
        Assert.Equal(share, cached.TargetSeriesShare);
        var first = service.FilterConsumedItems(user, cached);
        var visible = first.Recommendations.Take(SeerrDiscoveryService.MaxVisiblePerUser).ToArray();
        Assert.InRange(visible.Count(item => item.MediaType == "tv"), minimumSeries, maximumSeries);
        foreach (var item in visible.Take(4)) requested.Add((item.TmdbId, item.MediaType));
        var next = service.FilterConsumedItems(user, cached);
        var backfilled = next.Recommendations.Take(SeerrDiscoveryService.MaxVisiblePerUser).ToArray();
        Assert.Equal(36, next.Recommendations.Count);
        Assert.Equal(10, backfilled.Length);
        Assert.DoesNotContain(backfilled, item => requested.Contains((item.TmdbId, item.MediaType)));
        Assert.InRange(backfilled.Count(item => item.MediaType == "tv"), minimumSeries, maximumSeries);
        Assert.Equal(backfilled.OrderByDescending(item => item.Score), backfilled);
        Assert.Equal(40, cached.Recommendations.Count);
        Assert.Equal(input.GeneratedAt, next.GeneratedAt);
        Assert.All(next.Recommendations, item => Assert.Equal(.7, item.ScoringFeatures!.GenreSimilarity));
        Assert.Equal(0, _detailCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingRequestRetirementBetweenStoreCallsCannotReofferTheConfirmedTitle(bool generation)
    {
        var user = Guid.NewGuid();
        var durable = new HashSet<(int, string)>();
        SetupProfile(user);
        var service = CreateService(configureFeedback: store =>
        {
            store.Setup(value => value.GetRequestedItems(user)).Returns(() => durable.ToHashSet());
            store.Setup(value => value.GetPendingRequestedItems(user)).Returns(() => { durable.Add((77, "movie")); return new HashSet<(int, string)>(); });
        });
        if (generation)
        {
            var excluded = (HashSet<(int, string)>)typeof(SeerrDiscoveryService).GetMethod("BuildUserExclusionSet", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [new UserWatchProfile { UserId = user }, new HashSet<(int, string)>()])!;
            Assert.Contains((77, "movie"), excluded);
            Assert.DoesNotContain((77, "tv"), excluded);
        }
        else
        {
            var saved = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 77, MediaType = "movie" }, new() { TmdbId = 77, MediaType = "tv" }] };
            Assert.Equal("tv", Assert.Single(service.FilterConsumedItems(user, saved).Recommendations).MediaType);
            Assert.Equal(2, saved.Recommendations.Count);
        }

        Assert.Equal(0, _detailCalls);
    }

    [Fact]
    public async Task UnknownInitialFeedbackReadWithholdsDeliveryAndGenerationButPreservesTheCachedPoolForRecovery()
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "jfh-unknown-feedback-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var original = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)) original.RecordDismissed(user, 700, "tv");
            var clock = new ControlledWaitTimeProvider();
            var fail = true;
            using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
            {
                RetryTimeProvider = clock,
                OpenFeedbackRead = path => { if (fail) throw new IOException("unavailable initial read"); return File.OpenRead(path); }
            };

            Assert.Throws<IOException>(() => store.RecordRequested(user, 77, "movie"));
            Assert.Contains((77, "movie"), store.GetPendingRequestedItems(user));
            SetupProfile(user);
            var service = CreateService(feedbackStoreOverride: store);
            var cached = new DiscoveryResult { UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 77, MediaType = "movie" }, new() { TmdbId = 700, MediaType = "tv" }, new() { TmdbId = 78, MediaType = "movie" }] };
            var withheld = service.FilterConsumedItems(user, cached);
            Assert.Empty(withheld.Recommendations);
            Assert.True(withheld.RefreshDeferred);
            Assert.Equal(cached.GeneratedAt, withheld.GeneratedAt);
            Assert.Equal(3, cached.Recommendations.Count);
            Assert.Null(await service.ScoreExternalCandidatesAsync(user, [Candidate(78)], TestContext.Current.CancellationToken));
            Assert.Equal(0, _detailCalls);
            fail = false;
            clock.ExpireDeadlines();
            await FeedbackWriter(store).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var recovered = service.FilterConsumedItems(user, cached);
            Assert.Equal(78, Assert.Single(recovered.Recommendations).TmdbId);
            Assert.False(recovered.RefreshDeferred);
            Assert.Equal(cached.GeneratedAt, recovered.GeneratedAt);
            Assert.False(cached.RefreshDeferred);
            Assert.Equal(3, cached.Recommendations.Count);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AFeedbackFileBeyondRecoveryBudgetCannotReofferItsPermanentlyDismissedCachedTitle()
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "jfh-oversized-evidence-" + Guid.NewGuid().ToString("N"));
        try
        {
            var file = Path.Join(directory, "jellyfin-helper-discovery-feedback.json");
            using (var original = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)) original.RecordDismissed(user, 700, "tv");
            var originalLength = new FileInfo(file).Length;
            using (var stream = File.OpenWrite(file)) stream.SetLength(121L * 1024 * 1024);
            using var unavailable = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory);
            SetupProfile(user);
            var service = CreateService(feedbackStoreOverride: unavailable);
            var cached = new DiscoveryResult { UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 700, MediaType = "tv" }, new() { TmdbId = 78, MediaType = "movie" }] };
            Assert.Throws<IOException>(() => unavailable.GetDismissedItems(user));
            var withheld = service.FilterConsumedItems(user, cached);
            Assert.Empty(withheld.Recommendations);
            Assert.Equal(cached.GeneratedAt, withheld.GeneratedAt);
            Assert.Equal(2, cached.Recommendations.Count);
            Assert.Equal(121L * 1024 * 1024, new FileInfo(file).Length);
            using (var stream = File.OpenWrite(file)) stream.SetLength(originalLength);
            using var recovered = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory);
            Assert.Contains((700, "tv"), recovered.GetDismissedItems(user));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FeedbackCommittedDuringTheLibraryLookupIsRecheckedBeforeReturningATraktCard()
    {
        var user = Guid.NewGuid();
        var dismissed = new HashSet<(int, string)>();
        var service = CreateService(configureFeedback: store => store.Setup(value => value.GetDismissedItems(user)).Returns(() => dismissed.ToHashSet()));
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => { dismissed.Add((77, "tv")); return []; });
        var saved = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 77, MediaType = "tv" }, new() { TmdbId = 78, MediaType = "movie" }] };
        var result = service.FilterConsumedItems(user, saved);
        Assert.Equal(78, Assert.Single(result.Recommendations).TmdbId);
        Assert.Equal(2, saved.Recommendations.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinalFeedbackWaitCannotRetainAnEarlierUnrestrictedParentalPolicy(bool restricted)
    {
        var user = Guid.NewGuid();
        int? rating = null;
        var reads = 0;
        var service = CreateService(configureFeedback: store => store.Setup(value => value.GetDismissedItems(user)).Returns(() =>
        {
            if (++reads == 2 && restricted) rating = 6;
            return new HashSet<(int, string)>();
        }));
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns(() => (true, rating));
        var pool = new DiscoveryResult { Recommendations = [new() { TmdbId = 77, MediaType = "movie", CertificationScore = 18, CertificationPolicyCountry = "*" }, new() { TmdbId = 78, MediaType = "movie", CertificationScore = 6, CertificationPolicyCountry = "*" }] };
        var result = service.FilterConsumedItems(user, pool);
        Assert.Equal(restricted ? new[] { 78 } : [77, 78], result.Recommendations.Select(item => item.TmdbId));
        Assert.Equal(2, pool.Recommendations.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FeedbackChangedDuringTheLastPolicyLookupDefersTheViewInsteadOfReturningAPreviouslyAdmittedCard(bool changed)
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-coherent-view-" + Guid.NewGuid().ToString("N"));
        using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory);
        var user = Guid.NewGuid();
        var service = CreateService(feedbackStoreOverride: store);
        var policyReads = 0;
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns(() =>
        {
            if (++policyReads == 2 && changed) store.RecordDismissed(user, 77, "movie");
            return (true, (int?)null);
        });
        try
        {
            var pool = new DiscoveryResult { Recommendations = [new() { TmdbId = 77, MediaType = "movie" }, new() { TmdbId = 78, MediaType = "movie" }] };
            var view = service.FilterConsumedItems(user, pool);
            Assert.Equal(changed ? 0 : 2, view.Recommendations.Count);
            Assert.Equal(changed, view.RefreshDeferred);
            Assert.Equal(pool.GeneratedAt, view.GeneratedAt);
            if (changed)
            {
                var recovered = service.FilterConsumedItems(user, pool);
                Assert.Equal(78, Assert.Single(recovered.Recommendations).TmdbId);
                Assert.False(recovered.RefreshDeferred);
                Assert.Equal(pool.GeneratedAt, recovered.GeneratedAt);
            }
            Assert.False(pool.RefreshDeferred);
            Assert.Equal(2, pool.Recommendations.Count);
        }
        finally { store.Dispose(); if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LibraryOwnershipChangedDuringFinalFeedbackReadDefersTheNativeViewWithoutRescanningOrPruningItsPool(bool changed)
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-library-handoff-" + Guid.NewGuid().ToString("N"));
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var users = new Mock<MediaBrowser.Controller.Library.IUserManager>();
        users.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var configuration = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess.IPluginConfigurationService>();
        configuration.Setup(service => service.GetConfiguration()).Returns(() => Plugin.Instance!.Configuration);
        using var history = new WatchHistoryService(_libraryManager.Object, configuration.Object, users.Object, Mock.Of<MediaBrowser.Controller.Library.IUserDataManager>(), Mock.Of<IPluginLogService>(), Mock.Of<ILogger<WatchHistoryService>>());
        var owned = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Path = "/media/newly-owned.mkv", ProviderIds = new() { ["Tmdb"] = "77" } };
        var nowOwned = false;
        var reads = 0;
        using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            BeforeDismissalSnapshotSelection = () =>
            {
                if (++reads == 2 && changed)
                {
                    nowOwned = true;
                    _libraryManager.Raise(library => library.ItemAdded += null, _libraryManager.Object, new MediaBrowser.Controller.Library.ItemChangeEventArgs { Item = owned });
                }
            }
        };
        CreateService();
        _libraryManager.Setup(library => library.GetItemList(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>())).Returns(() => nowOwned ? [owned] : []);
        var service = new SeerrDiscoveryService(
            new(Mock.Of<IHttpClientFactory>(), history, Mock.Of<IArrIntegrationService>(), _libraryManager.Object),
            new(Mock.Of<IPerUserEnsembleRegistry>(), _lastCache!, store),
            new(Mock.Of<IPluginLogService>(), TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), Mock.Of<ILogger<SeerrDiscoveryService>>()));
        try
        {
            var pool = new DiscoveryResult { UserId = user.Id, Recommendations = [new() { TmdbId = 77, MediaType = "movie" }, new() { TmdbId = 78, MediaType = "movie" }] };
            var view = service.FilterConsumedItems(user.Id, pool);
            Assert.Equal(changed ? 0 : 2, view.Recommendations.Count);
            Assert.Equal(changed, view.RefreshDeferred);
            Assert.Equal(pool.GeneratedAt, view.GeneratedAt);
            _libraryManager.Verify(library => library.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Once);
            if (changed)
            {
                var recovered = service.FilterConsumedItems(user.Id, pool);
                Assert.Equal(78, Assert.Single(recovered.Recommendations).TmdbId);
                Assert.False(recovered.RefreshDeferred);
                Assert.Equal(pool.GeneratedAt, recovered.GeneratedAt);
            }
            Assert.False(pool.RefreshDeferred);
            Assert.Equal(2, pool.Recommendations.Count);
            Assert.Equal(changed ? 1 : 0, history.LibraryEpoch);
        }
        finally
        {
            store.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectingWrongTitleMetadataRemovesOnlyProjectedGenresNotOverlappingIndependentLabels(bool independent)
    {
        var service = CreateService(titleMetadataCache: new TitleMetadataCache());
        var candidate = new TmdbDiscoverItem
        {
            Id = 77, MediaType = "movie", SourceGenres = independent ? ["Drama"] : null,
            TitleMetadata = new TitleMetadataSnapshot { TmdbId = 78, MediaType = "movie", SourceGenres = ["Drama", "Kids"], FetchedAtUtc = DateTime.UtcNow }
        };
        candidate.ProjectSourceGenres(["Drama", "Kids"]);
        typeof(SeerrDiscoveryService).GetMethod("ApplySharedCandidateMetadataAt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, Plugin.Instance!.Configuration, null, DateTime.UtcNow]);
        Assert.Null(candidate.TitleMetadata);
        Assert.Equal(independent, candidate.SourceGenres?.Contains("Drama") == true);
        Assert.DoesNotContain("Kids", candidate.SourceGenres ?? []);
    }

    [Fact]
    public void FailedCandidateOwnershipLookupRetainsKnownDurableFeedbackExclusions()
    {
        var user = Guid.NewGuid();
        var service = CreateService(configureFeedback: store => store.Setup(value => value.GetDismissedItems(user)).Returns(new HashSet<(int, string)> { (77, "tv") }));
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Throws(new IOException("library unavailable"));
        var saved = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 77, MediaType = "tv" }, new() { TmdbId = 78, MediaType = "movie" }] };
        Assert.Equal(78, Assert.Single(service.FilterConsumedItems(user, saved).Recommendations).TmdbId);
        Assert.Equal(2, saved.Recommendations.Count);
    }

    [Fact]
    public async Task ExternalOwnershipChecksUseOnlyCandidateIdsAndStillExcludeHiddenOwnedCopies()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        var queries = new List<InternalItemsQuery>();
        var owned = new Movie { Id = Guid.NewGuid(), Path = "/hidden-library/owned.mkv", ProviderIds = new() { ["Tmdb"] = "77" } };
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => { queries.Add(query); return [owned]; });
        Assert.Null(await service.ScoreExternalCandidatesAsync(user, [Candidate(77)], TestContext.Current.CancellationToken));
        Assert.Null(await service.ScoreExternalCandidatesAsync(user, [Candidate(77)], TestContext.Current.CancellationToken));
        Assert.Equal(2, queries.Count);
        Assert.All(queries, query =>
        {
            Assert.Null(query.User);
            Assert.NotNull(query.HasAnyProviderIds);
            Assert.True(query.HasAnyProviderIds.TryGetValue("Tmdb", out var ids));
            Assert.Equal(new[] { "77" }, ids);
        });
    }

    [Theory]
    [InlineData("compatible", true)]
    [InlineData("conflicting", false)]
    [InlineData("movie", false)]
    [InlineData("virtual", false)]
    public void CandidateScopedOwnershipIncludesOnlyCompatibleTypedPhysicalAliases(string copy, bool owned)
    {
        var cache = new TitleMetadataCache();
        cache.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 77, MediaType = "tv", TvdbId = 22, ImdbId = "tt1234", FetchedAtUtc = DateTime.UtcNow });
        var service = CreateService(titleMetadataCache: cache);
        BaseItem item = copy == "movie" ? new Movie() : new MediaBrowser.Controller.Entities.TV.Series();
        item.Id = Guid.NewGuid();
        item.Path = copy == "virtual" ? null : "/hidden/title";
        item.IsVirtualItem = copy == "virtual";
        item.ProviderIds = new() { ["Tvdb"] = "22", ["Imdb"] = copy == "conflicting" ? "tt9999" : "tt1234" };
        InternalItemsQuery? captured = null;
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => { captured = query; return [item]; });
        var card = new DiscoveryRecommendation { TmdbId = 77, MediaType = "tv" };
        var result = service.FilterConsumedItems(Guid.NewGuid(), new DiscoveryResult { Recommendations = [card] });
        Assert.Equal(!owned, result.Recommendations.Count == 1);
        Assert.NotNull(captured);
        Assert.Null(captured.User);
        Assert.NotNull(captured.HasAnyProviderIds);
        Assert.Equal(new[] { "22" }, captured.HasAnyProviderIds["Tvdb"]);
        Assert.Equal(new[] { "tt1234" }, captured.HasAnyProviderIds["Imdb"]);
        Assert.Equal(0, _detailCalls);
    }

    [Fact]
    public async Task CandidateOwnershipCancellationIsNotSwallowedAsAnUnavailableLibrary()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => { cancellation.Cancel(); return [new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "77" } }]; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ScoreExternalCandidatesAsync(user, [Candidate(77)], cancellation.Token));
    }

    [Fact]
    public void DurableFeedbackFailureAfterTheOwnershipLookupStillWithholdsTheDelivery()
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-final-feedback-" + Guid.NewGuid().ToString("N"));
        var user = Guid.NewGuid();
        using (var initial = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)) initial.RecordDismissed(user, 700, "tv");
        var unavailable = false;
        using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            BeforeDismissalSnapshotSelection = () => { if (unavailable) throw new IOException("durable snapshot unavailable"); }
        };
        var service = CreateService(feedbackStoreOverride: store);
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => { unavailable = true; return []; });
        try
        {
            var saved = new DiscoveryResult { Recommendations = [new() { TmdbId = 78, MediaType = "movie" }] };
            Assert.Empty(service.FilterConsumedItems(user, saved).Recommendations);
            Assert.Single(saved.Recommendations);
        }
        finally { store.Dispose(); Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulTraktFetchWithLocalFeedbackFailureRetriesImmediatelyButActualProviderFailureBacksOff(bool providerFailure)
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "jfh-trakt-feedback-" + Guid.NewGuid().ToString("N"));
        using (var durable = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)) durable.RecordDismissed(user, 77, "movie");
        var failedRead = true;
        using var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            OpenFeedbackRead = path => failedRead ? throw new IOException("local evidence unavailable") : File.OpenRead(path)
        };
        SetupProfile(user);
        var discovery = CreateService(feedbackStoreOverride: store);
        using var handler = new CountingHttpHandler();
        const string movies = """[{"title":"Dismissed","rating":8,"ids":{"tmdb":77}},{"title":"Eligible","rating":8,"ids":{"tmdb":78}}]""";
        handler.EnqueueResponse("/recommendations/movies", providerFailure ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, movies);
        if (!providerFailure) handler.EnqueueResponse("/recommendations/shows", HttpStatusCode.OK, "[]");
        using var client = new System.Net.Http.HttpClient(handler, disposeHandler: false);
        var factory = new Mock<System.Net.Http.IHttpClientFactory>();
        factory.Setup(value => value.CreateClient("Trakt")).Returns(client);
        var official = new Mock<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.IOfficialTraktPluginReader>();
        official.Setup(value => value.IsPresent()).Returns(true);
        official.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External.OfficialTraktToken("test-token", DateTimeOffset.UtcNow.AddDays(1)));
        Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
        var now = DateTime.UtcNow;
        var cache = new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktCacheService(() => now);
        var trakt = new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktDiscoveryService(factory.Object,
            new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktPersonalSourceService(official.Object), discovery, cache, Mock.Of<IPluginLogService>(), Mock.Of<IUserManager>(), Mock.Of<ILogger<Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktDiscoveryService>>());
        try
        {
            Assert.Null(await trakt.GetPersonalAsync(user, TestContext.Current.CancellationToken));
            Assert.Equal(providerFailure, cache.IsPersonalBackoffActive(user));
            Assert.Null(cache.GetPersonal(user, TimeSpan.FromHours(1)));
            Assert.Equal(0, _detailCalls);
            failedRead = false;
            if (providerFailure)
            {
                Assert.Null(await trakt.GetPersonalAsync(user, TestContext.Current.CancellationToken));
                Assert.Equal(1, handler.RequestCount("/recommendations/movies"));
                now = now.AddHours(1);
            }

            handler.EnqueueResponse("/recommendations/movies", HttpStatusCode.OK, movies);
            handler.EnqueueResponse("/recommendations/shows", HttpStatusCode.OK, "[]");
            var recovered = await trakt.GetPersonalAsync(user, TestContext.Current.CancellationToken);
            Assert.Equal(78, Assert.Single(recovered!.Recommendations).TmdbId);
            Assert.False(cache.IsPersonalBackoffActive(user));
            Assert.Equal(2, handler.RequestCount("/recommendations/movies"));
            Assert.Equal(providerFailure ? 1 : 2, handler.RequestCount("/recommendations/shows"));
        }
        finally
        {
            store.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RecoveryPublishingBeforeAnInitialReadFailureReturnsCannotAuthorizeAnUnfilteredDelivery()
    {
        var user = Guid.NewGuid();
        var directory = Path.Join(Path.GetTempPath(), "jfh-feedback-read-handoff-" + Guid.NewGuid().ToString("N"));
        using var durable = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory);
        durable.RecordDismissed(user, 700, "tv");
        var recoveredSnapshot = durable.LoadAll().ToList();
        DiscoveryFeedbackStore? store = null;
        var failInitialRead = true;
        using var recovering = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryFeedbackStore>>(), directory)
        {
            OpenFeedbackRead = path =>
            {
                if (!failInitialRead)
                {
                    return File.OpenRead(path);
                }

                failInitialRead = false;
                // Model another reader publishing the actual durable snapshot in the
                // handoff before this already-failed read reaches the serving caller.
                typeof(DiscoveryFeedbackStore).GetField("_memoryCache", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(store, recoveredSnapshot);
                throw new IOException("initial read failed before concurrent recovery");
            }
        };
        store = recovering;
        SetupProfile(user);
        var service = CreateService(feedbackStoreOverride: recovering);
        var cached = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 700, MediaType = "tv" }, new() { TmdbId = 78, MediaType = "movie" }] };
        Assert.Empty(service.FilterConsumedItems(user, cached).Recommendations);
        Assert.Equal(78, Assert.Single(service.FilterConsumedItems(user, cached).Recommendations).TmdbId);
        Assert.Equal(2, cached.Recommendations.Count);
    }

    [Fact]
    public void CurrentEligibleHistoryOverridesTheStoredMediaTargetWithoutChangingTheSavedGeneration()
    {
        var user = Guid.NewGuid();
        var service = CreateService();
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(MediaProfile(user, series: false));
        var saved = MediaPool(user, .8);
        var delivered = service.FilterConsumedItems(user, saved);
        Assert.InRange(delivered.Recommendations.Take(10).Count(item => item.MediaType == "tv"), 1, 3);
        Assert.Equal(.2, delivered.TargetSeriesShare!.Value, precision: 10);
        Assert.Equal(.8, saved.TargetSeriesShare);
        Assert.Equal(saved.GeneratedAt, delivered.GeneratedAt);
        Assert.Equal(40, saved.Recommendations.Count);
        Assert.Equal(0, _detailCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WarmOwnPoolDeliveryUsesTheLightweightAggregateAndNeverBuildsAFullWatchProfile(bool deferred)
    {
        var user = Guid.NewGuid();
        var service = CreateService();
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        _history.Setup(history => history.GetCurrentMediaTarget(user)).Returns(.8);
        _history.Setup(history => history.GetUserWatchProfile(user)).Throws(new InvalidOperationException("full profile must not be rebuilt on cached delivery"));
        var cached = MediaPool(user, .2);
        cached.RefreshDeferred = deferred;
        var delivered = service.FilterConsumedItems(user, cached);
        Assert.Equal(.8, delivered.TargetSeriesShare);
        Assert.NotEmpty(delivered.Recommendations);
        Assert.Equal(deferred, delivered.RefreshDeferred);
        Assert.Equal(deferred, cached.RefreshDeferred);
        Assert.Equal(cached.GeneratedAt, delivered.GeneratedAt);
        _history.Verify(history => history.GetUserWatchProfile(user), Times.Never);
        _history.Verify(history => history.GetCurrentMediaTarget(user), Times.Once);
    }

    [Fact]
    public void ParentPolicyLoweredDuringOwnershipLookupIsAuthoritativeForTheReturnedCards()
    {
        var user = Guid.NewGuid();
        var service = CreateService();
        var maximum = 18;
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns(() => (true, (int?)maximum));
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => { maximum = 6; return []; });
        var country = (string)typeof(SeerrDiscoveryService).GetMethod("CurrentCertificationCountry", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [])!;
        var card = new DiscoveryRecommendation { TmdbId = 700, MediaType = "movie", CertificationPolicyCountry = country, CertificationScore = 12 };
        var cached = new DiscoveryResult { UserId = user, Recommendations = [card] };
        Assert.Empty(service.FilterConsumedItems(user, cached).Recommendations);
        Assert.Single(cached.Recommendations);
        _history.Verify(history => history.GetUserParentalPolicy(user), Times.Exactly(2));
    }

    [Fact]
    public void AnAccountUnavailableAfterOwnershipLookupCannotReceiveTheRetainedPool()
    {
        var user = Guid.NewGuid();
        var service = CreateService();
        _history.SetupSequence(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null)).Returns((false, (int?)null));
        var saved = new DiscoveryResult { UserId = user, UserName = "owner", GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 700, MediaType = "movie" }] };
        var withheld = service.FilterConsumedItems(user, saved);
        Assert.Empty(withheld.Recommendations);
        Assert.True(withheld.RefreshDeferred);
        Assert.Equal(saved.GeneratedAt, withheld.GeneratedAt);
        Assert.Equal(saved.UserName, withheld.UserName);
        Assert.Single(saved.Recommendations);
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        var recovered = service.FilterConsumedItems(user, saved);
        Assert.Single(recovered.Recommendations);
        Assert.False(recovered.RefreshDeferred);
        Assert.Equal(saved.GeneratedAt, recovered.GeneratedAt);
        Assert.False(saved.RefreshDeferred);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnverifiedInitialPolicyDefersTheCachedViewUntilTheSamePoolCanBeVerified(bool throws)
    {
        var user = Guid.NewGuid();
        var service = CreateService();
        if (throws) _history.Setup(history => history.GetUserParentalPolicy(user)).Throws(new InvalidOperationException("policy unavailable"));
        else _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((false, (int?)null));
        var cached = new DiscoveryResult { UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 78, MediaType = "movie" }] };
        var withheld = service.FilterConsumedItems(user, cached);
        Assert.Empty(withheld.Recommendations);
        Assert.True(withheld.RefreshDeferred);
        Assert.Equal(cached.GeneratedAt, withheld.GeneratedAt);
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)null));
        var recovered = service.FilterConsumedItems(user, cached);
        Assert.Equal(78, Assert.Single(recovered.Recommendations).TmdbId);
        Assert.False(recovered.RefreshDeferred);
        Assert.Equal(cached.GeneratedAt, recovered.GeneratedAt);
        Assert.Single(cached.Recommendations);
        Assert.False(cached.RefreshDeferred);
        Assert.Equal(0, _detailCalls);
    }

    [Theory]
    [InlineData(false, "certification")]
    [InlineData(true, "certification")]
    [InlineData(false, "consumed")]
    [InlineData(true, "consumed")]
    [InlineData(false, "requested")]
    [InlineData(true, "requested")]
    public void StableEmptyFilteringPreservesOnlyTheIncomingDeferral(bool deferred, string exclusion)
    {
        var user = Guid.NewGuid();
        var service = CreateService(configureFeedback: store => store.Setup(value => value.GetDismissedItems(user))
            .Returns(exclusion == "consumed" ? new HashSet<(int, string)> { (78, "movie") } : new HashSet<(int, string)>()));
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((true, (int?)6));
        var cached = new DiscoveryResult
        {
            UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1), RefreshDeferred = deferred,
            Recommendations = [new() { TmdbId = 78, MediaType = "movie", AlreadyRequested = exclusion == "requested",
                CertificationScore = exclusion == "certification" ? 18 : 6, CertificationPolicyCountry = "*" }]
        };
        var filtered = service.FilterConsumedItems(user, cached);
        Assert.Empty(filtered.Recommendations);
        Assert.Equal(deferred, filtered.RefreshDeferred);
        Assert.Equal(cached.GeneratedAt, filtered.GeneratedAt);
        Assert.Single(cached.Recommendations);
        Assert.Equal(deferred, cached.RefreshDeferred);
    }

    [Fact]
    public void CertificationCountryChangedDuringCachedFilteringDefersWithoutChangingThePool()
    {
        var user = Guid.NewGuid();
        var configuration = new ServerConfiguration { MetadataCountryCode = "DE" };
        var reads = 0;
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(manager => manager.Configuration).Returns(configuration);
        var service = CreateService(serverConfiguration: server.Object);
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns(() =>
        {
            if (++reads == 2) configuration.MetadataCountryCode = "US";
            return (true, (int?)6);
        });
        var cached = new DiscoveryResult { UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 78, MediaType = "movie", CertificationScore = 6, CertificationPolicyCountry = "DE" }] };
        var withheld = service.FilterConsumedItems(user, cached);
        Assert.Empty(withheld.Recommendations);
        Assert.True(withheld.RefreshDeferred);
        Assert.Equal(cached.GeneratedAt, withheld.GeneratedAt);
        configuration.MetadataCountryCode = "DE";
        var recovered = service.FilterConsumedItems(user, cached);
        Assert.Single(recovered.Recommendations);
        Assert.False(recovered.RefreshDeferred);
        Assert.Equal(cached.GeneratedAt, recovered.GeneratedAt);
        Assert.Single(cached.Recommendations);
        Assert.False(cached.RefreshDeferred);
        Assert.Equal(0, _detailCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableCurrentHistoryCannotReuseAStalePersonalMediaTarget(bool throws)
    {
        var user = Guid.NewGuid();
        var service = CreateService();
        if (throws) _history.Setup(history => history.GetCurrentMediaTarget(user)).Throws(new IOException("test unavailable aggregate"));
        else _history.Setup(history => history.GetCurrentMediaTarget(user)).Returns((double?)null);
        var saved = MediaPool(user, .8);
        var delivered = service.FilterConsumedItems(user, saved);
        Assert.Null(delivered.TargetSeriesShare);
        Assert.Equal(.8, saved.TargetSeriesShare);
        Assert.Equal(saved.Recommendations, delivered.Recommendations);
        _history.Verify(history => history.GetUserWatchProfile(It.IsAny<Guid>()), Times.Never);
        Assert.Equal(0, _detailCalls);
    }

    private static UserWatchProfile MediaProfile(Guid user, bool series)
        => new()
        {
            UserId = user, WatchedItems = new Collection<WatchedItemInfo>(Enumerable.Range(0, 40).Select(_ => new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(), ItemType = series ? "Episode" : "Movie", SeriesId = series ? Guid.NewGuid() : null,
                Played = true, RuntimeTicks = TimeSpan.TicksPerHour, LastPlayedDate = DateTime.UtcNow.AddDays(-1), Genres = ["Drama"]
            }).ToList())
        };

    private static DiscoveryResult MediaPool(Guid user, double share)
        => new()
        {
            UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1), TargetSeriesShare = share,
            Recommendations = Enumerable.Range(1, 40).Select(id => new DiscoveryRecommendation
            {
                TmdbId = id, MediaType = id <= 20 ? "tv" : "movie", Score = id <= 20 ? .81 : .8, Genres = ["Drama"], IsPersonalized = true
            }).ToList()
        };

    private ResourceBudget _resources = new(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8));

    private PerUserEnsembleRegistry? _registryOverride;

    private SeerrDiscoveryService CreateService(Action<Mock<IDiscoveryFeedbackStore>>? configureFeedback = null, IServerConfigurationManager? serverConfiguration = null, Action<Mock<ILocalizationManager>>? configureLocalization = null, TitleMetadataCache? titleMetadataCache = null, IDiscoveryFeedbackStore? feedbackStoreOverride = null, TimeProvider? cacheWaitClock = null, ServiceOptions? options = null)
    {
        var factory = new Mock<System.Net.Http.IHttpClientFactory>();
        // Valid minimal details are the default. Failure scenarios explicitly select their HTTP status
        // or transport error, so ordinary scoring tests still verify availability without real network I/O.
        var handler = new Mock<System.Net.Http.HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected()
            .Setup<Task<System.Net.Http.HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<System.Net.Http.HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns(HandleDetailRequestAsync);
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new System.Net.Http.HttpClient(handler.Object));
        var arr = new Mock<IArrIntegrationService>();
        _history.Setup(history => history.GetCurrentMediaTarget(It.IsAny<Guid>())).Returns((Guid owner) =>
        {
            var current = _history.Object.GetUserWatchProfile(owner);
            return current?.UserId == owner ? MediaTypeBalance.TargetSeriesShare(current) : null;
        });
        options?.ConfigureArr?.Invoke(arr);
        _libraryManager.Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        var learned = new LearnedScoringStrategy(null, new Mock<ILogger<LearnedScoringStrategy>>().Object);
        var heuristic = new HeuristicScoringStrategy(genrePenaltyFloor: 1.0);
        var neural = new NeuralScoringStrategy(null, new Mock<ILogger<NeuralScoringStrategy>>().Object);
        var ensemble = new EnsembleScoringStrategy(
            learned, heuristic, neural, logger: new Mock<ILogger<EnsembleScoringStrategy>>().Object, ownsNeural: false);
        var pluginLog = new Mock<IPluginLogService>();
        _lastPluginLog = pluginLog;
        var cache = new DiscoveryCacheService(pluginLog.Object, new Mock<ILogger<DiscoveryCacheService>>().Object, filePath: Path.GetTempFileName())
        {
            WaitTimeProvider = cacheWaitClock ?? TimeProvider.System
        };
        _lastCache = cache;
        _owned.Add(ensemble);
        // The ensemble does not own neural here (ownsNeural: false, like per-user ensembles in
        // production), so it is disposed explicitly alongside it - never implicitly twice.
        _owned.Add(neural);
        _owned.Add(cache);
        var feedbackStore = new Mock<IDiscoveryFeedbackStore>();
        feedbackStore.Setup(f => f.GetDismissedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
        feedbackStore.Setup(f => f.GetRequestedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
        configureFeedback?.Invoke(feedbackStore);
        var perUserRegistry = _registryOverride ?? new PerUserEnsembleRegistry(
            ensemble, null, null,
            new EnsembleBlendBounds(
                EnsembleScoringStrategy.DefaultAlphaMin,
                EnsembleScoringStrategy.DefaultAlphaMax,
                EnsembleScoringStrategy.DefaultGenrePenaltyFloor),
            pluginLog.Object);
        _registries.Add(perUserRegistry);
        var localization = new Mock<ILocalizationManager>();
        localization.Setup(mapper => mapper.GetRatingScore("6", "DE")).Returns(new ParentalRatingScore(6, null));
        localization.Setup(mapper => mapper.GetRatingScore("18", "DE")).Returns(new ParentalRatingScore(18, null));
        localization.Setup(mapper => mapper.GetRatingScore("XXX", "US")).Returns(new ParentalRatingScore(1000, null));
        configureLocalization?.Invoke(localization);
        return new SeerrDiscoveryService(
            new(options?.HttpFactory ?? factory.Object, _history.Object, arr.Object, _libraryManager.Object),
            new(options?.ScoringRegistry ?? perUserRegistry, cache, feedbackStoreOverride ?? feedbackStore.Object),
            new(pluginLog.Object, TestMockFactory.CreateSecretProtector(), TestMockFactory.CreateVirtualItemDetector(), new Mock<ILogger<SeerrDiscoveryService>>().Object),
            new(Localization: localization.Object, ServerConfiguration: serverConfiguration, TitleMetadataCache: titleMetadataCache))
        {
            Resources = _resources,
            Coverage = options?.Coverage
        };
    }

    private async Task<System.Net.Http.HttpResponseMessage> HandleDetailRequestAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
    {
        Interlocked.Increment(ref _detailCalls);
        lock (_detailDelayLock) _requestMethods.Add(request.Method);
        if (_detailDelay > TimeSpan.Zero)
        {
            lock (_detailDelayLock)
            {
                _activeDelayedDetails++;
                _maxConcurrentDelayedDetails = Math.Max(_maxConcurrentDelayedDetails, _activeDelayedDetails);
            }

            try
            {
                await Task.Delay(_detailDelay, token).ConfigureAwait(true);
            }
            finally
            {
                lock (_detailDelayLock) _activeDelayedDetails--;
            }
        }

        _onDetailFetch?.Invoke();
        if (_detailFailure is not null) throw _detailFailure;
        if (_detailStatus != HttpStatusCode.OK) return new System.Net.Http.HttpResponseMessage(_detailStatus);
        var segments = request.RequestUri?.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var last = segments.Length > 0 ? segments[^1] : string.Empty;
        lock (_detailDelayLock)
        {
            if (int.TryParse(last, out var requestedId)) _detailRequestedIds.Add(requestedId);
            _detailRequestedQueries.Add(request.RequestUri?.Query ?? string.Empty);
        }

        if (int.TryParse(last, out var id) && _detailById.TryGetValue(id, out var json))
        {
            return new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(json) };
        }

        if (id <= 0) return new System.Net.Http.HttpResponseMessage(HttpStatusCode.NotFound);
        return new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK) { Content = new System.Net.Http.StringContent($$"""{"id":{{id}}}""") };
    }

    [Fact]
    public async Task ExternalScoringCancelsItsCacheReaderAfterAWriterCallerHasAbandonedPersistence()
    {
        var user = Guid.NewGuid();
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(new UserWatchProfile { UserId = user });
        var service = CreateService();
        var cache = _lastCache!;
        var gate = (SemaphoreSlim)typeof(DiscoveryCacheService).GetField("_fileLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        Task<bool>? writer = null;
        try
        {
            Assert.False(await cache.SaveAsync([], TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            writer = (Task<bool>)typeof(DiscoveryCacheService).GetField("_pendingSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var scoring = service.ScoreExternalCandidatesAsync(user, [new ExternalDiscoveryCandidate { TmdbId = 500, MediaType = "movie" }], cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scoring.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.False(writer.IsCompleted);
        }
        finally
        {
            gate.Release();
            if (writer is not null) await writer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedEmptyGenresRespectTheWinningSeerrFieldsAcquisitionTime(bool current)
    {
        var service = CreateService();
        var now = DateTime.UtcNow;
        var scope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, "en");
        var metadata = new TitleMetadataSnapshot
        {
            TmdbId = 101, GenreIds = [28], Source = "seerr", ObservationScope = scope, FetchedAtUtc = now.AddSeconds(-30),
            FieldFetchedAtUtc = System.Collections.Immutable.ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.GenreIds), now.AddSeconds(-5))
        };
        var candidate = new TmdbDiscoverItem { Id = 101, GenreIds = [16], TitleMetadata = metadata };
        var ttl = (TimeSpan)typeof(SeerrDiscoveryService).GetField("SeerrUserCacheTtl", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var acquired = now.AddSeconds(current ? -1 : -15);
        var type = typeof(SeerrDiscoveryService).GetNestedType("CachedMediaDetail", BindingFlags.NonPublic)!;
        var cached = Activator.CreateInstance(type, new SeerrMediaDetailResponse { Id = 101, Genres = [] }, acquired.Add(ttl))!;
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyCachedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)method.Invoke(service, [candidate, cached, scope])!);
        Assert.Equal(current ? [] : new[] { 28 }, candidate.GenreIds);
        Assert.Equal(current ? [] : new[] { 28 }, candidate.TitleMetadata!.GenreIds!.Value);
        Assert.Equal(current ? acquired : now.AddSeconds(-5), candidate.TitleMetadata.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.GenreIds)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedKeywordsRespectTheirOwnAcquisitionTimeWithoutPreventingCurrentGenreUpdates(bool current)
    {
        var service = CreateService();
        var now = DateTime.UtcNow;
        var scope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, "en");
        var metadata = new TitleMetadataSnapshot
        {
            TmdbId = 101, GenreIds = [16], Keywords = ["anime", "pirate"], Source = "seerr", ObservationScope = scope, FetchedAtUtc = now.AddSeconds(-30),
            FieldFetchedAtUtc = System.Collections.Immutable.ImmutableDictionary<string, DateTime>.Empty
                .Add(nameof(TitleMetadataSnapshot.GenreIds), now.AddSeconds(-20)).Add(nameof(TitleMetadataSnapshot.Keywords), now.AddSeconds(-5))
        };
        var candidate = new TmdbDiscoverItem { Id = 101, GenreIds = [16], KnownKeywords = ["anime", "pirate"], TitleMetadata = metadata };
        var ttl = (TimeSpan)typeof(SeerrDiscoveryService).GetField("SeerrUserCacheTtl", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var acquired = now.AddSeconds(current ? -1 : -15);
        var type = typeof(SeerrDiscoveryService).GetNestedType("CachedMediaDetail", BindingFlags.NonPublic)!;
        var detail = new SeerrMediaDetailResponse
        {
            Id = 101, Genres = [], Keywords = current ? [] : [new SeerrMediaDetailResponse.GenreRef { Id = 42, Name = "preschool" }]
        };
        var cached = Activator.CreateInstance(type, detail, acquired.Add(ttl))!;
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyCachedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)method.Invoke(service, [candidate, cached, scope])!);
        Assert.Empty(candidate.GenreIds);
        Assert.Equal(current ? [] : new[] { "anime", "pirate" }, candidate.KnownKeywords);
        Assert.Equal(current ? [] : new[] { "anime", "pirate" }, candidate.TitleMetadata!.Keywords!.Value);
        Assert.Equal(acquired, candidate.TitleMetadata.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.GenreIds)]);
        Assert.Equal(current ? acquired : now.AddSeconds(-5), candidate.TitleMetadata.FieldFetchedAtUtc[nameof(TitleMetadataSnapshot.Keywords)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewerScopedTraktMetadataClearsOlderCandidateGenresAndLanguageWithoutInventingIndependentEvidence(bool independentLabel)
    {
        var config = Plugin.Instance!.Configuration;
        config.TraktSourcingEnabled = true;
        var acquired = DateTime.UtcNow.AddHours(-2);
        var older = Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktMapper.Metadata(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktMediaItem
        {
            Ids = new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktIds { Tmdb = 101 }, Genres = ["Animation"], OriginalLanguage = "ja"
        }, "movie", acquired);
        var newer = Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktMapper.Metadata(new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktMediaItem
        {
            Ids = new Jellyfin.Plugin.JellyfinHelper.Services.Trakt.TraktIds { Tmdb = 101 }, Genres = [], OriginalLanguage = "en"
        }, "movie", acquired.AddHours(1));
        var cache = new TitleMetadataCache();
        cache.StoreSupplemental(config, newer, new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        var candidate = new TmdbDiscoverItem { Id = 101, SourceGenres = independentLabel ? ["custom interest"] : null, TitleMetadata = older };
        candidate.ProjectSourceGenres(["Animation"]);
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyCachedSnapshotAt", BindingFlags.Static | BindingFlags.NonPublic)!;
        method.Invoke(null, [candidate, cache.Get(config, 101, "movie"), DateTime.UtcNow]);
        Assert.Equal(independentLabel ? new[] { "custom interest" } : [], candidate.SourceGenres);
        var metadata = Assert.IsType<TitleMetadataSnapshot>(candidate.TitleMetadata);
        Assert.Equal("en", metadata.OriginalLanguage);
        Assert.Empty(metadata.SourceGenres!.Value);
        Assert.False(metadata.ConflictingValues?.ContainsKey(nameof(TitleMetadataSnapshot.OriginalLanguage)) == true);
        Assert.Equal(acquired.AddHours(1), metadata.FetchedAtUtc);
        Assert.Equal(acquired, older.FetchedAtUtc);
        Assert.Equal("Animation", Assert.Single(older.SourceGenres!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitEmptySeerrGenresClearCandidateIdsButRetainIndependentSourceLabels(bool partial)
    {
        var service = CreateService();
        var acquired = DateTime.UtcNow.AddHours(-1);
        var scope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, "en");
        var seerr = new TitleMetadataSnapshot { TmdbId = 101, GenreIds = [16], Source = "seerr", ObservationScope = scope, FetchedAtUtc = acquired.AddHours(-1) };
        var independent = new TitleMetadataSnapshot { TmdbId = 101, Source = "trakt", ObservationScope = TraktScope, SourceGenres = ["Family"], FetchedAtUtc = acquired.AddHours(-1) };
        var candidate = new TmdbDiscoverItem { Id = 101, GenreIds = [16], SourceGenres = ["Family"], TitleMetadata = TitleMetadataMerger.Combine([seerr, independent]) };
        var detail = new SeerrMediaDetailResponse { Id = 101, Genres = partial ? null : [] };
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)method.Invoke(service, [candidate, detail, acquired, scope])!);
        Assert.Equal(partial ? new[] { 16 } : [], candidate.GenreIds);
        Assert.Equal("Family", Assert.Single(candidate.SourceGenres!));
        Assert.Equal(partial ? new[] { 16 } : [], candidate.TitleMetadata!.GenreIds!.Value);
        Assert.Equal("Family", Assert.Single(candidate.TitleMetadata.SourceGenres!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoveryCompletionUsesBoundedFeedbackIoAndItsActualGenerationTime(bool cancel)
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-discovery-feedback-" + Guid.NewGuid().ToString("N"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var stall = false;
        var store = new DiscoveryFeedbackStore(new Mock<IPluginLogService>().Object, new Mock<ILogger<DiscoveryFeedbackStore>>().Object, directory)
        {
            WaitTimeProvider = cancel ? new ControlledWaitTimeProvider() : TimeProvider.System,
            WriteFeedback = (path, contents) =>
            {
                if (stall)
                {
                    started.TrySetResult();
                    release.Wait(TestContext.Current.CancellationToken);
                }

                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            }
        };
        var user = Guid.NewGuid();
        store.RecordRequested(user, 1, "movie");
        stall = true;
        var service = CreateService(feedbackStoreOverride: store, cacheWaitClock: cancel ? new ControlledWaitTimeProvider() : TimeProvider.System);
        var result = new DiscoveryResult { UserId = user, UserName = "user", GeneratedAt = DateTime.UtcNow.AddDays(-3), Recommendations = [new DiscoveryRecommendation { TmdbId = 500, Title = "generated" }] };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var method = typeof(SeerrDiscoveryService).GetMethod("PersistValidatedResultsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var persistence = (Task)method.Invoke(service, [new List<DiscoveryResult> { result }, new HashSet<Guid>(), null, cancellation.Token])!;
        Task<bool>? writer = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            writer = (Task<bool>)typeof(DiscoveryFeedbackStore).GetField("_pendingGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => persistence.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
            else
            {
                await persistence.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }

            Assert.False(writer.IsCompleted);
            Assert.Contains((1, "movie"), store.GetRequestedItems(user));
            Assert.Single(store.LoadForUser(user)!.Entries);
            Assert.Equal(result.GeneratedAt, Assert.Single(_lastCache!.Load()).GeneratedAt);
        }
        finally
        {
            release.Set();
            if (writer is not null) Assert.True(await writer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            await CacheWriter(_lastCache!).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        var entry = Assert.Single(store.LoadForUser(user)!.Entries, row => row.TmdbId == 500);
        Assert.Equal(result.GeneratedAt, entry.ShownAtUtc);
        Assert.False(entry.HasConfirmedPrediction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoveryMetadataPersistenceBoundsItsWaitAndPropagatesScheduledCancellation(bool cancel)
    {
        var fs = new Mock<System.IO.Abstractions.IFileSystem>();
        var file = new Mock<System.IO.Abstractions.IFile>();
        fs.SetupGet(value => value.File).Returns(file.Object);
        fs.SetupGet(value => value.Directory).Returns(new Mock<System.IO.Abstractions.IDirectory>().Object);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        file.Setup(value => value.WriteAllText(It.IsAny<string>(), It.IsAny<string>())).Callback(() =>
        {
            started.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        });
        var metadata = new TitleMetadataCache(fileSystem: fs.Object, cachePath: Path.GetFullPath("discovery-stalled-metadata.json"))
        {
            WaitTimeProvider = cancel ? new ControlledWaitTimeProvider() : TimeProvider.System
        };
        metadata.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 101, FetchedAtUtc = DateTime.UtcNow });
        Mock<IDiscoveryFeedbackStore>? feedback = null;
        var service = CreateService(configureFeedback: value => feedback = value, titleMetadataCache: metadata, cacheWaitClock: cancel ? new ControlledWaitTimeProvider() : TimeProvider.System);
        var result = new DiscoveryResult { UserId = Guid.NewGuid(), UserName = "test user" };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var method = typeof(SeerrDiscoveryService).GetMethod("PersistValidatedResultsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var persistence = (Task)method.Invoke(service, [new List<DiscoveryResult> { result }, new HashSet<Guid>(), null, cancellation.Token])!;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => persistence.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
            else
            {
                await persistence.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                await CacheWriter(_lastCache!).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            }

            Assert.Equal(result.UserId, Assert.Single(_lastCache!.Load()).UserId);
            feedback!.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), cancel ? Times.Never() : Times.Once());
            file.Verify(value => value.WriteAllText(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            file.Verify(value => value.Move(It.IsAny<string>(), It.IsAny<string>(), true), Times.Never);
        }
        finally
        {
            release.Set();
            Assert.True(await metadata.SaveAsync(TestContext.Current.CancellationToken));
            await CacheWriter(_lastCache!).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        feedback!.Verify(store => store.RecordGeneratedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    private static Task<bool> CacheWriter(DiscoveryCacheService cache)
        => (Task<bool>)typeof(DiscoveryCacheService).GetField("_pendingSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;

    [Fact]
    public async Task LateCacheCommitRecordsOnlyItsFreshDetachedGenerationsBeforeAnyLaterCarriedPoolCanSkipThem()
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-late-discovery-" + Guid.NewGuid().ToString("N"));
        var store = new DiscoveryFeedbackStore(new Mock<IPluginLogService>().Object, new Mock<ILogger<DiscoveryFeedbackStore>>().Object, directory);
        var clock = new ControlledWaitTimeProvider();
        var service = CreateService(feedbackStoreOverride: store, cacheWaitClock: clock);
        var cache = _lastCache!;
        var gate = (SemaphoreSlim)typeof(DiscoveryCacheService).GetField("_fileLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        var fresh = new DiscoveryResult { UserId = Guid.NewGuid(), UserName = "fresh", GeneratedAt = DateTime.UtcNow.AddDays(-3), Recommendations = [new DiscoveryRecommendation { TmdbId = 500, Title = "original" }] };
        var held = true;
        var carried = new DiscoveryResult { UserId = Guid.NewGuid(), UserName = "carried", GeneratedAt = fresh.GeneratedAt, Recommendations = [new DiscoveryRecommendation { TmdbId = 600 }] };
        var method = typeof(SeerrDiscoveryService).GetMethod("PersistValidatedResultsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var persistence = (Task)method.Invoke(service, [new List<DiscoveryResult> { fresh, carried }, new HashSet<Guid> { carried.UserId }, null, TestContext.Current.CancellationToken])!;
        try
        {
            clock.ExpireDeadlines();
            await persistence.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Null(store.LoadForUser(fresh.UserId));
            Assert.False(CacheWriter(cache).IsCompleted);
            fresh.Recommendations[0].Title = "mutated after admission";
            gate.Release();
            held = false;
            Assert.True(await CacheWriter(cache).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            var saved = Assert.Single(store.LoadForUser(fresh.UserId)!.Entries);
            Assert.Equal("original", saved.Title);
            Assert.Equal(fresh.GeneratedAt, saved.ShownAtUtc);
            Assert.Null(saved.ImpressionAtUtc);
            Assert.Null(store.LoadForUser(carried.UserId));
            var before = System.Text.Json.JsonSerializer.Serialize(store.LoadAll());
            await ((Task)method.Invoke(service, [cache.Load().ToList(), new HashSet<Guid> { fresh.UserId, carried.UserId }, null, TestContext.Current.CancellationToken])!).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(store.LoadAll()));
        }
        finally
        {
            if (held) gate.Release();
            await CacheWriter(cache).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReconciliationRetriesRejectedConfirmedRequestsOutsideTheCurrentPoolWithoutCrossingUsersOrMediaTypes()
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-rejected-discovery-" + Guid.NewGuid().ToString("N"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var store = new DiscoveryFeedbackStore(new Mock<IPluginLogService>().Object, new Mock<ILogger<DiscoveryFeedbackStore>>().Object, directory)
        {
            WaitTimeProvider = new ControlledWaitTimeProvider(),
            WriteFeedback = (path, contents) =>
            {
                started.TrySetResult();
                release.Wait(TestContext.Current.CancellationToken);
                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            }
        };
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        var service = CreateService(feedbackStoreOverride: store);
        var cache = _lastCache!;
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyReconciliationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<int> Reconcile(Guid owner, params (int TmdbId, string MediaType)[] confirmed)
            => (Task<int>)method.Invoke(service, [owner, confirmed.ToHashSet(), typeof(SeerrDiscoveryService).GetMethod("UserSourceScope", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [Plugin.Instance?.Configuration]), TestContext.Current.CancellationToken])!;
        var first = store.RecordRequestedAsync(user, 1, "movie", TestContext.Current.CancellationToken);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var queued = Enumerable.Range(2, 64).Select(id => store.RecordRequestedAsync(user, id, "movie", TestContext.Current.CancellationToken)).ToArray();
            Assert.True(cache.Save([new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 9000, MediaType = "movie" }] }]));
            var acquiredBefore = DateTime.UtcNow;
            Assert.Equal(0, await Reconcile(user, (9000, "movie")));
            var acquiredAfter = DateTime.UtcNow;
            Assert.Contains((9000, "movie"), store.GetPendingRequestedItems(user));
            Assert.False(Assert.Single(Assert.Single(cache.Load()).Recommendations).AlreadyRequested);
            // A fresh status check/generation can remove the requested card while the
            // feedback queue still has no capacity. Recovery must not need that card.
            Assert.True(cache.Save([new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 500 }] }]));
            release.Set();
            Assert.All(await Task.WhenAll(queued.Append(first)).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), saved => Assert.True(saved));
            await FeedbackWriter(store).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal(0, await Reconcile(other, (9000, "movie")));
            Assert.Equal(0, await Reconcile(user, (9000, "tv")));
            Assert.Throws<IOException>(() => store.LoadAll());
            Assert.Equal(1, await Reconcile(user, (9000, "movie")));
            await FeedbackWriter(store).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var entry = Assert.Single(Assert.Single(store.LoadAll()).Entries, entry => entry.TmdbId == 9000);
            Assert.InRange(entry.RequestedAtUtc!.Value, acquiredBefore, acquiredAfter);
            Assert.Equal("movie", entry.MediaType);
            Assert.Null(entry.ScoringFeatures);
            Assert.Empty(store.GetPendingRequestedItems(user));
            Assert.DoesNotContain(Assert.Single(cache.Load()).Recommendations, item => item.TmdbId == 9000);
        }
        finally
        {
            release.Set();
            await FeedbackWriter(store).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReconciliationRetriesARetainedCardUpdateEvenWhenTheOlderRequestIsDurableAndTheCardHasLeftThePool()
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-retained-card-" + Guid.NewGuid().ToString("N"));
        var fail = false;
        var store = new DiscoveryFeedbackStore(new Mock<IPluginLogService>().Object, new Mock<ILogger<DiscoveryFeedbackStore>>().Object, directory)
        {
            WriteFeedback = (path, contents) =>
            {
                if (fail) throw new IOException("test card-update persistence failure");
                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            },
            RetryTimeProvider = new ControlledWaitTimeProvider()
        };
        var user = Guid.NewGuid();
        store.RecordRequested(user, 9000, "movie");
        var older = Assert.Single(store.LoadAll()).Entries.Single();
        var olderRequestedAt = older.RequestedAtUtc;
        Assert.Null(older.ScoringFeatures);
        var service = CreateService(feedbackStoreOverride: store);
        var cache = _lastCache!;
        var generated = DateTime.UtcNow.AddDays(-2);
        var card = new DiscoveryRecommendation { TmdbId = 9000, MediaType = "movie", Title = "confirmed card", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .8 } };
        var before = DateTime.UtcNow;
        fail = true;
        store.RecordRequested(user, card, generated);
        var after = DateTime.UtcNow;
        card.Title = "mutated caller card";
        fail = false;
        Assert.Contains((9000, "movie"), store.GetRequestedItems(user));
        Assert.Contains((9000, "movie"), store.GetPendingRequestedItems(user));
        Assert.Throws<IOException>(() => store.LoadAll());
        Assert.True(cache.Save([new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 500 }] }]));
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyReconciliationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            var retry = (Task<int>)method.Invoke(service, [user, new HashSet<(int, string)> { (9000, "movie") }, typeof(SeerrDiscoveryService).GetMethod("UserSourceScope", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [Plugin.Instance?.Configuration]), TestContext.Current.CancellationToken])!;
            Assert.Equal(1, await retry.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            await FeedbackWriter(store).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var saved = Assert.Single(Assert.Single(store.LoadAll()).Entries);
            Assert.Equal("confirmed card", saved.Title);
            Assert.Equal(.8, saved.ScoringFeatures!.GenreSimilarity);
            Assert.Equal(generated, saved.ShownAtUtc);
            Assert.InRange(saved.RequestedAtUtc!.Value, before, after);
            Assert.Empty(store.GetPendingRequestedItems(user));
            Assert.Equal(olderRequestedAt, older.RequestedAtUtc);
            Assert.Null(older.ScoringFeatures);
            Assert.DoesNotContain(Assert.Single(cache.Load()).Recommendations, item => item.TmdbId == 9000);
        }
        finally
        {
            fail = false;
            await FeedbackWriter(store).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static Task<bool> FeedbackWriter(DiscoveryFeedbackStore store)
        => (Task<bool>)typeof(DiscoveryFeedbackStore).GetField("_pendingGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;

    private void SetupProfile(Guid userId, int? maxParentalRating = null)
    {
        // A profile with genre history (so BuildGenrePreferenceVector is non-empty) and no people prefs
        // (so the credits-enrichment HTTP phase is skipped) and no parental cap (so the filter passes).
        var profile = new UserWatchProfile
        {
            UserId = userId,
            UserName = "tester",
            MaxParentalRating = maxParentalRating,
            GenreDistribution = new Dictionary<string, int> { ["Action"] = 10, ["Drama"] = 5 },
        };
        _history.Setup(h => h.GetUserWatchProfile(userId)).Returns(profile);
        _history.Setup(h => h.GetUserParentalPolicy(userId)).Returns((Available: true, MaximumRating: maxParentalRating));
        _history.Setup(h => h.GetSeriesEpisodeCounts()).Returns(new Dictionary<Guid, int>());
    }

    private void ReturnsDetail(int tmdbId, string genresJson, string? posterPath = "/enriched.jpg", bool adult = false, int? mediaStatus = null, string? overview = null)
    {
        var mediaInfo = mediaStatus.HasValue ? $"\"mediaInfo\":{{\"status\":{mediaStatus.Value}}}," : string.Empty;
        var overviewField = overview is null ? string.Empty : $"\"overview\":\"{overview}\",";
        _detailById[tmdbId] =
            $"{{\"id\":{tmdbId},\"genres\":{genresJson},\"posterPath\":\"{posterPath}\",\"voteAverage\":7,\"popularity\":10,\"adult\":{(adult ? "true" : "false")},{overviewField}{mediaInfo}\"credits\":null}}";
    }

    private static ExternalDiscoveryCandidate Candidate(int tmdbId) => new()
    {
        TmdbId = tmdbId,
        MediaType = "movie",
        Title = "Movie " + tmdbId,
        Year = 2020,
        VoteAverage = 7.5,
        Popularity = 50,
        GenreIds = [28],
        PosterPath = "/p" + tmdbId + ".jpg",
    };

    [Fact]
    public async Task ExternalSourceGenresRemainVisibleAndObservedWhenProviderGenresAreAbsent()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var candidate = Candidate(101);
        candidate.GenreIds = [];
        candidate.SourceGenres = ["action", "drama"];
        _detailById[101] = """{"id":101,"keywords":[],"mediaInfo":{"status":1}}""";
        var result = await CreateService().ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken);
        var selected = Assert.Single(result!.Recommendations);
        Assert.Equal(new[] { "Action", "Drama" }, selected.Genres.Order(StringComparer.Ordinal));
        Assert.True(selected.ScoringFeatures!.HasGenreEvidence);
        Assert.True(selected.ScoringFeatures.GenreSimilarity > 0);
    }

    [Theory]
    [InlineData("6", true)]
    [InlineData("18", false)]
    [InlineData(null, false)]
    public async Task RequiredCertificationEnrichmentStillNormalizesRetainedSharedGenreAndKeywordEvidence(string? certification, bool allowed)
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: 6);
        var profile = _history.Object.GetUserWatchProfile(user)!;
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Genres = ["Action"], Tags = ["pirate", "friendship"] });
        var cache = new TitleMetadataCache();
        cache.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 101, GenreIds = [28], Keywords = ["pirate", "friendship"], FetchedAtUtc = DateTime.UtcNow.AddDays(-10) });
        var candidate = Candidate(101);
        candidate.GenreIds = [];
        var release = certification is null ? string.Empty : $$""", "releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"{{certification}}"}]}]}""";
        _detailById[101] = $$"""{"id":101,"mediaInfo":{"status":1}{{release}}}""";
        var result = await CreateService(titleMetadataCache: cache).ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken);
        if (!allowed)
        {
            Assert.Null(result);
            return;
        }

        var selected = Assert.Single(result!.Recommendations);
        Assert.Equal(new[] { "Action" }, selected.Genres);
        Assert.Equal(6, selected.CertificationScore);
        Assert.True(selected.ScoringFeatures!.HasGenreEvidence);
        Assert.Equal(1, selected.ScoringFeatures.TagSimilarity, 10);
        Assert.Equal(new[] { "pirate", "friendship" }, selected.TitleMetadata!.Keywords!.Value);
    }

    [Fact]
    public async Task WarmupWithoutAnOptionalSharedCacheMakesNoProviderRequests()
    {
        await CreateService().WarmTitleMetadataAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, _detailCalls);
        _history.Verify(history => history.GetAllUserWatchProfiles(), Times.Never);
    }

    [Fact]
    public async Task MissingOptionalServerSettingsDoNotPreventExternalScoring()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(manager => manager.Configuration).Returns((ServerConfiguration)null!);
        var result = await CreateService(serverConfiguration: server.Object).ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        var selected = Assert.Single(result!.Recommendations);
        Assert.Equal(101, selected.TmdbId);
        Assert.True(selected.AvailabilityVerified);
    }

    [Fact]
    public async Task InvalidOptionalSeerrConfigurationDoesNotBlockPureScoringOrAuthorizeARequest()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        Plugin.Instance!.Configuration.SeerrUrl = "http://[invalid";
        var result = await CreateService().ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(result!.Recommendations).AvailabilityVerified);
        Assert.Equal(0, _detailCalls);
    }

    private static string CertifiedDetail(int id, int age) => $$"""{"id":{{id}},"genres":[{"id":28}],"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"{{age}}"}]}] } }""";

    [Fact]
    public async Task RequestCertification_ForcesProviderRefreshAndDoesNotTrustAnEarlierSafeDetail()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 6);
        _detailById[101] = CertifiedDetail(101, 6);
        var service = CreateService();
        Assert.Equal((true, true), await service.VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
        _detailById[101] = CertifiedDetail(101, 18);

        Assert.Equal((false, true), await service.VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
        Assert.Equal(2, _detailCalls);
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(18, false)]
    public async Task RequestCertification_UsesVerifiedNativeProviderScores(int age, bool allowed)
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 6);
        _detailById[101] = CertifiedDetail(101, age);

        Assert.Equal((allowed, true), await CreateService().VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"id\":101}")]
    [InlineData("{broken")]
    [InlineData("{\"id\":102,\"releases\":{\"results\":[{\"iso_3166_1\":\"DE\",\"release_dates\":[{\"certification\":\"6\"}]}]}}")]
    public async Task RequestCertification_UnknownMalformedOrWrongIdentity_IsUnverified(string detail)
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 6);
        _detailById[101] = detail;
        Assert.Equal((false, false), await CreateService().VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestCertification_ProviderFailureDoesNotAuthorizeRestrictedRequest(bool transportFailure)
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 6);
        if (transportFailure) _detailFailure = new System.Net.Http.HttpRequestException("offline");
        else _detailStatus = HttpStatusCode.ServiceUnavailable;
        Assert.Equal((false, false), await CreateService().VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
    }

    [Fact]
    public async Task CurrentUnavailablePolicy_CannotBeOverriddenByAStaleUnrestrictedProfile()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns((false, (int?)null));
        var service = CreateService();
        Assert.Empty(service.FilterConsumedItems(user, new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 101 }] }).Recommendations);
        Assert.Equal((false, true), await service.VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
        Assert.Equal(0, _detailCalls);
        _history.Verify(history => history.GetUserWatchProfile(user), Times.Never);
    }

    [Fact]
    public async Task PolicyTightenedDuringProviderFetch_IsRecheckedBeforeAuthorizing()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 18);
        var maximum = 18;
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns(() => (true, (int?)maximum));
        _detailById[101] = CertifiedDetail(101, 18);
        _onDetailFetch = () => maximum = 6;
        Assert.Equal((false, true), await CreateService().VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
    }

    [Fact]
    public void CachedResults_AreFilteredAgainstCurrentPolicyOnEveryRead()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var maximum = (int?)null;
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns(() => (true, maximum));
        var cached = new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 1, CertificationScore = 6, CertificationPolicyCountry = "*" }, new DiscoveryRecommendation { TmdbId = 2, CertificationScore = 18, CertificationPolicyCountry = "*" }, new DiscoveryRecommendation { TmdbId = 3 }] };
        var service = CreateService();
        Assert.Equal(3, service.FilterConsumedItems(user, cached).Recommendations.Count);
        maximum = 6;
        Assert.Equal(1, service.FilterConsumedItems(user, cached).Recommendations.Single().TmdbId);
        Assert.Equal(3, cached.Recommendations.Count);
    }

    [Fact]
    public async Task CachedRating_LosesAuthorityWhenMetadataCountryChanges()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: 6);
        var configuration = new ServerConfiguration { MetadataCountryCode = "DE" };
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(manager => manager.Configuration).Returns(configuration);
        var service = CreateService(serverConfiguration: server.Object);
        var cached = new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 1, CertificationScore = 0, CertificationPolicyCountry = "DE" }] };
        var cache = Assert.IsType<DiscoveryCacheService>(_lastCache);
        Assert.True(cache.Save([cached]));
        var loaded = Assert.Single(await cache.LoadAsync(TestContext.Current.CancellationToken));
        Assert.Single(service.FilterConsumedItems(user, loaded).Recommendations);
        configuration.MetadataCountryCode = "US";
        var filtered = service.FilterConsumedItems(user, loaded);
        Assert.Empty(filtered.Recommendations);
        Assert.False(filtered.RefreshDeferred);
        var recommendation = Assert.Single(loaded.Recommendations);
        Assert.Equal("DE", recommendation.CertificationPolicyCountry);
        Assert.Equal("DE", recommendation.Clone().CertificationPolicyCountry);
    }

    [Fact]
    public void RatingAndCountryStamp_UseOneSnapshotWhenTheMapperChangesConfiguration()
    {
        var configuration = new ServerConfiguration { MetadataCountryCode = "DE" };
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(manager => manager.Configuration).Returns(configuration);
        var service = CreateService(serverConfiguration: server.Object, configureLocalization: mapper =>
            mapper.Setup(value => value.GetRatingScore("0", "DE")).Callback(() => configuration.MetadataCountryCode = "US").Returns(new ParentalRatingScore(0, null)));
        var detail = System.Text.Json.JsonSerializer.Deserialize<SeerrMediaDetailResponse>("""{"id":101,"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"0"}]},{"iso_3166_1":"US","release_dates":[{"certification":"TV-Y7"}]}]}}""")!;
        var candidate = new TmdbDiscoverItem { Id = 101 };
        var acquired = DateTime.UtcNow;
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)method.Invoke(service, [candidate, detail, acquired, null])!);
        Assert.Equal(acquired, candidate.SeerrTitleMetadata!.FetchedAtUtc);
        Assert.Equal(0, candidate.CertificationScore);
        Assert.Equal("DE", candidate.CertificationPolicyCountry);
        Assert.Equal("US", configuration.MetadataCountryCode);
    }

    [Theory]
    [InlineData(101, true)]
    [InlineData(999, false)]
    public void CachedDetailPreservesSupplementalFieldsAndTheirOriginalAcquisitionTimes(int detailId, bool accepted)
    {
        var service = CreateService();
        var acquired = DateTime.UtcNow.AddHours(-1);
        var supplemental = new TitleMetadataSnapshot
        {
            TmdbId = 101, OriginalLanguage = "ja", Overview = "supplemental synopsis", Source = "trakt", ObservationScope = TraktScope, FetchedAtUtc = acquired.AddHours(-1)
        };
        var candidate = new TmdbDiscoverItem { Id = 101, TitleMetadata = supplemental };
        var detail = new SeerrMediaDetailResponse { Id = detailId, Keywords = [new SeerrMediaDetailResponse.GenreRef { Id = 42, Name = "pirate" }] };
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var ttl = (TimeSpan)typeof(SeerrDiscoveryService).GetField("SeerrUserCacheTtl", flags)!.GetValue(null)!;
        var cacheType = typeof(SeerrDiscoveryService).GetNestedType("CachedMediaDetail", BindingFlags.NonPublic)!;
        var cached = Activator.CreateInstance(cacheType, detail, acquired.Add(ttl))!;
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyCachedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(accepted, (bool)method.Invoke(service, [candidate, cached, null])!);
        if (accepted)
        {
            Assert.Equal(acquired, candidate.SeerrTitleMetadata!.FetchedAtUtc);
            Assert.Equal("supplemental synopsis", candidate.TitleMetadata!.Overview);
            Assert.Equal("ja", candidate.TitleMetadata.OriginalLanguage);
            Assert.Equal(acquired.AddHours(-1), candidate.TitleMetadata.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Overview)]);
            Assert.Equal(acquired, candidate.TitleMetadata.FieldFetchedAtUtc[nameof(TitleMetadataSnapshot.Keywords)]);
            Assert.Equal("pirate", Assert.Single(candidate.TitleMetadata.Keywords!.Value));
        }
        else
        {
            Assert.Same(supplemental, candidate.TitleMetadata);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedPartialDetailsPreserveMatchingScopedSeerrFieldsWhileExplicitEmptyStillClears(bool empty)
    {
        var service = CreateService();
        var acquired = DateTime.UtcNow.AddHours(-1);
        var scope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, "en");
        var previous = new TitleMetadataSnapshot
        {
            TmdbId = 101, Keywords = ["friendship"], Overview = "retained", Source = "seerr", ObservationScope = scope, FetchedAtUtc = acquired.AddHours(-1)
        };
        var candidate = new TmdbDiscoverItem { Id = 101, TitleMetadata = previous };
        var detail = new SeerrMediaDetailResponse { Id = 101, Keywords = empty ? [] : null };
        var ttl = (TimeSpan)typeof(SeerrDiscoveryService).GetField("SeerrUserCacheTtl", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var cacheType = typeof(SeerrDiscoveryService).GetNestedType("CachedMediaDetail", BindingFlags.NonPublic)!;
        var cached = Activator.CreateInstance(cacheType, detail, acquired.Add(ttl))!;
        var method = typeof(SeerrDiscoveryService).GetMethod("ApplyCachedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)method.Invoke(service, [candidate, cached, scope])!);
        var metadata = Assert.IsType<TitleMetadataSnapshot>(candidate.TitleMetadata);
        var keywords = Assert.IsType<System.Collections.Immutable.ImmutableArray<string>>(metadata.Keywords);
        Assert.Equal(empty ? Array.Empty<string>() : ["friendship"], keywords);
        Assert.Equal("retained", metadata.Overview);
        Assert.Equal(acquired.AddHours(-1), metadata.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Overview)]);
        Assert.Equal(scope, candidate.SeerrTitleMetadata!.ObservationScope);
        Assert.Equal(empty ? acquired : acquired.AddHours(-1), metadata.FieldFetchedAtUtc[nameof(TitleMetadataSnapshot.Keywords)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASeerrKeywordClearReplacesOnlySeerrEvidenceEvenAfterProjectionSerialization(bool independentAnime)
    {
        var service = CreateService();
        var old = DateTime.UtcNow.AddDays(-1);
        var seerr = new TitleMetadataSnapshot { TmdbId = 101, Keywords = ["anime"], Overview = "retained", Source = "seerr", FetchedAtUtc = old };
        var independent = new TitleMetadataSnapshot { TmdbId = 101, Keywords = independentAnime ? ["anime", "friendship"] : ["friendship"], Source = "trakt", ObservationScope = TraktScope, FetchedAtUtc = old };
        var projected = TitleMetadataMerger.Combine([seerr, independent]);
        var restored = System.Text.Json.JsonSerializer.Deserialize<TitleMetadataSnapshot>(System.Text.Json.JsonSerializer.Serialize(projected))!;
        var candidate = new TmdbDiscoverItem { Id = 101, TitleMetadata = restored };
        var detail = new SeerrMediaDetailResponse { Id = 101, Keywords = [] };
        var acquired = DateTime.UtcNow;
        Assert.True((bool)typeof(SeerrDiscoveryService).GetMethod("ApplyDetail", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, detail, acquired, null])!);
        Assert.Equal(acquired, candidate.SeerrTitleMetadata!.FetchedAtUtc);
        Assert.Empty(candidate.KnownKeywords!);
        var metadata = Assert.IsType<TitleMetadataSnapshot>(candidate.TitleMetadata);
        var keywords = Assert.IsType<System.Collections.Immutable.ImmutableArray<string>>(metadata.Keywords);
        Assert.Equal(independentAnime, keywords.Contains("anime"));
        Assert.Contains("friendship", keywords);
        Assert.Equal("retained", metadata.Overview);
        Assert.Equal(old, metadata.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Overview)]);
        Assert.All(metadata.SourceObservations!.Value, observation => Assert.Null(observation.SourceObservations));
    }

    [Fact]
    public void ApplyingSharedMetadataCannotReintroduceExpiredCandidateObservationFields()
    {
        var now = DateTime.UtcNow;
        var scope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, null);
        var stale = new TitleMetadataSnapshot
        {
            TmdbId = 101, Keywords = ["anime"], GenreIds = [16], FetchedAtUtc = now.AddDays(-1), ObservationScope = scope,
            FieldFetchedAtUtc = System.Collections.Immutable.ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.Keywords), now.AddDays(-31))
        };
        var fresh = stale with { Keywords = null };
        var candidate = new TmdbDiscoverItem { Id = 101, TitleMetadata = stale, KnownKeywords = ["anime"] };
        typeof(SeerrDiscoveryService).GetMethod("ApplyCachedSnapshotAt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [candidate, fresh, now]);
        Assert.Null(candidate.TitleMetadata!.Keywords);
        Assert.Equal(new[] { 16 }, candidate.GenreIds);
        Assert.Null(candidate.KnownKeywords);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactTypedTmdbMetadataSurvivesAConflictingCandidateAlias(bool conflicts)
    {
        Plugin.Instance!.Configuration.TraktSourcingEnabled = true;
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var config = Plugin.Instance!.Configuration;
        cache.Store(config, new TitleMetadataSnapshot { TmdbId = 77, MediaType = "tv", TvdbId = 22, GenreIds = [16], Keywords = ["pirate"], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-2) });
        var candidate = new TmdbDiscoverItem
        {
            Id = 77, MediaType = "tv", SourceGenres = ["Drama"], TitleMetadata = new TitleMetadataSnapshot { TmdbId = 77, MediaType = "tv", TvdbId = conflicts ? 23 : 22, Keywords = ["friendship"], SourceGenres = ["Kids"], Source = "trakt", ObservationScope = TraktScope, FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) }
        };
        candidate.ProjectSourceGenres(["Kids"]);
        typeof(SeerrDiscoveryService).GetMethod("ApplySharedCandidateMetadataAt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, config, null, DateTime.UtcNow]);
        var metadata = Assert.IsType<TitleMetadataSnapshot>(candidate.TitleMetadata);
        var keywords = Assert.IsType<ImmutableArray<string>>(metadata.Keywords);
        Assert.Equal(22, metadata.TvdbId);
        Assert.Contains("pirate", keywords);
        Assert.Equal(!conflicts, keywords.Contains("friendship"));
        Assert.Contains("Drama", candidate.SourceGenres!);
        Assert.Equal(!conflicts, candidate.SourceGenres!.Contains("Kids"));
        Assert.Contains(16, candidate.GenreIds);
    }

    [Fact]
    public void ACompatibleAliasStillSuppliesMetadataWithoutAnExactTmdbObservation()
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var config = Plugin.Instance!.Configuration;
        config.SonarrInstances = [new Jellyfin.Plugin.JellyfinHelper.Configuration.ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test-key" }];
        config.TraktSourcingEnabled = true;
        Assert.NotNull(cache.StoreSupplemental(config, new TitleMetadataSnapshot { TmdbId = 0, MediaType = "tv", TvdbId = 22, GenreIds = [16], Keywords = ["pirate"], FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) }, new MetadataSourceScope("sonarr", "https://sonarr.example.test", "test-key"), null));
        Assert.Null(cache.GetForLanguage(config, 77, "tv", 0, null, null));
        var alias = TraktMapper.Metadata(new TraktMediaItem { Ids = new() { Tmdb = 77, Tvdb = 22 } }, "tv", DateTime.UtcNow);
        var candidate = new TmdbDiscoverItem { Id = 77, MediaType = "tv", TitleMetadata = alias };
        typeof(SeerrDiscoveryService).GetMethod("ApplySharedCandidateMetadataAt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, config, null, DateTime.UtcNow]);
        var metadata = Assert.IsType<TitleMetadataSnapshot>(candidate.TitleMetadata);
        Assert.Contains("pirate", metadata.Keywords!.Value);
        Assert.Contains(16, candidate.GenreIds);
        Assert.Equal(77, metadata.TmdbId);
        Assert.Equal(22, metadata.TvdbId);
        Assert.Null(alias.Keywords);
        Assert.Equal(TraktScope, alias.ObservationScope);
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("tv")]
    public void CachedSharedCreditsProjectTheirActualPeopleAndAcquisitionTimeBeforeScoring(string mediaType)
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var config = Plugin.Instance!.Configuration;
        var acquired = DateTime.UtcNow.AddHours(-1);
        var metadata = TitleMetadataSnapshot.FromDetail(new SeerrMediaDetailResponse
        {
            Id = 101,
            Credits = new SeerrCredits
            {
                Cast = [new() { Id = 1, Name = "Cached actor", Order = 0 }],
                Crew = [new() { Id = 2, Name = "Cached writer", Job = "Writer" }]
            }
        }, mediaType, acquired);
        cache.Store(config, metadata);
        var candidate = new TmdbDiscoverItem { Id = 101, MediaType = mediaType, KnownPeople = ["stale actor"] };
        typeof(SeerrDiscoveryService).GetMethod("ApplySharedCandidateMetadataAt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, config, null, DateTime.UtcNow]);
        Assert.Equal(new[] { "Cached actor" }, candidate.KnownPeople);
        Assert.Equal(101, candidate.Credits!.TmdbId);
        Assert.Equal(mediaType, candidate.Credits.MediaType);
        Assert.Equal(acquired, candidate.Credits.Cast!.AcquiredAtUtc);
        Assert.Equal(acquired, candidate.Credits.Crew!.AcquiredAtUtc);
        Assert.Equal("Cached writer", Assert.Single(candidate.Credits.People(writers: true)).Name);
        Assert.Equal(metadata.Credits!.Cast, candidate.Credits.Cast);
        Assert.Null(metadata.ObservationScope);
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("unscoped", false)]
    [InlineData("expired", false)]
    [InlineData("withdrawn", false)]
    [InlineData("conflicting-id", false)]
    public void OnlyACurrentConfiguredCompatibleAliasCanAuthorizeSupplementalMetadata(string boundary, bool accepted)
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var config = Plugin.Instance!.Configuration;
        config.TraktSourcingEnabled = boundary != "withdrawn";
        config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "key" }];
        var acquired = DateTime.UtcNow.AddMinutes(-1);
        var supplemental = new TitleMetadataSnapshot { TvdbId = 22, MediaType = "tv", GenreIds = [16], Keywords = ["linked keyword"], FetchedAtUtc = acquired };
        Assert.NotNull(cache.StoreSupplemental(config, supplemental, new("sonarr", "https://sonarr.example.test", "key"), null));
        Assert.Null(cache.GetForLanguage(config, 77, "tv", 0, null, null));
        var alias = TraktMapper.Metadata(new TraktMediaItem { Ids = new() { Tmdb = 77, Tvdb = boundary == "conflicting-id" ? 23 : 22 } }, "tv", acquired) with
        {
            ObservationScope = boundary == "unscoped" ? null : TraktScope,
            FetchedAtUtc = boundary == "expired" ? acquired.AddDays(-31) : acquired
        };
        var candidate = new TmdbDiscoverItem { Id = 77, MediaType = "tv", TitleMetadata = alias };
        typeof(SeerrDiscoveryService).GetMethod("ApplySharedCandidateMetadataAt", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, config, null, DateTime.UtcNow]);
        Assert.Equal(accepted, candidate.GenreIds.Contains(16));
        if (accepted)
        {
            Assert.Equal("linked keyword", Assert.Single(candidate.KnownKeywords!));
            Assert.Equal(77, candidate.TitleMetadata!.TmdbId);
            Assert.Equal(22, candidate.TitleMetadata.TvdbId);
        }
        else
        {
            Assert.Null(candidate.KnownKeywords);
            Assert.Null(candidate.TitleMetadata?.Keywords);
        }

        Assert.Null(alias.Keywords);
        Assert.Equal(acquired, supplemental.FetchedAtUtc);
        Assert.Equal(new[] { "linked keyword" }, supplemental.Keywords!.Value);
    }

    [Theory]
    [InlineData("omitted", false)]
    [InlineData("clear", false)]
    [InlineData("expired", false)]
    [InlineData("omitted", true)]
    [InlineData("clear", true)]
    [InlineData("expired", true)]
    public void OmittedSeerrKeywordsUseCurrentIndependentEvidenceButAnExplicitClearRemainsAuthoritative(string field, bool detailPath)
    {
        var service = CreateService();
        var now = DateTime.UtcNow;
        var scope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, null);
        var independent = new TitleMetadataSnapshot { TmdbId = 101, Keywords = ["pirate"], Source = "trakt", ObservationScope = TraktScope, FetchedAtUtc = now.AddMinutes(-1) };
        var seerr = new TitleMetadataSnapshot
        {
            TmdbId = 101, GenreIds = [16], Source = "seerr", ObservationScope = scope, FetchedAtUtc = now.AddMinutes(-1),
            Keywords = field switch { "clear" => [], "expired" => ["expired Seerr term"], _ => null },
            FieldFetchedAtUtc = field == "expired" ? System.Collections.Immutable.ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.Keywords), now.AddDays(-31)) : null
        };
        var combined = TitleMetadataMerger.Combine([independent, seerr]);
        var candidate = new TmdbDiscoverItem { Id = 101, TitleMetadata = combined, KnownKeywords = ["expired Seerr term"] };
        if (detailPath)
        {
            var detail = new SeerrMediaDetailResponse { Id = 101, Genres = [new() { Id = 16, Name = "Animation" }], Keywords = field == "clear" ? [] : null };
            Assert.True((bool)typeof(SeerrDiscoveryService).GetMethod("ApplyDetail", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [candidate, detail, now, scope])!);
        }
        else
        {
            typeof(SeerrDiscoveryService).GetMethod("ApplyCachedSnapshotAt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [candidate, combined, now]);
        }

        Assert.Equal(field == "clear" ? [] : new[] { "pirate" }, candidate.KnownKeywords);
        Assert.Contains("pirate", candidate.TitleMetadata!.Keywords!.Value);
        Assert.DoesNotContain("expired Seerr term", candidate.KnownKeywords!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASharedKeywordClearReprojectsAnAlreadyEnrichedCandidateEvenWithoutIncomingGenres(bool keywordsOnly)
    {
        var acquired = DateTime.UtcNow.AddHours(-1);
        var scope = TitleMetadataCache.SeerrScope(Plugin.Instance!.Configuration, null);
        var previous = new TitleMetadataSnapshot { TmdbId = 101, GenreIds = [16], Keywords = ["anime", "pirate"], Source = "seerr", ObservationScope = scope, FetchedAtUtc = acquired };
        var candidate = new TmdbDiscoverItem { Id = 101, GenreIds = [16], KnownKeywords = ["anime", "pirate"], TitleMetadata = previous, MetadataFetchAttempted = true };
        var current = previous with { GenreIds = keywordsOnly ? null : [18], Keywords = [], FetchedAtUtc = acquired.AddMinutes(30) };
        typeof(SeerrDiscoveryService).GetMethod("ApplyCachedSnapshotAt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [candidate, current, DateTime.UtcNow]);
        Assert.Empty(candidate.KnownKeywords!);
        Assert.Empty(candidate.TitleMetadata!.Keywords!.Value);
        Assert.Equal(keywordsOnly ? new[] { 16 } : [18], candidate.GenreIds);
    }

    [Fact]
    public void ANewerSharedStoreWinnerProjectsItsGenresAndKeywordsBeforeFinalScoring()
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var config = Plugin.Instance!.Configuration;
        var acquired = DateTime.UtcNow.AddHours(-1);
        var scope = TitleMetadataCache.SeerrScope(config, null);
        var old = new TitleMetadataSnapshot { TmdbId = 101, GenreIds = [16], Keywords = ["anime"], Source = "seerr", ObservationScope = scope, FetchedAtUtc = acquired };
        cache.Store(config, old with { GenreIds = [28], Keywords = [], FetchedAtUtc = acquired.AddMinutes(30) });
        var candidate = new TmdbDiscoverItem { Id = 101, GenreIds = [16], KnownKeywords = ["anime"], TitleMetadata = old, SeerrTitleMetadata = old };
        typeof(SeerrDiscoveryService).GetMethod("CacheSharedTitleMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [new Uri("https://seerr.example.com/"), "seerr-key", null, candidate]);
        Assert.Equal(new[] { 28 }, candidate.GenreIds);
        Assert.Empty(candidate.KnownKeywords!);
        Assert.Empty(candidate.TitleMetadata!.Keywords!.Value);
        Assert.Equal(acquired.AddMinutes(30), candidate.SeerrTitleMetadata!.FetchedAtUtc);
    }

    [Fact]
    public async Task PublishingAnIsolatedSeerrObservationPreservesCandidateLocalMetadataWithoutCrossScopeLeakage()
    {
        var cache = new TitleMetadataCache();
        var service = CreateService(titleMetadataCache: cache);
        var acquired = DateTime.UtcNow.AddDays(-2);
        var candidate = new TmdbDiscoverItem
        {
            Id = 101, TitleMetadata = new TitleMetadataSnapshot { TmdbId = 101, OriginalLanguage = "ja", Overview = "external synopsis", Source = "trakt", ObservationScope = TraktScope, FetchedAtUtc = acquired }
        };
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new LifetimeContent("{\"id\":101,\"keywords\":[{\"id\":42,\"name\":\"pirate\"}]}") };
        using var client = new HttpClient(new MetadataHandler((request, token) => Task.FromResult(response)));
        var before = DateTime.UtcNow;
        Assert.True(await InvokeScoringStage<Task<bool>>("EnrichCandidateWithMetadataAsync", service, client, new Uri("https://seerr.example.com/"), "seerr-key", candidate, TestContext.Current.CancellationToken, false));
        Assert.InRange(candidate.SeerrTitleMetadata!.FetchedAtUtc, before, DateTime.UtcNow);
        Assert.True(Assert.IsType<LifetimeContent>(response.Content).Disposed);
        Assert.Equal("ja", candidate.TitleMetadata!.OriginalLanguage);
        Assert.Equal("external synopsis", candidate.TitleMetadata.Overview);
        Assert.Equal(acquired, candidate.TitleMetadata.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Overview)]);
        Assert.Equal("pirate", Assert.Single(candidate.TitleMetadata.Keywords!.Value));
        Assert.Null(candidate.SeerrTitleMetadata!.Overview);
        Assert.Null(candidate.SeerrTitleMetadata.OriginalLanguage);
        var stored = cache.Get(Plugin.Instance!.Configuration, 101, "movie")!;
        Assert.Null(stored.Overview);
        Assert.Null(stored.OriginalLanguage);
        Assert.Equal("seerr", stored.Source);
        Assert.Equal("pirate", Assert.Single(stored.Keywords!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestVerification_RejectsAChangedCountryDuringMappingOrFinalPolicyRead(bool changeDuringMapping)
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: 6);
        var configuration = new ServerConfiguration { MetadataCountryCode = "DE" };
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(manager => manager.Configuration).Returns(configuration);
        var policyReads = 0;
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns(() =>
        {
            if (++policyReads > 1 && !changeDuringMapping) configuration.MetadataCountryCode = "US";
            return (true, (int?)6);
        });
        _detailById[101] = """{"id":101,"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"0"}]}]}}""";
        var service = CreateService(serverConfiguration: server.Object, configureLocalization: mapper =>
            mapper.Setup(value => value.GetRatingScore("0", "DE")).Callback(() =>
            {
                if (changeDuringMapping) configuration.MetadataCountryCode = "US";
            }).Returns(new ParentalRatingScore(0, null)));
        Assert.Equal((false, false), await service.VerifyRequestForUserAsync(user, 101, "movie", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProviderGenreAliasRefreshRebuildsAudienceEligibilityBeforeFinalSelection()
    {
        var user = Guid.NewGuid();
        var alias = "animation alias " + Guid.NewGuid().ToString("N");
        var profile = new UserWatchProfile
        {
            UserId = user,
            WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Genres = [alias], Tags = ["shounen", "pirate"] }]
        };
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        var before = GenreNormalizer.CatalogVersion;
        _detailById[101] = $$"""{"id":101,"genres":[{"id":16,"name":"{{alias}}"}],"keywords":[{"name":"preschool"},{"name":"children's television"}]}""";
        var result = await CreateService().ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        Assert.Null(result);
        Assert.True(GenreNormalizer.CatalogVersion > before);
        var genres = PreferenceBuilder.BuildGenrePreferenceVector(profile);
        var baseline = SimilarityComputer.ComputeGenreSimilarity(["Animation"], genres);
        var expected = ContentFitProfile.Create(profile).AdjustGenreSimilarity(baseline, ["Animation"], ["preschool", "children's television"], null, genres);
        Assert.Equal(baseline * .3, expected, 12);
    }

    [Fact]
    public void LegacyCachedRatingWithoutCountryEvidence_FailsClosedForRestrictedUsers()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: 6);
        var cached = new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 1, CertificationScore = 0 }] };
        Assert.Empty(CreateService().FilterConsumedItems(user, cached).Recommendations);
    }

    [Fact]
    public void CountryPolicyChangeDuringCachedFiltering_FailsClosedForRestrictedUsers()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: 6);
        var server = new Mock<IServerConfigurationManager>();
        server.SetupSequence(manager => manager.Configuration).Returns(new ServerConfiguration { MetadataCountryCode = "DE" }).Returns(new ServerConfiguration { MetadataCountryCode = "US" });
        var service = CreateService(serverConfiguration: server.Object);
        var result = service.FilterConsumedItems(user, new DiscoveryResult
        {
            UserId = user,
            Recommendations = [new DiscoveryRecommendation { TmdbId = 101, CertificationScore = 6, CertificationPolicyCountry = "DE" }]
        });
        Assert.Empty(result.Recommendations);
    }

    [Theory]
    [InlineData("franchise", "reasonFranchiseNamed")]
    [InlineData("studio", "reasonStudioNamed")]
    [InlineData("tag", null)]
    [InlineData("person", "reasonPersonNamed")]
    public async Task PersonalMetadataWithoutGenres_UsesTheEnsembleRatherThanAColdStartPrior(string signal, string? reason)
    {
        var user = Guid.NewGuid();
        var row = new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true };
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [row] };
        if (signal == "franchise") { row.TmdbCollectionId = 123; }
        if (signal == "studio")
        {
            row.Studios = ["Studio A"];
            row.TitleMetadata = new TitleMetadataSnapshot
            {
                MediaType = "movie", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1),
                ProductionCompanies = [new("tmdb", "production-company", 1, "Studio A")]
            };
        }
        if (signal == "tag") { row.Tags = ["own tag"]; }
        if (signal == "person")
        {
            row.LastPlayedDate = DateTime.UtcNow.AddDays(-1);
            profile.PeopleProfile["Director A"] = 5;
            row.Credits = new CreditMetadataSnapshot
            {
                SourceItemId = row.ItemId,
                Cast = new CreditField { Complete = true, AcquiredAtUtc = DateTime.UtcNow.AddMinutes(-1), People = [] },
                Crew = new CreditField { Complete = true, AcquiredAtUtc = DateTime.UtcNow.AddMinutes(-1), People = [new() { Name = "Director A", Kind = Jellyfin.Data.Enums.PersonKind.Director }] }
            };
            for (var index = 0; index < 4; index++)
            {
                var id = Guid.NewGuid();
                profile.WatchedItems.Add(new WatchedItemInfo { ItemId = id, ItemType = "Movie", Played = true, LastPlayedDate = row.LastPlayedDate, Credits = row.Credits with { SourceItemId = id } });
            }
        }
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        _detailById[101] = """{"id":101,"collection":{"id":123,"name":"Actual saga"},"keywords":[{"name":"own tag"}],"productionCompanies":[{"id":1,"name":"Studio A"}],"credits":{"crew":[{"name":"Director A","job":"Director"}]}}""";
        var result = await CreateService().ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        var recommendation = Assert.Single(result!.Recommendations);
        Assert.True(recommendation.IsPersonalized);
        var features = recommendation.ScoringFeatures!;
        Assert.NotEqual(EngineConstants.ComputeColdStartPrior(features.CombinedCriticScore, features.RecencyScore, features.PopularityScore), recommendation.Score);
        if (reason is not null) Assert.Equal(reason, recommendation.ReasonKey);
        if (signal == "tag") Assert.Equal(1, features.TagSimilarity);
    }

    [Fact]
    public async Task ProviderLearnedAlias_RebuildsExposureAndEngagementBeforeFinalScoring()
    {
        var user = Guid.NewGuid();
        var alias = "Provider-only genre " + Guid.NewGuid().ToString("N");
        var profile = new UserWatchProfile { UserId = user, GenreDistribution = new Dictionary<string, int> { [alias] = 1, ["Science Fiction"] = 100 } };
        for (var i = 0; i < 101; i++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, Genres = [i == 0 ? alias : "Science Fiction"] });
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        _detailById[101] = $$"""{"id":101,"genres":[{"id":878,"name":"{{alias}}"}]}""";
        var before = PreferenceBuilder.BuildGenreExposureAnalysis(PreferenceBuilder.BuildGenrePreferenceVector(profile), profile);
        Assert.Contains(alias, before.UnderexposedGenres);
        var result = await CreateService().ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        var features = Assert.Single(result!.Recommendations).ScoringFeatures!;
        Assert.Equal(0, features.GenreUnderexposure);
        Assert.Equal(1, features.GenreDominanceRatio);
        Assert.Equal(0, features.GenreAffinityGap);
        Assert.Equal(1, features.GenreSimilarity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AvailableReplacementBeyondTheInitialBudget_IsNeverSelectedUnchecked(bool warmCache)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var candidates = Enumerable.Range(1000, 21).Select((id, rank) => RankedCandidate(id, rank)).ToList();
        foreach (var candidate in candidates) _detailById[candidate.TmdbId] = $$"""{"id":{{candidate.TmdbId}},"mediaInfo":{"status":5} }""";
        var service = CreateService();
        if (warmCache) Assert.Null(await service.ScoreExternalCandidatesAsync(user, candidates.Take(20).ToList(), TestContext.Current.CancellationToken));
        var calls = _detailCalls;
        Assert.Null(await service.ScoreExternalCandidatesAsync(user, candidates, TestContext.Current.CancellationToken));
        Assert.Equal(warmCache ? 1 : 21, _detailCalls - calls);
        Assert.Contains(1020, _detailRequestedIds);
    }

    [Fact]
    public async Task CachedRankedPool_DoesNotFetchUnneededLowerRankedTitles()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var candidates = Enumerable.Range(1000, 40).Select((id, rank) => RankedCandidate(id, rank)).ToList();
        var service = CreateService();
        Assert.Equal(20, (await service.ScoreExternalCandidatesAsync(user, candidates.Take(20).ToList(), TestContext.Current.CancellationToken))!.Recommendations.Count);
        var priorCalls = _detailCalls;

        var result = await service.ScoreExternalCandidatesAsync(user, candidates, TestContext.Current.CancellationToken);

        Assert.Equal(20, _detailCalls - priorCalls); // Fresh status for the selected pool, never lower-ranked extras.
        Assert.All(_detailRequestedIds, id => Assert.InRange(id, 1000, 1019));
        Assert.Equal(Enumerable.Range(1000, 20), result!.Recommendations.Select(item => item.TmdbId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CachedLowerRankedPool_InspectsTheHigherRankBeforeStoppingWithoutFetchingLaterExtras(bool higherRankSucceeds)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var candidates = Enumerable.Range(1000, 41).Select((id, rank) => RankedCandidate(id, rank)).ToList();
        var service = CreateService();
        var warm = await service.ScoreExternalCandidatesAsync(user, candidates.Skip(1).Take(20).ToList(), TestContext.Current.CancellationToken);
        Assert.Equal(Enumerable.Range(1001, 20), warm!.Recommendations.Select(item => item.TmdbId));
        var priorCalls = _detailCalls;
        if (!higherRankSucceeds) _detailById[1000] = "{}";

        var result = await service.ScoreExternalCandidatesAsync(user, candidates, TestContext.Current.CancellationToken);

        Assert.Equal(higherRankSucceeds ? 21 : 22, _detailCalls - priorCalls);
        Assert.All(_detailRequestedIds, id => Assert.InRange(id, 1000, 1020));
        Assert.Equal(Enumerable.Range(higherRankSucceeds ? 1000 : 1001, 20), result!.Recommendations.Select(item => item.TmdbId));
        Assert.All(result.Recommendations, item => Assert.True(item.AvailabilityVerified));
    }

    [Fact]
    public async Task FailedAvailabilityVerification_DoesNotOfferAnUncheckedTraktTitle()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        _detailStatus = HttpStatusCode.NotFound;
        Assert.Null(await CreateService().ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken));
        Assert.Equal(2, _detailCalls); // Optional metadata failure does not stand in for the independent status check.
    }

    [Fact]
    public async Task SlowUnrestrictedTraktDetails_UseOnlyTheSharedTop20Deadline()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        _detailDelay = TimeSpan.FromMinutes(1);
        var candidates = Enumerable.Range(1000, 40).Select((id, rank) => RankedCandidate(id, rank)).ToList();
        for (var i = 20; i < candidates.Count; i++) candidates[i].MediaType = "tv";
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var result = await CreateService().ScoreExternalCandidatesAsync(user, candidates, TestContext.Current.CancellationToken);
        timer.Stop();
        Assert.Null(result); // An expired optional budget cannot verify the availability of these titles.
        Assert.InRange(_maxConcurrentDelayedDetails, 1, 3);
        Assert.InRange(_detailCalls, 1, SeerrDiscoveryService.CreditsEnrichmentBudget + candidates.Count);
        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(SeerrDiscoveryService.OptionalMetadataBudgetMs - 1000), "Trakt's optional pass uses the complete shared budget.");
        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(SeerrDiscoveryService.OptionalMetadataBudgetMs + SeerrDiscoveryService.RequiredMetadataBudgetMs + 3000), "Optional and status deadlines cannot become an unbounded pre-enrichment pass.");
    }

    [Fact]
    public async Task SlowButSuccessfulDetailsHaveEnoughTimeForMultipleFinalStatusWaves()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        _detailDelay = TimeSpan.FromSeconds(7);
        var candidates = Enumerable.Range(1000, 4).Select((id, rank) => RankedCandidate(id, rank)).ToArray();
        var result = await CreateService().ScoreExternalCandidatesAsync(user, candidates, TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(4, result.Recommendations.Count);
        Assert.All(result.Recommendations, recommendation => Assert.True(recommendation.AvailabilityVerified));
        Assert.InRange(_maxConcurrentDelayedDetails, 1, 3);
        Assert.Equal(8, _detailCalls); // Four acquisitions plus four independent final status checks.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StatusBudgetGate_StopsExpiredOrCancelledReadsBeforeEnteringHttp(bool expired)
    {
        var service = CreateService();
        using var budget = new CancellationTokenSource();
        budget.CancelAfter(TimeSpan.FromMinutes(1));
        if (!expired) budget.Cancel();
        var deadline = Environment.TickCount64 + (expired ? -1 : 60_000);
        var gate = typeof(SeerrDiscoveryService).GetMethod("ThrowIfStatusBudgetExpired", BindingFlags.NonPublic | BindingFlags.Static)!;
        // Model a delayed CancelAfter callback deterministically, without sleeping or relaxing a gate.
        var rejected = Assert.Throws<TargetInvocationException>(() => gate.Invoke(null, [budget, deadline]));
        Assert.IsType<OperationCanceledException>(rejected.InnerException, exactMatch: false);
        Assert.True(budget.IsCancellationRequested);

        var handler = TestMockFactory.CreateHttpMessageHandler(HttpStatusCode.OK, """{"id":101,"mediaInfo":null}""");
        using var client = new System.Net.Http.HttpClient(handler.Object);
        var fetch = typeof(SeerrDiscoveryService).GetMethod("FetchTitleStatusAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var read = Assert.IsType<Task<SeerrTitleStatus>>(fetch.Invoke(service, [client, (new Uri("https://seerr.example.com/"), "test-key"), 101, "movie", null, TestContext.Current.CancellationToken, budget.Token]), exactMatch: false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<System.Net.Http.HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task SlowRestrictedTraktDetails_UseASeparateBoundedBudgetAndFailClosed()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: 6);
        _detailDelay = TimeSpan.FromMinutes(1);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var result = await CreateService().ScoreExternalCandidatesAsync(user, Enumerable.Range(1000, 40).Select((id, rank) => RankedCandidate(id, rank)).ToList(), TestContext.Current.CancellationToken);
        timer.Stop();
        Assert.Null(result);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(45), "Mandatory certifications need one bounded deadline, not forty individual timeouts.");
        Assert.InRange(_detailCalls, 1, 15);
    }

    [Fact]
    public async Task CompleteStandaloneMovie_WithOmittedCollection_PreservesKnownZeroFeatures()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        _detailById[101] = """{"id":101,"title":"Standalone movie","releaseDate":"2024-01-01","originalTitle":"Standalone movie","originalLanguage":"en","adult":false,"budget":0,"revenue":0,"runtime":90,"genres":[{"id":28,"name":"Action"}],"productionCompanies":[],"productionCountries":[],"spokenLanguages":[],"status":"Released","video":false,"voteCount":10,"voteAverage":8,"popularity":50,"credits":{"cast":[],"crew":[]},"releases":{"results":[]},"keywords":[],"externalIds":{}}""";
        var result = await CreateService().ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        var features = Assert.Single(result!.Recommendations).ScoringFeatures!;
        Assert.True(features.IsExternalFeatureKnown(FeatureIndex.FranchiseAffinity));
        Assert.True(features.IsExternalFeatureKnown(FeatureIndex.CollectionProgressionBoost));
        var means = Enumerable.Repeat(0.37, CandidateFeatures.FeatureCount).ToArray();
        Assert.Equal(0, features.ToModelVector(means)[(int)FeatureIndex.FranchiseAffinity]);
        Assert.Equal(0, features.ToModelVector(means)[(int)FeatureIndex.CollectionProgressionBoost]);
    }

    [Fact]
    public async Task CompleteProviderMetadata_ReachesSnapshotsWithoutDependingOnBoxsets()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow.AddDays(-1), Genres = ["Action"], TmdbCollectionId = 123, Tags = ["based on manga"], Studios = ["Studio A"] }] };
        profile.WatchedItems[0].TitleMetadata = new TitleMetadataSnapshot
        {
            MediaType = "movie", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1),
            ProductionCompanies = [new("tmdb", "production-company", 1, "Studio A")]
        };
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(profile);
        _detailById[101] = """{"id":101,"genres":[{"id":28,"name":"Action"}],"collection":{"id":123,"name":"Localized Collection"},"keywords":[{"id":210024,"name":"based on manga"}],"productionCompanies":[{"id":1,"name":"Studio A"}]}""";
        var configuration = new ServerConfiguration { MetadataCountryCode = "DE", PreferredMetadataLanguage = "de" };
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(manager => manager.Configuration).Returns(configuration);
        var result = await CreateService(serverConfiguration: server.Object).ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        var recommendation = Assert.Single(result!.Recommendations);
        Assert.Equal(123, recommendation.TmdbCollectionId);
        Assert.Equal(1, recommendation.ScoringFeatures!.FranchiseAffinity);
        Assert.Equal(1, recommendation.ScoringFeatures.TagSimilarity);
        Assert.True(recommendation.ScoringFeatures.StudioMatch);
        Assert.Equal(0, recommendation.ScoringFeatures.CollectionProgressionBoost);
        Assert.Equal("reasonFranchiseNamed", recommendation.ReasonKey);
        Assert.Equal("Localized Collection", recommendation.RelatedInfo);
        Assert.Equal(2, _detailCalls); // One scoring enrichment, one independent selected-title status read.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCollectionRoster_PreservesUnknownProgressInsteadOfAnObservedZero(bool absent)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        _history.Object.GetUserWatchProfile(user)!.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Action"] });
        _detailById[101] = """{"id":101,"collection":{"id":123,"name":"Collection"}}""";
        var service = CreateService();
        var roster = _libraryManager.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.BoxSet))));
        if (absent) roster.Returns((IReadOnlyList<BaseItem>)null!);
        else roster.Throws(new InvalidOperationException("roster unavailable"));
        var result = await service.ScoreExternalCandidatesAsync(user, [Candidate(101)], TestContext.Current.CancellationToken);
        var features = Assert.Single(result!.Recommendations).ScoringFeatures!;
        Assert.False(features.IsExternalFeatureKnown(FeatureIndex.CollectionProgressionBoost));
        _libraryManager.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.BoxSet))), Times.Once);
    }

    [Fact]
    public async Task ProviderDetails_AreReusedButExpiredEntriesAndCredentialsAreIsolated()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        _detailById[101] = CertifiedDetail(101, 6);
        var service = CreateService();
        Assert.NotNull(await service.ScoreExternalCandidatesAsync(user, [Candidate(101)], CancellationToken.None));
        var cache = (System.Collections.IDictionary)typeof(SeerrDiscoveryService).GetField("_metadataCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        var entry = cache.Values.Cast<object>().Single();
        Assert.NotNull(await service.ScoreExternalCandidatesAsync(user, [Candidate(101)], CancellationToken.None));
        Assert.Equal(3, _detailCalls); // Metadata was reused; status was read freshly in both generations.
        Assert.Same(entry, cache.Values.Cast<object>().Single());
        entry.GetType().GetProperty("ExpiresAtUtc")!.SetValue(entry, DateTime.UtcNow.AddMinutes(-1));
        Assert.NotNull(await service.ScoreExternalCandidatesAsync(user, [Candidate(101)], CancellationToken.None));
        Assert.Equal(5, _detailCalls);
        Assert.NotSame(entry, cache.Values.Cast<object>().Single());
        Plugin.Instance!.Configuration.SeerrApiKey = "another-key";
        Assert.NotNull(await service.ScoreExternalCandidatesAsync(user, [Candidate(101)], CancellationToken.None));
        Assert.Equal(7, _detailCalls);
        Plugin.Instance.Configuration.SeerrUrl = "https://another-seerr.example.com";
        Assert.NotNull(await service.ScoreExternalCandidatesAsync(user, [Candidate(101)], CancellationToken.None));
        Assert.Equal(9, _detailCalls);
        Assert.Equal(3, cache.Count);
    }

    [Fact]
    public async Task RequestVerification_HonorsCancellationEvenForUnrestrictedAccounts()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => CreateService().VerifyRequestForUserAsync(user, 101, "movie", cancelled.Token));
        Assert.Equal(0, _detailCalls);
    }

    [Theory]
    [InlineData(0, "movie")]
    [InlineData(101, "music")]
    public async Task RequestVerification_InvalidIdentifiersNeverReachProvider(int id, string mediaType)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        Assert.Equal((false, false), await CreateService().VerifyRequestForUserAsync(user, id, mediaType, CancellationToken.None));
        Assert.Equal(0, _detailCalls);
    }

    [Fact]
    public async Task RequestVerification_DisabledDuringFetchIsDeniedAndPolicyRelaxationIsRespected()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 6);
        var available = true;
        var maximum = (int?)6;
        _history.Setup(history => history.GetUserParentalPolicy(user)).Returns(() => (available, maximum));
        _detailById[101] = CertifiedDetail(101, 6);
        var service = CreateService();
        _onDetailFetch = () => available = false;
        Assert.Equal((false, true), await service.VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
        available = true;
        _onDetailFetch = () => maximum = null;
        Assert.Equal((true, true), await service.VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
    }

    [Fact]
    public async Task RequestVerification_InvalidConfigurationAndUnavailablePolicyFailClosed()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 6);
        var service = CreateService();
        Plugin.Instance!.Configuration.SeerrUrl = "not-an-http-url";
        Assert.Equal((false, false), await service.VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
        _history.Setup(history => history.GetUserParentalPolicy(user)).Throws(new InvalidOperationException("policy unavailable"));
        Assert.Equal((false, true), await service.VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
        Assert.Equal(0, _detailCalls);
    }

    [Fact]
    public async Task RequestVerification_MissingPluginConfigurationIsUnverified()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, 6);
        var service = CreateService();
        ControllerTestFactory.TeardownPluginInstance();
        Assert.Equal((false, false), await service.VerifyRequestForUserAsync(user, 101, "movie", CancellationToken.None));
        Assert.Equal(0, _detailCalls);
    }

    [Fact]
    public async Task ProviderDetails_CacheRemainsBoundedAndRefreshingExistingKeyDoesNotEvictAnother()
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: 6);
        var candidates = Enumerable.Range(1, 520).Select(Candidate).ToArray();
        foreach (var candidate in candidates) _detailById[candidate.TmdbId] = CertifiedDetail(candidate.TmdbId, 6);
        var service = CreateService();
        Assert.NotNull(await service.ScoreExternalCandidatesAsync(user, candidates, CancellationToken.None));
        var cache = (System.Collections.IDictionary)typeof(SeerrDiscoveryService).GetField("_metadataCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        Assert.Equal(512, cache.Count);
        SetupProfile(user, 6);
        Assert.Equal((true, true), await service.VerifyRequestForUserAsync(user, 520, "movie", CancellationToken.None));
        Assert.Equal(512, cache.Count);
    }

    [Fact]
    public async Task ReturnsNull_WhenCandidatesEmpty()
    {
        var result = await CreateService().ScoreExternalCandidatesAsync(Guid.NewGuid(), [], CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public async Task ReturnsNull_WhenSeerrNotConfigured()
    {
        Plugin.Instance!.Configuration.SeerrApiKey = string.Empty;
        var result = await CreateService().ScoreExternalCandidatesAsync(Guid.NewGuid(), [Candidate(1)], CancellationToken.None);
        Assert.Null(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalDiscoveryWithoutSeerrUsesAvailableEvidenceButNeverBypassesRequiredCertifications(bool restricted)
    {
        var user = Guid.NewGuid();
        SetupProfile(user, maxParentalRating: restricted ? 6 : null);
        Plugin.Instance!.Configuration.SeerrUrl = string.Empty;
        Plugin.Instance.Configuration.SeerrApiKey = string.Empty;
        var service = CreateService();
        var result = await service.ScoreExternalCandidatesAsync(user, [Candidate(101), Candidate(102)], TestContext.Current.CancellationToken);
        Assert.Equal(0, _detailCalls);
        if (restricted)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.NotNull(result);
            Assert.Equal(new[] { 101, 102 }, result.Recommendations.Select(item => item.TmdbId));
            Assert.All(result.Recommendations, item =>
            {
                Assert.False(item.AvailabilityVerified);
                Assert.Equal(41, item.ScoringFeatures!.ToVector().Length);
                Assert.Equal(CandidateFeatures.CurrentFeatureDerivationVersion, item.ScoringFeatures.FeatureDerivationVersion);
            });
        }
    }

    [Fact]
    public async Task SharedMetadataFetchKeepsOneAcquisitionAndSurvivesAnIndividualWaitersCancellation()
    {
        var service = CreateService();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = new HttpClient(new MetadataHandler(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":77,\"genres\":[{\"id\":28,\"name\":\"Action\"}],\"keywords\":[]}") };
        }));
        var method = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<bool> Enrich(TmdbDiscoverItem candidate, CancellationToken token) => Assert.IsType<Task<bool>>(method.Invoke(service, [client, new Uri("https://seerr.example.com"), "seerr-key", candidate, token, false]), exactMatch: false);
        var first = new TmdbDiscoverItem { Id = 77, MediaType = "movie" };
        var initial = Enrich(first, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var second = Enrich(new TmdbDiscoverItem { Id = 77, MediaType = "movie" }, cancelled.Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(1, calls);
        release.TrySetResult();
        Assert.True(await initial);
        var third = new TmdbDiscoverItem { Id = 77, MediaType = "movie" };
        Assert.True(await Enrich(third, TestContext.Current.CancellationToken));
        Assert.Equal(first.SeerrTitleMetadata!.FetchedAtUtc, third.SeerrTitleMetadata!.FetchedAtUtc);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void RawMetadataCacheIsByteBoundedAsWellAsEntryBounded()
    {
        var service = CreateService();
        var cache = typeof(SeerrDiscoveryService).GetMethod("CacheValidatedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var id = 1; id <= 100; id++) cache.Invoke(service, ["key-" + id, new SeerrMediaDetailResponse { Id = id, Overview = new string('x', 100 * 1024) }, DateTime.UtcNow, null]);
        var state = service.CaptureMetadataStatistics();
        Assert.InRange(state.CachedBytes, 1, 8 * 1024 * 1024);
        Assert.InRange(state.CachedDetails, 1, 99);
        var oversized = Assert.Throws<TargetInvocationException>(() => cache.Invoke(service, ["oversized", new SeerrMediaDetailResponse { Id = 101, Overview = new string('x', 300 * 1024) }, DateTime.UtcNow, null]));
        Assert.IsType<Jellyfin.Plugin.JellyfinHelper.Services.Common.ResponseTooLargeException>(oversized.InnerException);
    }

    [Fact]
    public async Task CompletedAndCachedDetailsRemainUsableUnderPressureWhileOnlyANewAcquisitionDefers()
    {
        var pressured = false;
        _resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 2_147_483_648, 8));
        var service = CreateService();
        using var client = new HttpClient(new MetadataHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":77,\"keywords\":[]}") })));
        var method = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<bool> Enrich(TmdbDiscoverItem candidate) => Assert.IsType<Task<bool>>(method.Invoke(service, [client, new Uri("https://seerr.example.com"), "seerr-key", candidate, TestContext.Current.CancellationToken, false]), exactMatch: false);
        var first = new TmdbDiscoverItem { Id = 77, MediaType = "movie" };
        Assert.True(await Enrich(first).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var at = first.TitleMetadata!.FetchedAtUtc;
        pressured = true;
        Assert.True(await Enrich(first).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var cached = new TmdbDiscoverItem { Id = 77, MediaType = "movie" };
        Assert.True(await Enrich(cached).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(at, cached.TitleMetadata!.FetchedAtUtc);
        Assert.False(await Enrich(new TmdbDiscoverItem { Id = 78, MediaType = "movie" }).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(1, service.CaptureMetadataStatistics().CachedDetails);
        Assert.Equal(0, service.CaptureMetadataStatistics().ActiveFlights);
        Assert.Equal(1, _resources.Deferrals);
    }

    [Fact]
    public async Task AQueuedDetailRechecksPressureWithoutAbortingTheAlreadyStartedAcquisitions()
    {
        var pressured = false;
        _resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 2_147_483_648, 8));
        var service = CreateService();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = new HttpClient(new MetadataHandler(async (request, token) =>
        {
            if (Interlocked.Increment(ref calls) == 3) started.TrySetResult();
            await release.Task.WaitAsync(token);
            var id = request.RequestUri!.Segments[^1];
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":" + id + "}") };
        }));
        var method = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tasks = Enumerable.Range(1, 4).Select(id => Assert.IsType<Task<bool>>(method.Invoke(service, [client, new Uri("https://seerr.example.com"), "seerr-key", new TmdbDiscoverItem { Id = id, MediaType = "movie" }, TestContext.Current.CancellationToken, false]), exactMatch: false)).ToArray();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            pressured = true;
            release.TrySetResult();
            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.All(results.Take(3), completed => Assert.True(completed));
            Assert.False(results[3]);
            Assert.Equal(3, calls);
            Assert.Equal(1, _resources.Deferrals);
            Assert.Equal(0, service.CaptureMetadataStatistics().ActiveFlights);
            Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task PressureRisingDuringOptionalEnrichmentCannotAbortUnrestrictedScoring()
    {
        var owner = Guid.NewGuid();
        SetupProfile(owner, maxParentalRating: null);
        var pressured = false;
        _resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 2_147_483_648, 8));
        _onDetailFetch = () => pressured = true;
        var service = CreateService();
        var result = await service.ScoreExternalCandidatesAsync(owner, [Candidate(101), Candidate(102), Candidate(103)], TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(pressured);
        // One optional acquisition can be followed by up to three independent
        // mandatory status checks; pressure must not suppress those safeguards.
        Assert.InRange(_detailCalls, 1, 4);
        Assert.True(_resources.Deferrals > 0);
        Assert.NotNull(result);
        Assert.Equal(3, result.Recommendations.Count);
        Assert.All(result.Recommendations, item => Assert.NotNull(item.ScoringFeatures));
    }

    [Fact]
    [Trait("Category", "Security")]
    public async Task RestrictedFixturesWithoutCertificatesCannotInventAnAllowedRating()
    {
        var owner = Guid.NewGuid();
        SetupProfile(owner, maxParentalRating: 6);
        var result = await CreateService().ScoreExternalCandidatesAsync(owner,
            [Candidate(101), Candidate(102), Candidate(103)], TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(result is null || result.Recommendations.Count == 0);
    }

    [Fact]
    [Trait("Category", "Security")]
    public async Task ALocalRequiredMetadataDeferralCannotPublishOnlyTheCandidateWhoseCertificateWasAlreadyFetched()
    {
        var owner = Guid.NewGuid();
        SetupProfile(owner, maxParentalRating: 6);
        _detailById[101] = """{"id":101,"genres":[{"id":28}],"releases":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"6"}]}]}}""";
        var pressured = false;
        _resources = new ResourceBudget(() => new ResourceUsage(pressured ? 99 : 0, 100, 0, 2147483648, 8));
        _onDetailFetch = () => pressured = true;
        var service = CreateService();
        await Assert.ThrowsAsync<ProviderDeferredException>(() => service.ScoreExternalCandidatesAsync(owner,
            [Candidate(101), Candidate(102), Candidate(103)], TestContext.Current.CancellationToken)).ConfigureAwait(true);
        Assert.True(pressured);
        Assert.True(_resources.Deferrals > 0);
        Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
    }

    [Fact]
    public async Task AValidatedDetailAboveTheCacheEntryLimitStillSuppliesItsFullEvidenceAndCertification()
    {
        _detailById[101] = "{\"id\":101,\"overview\":\"" + new string('x', 300 * 1024) + "\",\"releases\":{\"results\":[{\"iso_3166_1\":\"DE\",\"release_dates\":[{\"certification\":\"6\"}]}]}}";
        var service = CreateService();
        using var client = new HttpClient(new MetadataHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_detailById[101]) })));
        var method = typeof(SeerrDiscoveryService).GetMethod("EnrichCandidateWithMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var candidate = new TmdbDiscoverItem { Id = 101, MediaType = "movie" };
        Assert.True(await Assert.IsType<Task<bool>>(method.Invoke(service, [client, new Uri("https://seerr.example.com"), "seerr-key", candidate, TestContext.Current.CancellationToken, false]), exactMatch: false).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(300 * 1024, candidate.Overview!.Length);
        Assert.Equal(6, candidate.CertificationScore);
        Assert.Equal(0, service.CaptureMetadataStatistics().CachedDetails);
        Assert.Equal(0, service.CaptureMetadataStatistics().FailedFetches);
    }

    [Fact]
    public async Task ReturnsNull_WhenUserHasNoProfile()
    {
        var userId = Guid.NewGuid();
        _history.Setup(h => h.GetUserWatchProfile(userId)).Returns((UserWatchProfile?)null);
        var result = await CreateService().ScoreExternalCandidatesAsync(userId, [Candidate(1)], CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public async Task ScoresAndKeepsFeatureReason_ForScorableCandidates()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [Candidate(101), Candidate(102), Candidate(103)],
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(userId, result!.UserId);
        Assert.NotEmpty(result.Recommendations);

        // The external path no longer overwrites the reason with a generic source key: each card keeps the
        // feature reason DetermineReason computed (a real "reason*" key), so the UI can explain the fit.
        Assert.All(result.Recommendations, r =>
        {
            Assert.False(string.IsNullOrEmpty(r.ReasonKey));
            Assert.StartsWith("reason", r.ReasonKey, StringComparison.Ordinal);
            Assert.NotEqual("reasonTrakt", r.ReasonKey);
        });
    }

    [Fact]
    public async Task SurvivingCandidate_AppearsInResult()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [Candidate(101)],
            CancellationToken.None);

        // With the default empty feedback store the single scorable candidate survives filtering.
        Assert.NotNull(result);
        Assert.Contains(result!.Recommendations, r => r.TmdbId == 101);
    }

    [Fact]
    public async Task UnknownCertification_DroppedForRestrictedProfileEvenWhenGenresAreKnown()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId, maxParentalRating: 90);
        ReturnsDetail(101, "[{\"id\":27,\"name\":\"Horror\"}]");

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [Candidate(101)],
            CancellationToken.None);

        // A genre label cannot prove age suitability without a recognized certification.
        Assert.Null(result);
    }

    [Fact]
    public async Task EmptyAfterFilter_LogsStageCountsForDiagnosis()
    {
        // When every candidate is filtered out, a stage-count line records how many were mapped and how large the
        // exclusion set was, so an ownership collapse (the virtual-stub-library bug) is distinguishable from an
        // empty input or a parental drop.
        var userId = Guid.NewGuid();
        SetupProfile(userId, maxParentalRating: 90);
        ReturnsDetail(101, "[{\"id\":27,\"name\":\"Horror\"}]");

        var service = CreateService();
        var result = await service.ScoreExternalCandidatesAsync(userId, [Candidate(101)], CancellationToken.None);

        Assert.Null(result);
        _lastPluginLog!.Verify(
            l => l.LogDebug(
                It.IsAny<string>(),
                It.Is<string>(m => m.Contains("after filter", StringComparison.Ordinal) && m.Contains("exclusions=", StringComparison.Ordinal)),
                It.IsAny<ILogger>()),
            Times.Once);
    }

    [Fact]
    public async Task VirtualStubInLibrary_DoesNotExcludeCandidate()
    {
        // The regression at the heart of the fix: a virtual stub library entry carries a real TMDb id but no
        // owned file, so it must NOT exclude the matching discovery candidate. Candidate 101 survives.
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]");
        var service = CreateService();
        // Set the library AFTER CreateService, whose own GetItemList setup returns an empty list.
        _libraryManager.Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns([LibraryMovie(tmdbId: 101, path: null)]); // null path => virtual stub

        var result = await service.ScoreExternalCandidatesAsync(userId, [Candidate(101)], CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(result!.Recommendations, r => r.TmdbId == 101);
    }

    [Fact]
    public async Task RealItemInLibrary_ExcludesCandidate()
    {
        // Counter-proof that the filter is not a blanket pass-through: a real owned file with the same TMDb id
        // must still exclude the candidate, so discovery never offers a title the user already has.
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]");
        var service = CreateService();
        _libraryManager.Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns([LibraryMovie(tmdbId: 101, path: OperatingSystem.IsWindows() ? @"D:\media\real.mkv" : "/media/real.mkv")]);

        var result = await service.ScoreExternalCandidatesAsync(userId, [Candidate(101)], CancellationToken.None);

        // The only candidate is owned, so nothing survives the exclusion.
        Assert.Null(result);
    }

    [Fact]
    public async Task PhysicalStubUnderPluginsPath_DoesNotExcludeCandidate()
    {
        // JellyNext writes a real file with a TMDb id under <data>/plugins/..., not a path-less virtual entry.
        // Such a stub must not exclude the matching candidate, while a real library under <data> still would.
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]");
        var service = CreateService();
        // Build the stub path from the same plugins root the detector uses (Path.Join keeps it OS-correct).
        var stubPath = Path.Join("/data", "plugins", "Jellyfin.Plugin.JellyNext", "jellynext-virtual", "abc", "4875-B-.mp4");
        _libraryManager.Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns([LibraryMovie(tmdbId: 101, path: stubPath)]);

        var result = await service.ScoreExternalCandidatesAsync(userId, [Candidate(101)], CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(result!.Recommendations, r => r.TmdbId == 101);
    }

    [Fact]
    public async Task NoGenrePreferences_UsesMetadataOnlyColdStartWithoutInventingPersonalAffinity()
    {
        // Trakt recommendations/trending already supply the candidates; a new user still receives them.
        var userId = Guid.NewGuid();
        _history.Setup(h => h.GetUserWatchProfile(userId)).Returns(new UserWatchProfile
        {
            UserId = userId,
            UserName = "nogenres",
            GenreDistribution = new Dictionary<string, int>(),
        });
        _history.Setup(h => h.GetSeriesEpisodeCounts()).Returns(new Dictionary<Guid, int>());

        var service = CreateService();
        var result = await service.ScoreExternalCandidatesAsync(userId, [Candidate(101)], CancellationToken.None);

        Assert.NotNull(result);
        var recommendation = Assert.Single(result.Recommendations);
        var features = Assert.IsType<CandidateFeatures>(recommendation.ScoringFeatures);
        Assert.Equal(0.0, features.GenreSimilarity);
        Assert.False(features.HasUserInteraction);
        Assert.Equal(EngineConstants.ComputeColdStartPrior(features.CombinedCriticScore, features.RecencyScore, features.PopularityScore), recommendation.Score);
        Assert.DoesNotContain(recommendation.ReasonKey, new[] { "reasonGenre", "reasonPersonNamed" });
        _lastPluginLog!.Verify(
            l => l.LogDebug(
                It.IsAny<string>(),
                It.Is<string>(m => m.Contains("cold-start", StringComparison.Ordinal)),
                It.IsAny<ILogger>()),
            Times.Once);
    }

    private static Movie LibraryMovie(int tmdbId, string? path) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Lib " + tmdbId,
        Path = path,
        ProviderIds = new Dictionary<string, string>
        {
            ["Tmdb"] = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        },
    };

    [Fact]
    public async Task UnenrichedCandidate_DroppedForRestricted_KeptForUnrestricted()
    {
        // No detail fixture registered: the enrichment 404s for both users.
        var teenId = Guid.NewGuid();
        SetupProfile(teenId, maxParentalRating: 90);
        var teenResult = await CreateService().ScoreExternalCandidatesAsync(
            teenId,
            [Candidate(101)],
            CancellationToken.None);

        // Fail closed: unavailable provider details cannot establish a safe certification.
        Assert.Null(teenResult);

        var openId = Guid.NewGuid();
        SetupProfile(openId);
        var openResult = await CreateService().ScoreExternalCandidatesAsync(
            openId,
            [Candidate(101)],
            CancellationToken.None);

        Assert.NotNull(openResult);
        Assert.Contains(openResult!.Recommendations, r => r.TmdbId == 101);
    }

    [Fact]
    public async Task Enrichment_FillsPosterKeepsTraktRatingAndAppliesAvailability()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]", posterPath: "/enriched.jpg", mediaStatus: null);

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [
                new ExternalDiscoveryCandidate
                {
                    TmdbId = 101,
                    MediaType = "movie",
                    Title = "Movie 101",
                    Year = 2020,
                    VoteAverage = 8.5,
                    PosterPath = null,
                }
            ],
            CancellationToken.None);

        Assert.NotNull(result);
        var rec = Assert.Single(result!.Recommendations);
        Assert.Equal("/enriched.jpg", rec.PosterPath);
        Assert.Equal(8.5, rec.TmdbRating);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateStatusPoster_FillsMissingImageAfterOptionalFailureOrCachedAbsence(bool optionalFailure)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        var candidate = RankedCandidate(101, 0);
        candidate.PosterPath = null;
        _detailById[101] = """{"id":101}""";
        var baseline = Assert.Single((await service.ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken))!.Recommendations);
        var before = _detailCalls;
        if (optionalFailure) service = CreateService();
        _onDetailFetch = () =>
        {
            _detailFailure = optionalFailure && _detailCalls == before + 1 ? new TaskCanceledException("optional detail timed out") : null;
            _detailById[101] = """{"id":101,"posterPath":"/late.jpg","genres":[{"id":16,"name":"Animation"}],"voteAverage":1,"productionCompanies":[{"id":1,"name":"Late studio"}]}""";
        };

        var result = Assert.Single((await service.ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken))!.Recommendations);

        Assert.Equal("/late.jpg", result.PosterPath);
        Assert.Equal(optionalFailure ? 2 : 1, _detailCalls - before);
        Assert.Equal(baseline.Score, result.Score);
        Assert.Equal(baseline.ScoringFeatures!.ToVector(), result.ScoringFeatures!.ToVector());
        if (!optionalFailure) Assert.Equal(baseline.TitleMetadata, result.TitleMetadata);
        Assert.DoesNotContain("Animation", result.Genres);
        Assert.Equal(baseline.CertificationScore, result.CertificationScore);
        Assert.Equal(baseline.SourceRank, result.SourceRank);
        Assert.Null(candidate.PosterPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmPosterHydration_UsesCachedDetailsOrValidatedLookupWithoutPredictionDrift(bool cachedDetails)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        var candidate = RankedCandidate(101, 0);
        candidate.PosterPath = null;
        _detailById[101] = cachedDetails ? """{"id":101,"posterPath":"/recovered.jpg"}""" : """{"id":101}""";
        var prediction = (await service.ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken))!;
        prediction.Recommendations[0].PosterPath = null;
        var before = _detailCalls;
        _detailById[101] = """{"id":101,"posterPath":"/recovered.jpg","genres":[{"id":16,"name":"Animation"}],"voteAverage":1}""";

        var recovered = await service.HydratePosterPathsAsync(user, prediction, TestContext.Current.CancellationToken);

        Assert.Equal("/recovered.jpg", recovered.Recommendations[0].PosterPath);
        Assert.Equal(cachedDetails ? 0 : 1, _detailCalls - before);
        Assert.Null(prediction.Recommendations[0].PosterPath);
        Assert.Equal(prediction.GeneratedAt, recovered.GeneratedAt);
        Assert.Equal(prediction.Recommendations[0].Score, recovered.Recommendations[0].Score);
        Assert.Equal(prediction.Recommendations[0].ScoringFeatures!.ToVector(), recovered.Recommendations[0].ScoringFeatures!.ToVector());
        Assert.Equal(prediction.Recommendations[0].TitleMetadata, recovered.Recommendations[0].TitleMetadata);
        Assert.Equal(prediction.Recommendations[0].CertificationScore, recovered.Recommendations[0].CertificationScore);
        Assert.Equal(prediction.Recommendations[0].SourceRank, recovered.Recommendations[0].SourceRank);
    }

    [Theory]
    [InlineData(false, "de")]
    [InlineData(true, "de")]
    [InlineData(false, "pt-BR")]
    [InlineData(false, null)]
    public async Task PosterHydrationUsesTheSamePreferredLanguageForCachedAndLiveImages(bool cachedDetails, string? language)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var configuration = new ServerConfiguration { PreferredMetadataLanguage = language ?? string.Empty };
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(value => value.Configuration).Returns(configuration);
        var service = CreateService(serverConfiguration: server.Object);
        _detailById[101] = """{"id":101,"posterPath":"/localized.jpg"}""";
        if (cachedDetails) await service.ScoreExternalCandidatesAsync(user, [RankedCandidate(101, 0)], TestContext.Current.CancellationToken);
        _detailRequestedQueries.Clear();
        var prediction = new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 101, MediaType = "movie", Score = .7 }] };
        var hydrated = await service.HydratePosterPathsAsync(user, prediction, TestContext.Current.CancellationToken);
        Assert.Equal("/localized.jpg", hydrated.Recommendations[0].PosterPath);
        Assert.Null(prediction.Recommendations[0].PosterPath);
        if (cachedDetails) Assert.Empty(_detailRequestedQueries);
        else Assert.Equal(language is null ? string.Empty : "?language=" + Uri.EscapeDataString(language), Assert.Single(_detailRequestedQueries));
    }

    [Fact]
    public async Task PosterHydrationCannotReuseDetailsFetchedUnderAnotherTlsPolicy()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        _detailById[101] = """{"id":101,"posterPath":"/old.jpg"}""";
        await service.ScoreExternalCandidatesAsync(user, [RankedCandidate(101, 0)], TestContext.Current.CancellationToken);
        var before = _detailCalls;
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = true;
        _detailById[101] = """{"id":101,"posterPath":"/current.jpg"}""";
        var prediction = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 101, MediaType = "movie", Score = .7 }] };
        var result = await service.HydratePosterPathsAsync(user, prediction, TestContext.Current.CancellationToken);
        Assert.Equal(before + 1, _detailCalls);
        Assert.Equal("/current.jpg", result.Recommendations[0].PosterPath);
        Assert.Null(prediction.Recommendations[0].PosterPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCapturedPosterPolicyMismatchMakesNoProviderRequest(bool expectedSkip)
    {
        var user = Guid.NewGuid();
        var service = CreateService();
        Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = !expectedSkip;
        var prediction = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 101, MediaType = "movie", Score = .7 }] };
        var result = await service.HydratePosterPathsAsync(user, prediction, expectedSkip, TestContext.Current.CancellationToken);
        Assert.Equal(0, _detailCalls);
        Assert.Null(result.Recommendations[0].PosterPath);
        Assert.Equal(.7, result.Recommendations[0].Score);
        Assert.NotSame(prediction, result);
    }

    [Fact]
    public async Task CachedOriginalRequestedStatusCannotLoseItsRequestEvidenceThroughDetailProjection()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        _detailById[101] = """{"id":101,"posterPath":"/requested.jpg","mediaInfo":{"tmdbId":101,"mediaType":"movie","status":1,"requests":[{"status":1,"is4k":false}]}}""";
        await service.ScoreExternalCandidatesAsync(user, [RankedCandidate(101, 0)], TestContext.Current.CancellationToken);
        var before = _detailCalls;
        var prediction = new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 101, MediaType = "movie", Score = .7 }] };
        var result = await service.HydratePosterPathsAsync(user, prediction, TestContext.Current.CancellationToken);
        Assert.Null(result.Recommendations[0].PosterPath);
        Assert.Equal(before, _detailCalls);
        Assert.Equal(.7, result.Recommendations[0].Score);
    }

    [Theory]
    [InlineData("tmdbId", "999")]
    [InlineData("mediaType", "\"tv\"")]
    public async Task CachedOriginalNestedIdentityMismatchCannotBecomeAVerifiedPoster(string property, string value)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        _detailById[101] = "{\"id\":101,\"posterPath\":\"/wrong.jpg\",\"mediaInfo\":{\"status\":1,\"" + property + "\":" + value + "}}";
        await service.ScoreExternalCandidatesAsync(user, [RankedCandidate(101, 0)], TestContext.Current.CancellationToken);
        var before = _detailCalls;
        var prediction = new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 101, MediaType = "movie", Score = .7 }] };
        var result = await service.HydratePosterPathsAsync(user, prediction, TestContext.Current.CancellationToken);
        Assert.Null(result.Recommendations[0].PosterPath);
        Assert.Equal(before + 1, _detailCalls);
        Assert.Equal(.7, result.Recommendations[0].Score);
    }

    [Fact]
    public async Task PosterHydrationRejectsNullPredictionBeforeReadingConfiguration()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => CreateService().HydratePosterPathsAsync(Guid.NewGuid(), null!, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PosterHydrationPropagatesCallerCancellationButNotOptionalProviderCancellation(bool callerCancelled)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _detailById[101] = """{"id":101,"posterPath":"/image.jpg"}""";
        if (callerCancelled) _onDetailFetch = caller.Cancel;
        else _detailFailure = new OperationCanceledException("Optional provider timeout");
        var prediction = new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 101, MediaType = "movie", Score = .7 }] };
        if (callerCancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.HydratePosterPathsAsync(user, prediction, caller.Token));
        }
        else
        {
            var recovered = await service.HydratePosterPathsAsync(user, prediction, caller.Token);
            Assert.Null(recovered.Recommendations[0].PosterPath);
            Assert.Equal(.7, recovered.Recommendations[0].Score);
        }

        Assert.Equal(1, _detailCalls);
        Assert.Null(prediction.Recommendations[0].PosterPath);
    }

    [Theory]
    [InlineData("unconfigured")]
    [InlineData("existing")]
    [InlineData("failure")]
    [InlineData("identity")]
    [InlineData("configuration-changed")]
    [InlineData("tls-changed")]
    public async Task WarmPosterHydration_PreservesUsableCacheOnMissingOrUntrustedImages(string boundary)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        var prediction = new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 101, Score = 0.7, PosterPath = boundary == "existing" ? "/original.jpg" : null }] };
        _detailById[101] = boundary == "identity" ? """{"id":102,"posterPath":"/image.jpg"}""" : """{"id":101,"posterPath":"/image.jpg"}""";
        if (boundary == "unconfigured") Plugin.Instance!.Configuration.SeerrUrl = string.Empty;
        if (boundary == "failure") _detailStatus = HttpStatusCode.ServiceUnavailable;
        if (boundary == "configuration-changed") _onDetailFetch = () => Plugin.Instance!.Configuration.SeerrUrl = "https://changed.example.com";
        if (boundary == "tls-changed") _onDetailFetch = () => Plugin.Instance!.Configuration.SeerrSkipCertificateValidation = true;

        var recovered = await service.HydratePosterPathsAsync(user, prediction, TestContext.Current.CancellationToken);

        var expectedDetailCalls = boundary is "existing" or "unconfigured" ? 0 : 1;
        Assert.Equal(expectedDetailCalls, _detailCalls);
        Assert.Equal(prediction.Recommendations[0].PosterPath, recovered.Recommendations[0].PosterPath);
        Assert.Equal(0.7, recovered.Recommendations[0].Score);
        Assert.Equal(prediction.GeneratedAt, recovered.GeneratedAt);
    }

    [Fact]
    public async Task WarmPosterHydration_IsBoundedToVisibleBackfillAfterCurrentOwnPoolExclusions()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var service = CreateService();
        Assert.True(_lastCache!.Save([new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 1000 }] }]));
        var prediction = new DiscoveryResult
        {
            UserId = user,
            Recommendations = Enumerable.Range(1000, 20).Select(id => new DiscoveryRecommendation { TmdbId = id, Score = 0.7 }).ToList()
        };
        foreach (var item in prediction.Recommendations) _detailById[item.TmdbId] = $$"""{"id":{{item.TmdbId}},"posterPath":"/image.jpg"}""";

        var recovered = await service.HydratePosterPathsAsync(user, prediction, TestContext.Current.CancellationToken);

        Assert.Equal(SeerrDiscoveryService.MaxVisiblePerUser, _detailCalls);
        Assert.DoesNotContain(1000, _detailRequestedIds);
        Assert.All(recovered.Recommendations.Skip(1).Take(SeerrDiscoveryService.MaxVisiblePerUser), item => Assert.Equal("/image.jpg", item.PosterPath));
        Assert.All(recovered.Recommendations.Skip(SeerrDiscoveryService.MaxVisiblePerUser + 1), item => Assert.Null(item.PosterPath));
        Assert.All(prediction.Recommendations, item => Assert.Null(item.PosterPath));
        Assert.Equal(prediction.Recommendations.Select(item => item.TmdbId), recovered.Recommendations.Select(item => item.TmdbId));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("/original.jpg", "/original.jpg")]
    public async Task LateStatusPoster_PreservesExistingImageAndAllowsMissingImage(string? existing, string? expected)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var candidate = RankedCandidate(101, 0);
        candidate.PosterPath = existing;
        _detailById[101] = """{"id":101}""";
        _onDetailFetch = () =>
        {
            if (_detailCalls == 2 && existing is not null) _detailById[101] = """{"id":101,"posterPath":"/replacement.jpg"}""";
        };

        var result = Assert.Single((await CreateService().ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken))!.Recommendations);

        Assert.Equal(expected, result.PosterPath);
        Assert.True(result.AvailabilityVerified);
        Assert.Equal(2, _detailCalls);
    }

    [Fact]
    public async Task Enrichment_ReplacesSourceOverviewWithSeerrOverview()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        // Seerr returns the synopsis in its configured locale; the candidate carries the source's own-language text.
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]", overview: "Deutsche Beschreibung");

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [
                new ExternalDiscoveryCandidate
                {
                    TmdbId = 101,
                    MediaType = "movie",
                    Title = "Movie 101",
                    Year = 2020,
                    VoteAverage = 8.5,
                    GenreIds = [28],
                    Overview = "English overview from Trakt",
                }
            ],
            CancellationToken.None);

        Assert.NotNull(result);
        var rec = Assert.Single(result!.Recommendations);
        Assert.Equal("Deutsche Beschreibung", rec.Overview);
    }

    [Fact]
    public async Task Enrichment_KeepsSourceOverview_WhenSeerrOverviewMissing()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        // Detail carries genres (so the item is enrichable and survives) but no overview field at all.
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]");

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [
                new ExternalDiscoveryCandidate
                {
                    TmdbId = 101,
                    MediaType = "movie",
                    Title = "Movie 101",
                    Year = 2020,
                    VoteAverage = 8.5,
                    GenreIds = [28],
                    Overview = "English overview from Trakt",
                }
            ],
            CancellationToken.None);

        Assert.NotNull(result);
        var rec = Assert.Single(result!.Recommendations);
        // A blank Seerr overview must never wipe a card: the source text is the fallback.
        Assert.Equal("English overview from Trakt", rec.Overview);
    }

    [Fact]
    public async Task Enrichment_KeepsSourceOverview_WhenSeerrOverviewBlank()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        // An all-whitespace Seerr overview is treated as absent, same as a missing field.
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]", overview: "   ");

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [
                new ExternalDiscoveryCandidate
                {
                    TmdbId = 101,
                    MediaType = "movie",
                    Title = "Movie 101",
                    Year = 2020,
                    VoteAverage = 8.5,
                    GenreIds = [28],
                    Overview = "English overview from Trakt",
                }
            ],
            CancellationToken.None);

        Assert.NotNull(result);
        var rec = Assert.Single(result!.Recommendations);
        Assert.Equal("English overview from Trakt", rec.Overview);
    }

    [Fact]
    public async Task AvailableTitle_DroppedEvenWhenEnriched()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]", mediaStatus: 5);

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [Candidate(101)],
            CancellationToken.None);

        // Seerr reports the title as available in the library: no duplicate request is offered.
        Assert.Null(result);
    }

    [Fact]
    public async Task AdultFlag_LatchedFromDetail_ExcludesForTeen()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId, maxParentalRating: 90);
        ReturnsDetail(101, "[{\"id\":28,\"name\":\"Action\"}]", adult: true);

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [Candidate(101)],
            CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task SecondScoring_ReusesArrOwnershipButRechecksCurrentLibraryIdentities()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);
        Plugin.Instance!.Configuration.RadarrInstances = [new Jellyfin.Plugin.JellyfinHelper.Configuration.ArrInstanceConfig { Url = "https://radarr.example.test", ApiKey = "test" }];
        Mock<IArrIntegrationService>? arr = null;
        var service = CreateService(options: new(ConfigureArr: mock =>
        {
            arr = mock;
            mock.Setup(value => value.GetRadarrMoviesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        }));

        await service.ScoreExternalCandidatesAsync(userId, [Candidate(101)], CancellationToken.None);
        await service.ScoreExternalCandidatesAsync(userId, [Candidate(101)], CancellationToken.None);

        // Only ARR ownership is cached. Each pass resolves current physical aliases.
        arr!.Verify(value => value.GetRadarrMoviesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _libraryManager.Verify(lm => lm.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Movie) && query.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Series))), Times.Exactly(2));
    }

    [Fact]
    public async Task SourceOnlyGenreIsSharedByActualScoringDisplayAndReasonSelection()
    {
        var user = Guid.NewGuid();
        _history.Setup(history => history.GetUserWatchProfile(user)).Returns(new UserWatchProfile { UserId = user, WatchedItems = [new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, Genres = ["Animation"] }] });
        var service = CreateService();
        var result = await service.ScoreExternalCandidatesAsync(user, [new ExternalDiscoveryCandidate { TmdbId = 101, MediaType = "movie", SourceGenres = ["Animation"], VoteAverage = 7.5, Title = "Source only" }], TestContext.Current.CancellationToken);
        var item = Assert.Single(result!.Recommendations);
        Assert.Equal("reasonGenre", item.ReasonKey);
        Assert.Equal("Animation", item.RelatedInfo);
        Assert.Contains("Animation", item.Genres);
        Assert.True(item.ScoringFeatures!.GenreSimilarity > .7);
    }

    [Fact]
    public async Task SupplementalAliasMetadataReachesAnAnchoredTraktCandidateEvenWhenSeerrOmitsTheAlias()
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var config = Plugin.Instance!.Configuration;
        config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "key" }];
        config.TraktSourcingEnabled = true;
        var metadata = new TitleMetadataCache();
        metadata.StoreSupplemental(config, new TitleMetadataSnapshot { TvdbId = 456, MediaType = "tv", AnimeHint = true, FetchedAtUtc = DateTime.UtcNow }, new("sonarr", "https://sonarr.example.test", "key"), null);
        var candidate = Assert.Single(TraktMapper.MapMediaItems([new TraktMediaItem { Ids = new() { Tmdb = 123, Tvdb = 456 }, Title = "Anchored", Rating = 7.5, Genres = ["animation"] }], "tv", out var dropped));
        Assert.Equal(0, dropped);
        var original = candidate.TitleMetadata;
        var result = await CreateService(titleMetadataCache: metadata).ScoreExternalCandidatesAsync(user, [candidate], TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(result!.Recommendations).TitleMetadata!.AnimeHint);
        Assert.Same(original, candidate.TitleMetadata);
        Assert.Null(original!.AnimeHint);
    }

    [Fact]
    public void LateOlderDetailResponseCannotOverwriteANewerCachedSynopsis()
    {
        var service = CreateService();
        var cache = typeof(SeerrDiscoveryService).GetMethod("CacheValidatedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var read = typeof(SeerrDiscoveryService).GetMethod("CachedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var now = DateTime.UtcNow;
        cache.Invoke(service, ["same-key", new SeerrMediaDetailResponse { Id = 100, Overview = "new" }, now, null]);
        cache.Invoke(service, ["same-key", new SeerrMediaDetailResponse { Id = 100, Overview = "old" }, now.AddMinutes(-1), null]);
        var entry = read.Invoke(service, ["same-key"])!;
        var detail = (SeerrMediaDetailResponse)entry.GetType().GetProperty("Detail")!.GetValue(entry)!;
        Assert.Equal("new", detail.Overview);
        cache.Invoke(service, ["same-key", new SeerrMediaDetailResponse { Id = 100, Overview = "newer" }, now.AddSeconds(1), null]);
        entry = read.Invoke(service, ["same-key"])!;
        Assert.Equal("newer", ((SeerrMediaDetailResponse)entry!.GetType().GetProperty("Detail")!.GetValue(entry)!).Overview);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedDeliveryDropsNewlyOwnedMediaUsingCurrentTypedAliasesAndNeverTreatsStubsAsOwned(bool aliasOnly)
    {
        var user = Guid.NewGuid();
        SetupProfile(user);
        var titleCache = new TitleMetadataCache();
        titleCache.Store(Plugin.Instance!.Configuration, new TitleMetadataSnapshot { TmdbId = 700, TvdbId = 800, MediaType = "tv", FetchedAtUtc = DateTime.UtcNow });
        var owned = new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Path = "/media/admin-excluded/owned", ProviderIds = aliasOnly ? new() { ["Tvdb"] = "800" } : new() { ["Tmdb"] = "700" } };
        var stub = new Movie { Id = Guid.NewGuid(), Path = "/data/plugins/JellyNext/stub.mkv", IsVirtualItem = true, ProviderIds = new() { ["Tmdb"] = "700" } };
        var acquired = false;
        var service = CreateService(titleMetadataCache: titleCache);
        _libraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => acquired ? [owned, stub] : []);
        var saved = new DiscoveryResult { UserId = user, GeneratedAt = DateTime.UtcNow.AddDays(-1), Recommendations = [new() { TmdbId = 700, MediaType = "tv" }, new() { TmdbId = 700, MediaType = "movie" }, new() { TmdbId = 701, MediaType = "tv" }] };
        Assert.Equal(3, service.FilterConsumedItems(user, saved).Recommendations.Count);
        acquired = true;
        var delivered = service.FilterConsumedItems(user, saved);
        Assert.DoesNotContain(delivered.Recommendations, row => row.TmdbId == 700 && row.MediaType == "tv");
        Assert.Contains(delivered.Recommendations, row => row.TmdbId == 700 && row.MediaType == "movie");
        Assert.Contains(delivered.Recommendations, row => row.TmdbId == 701);
        Assert.Equal(3, saved.Recommendations.Count);
        Assert.Equal(saved.GeneratedAt, delivered.GeneratedAt);
        Assert.Equal(0, _detailCalls);
        _libraryManager.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.HasAnyProviderIds != null && query.HasAnyProviderIds.ContainsKey("Tmdb")
            && (!aliasOnly || (query.HasAnyProviderIds.ContainsKey("Tvdb") && query.HasAnyProviderIds["Tvdb"].Contains("800"))))), Times.AtLeastOnce);
    }

    [Fact]
    public void AConfirmedRequestLeavesCachedDiscoveryWhileItsFeedbackReceiptIsStillPending()
    {
        var user = Guid.NewGuid();
        var service = CreateService(configureFeedback: store => store.Setup(value => value.GetPendingRequestedItems(user)).Returns(new HashSet<(int, string)> { (700, "tv") }));
        var saved = new DiscoveryResult { UserId = user, Recommendations = [new() { TmdbId = 700, MediaType = "tv" }, new() { TmdbId = 700, MediaType = "movie" }] };
        var delivered = service.FilterConsumedItems(user, saved);
        Assert.Equal("movie", Assert.Single(delivered.Recommendations).MediaType);
        Assert.Equal(2, saved.Recommendations.Count);
        Assert.Equal(0, _detailCalls);
    }

    // A candidate carrying an explicit source rank, for the rank-ordering tests.
    private static ExternalDiscoveryCandidate RankedCandidate(int tmdbId, int sourceRank, double voteAverage = 7.5, int year = 2020) => new()
    {
        TmdbId = tmdbId,
        MediaType = "movie",
        Title = "Movie " + tmdbId,
        Year = year,
        VoteAverage = voteAverage,
        Popularity = 50,
        GenreIds = [28],
        PosterPath = "/p" + tmdbId + ".jpg",
        SourceRank = sourceRank,
    };

    [Fact]
    public async Task PreservesSourceRankOrder_RegardlessOfScore()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);

        // Feed candidates whose source rank is the REVERSE of their natural TMDb-id order, so a plain
        // insertion order cannot accidentally satisfy the assertion. The result must follow SourceRank.
        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [RankedCandidate(301, sourceRank: 2), RankedCandidate(302, sourceRank: 0), RankedCandidate(303, sourceRank: 1)],
            CancellationToken.None);

        Assert.NotNull(result);
        var ids = result.Recommendations.Select(r => r.TmdbId).ToList();
        Assert.Equal([302, 303, 301], ids);
        // The rank is carried onto the recommendation so the ordering is auditable, not incidental.
        Assert.Equal([0, 1, 2], result.Recommendations.Select(r => r.SourceRank).ToList());
    }

    [Fact]
    public async Task KeepsLowScoreHighRankItem_NotTruncatedByScore()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);

        // The top-ranked item deliberately mismatches the user's Action/Drama taste (a genre the profile does
        // not favor) so it scores low. Rank-based ordering must still surface it first, proving the score-based
        // Take() does not drop it.
        var lowScoreTopRank = new ExternalDiscoveryCandidate
        {
            TmdbId = 401,
            MediaType = "movie",
            Title = "Niche 401",
            Year = 2019,
            VoteAverage = 6.1,
            GenreIds = [99], // Documentary - not in the user's genre profile
            SourceRank = 0,
        };

        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [RankedCandidate(402, sourceRank: 1), lowScoreTopRank],
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(401, result!.Recommendations[0].TmdbId);
    }

    [Fact]
    public async Task RelaxesQualityFloors_KeepsLowRatedAndOldTitles()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);

        // A 3.0-rated 1975 title would be dropped on the local path (min vote 5.0 and the year floor). The
        // external path relaxes both, so Trakt's deliberate pick survives.
        var result = await CreateService().ScoreExternalCandidatesAsync(
            userId,
            [RankedCandidate(501, sourceRank: 0, voteAverage: 3.0, year: 1975)],
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(result.Recommendations, r => r.TmdbId == 501);
    }

    [Fact]
    public async Task ExcludesTitlesAlreadyInOwnRecommendations()
    {
        var userId = Guid.NewGuid();
        SetupProfile(userId);

        var service = CreateService();

        // Seed the user's own cached local discovery with tmdb 601, then feed Trakt both 601 and 602.
        // 601 must be dropped as a duplicate of what the "For you" tab already shows; 602 survives.
        Assert.True(await _lastCache!.SaveAsync([new DiscoveryResult
        {
            UserId = userId,
            UserName = "tester",
            Recommendations = [Rec(601)],
        }], TestContext.Current.CancellationToken));

        var result = await service.ScoreExternalCandidatesAsync(
            userId,
            [RankedCandidate(601, sourceRank: 0), RankedCandidate(602, sourceRank: 1)],
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.DoesNotContain(result.Recommendations, r => r.TmdbId == 601);
        Assert.Contains(result.Recommendations, r => r.TmdbId == 602);
    }

    private static DiscoveryRecommendation Rec(int tmdbId, string mediaType = "movie", bool requested = false) => new()
    {
        TmdbId = tmdbId,
        MediaType = mediaType,
        Title = "Title " + tmdbId,
        AlreadyRequested = requested,
    };

    [Fact]
    public void FilterConsumedItems_RemovesDismissedAndRequested()
    {
        var userId = Guid.NewGuid();
        var input = new DiscoveryResult
        {
            UserId = userId,
            Recommendations = [Rec(1), Rec(2), Rec(3)],
        };
        var service = CreateService(f =>
        {
            f.Setup(s => s.GetDismissedItems(userId)).Returns(new HashSet<(int, string)> { (1, "movie") });
            f.Setup(s => s.GetRequestedItems(userId)).Returns(new HashSet<(int, string)> { (2, "movie") });
        });

        var result = service.FilterConsumedItems(userId, input);

        var remaining = Assert.Single(result.Recommendations);
        Assert.Equal(3, remaining.TmdbId);
        // The input is never mutated: caches holding it stay intact.
        Assert.Equal(3, input.Recommendations.Count);
    }

    [Fact]
    public void FilterConsumedItems_ExcludesAlreadyRequestedAndNormalizesType()
    {
        var userId = Guid.NewGuid();
        var input = new DiscoveryResult
        {
            UserId = userId,
            Recommendations = [Rec(1, requested: true), Rec(2, " Movie ")],
        };
        var service = CreateService(f =>
        {
            f.Setup(s => s.GetDismissedItems(userId)).Returns(new HashSet<(int, string)> { (2, "movie") });
            f.Setup(s => s.GetRequestedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
        });

        var result = service.FilterConsumedItems(userId, input);

        Assert.Empty(result.Recommendations);
    }

    [Fact]
    public void FilterConsumedItems_PreservesIdentity()
    {
        var userId = Guid.NewGuid();
        var generatedAt = new DateTime(2030, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var input = new DiscoveryResult
        {
            UserId = userId,
            UserName = "alice",
            Recommendations = [Rec(1)],
            GeneratedAt = generatedAt,
        };
        var service = CreateService(f =>
        {
            f.Setup(s => s.GetDismissedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
            f.Setup(s => s.GetRequestedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
        });

        var result = service.FilterConsumedItems(userId, input);

        Assert.Equal(userId, result.UserId);
        Assert.Equal("alice", result.UserName);
        Assert.Equal(generatedAt, result.GeneratedAt);
    }

    [Fact]
    public void FilterConsumedItems_ServesUnfiltered_WhenStoreFails()
    {
        var userId = Guid.NewGuid();
        var input = new DiscoveryResult
        {
            UserId = userId,
            Recommendations = [Rec(1), Rec(2)],
        };
        var service = CreateService(f =>
        {
            f.Setup(s => s.GetDismissedItems(It.IsAny<Guid>())).Throws(new InvalidOperationException("store down"));
        });

        var result = service.FilterConsumedItems(userId, input);

        Assert.Equal(2, result.Recommendations.Count);
    }

    private sealed record ServiceOptions(Action<Mock<IArrIntegrationService>>? ConfigureArr = null, IPerUserEnsembleRegistry? ScoringRegistry = null, MetadataCoverage? Coverage = null, IHttpClientFactory? HttpFactory = null);

    private sealed class MetadataHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class LifetimeContent(string body) : StringContent(body)
    {
        internal bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ResponseOwner : IDisposable
    {
        private readonly List<HttpResponseMessage> _responses = [];

        internal HttpResponseMessage Own(HttpResponseMessage response)
        {
            lock (_responses)
            {
                _responses.Add(response);
            }

            return response;
        }

        public void Dispose()
        {
            foreach (var response in _responses)
            {
                response.Dispose();
            }

            GC.SuppressFinalize(this);
        }
    }
}
