using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>Impressions require authenticated ownership, actual server delivery, bounded payloads and durable storage.</summary>
[Collection("ConfigOverride")]
public sealed class UserDiscoveryImpressionTests : IDisposable
{
    private readonly string _cachePath = Path.GetTempFileName();
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly Mock<IDiscoveryFeedbackStore> _feedback = new();
    private readonly Mock<ISeerrDiscoveryService> _discovery = new();
    private readonly PluginConfiguration _configuration = new() { DiscoveryUserAccessEnabled = true, RecommendationsTaskMode = TaskMode.Activate };
    private readonly DiscoveryCacheService _cache;

    public UserDiscoveryImpressionTests()
    {
        ControllerTestFactory.InitializePluginInstance();
        ControllerTestFactory.ResetPluginConfiguration();
        Plugin.Instance!.Configuration.DiscoveryUserAccessEnabled = true;
        _cache = new DiscoveryCacheService(Mock.Of<IPluginLogService>(), NullLogger<DiscoveryCacheService>.Instance, filePath: _cachePath);
        _discovery.SetupGet(service => service.MaxVisiblePerUser).Returns(10);
        _discovery.Setup(service => service.FilterConsumedItems(It.IsAny<Guid>(), It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) => result);
        _discovery.Setup(service => service.ReconcileRequestedItemsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        _feedback.Setup(store => store.GetDismissedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
        _feedback.Setup(store => store.GetRequestedItems(It.IsAny<Guid>())).Returns(new HashSet<(int, string)>());
    }

    public void Dispose()
    {
        _cache.Dispose();
        _memory.Dispose();
        File.Delete(_cachePath);
        ControllerTestFactory.ResetPluginConfiguration();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredOwnFilteringKeepsTheCompletePoolWithoutAReceiptAndRecoveryDeliversTheOriginalGeneration(bool nullFilter)
    {
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        var pool = new DiscoveryResult
        {
            UserId = user, GeneratedAt = generation,
            Recommendations = Enumerable.Range(1, 20).Select(id => new DiscoveryRecommendation
            {
                TmdbId = id, MediaType = "movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .3 }
            }).ToList()
        };
        Assert.True(await _cache.SaveAsync([pool], TestContext.Current.CancellationToken));
        var withheld = true;
        var filterCalls = 0;
        _discovery.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) =>
        {
            Assert.Equal(20, result.Recommendations.Count);
            Assert.Equal(generation, result.GeneratedAt);
            filterCalls++;
            if (!withheld)
            {
                return result;
            }

            return nullFilter && filterCalls > 1 ? null! : new DiscoveryResult { UserId = user, GeneratedAt = result.GeneratedAt, RefreshDeferred = true };
        });
        var controller = Controller(user);
        var first = await controller.GetMyDiscoveryResults(CancellationToken.None);
        var deferred = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(first.Result).Value);
        Assert.Empty(deferred.Recommendations);
        Assert.True(deferred.RefreshDeferred);
        Assert.Null(deferred.DeliveryId);
        Assert.Null(deferred.DeliveryExpiresAtUtc);
        Assert.Equal(generation, deferred.GeneratedAt);
        var keys = Enumerable.Range(1, 20).Select(id => $"movie-{id}").ToArray();
        Assert.Equal(keys, deferred.OwnPoolItemKeys);
        Assert.Equal(2, filterCalls);
        Assert.IsType<BadRequestObjectResult>(controller.RecordImpressions(Payload(1, deferred.DeliveryId)));
        withheld = false;
        var recovered = await Deliver(controller);
        Assert.False(recovered.RefreshDeferred);
        Assert.Equal(generation, recovered.GeneratedAt);
        Assert.Equal(keys, recovered.OwnPoolItemKeys);
        Assert.Equal(10, recovered.Recommendations.Count);
        Assert.True(recovered.DeliveryExpiresAtUtc > DateTime.UtcNow);
        Assert.IsType<NoContentResult>(controller.RecordImpressions(Payload(1, recovered.DeliveryId)));
        _feedback.Verify(store => store.RecordImpressions(user, It.Is<IReadOnlyList<DiscoveryRecommendation>>(items => items.Count == 1 && items[0].ScoringFeatures != null), generation), Times.Once);
        var cached = Assert.Single(await _cache.LoadAsync(CancellationToken.None));
        Assert.Equal(generation, cached.GeneratedAt);
        Assert.Equal(20, cached.Recommendations.Count);
        Assert.All(cached.Recommendations, item => Assert.NotNull(item.ScoringFeatures));
        Assert.False(cached.RefreshDeferred);
        Assert.Null(cached.DeliveryId);
        Assert.Null(cached.DeliveryExpiresAtUtc);
        Assert.Null(cached.OwnPoolItemKeys);
        Assert.Equal(20, pool.Recommendations.Count);
        Assert.False(pool.RefreshDeferred);
        Assert.Equal(3, filterCalls);
    }

