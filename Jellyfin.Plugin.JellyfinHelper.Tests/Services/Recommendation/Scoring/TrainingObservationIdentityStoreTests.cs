using System.IO.Abstractions.TestingHelpers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Scoring;

/// <summary>Permanent title-role bindings and conservative persistence/migration failures.</summary>
public sealed class TrainingObservationIdentityStoreTests
{
    private static readonly Guid User = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Item = Guid.Parse("00000001-0000-0000-0000-000000000000");
    private static readonly DateTime EvidenceAt = DateTime.UtcNow.AddDays(-1);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AMalformedFittingSnapshotCannotPublishComparisonsOrEraseTheObservedPreference(int malformed)
    {
        var chosen = TrainingExample.CreateLibraryObservationId(User, Item);
        var other = Guid.NewGuid();
        var row = FittingExample(chosen, Item, TrainingExample.CreateLibraryObservationId(User, other), other);
        row.FittingOpportunity = malformed switch
        {
            0 => row.FittingOpportunity! with { Alternatives = default },
            1 => row.FittingOpportunity! with { ChosenFeatures = null! },
            _ => row.FittingOpportunity! with { Alternatives = [null!] }
        };
        var normalized = Assert.Single(new TrainingObservationIdentityStore().Normalize([row], [new(User, Item, 0, false)]));
        Assert.Null(normalized.FittingOpportunity);
        Assert.Null(normalized.Choice);
        Assert.True(normalized.IsObserved);
        Assert.True(normalized.HasUnknownOutcomeAge);
        Assert.False(normalized.HasRecommendationUtilityProof);
        Assert.Equal(row.Features.ToVector(), normalized.Features.ToVector());
        Assert.Equal(row.GeneratedAtUtc, normalized.GeneratedAtUtc);
        Assert.Equal(row.Label, normalized.Label);
        Assert.True(normalized.ComputeEffectiveWeight() >= LearnedScoringStrategy.MinSampleWeight);
    }

