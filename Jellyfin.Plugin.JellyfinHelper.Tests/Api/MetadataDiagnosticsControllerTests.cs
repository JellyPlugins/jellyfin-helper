using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>Read-only diagnostics cannot fetch, fit, rewrite predictions or disguise unknown coordinates as complete metadata.</summary>
public sealed class MetadataDiagnosticsControllerTests
{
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
}