    [Fact]
    public async Task GenuineOwnEmptyFilteringDoesNotInventDeferralOrChangePoolMembership()
    {
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        var pool = new DiscoveryResult { UserId = user, GeneratedAt = generation, Recommendations = [new() { TmdbId = 1, MediaType = "movie", AlreadyRequested = true }] };
        Assert.True(await _cache.SaveAsync([pool], TestContext.Current.CancellationToken));
        var response = await Deliver(Controller(user));
        Assert.Empty(response.Recommendations);
        Assert.False(response.RefreshDeferred);
        Assert.Equal(generation, response.GeneratedAt);
        Assert.Equal(new[] { "movie-1" }, response.OwnPoolItemKeys);
        Assert.True(response.DeliveryExpiresAtUtc > DateTime.UtcNow);
        Assert.IsType<BadRequestObjectResult>(Controller(user).RecordImpressions(Payload(1, response.DeliveryId)));
        var cached = Assert.Single(await _cache.LoadAsync(CancellationToken.None));
        Assert.Single(cached.Recommendations);
        Assert.Equal(generation, cached.GeneratedAt);
        Assert.False(cached.RefreshDeferred);
        Assert.Null(cached.DeliveryId);
        _discovery.Verify(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnCoherenceRetryRevalidatesTheOriginalPoolAndHonorsTheCurrentRestriction(bool restrictionExcludesAll)
    {
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        var pool = new DiscoveryResult
        {
            UserId = user, GeneratedAt = generation,
            Recommendations = Enumerable.Range(1, 20).Select(id => new DiscoveryRecommendation
            {
                TmdbId = id, MediaType = "movie", ScoringFeatures = new CandidateFeatures { GenreSimilarity = .3 }
            }).ToList()
        };
        Assert.True(await _cache.SaveAsync([pool], TestContext.Current.CancellationToken));
        DiscoveryResult? original = null;
        var calls = 0;
        _discovery.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) =>
        {
            if (++calls == 1)
            {
                original = result;
                return new DiscoveryResult { UserId = user, GeneratedAt = result.GeneratedAt, RefreshDeferred = true };
            }
            Assert.Same(original, result);
            Assert.Equal(20, result.Recommendations.Count);
            Assert.False(result.RefreshDeferred);
            return new DiscoveryResult { UserId = user, GeneratedAt = result.GeneratedAt,
                Recommendations = restrictionExcludesAll ? [] : result.Recommendations.ToList() };
        });
        var controller = Controller(user);
        var delivered = await Deliver(controller);
        Assert.Equal(2, calls);
        Assert.False(delivered.RefreshDeferred);
        Assert.Equal(generation, delivered.GeneratedAt);
        Assert.Equal(Enumerable.Range(1, 20).Select(id => $"movie-{id}"), delivered.OwnPoolItemKeys);
        Assert.Equal(restrictionExcludesAll ? 0 : 10, delivered.Recommendations.Count);
        Assert.True(delivered.DeliveryExpiresAtUtc > DateTime.UtcNow);
        if (restrictionExcludesAll) Assert.IsType<BadRequestObjectResult>(controller.RecordImpressions(Payload(1, delivered.DeliveryId)));
        else Assert.IsType<NoContentResult>(controller.RecordImpressions(Payload(1, delivered.DeliveryId)));
        var cached = Assert.Single(await _cache.LoadAsync(CancellationToken.None));
        Assert.Equal(20, cached.Recommendations.Count);
        Assert.Equal(generation, cached.GeneratedAt);
        Assert.False(cached.RefreshDeferred);
        Assert.Null(cached.DeliveryId);
        Assert.Null(cached.OwnPoolItemKeys);
        _discovery.Verify(service => service.ReconcileRequestedItemsAsync(user, It.IsAny<CancellationToken>()), Times.Once);
        _discovery.Verify(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData("already-deferred")]
    [InlineData("genuine-empty")]
    [InlineData("null")]
    [InlineData("empty-pool")]
    public async Task OwnCoherenceRetryDoesNotRepeatWithoutANewExplicitHoldOfANonemptyOriginalPool(string boundary)
    {
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        var pool = new DiscoveryResult { UserId = user, GeneratedAt = generation, RefreshDeferred = boundary == "already-deferred",
            Recommendations = boundary == "empty-pool" ? [] : Enumerable.Range(1, 20).Select(id => new DiscoveryRecommendation { TmdbId = id, MediaType = "movie" }).ToList() };
        Assert.True(await _cache.SaveAsync([pool], TestContext.Current.CancellationToken));
        _discovery.Setup(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>())).Returns((Guid _, DiscoveryResult result) =>
            boundary == "null" ? null! : new DiscoveryResult { UserId = user, GeneratedAt = result.GeneratedAt, RefreshDeferred = boundary != "genuine-empty" });
        var action = await Controller(user).GetMyDiscoveryResults(CancellationToken.None);
        var delivered = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(action.Result).Value);
        Assert.Empty(delivered.Recommendations);
        Assert.Equal(boundary != "genuine-empty", delivered.RefreshDeferred);
        Assert.Equal(generation, delivered.GeneratedAt);
        Assert.Equal(pool.Recommendations.Select(item => $"movie-{item.TmdbId}"), delivered.OwnPoolItemKeys);
        if (delivered.RefreshDeferred)
        {
            Assert.Null(delivered.DeliveryId);
            Assert.Null(delivered.DeliveryExpiresAtUtc);
        }
        else
        {
            Assert.NotNull(delivered.DeliveryId);
        }

