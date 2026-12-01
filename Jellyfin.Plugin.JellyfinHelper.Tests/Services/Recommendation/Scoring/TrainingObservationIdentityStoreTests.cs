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
            case "version": node["Version"] = 2; break;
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
    public void AliasAndByteBudgetsDeferFittingWithoutPublishingPartialBindings()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), "bounded-observation-bindings.json"));
        var limited = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumAliases: 1);
        var library = TrainingExample.CreateLibraryObservationId(User, Item);
        limited.Normalize([Example(library)], [new(User, Item, 0, false)]);
        var before = files.File.ReadAllText(path);
        Assert.Throws<IOException>(() => limited.Normalize([Example(library)], [new(User, Item, 11, false)]));
        Assert.Equal(before, files.File.ReadAllText(path));
        var tooSmall = new TrainingObservationIdentityStore(path, files, files.File.WriteAllText, maximumFileBytes: 1);
        Assert.Throws<IOException>(() => tooSmall.Normalize([], []));
        var newPath = path + ".new";
        var cannotPublish = new TrainingObservationIdentityStore(newPath, files, files.File.WriteAllText, maximumFileBytes: 1);
        Assert.Throws<IOException>(() => cannotPublish.Normalize([Example(library)], []));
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

    private static void RecomputeChecksum(JsonNode node)
    {
        var entries = (JsonObject)node["Entries"]!;
        var payload = JsonSerializer.Serialize(entries.OrderBy(pair => Guid.Parse(pair.Key)).Select(pair => new KeyValuePair<Guid, JsonNode?>(Guid.Parse(pair.Key), pair.Value)));
        node["Checksum"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private static TrainingObservationIdentityStore Store(MockFileSystem files, string path)
        => new(path, files, (target, contents) => files.File.WriteAllText(target, contents));

    private static TrainingExample Example(Guid observation, Guid? user = null) => new()
    {
        UserId = user ?? User, ObservationId = observation, HasStableObservationId = true, IsObserved = true,
        Features = new() { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .4 },
        Label = .8, SampleWeight = .7, GeneratedAtUtc = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc)
    };
}
