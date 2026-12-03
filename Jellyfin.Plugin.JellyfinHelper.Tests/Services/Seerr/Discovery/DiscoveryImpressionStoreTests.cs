using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Seerr.Discovery;

/// <summary>Generated candidates, viewport impressions and explicit actions retain separate, durable prediction-time evidence.</summary>
public sealed class DiscoveryImpressionStoreTests : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "jfh-impressions-" + Guid.NewGuid().ToString("N"));
    private readonly List<DiscoveryFeedbackStore> _stores = [];

    public void Dispose()
    {
        foreach (var store in _stores) store.Dispose();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Generation_DoesNotCreateSeenNegatives()
    {
        var store = Store();
        var user = Guid.NewGuid();
        store.RecordGenerated(user, "user", [Item(1)]);
        var feedback = store.LoadForUser(user)!;
        Assert.Equal(DiscoveryInteractionStatus.Generated, feedback.Entries.Single().GetStatus());
        Assert.Null(feedback.Entries[0].ImpressionAtUtc);
        var examples = DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([feedback], new Dictionary<Guid, UserWatchProfile>(), null, null, CancellationToken.None);
        Assert.Empty(examples.Examples);
    }

    [Fact]
    public void ConfirmedDisplay_FreezesActualPredictionFeaturesAndSurvivesReload()
    {
        var store = Store();
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-1);
        store.RecordGenerated(user, "user", [Item(1), Item(2)], generation);
        var shown = Item(1);
        shown.ScoringFeatures!.GenreSimilarity = 0.7;
        store.RecordImpressions(user, [shown], generation);
        shown.ScoringFeatures.GenreSimilarity = 1.0;
        store.RecordGenerated(user, "user", [Item(1)], DateTime.UtcNow);
        var reloaded = Store().LoadForUser(user)!;
        var entry = reloaded.Entries.Single(e => e.TmdbId == 1);
        Assert.Equal(DiscoveryInteractionStatus.Shown, entry.GetStatus());
        Assert.Equal(0.7, entry.ScoringFeatures!.GenreSimilarity);
        Assert.Equal(generation, entry.ShownAtUtc);
        Assert.Equal(DiscoveryInteractionStatus.Generated, reloaded.Entries.Single(e => e.TmdbId == 2).GetStatus());
        entry.ScoringFeatures.GenreSimilarity = 0.0;
        Assert.Equal(0.7, store.LoadForUser(user)!.Entries.Single(e => e.TmdbId == 1).ScoringFeatures!.GenreSimilarity);
    }

    [Fact]
    public void ConfirmedVisibilityOnlyAllowsWeakFittingAfterTheResponseWindowNeverAnObservedDislike()
    {
        var entry = new DiscoveryFeedbackEntry { TmdbId = 1, ImpressionAtUtc = DateTime.UtcNow, ShownAtUtc = DateTime.UtcNow.AddDays(-10), ScoringFeatures = new CandidateFeatures { IsExternalCandidate = true } };
        var feedback = new DiscoveryFeedbackResult { UserId = Guid.NewGuid(), Entries = [entry] };
        Assert.Empty(DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([feedback], new Dictionary<Guid, UserWatchProfile>(), null, null, CancellationToken.None).Examples);
        entry.ImpressionAtUtc = DateTime.UtcNow.AddDays(-8);
        var examples = DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([feedback], new Dictionary<Guid, UserWatchProfile>(), null, null, CancellationToken.None).Examples;
        var example = Assert.Single(examples);
        Assert.False(example.IsObserved);
        Assert.True(example.IsPassiveSample);
        Assert.False(example.IsContrastSample);
        Assert.Equal(0.45, example.Label);
        Assert.Equal(0.025, example.SampleWeight);
        Assert.NotEmpty(TrainingMath.FilterEffectiveExamples(examples, DateTime.UtcNow, 0.01));
        Assert.False(TrainingMath.HasRankingEvidence(examples, DateTime.UtcNow, 0.01));
        Assert.False(EnsembleAdmissionEvaluator.HasIndependentAcceptanceSupport(examples, DateTime.UtcNow));
    }

    [Fact]
    public void OlderDeliveredSnapshot_WinsOverNewerGeneratedButUnseenFeatures()
    {
        var store = Store();
        var user = Guid.NewGuid();
        var firstGeneration = DateTime.UtcNow.AddDays(-2);
        var nextGeneration = firstGeneration.AddDays(1);
        var oldCard = Item(1);
        var newCard = Item(1);
        newCard.ScoringFeatures!.GenreSimilarity = 0.8;
        store.RecordGenerated(user, "user", [oldCard], firstGeneration);
        store.RecordGenerated(user, "user", [newCard], nextGeneration);
        store.RecordImpressions(user, [oldCard], firstGeneration);
        store.RecordImpressions(user, [newCard], nextGeneration);

        var persisted = Store().LoadForUser(user)!.Entries.Single();
        Assert.Equal(0.3, persisted.ScoringFeatures!.GenreSimilarity);
        Assert.Equal(firstGeneration, persisted.ShownAtUtc);
        Assert.NotNull(persisted.ImpressionAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitFeedbackArrivingFirst_DoesNotPreventFreezingTheActualDisplay(bool requested)
    {
        var store = Store();
        var user = Guid.NewGuid();
        var firstGeneration = DateTime.UtcNow.AddDays(-2);
        var oldCard = Item(1);
        var newCard = Item(1);
        newCard.ScoringFeatures!.GenreSimilarity = 0.8;
        store.RecordGenerated(user, "user", [oldCard], firstGeneration);
        store.RecordGenerated(user, "user", [newCard], firstGeneration.AddDays(1));
        if (requested) store.RecordRequested(user, 1, "movie");
        else store.RecordDismissed(user, 1, "movie");
        var outcome = store.LoadForUser(user)!.Entries.Single();

        store.RecordImpressions(user, [oldCard], firstGeneration);
        store.RecordImpressions(user, [newCard], firstGeneration.AddDays(1));

        var persisted = Store().LoadForUser(user)!.Entries.Single();
        Assert.Equal(0.3, persisted.ScoringFeatures!.GenreSimilarity);
        Assert.Equal(firstGeneration, persisted.ShownAtUtc);
        Assert.Equal(outcome.GetStatus(), persisted.GetStatus());
        Assert.Equal(outcome.RequestedAtUtc, persisted.RequestedAtUtc);
        Assert.Equal(outcome.DismissedAtUtc, persisted.DismissedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeliveryBoundActionWithoutImpression_FreezesItsExactPredictionAcrossGenerationAndReload(bool requested)
    {
        var store = Store();
        var user = Guid.NewGuid();
        var generation = DateTime.UtcNow.AddDays(-2);
        var displayed = Item(1);
        var unseen = Item(1);
        unseen.ScoringFeatures!.GenreSimilarity = 0.8;
        store.RecordGenerated(user, "user", [displayed], generation);
        store.RecordGenerated(user, "user", [unseen], generation.AddDays(1));
        if (requested) store.RecordRequested(user, displayed, generation);
        else store.RecordDismissed(user, displayed, generation);
        var first = Store().LoadForUser(user)!;
        var entry = Assert.Single(first.Entries);
        Assert.Null(entry.ImpressionAtUtc);
        Assert.NotNull(entry.PredictionEvidenceAtUtc);
        Assert.Equal(generation, entry.ShownAtUtc);
        Assert.Equal(0.3, Assert.Single(DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([first], new Dictionary<Guid, UserWatchProfile>(), null, null, CancellationToken.None).Examples).Features.GenreSimilarity);
        displayed.ScoringFeatures!.GenreSimilarity = 1;
        store.RecordGenerated(user, "user", [unseen], DateTime.UtcNow);
        store.RecordImpressions(user, [unseen], generation.AddDays(1));
        if (requested) store.RecordRequested(user, 1, "movie");
        else store.RecordDismissed(user, 1, "movie");
        var persisted = Store().LoadForUser(user)!.Entries.Single();
        Assert.NotNull(persisted.ImpressionAtUtc);
        Assert.Equal(0.3, persisted.ScoringFeatures!.GenreSimilarity);
        Assert.Equal(generation, persisted.ShownAtUtc);
        Assert.Equal(entry.PredictionEvidenceAtUtc, persisted.PredictionEvidenceAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyActionWithoutDelivery_DiscardsUnconfirmedGeneratedFeatures(bool requested)
    {
        var user = Guid.NewGuid();
        var store = Store();
        store.RecordGenerated(user, "user", [Item(1)]);
        if (requested) store.RecordRequested(user, 1, "movie");
        else store.RecordDismissed(user, 1, "movie");
        var feedback = Store().LoadForUser(user)!;
        var entry = Assert.Single(feedback.Entries);
        Assert.Null(entry.ScoringFeatures);
        Assert.Null(entry.PredictionEvidenceAtUtc);
        // Old persisted versions may still contain generated snapshots; the builder also fails closed on provenance.
        entry.ScoringFeatures = new CandidateFeatures { IsExternalCandidate = true, GenreSimilarity = 0.8 };
        var example = Assert.Single(DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples([feedback], new Dictionary<Guid, UserWatchProfile>(), null, null, CancellationToken.None).Examples);
        Assert.Equal(0.0, example.Features.GenreSimilarity);
    }

    [Fact]
    public void FailedDurableWrite_ThrowsAndDoesNotLeaveAnAcknowledgedMemoryImpression()
    {
        using var store = Store();
        var path = Assert.IsType<string>(typeof(DiscoveryFeedbackStore).GetField("_filePath", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store));
        Directory.CreateDirectory(path);
        var user = Guid.NewGuid();
        Assert.Throws<IOException>(() => store.RecordImpressions(user, [Item(1)], DateTime.UtcNow));
        Assert.Throws<IOException>(() => store.LoadAll());
        Assert.Null(store.LoadForUser(user));
    }

    [Fact]
    public void OversizedValidStore_IsRecoveredWithinUtf8BudgetWithoutLosingExplicitOutcomes()
    {
        Directory.CreateDirectory(_directory);
        var requestedUser = Guid.NewGuid();
        var dismissedUser = Guid.NewGuid();
        var file = Path.Join(_directory, "jellyfin-helper-discovery-feedback.json");
        var generated = new DiscoveryFeedbackEntry { TmdbId = 2, Title = new string('x', 20_000), ShownAtUtc = DateTime.UtcNow };
        var feedback = new[]
        {
            new DiscoveryFeedbackResult { UserId = requestedUser, Entries = [new DiscoveryFeedbackEntry { TmdbId = 1, Title = new string('ö', 20_000), RequestedAtUtc = DateTime.UtcNow, ShownAtUtc = DateTime.UtcNow, ScoringFeatures = Item(1).ScoringFeatures }, generated] },
            new DiscoveryFeedbackResult { UserId = dismissedUser, Entries = [new DiscoveryFeedbackEntry { TmdbId = 3, Title = new string('x', 20_000), DismissedAtUtc = DateTime.UtcNow, ShownAtUtc = DateTime.UtcNow }] }
        };
        File.WriteAllText(file, JsonSerializer.Serialize(feedback));
        var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), NullLogger<DiscoveryFeedbackStore>.Instance, _directory, sizeLimit: 2000);
        Assert.Equal(new[] { requestedUser, dismissedUser }, store.LoadAll().Select(result => result.UserId));
        Assert.True(new FileInfo(file).Length <= 2000);
        Assert.Contains((1, "movie"), store.GetRequestedItems(requestedUser));
        Assert.Contains((3, "movie"), store.GetDismissedItems(dismissedUser));
        Assert.DoesNotContain(store.LoadForUser(requestedUser)!.Entries, entry => entry.TmdbId == 2);
        Assert.Contains((1, "movie"), Store().GetRequestedItems(requestedUser));
        Assert.Contains((3, "movie"), Store().GetDismissedItems(dismissedUser));
        var compacted = Store().LoadAll();
        Assert.All(compacted.SelectMany(result => result.Entries), entry =>
        {
            Assert.True(entry.PredictionInputsCompacted);
            Assert.Null(entry.KnownPeople);
        });
        Assert.Empty(DiscoveryFeedbackExampleBuilder.BuildDiscoveryExamples(compacted, new Dictionary<Guid, UserWatchProfile>(), null, null, CancellationToken.None).Examples);
    }

    [Fact]
    public void GeneratedFeatures_AreNotDuplicatedIntoUnobservedPersistentRows()
    {
        var store = Store();
        var user = Guid.NewGuid();
        store.RecordGenerated(user, "user", [Item(1)]);
        store.RecordGenerated(user, "user", [Item(1)]);
        Assert.Null(Store().LoadForUser(user)!.Entries.Single().ScoringFeatures);
        store.RecordRequested(user, Item(1), DateTime.UtcNow);
        Assert.NotNull(Store().LoadForUser(user)!.Entries.Single().ScoringFeatures);
    }

    [Fact]
    public void UnrecoverablyLargeFile_IsPreservedAndCannotBeOverwrittenByNewFeedback()
    {
        Directory.CreateDirectory(_directory);
        var file = Path.Join(_directory, "jellyfin-helper-discovery-feedback.json");
        using (var stream = File.Create(file)) stream.SetLength(121L * 1024 * 1024);
        using var store = Store();
        Assert.Throws<IOException>(() => store.LoadAll());
        Assert.Throws<IOException>(() => store.GetDismissedItems(Guid.NewGuid()));
        Assert.Throws<IOException>(() => store.RecordRequested(Guid.NewGuid(), 1, "movie"));
        Assert.True(File.Exists(file));
        Assert.Equal(121L * 1024 * 1024, new FileInfo(file).Length);
    }

    [Fact]
    public void ImpossibleExplicitFeedbackBudget_DoesNotOverwriteTheExistingFile()
    {
        var user = Guid.NewGuid();
        var store = Store();
        store.RecordRequested(user, 1, "movie");
        var file = Path.Join(_directory, "jellyfin-helper-discovery-feedback.json");
        var before = File.ReadAllBytes(file);
        using var bounded = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), NullLogger<DiscoveryFeedbackStore>.Instance, _directory, sizeLimit: 1);
        Assert.Throws<IOException>(() => bounded.RecordDismissed(user, 2, "movie"));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Contains((2, "movie"), bounded.GetDismissedItems(user));
        Assert.Throws<IOException>(() => bounded.LoadAll());
        Assert.DoesNotContain(bounded.LoadForUser(user)!.Entries, entry => entry.TmdbId == 2);

        // The fitting snapshot and permanent identities have independent durable
        // budgets. Failed fitting persistence cannot roll back a saved dismissal.
        var identityFile = Path.Join(_directory, "jellyfin-helper-discovery-dismissals", user.ToString("N") + ".json");
        using var identities = JsonDocument.Parse(File.ReadAllBytes(identityFile));
        Assert.Equal(user, identities.RootElement.GetProperty("userId").GetGuid());
        var identity = Assert.Single(identities.RootElement.GetProperty("identities").EnumerateArray());
        Assert.Equal(2, identity.GetProperty("tmdbId").GetInt32());
        Assert.Equal("movie", identity.GetProperty("mediaType").GetString());
        Assert.Equal(DateTimeKind.Utc, identity.GetProperty("dismissedAtUtc").GetDateTime().Kind);
        var persisted = JsonSerializer.Deserialize<List<DiscoveryFeedbackResult>>(File.ReadAllBytes(file), Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options)!;
        Assert.DoesNotContain(persisted.SelectMany(result => result.Entries), entry => entry.TmdbId == 2);

        bounded.Dispose();
        using var cold = Store();
        Assert.Contains((2, "movie"), cold.GetDismissedItems(user));
        Assert.DoesNotContain((2, "tv"), cold.GetDismissedItems(user));
        Assert.Empty(cold.GetDismissedItems(Guid.NewGuid()));
        Assert.Contains((1, "movie"), cold.GetRequestedItems(user));
        Assert.Equal(1, Assert.Single(Assert.Single(cold.LoadAll()).Entries).TmdbId);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedIndependentDismissalPersistence_PreservesBothFilesWithoutClaimingColdDurability(bool fullIdentityBudget)
    {
        var user = Guid.NewGuid();
        var seed = Store();
        seed.RecordRequested(user, 1, "movie");
        seed.RecordDismissed(user, 3, "movie");
        var feedbackFile = Path.Join(_directory, "jellyfin-helper-discovery-feedback.json");
        var identityFile = Path.Join(_directory, "jellyfin-helper-discovery-dismissals", user.ToString("N") + ".json");
        var feedbackBefore = File.ReadAllBytes(feedbackFile);
        var identitiesBefore = File.ReadAllBytes(identityFile);
        using var failed = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), NullLogger<DiscoveryFeedbackStore>.Instance, _directory)
        {
            RetryTimeProvider = new Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.ControlledWaitTimeProvider(),
            DismissalIdentityByteBudget = fullIdentityBudget ? identitiesBefore.LongLength : DiscoveryDismissalIdentityStore.MaximumStoreBytes,
            WriteDismissalIdentities = (path, contents) =>
            {
                if (!fullIdentityBudget) throw new IOException("independent dismissal write failed before its commit");
                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            }
        };
        Assert.Throws<IOException>(() => failed.RecordDismissed(user, 2, "movie"));
        Assert.Contains((2, "movie"), failed.GetDismissedItems(user));
        Assert.Throws<IOException>(() => failed.LoadAll());
        Assert.DoesNotContain(failed.LoadForUser(user)!.Entries, entry => entry.TmdbId == 2);
        Assert.Equal(feedbackBefore, File.ReadAllBytes(feedbackFile));
        Assert.Equal(identitiesBefore, File.ReadAllBytes(identityFile));

        failed.Dispose();
        using var cold = Store();
        Assert.DoesNotContain((2, "movie"), cold.GetDismissedItems(user));
        Assert.Contains((3, "movie"), cold.GetDismissedItems(user));
        Assert.Contains((1, "movie"), cold.GetRequestedItems(user));
        Assert.DoesNotContain(cold.LoadForUser(user)!.Entries, entry => entry.TmdbId == 2);
        Assert.Equal(feedbackBefore, File.ReadAllBytes(feedbackFile));
        Assert.Equal(identitiesBefore, File.ReadAllBytes(identityFile));
    }

    private DiscoveryFeedbackStore Store()
    {
        var store = new DiscoveryFeedbackStore(Mock.Of<IPluginLogService>(), NullLogger<DiscoveryFeedbackStore>.Instance, _directory);
        _stores.Add(store);
        return store;
    }

    private static DiscoveryRecommendation Item(int id) => new() { TmdbId = id, MediaType = "movie", Title = "title", Genres = ["Drama"], ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = 0.3, IsExternalCandidate = true } };
}
