using System.Collections.Immutable;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine.Training;

/// <summary>Actual choice evidence survives publication and restarts without becoming fresh or leaking held-out outcomes.</summary>
public sealed class RecommendationChoiceHistoryTests
{
    [Fact]
    public void FirstUncertifiedCaptureRetainsPhysicalIdentityReferencesButCannotAuthorizeFittingComparisons()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var chosenItem = Guid.NewGuid();
        var otherItem = Guid.NewGuid();
        var chosen = TrainingExample.CreateLibraryObservationId(user, chosenItem);
        var other = TrainingExample.CreateLibraryObservationId(user, otherItem);
        // Legacy timestamps are archived as identity provenance, never upgraded to completion proof.
        var legacy = new TrainingExample
        {
            UserId = user, ObservationId = chosen, HasStableObservationId = true, Label = .85,
            GeneratedAtUtc = now.AddDays(-3), Features = new CandidateFeatures { GenreSimilarity = .7 },
            Choice = new RecommendationChoiceEvidence
            {
                ChosenObservationId = chosen, ChosenItemId = chosenItem, ChosenFeatures = new CandidateFeatures { GenreSimilarity = .7 },
                RecommendedAtUtc = now.AddDays(-3), ChosenAtUtc = now.AddDays(-2), AvailableAtUtc = now.AddDays(-4),
                Alternatives = [new(other, new CandidateFeatures { GenreSimilarity = .2 }) { LibraryItemId = otherItem }]
            }
        };
        var files = new MockFileSystem();
        var path = Path.GetFullPath("first-uncertified-identity-capture.json");
        var history = new RecommendationChoiceHistory(files, path);
        var active = new HashSet<Guid> { user };
        var merged = history.Merge([legacy], active, now);
        Assert.DoesNotContain(merged, row => row.Choice is not null || row.FittingOpportunity is not null || row.IsContrastSample);
        Assert.True(Assert.Single(merged).HasUnknownOutcomeAge);
        Assert.Equal(legacy.GeneratedAtUtc, Assert.Single(merged).GeneratedAtUtc);
        Assert.True(history.Save());
        var restarted = new RecommendationChoiceHistory(files, path);
        var references = restarted.CaptureEligibleReplayTitles([], active, (_, _) => true, (_, _, _) => true, TestContext.Current.CancellationToken);
        Assert.Equal(new HashSet<(Guid, Guid)> { (user, chosen), (user, other) }, references);
        var current = legacy.WithUncertifiedCompletion();
        var replay = restarted.Merge([current], active, now);
        Assert.DoesNotContain(replay, row => row.Choice is not null || row.FittingOpportunity is not null || row.IsContrastSample);
        Assert.False(Assert.Single(replay).HasRecommendationUtilityProof);
        Assert.Equal(0, Assert.Single(replay).CompletionProofVersion);
        Assert.Null(Assert.Single(replay).OutcomeAtUtc);
        Assert.NotNull(legacy.Choice);
    }

    [Fact]
    public void InferredFittingOpportunitySurvivesRestartWithoutRenewingClocksOrGrantingChoiceProof()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var snapshot = Observation(user, Identity(false), now, true);
        var opportunity = snapshot.Choice!.Copy();
        var original = new TrainingExample
        {
            UserId = user, ObservationId = snapshot.ObservationId, HasStableObservationId = true,
            Features = snapshot.Features.Copy(), Label = .9, GeneratedAtUtc = opportunity.RecommendedAtUtc,
            PredictionAtUtc = opportunity.RecommendedAtUtc, HasUnknownOutcomeAge = true,
            FittingOpportunity = opportunity
        };
        var files = new MockFileSystem();
        var path = Path.GetFullPath("inferred-opportunity-replay.json");
        var active = new HashSet<Guid> { user };
        var history = new RecommendationChoiceHistory(files, path);
        var first = history.Merge([original], active, now);
        Assert.Equal(.25, first.Where(row => row.IsContrastSample).Sum(row => row.SampleWeight), 12);
        Assert.True(history.Save());
        var current = original.Copy();
        current.FittingOpportunity = null;
        current.GeneratedAtUtc = now;
        current.PredictionAtUtc = now;
        var replay = new RecommendationChoiceHistory(files, path).Merge([current], active, now.AddDays(1));
        var retained = Assert.Single(replay, row => row.FittingOpportunity is not null);
        Assert.Equal(opportunity.RecommendedAtUtc, retained.GeneratedAtUtc);
        Assert.Equal(opportunity.RecommendedAtUtc, retained.PredictionAtUtc);
        Assert.Equal(opportunity.ChosenAtUtc, retained.FittingOpportunity!.ChosenAtUtc);
        Assert.Equal(snapshot.Features.ToVector(), retained.Features.ToVector());
        Assert.All(replay, row => { Assert.Null(row.Choice); Assert.False(row.HasRecommendationUtilityProof); Assert.Null(row.OutcomeAtUtc); });
        var contrast = Assert.Single(replay, row => row.IsContrastSample);
        Assert.Equal(.25, contrast.SampleWeight);
        Assert.True(contrast.IsInferredPlaylistContrast);
        Assert.Equal(opportunity.RecommendedAtUtc, contrast.GeneratedAtUtc);
        Assert.Equal(opportunity.Alternatives[0].Features.ToVector(), contrast.Features.ToVector());
        Assert.Equal(1, replay.Where(row => row.IsObserved).Sum(row => row.SampleWeight), 12);
    }

    [Fact]
    public void AChoiceFirstCapturedDuringCapacityWithholdingRetainsAllOriginalAlternatives()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var withheld = original.Choice!.Alternatives[0];
        var available = new RecommendationChoiceAlternative(Identity(false), withheld.Features.Copy());
        original.Choice = original.Choice with { Alternatives = [withheld, available] };
        var files = new MockFileSystem();
        var path = Path.GetFullPath("first-capture-during-capacity.json");
        var active = new HashSet<Guid> { user };
        var history = new RecommendationChoiceHistory(files, path);
        var limited = history.Merge([original], active, now, unavailableIdentities: new HashSet<Guid> { withheld.ObservationId });
        Assert.Equal(available.ObservationId, Assert.Single(Assert.Single(limited, row => row.Choice is not null).Choice!.Alternatives).ObservationId);
        Assert.True(history.Save());
        var restored = new RecommendationChoiceHistory(files, path).Merge([original.Copy(null)], active, now);
        var choice = Assert.Single(restored, row => row.Choice is not null).Choice!;
        Assert.Equal(2, choice.Alternatives.Length);
        Assert.Contains(choice.Alternatives, alternative => alternative.ObservationId == withheld.ObservationId);
        Assert.Equal(original.Choice.RecommendedAtUtc, choice.RecommendedAtUtc);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void UnavailableAlternativesStayInSavedOriginalsWhileOnlyVerifiedComparisonsReachFitting(bool physicalAlias, bool capacityWithheld)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var chosenItem = Guid.NewGuid();
        var blockedItem = Guid.NewGuid();
        var safeItem = Guid.NewGuid();
        var blocked = original.Choice!.Alternatives[0] with { LibraryItemId = blockedItem };
        var safe = new RecommendationChoiceAlternative(Identity(false), blocked.Features.Copy()) { LibraryItemId = safeItem };
        original.Choice = original.Choice with { ChosenItemId = chosenItem, Alternatives = [blocked, safe] };
        var files = new MockFileSystem();
        var path = Path.GetFullPath("capacity-dormant-comparisons.json");
        var history = new RecommendationChoiceHistory(files, path);
        var active = new HashSet<Guid> { user };
        history.Merge([original], active, now);
        Assert.True(history.Save());
        HashSet<Guid>? unavailable = null;
        if (capacityWithheld)
        {
            var identity = physicalAlias ? TrainingExample.CreateLibraryObservationId(user, blockedItem) : blocked.ObservationId;
            unavailable = [identity];
        }
        var current = original.Copy(null);
        var fitting = history.Merge([current], active, now,
            scope: new RecommendationChoiceHistory.ReplayScope(new HashSet<(Guid, Guid)> { (user, original.ObservationId), (user, safe.ObservationId) }, (_, _) => true, (_, item, _) => item != blockedItem), unavailableIdentities: unavailable);
        Assert.Equal(safe.ObservationId, Assert.Single(Assert.Single(fitting, row => row.Choice is not null).Choice!.Alternatives).ObservationId);
        Assert.DoesNotContain(fitting, row => row.IsContrastSample && row.ObservationId == blocked.ObservationId);
        Assert.True(history.Save());
        var restored = new RecommendationChoiceHistory(files, path).Merge([current], active, now);
        var choice = Assert.Single(restored, row => row.Choice is not null).Choice!;
        Assert.Equal(2, choice.Alternatives.Length);
        Assert.Equal(original.Choice.RecommendedAtUtc, choice.RecommendedAtUtc);
        Assert.Equal(original.Choice.ChosenAtUtc, choice.ChosenAtUtc);
        Assert.Contains(choice.Alternatives, alternative => alternative.ObservationId == blocked.ObservationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapacityProtectionDoesNotOverrideKnownNegativeFeedbackOrADeletedOwner(bool removed)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var history = new RecommendationChoiceHistory();
        history.Merge([original], new HashSet<Guid> { user }, now);
        var negative = original.Copy(null);
        negative.Label = .1;
        history.Merge(removed ? [] : [negative], removed ? new HashSet<Guid>() : new HashSet<Guid> { user }, now,
            unavailableIdentities: new HashSet<Guid> { original.ObservationId });
        Assert.DoesNotContain(history.Merge([original.Copy(null)], new HashSet<Guid> { user }, now), row => row.Choice is not null || row.IsContrastSample);
    }

    [Fact]
    public void EngagementDuringAnIdentityCapacityFailureCannotReviveAfterTheLiveHistoryChanges()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var unavailable = original.Choice!.Alternatives[0];
        var engaged = new RecommendationChoiceAlternative(Identity(false), unavailable.Features.Copy());
        original.Choice = original.Choice with { Alternatives = [unavailable, engaged] };
        var files = new MockFileSystem();
        var path = Path.GetFullPath("engagement-during-capacity.json");
        var history = new RecommendationChoiceHistory(files, path);
        var active = new HashSet<Guid> { user };
        var withheld = new HashSet<Guid> { unavailable.ObservationId };
        history.Merge([original], active, now);
        var current = original.Copy(null);
        history.Merge([current], active, now, engagedTitles: new HashSet<(Guid, Guid)> { (user, engaged.ObservationId) }, unavailableIdentities: withheld);
        Assert.True(history.Save());
        var restarted = new RecommendationChoiceHistory(files, path);
        var later = restarted.Merge([current], active, now, unavailableIdentities: withheld);
        Assert.DoesNotContain(later, row => row.IsContrastSample && row.ObservationId == engaged.ObservationId);
        Assert.DoesNotContain(later, row => row.Choice?.Alternatives.Any(alternative => alternative.ObservationId == engaged.ObservationId) == true);
        var recovered = restarted.Merge([current], active, now);
        var choice = Assert.Single(recovered, row => row.Choice is not null).Choice!;
        Assert.Equal(unavailable.ObservationId, Assert.Single(choice.Alternatives).ObservationId);
        Assert.Equal(original.Choice.RecommendedAtUtc, choice.RecommendedAtUtc);
    }

    [Fact]
    public void ReplayEligibilityChecksReferencedCopiesRatherThanHashingEveryUsersEntireCatalog()
    {
        var catalog = Enumerable.Range(0, 100_000).Select(_ => Guid.NewGuid()).ToHashSet();
        var chosenItem = catalog.First();
        var alternativeItem = catalog.Last();
        var now = DateTime.UtcNow;
        var users = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToHashSet();
        var rows = users.Select(user => new TrainingExample
        {
            UserId = user, ObservationId = TrainingExample.CreateProviderObservationId(user, 77, "tv"), IsObserved = true, HasStableObservationId = true, Label = .8,
            Features = new CandidateFeatures(), GeneratedAtUtc = now.AddDays(-2), CompletionProofVersion = 1, OutcomeAtUtc = now.AddDays(-1), HasRecommendationUtilityProof = true, ChoiceProofVersion = 1,
            Choice = new RecommendationChoiceEvidence
            {
                ChosenObservationId = TrainingExample.CreateProviderObservationId(user, 77, "tv"), ChosenItemId = chosenItem,
                AvailableAtUtc = now.AddDays(-3), RecommendedAtUtc = now.AddDays(-2), ChosenAtUtc = now.AddDays(-1), ChosenFeatures = new CandidateFeatures(),
                Alternatives = [new(TrainingExample.CreateProviderObservationId(user, 88, "movie"), new CandidateFeatures()) { LibraryItemId = alternativeItem }]
            }
        }).ToArray();
        var identities = new Dictionary<Guid, (int Id, string Type)> { [chosenItem] = (77, "tv"), [alternativeItem] = (88, "movie") };
        var physicalChecks = 0;
        var identityChecks = 0;
        var history = new RecommendationChoiceHistory();
        var eligible = history.CaptureEligibleReplayTitles(rows, users,
            (_, item) => { physicalChecks++; return catalog.Contains(item); },
            (user, item, observation) => { identityChecks++; return identities.TryGetValue(item, out var key) && observation == TrainingExample.CreateProviderObservationId(user, key.Id, key.Type); },
            TestContext.Current.CancellationToken);
        Assert.Equal(100, eligible.Count);
        Assert.Equal(100, physicalChecks);
        Assert.Equal(100, identityChecks);
    }

    [Fact]
    public void AnAllowedProviderDuplicateCannotCertifyTheCapturedPhysicalCopy()
    {
        var user = Guid.NewGuid();
        var original = Guid.NewGuid();
        var duplicate = Guid.NewGuid();
        var alternative = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var chosen = TrainingExample.CreateProviderObservationId(user, 77, "tv");
        var ignored = TrainingExample.CreateProviderObservationId(user, 88, "movie");
        var row = new TrainingExample
        {
            UserId = user, ObservationId = chosen, Features = new CandidateFeatures(), IsObserved = true, HasStableObservationId = true, Label = .8, GeneratedAtUtc = now.AddDays(-2), CompletionProofVersion = 1, OutcomeAtUtc = now.AddDays(-1), HasRecommendationUtilityProof = true, ChoiceProofVersion = 1,
            Choice = new RecommendationChoiceEvidence
            {
                ChosenObservationId = chosen, ChosenItemId = original, ChosenFeatures = new CandidateFeatures(), AvailableAtUtc = now.AddDays(-3), RecommendedAtUtc = now.AddDays(-2), ChosenAtUtc = now.AddDays(-1),
                Alternatives = [new(ignored, new CandidateFeatures()) { LibraryItemId = alternative }]
            }
        };
        var allowed = new HashSet<Guid> { duplicate, alternative };
        var identities = new Dictionary<Guid, (int Id, string Type)> { [original] = (77, "tv"), [duplicate] = (77, "tv"), [alternative] = (88, "movie") };
        bool Physical(Guid _, Guid item) => allowed.Contains(item);
        bool Identity(Guid owner, Guid item, Guid observation) => identities.TryGetValue(item, out var key) && observation == TrainingExample.CreateProviderObservationId(owner, key.Id, key.Type);
        var history = new RecommendationChoiceHistory();
        var eligible = history.CaptureEligibleReplayTitles([row], new HashSet<Guid> { user }, Physical, Identity, TestContext.Current.CancellationToken);
        Assert.DoesNotContain((user, chosen), eligible);
        Assert.Contains((user, ignored), eligible);
        Assert.DoesNotContain(history.Merge([row], new HashSet<Guid> { user }, now, scope: new RecommendationChoiceHistory.ReplayScope(eligible, Physical, Identity)), example => example.Choice is not null || example.IsContrastSample);
        Assert.Equal(original, row.Choice!.ChosenItemId);
    }

    [Fact]
    public void RemovedOwnersArePrunedBeforeAnyActiveProfilePermissionLookup()
    {
        var now = DateTime.UtcNow;
        var removed = Guid.NewGuid();
        var active = Guid.NewGuid();
        var original = Observation(removed, Identity(false), now, true);
        original.Choice = original.Choice! with
        {
            ChosenItemId = Guid.NewGuid(),
            Alternatives = original.Choice.Alternatives.Select(alternative => alternative with { LibraryItemId = Guid.NewGuid() }).ToImmutableArray()
        };
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("removed-owner-choices.json");
        var history = new RecommendationChoiceHistory(fs, path);
        history.Merge([original], new HashSet<Guid> { removed }, now);
        Assert.True(history.Save());
        var permissions = new Dictionary<Guid, HashSet<Guid>> { [active] = new HashSet<Guid>() };
        Assert.Empty(history.Merge(
            [],
            new HashSet<Guid> { active },
            now,
            scope: new RecommendationChoiceHistory.ReplayScope(CanUseLibraryItem: (user, item) => permissions[user].Contains(item), CanUseCapturedItem: (user, item, _) => permissions[user].Contains(item))));
        Assert.True(history.Save());
        var restarted = new RecommendationChoiceHistory(fs, path);
        var current = original.Copy();
        current.Choice = null;
        Assert.DoesNotContain(restarted.Merge([current], new HashSet<Guid> { removed }, now), row => row.Choice is not null || row.IsContrastSample);
    }

    [Fact]
    public void MissingLegacyPhysicalIdsStayDormantAcrossSavingRatherThanUsingAnAccessibleDuplicateOrErasingEvidence()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("legacy-physical-choice.json");
        var history = new RecommendationChoiceHistory(fs, path);
        history.Merge([original], new HashSet<Guid> { user }, now);
        Assert.True(history.Save());
        var before = fs.File.ReadAllText(path);
        var current = original.Copy();
        current.Choice = null;
        var eligible = new HashSet<(Guid User, Guid Title)> { (user, original.ObservationId), (user, original.Choice!.Alternatives[0].ObservationId) };
        var fitting = history.Merge([current], new HashSet<Guid> { user }, now, scope: new RecommendationChoiceHistory.ReplayScope(eligible, (_, _) => true));
        Assert.DoesNotContain(fitting, row => row.Choice is not null || row.IsContrastSample);
        Assert.True(history.Save());
        Assert.Equal(before, fs.File.ReadAllText(path));
        var restarted = new RecommendationChoiceHistory(fs, path);
        Assert.DoesNotContain(restarted.Merge([current], new HashSet<Guid> { user }, now, scope: new RecommendationChoiceHistory.ReplayScope(eligible, (_, _) => true)), row => row.Choice is not null || row.IsContrastSample);
    }
    [Fact]
    public void UnchosenPlaylistAlternativeKeepsItsRelativeSignalAcrossLaterRunsWithoutBecomingAPermanentBan()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var alternative = Assert.Single(original.Choice!.Alternatives);
        var history = new RecommendationChoiceHistory();
        history.Merge([original], new HashSet<Guid> { user }, now);
        foreach (var run in Enumerable.Range(1, 3))
        {
            var current = Observation(user, original.ObservationId, now.AddDays(run), false);
            var merged = history.Merge([current], new HashSet<Guid> { user }, now.AddDays(run));
            var retained = Assert.Single(merged, row => row.IsContrastSample && row.ObservationId == alternative.ObservationId);
            Assert.False(retained.IsObserved);
            Assert.Equal(original.GeneratedAtUtc, retained.GeneratedAtUtc);
            Assert.Equal(alternative.Features.ToVector(), retained.Features.ToVector());
            Assert.Equal(.25, retained.SampleWeight);
            Assert.True(ScoringHelper.IsContentEligible(retained.Features));
        }

        var engaged = new HashSet<(Guid User, Guid Title)> { (user, alternative.ObservationId) };
        var changed = history.Merge([Observation(user, original.ObservationId, now.AddDays(4), false)], new HashSet<Guid> { user }, now.AddDays(4), engaged);
        Assert.DoesNotContain(changed, row => row.IsContrastSample && row.ObservationId == alternative.ObservationId);
        Assert.True(ScoringHelper.IsContentEligible(alternative.Features));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalChoicePersistenceBoundsItsWaitKeepsOneWriterAndDoesNotLoseNewerGenerations(bool cancel)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var firstRow = Observation(user, Identity(false), now, true);
        var secondRow = Observation(user, Identity(false), now, true);
        var fs = new Mock<IFileSystem>();
        var file = new Mock<IFile>();
        fs.SetupGet(value => value.File).Returns(file.Object);
        fs.SetupGet(value => value.Directory).Returns(new Mock<IDirectory>().Object);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        file.Setup(value => value.WriteAllBytes(It.IsAny<string>(), It.IsAny<byte[]>())).Callback(() =>
        {
            started.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        });
        file.Setup(value => value.Move(It.IsAny<string>(), It.IsAny<string>(), true)).Callback(() => persisted.TrySetResult());
        var waitClock = new Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.ControlledWaitTimeProvider();
        var history = new RecommendationChoiceHistory(fs.Object, Path.GetFullPath("bounded-choice-writer.json"))
        {
            WaitTimeProvider = waitClock
        };
        history.Merge([firstRow], new HashSet<Guid> { user }, now);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = history.SaveAsync(cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
            else
            {
                waitClock.ExpireDeadlines();
                Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }

            history.Merge([firstRow, secondRow], new HashSet<Guid> { user }, now);
            var pendingWait = history.SaveAsync(TestContext.Current.CancellationToken);
            waitClock.ExpireDeadlines();
            Assert.False(await pendingWait.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            file.Verify(value => value.WriteAllBytes(It.IsAny<string>(), It.IsAny<byte[]>()), Times.Once);
            var joining = history.SaveAsync(TestContext.Current.CancellationToken);
            release.Set();
            Assert.False(await joining);
            await persisted.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.True(await history.SaveAsync(TestContext.Current.CancellationToken));
            file.Verify(value => value.WriteAllBytes(It.IsAny<string>(), It.Is<byte[]>(bytes => System.Text.Encoding.UTF8.GetString(bytes).Contains(secondRow.ObservationId.ToString(), StringComparison.OrdinalIgnoreCase))), Times.Once);
        }
        finally
        {
            release.Set();
            await persisted.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task OptionalChoiceAsyncPersistenceHonorsPreCancellationAndAbsentStorage()
    {
        var history = new RecommendationChoiceHistory();
        Assert.False(await history.SaveAsync(TestContext.Current.CancellationToken));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => history.SaveAsync(cancellation.Token));
    }
    [Fact]
    public void SplittingAnAgedChoiceCannotRemoveAnOtherwiseEligibleOrganicObservation()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var id = Identity(false);
        var original = Observation(user, id, now.AddDays(-538), true);
        var history = new RecommendationChoiceHistory();
        history.Merge([original], new HashSet<Guid> { user }, now.AddDays(-537));
        var current = Observation(user, id, now.AddDays(-537), false);
        current.SampleWeight = .7;
        Assert.True(original.ComputeEffectiveWeight(now) >= LearnedScoringStrategy.MinSampleWeight);
        Assert.True(current.ComputeEffectiveWeight(now) >= LearnedScoringStrategy.MinSampleWeight);
        var result = history.Merge([current], new HashSet<Guid> { user }, now);
        Assert.Same(current, Assert.Single(result));
        Assert.Equal(.7, current.SampleWeight);
        Assert.Single(TrainingMath.FilterEffectiveExamples(result, now, LearnedScoringStrategy.MinSampleWeight));
    }

    [Theory]
    [InlineData(0, false, 8)]
    [InlineData(0, true, 8)]
    [InlineData(180, true, 6)]
    public void ReplayedChoicesShareOneOpportunityContrastLimitAndBudgetEvenWithFreshOverlap(int age, bool fresh, int limit)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var alternatives = Enumerable.Range(0, 20).Select(_ => new RecommendationChoiceAlternative(Identity(false), new CandidateFeatures { GenreSimilarity = .9 })).ToImmutableArray();
        var originals = Enumerable.Range(0, 7).Select(_ => Observation(user, Identity(false), now, true)).ToArray();
        foreach (var row in originals) row.Choice = row.Choice! with { Alternatives = alternatives };
        var history = new RecommendationChoiceHistory();
        history.Merge(originals, new HashSet<Guid> { user }, now);
        var current = originals.Select(row => Observation(user, row.ObservationId, now.AddDays(age), false)).ToList();
        if (fresh)
        {
            current[0] = originals[0].Copy();
            current.AddRange(alternatives.Take(8).Select(alternative => new TrainingExample
            {
                UserId = user, ObservationId = alternative.ObservationId, HasStableObservationId = true, IsObserved = false, IsContrastSample = true,
                GeneratedAtUtc = originals[0].GeneratedAtUtc, SampleWeight = .25 / 8, Label = .05, Features = alternative.Features.Copy()
            }));
        }

        var reference = now.AddDays(age);
        var result = history.Merge(current, new HashSet<Guid> { user }, reference);
        var contrasts = result.Where(row => row.IsContrastSample).ToArray();
        Assert.Equal(limit, contrasts.Length);
        Assert.Equal(limit, contrasts.Select(row => row.ObservationId).Distinct().Count());
        Assert.Equal(.25, contrasts.Sum(row => row.SampleWeight), 12);
        Assert.Equal(7, result.Count(row => row.Choice is not null));
        Assert.All(contrasts, row => Assert.Equal(originals[0].GeneratedAtUtc, row.GeneratedAtUtc));
        Assert.Equal(limit, TrainingMath.FilterEffectiveExamples(contrasts, reference, LearnedScoringStrategy.MinSampleWeight).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EngagedLibraryAliasesAreWithdrawnAfterProviderIdentityAcquisitionWithoutConflatingMovieAndTv(bool series)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var library = Guid.NewGuid();
        var libraryAlias = TrainingExample.CreateLibraryObservationId(user, library);
        var opposite = TrainingExample.CreateTitleObservationId(user, library, 123, !series);
        var original = Observation(user, Identity(false), now, true);
        original.Choice = original.Choice! with { Alternatives = [new(libraryAlias, new CandidateFeatures()), new(opposite, new CandidateFeatures())] };
        var history = new RecommendationChoiceHistory();
        history.Merge([original], new HashSet<Guid> { user }, now);
        var row = new WatchedItemInfo { ItemId = series ? Guid.NewGuid() : library, SeriesId = series ? library : null,
            ItemType = series ? "Episode" : "Movie", TmdbId = series ? 999 : 123, SeriesTmdbId = series ? 123 : 0, PlaybackPositionTicks = 10 };
        var profile = new UserWatchProfile { UserId = user, WatchedItems = [row] };
        var aliases = RecommendationChoiceBuilder.EngagedTitles(profile, new Dictionary<Guid, int> { [library] = 123 });
        Assert.Contains(libraryAlias, aliases);
        Assert.DoesNotContain(opposite, aliases);
        var result = history.Merge([Observation(user, original.ObservationId, now, false)], new HashSet<Guid> { user }, now,
            aliases.Select(alias => (user, alias)).ToHashSet());
        var choice = Assert.Single(result, item => item.Choice is not null).Choice!;
        Assert.Equal(opposite, Assert.Single(choice.Alternatives).ObservationId);
        Assert.DoesNotContain(result, item => item.IsContrastSample && item.ObservationId == libraryAlias);
    }

    [Fact]
    public void ReplayKeepsHistoricalFeaturesAgeAndItsOriginalOutcome()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var history = new RecommendationChoiceHistory();
        history.Merge([original], new HashSet<Guid> { user }, now);
        var current = Observation(user, original.ObservationId, now.AddDays(1), false);
        current.Label = .6;
        current.Features.GenreSimilarity = .9;
        var result = history.Merge([current], new HashSet<Guid> { user }, now.AddDays(1));
        var replay = Assert.Single(result, row => row.Choice is not null);
        Assert.Equal(original.Label, replay.Label);
        Assert.Equal(original.Features.ToVector(), replay.Features.ToVector());
        Assert.Equal(original.GeneratedAtUtc, replay.GeneratedAtUtc);
        Assert.Equal(.85, original.Label);
        Assert.Equal(.6, current.Label);
    }

    [Fact]
    public void ChoiceSurvivesTheNextPlaylistAndRestartWithoutChangingCurrentPredictionsOrItsAge()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var id = Identity(heldout: false);
        var original = Observation(user, id, now, choice: true);
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("choice-history.json");
        var history = new RecommendationChoiceHistory(fs, path);
        Assert.Single(history.Merge([original], new HashSet<Guid> { user }, now));
        Assert.True(history.Save());

        var current = Observation(user, id, now, choice: false);
        current.Features.GenreSimilarity = .9;
        var merged = history.Merge([current], new HashSet<Guid> { user }, now.AddDays(1));
        Assert.NotSame(current, merged[0]);
        Assert.Equal(current.Features.ToVector(), merged[0].Features.ToVector());
        Assert.Equal(1, current.SampleWeight);
        Assert.Equal(1, merged.Where(row => row.IsObserved).Sum(row => row.SampleWeight), 12);
        Assert.Equal(.9, current.Features.GenreSimilarity);
        var replay = Assert.Single(merged, row => row.Choice is not null);
        Assert.Equal(original.GeneratedAtUtc, replay.GeneratedAtUtc);
        Assert.Equal(original.Features.ToVector(), replay.Features.ToVector());
        Assert.True(Assert.Single(merged, row => !row.IsObserved).IsContrastSample);
        Assert.Equal(.25, Assert.Single(merged, row => !row.IsObserved).SampleWeight);
        replay.Features.GenreSimilarity = 0;
        Assert.True(history.Save());

        var restarted = new RecommendationChoiceHistory(fs, path);
        var afterRestart = restarted.Merge([current], new HashSet<Guid> { user }, now.AddDays(2));
        var preserved = Assert.Single(afterRestart, row => row.Choice is not null);
        Assert.Equal(.2, preserved.Features.GenreSimilarity);
        Assert.Equal(original.GeneratedAtUtc, preserved.GeneratedAtUtc);
        Assert.Equal(original.ComputeTemporalWeight(now.AddDays(2)), preserved.ComputeTemporalWeight(now.AddDays(2)), 12);
        Assert.Equal(41, preserved.Features.ToVector().Length);
    }

    [Fact]
    public void HeldOutChoiceNeverCreatesFittingComparisonsEvenWhenAlternativesBelongToTheFittingFold()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var id = Identity(heldout: true);
        var history = new RecommendationChoiceHistory();
        history.Merge([Observation(user, id, now, choice: true)], new HashSet<Guid> { user }, now);
        var replay = history.Merge([Observation(user, id, now, choice: false)], new HashSet<Guid> { user }, now.AddDays(1));
        Assert.Equal(2, replay.Count);
        Assert.All(replay, row => Assert.True(row.IsObserved));
        Assert.All(replay, row => Assert.True(row.IsPermanentHoldout));
    }

    [Theory]
    [InlineData(.85)]
    [InlineData(.1)]
    public void ACurrentlyObservedAlternativeIsWithdrawnFromReplayFittingAndAdmissionWithoutChangingActualOutcomes(double laterLabel)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var chosen = Identity(false);
        var later = Identity(false);
        var unseen = Identity(false);
        var original = Observation(user, chosen, now, true);
        original.Choice = original.Choice! with { Alternatives = [new(later, new CandidateFeatures { GenreSimilarity = .8 }), new(unseen, new CandidateFeatures { GenreSimilarity = .7 })] };
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("withdraw-engaged-choice.json");
        var history = new RecommendationChoiceHistory(fs, path);
        history.Merge([original], new HashSet<Guid> { user }, now);
        var current = Observation(user, chosen, now, false);
        var watchedLater = Observation(user, later, now, false);
        watchedLater.Label = laterLabel;
        var projected = history.Merge([current, watchedLater], new HashSet<Guid> { user }, now.AddDays(1));
        var replay = Assert.Single(projected, row => row.Choice is not null);
        Assert.Equal(unseen, Assert.Single(replay.Choice!.Alternatives).ObservationId);
        var comparison = Assert.Single(projected, row => row.IsContrastSample);
        Assert.Equal(unseen, comparison.ObservationId);
        Assert.Equal(.25, comparison.SampleWeight);
        Assert.Equal(laterLabel, Assert.Single(projected, row => row.ObservationId == later).Label);
        Assert.Equal(1, current.SampleWeight);
        Assert.Equal(1, watchedLater.SampleWeight);
        Assert.Equal(2, original.Choice.Alternatives.Length);
        Assert.Equal(original.GeneratedAtUtc, replay.GeneratedAtUtc);
        Assert.Equal(original.Features.ToVector(), replay.Features.ToVector());
        Assert.True(history.Save());
        var restarted = new RecommendationChoiceHistory(fs, path).Merge([current], new HashSet<Guid> { user }, now.AddDays(2));
        Assert.Equal(unseen, Assert.Single(Assert.Single(restarted, row => row.Choice is not null).Choice!.Alternatives).ObservationId);
        Assert.DoesNotContain(restarted, row => row.ObservationId == later);
    }

    [Fact]
    public void AChoiceWithNoRemainingUnobservedAlternativesIsWithdrawnWithoutRelabelingItsWatch()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var chosen = Identity(false);
        var original = Observation(user, chosen, now, true);
        var alternative = original.Choice!.Alternatives[0].ObservationId;
        var history = new RecommendationChoiceHistory();
        history.Merge([original], new HashSet<Guid> { user }, now);
        var current = new[] { Observation(user, chosen, now, false), Observation(user, alternative, now, false) };
        var result = history.Merge(current, new HashSet<Guid> { user }, now);
        Assert.Equal(2, result.Count);
        Assert.All(result, row => { Assert.True(row.IsObserved); Assert.Null(row.Choice); Assert.Equal(.85, row.Label); });
        Assert.All(current, row => Assert.Equal(1, row.SampleWeight));
    }

    [Fact]
    public void AnUnfinishedKnownEngagementAlsoCannotReceiveAReplayContrast()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var alternative = original.Choice!.Alternatives[0].ObservationId;
        var history = new RecommendationChoiceHistory();
        history.Merge([original], new HashSet<Guid> { user }, now);
        var result = history.Merge([Observation(user, original.ObservationId, now, false)], new HashSet<Guid> { user }, now,
            new HashSet<(Guid, Guid)> { (user, alternative) });
        var observation = Assert.Single(result);
        Assert.Null(observation.Choice);
        Assert.False(observation.IsContrastSample);
    }

    [Fact]
    public void IndependentChosenTitlesAccumulateAcrossDifferentPlaylistGenerations()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var first = Identity(heldout: true);
        var second = Identity(heldout: true);
        var history = new RecommendationChoiceHistory();
        history.Merge([Observation(user, first, now, choice: true)], new HashSet<Guid> { user }, now);
        history.Merge([Observation(user, first, now, choice: false), Observation(user, second, now, choice: true)], new HashSet<Guid> { user }, now);
        var result = history.Merge([Observation(user, first, now, choice: false), Observation(user, second, now, choice: false)], new HashSet<Guid> { user }, now.AddDays(1));
        Assert.Equal(2, result.Count(row => row.Choice is not null));
        Assert.Equal(2, result.Select(row => row.ObservationId).Distinct().Count());
    }

    [Fact]
    public void PersistedChoicesProvideIndependentAdmissionSupportAfterTheOriginalPlaylistsAreGone()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var observed = Enumerable.Range(0, 40).Select(_ => Observation(user, Identity(heldout: true), now, choice: true)).ToArray();
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("choice-admission-history.json");
        var history = new RecommendationChoiceHistory(fs, path);
        history.Merge(observed, new HashSet<Guid> { user }, now);
        Assert.True(history.Save());
        var current = observed.Select(row => Observation(user, row.ObservationId, now, choice: false)).ToArray();
        var replayed = new RecommendationChoiceHistory(fs, path).Merge(current, new HashSet<Guid> { user }, now);
        var choices = replayed.Where(row => row.Choice is not null).ToArray();
        var heuristic = new Mock<IScoringStrategy>();
        heuristic.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns(.4);
        var learned = new Mock<IScoringStrategy>();
        learned.Setup(value => value.Score(It.IsAny<CandidateFeatures>())).Returns((CandidateFeatures features) => features.GenreSimilarity < .5 ? .9 : .1);
        var decision = EnsembleAdmissionEvaluator.Evaluate(choices.Take(20).ToArray(), choices.Skip(20).ToArray(), new(heuristic.Object, learned.Object), now, .75, 0);
        Assert.True(decision.Accepted);
        Assert.Equal("AcceptedChoiceRanking", decision.Reason);
        Assert.Equal(20, decision.Evidence.AcceptanceTitles);
        Assert.All(choices, row => Assert.Equal(now.AddDays(-3), row.GeneratedAtUtc));
    }

    [Fact]
    public void NewPublicationCannotCreateEvidenceAndCurrentDislikesOrRemovedUsersWithdrawOldChoices()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var id = Identity(heldout: false);
        var history = new RecommendationChoiceHistory();
        var noChoice = Observation(user, id, now, choice: false);
        Assert.Single(history.Merge([noChoice], new HashSet<Guid> { user }, now));
        history.Merge([Observation(user, id, now, choice: true)], new HashSet<Guid> { user }, now);
        var dislike = Observation(user, id, now, choice: false);
        dislike.Label = .1;
        Assert.Single(history.Merge([dislike], new HashSet<Guid> { user }, now));
        Assert.Single(history.Merge([noChoice], new HashSet<Guid> { user }, now));
        history.Merge([Observation(user, id, now, choice: true)], new HashSet<Guid> { user }, now);
        Assert.Empty(history.Merge([], new HashSet<Guid>(), now));
        Assert.Single(history.Merge([noChoice], new HashSet<Guid> { user }, now));
    }

    [Fact]
    public void RepeatedPublicationDoesNotRenewAnOldChoiceOrKeepIneffectiveEvidenceForever()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var id = Identity(heldout: false);
        var history = new RecommendationChoiceHistory();
        var choice = Observation(user, id, now, choice: true);
        history.Merge([choice], new HashSet<Guid> { user }, now);
        history.Merge([choice], new HashSet<Guid> { user }, now.AddDays(10));
        Assert.Single(history.Merge([Observation(user, id, now, choice: false)], new HashSet<Guid> { user }, now.AddYears(3)));
    }

    [Theory]
    [InlineData(60, 8)]
    [InlineData(180, 6)]
    [InlineData(400, 1)]
    [InlineData(450, 0)]
    public void ReplayedChoiceComparisonsRemainEligibleWithoutInflatingTheirBudgetOrRenewingTheirAge(int age, int expectedCount)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var id = Identity(false);
        var choice = Observation(user, id, now, true);
        choice.Choice = choice.Choice! with
        {
            Alternatives = Enumerable.Range(0, 20).Select(_ => new RecommendationChoiceAlternative(Identity(false), new CandidateFeatures { GenreSimilarity = .9 })).ToImmutableArray()
        };
        var history = new RecommendationChoiceHistory();
        history.Merge([choice], new HashSet<Guid> { user }, now);
        var reference = now.AddDays(age);
        var contrasts = history.Merge([Observation(user, id, now, false)], new HashSet<Guid> { user }, reference).Where(row => row.IsContrastSample).ToArray();
        Assert.Equal(expectedCount, contrasts.Length);
        Assert.Equal(expectedCount > 0 ? .25 : 0, contrasts.Sum(row => row.SampleWeight), 12);
        Assert.All(contrasts, row => Assert.Equal(choice.GeneratedAtUtc, row.GeneratedAtUtc));
        Assert.Equal(contrasts.Length, TrainingMath.FilterEffectiveExamples(contrasts, reference, LearnedScoringStrategy.MinSampleWeight).Count);
    }

    [Fact]
    public void PersistenceFailuresKeepRealInMemoryChoicesAndCorruptOrWrongSchemaFilesAreOptional()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var id = Identity(heldout: false);
        var path = Path.GetFullPath("choice-history-failure.json");
        var fs = new Mock<IFileSystem>();
        var file = new Mock<IFile>();
        fs.SetupGet(value => value.File).Returns(file.Object);
        fs.SetupGet(value => value.Directory).Returns(new Mock<IDirectory>().Object);
        file.Setup(value => value.WriteAllBytes(It.IsAny<string>(), It.IsAny<byte[]>())).Throws(new IOException("read-only"));
        var history = new RecommendationChoiceHistory(fs.Object, path);
        history.Merge([Observation(user, id, now, choice: true)], new HashSet<Guid> { user }, now);
        Assert.False(history.Save());
        Assert.Contains(history.Merge([Observation(user, id, now, choice: false)], new HashSet<Guid> { user }, now), row => row.Choice is not null);

        var memory = new MockFileSystem();
        foreach (var data in new[] { "bad json", "null", "{\"featureCount\":42,\"examples\":[]}" })
        {
            memory.AddFile(path, data);
            var restored = new RecommendationChoiceHistory(memory, path);
            Assert.Single(restored.Merge([Observation(user, id, now, choice: false)], new HashSet<Guid> { user }, now));
        }

        Assert.False(new RecommendationChoiceHistory(memory, "relative.json").Save());
        Assert.False(new RecommendationChoiceHistory().Save());
    }

    [Fact]
    public void ChoiceReplayPreservesPredictionBoundaryWhenOutcomeAgesFromItsActualDate()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, choice: true);
        original.PredictionAtUtc = original.GeneratedAtUtc;
        original.GeneratedAtUtc = original.Choice!.ChosenAtUtc;
        var files = new MockFileSystem();
        var path = Path.Join(Path.GetTempPath(), "choice-outcome-clock.json");
        var history = new RecommendationChoiceHistory(files, path);
        history.Merge([original], new HashSet<Guid> { user }, now);
        Assert.True(history.Save());
        var replayed = new RecommendationChoiceHistory(files, path).Merge([original.Copy(null)], new HashSet<Guid> { user }, now);
        var choice = Assert.Single(replayed, row => row.IsObserved && row.Choice is not null);
        Assert.NotNull(choice.Choice);
        Assert.Equal(original.Choice.RecommendedAtUtc, choice.PredictionAtUtc);
        Assert.Equal(original.Choice.ChosenAtUtc, choice.GeneratedAtUtc);
        Assert.Equal(original.ObservationId, Assert.Single(replayed.Where(row => row.IsObserved).Select(row => row.ObservationId).Distinct()));
        Assert.Equal(original.SampleWeight, replayed.Where(row => row.IsObserved).Sum(row => row.SampleWeight));
    }

    [Fact]
    public void QualifiedLibraryContrastsRetainTheirPredictionClockAndAcquisitionOrigin()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, choice: true);
        var alternative = original.Choice!.Alternatives[0];
        var contrast = new TrainingExample
        {
            UserId = user, ObservationId = alternative.ObservationId, HasStableObservationId = true,
            IsContrastSample = true, IsObserved = false, Label = .2, Features = alternative.Features.Copy(),
            GeneratedAtUtc = original.Choice.RecommendedAtUtc
        };
        var merged = new RecommendationChoiceHistory().Merge([original, contrast], new HashSet<Guid> { user }, now);
        var retained = Assert.Single(merged, row => row.IsContrastSample);
        Assert.Equal(PredictionOrigin.Library, retained.PredictionOrigin);
        Assert.Equal(original.Choice.RecommendedAtUtc, retained.PredictionAtUtc);
        Assert.Null(retained.OutcomeAtUtc);
    }

    private static TrainingExample Observation(Guid user, Guid id, DateTime now, bool choice, int completionProofVersion = 1, Guid? completionEpoch = null)
    {
        var features = new CandidateFeatures { HasGenreEvidence = true, GenreSimilarity = .2, TagSimilarity = .8 };
        return new TrainingExample
        {
            UserId = user, ObservationId = id, HasStableObservationId = true, IsObserved = true,
            Label = .85, GeneratedAtUtc = now.AddDays(-3), Features = features,
            CompletionProofVersion = completionProofVersion, OutcomeAtUtc = now.AddDays(-2), CompletionEpoch = completionEpoch ?? user,
            HasRecommendationUtilityProof = true,
            ChoiceProofVersion = 1,
            Choice = choice
                ? new RecommendationChoiceEvidence
                {
                    ChosenObservationId = id, RecommendedAtUtc = now.AddDays(-3), ChosenAtUtc = now.AddDays(-2), AvailableAtUtc = now.AddDays(-10),
                    ChosenFeatures = features.Copy(), Alternatives = [new(Identity(heldout: false), new CandidateFeatures { HasGenreEvidence = true, GenreSimilarity = .9 })]
                }
                : null
        };
    }

    [Fact]
    public void LegacyCompletedChoiceTimesCannotBecomeFreshProofAfterRestartOrCurrentMerge()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var json = System.Text.Json.JsonSerializer.Serialize(original).Replace("\"CompletionProofVersion\":1,", string.Empty, StringComparison.Ordinal);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<TrainingExample>(json)!;
        Assert.Equal(0, legacy.CompletionProofVersion);
        var path = Path.Join(Path.GetTempPath(), "legacy-completed-choice.json");
        var file = System.Text.Json.JsonSerializer.Serialize(new { FeatureCount = CandidateFeatures.FeatureCount, Examples = new[] { legacy } }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options);
        var files = new MockFileSystem();
        files.AddFile(path, new MockFileData(file));
        var history = new RecommendationChoiceHistory(files, path);
        var merged = history.Merge([legacy], new HashSet<Guid> { user }, now);
        Assert.DoesNotContain(merged, row => row.Choice is not null || row.IsContrastSample);
        Assert.Equal(legacy.ObservationId, Assert.Single(merged).ObservationId);
        Assert.Equal(legacy.Features.ToVector(), Assert.Single(merged).Features.ToVector());
        Assert.Equal(legacy.GeneratedAtUtc, Assert.Single(merged).GeneratedAtUtc);
        Assert.True(Assert.Single(merged).HasUnknownOutcomeAge);
        Assert.Null(Assert.Single(merged).FittingOpportunity);
        Assert.True(Assert.Single(merged).ComputeEffectiveWeight(now) >= LearnedScoringStrategy.MinSampleWeight);
        Assert.Null(Assert.Single(merged).OutcomeAtUtc);
        Assert.NotNull(legacy.Choice);
        Assert.Equal(file, files.File.ReadAllText(path));
        Assert.True(history.Save());
        using var saved = System.Text.Json.JsonDocument.Parse(files.File.ReadAllText(path));
        var archived = System.Text.Json.JsonSerializer.Deserialize<TrainingExample>(saved.RootElement.GetProperty("examples")[0].GetRawText(), Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options)!;
        Assert.Equal(0, archived.CompletionProofVersion);
        Assert.Equal(legacy.ObservationId, archived.ObservationId);
        Assert.Equal(legacy.Choice.ChosenAtUtc, archived.Choice!.ChosenAtUtc);
    }

    private static Guid Identity(bool heldout)
    {
        Guid id;
        do { id = Guid.NewGuid(); } while (new TrainingExample { Features = new CandidateFeatures(), ObservationId = id, HasStableObservationId = true }.IsPermanentHoldout != heldout);
        return id;
    }

    [Theory]
    [InlineData(.85, .6)]
    [InlineData(.85, .7)]
    [InlineData(1, .6)]
    [InlineData(1, .7)]
    public void ReplayedDatedChoiceDoesNotBorrowAnUndatedCurrentOpinion(double originalLabel, double currentLabel)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        TrainingExample[] Slice(bool calibration) => Enumerable.Range(0, 24).Select(_ =>
        {
            Guid id;
            do { id = Identity(true); } while (((System.Security.Cryptography.SHA256.HashData(id.ToByteArray())[0] & 1) == 0) != calibration);
            var row = Observation(user, id, now, true);
            row.Label = originalLabel;
            row.PredictionAtUtc = row.Choice!.RecommendedAtUtc;
            return row;
        }).ToArray();
        var calibration = Slice(true);
        var originals = Slice(false);
        var current = originals.Select(original => new TrainingExample
        {
            Features = new CandidateFeatures { HasGenreEvidence = true, GenreSimilarity = .9 }, UserId = user,
            ObservationId = original.ObservationId, HasStableObservationId = true, Label = currentLabel,
            GeneratedAtUtc = now.AddDays(-1), HasUnknownOutcomeAge = true
        }).ToArray();
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "dated-choice-undated-opinion.json"));
        var history = new RecommendationChoiceHistory(files, path);
        history.Merge(originals, new HashSet<Guid> { user }, now);
        Assert.True(history.Save());
        var heuristic = new Mock<IScoringStrategy>();
        heuristic.Setup(strategy => strategy.Score(It.IsAny<CandidateFeatures>())).Returns(.4);
        var learned = new Mock<IScoringStrategy>();
        learned.Setup(strategy => strategy.Score(It.IsAny<CandidateFeatures>())).Returns<CandidateFeatures>(features => features.GenreSimilarity < .5 ? .9 : .1);
        var models = new AdmissionModels(heuristic.Object, learned.Object);
        for (var generation = 0; generation < 2; generation++)
        {
            history = new RecommendationChoiceHistory(files, path);
            var reference = now.AddDays(generation);
            var merged = history.Merge(current, new HashSet<Guid> { user }, reference);
            Assert.Equal(48, merged.Count);
            Assert.All(merged, row =>
            {
                Assert.True(row.IsObserved);
                Assert.True(row.IsPermanentHoldout);
                Assert.Equal(1, System.Security.Cryptography.SHA256.HashData(row.ObservationId.ToByteArray())[0] & 1);
                Assert.True(row.ComputeEffectiveWeight(reference) >= LearnedScoringStrategy.MinSampleWeight);
            });
            foreach (var original in originals)
            {
                var views = merged.Where(row => row.ObservationId == original.ObservationId).ToArray();
                var replay = Assert.Single(views, row => row.Choice is not null);
                var opinion = Assert.Single(views, row => row.Choice is null);
                Assert.Equal(originalLabel, replay.Label);
                Assert.Equal(original.OutcomeAtUtc, replay.OutcomeAtUtc);
                Assert.Equal(original.PredictionAtUtc, replay.PredictionAtUtc);
                Assert.Equal(original.GeneratedAtUtc, replay.GeneratedAtUtc);
                Assert.Equal(original.Features.ToVector(), replay.Features.ToVector());
                Assert.Equal(original.Choice!.RecommendedAtUtc, replay.Choice!.RecommendedAtUtc);
                Assert.Equal(original.Choice.ChosenAtUtc, replay.Choice.ChosenAtUtc);
                Assert.Equal(1, replay.CompletionProofVersion);
                Assert.Equal(original.CompletionEpoch, replay.CompletionEpoch);
                Assert.Equal(1, replay.ChoiceProofVersion);
                Assert.True(replay.HasRecommendationUtilityProof);
                Assert.False(replay.HasUnknownOutcomeAge);
                Assert.Equal(currentLabel, opinion.Label);
                Assert.True(opinion.HasUnknownOutcomeAge);
                Assert.Null(opinion.OutcomeAtUtc);
                Assert.False(opinion.HasRecommendationUtilityProof);
                Assert.Equal(0, opinion.CompletionProofVersion);
                Assert.Equal(0, opinion.ChoiceProofVersion);
                Assert.InRange(opinion.ComputeTemporalWeight(reference), .25, .5);
                Assert.Equal(1, views.Sum(row => row.SampleWeight));
            }

            var block = EnsembleAdmissionEvaluator.SelectEvaluationBlock(merged, reference);
            Assert.Equal(24, block.Length);
            Assert.All(block, row => Assert.Equal(originalLabel, row.Label));
            var baseline = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, merged.Where(row => row.Choice is not null).ToArray(), models, reference, (.75, 0), null)!;
            var reserved = new HashSet<Guid>();
            var decision = EnsembleAdmissionEvaluator.Evaluate(calibration, block, models, reference, .75, 0,
                ids => { reserved.UnionWith(ids); return null; });
            Assert.True(decision.Accepted);
            Assert.Equal("AcceptedChoiceRanking", decision.Reason);
            Assert.Equal(baseline.Utility, decision.Utility);
            Assert.Equal(baseline.Candidate, decision.Candidate);
            Assert.Equal(originals.Select(row => row.ObservationId).Order(), reserved.Order());
            Assert.Equal(reserved.Order(), decision.ExaminedObservationIds.Order());
            var raw = ChoiceRankingAdmissionEvaluator.Evaluate(calibration, merged, models, reference, (.75, 0), null)!;
            Assert.Equal(baseline.Utility, raw.Utility);
            Assert.Equal(baseline.Candidate, raw.Candidate);
            Assert.All(current, row => { Assert.Equal(currentLabel, row.Label); Assert.True(row.HasUnknownOutcomeAge); Assert.Equal(1, row.SampleWeight); });
            Assert.All(originals, row => { Assert.Equal(originalLabel, row.Label); Assert.Equal(1, row.SampleWeight); });
            Assert.True(history.Save());
        }
    }

    [Theory]
    [InlineData("chosenFeatures")]
    [InlineData("alternative")]
    [InlineData("alternativeFeatures")]
    public void DamagedOptionalNestedArchiveCannotDiscardHealthyLegacyHistory(string damagedField)
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var healthy = Observation(user, Identity(false), now, true, completionProofVersion: 0);
        var bad = Observation(user, Identity(false), now, true, completionProofVersion: 0);
        var options = Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options;
        var json = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new { FeatureCount = CandidateFeatures.FeatureCount, Examples = new[] { bad, healthy } }, options))!;
        var choice = json["examples"]![0]!["choice"]!;
        if (damagedField == "chosenFeatures") { choice["chosenFeatures"] = null; }
        else if (damagedField == "alternative") { choice["alternatives"]![0] = null; }
        else { choice["alternatives"]![0]!["features"] = null; }
        var path = Path.Join(Path.GetTempPath(), "optional-nested-choices.json");
        var files = new MockFileSystem();
        files.AddFile(path, new MockFileData(json.ToJsonString(options)));
        var history = new RecommendationChoiceHistory(files, path);
        Assert.True(history.Save());
        using var saved = System.Text.Json.JsonDocument.Parse(files.File.ReadAllText(path));
        var rows = saved.RootElement.GetProperty("examples").EnumerateArray().ToArray();
        Assert.Contains(rows, row => row.GetProperty("observationId").GetGuid() == healthy.ObservationId);
        Assert.DoesNotContain(rows, row => row.GetProperty("observationId").GetGuid() == bad.ObservationId);
    }

    [Fact]
    public void SameEpochArchiveUpgradesAnEqualTimeFittingFallbackWithoutLosingProof()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        Guid? source = null;
        var history = new RecommendationChoiceHistory { CompletionSourceEpoch = () => source };
        history.Merge([original], new HashSet<Guid> { user }, now);
        var fallback = new TrainingExample
        {
            UserId = original.UserId, ObservationId = original.ObservationId,
            HasStableObservationId = original.HasStableObservationId, IsObserved = original.IsObserved,
            Features = original.Features.Copy(), Label = original.Label, SampleWeight = original.SampleWeight,
            GeneratedAtUtc = original.GeneratedAtUtc, PredictionAtUtc = original.Choice!.RecommendedAtUtc,
            PredictionOrigin = original.PredictionOrigin,
            CompletionProofVersion = 0, CompletionEpoch = null, OutcomeAtUtc = null,
            HasUnknownOutcomeAge = true, HasRecommendationUtilityProof = false, ChoiceProofVersion = 0,
            FittingOpportunity = original.Choice.Copy()
        };
        Assert.Contains(history.Merge([fallback], new HashSet<Guid> { user }, now), row => row.FittingOpportunity is not null);
        source = user;
        var merged = history.Merge([original.Copy(null)], new HashSet<Guid> { user }, now);
        Assert.Contains(merged, row => row.Choice is not null && row.CompletionProofVersion == 1);
        var restored = Assert.Single(merged, row => row.Choice is not null);
        Assert.Equal(original.Choice.ChosenAtUtc, restored.Choice!.ChosenAtUtc);
        Assert.Equal(original.Choice.ChosenFeatures.ToVector(), restored.Choice.ChosenFeatures.ToVector());
    }

    [Fact]
    public void AnUnmergedArchiveCannotDisappearBehindANewerGenuineCaptureFromAnotherEpoch()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        var newerEpoch = Guid.NewGuid();
        var newer = Observation(user, original.ObservationId, now.AddDays(1), true, completionEpoch: newerEpoch);
        Guid? source = null;
        var history = new RecommendationChoiceHistory { CompletionSourceEpoch = () => source };
        history.Merge([original], new HashSet<Guid> { user }, now);
        source = newerEpoch;
        Assert.Contains(history.Merge([newer], new HashSet<Guid> { user }, now), row => row.Choice?.ChosenAtUtc == newer.Choice!.ChosenAtUtc);
        source = user;
        history.Merge([original.WithUncertifiedCompletion()], new HashSet<Guid> { user }, now);
        var restored = history.Merge([original.WithUncertifiedCompletion()], new HashSet<Guid> { user }, now);
        Assert.Contains(restored, row => row.Choice?.ChosenAtUtc == original.Choice!.ChosenAtUtc);
        source = newerEpoch;
        history.Merge([newer.WithUncertifiedCompletion()], new HashSet<Guid> { user }, now);
        var restoredNewer = history.Merge([newer.WithUncertifiedCompletion()], new HashSet<Guid> { user }, now);
        Assert.Contains(restoredNewer, row => row.Choice?.ChosenAtUtc == newer.Choice!.ChosenAtUtc);
    }

    [Fact]
    public void UnavailableOrChangedCompletionEpochCannotRenewOldChoiceButOriginalCapturesRemainIntact()
    {
        var now = DateTime.UtcNow;
        var user = Guid.NewGuid();
        var original = Observation(user, Identity(false), now, true);
        Guid? source = user;
        var history = new RecommendationChoiceHistory { CompletionSourceEpoch = () => source };
        history.Merge([original], new HashSet<Guid> { user }, now);
        source = null;
        var unknown = history.Merge([original.Copy(null)], new HashSet<Guid> { user }, now);
        Assert.DoesNotContain(unknown, row => row.Choice is not null || row.IsContrastSample);
        Assert.All(unknown, row =>
        {
            Assert.Equal(original.GeneratedAtUtc, row.GeneratedAtUtc);
            Assert.Null(row.OutcomeAtUtc);
            Assert.True(row.HasUnknownOutcomeAge);
            Assert.False(row.HasRecommendationUtilityProof);
            Assert.Null(row.FittingOpportunity);
            Assert.True(row.ComputeEffectiveWeight(now) >= LearnedScoringStrategy.MinSampleWeight);
        });
        source = user;
        var restored = history.Merge([original.Copy(null)], new HashSet<Guid> { user }, now);
        Assert.Contains(restored, row => row.Choice is not null);
        source = Guid.NewGuid();
        var clockFault = history.Merge([original.Copy(null)], new HashSet<Guid> { user }, now);
        Assert.DoesNotContain(clockFault, row => row.Choice is not null || row.IsContrastSample);
        Assert.Equal(original.ObservationId, Assert.Single(clockFault).ObservationId);
        Assert.Equal(now.AddDays(-3), original.GeneratedAtUtc);
        Assert.Equal(now.AddDays(-2), original.OutcomeAtUtc);
        Assert.NotNull(original.Choice);
    }
}