        _discovery.Verify(service => service.FilterConsumedItems(user, It.IsAny<DiscoveryResult>()), Times.Once);
        var cached = Assert.Single(await _cache.LoadAsync(CancellationToken.None));
        Assert.Equal(pool.Recommendations.Count, cached.Recommendations.Count);
        Assert.Equal(pool.RefreshDeferred, cached.RefreshDeferred);
        Assert.Equal(generation, cached.GeneratedAt);
    }

    [Fact]
    public async Task Impressions_UseServerFeaturesAndAuthenticatedUserAfterDelivery()
    {
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        Assert.True(_cache.Save([new DiscoveryResult { UserId = user, GeneratedAt = generation, Recommendations = [new DiscoveryRecommendation { TmdbId = 1, MediaType = "movie", PredictionOrigin = PredictionOrigin.TraktPersonal, ScoringFeatures = new CandidateFeatures { GenreSimilarity = 0.3 } }] }]));
        var controller = Controller(user);
        var response = await Deliver(controller);
        Assert.IsType<NoContentResult>(controller.RecordImpressions(Payload(1, response.DeliveryId)));

        _feedback.Verify(store => store.RecordImpressions(user,
            It.Is<IReadOnlyList<DiscoveryRecommendation>>(items => items.Count == 1 && items[0].TmdbId == 1 && items[0].PredictionOrigin == PredictionOrigin.TraktPersonal && BitConverter.DoubleToInt64Bits(items[0].ScoringFeatures!.GenreSimilarity) == BitConverter.DoubleToInt64Bits(0.3)), generation), Times.Once);
    }

    [Fact]
    public async Task Delivery_RedactsFeaturePayloadWithoutRemovingPersistedServerEvidence()
    {
        var user = Guid.NewGuid();
        var delivered = await SaveAndDeliver(user, DateTime.UtcNow, 0.3);
        Assert.Null(delivered.Recommendations.Single().ScoringFeatures);
        var wire = JsonSerializer.Serialize(delivered);
        Assert.DoesNotContain(nameof(CandidateFeatures.CollaborativeScore), wire);
        Assert.DoesNotContain(nameof(CandidateFeatures.GenreSimilarity), wire);
        var cached = Assert.Single(await _cache.LoadAsync(CancellationToken.None));
        Assert.NotNull(cached.Recommendations.Single().ScoringFeatures);
        Assert.IsType<NoContentResult>(Controller(user).RecordImpressions(Payload(1, delivered.DeliveryId)));
        _feedback.Verify(store => store.RecordImpressions(user, It.Is<IReadOnlyList<DiscoveryRecommendation>>(items => items.Single().ScoringFeatures != null), It.IsAny<DateTime>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActionsWithoutImpressions_UseTheExactOwnDeliveryInsteadOfANewerPool(bool requested, bool duplicate)
    {
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-2);
        var first = await SaveAndDeliver(user, generation, 0.3);
        await SaveAndDeliver(user, generation.AddDays(1), 0.8);
        ConfigureAcceptedRequests(duplicate);
        var controller = Controller(user);
        var result = requested
            ? (await controller.SubmitMyRequest(new DiscoveryRequestDto { TmdbId = 1, DeliveryId = first.DeliveryId }, CancellationToken.None)).Result
            : controller.DismissItem(new DiscoveryDismissDto { TmdbId = 1, DeliveryId = first.DeliveryId }).Result;
        var body = Assert.IsType<RequestResult>(Assert.IsType<ObjectResult>(result, exactMatch: false).Value);
        Assert.True(body.Success);
        Assert.Equal(duplicate, body.AlreadyRequested);
        if (requested)
        {
            _feedback.Verify(store => store.RecordRequested(user, It.Is<DiscoveryRecommendation>(item => BitConverter.DoubleToInt64Bits(item.ScoringFeatures!.GenreSimilarity) == BitConverter.DoubleToInt64Bits(0.3)), generation), Times.Once);
        }
        else
        {
            _feedback.Verify(store => store.RecordDismissed(user, It.Is<DiscoveryRecommendation>(item => BitConverter.DoubleToInt64Bits(item.ScoringFeatures!.GenreSimilarity) == BitConverter.DoubleToInt64Bits(0.3)), generation), Times.Once);
        }

        _feedback.Verify(store => store.RecordImpressions(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>()), Times.Never);
        _feedback.Verify(store => store.RecordRequested(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>()), Times.Never);
        _feedback.Verify(store => store.RecordDismissed(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false, "empty")]
    [InlineData(true, "empty")]
    [InlineData(false, "unknown")]
    [InlineData(true, "unknown")]
    [InlineData(false, "other-user")]
    [InlineData(true, "other-user")]
    [InlineData(false, "expired")]
    [InlineData(true, "expired")]
    [InlineData(false, "wrong-item")]
    [InlineData(true, "wrong-item")]
    public async Task InvalidActionDeliveries_NeverPersistFeedbackOrReachTheProvider(bool requested, string invalid)
    {
        var user = Guid.NewGuid();
        var owner = invalid == "other-user" ? Guid.NewGuid() : user;
        var first = await SaveAndDeliver(owner, DateTime.UtcNow, 0.3);
        var deliveryId = invalid switch { "empty" => Guid.Empty, "unknown" => Guid.NewGuid(), _ => first.DeliveryId!.Value };
        if (invalid == "expired")
        {
            var key = typeof(UserDiscoveryController).GetMethod("DeliveryKey", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [user]);
            Assert.True(_memory.TryGetValue(key!, out object? value));
            var batch = Assert.IsType<IDictionary>(value, exactMatch: false).Values.Cast<object>().Single();
            batch.GetType().GetProperty("DeliveredAtUtc")!.SetValue(batch, DateTime.UtcNow.AddMinutes(-6));
        }

        ConfigureAcceptedRequests();
        var id = invalid == "wrong-item" ? 2 : 1;
        _feedback.Invocations.Clear();
        var controller = Controller(user);
        var result = requested
            ? (await controller.SubmitMyRequest(new DiscoveryRequestDto { TmdbId = id, DeliveryId = deliveryId }, CancellationToken.None)).Result
            : controller.DismissItem(new DiscoveryDismissDto { TmdbId = id, DeliveryId = deliveryId }).Result;
        Assert.IsType<BadRequestObjectResult>(result);
        _feedback.VerifyNoOtherCalls();
        _discovery.Verify(service => service.GetUserRequestPermissionsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _discovery.Verify(service => service.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void ConfigureAcceptedRequests(bool duplicate = false)
    {
        _discovery.Setup(service => service.GetUserRequestPermissionsAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new UserRequestPermissionResult { CanRequest = true });
        _discovery.Setup(service => service.ResolveSeerrUserIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(10);
        _discovery.Setup(service => service.VerifyRequestForUserAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((true, true));
        _discovery.Setup(service => service.SubmitRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SeerrRequestResult(true, "accepted") { AlreadyRequested = duplicate });
    }

    [Fact]
    public async Task GeneratedButNotDeliveredPoolTail_CannotBeConfirmed()
    {
        var user = Guid.NewGuid();
        Assert.True(_cache.Save([new DiscoveryResult { UserId = user, Recommendations = Enumerable.Range(1, 20).Select(id => new DiscoveryRecommendation { TmdbId = id }).ToList() }]));
        var controller = Controller(user);
        var response = await Deliver(controller);
        Assert.IsType<BadRequestObjectResult>(controller.RecordImpressions(Payload(11, response.DeliveryId)));
        _feedback.Verify(store => store.RecordImpressions(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task OtherUsersDelivery_CannotAuthorizeAnImpression()
    {
        var first = Guid.NewGuid();
        Assert.True(_cache.Save([new DiscoveryResult { UserId = first, Recommendations = [new DiscoveryRecommendation { TmdbId = 1 }] }]));
        var response = await Deliver(Controller(first));
        Assert.IsType<BadRequestObjectResult>(Controller(Guid.NewGuid()).RecordImpressions(Payload(1, response.DeliveryId)));
    }

    [Fact]
    public void MissingClaimAndDisabledAccess_AreRejected()
    {
        Assert.IsType<UnauthorizedResult>(Controller(null).RecordImpressions(Payload(1)));
        _configuration.DiscoveryUserAccessEnabled = false;
        Plugin.Instance!.Configuration.DiscoveryUserAccessEnabled = false;
        Assert.Equal(403, Assert.IsType<ObjectResult>(Controller(Guid.NewGuid()).RecordImpressions(Payload(1))).StatusCode);
    }

    [Fact]
    public void InactiveTask_DoesNotPersistAutomaticFeedback()
    {
        _configuration.RecommendationsTaskMode = TaskMode.DryRun;
        var result = Assert.IsType<OkObjectResult>(Controller(Guid.NewGuid()).RecordImpressions(Payload(1)));
        Assert.False(Assert.IsType<RequestResult>(result.Value).Success);
        _feedback.Verify(store => store.RecordImpressions(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(21)]
    public void PayloadSize_IsBoundedByValidationAndController(int count)
    {
        var payload = new DiscoveryImpressionsDto { DeliveryId = Guid.NewGuid(), Items = Enumerable.Range(1, count).Select(id => new DiscoveryDismissDto { TmdbId = id }).ToArray() };
        var validation = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(payload, new ValidationContext(payload), validation, validateAllProperties: true));
        Assert.IsType<BadRequestObjectResult>(Controller(Guid.NewGuid()).RecordImpressions(payload));
    }

    [Fact]
    public async Task PersistenceFailure_IsNotAcknowledgedAsRecorded()
    {
        var user = Guid.NewGuid();
        Assert.True(_cache.Save([new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 1 }] }]));
        var controller = Controller(user);
        var response = await Deliver(controller);
        _feedback.Setup(store => store.RecordImpressions(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>())).Throws(new IOException("write failed"));
        Assert.Equal(503, Assert.IsType<ObjectResult>(controller.RecordImpressions(Payload(1, response.DeliveryId))).StatusCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OverlappingDeliveries_KeepExactSnapshotsRegardlessOfTimestampsOrArrivalOrder(bool sameGeneration, bool newestFirst)
    {
        var user = Guid.NewGuid();
        var firstGeneration = DateTime.UtcNow.AddDays(-2);
        var secondGeneration = sameGeneration ? firstGeneration : firstGeneration.AddDays(1);
        var first = await SaveAndDeliver(user, firstGeneration, 0.3);
        var second = await SaveAndDeliver(user, secondGeneration, 0.8);
        Assert.NotEqual(first.DeliveryId, second.DeliveryId);

        // Neither a changed source/cache nor a modified API response can rewrite retained evidence.
        Assert.Null(first.Recommendations[0].ScoringFeatures);
        Assert.Null(second.Recommendations[0].ScoringFeatures);
        first.Recommendations[0].Title = "changed response";
        second.Recommendations[0].Score = 0.99;
        var captured = new List<(double Genre, DateTime Generation)>();
        _feedback.Setup(store => store.RecordImpressions(user, It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>()))
            .Callback<Guid, IReadOnlyList<DiscoveryRecommendation>, DateTime>((_, items, generation) => captured.Add((items.Single().ScoringFeatures!.GenreSimilarity, generation)));
        var controller = Controller(user);
        foreach (var delivery in newestFirst ? new[] { second, first } : new[] { first, second })
        {
            Assert.IsType<NoContentResult>(controller.RecordImpressions(Payload(1, delivery.DeliveryId)));
        }

        Assert.Equal(newestFirst ? new[] { (0.8, secondGeneration), (0.3, firstGeneration) } : new[] { (0.3, firstGeneration), (0.8, secondGeneration) }, captured);
    }

    [Fact]
    public async Task MixedDeliveryPayload_IsRejectedWithoutPartialRecording()
    {
        var user = Guid.NewGuid();
        var first = await SaveAndDeliver(user, DateTime.UtcNow.AddDays(-1), 0.3);
        Assert.True(_cache.Save([new DiscoveryResult { UserId = user, Recommendations = [new DiscoveryRecommendation { TmdbId = 2 }] }]));
        await Deliver(Controller(user));
        var payload = Payload(1, first.DeliveryId);
        payload.Items = [new DiscoveryDismissDto { TmdbId = 1 }, new DiscoveryDismissDto { TmdbId = 2 }];

        Assert.IsType<BadRequestObjectResult>(Controller(user).RecordImpressions(payload));
        _feedback.Verify(store => store.RecordImpressions(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task DuplicateIntents_RecordEachAuthenticatedUsersOwnImmutableDeliveryAndConsumeOnlyTheirCard()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        Assert.True(_cache.Save([
            new DiscoveryResult { UserId = first, GeneratedAt = generation, Recommendations = [new DiscoveryRecommendation { TmdbId = 1, ScoringFeatures = new CandidateFeatures { GenreSimilarity = 0.3 } }] },
            new DiscoveryResult { UserId = second, GeneratedAt = generation, Recommendations = [new DiscoveryRecommendation { TmdbId = 1, ScoringFeatures = new CandidateFeatures { GenreSimilarity = 0.8 } }] }
        ]));
        var firstDelivery = await Deliver(Controller(first));
        var secondDelivery = await Deliver(Controller(second));
        ConfigureAcceptedRequests(duplicate: true);

        var firstResponse = await Controller(first).SubmitMyRequest(new DiscoveryRequestDto { TmdbId = 1, DeliveryId = firstDelivery.DeliveryId }, CancellationToken.None);
        Assert.Equal(200, Assert.IsType<ObjectResult>(firstResponse.Result).StatusCode);
        var cacheAfterFirst = await _cache.LoadAsync(CancellationToken.None);
        Assert.True(cacheAfterFirst.Single(pool => pool.UserId == first).Recommendations.Single().AlreadyRequested);
        Assert.False(cacheAfterFirst.Single(pool => pool.UserId == second).Recommendations.Single().AlreadyRequested);
        var secondResponse = await Controller(second).SubmitMyRequest(new DiscoveryRequestDto { TmdbId = 1, DeliveryId = secondDelivery.DeliveryId }, CancellationToken.None);
        Assert.True(Assert.IsType<RequestResult>(Assert.IsType<ObjectResult>(secondResponse.Result).Value).AlreadyRequested);
        _feedback.Verify(store => store.RecordRequested(first, It.Is<DiscoveryRecommendation>(item => BitConverter.DoubleToInt64Bits(item.ScoringFeatures!.GenreSimilarity) == BitConverter.DoubleToInt64Bits(0.3)), generation), Times.Once);
        _feedback.Verify(store => store.RecordRequested(second, It.Is<DiscoveryRecommendation>(item => BitConverter.DoubleToInt64Bits(item.ScoringFeatures!.GenreSimilarity) == BitConverter.DoubleToInt64Bits(0.8)), generation), Times.Once);
        _feedback.Verify(store => store.RecordRequested(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData("request")]
    [InlineData("duplicate")]
    [InlineData("dismiss")]
    public async Task ConsumedCard_BackfillsFromTheSortedReserveWithoutReorderingSurvivors(string action)
    {
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        var dismissed = new HashSet<(int, string)>();
        _feedback.Setup(store => store.GetDismissedItems(user)).Returns(dismissed);
        _feedback.Setup(store => store.RecordDismissed(user, It.IsAny<DiscoveryRecommendation>(), generation))
            .Callback<Guid, DiscoveryRecommendation, DateTime>((_, item, _) => dismissed.Add((item.TmdbId, item.MediaType)));
        Assert.True(_cache.Save([new DiscoveryResult { UserId = user, GeneratedAt = generation,
            Recommendations = Enumerable.Range(1, 20).Select(id => new DiscoveryRecommendation { TmdbId = id, Score = 1.0 - id * 0.01 }).ToList() }]));
        var controller = Controller(user);
        var first = await Deliver(controller);
        Assert.Equal(Enumerable.Range(1, 10), first.Recommendations.Select(item => item.TmdbId));
        ConfigureAcceptedRequests(duplicate: action == "duplicate");
        var result = action == "dismiss"
            ? controller.DismissItem(new DiscoveryDismissDto { TmdbId = 4, DeliveryId = first.DeliveryId }).Result
            : (await controller.SubmitMyRequest(new DiscoveryRequestDto { TmdbId = 4, DeliveryId = first.DeliveryId }, CancellationToken.None)).Result;
        Assert.True(Assert.IsType<RequestResult>(Assert.IsType<ObjectResult>(result, exactMatch: false).Value).Success);
        var next = await Deliver(controller);
        Assert.Equal([1, 2, 3, 5, 6, 7, 8, 9, 10, 11], next.Recommendations.Select(item => item.TmdbId));
        Assert.Equal(next.Recommendations.OrderByDescending(item => item.Score).Select(item => item.TmdbId), next.Recommendations.Select(item => item.TmdbId));
        Assert.True(next.Recommendations[^1].Score <= first.Recommendations[^1].Score);
    }

    [Fact]
    public async Task DeliveryRetention_IsBoundedAndEvictedTokensNeverFallBackToNewSnapshots()
    {
        var user = Guid.NewGuid();
        var oldest = await SaveAndDeliver(user, DateTime.UtcNow.AddDays(-1), 0.1);
        DiscoveryResult latest = oldest;
        for (var i = 0; i < 6; i++) latest = await SaveAndDeliver(user, DateTime.UtcNow, 0.8);

        Assert.IsType<BadRequestObjectResult>(Controller(user).RecordImpressions(Payload(1, oldest.DeliveryId)));
        Assert.IsType<NoContentResult>(Controller(user).RecordImpressions(Payload(1, latest.DeliveryId)));
        _feedback.Verify(store => store.RecordImpressions(user, It.Is<IReadOnlyList<DiscoveryRecommendation>>(items => BitConverter.DoubleToInt64Bits(items.Single().ScoringFeatures!.GenreSimilarity) == BitConverter.DoubleToInt64Bits(0.8)), It.IsAny<DateTime>()), Times.Once);
    }

    [Fact]
    public async Task ExpiredDelivery_IsRejectedEvenWhileOtherCacheEntriesAreLive()
    {
        var user = Guid.NewGuid();
        var response = await SaveAndDeliver(user, DateTime.UtcNow, 0.3);
        var key = typeof(UserDiscoveryController).GetMethod("DeliveryKey", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [user]);
        Assert.True(_memory.TryGetValue(key!, out object? value));
        var batch = Assert.IsType<IDictionary>(value, exactMatch: false).Values.Cast<object>().Single();
        batch.GetType().GetProperty("DeliveredAtUtc")!.SetValue(batch, DateTime.UtcNow.AddMinutes(-6));

        Assert.IsType<BadRequestObjectResult>(Controller(user).RecordImpressions(Payload(1, response.DeliveryId)));
        _feedback.Verify(store => store.RecordImpressions(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task MissingEmptyOrUnknownDeliveryId_DoesNotAuthorizeByTitleAlone()
    {
        var user = Guid.NewGuid();
        await SaveAndDeliver(user, DateTime.UtcNow, 0.3);
        foreach (var id in new Guid?[] { null, Guid.Empty, Guid.NewGuid() })
        {
            var payload = Payload(1);
            payload.DeliveryId = id;
            Assert.IsType<BadRequestObjectResult>(Controller(user).RecordImpressions(payload));
        }

        _feedback.Verify(store => store.RecordImpressions(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DiscoveryRecommendation>>(), It.IsAny<DateTime>()), Times.Never);
    }

    private async Task<DiscoveryResult> SaveAndDeliver(Guid user, DateTime generation, double genre)
    {
        Assert.True(_cache.Save([new DiscoveryResult { UserId = user, GeneratedAt = generation, Recommendations = [new DiscoveryRecommendation { TmdbId = 1, ScoringFeatures = new CandidateFeatures { GenreSimilarity = genre } }] }]));
        return await Deliver(Controller(user));
    }

    private static async Task<DiscoveryResult> Deliver(UserDiscoveryController controller)
    {
        var result = await controller.GetMyDiscoveryResults(CancellationToken.None);
        var response = Assert.IsType<DiscoveryResult>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.NotNull(response.DeliveryId);
        Assert.NotEqual(Guid.Empty, response.DeliveryId);
        return response;
    }

    private UserDiscoveryController Controller(Guid? user)
    {
        var config = new Mock<IPluginConfigurationService>();
        config.Setup(service => service.GetConfiguration()).Returns(_configuration);
        var controller = new UserDiscoveryController(_cache, _discovery.Object, _feedback.Object, config.Object, _memory,
            Mock.Of<ITraktDiscoveryService>(), Mock.Of<IOfficialTraktPluginReader>(), Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklDiscoveryService>(), Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklHistorySyncService>(), Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External.IOfficialSimklPluginReader>(), Mock.Of<Jellyfin.Plugin.JellyfinHelper.Services.Simkl.ISimklHistoryStore>(), NullLogger<UserDiscoveryController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
            user.HasValue ? [new Claim("Jellyfin-UserId", user.Value.ToString())] : [], "Test")) } };
        return controller;
    }

    private static DiscoveryImpressionsDto Payload(int id, Guid? deliveryId = null) => new() { DeliveryId = deliveryId ?? Guid.NewGuid(), Items = [new DiscoveryDismissDto { TmdbId = id, MediaType = "movie" }] };
}
