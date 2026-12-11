using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Logging;
using Moq;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;

/// <summary>
    ///     Centralised factory for constructing a fully-mocked RecommendationEngine with typed dependency groups.
/// </summary>
internal static class EngineTestFactory
{
    /// <summary>
    ///     Bundles the constructed RecommendationEngine instance with the mocks used to build it, so tests can assert on interactions after the fact without having to wire up their own mock references.
    /// </summary>
    /// <param name="Engine">The constructed engine under test.</param>
    /// <param name="WatchHistory">The mock watch-history service.</param>
    /// <param name="LibraryManager">The mock library manager.</param>
    /// <param name="ConfigService">The mock plugin configuration service.</param>
    /// <param name="PluginLog">The mock plugin-log service.</param>
    /// <param name="Logger">The mock logger.</param>
    /// <param name="StrategySelector">The mock strategy selector (returns 0.0 alpha offset by default).</param>
    /// <param name="PerUserRegistry">The mock per-user ensemble registry (returns the shared strategy for every user by default).</param>
    /// <param name="FeedbackStore">The mock discovery feedback store.</param>
    internal sealed record EngineHarness(
        RecommendationEngine Engine,
        Mock<IWatchHistoryService> WatchHistory,
        Mock<ILibraryManager> LibraryManager,
        Mock<IPluginConfigurationService> ConfigService,
        Mock<IPluginLogService> PluginLog,
        Mock<ILogger<RecommendationEngine>> Logger,
        Mock<IStrategySelector> StrategySelector,
        Mock<IPerUserEnsembleRegistry> PerUserRegistry,
        Mock<IDiscoveryFeedbackStore> FeedbackStore);

    /// <summary>
    ///     Constructs a RecommendationEngine with sensible empty-collection defaults on every mock: no watch profiles, no library items, no strategy offset, no discovery feedback.
    /// </summary>
    /// <remarks>
    ///     The scoring strategy is a real HeuristicScoringStrategy rather than a mock because RecommendationEngine never checks the strategy for specific implementations except when it uses reflection on EnsembleScoringStrategy in TrainStrategy.
    /// </remarks>
    /// <param name="strategyOverride">Optional custom scoring strategy to use instead of the default heuristic strategy.</param>
    /// <param name="linkedChildren">Optional authoritative collection membership service.</param>
    /// <param name="titleMetadataCache">Optional shared cached provider metadata.</param>
    /// <param name="virtualItems">Optional production virtual-library detector.</param>
    /// <param name="choiceHistory">Optional observed-choice replay store.</param>
    /// <param name="publicationHistory">Optional publication inputs used only by scheduled fitting.</param>
    /// <param name="resources">Optional deterministic runtime pressure admission.</param>
    /// <returns>A new <see cref="EngineHarness"/> containing the constructed engine instance and all its associated mock references.</returns>
    internal static EngineHarness Create(IScoringStrategy? strategyOverride = null, ILinkedChildrenService? linkedChildren = null, TitleMetadataCache? titleMetadataCache = null, VirtualItemDetector? virtualItems = null, RecommendationChoiceHistory? choiceHistory = null, PlaylistExposureHistory? publicationHistory = null, ResourceBudget? resources = null)
        => CreateCore(strategyOverride, linkedChildren, titleMetadataCache, virtualItems, new TrainingInputs(choiceHistory, publicationHistory), resources, null);

    /// <summary>Creates diagnostics scenarios without changing the ordinary factory's resource-budget contract.</summary>
    /// <param name="coverage">Actual selection-input diagnostics.</param>
    /// <param name="strategyOverride">Optional scoring strategy.</param>
    /// <param name="titleMetadataCache">Optional shared provider metadata.</param>
    /// <returns>The production engine and its mocked dependencies.</returns>
    internal static EngineHarness CreateWithCoverage(MetadataCoverage coverage, IScoringStrategy? strategyOverride = null, TitleMetadataCache? titleMetadataCache = null)
        => CreateCore(strategyOverride, null, titleMetadataCache, null, new TrainingInputs(null, null), null, coverage);