    [Fact]
    public void FittingCaptureProviderAliasesStayDetachedAndStableAcrossExternalAcquisitionAndRestart()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "fitting-external-alias-bindings.json"));
        var other = Guid.NewGuid();
        var chosen = TrainingExample.CreateLibraryObservationId(User, Item);
        var alternative = TrainingExample.CreateLibraryObservationId(User, other);
        var original = FittingExample(chosen, Item, alternative, other);
        var store = Store(files, path);
        store.Normalize([original], [new(User, Item, 0, false), new(User, other, 0, false)]);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var external = FittingExample(provider, Item, TrainingExample.CreateProviderObservationId(User, 12, "movie"), other);
        external.PredictionOrigin = PredictionOrigin.SeerrPersonal;
        external.Features.IsExternalCandidate = true;
        var bound = Assert.Single(store.Normalize([external], [new(User, Item, 11, false), new(User, other, 12, false)], required: true));
        var captured = Assert.Single(store.NormalizeCapturedChoices([external]));
        var restarted = Assert.Single(Store(files, path).Normalize([external], [new(User, Item, 11, false), new(User, other, 12, false)], required: true));
        foreach (var row in new[] { bound, captured, restarted })
        {
            Assert.Equal(chosen, row.ObservationId);
            Assert.Equal(chosen, row.FittingOpportunity!.ChosenObservationId);
            Assert.Equal(alternative, Assert.Single(row.FittingOpportunity.Alternatives).ObservationId);
            Assert.Equal(other, Assert.Single(row.FittingOpportunity.Alternatives).LibraryItemId);
            Assert.Equal(external.GeneratedAtUtc, row.GeneratedAtUtc);
            Assert.Equal(external.FittingOpportunity!.ChosenAtUtc, row.FittingOpportunity.ChosenAtUtc);
            Assert.Equal(external.Features.ToVector(), row.Features.ToVector());
            Assert.Equal(PredictionOrigin.SeerrPersonal, row.PredictionOrigin);
            Assert.True(row.HasUnknownOutcomeAge);
            Assert.Null(row.Choice);
            Assert.Null(row.OutcomeAtUtc);
            Assert.False(row.HasRecommendationUtilityProof);
            Assert.Equal(0, row.CompletionProofVersion);
        }

        captured.FittingOpportunity!.ChosenFeatures.GenreSimilarity = .1;
        Assert.Equal(.4, external.FittingOpportunity!.ChosenFeatures.GenreSimilarity);
        Assert.Equal(provider, external.FittingOpportunity.ChosenObservationId);
        Assert.Equal(chosen, original.ObservationId);
    }

    [Fact]
    public void FittingOnlyPhysicalDuplicateCannotBorrowAPublishedProviderAliasAtCapacityOrAfterRestart()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "fitting-copy-source-capacity.json"));
        var other = Guid.NewGuid();
        var duplicate = Guid.NewGuid();
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var alternative = TrainingExample.CreateLibraryObservationId(User, other);
        var original = FittingExample(provider, Item, alternative, other);
        var unbound = FittingExample(provider, duplicate, alternative, other);
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 3);
        var initial = new[] { new TrainingObservationIdentityStore.Reference(User, Item, 11, false), new(User, other, 0, false) };
        store.Normalize([original], initial);
        var before = files.File.ReadAllText(path);
        var references = initial.Append(new(User, duplicate, 11, false)).ToArray();
        foreach (var current in new[] { store, new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 3) })
        {
            var retained = Assert.Single(current.Normalize([original, unbound], references, required: true));
            Assert.Equal(Item, retained.FittingOpportunity!.ChosenItemId);
            Assert.Null(retained.Choice);
            Assert.False(retained.HasRecommendationUtilityProof);
            Assert.True(current.Capacity.Limited);
            Assert.Equal(1, current.Capacity.DeferredExamples);
            Assert.Contains(TrainingExample.CreateLibraryObservationId(User, duplicate), current.Capacity.WithheldIdentities);
            Assert.False(current.Matches(User, duplicate, provider, provider));
            Assert.True(current.Matches(User, Item, provider, provider));
            Assert.Equal(before, files.File.ReadAllText(path));
        }
    }

    [Fact]
    public void FailedFittingAliasPublicationCannotPublishAnInMemoryPhysicalBindingOrRenewProof()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "failed-fitting-alias-publication.json"));
        var fail = false;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            if (fail && target == path) throw new IOException("Alias publication unavailable.");
            files.File.WriteAllText(target, text);
        });
        var other = Guid.NewGuid();
        var chosen = TrainingExample.CreateLibraryObservationId(User, Item);
        var alternative = TrainingExample.CreateLibraryObservationId(User, other);
        store.Normalize([FittingExample(chosen, Item, alternative, other)], [new(User, Item, 0, false), new(User, other, 0, false)]);
        var before = files.File.ReadAllText(path);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var row = FittingExample(provider, Item, alternative, other);
        var references = new[] { new TrainingObservationIdentityStore.Reference(User, Item, 11, false), new(User, other, 0, false) };
        fail = true;
        Assert.Throws<IOException>(() => store.Normalize([row], references, required: true));
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.False(store.Matches(User, Item, chosen, provider));
        var beforeRestart = Store(files, path);
        beforeRestart.Normalize([], [], required: true);
        Assert.False(beforeRestart.Matches(User, Item, chosen, provider));
        fail = false;
        var retried = Assert.Single(store.Normalize([row], references, required: true));
        Assert.Equal(chosen, retried.ObservationId);
        Assert.Equal(chosen, retried.FittingOpportunity!.ChosenObservationId);
        Assert.Equal(row.GeneratedAtUtc, retried.GeneratedAtUtc);
        Assert.Equal(row.FittingOpportunity!.ChosenAtUtc, retried.FittingOpportunity.ChosenAtUtc);
        Assert.Null(retried.Choice);
        Assert.Null(retried.OutcomeAtUtc);
        Assert.True(retried.HasUnknownOutcomeAge);
        Assert.False(retried.HasRecommendationUtilityProof);
        var afterRestart = Store(files, path);
        afterRestart.Normalize([], [], required: true);
        Assert.True(afterRestart.Matches(User, Item, chosen, provider));
    }

    [Fact]
    public void ProviderResolutionCannotMoveAnObservedLibraryTitleIntoAcceptanceAfterRestart()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "observation-bindings.json"));
        var original = Example(TrainingExample.CreateLibraryObservationId(User, Item));
        var first = Assert.Single(Store(files, path).Normalize([original], [new(User, Item, 0, false)]));
        Assert.False(first.IsPermanentHoldout);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        Assert.True(Example(provider).IsPermanentHoldout);
        var restarted = Store(files, path);
        var second = Assert.Single(restarted.Normalize([Example(provider)], [new(User, Item, 11, false)], required: true));
        Assert.Equal(first.ObservationId, second.ObservationId);
        Assert.False(second.IsPermanentHoldout);
        Assert.Contains(provider, second.ObservationAliases!);
        Assert.Contains(original.ObservationId, second.ObservationAliases!);
        Assert.Equal(original.Features.ToVector(), second.Features.ToVector());
        Assert.Equal(original.Label, second.Label);
        Assert.Equal(original.GeneratedAtUtc, second.GeneratedAtUtc);
        Assert.Null(original.ObservationAliases);
        Assert.True(restarted.Matches(User, Item, first.ObservationId, provider));
    }

    [Fact]
    public void APreviouslySpentLibraryAliasRemainsProtectedWithACurrentProviderKey()
    {
        var store = new TrainingObservationIdentityStore();
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var row = Assert.Single(store.Normalize([Example(provider)], [new(User, Item, 11, false)]));
        var spent = new HashSet<Guid> { library };
        Assert.DoesNotContain(row.ObservationId, spent);
        Assert.Contains(row.ObservationAliases!, spent.Contains);
        Assert.Equal(provider, row.ObservationId);
    }

    [Fact]
    public void IndependentlyUsedConflictingRootsAreQuarantinedRatherThanMergedOrFitted()
    {
        var store = new TrainingObservationIdentityStore();
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        store.Normalize([Example(library)], [new(User, Item, 0, false)]);
        store.Normalize([Example(provider)], []);
        var rows = store.Normalize([Example(library), Example(provider)], [new(User, Item, 11, false)]);
        Assert.All(rows, row => Assert.True(row.IdentityQuarantined));
        Assert.Equal(2, rows.Select(row => row.ObservationId).Distinct().Count());
        Assert.Empty(TrainingMath.FilterEffectiveExamples(rows, DateTime.UtcNow, LearnedScoringStrategy.MinSampleWeight));
        Assert.False(store.Matches(User, Item, library, provider));
    }

    [Fact]
    public void MovieTvAndUserNamespacesCannotShareBindings()
    {
        var other = Guid.NewGuid();
        var movie = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var television = TrainingExample.CreateProviderObservationId(User, 11, "tv");
        var foreign = TrainingExample.CreateProviderObservationId(other, 11, "movie");
        var store = new TrainingObservationIdentityStore();
        var rows = store.Normalize([Example(movie), Example(television), Example(foreign, other)],
            [new(User, Item, 11, false), new(User, Guid.NewGuid(), 11, true), new(other, Guid.NewGuid(), 11, false)]);
        Assert.Equal(3, rows.Select(row => row.ObservationId).Distinct().Count());
        Assert.All(rows, row => Assert.False(row.IdentityQuarantined));
        Assert.False(store.Matches(other, Item, movie, movie));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingRequiredBindingsCannotBeRecreatedAsFreshEvidence(bool removeMarker)
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "required-observation-bindings.json"));
        Store(files, path).Normalize([Example(TrainingExample.CreateLibraryObservationId(User, Item))], [new(User, Item, 0, false)]);
        files.File.Delete(path);
        if (removeMarker) files.File.Delete(path + ".required");
        Assert.Throws<IOException>(() => Store(files, path).Normalize([], [], required: removeMarker));
        Assert.False(files.File.Exists(path));
    }

    [Fact]
    public void FailedPublicationDoesNotPublishAnInMemoryBindingOrResetTheRequiredMarker()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "failed-observation-bindings.json"));
        var store = new TrainingObservationIdentityStore(path, files, (target, contents) =>
        {
            if (target == path) throw new IOException("Atomic publication unavailable.");
            files.File.WriteAllText(target, contents);
        });
        Assert.Throws<IOException>(() => store.Normalize([Example(TrainingExample.CreateLibraryObservationId(User, Item))], [new(User, Item, 0, false)]));
        Assert.True(files.File.Exists(path + ".required"));
        Assert.False(store.Matches(User, Item, TrainingExample.CreateLibraryObservationId(User, Item), TrainingExample.CreateLibraryObservationId(User, Item)));
        Assert.Throws<IOException>(() => Store(files, path).Normalize([], []));
    }

    [Fact]
    public void AProviderCorrectionCannotRebindAnAlreadyUsedPhysicalTitle()
    {
        var store = new TrainingObservationIdentityStore();
        var first = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var changed = TrainingExample.CreateProviderObservationId(User, 12, "movie");
        store.Normalize([Example(first)], [new(User, Item, 11, false)]);
        var row = Assert.Single(store.Normalize([Example(changed)], [new(User, Item, 12, false)]));
        Assert.Equal(first, row.ObservationId);
        Assert.True(row.IdentityQuarantined);
    }

    [Fact]
    public void AnObservationRegisteredBeforeItsPhysicalReferenceCanResolveItsFirstProvider()
    {
        var store = new TrainingObservationIdentityStore();
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        store.Normalize([Example(library)], []);
        var row = Assert.Single(store.Normalize([Example(provider)], [new(User, Item, 11, false)]));
        Assert.Equal(library, row.ObservationId);
        Assert.False(row.IdentityQuarantined);
    }

    [Fact]
    public void ARepeatedNormalizationValidatesDiskWithoutRewritingOrLosingAliases()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "unchanged-observation-bindings.json"));
        var writes = 0;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) => { writes++; files.File.WriteAllText(target, text); });
        var row = Example(TrainingExample.CreateLibraryObservationId(User, Item));
        store.Normalize([row], [new(User, Item, 0, false)]);
        var before = files.File.ReadAllText(path);
        store.Normalize([row], [new(User, Item, 0, false)], required: true);
        Assert.Equal(2, writes);
        Assert.Equal(before, files.File.ReadAllText(path));
        files.File.WriteAllText(path, "{");
        Assert.Throws<JsonException>(() => store.Normalize([row], [], required: true));
        Assert.Equal(2, writes);
        Assert.Equal("{", files.File.ReadAllText(path));
    }

    [Fact]
    public void AnUncommittedEmptyViewLoadsBindingsPublishedBeforeItsNextNormalization()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "late-observation-bindings.json"));
        var waiting = Store(files, path);
        Assert.Empty(waiting.Normalize([], []));
        Store(files, path).Normalize([Example(TrainingExample.CreateLibraryObservationId(User, Item))], [new(User, Item, 0, false)]);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        Assert.Equal(TrainingExample.CreateLibraryObservationId(User, Item), Assert.Single(waiting.Normalize([Example(provider)], [new(User, Item, 11, false)], required: true)).ObservationId);
    }

    [Fact]
    public void AValidButChangedRegistryCannotOverwriteAnAlreadyCommittedInMemoryBinding()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "changed-observation-bindings.json"));
        var store = Store(files, path);
        var row = Example(TrainingExample.CreateLibraryObservationId(User, Item));
        store.Normalize([row], [new(User, Item, 0, false)]);
        var node = JsonNode.Parse(files.File.ReadAllText(path))!;
        node["Entries"]![row.ObservationId.ToString()]!["IsLibrary"] = false;
        RecomputeChecksum(node);
        var changed = node.ToJsonString();
        files.File.WriteAllText(path, changed);
        Assert.Throws<IOException>(() => store.Normalize([row], [], required: true));
        Assert.Equal(changed, files.File.ReadAllText(path));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("entries")]
    [InlineData("version")]
    [InlineData("checksum")]
    [InlineData("empty-key")]
    [InlineData("empty-user")]
    [InlineData("empty-root")]
    [InlineData("missing-root")]
    [InlineData("null-binding")]
    [InlineData("foreign-root")]
    [InlineData("quarantine")]
    public void InvalidBindingEnvelopesNeverResetOrRewriteExistingEvidence(string damage)
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "invalid-observation-bindings.json"));
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        Store(files, path).Normalize([Example(provider)], [new(User, Item, 11, false)]);
        var node = JsonNode.Parse(files.File.ReadAllText(path))!;
        var entries = (JsonObject)node["Entries"]!;
        var library = TrainingExample.CreateLibraryObservationId(User, Item).ToString();
        switch (damage)
        {
            case "entries": node["Entries"] = null; break;
            case "version": node["Version"] = 3; break;
            case "checksum": node["Checksum"] = "invalid"; break;
            case "empty-key": entries[Guid.Empty.ToString()] = entries[library]!.DeepClone(); break;
            case "empty-user": entries[library]!["User"] = Guid.Empty.ToString(); break;
            case "empty-root": entries[library]!["Root"] = Guid.Empty.ToString(); break;
            case "missing-root": entries[library]!["Root"] = Guid.NewGuid().ToString(); break;
            case "null-binding": entries[library] = null; break;
            case "foreign-root": entries[library]!["User"] = Guid.NewGuid().ToString(); break;
            case "quarantine": entries[library]!["Quarantined"] = true; break;
        }

        if (damage is not ("null" or "entries" or "checksum")) RecomputeChecksum(node);
        var damaged = damage == "null" ? "null" : node.ToJsonString();
        files.File.WriteAllText(path, damaged);
        Assert.Throws<IOException>(() => Store(files, path).Normalize([Example(provider)], [], required: true));
        Assert.Equal(damaged, files.File.ReadAllText(path));
    }

    [Fact]
    public void AliasAndByteBudgetsWithholdUnboundRowsWithoutPublishingPartialBindings()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "bounded-observation-bindings.json"));
        var limited = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 1);
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        limited.Normalize([Example(library)], [new(User, Item, 0, false)]);
        var before = files.File.ReadAllText(path);
        Assert.Empty(limited.Normalize([Example(library)], [new(User, Item, 11, false)]));
        Assert.True(limited.Capacity.Limited);
        Assert.Equal(1, limited.Capacity.DeferredExamples);
        Assert.Equal(before, files.File.ReadAllText(path));
        var tooSmall = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumFileBytes: 1);
        Assert.Throws<IOException>(() => tooSmall.Normalize([], []));
        var newPath = path + ".new";
        var cannotPublish = new TrainingObservationIdentityStore(newPath, files, files.File.WriteAllText, maximumFileBytes: 1);
        Assert.Empty(cannotPublish.Normalize([Example(library)], []));
        Assert.True(cannotPublish.Capacity.Limited);
        Assert.False(files.File.Exists(newPath));
        Assert.False(files.File.Exists(newPath + ".required"));
    }

    [Theory]
    [InlineData(0, 1024)]
    [InlineData(1, 0)]
    public void NonpositivePersistenceBudgetsAreRejected(int aliases, int bytes)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new TrainingObservationIdentityStore(maximumAliases: aliases, maximumFileBytes: bytes));

    [Fact]
    public void AliasesCannotBeReusedUnderAnotherUserAndUnstableRowsStayUnchanged()
    {
        var store = new TrainingObservationIdentityStore();
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        store.Normalize([Example(library)], [new(User, Item, 0, false)]);
        Assert.Throws<IOException>(() => store.Normalize([Example(library, Guid.NewGuid())], []));
        var unstable = new TrainingExample { Features = new(), ObservationId = Guid.NewGuid(), UserId = User };
        Assert.Same(unstable, Assert.Single(store.Normalize([unstable], [new(Guid.Empty, Item, 0, false), new(User, Guid.Empty, 0, false)])));
    }

    [Fact]
    public void ChoiceAliasesAreDetachedDeduplicatedAndCannotCompareATitleWithItself()
    {
        var store = new TrainingObservationIdentityStore();
        var first = Guid.NewGuid();
        var duplicate = Guid.NewGuid();
        var chosen = TrainingExample.CreateLibraryObservationId(User, Item);
        var row = Example(chosen);
        row.Choice = new()
        {
            ChosenObservationId = chosen, ChosenItemId = Item, ChosenFeatures = row.Features.Copy(),
            Alternatives = [new(TrainingExample.CreateLibraryObservationId(User, first), row.Features.Copy()), new(TrainingExample.CreateLibraryObservationId(User, duplicate), row.Features.Copy()), new(chosen, row.Features.Copy())]
        };
        var normalized = Assert.Single(store.Normalize([row], [new(User, Item, 0, false), new(User, first, 700, false), new(User, duplicate, 700, false)]));
        var choice = Assert.IsType<RecommendationChoiceEvidence>(normalized.Choice);
        Assert.Equal(TrainingExample.CreateProviderObservationId(User, 700, "movie"), Assert.Single(choice.Alternatives).ObservationId);
        Assert.NotSame(row.Choice.ChosenFeatures, choice.ChosenFeatures);
        choice.ChosenFeatures.GenreSimilarity = .9;
        Assert.Equal(.4, row.Choice.ChosenFeatures.GenreSimilarity);
        Assert.Equal(3, row.Choice.Alternatives.Length);
        row.Choice = row.Choice with { Alternatives = [new(Guid.NewGuid(), row.Features.Copy())] };
        Assert.Null(Assert.Single(store.Normalize([row], [])).Choice);
        row.Choice = row.Choice with { ChosenFeatures = null! };
        Assert.Null(Assert.Single(store.Normalize([row], [])).Choice);
    }

    [Fact]
    public void TheProductionAtomicWriterPersistsBindingsBeforeRestart()
    {
        var directory = Path.Join(Path.GetTempPath(), "jfh-observation-identities-" + Guid.NewGuid().ToString("N"));
        var path = Path.Join(directory, "identities.json");
        try
        {
            var library = TrainingExample.CreateLibraryObservationId(User, Item);
            new TrainingObservationIdentityStore(path).Normalize([Example(library)], [new(User, Item, 0, false)]);
            Assert.True(File.Exists(path));
            Assert.False(new TrainingObservationIdentityStore(path).Matches(User, Item, library, library));
            var restarted = new TrainingObservationIdentityStore(path);
            Assert.Equal(library, Assert.Single(restarted.Normalize([Example(library)], [], required: true)).ObservationId);
            Assert.True(restarted.Matches(User, Item, library, library));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ATransientFirstPublicationCanBeRetriedByTheSameStoreButARestartStaysFailClosed()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "retry-observation-bindings.json"));
        var failDataWrite = true;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            if (failDataWrite && target == path)
            {
                failDataWrite = false;
                throw new IOException("transient publication failure");
            }

            files.File.WriteAllText(target, text);
        });
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        Assert.Throws<IOException>(() => store.Normalize([Example(library)], [new(User, Item, 0, false)]));
        Assert.True(files.File.Exists(path + ".required"));
        Assert.False(files.File.Exists(path));
        Assert.Throws<IOException>(() => Store(files, path).Normalize([], [], required: true));
        Assert.False(files.File.Exists(path));
        Assert.Equal(library, Assert.Single(store.Normalize([Example(library)], [])).ObservationId);
        Assert.True(files.File.Exists(path));
        Assert.True(store.Matches(User, Item, library, library));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingUpdatesCannotRecreateMissingOrOverwriteChangedCommittedBindings(bool changed)
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "committed-pending-observation-bindings.json"));
        var failDataWrite = false;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            if (failDataWrite && target == path)
            {
                failDataWrite = false;
                throw new IOException("transient update failure");
            }

            files.File.WriteAllText(target, text);
        });
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        store.Normalize([Example(library)], [new(User, Item, 0, false)]);
        var before = files.File.ReadAllText(path);
        failDataWrite = true;
        Assert.Throws<IOException>(() => store.Normalize([Example(provider)], [new(User, Item, 11, false)]));
        if (changed)
        {
            var envelope = JsonNode.Parse(before)!;
            envelope["Entries"]![library.ToString()]!["IsLibrary"] = false;
            RecomputeChecksum(envelope);
            files.File.WriteAllText(path, envelope.ToJsonString());
        }
        else
        {
            files.File.Delete(path);
        }

        var damaged = changed ? files.File.ReadAllText(path) : null;
        Assert.Throws<IOException>(() => store.Normalize([], [], required: true));
        Assert.Equal(changed, files.File.Exists(path));
        if (changed) Assert.Equal(damaged, files.File.ReadAllText(path));
        Assert.True(files.File.Exists(path + ".required"));
        Assert.True(store.Matches(User, Item, library, library));
        Assert.False(store.Matches(User, Item, library, provider));
    }

    [Fact]
    public void PendingUpdatesCannotOverwriteCorruptCommittedBindings()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "corrupt-pending-observation-bindings.json"));
        var failDataWrite = false;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            if (failDataWrite && target == path)
            {
                failDataWrite = false;
                throw new IOException("transient update failure");
            }

            files.File.WriteAllText(target, text);
        });
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        store.Normalize([Example(library)], [new(User, Item, 0, false)]);
        failDataWrite = true;
        Assert.Throws<IOException>(() => store.Normalize([Example(library)], [new(User, Item, 11, false)]));
        files.File.WriteAllText(path, "{");
        Assert.Throws<JsonException>(() => store.Normalize([], []));
        Assert.Equal("{", files.File.ReadAllText(path));
    }

    [Fact]
    public void AFirstPublicationRetryCannotOverwriteBindingsPublishedByAnotherStore()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "foreign-pending-observation-bindings.json"));
        var failDataWrite = true;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            if (failDataWrite && target == path)
            {
                failDataWrite = false;
                throw new IOException("transient first publication failure");
            }

            files.File.WriteAllText(target, text);
        });
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        Assert.Throws<IOException>(() => store.Normalize([Example(library)], [new(User, Item, 0, false)]));
        var otherPath = path + ".other";
        var otherItem = Guid.NewGuid();
        var otherLibrary = TrainingExample.CreateLibraryObservationId(User, otherItem);
        Store(files, otherPath).Normalize([Example(otherLibrary)], [new(User, otherItem, 0, false)]);
        var foreign = files.File.ReadAllText(otherPath);
        files.File.WriteAllText(path, foreign);
        Assert.Throws<IOException>(() => store.Normalize([], []));
        Assert.Equal(foreign, files.File.ReadAllText(path));
        Assert.False(store.Matches(User, Item, library, library));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingPublicationRetainsTheExactOriginalAliasesWhenTheNextInputChanges(bool markerFailure)
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "exact-pending-observation-bindings.json"));
        var failWrite = true;
        var published = new List<string>();
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            if (failWrite && target == (markerFailure ? path + ".required" : path))
            {
                failWrite = false;
                throw new IOException("transient publication failure");
            }

            files.File.WriteAllText(target, text);
            if (target == path) published.Add(text);
        });
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        Assert.Throws<IOException>(() => store.Normalize([Example(library)], [new(User, Item, 0, false)]));
        Assert.False(store.Matches(User, Item, library, library));
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var resolved = Assert.Single(store.Normalize([Example(provider)], [new(User, Item, 11, false)]));
        Assert.Equal(library, resolved.ObservationId);
        Assert.False(resolved.IsPermanentHoldout);
        Assert.Equal(2, published.Count);
        var firstPublished = JsonNode.Parse(published[0])!;
        Assert.Equal(library.ToString(), firstPublished["Entries"]![library.ToString()]!["Root"]!.GetValue<string>());
        Assert.Null(firstPublished["Entries"]![provider.ToString()]);
        Assert.True(store.Matches(User, Item, library, provider));
    }

    [Fact]
    public void PendingUpdatesRetryOnlyAgainstTheirUnchangedCommittedBaseline()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "retry-pending-update-observation-bindings.json"));
        var failDataWrite = false;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            if (failDataWrite && target == path)
            {
                failDataWrite = false;
                throw new IOException("transient update failure");
            }

            files.File.WriteAllText(target, text);
        });
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        store.Normalize([Example(library)], [new(User, Item, 0, false)]);
        var before = files.File.ReadAllText(path);
        failDataWrite = true;
        Assert.Throws<IOException>(() => store.Normalize([Example(provider)], [new(User, Item, 11, false)]));
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.Empty(store.Normalize([], [], required: true));
        Assert.True(store.Matches(User, Item, library, provider));
        var restarted = Store(files, path);
        Assert.Equal(library, Assert.Single(restarted.Normalize([Example(provider)], [], required: true)).ObservationId);
    }

    [Fact]
    public void AnAtomicPublicationThatSucceededBeforeThrowingIsAdoptedWithoutAnotherWrite()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "completed-pending-observation-bindings.json"));
        var failAfterWrite = true;
        var dataWrites = 0;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            files.File.WriteAllText(target, text);
            if (target == path)
            {
                dataWrites++;
                if (failAfterWrite)
                {
                    failAfterWrite = false;
                    throw new IOException("uncertain publication outcome");
                }
            }
        });
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        Assert.Throws<IOException>(() => store.Normalize([Example(library)], [new(User, Item, 0, false)]));
        var published = files.File.ReadAllText(path);
        Assert.False(store.Matches(User, Item, library, library));
        Assert.Equal(library, Assert.Single(store.Normalize([Example(library)], [], required: true)).ObservationId);
        Assert.Equal(1, dataWrites);
        Assert.Equal(published, files.File.ReadAllText(path));
        Assert.True(store.Matches(User, Item, library, library));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("identities.json")]
    [InlineData("relative/identities.json")]
    public void NonNullRelativePathsCannotSilentlyDisableRequiredPersistence(string path)
    {
        var exception = Assert.Throws<ArgumentException>(() => new TrainingObservationIdentityStore(path));
        Assert.Equal("path", exception.ParamName);
    }

    [Fact]
    public void UnusedDuplicateCopiesResolveBeforeEvidenceWithoutPermanentQuarantine()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "unused-duplicate-identities.json"));
        var other = Guid.NewGuid();
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        Store(files, path).Normalize([], [new(User, Item, 0, false), new(User, other, 11, false)]);
        var store = Store(files, path);
        var resolved = Assert.Single(store.Normalize([Example(provider)], [new(User, Item, 11, false), new(User, other, 11, false)]));
        Assert.False(resolved.IdentityQuarantined);
        Assert.True(store.Matches(User, Item, resolved.ObservationId, provider));
        Assert.True(store.Matches(User, other, resolved.ObservationId, provider));
        var restarted = Store(files, path);
        Assert.False(Assert.Single(restarted.Normalize([Example(provider)], [], required: true)).IdentityQuarantined);
    }

    [Fact]
    public void AnUnusedProviderCorrectionDoesNotRebindAnotherCopyOrQuarantineEitherTitle()
    {
        var store = new TrainingObservationIdentityStore();
        var other = Guid.NewGuid();
        var original = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var corrected = TrainingExample.CreateProviderObservationId(User, 12, "movie");
        store.Normalize([], [new(User, Item, 11, false), new(User, other, 11, false)]);
        var rows = store.Normalize([Example(original), Example(corrected)], [new(User, Item, 12, false), new(User, other, 11, false)]);
        Assert.All(rows, row => Assert.False(row.IdentityQuarantined));
        Assert.Equal(2, rows.Select(row => row.ObservationId).Distinct().Count());
        Assert.True(store.Matches(User, Item, corrected, corrected));
        Assert.True(store.Matches(User, other, original, original));
        Assert.False(store.Matches(User, Item, original, original));
    }

    [Fact]
    public void UnreferencedUnusedRootsCanBeCompactedButPreviouslyUsedBindingsSurviveRestart()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "compact-unused-identities.json"));
        var unused = Guid.NewGuid();
        var added = Guid.NewGuid();
        var original = TrainingExample.CreateLibraryObservationId(User, Item);
        var next = TrainingExample.CreateLibraryObservationId(User, added);
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 2);
        store.Normalize([Example(original)], [new(User, Item, 0, false), new(User, unused, 0, false)]);
        var rows = store.Normalize([Example(original), Example(next)], [new(User, Item, 0, false), new(User, added, 0, false)]);
        Assert.Equal(2, rows.Count);
        Assert.False(store.Matches(User, unused, TrainingExample.CreateLibraryObservationId(User, unused), TrainingExample.CreateLibraryObservationId(User, unused)));
        var restarted = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 2);
        restarted.Normalize([Example(next)], [new(User, added, 0, false)], required: true);
        Assert.True(restarted.Matches(User, Item, original, original));
    }

    [Fact]
    public void AFullStoreKeepsAlreadyBoundFittingEvidenceAvailableWithoutPublishingAnUnboundTitle()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "known-cohort-at-capacity.json"));
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 1);
        var original = TrainingExample.CreateLibraryObservationId(User, Item);
        store.Normalize([Example(original)], [new(User, Item, 0, false)]);
        var other = Guid.NewGuid();
        var unknown = TrainingExample.CreateLibraryObservationId(User, other);
        var before = files.File.ReadAllText(path);
        var retained = Assert.Single(store.Normalize([Example(original), Example(unknown)], [new(User, Item, 0, false), new(User, other, 0, false)], required: true));
        Assert.Equal(original, retained.ObservationId);
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.False(store.Matches(User, other, unknown, unknown));
        Assert.True(store.Matches(User, Item, original, original));
    }

    [Fact]
    public void AByteFullStoreRetainsItsKnownCohortAndReportsDeferredNewEvidence()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "byte-limited-known-cohort.json"));
        var original = TrainingExample.CreateLibraryObservationId(User, Item);
        Store(files, path).Normalize([Example(original)], [new(User, Item, 0, false)]);
        var before = files.File.ReadAllText(path);
        var budget = Encoding.UTF8.GetByteCount(before);
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumFileBytes: budget);
        var other = Guid.NewGuid();
        var unknown = TrainingExample.CreateLibraryObservationId(User, other);
        var row = Assert.Single(store.Normalize([Example(original), Example(unknown)], [new(User, Item, 0, false), new(User, other, 0, false)], required: true));
        Assert.Equal(original, row.ObservationId);
        Assert.True(store.Capacity.Limited);
        Assert.Equal(1, store.Capacity.DeferredExamples);
        Assert.Equal(before, files.File.ReadAllText(path));
    }

    [Fact]
    public void AByteLimitCannotReleaseAnUnpublishedEvidenceMarkerForAnExistingUnusedRoot()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "unpublished-evidence-marker.json"));
        var other = Guid.NewGuid();
        var known = TrainingExample.CreateLibraryObservationId(User, Item);
        var unused = TrainingExample.CreateLibraryObservationId(User, other);
        var references = new TrainingObservationIdentityStore.Reference[] { new(User, Item, 0, false), new(User, other, 0, false) };
        Store(files, path).Normalize([Example(known)], references);
        var before = files.File.ReadAllText(path);
        var budget = Encoding.UTF8.GetByteCount(before);
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumFileBytes: budget);
        var row = Assert.Single(store.Normalize([Example(known), Example(unused)], references, required: true));
        Assert.Equal(known, row.ObservationId);
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.True(store.Capacity.Limited);
        Assert.Equal(1, store.Capacity.DeferredExamples);
        var restarted = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumFileBytes: budget);
        Assert.Equal(known, Assert.Single(restarted.Normalize([Example(known), Example(unused)], references, required: true)).ObservationId);
        var expanded = Store(files, path).Normalize([Example(unused)], references, required: true);
        Assert.Equal(unused, Assert.Single(expanded).ObservationId);
        Assert.True(JsonNode.Parse(files.File.ReadAllText(path))!["Entries"]![unused.ToString()]!["EvidenceUsed"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnusedRootCanJoinAUsedRootWithoutMovingTheUsedPartition(bool libraryUsed)
    {
        var store = new TrainingObservationIdentityStore();
        var other = Guid.NewGuid();
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var references = new TrainingObservationIdentityStore.Reference[] { new(User, Item, 0, false), new(User, other, 11, false) };
        store.Normalize([], references);
        var used = Assert.Single(store.Normalize([Example(libraryUsed ? library : provider)], references));
        var merged = Assert.Single(store.Normalize([Example(provider)], [new(User, Item, 11, false), new(User, other, 11, false)]));
        Assert.Equal(used.ObservationId, merged.ObservationId);
        Assert.Equal(used.IsPermanentHoldout, merged.IsPermanentHoldout);
        Assert.False(merged.IdentityQuarantined);
        Assert.True(store.Matches(User, Item, used.ObservationId, provider));
    }

    [Fact]
    public void AnUnusedLibraryAnchoredCorrectionKeepsTheOtherCopiesOldProviderRootValid()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "unused-library-anchor-correction.json"));
        var store = Store(files, path);
        var other = Guid.NewGuid();
        store.Normalize([], [new(User, Item, 0, false)]);
        store.Normalize([], [new(User, Item, 11, false), new(User, other, 11, false)]);
        store.Normalize([], [new(User, Item, 12, false), new(User, other, 11, false)]);
        var restarted = Store(files, path);
        var first = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var second = TrainingExample.CreateProviderObservationId(User, 12, "movie");
        var rows = restarted.Normalize([Example(first), Example(second)], [new(User, Item, 12, false), new(User, other, 11, false)], required: true);
        Assert.All(rows, row => Assert.False(row.IdentityQuarantined));
        Assert.True(restarted.Matches(User, other, first, first));
        Assert.True(restarted.Matches(User, Item, second, second));
    }

    [Fact]
    public void RetainedChoiceAlternativesAreProtectedFromCompactionEvenWithoutAStandaloneFittingRow()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "retained-choice-bindings.json"));
        var store = Store(files, path);
        var other = Guid.NewGuid();
        var chosen = TrainingExample.CreateLibraryObservationId(User, Item);
        var alternative = TrainingExample.CreateLibraryObservationId(User, other);
        var row = Example(chosen);
        var at = DateTime.UtcNow.AddDays(-3);
        row.GeneratedAtUtc = at;
        row.Choice = new()
        {
            ChosenObservationId = chosen, ChosenItemId = Item, ChosenFeatures = row.Features.Copy(),
            AvailableAtUtc = at.AddDays(-1), RecommendedAtUtc = at, ChosenAtUtc = at.AddDays(1),
            Alternatives = [new(alternative, row.Features.Copy()) { LibraryItemId = other }]
        };
        store.Normalize([row], [new(User, Item, 0, false), new(User, other, 0, false)]);
        Assert.Empty(Store(files, path).Normalize([], [], required: true));
        var restarted = Store(files, path);
        restarted.Normalize([], [], required: true);
        Assert.True(restarted.Matches(User, other, alternative, alternative));
    }

    [Fact]
    public void LegacyV1UsageIsConservativelyPinnedAndAtomicallyMigratedWithoutChangingRoots()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "v1-identity-migration.json"));
        var other = Guid.NewGuid();
        Store(files, path).Normalize([], [new(User, Item, 0, false), new(User, other, 11, false)]);
        MakeLegacyEnvelope(files, path);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var restarted = Store(files, path);
        var row = Assert.Single(restarted.Normalize([Example(provider)], [new(User, Item, 11, false), new(User, other, 11, false)], required: true));
        Assert.True(row.IdentityQuarantined);
        Assert.Equal(provider, row.ObservationId);
        var envelope = JsonNode.Parse(files.File.ReadAllText(path))!;
        Assert.Equal(2, envelope["Version"]!.GetValue<int>());
        Assert.True(envelope["Entries"]![provider.ToString()]!["EvidenceUsed"]!.GetValue<bool>());
    }

    [Fact]
    public void FailedLegacyMigrationKeepsTheOriginalEnvelopeAndRetriesTheExactPinnedState()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "failed-v1-identity-migration.json"));
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        Store(files, path).Normalize([], [new(User, Item, 0, false)]);
        MakeLegacyEnvelope(files, path);
        var before = files.File.ReadAllText(path);
        var fail = true;
        var store = new TrainingObservationIdentityStore(path, files, (target, text) =>
        {
            if (fail && target == path)
            {
                fail = false;
                throw new IOException("migration publication unavailable");
            }

            files.File.WriteAllText(target, text);
        });
        Assert.Throws<IOException>(() => store.Normalize([], [], required: true));
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.Empty(store.Normalize([], [], required: true));
        Assert.Equal(2, JsonNode.Parse(files.File.ReadAllText(path))!["Version"]!.GetValue<int>());
        Assert.True(store.Matches(User, Item, library, library));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void V2EvidenceMarkersCannotBeMovedToAnAliasOrRemovedFromAQuarantinedRoot(bool quarantine)
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "invalid-v2-evidence-marker.json"));
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        Store(files, path).Normalize([Example(provider)], [new(User, Item, 11, false)]);
        var node = JsonNode.Parse(files.File.ReadAllText(path))!;
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        if (quarantine)
        {
            foreach (var pair in (JsonObject)node["Entries"]!) pair.Value!["Quarantined"] = true;
            ((JsonObject)node["Entries"]![provider.ToString()]!).Remove("EvidenceUsed");
            var control = node.DeepClone();
            foreach (var pair in (JsonObject)control["Entries"]!) pair.Value!["Quarantined"] = false;
            RecomputeChecksum(control);
            files.File.WriteAllText(path + ".control", control.ToJsonString());
            Assert.Empty(Store(files, path + ".control").Normalize([], [new(User, Item, 11, false)], required: true));
        }
        else
        {
            node["Entries"]![library.ToString()]!["EvidenceUsed"] = true;
        }
        RecomputeChecksum(node);
        files.File.WriteAllText(path, node.ToJsonString());
        Assert.Throws<IOException>(() => Store(files, path).Normalize([], [], required: true));
    }

    [Fact]
    public void AByteLimitedLegacyMigrationKeepsPinnedEvidenceTrainableWithoutRewritingTheOriginal()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "byte-limited-v1-migration.json"));
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        Store(files, path).Normalize([], [new(User, Item, 0, false)]);
        MakeLegacyEnvelope(files, path);
        var before = files.File.ReadAllText(path);
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumFileBytes: Encoding.UTF8.GetByteCount(before));
        var row = Assert.Single(store.Normalize([Example(library)], [new(User, Item, 0, false)], required: true));
        Assert.Equal(library, row.ObservationId);
        Assert.True(store.Capacity.Limited);
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.True(store.Matches(User, Item, library, library));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnboundProviderDuplicateCannotWithholdItsAlreadyBoundCopyOrFitAnUnverifiedCopy(bool observedDuplicate)
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "full-store-provider-duplicate.json"));
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var boundAlias = TrainingExample.CreateLibraryObservationId(User, Item);
        var duplicateItem = Guid.NewGuid();
        var duplicateAlias = TrainingExample.CreateLibraryObservationId(User, duplicateItem);
        var original = Example(provider).WithObservationBinding(provider, [boundAlias], false);
        var duplicate = Example(provider).WithObservationBinding(provider, [duplicateAlias], false);
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 2);
        store.Normalize([original], [new(User, Item, 11, false)]);
        var before = files.File.ReadAllText(path);
        var rows = store.Normalize(observedDuplicate ? [original, duplicate] : [original], [new(User, Item, 11, false), new(User, duplicateItem, 11, false)], required: true);
        var retained = Assert.Single(rows);
        Assert.Equal(provider, retained.ObservationId);
        Assert.Contains(boundAlias, retained.ObservationAliases!);
        Assert.DoesNotContain(duplicateAlias, retained.ObservationAliases!);
        Assert.True(store.Matches(User, Item, provider, provider));
        Assert.False(store.Matches(User, duplicateItem, provider, provider));
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.Equal(observedDuplicate ? 1 : 0, store.Capacity.DeferredExamples);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void NeverFittedOldDerivationsDoNotPermanentlyPinRootsOrBlockLaterCurrentEvidence(int version)
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "old-derivation-reference-budget.json"));
        var original = TrainingExample.CreateLibraryObservationId(User, Item);
        var old = Example(original);
        old.Features.FeatureDerivationVersion = version;
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 1);
        store.Normalize([old], [new(User, Item, 0, false)]);
        Assert.Null(JsonNode.Parse(files.File.ReadAllText(path))!["Entries"]![original.ToString()]!["EvidenceUsed"]);
        var nextItem = Guid.NewGuid();
        var next = TrainingExample.CreateLibraryObservationId(User, nextItem);
        Assert.Equal(next, Assert.Single(store.Normalize([Example(next)], [new(User, nextItem, 0, false)], required: true)).ObservationId);
        Assert.False(store.Capacity.Limited);
        Assert.Equal(1, store.Capacity.CompactedAliases);
        Assert.False(store.Matches(User, Item, original, original));
    }

    [Fact]
    public void AnUnverifiedCopyCannotPinAnUnusedProviderRootAtCapacity()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "unverified-copy-unused-provider.json"));
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var duplicate = Guid.NewGuid();
        var duplicateAlias = TrainingExample.CreateLibraryObservationId(User, duplicate);
        var store = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 2);
        store.Normalize([], [new(User, Item, 11, false)]);
        var before = files.File.ReadAllText(path);
        var row = Example(provider).WithObservationBinding(provider, [duplicateAlias], false);
        Assert.Empty(store.Normalize([row], [new(User, Item, 11, false), new(User, duplicate, 11, false)], required: true));
        Assert.Equal(before, files.File.ReadAllText(path));
        Assert.Null(JsonNode.Parse(before)!["Entries"]![provider.ToString()]!["EvidenceUsed"]);
    }

    [Fact]
    public void ACurrentRowCannotPinAnAlternativeFromAnIncompatibleNestedLegacyChoice()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "mixed-derivation-choice-root.json"));
        var other = Guid.NewGuid();
        var chosen = TrainingExample.CreateLibraryObservationId(User, Item);
        var alternative = TrainingExample.CreateLibraryObservationId(User, other);
        var row = Example(chosen);
        var legacy = row.Features.Copy();
        legacy.FeatureDerivationVersion = 2;
        var at = DateTime.UtcNow.AddDays(-3);
        row.Choice = new RecommendationChoiceEvidence
        {
            ChosenObservationId = chosen, ChosenItemId = Item, ChosenFeatures = legacy, AvailableAtUtc = at.AddDays(-1),
            RecommendedAtUtc = at, ChosenAtUtc = at.AddDays(1), Alternatives = [new(alternative, legacy.Copy()) { LibraryItemId = other }]
        };
        Assert.Null(Assert.Single(Store(files, path).Normalize([row], [new(User, Item, 0, false), new(User, other, 0, false)])).Choice);
        var entries = JsonNode.Parse(files.File.ReadAllText(path))!["Entries"]!;
        Assert.True(entries[chosen.ToString()]!["EvidenceUsed"]!.GetValue<bool>());
        Assert.Null(entries[alternative.ToString()]!["EvidenceUsed"]);
    }

    [Fact]
    public void AQuarantinedChosenBindingCannotMarkUnusedAlternativesAsUsedEvidence()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "quarantined-choice-unused-alternative.json"));
        var chosen = TrainingExample.CreateLibraryObservationId(User, Item);
        var provider = TrainingExample.CreateProviderObservationId(User, 11, "movie");
        var other = Guid.NewGuid();
        var alternative = TrainingExample.CreateLibraryObservationId(User, other);
        var store = Store(files, path);
        store.Normalize([Example(chosen)], [new(User, Item, 0, false), new(User, other, 0, false)]);
        store.Normalize([Example(provider)], [new(User, other, 0, false)]);
        var row = Example(chosen);
        var at = DateTime.UtcNow.AddDays(-3);
        row.Choice = new RecommendationChoiceEvidence
        {
            ChosenObservationId = chosen, ChosenItemId = Item, ChosenFeatures = row.Features.Copy(), AvailableAtUtc = at.AddDays(-1),
            RecommendedAtUtc = at, ChosenAtUtc = at.AddDays(1), Alternatives = [new(alternative, row.Features.Copy()) { LibraryItemId = other }]
        };
        Assert.True(Assert.Single(store.Normalize([row], [new(User, Item, 11, false), new(User, other, 0, false)])).IdentityQuarantined);
        var entries = System.Text.Json.Nodes.JsonNode.Parse(files.File.ReadAllText(path))!["Entries"]!;
        Assert.Null(entries[alternative.ToString()]!["EvidenceUsed"]);
    }

    [Fact]
    public void BulkProviderTransitionsUseTheRootIndexWithoutQuarantiningUnusedTitles()
    {
        var store = new TrainingObservationIdentityStore();
        var items = Enumerable.Range(1, 2000).Select(index => new Guid(index, 1, 0, new byte[8])).ToArray();
        store.Normalize([], items.Select(item => new TrainingObservationIdentityStore.Reference(User, item, 0, false)).ToArray());
        store.Normalize([], items.Select((item, index) => new TrainingObservationIdentityStore.Reference(User, item, index + 1, false)).ToArray());
        foreach (var index in Enumerable.Range(0, items.Length))
        {
            var library = TrainingExample.CreateLibraryObservationId(User, items[index]);
            var provider = TrainingExample.CreateProviderObservationId(User, index + 1, "movie");
            Assert.True(store.Matches(User, items[index], library, provider));
        }
    }

    private static void MakeLegacyEnvelope(MockFileSystem files, string path)
    {
        var node = JsonNode.Parse(files.File.ReadAllText(path))!;
        node["Version"] = 1;
        foreach (var pair in (JsonObject)node["Entries"]!) ((JsonObject)pair.Value!).Remove("EvidenceUsed");
        RecomputeChecksum(node);
        files.File.WriteAllText(path, node.ToJsonString());
    }

    private static void RecomputeChecksum(JsonNode node)
    {
        var entries = (JsonObject)node["Entries"]!;
        var payload = JsonSerializer.Serialize(entries.OrderBy(pair => Guid.Parse(pair.Key)).Select(pair => new KeyValuePair<Guid, JsonNode?>(Guid.Parse(pair.Key), pair.Value)));
        node["Checksum"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private static TrainingObservationIdentityStore Store(MockFileSystem files, string path)
        => new(path, files, (target, contents) => files.File.WriteAllText(target, contents));

    private static TrainingExample FittingExample(Guid observation, Guid physical, Guid alternative, Guid alternativePhysical) => new()
    {
        UserId = User, ObservationId = observation, HasStableObservationId = true, IsObserved = true,
        Features = new() { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .4 },
        Label = .85, SampleWeight = .7, GeneratedAtUtc = EvidenceAt.AddDays(-2), PredictionAtUtc = EvidenceAt.AddDays(-2), HasUnknownOutcomeAge = true,
        FittingOpportunity = new RecommendationChoiceEvidence
        {
            ChosenObservationId = observation, ChosenItemId = physical, ChosenFeatures = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .4 },
            RecommendedAtUtc = EvidenceAt.AddDays(-2), ChosenAtUtc = EvidenceAt.AddDays(-1), AvailableAtUtc = EvidenceAt.AddDays(-3),
            Alternatives = [new(alternative, new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .2 }) { LibraryItemId = alternativePhysical }]
        }
    };

    private static TrainingExample Example(Guid observation, Guid? user = null) => new()
    {
        UserId = user ?? User, ObservationId = observation, HasStableObservationId = true, IsObserved = true,
        Features = new() { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .4 },
        Label = .8, SampleWeight = .7, GeneratedAtUtc = EvidenceAt
    };
}