    private static EngineHarness CreateCore(IScoringStrategy? strategyOverride, ILinkedChildrenService? linkedChildren, TitleMetadataCache? titleMetadataCache, VirtualItemDetector? virtualItems, TrainingInputs training, ResourceBudget? resources, MetadataCoverage? coverage)
    {
        var watchHistory = new Mock<IWatchHistoryService>();
        watchHistory.Setup(w => w.GetAllUserWatchProfiles())
                    .Returns(new Collection<UserWatchProfile>());
        watchHistory.Setup(w => w.GetAllUserIds())
                    .Returns(() => watchHistory.Object.GetAllUserWatchProfiles().Select(profile => profile.UserId).ToArray());
        watchHistory.Setup(w => w.GetUserWatchProfile(It.IsAny<Guid>()))
                    .Returns((Guid user) => watchHistory.Object.GetAllUserWatchProfiles().FirstOrDefault(profile => profile.UserId == user));

        var libraryManager = TestMockFactory.CreateLibraryManager();
        // GetItemList is called from LoadCandidateItems (batch path) and UpdateDiscoveryWatchedStatus.
        libraryManager
            .Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns([]);

        // Fixtures without a permission restriction explicitly allow their synthetic library.
        // Read already returned fixture inputs rather than adding history or library calls.
        UserWatchProfile? FixtureProfile(Guid user)
            => watchHistory.Invocations.LastOrDefault(call => call.Method.Name == nameof(IWatchHistoryService.GetUserWatchProfile) && Equals(call.Arguments[0], user))?.ReturnValue as UserWatchProfile
                ?? watchHistory.Invocations.Where(call => call.Method.Name == nameof(IWatchHistoryService.GetAllUserWatchProfiles))
                    .Select(call => call.ReturnValue).OfType<Collection<UserWatchProfile>>().LastOrDefault()?.FirstOrDefault(profile => profile.UserId == user);
        watchHistory.Setup(history => history.GetUserParentalPolicy(It.IsAny<Guid>())).Returns((Guid user) =>
        {
            var profile = FixtureProfile(user);
            return (profile is not null, profile?.MaxParentalRating);
        });
        watchHistory.Setup(history => history.GetCurrentAccessibleItemIds(It.IsAny<Guid>())).Returns((Guid user) =>
            FixtureProfile(user)?.AccessibleItemIds ?? libraryManager.Invocations.Where(call => call.Method.Name == nameof(ILibraryManager.GetItemList))
                .Select(call => call.ReturnValue).OfType<IEnumerable<BaseItem>>().SelectMany(items => items).Select(item => item.Id).ToHashSet());

        // Empty ExcludedLibraries by default so the library filter is a no-op and existing tests are unaffected.
        var configService = new Mock<IPluginConfigurationService>();
        configService.Setup(c => c.GetConfiguration()).Returns(new PluginConfiguration());

        var pluginLog = new Mock<IPluginLogService>();
        var logger = TestMockFactory.CreateLogger<RecommendationEngine>();

        var strategy = strategyOverride ?? new HeuristicScoringStrategy(genrePenaltyFloor: 1.0);

        var strategySelector = new Mock<IStrategySelector>();
        strategySelector.Setup(s => s.GetAlphaOffset(It.IsAny<Guid>())).Returns(0.0);
        strategySelector.Setup(s => s.GetCohortName(It.IsAny<Guid>())).Returns("control");

        // By default, the registry returns the same shared strategy for every user, so existing RecommendationEngine tests
        // see byte-identical scoring behaviour to the pre-per-user single-strategy engine. GlobalEnsemble is
        // wired to the strategy when it is an ensemble, else to a fresh in-memory ensemble so TrainStrategy
        // (which trains registry.GlobalEnsemble) does not dereference null on the heuristic-only default.
        var globalEnsemble = strategy as EnsembleScoringStrategy
            ?? new EnsembleScoringStrategy(
                new LearnedScoringStrategy(),
                new HeuristicScoringStrategy(genrePenaltyFloor: 1.0));
        var perUserRegistry = new Mock<IPerUserEnsembleRegistry>();
        perUserRegistry.Setup(r => r.GetScoringStrategyForUser(It.IsAny<Guid>())).Returns(strategy);
        perUserRegistry.SetupGet(r => r.GlobalEnsemble).Returns(globalEnsemble);
        perUserRegistry.Setup(r => r.GetOrCreateTrainableEnsembleForUser(It.IsAny<Guid>())).Returns(globalEnsemble);
        perUserRegistry.Setup(r => r.GetDiagnostics(It.IsAny<Guid>())).Returns(globalEnsemble.GetDiagnosticsSnapshot());
        perUserRegistry.Setup(r => r.GetUserModelDiagnostics(It.IsAny<Guid>()))
                       .Returns((globalEnsemble.GetDiagnosticsSnapshot(), false));
        perUserRegistry.Setup(r => r.HasPerUserModel(It.IsAny<Guid>())).Returns(false);

        var feedbackStore = new Mock<IDiscoveryFeedbackStore>();
        feedbackStore.Setup(store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlySet<(int, string)>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        feedbackStore.Setup(store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyDictionary<(int, string), DateTime>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        feedbackStore.Setup(store => store.MarkWatchedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyDictionary<(int, string), (DateTime CompletedAtUtc, Guid Epoch, long Sequence)>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        feedbackStore.Setup(f => f.LoadAll())
                     .Returns(new List<DiscoveryFeedbackResult>());

        var engine = new RecommendationEngine(
            (watchHistory.Object, libraryManager.Object, linkedChildren, titleMetadataCache),
            (strategy, strategySelector.Object, perUserRegistry.Object),
            (configService.Object, feedbackStore.Object),
            pluginLog.Object,
            logger.Object)
        {
            VirtualItems = virtualItems,
            ChoiceHistory = training.ChoiceHistory,
            PublicationHistory = training.PublicationHistory,
            Coverage = coverage,
            Resources = resources ?? new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8))
        };

        return new EngineHarness(
            engine,
            watchHistory,
            libraryManager,
            configService,
            pluginLog,
            logger,
            strategySelector,
            perUserRegistry,
            feedbackStore);
    }

    private sealed record TrainingInputs(RecommendationChoiceHistory? ChoiceHistory, PlaylistExposureHistory? PublicationHistory);
}
